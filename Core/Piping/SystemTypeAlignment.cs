using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Plumbing;
using static PluginForRevit2022.Core.Piping.PipeGeometry;

namespace PluginForRevit2022.Core.Piping
{
    /// <summary>
    /// Смена типа системы соединяемой стороны: перед соединением труб разных типов систем меньшая сторона (её сеть) получает
    /// тип системы большей. Хранится в плане и пересчитывается по живой модели перед записью.
    /// </summary>
    internal sealed class SystemChange
    {
        /// <summary>Соединяемый элемент изменяемой стороны (труба или деталь), с него начинается обход сети.</summary>
        public long Joined;
        /// <summary>Элемент главной стороны, чей тип системы берётся.</summary>
        public long MainId;
        public ElementId FromType, ToType;
        public string From, To;
        /// <summary>Число элементов сети изменяемой стороны.</summary>
        public int Count;
        /// <summary>В плане: часть сети не входит в выделение.</summary>
        public bool Outside;
        public List<long> NetworkIds = new List<long>();
        /// <summary>Трубы сети, у которых тип системы отличается от нужного.</summary>
        public List<long> PipeIds = new List<long>();

        public Dictionary<string, object> Describe(ISet<long> selection = null) => new Dictionary<string, object>
        {
            ["elementId"] = Joined,
            ["mainId"] = MainId,
            ["from"] = From,
            ["to"] = To,
            ["count"] = Count,
            ["outsideSelection"] = selection != null ? NetworkIds.Any(id => !selection.Contains(id)) : Outside,
        };

        /// <summary>Текст строки предпросмотра.</summary>
        public string Text(bool outside) => $"Тип системы: {From} → {To}, элементов {Count}" + (outside ? ", часть не выделена." : ".");

        /// <summary>
        /// Меняет тип системы труб сети. Вызывать внутри уже открытой транзакции шага: откат шага откатывает и тип.
        /// Сначала соединяемая труба, затем остальные трубы сети, у которых тип всё ещё другой; после каждого этапа Regenerate.
        /// </summary>
        public void Apply(Document doc)
        {
            long start = PipeIds.Contains(Joined) ? Joined : PipeIds[0];
            SetType(doc, start, ToType);
            doc.Regenerate();
            foreach (long id in PipeIds.Where(x => x != start))
                if (SystemTypeId(doc.GetElement(RevitIds.ToElementId(id))) != ToType) SetType(doc, id, ToType);
            doc.Regenerate();
            foreach (long id in PipeIds)
                if (SystemTypeId(doc.GetElement(RevitIds.ToElementId(id))) != ToType)
                    throw new PlanFailure("system_change", $"После смены типа системы труба {id} осталась с другим типом ({From} → {To}).");
        }

        private static void SetType(Document doc, long id, ElementId type)
        {
            if (!(doc.GetElement(RevitIds.ToElementId(id)) is Pipe pipe) || !pipe.IsValidObject)
                throw new PlanFailure("system_change", $"Труба {id} недоступна для смены типа системы.");
            try
            {
                pipe.SetSystemType(type);
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException ex)
            {
                throw new PlanFailure("system_change", $"Труба {id}: Revit не сменил тип системы: {ex.Message}");
            }
        }
    }

    /// <summary>Расчёт смены типа системы при соединении труб: в плане и перед записью.</summary>
    internal static class SystemTypeAlignment
    {
        /// <summary>Предел обхода сети: больше — сеть считается питаемой от магистрали, тип не меняется.</summary>
        internal const int NetworkLimit = 500;

        private static readonly HashSet<string> ActionTypes = new HashSet<string>
        {
            "tee", "riser_to_main", "coaxial_join", "elbow_corner", "jog", "fitting_gap",
        };

        private sealed class Network
        {
            public readonly List<Element> Elements = new List<Element>();
            public readonly List<Element> Pipes = new List<Element>();
            public double MaxRadius;
            public bool Exceeded, ContainsStop, TimedOut;
        }

        /// <summary>Тип системы элемента: параметр трубы или детали, иначе система любого коннектора.</summary>
        internal static ElementId TypeOfElement(Element element)
        {
            ElementId id = SystemTypeId(element);
            if (id != ElementId.InvalidElementId) return id;
            foreach (Connector connector in EndConnectors(element))
            {
                ElementId type = connector.MEPSystem?.GetTypeId();
                if (type != null && type != ElementId.InvalidElementId) return type;
            }
            return ElementId.InvalidElementId;
        }

        private static double PipeRadius(Element element) =>
            (element.get_Parameter(BuiltInParameter.RBS_PIPE_DIAMETER_PARAM)?.AsDouble() ?? 0) / 2;

        private static string NameOf(Document doc, ElementId id) => doc.GetElement(id)?.Name ?? RevitIds.IdOf(id).ToString();

        /// <summary>Обход соединённых элементов от start (как FedFromLarger): до предела, с остановкой на элементах stop.</summary>
        private static Network Walk(Element start, ISet<long> stop, int limit, OperationBudget budget)
        {
            var net = new Network();
            var seen = new HashSet<long> { RevitIds.IdOf(start.Id) };
            var queue = new Queue<Element>();
            void Add(Element element)
            {
                net.Elements.Add(element);
                if (element is MEPCurve && IsPipe(element))
                {
                    net.Pipes.Add(element);
                    net.MaxRadius = Math.Max(net.MaxRadius, PipeRadius(element));
                }
                queue.Enqueue(element);
            }
            Add(start);
            while (queue.Count > 0)
            {
                if (budget?.Expired == true) { net.TimedOut = true; return net; }
                Element element = queue.Dequeue();
                foreach (var pair in PhysicalRefs(ManagerOf(element)))
                {
                    Element other = pair.Remote.Owner;
                    if (other == null) continue;
                    long id = RevitIds.IdOf(other.Id);
                    if (!seen.Add(id)) continue;
                    if (stop.Contains(id)) { net.ContainsStop = true; return net; }
                    if (seen.Count > limit) { net.Exceeded = true; return net; }
                    Add(other);
                }
            }
            return net;
        }

        /// <summary>Расчёт для всех действий соединения труб плана. Отказ убирает действие и записывает пропуск.</summary>
        internal static void PlanAll(Document doc, PipeNetworkScope scope, ConnectionPlan plan)
        {
            foreach (PlannedAction action in plan.Actions.Where(a => ActionTypes.Contains(a.Type)).ToList())
            {
                if (plan.TimedOut) return;
                SystemChange change = Calculate(doc, scope, action, plan.Budget, out PlannedSkip skip);
                if (plan.TimedOut)
                {
                    plan.Actions.Remove(action);
                    plan.RouteParts.Remove(action);
                    plan.Skipped.Add(new PlannedSkip { Reason = "time_limit", Ids = new[] { action.Primary, action.Secondary }.Where(x => x != 0).ToArray(),
                        Message = "Истёк лимит времени при проверке типа системы. Выделите меньший участок и повторите." });
                    plan.Remaining++;
                    return;
                }
                if (skip != null)
                {
                    plan.Actions.Remove(action);
                    plan.RouteParts.Remove(action);
                    plan.Skipped.Add(skip);
                    continue;
                }
                action.SystemChange = change;
            }
        }

        /// <summary>
        /// Стороны соединения. Тройник и стояк: главная всегда магистраль (Secondary). Остальные: труба большего Ду;
        /// при равных Ду сначала Secondary, interchangeable — стороны можно поменять, если сеть Primary менять нельзя.
        /// </summary>
        private static (Element Main, Element Joined, bool Interchangeable) Sides(PlannedAction action, Element primary, Element secondary)
        {
            if (action.Type == "tee" || action.Type == "riser_to_main") return (secondary, primary, false);
            if (action.Type == "fitting_gap") return (secondary, primary, true);
            double difference = PipeRadius(primary) - PipeRadius(secondary), tolerance = 0.25 / MmPerFoot;
            return difference > tolerance ? (primary, secondary, false) : (secondary, primary, Math.Abs(difference) <= tolerance);
        }

        /// <summary>Расчёт по живым элементам. null — типы уже совпадают или выравнивать нечего; отказ — conflict.</summary>
        private static SystemChange Evaluate(Document doc, PlannedAction action, Element main, Element joined,
            IDictionary<long, List<long>> splits, OperationBudget budget, out string conflict)
        {
            conflict = null;
            ElementId toType = TypeOfElement(main), fromType = TypeOfElement(joined);
            // Нет типа системы у одной из сторон: выравнивать нечего.
            if (toType == ElementId.InvalidElementId || fromType == ElementId.InvalidElementId) return null;
            long mainId = RevitIds.IdOf(main.Id);
            var stop = new HashSet<long> { mainId };
            if (splits != null)
                foreach (var split in splits.Where(x => x.Key == mainId || x.Value.Contains(mainId)))
                {
                    stop.Add(split.Key);
                    stop.UnionWith(split.Value);
                }
            double joinedRadius = joined is MEPCurve ? PipeRadius(joined) : FromMm(action.DnMm) / 2;
            Network net = Walk(joined, stop, NetworkLimit, budget);
            if (net.TimedOut || net.ContainsStop) return null;
            var different = net.Pipes.Where(x =>
            {
                ElementId type = SystemTypeId(x);
                return type != ElementId.InvalidElementId && type != toType;
            }).ToList();
            if (net.Exceeded ? fromType == toType : different.Count == 0) return null;
            string fromName = NameOf(doc, SystemTypeId(different.FirstOrDefault() ?? joined)), toName = NameOf(doc, toType);
            if (net.Exceeded || net.MaxRadius - joinedRadius > 0.25 / MmPerFoot)
            {
                string reason = net.Exceeded ? $"сеть ветки больше {NetworkLimit} элементов" : "в сети ветки есть труба большего Ду";
                conflict = $"Ветка уже питается от магистрали с другим типом системы ({fromName} → {toName}): {reason}. Тип системы не меняется.";
                return null;
            }
            return new SystemChange
            {
                Joined = RevitIds.IdOf(joined.Id), MainId = mainId, FromType = fromType, ToType = toType, From = fromName, To = toName,
                Count = net.Elements.Count, NetworkIds = net.Elements.Select(x => RevitIds.IdOf(x.Id)).ToList(),
                PipeIds = different.Select(x => RevitIds.IdOf(x.Id)).ToList(),
            };
        }

        private static SystemChange Evaluate(Document doc, PlannedAction action, IDictionary<long, List<long>> splits, OperationBudget budget,
            out string conflict)
        {
            conflict = null;
            Element primary = Live(doc, action.Primary, splits), secondary = action.Secondary == 0 ? null : Live(doc, action.Secondary, splits);
            if (primary == null || secondary == null) return null;
            var (main, joined, interchangeable) = Sides(action, primary, secondary);
            SystemChange change = Evaluate(doc, action, main, joined, splits, budget, out conflict);
            if (conflict == null || !interchangeable) return change;
            // Ду равны, а сеть этой стороны менять нельзя: пробуем поменять тип у другой стороны.
            SystemChange reversed = Evaluate(doc, action, joined, main, splits, budget, out string reversedConflict);
            if (reversedConflict != null || reversed == null) return null; // conflict остаётся: причина отказа первой стороны
            conflict = null;
            return reversed;
        }

        private static List<ElementId> NetworkOf(SystemChange change) => change.NetworkIds.Select(RevitIds.ToElementId).ToList();

        private static SystemChange Calculate(Document doc, PipeNetworkScope scope, PlannedAction action, OperationBudget budget, out PlannedSkip skip)
        {
            skip = null;
            SystemChange change = Evaluate(doc, action, null, budget, out string conflict);
            var ids = new[] { action.Primary, action.Secondary }.Where(x => x != 0).ToArray();
            if (conflict != null)
            {
                skip = new PlannedSkip { Reason = "system_conflict", Ids = ids, Message = conflict };
                return null;
            }
            if (change == null) return null;
            List<string> access = ModelEditAccess.Check(doc, NetworkOf(change));
            if (access.Count != 0)
            {
                skip = new PlannedSkip { Reason = "edit_access", Ids = ids, Message = string.Join(" ", access) };
                return null;
            }
            change.Outside = scope.HasSelection && change.NetworkIds.Any(id => !scope.SelectedIds.Contains(id));
            return change;
        }

        /// <summary>Живой элемент: исходный или первый действующий фрагмент после разбиения тройником в этом запуске.</summary>
        private static Element Live(Document doc, long id, IDictionary<long, List<long>> splits)
        {
            Element element = doc.GetElement(RevitIds.ToElementId(id));
            if (element != null && element.IsValidObject) return element;
            if (splits != null && splits.TryGetValue(id, out List<long> parts))
                foreach (long part in parts)
                {
                    element = doc.GetElement(RevitIds.ToElementId(part));
                    if (element != null && element.IsValidObject) return element;
                }
            return null;
        }

        /// <summary>
        /// Пересчёт по живой модели перед записью шага: типы уже равны — null. Считается для каждого соединения труб, а не только для
        /// отмеченных в плане: предыдущее соединение этого запуска могло сменить тип одной из сторон.
        /// Проверяет доступ к сети до изменений. Отказ — PlanFailure (system_conflict или edit_access). Вызывать перед ConnectionStep.
        /// </summary>
        internal static SystemChange Prepare(Document doc, PlannedAction action, IDictionary<long, List<long>> splits, OperationBudget budget)
        {
            if (!ActionTypes.Contains(action.Type)) return null;
            SystemChange change = Evaluate(doc, action, splits, budget, out string conflict);
            PlanFailure.CheckTime(budget, "обход сети для типа системы", action.Primary);
            if (conflict != null) throw new PlanFailure("system_conflict", conflict);
            if (change == null) return null;
            try
            {
                ModelEditAccess.Require(doc, NetworkOf(change));
            }
            catch (InvalidOperationException ex)
            {
                throw new PlanFailure("edit_access", ex.Message);
            }
            return change;
        }
    }
}
