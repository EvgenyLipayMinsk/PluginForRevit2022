using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Plumbing;
using static PluginForRevit2022.Core.Piping.PipeGeometry;

namespace PluginForRevit2022.Core.Piping
{
    internal sealed class PipeEnd
    {
        public PipeInfo Pipe;
        public int Index;
        public XYZ Origin;
        /// <summary>Единичное направление наружу от трубы.</summary>
        public XYZ Out;
        public bool Open;
        public long Key => Pipe.Id * 2 + Index;
    }

    internal sealed class PipeInfo
    {
        public MEPCurve Pipe;
        public long Id;
        public XYZ A, B, Dir;
        public double Length;
        public double Radius;
        public ElementId SystemType;
        public ElementId Level;
        public string Abbreviation;
        /// <summary>Нормализованное значение параметра системы (null — пусто или параметр не задан); см. PipeNetworkScope.MatchParameter.</summary>
        public string SystemValue;
        /// <summary>Исходный текст значения параметра системы, для сообщений.</summary>
        public string SystemText;
        public bool Fire;
        /// <summary>Можно изменять (входит в выделение или выделения нет).</summary>
        public bool Editable;
        public PipeEnd[] Ends;
        /// <summary>Порядковый номер в PipeNetworkScope.Pipes: сохраняет детерминированный порядок кандидатов.</summary>
        internal int Index;
        /// <summary>Заглушки на концах; считаются один раз, обход коннекторов Revit дорогой.</summary>
        internal Element[] Caps;
        public XYZ Mid => (A + B) * 0.5;
    }

    /// <summary>Набор элементов для соединения. Кандидаты видны всем, изменять можно только Editable.</summary>
    internal sealed class PipeNetworkScope
    {
        public View View;
        private OperationBudget _budget;
        public Dictionary<string, object> SelectionRequest;
        public int Uncollected;
        public bool HasSelection;
        public ElementId LevelId = ElementId.InvalidElementId;
        public bool RequiresSelection => LevelId == ElementId.InvalidElementId && !HasSelection;
        public bool HasSystemFilter;
        /// <summary>Параметр, по значению которого определяется система труб; null — не сравнивать.</summary>
        public string MatchParameter;
        /// <summary>Предупреждения сбора (фильтр рабочих наборов и т. п.); план переносит их в свои предупреждения.</summary>
        public List<string> Warnings = new List<string>();
        public List<PipeInfo> Pipes = new List<PipeInfo>();

        // Сетка в плане для поиска соседей: перебор всех пар труб на виде с тысячами труб не укладывается в таймаут MCP.
        private const double CellFeet = 5;
        private Dictionary<(long, long), List<PipeInfo>> _grid;

        private static long Cell(double value) => (long)Math.Floor(value / CellFeet);

        /// <summary>Трубы, габарит которых в плане (с запасом radiusFeet) задевает точку. Порядок — как в Pipes.</summary>
        public IEnumerable<PipeInfo> Near(XYZ point, double radiusFeet)
        {
            if (_grid == null)
            {
                _grid = new Dictionary<(long, long), List<PipeInfo>>();
                foreach (PipeInfo pipe in Pipes.TakeWhile(_ => _budget?.Expired != true))
                {
                    double r = pipe.Radius;
                    for (long x = Cell(Math.Min(pipe.A.X, pipe.B.X) - r); _budget?.Expired != true && x <= Cell(Math.Max(pipe.A.X, pipe.B.X) + r); x++)
                        for (long y = Cell(Math.Min(pipe.A.Y, pipe.B.Y) - r); _budget?.Expired != true && y <= Cell(Math.Max(pipe.A.Y, pipe.B.Y) + r); y++)
                        {
                            if (!_grid.TryGetValue((x, y), out var list)) _grid[(x, y)] = list = new List<PipeInfo>();
                            list.Add(pipe);
                        }
                }
            }
            double px = point.X, py = point.Y;
            var seen = new HashSet<PipeInfo>();
            var found = new List<PipeInfo>();
            for (long x = Cell(px - radiusFeet); _budget?.Expired != true && x <= Cell(px + radiusFeet); x++)
                for (long y = Cell(py - radiusFeet); _budget?.Expired != true && y <= Cell(py + radiusFeet); y++)
                    if (_grid.TryGetValue((x, y), out var list))
                        foreach (PipeInfo pipe in list.TakeWhile(_ => _budget?.Expired != true))
                            if (seen.Add(pipe)) found.Add(pipe);
            return found.OrderBy(pipe => pipe.Index).TakeWhile(_ => _budget?.Expired != true);
        }
        public List<FamilyInstance> Sprinklers = new List<FamilyInstance>();
        /// <summary>Фитинги и арматура рабочего набора, для подсчёта открытых коннекторов.</summary>
        public List<FamilyInstance> OtherOwners = new List<FamilyInstance>();
        /// <summary>Детали и арматура вне выделения: только встречные кандидаты для свободных патрубков.</summary>
        public List<FamilyInstance> ForeignFittings = new List<FamilyInstance>();
        /// <summary>Оборудование и приборы (ШПК и т. п.): только для подсчёта в диагностике.</summary>
        public List<FamilyInstance> Equipment = new List<FamilyInstance>();
        /// <summary>Начала предупреждений фильтра рабочих наборов: панель показывает их в итоговом сообщении.</summary>
        internal const string OtherWorksetsPrefix = "Выделенных элементов в других", MissingWorksetsPrefix = "Рабочие наборы из настроек в модели не найдены";
        public HashSet<long> SelectedIds = new HashSet<long>();
        public bool SourcesIncomplete;
        public int SkippedOtherLevel;
        public int SkippedNotPipeLine;

        public bool IsEditable(Element element) => !HasSelection || SelectedIds.Contains(RevitIds.IdOf(element.Id));

        public bool MatchesLevel(ElementId source, PipeInfo target) =>
            LevelId != ElementId.InvalidElementId || source == ElementId.InvalidElementId || target.Level == source;

        public static PipeNetworkScope Build(Document doc, View view, ICollection<ElementId> selectedIds, IEnumerable<string> systems,
            OperationBudget budget = null, bool connections = false, int maxElements = OperationBudget.DefaultMaxElements,
            IEnumerable<string> worksets = null, string matchParameter = null)
        {
            ClashOperations.ValidateMaxElements(maxElements);
            var scope = new PipeNetworkScope { View = view, _budget = budget };
            scope.MatchParameter = string.IsNullOrWhiteSpace(matchParameter) ? null : matchParameter.Trim();
            // Вид или тип, выделенный в диспетчере проекта, не задаёт участок: иначе проверка идёт по пустому выделению.
            if (selectedIds != null && selectedIds.Count != 0)
                selectedIds = selectedIds.Where(id => doc.GetElement(id) is Element e && !(e is View) && !(e is ElementType)).ToList();
            scope.HasSelection = selectedIds != null && selectedIds.Count != 0;
            if (scope.HasSelection) foreach (ElementId id in selectedIds.TakeWhile(_ => budget?.Expired != true)) scope.SelectedIds.Add(RevitIds.IdOf(id));
            if (view.GenLevel != null) scope.LevelId = view.GenLevel.Id;
            var names = new HashSet<string>((systems ?? Enumerable.Empty<string>())
                .Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n.Trim()), StringComparer.OrdinalIgnoreCase);

            scope.HasSystemFilter = names.Count != 0;
            HashSet<WorksetId> allowedWorksets = ResolveWorksets(doc, worksets, scope);
            int otherWorksetSelected = 0;
            if (connections && scope.RequiresSelection) return scope;
            var selectionLevels = new HashSet<ElementId>();
            if (scope.LevelId == ElementId.InvalidElementId && scope.HasSelection)
                foreach (var id in selectedIds.TakeWhile(_ => budget?.Expired != true))
                    if (doc.GetElement(id) is Element selected)
                    {
                        var level = LevelOf(selected);
                        if (level != ElementId.InvalidElementId) selectionLevels.Add(level);
                    }

            var categories = new List<BuiltInCategory>
            {
                BuiltInCategory.OST_PipeCurves, BuiltInCategory.OST_PipeFitting,
                BuiltInCategory.OST_PipeAccessory, BuiltInCategory.OST_Sprinklers,
                BuiltInCategory.OST_PlumbingFixtures, BuiltInCategory.OST_MechanicalEquipment,
            };
            var filter = new ElementMulticategoryFilter(categories);
            var inView = new FilteredElementCollector(doc, view.Id).WherePasses(filter).WhereElementIsNotElementType();
            int count = scope.HasSelection ? 0 : inView.GetElementCount();
            if (!scope.HasSelection)
            {
                scope.SelectionRequest = ClashOperations.SelectionNeeded(count, maxElements, "view");
                if (scope.SelectionRequest != null) return scope;
            }
            var pool = new Dictionary<long, Element>();
            if (scope.HasSelection)
            {
                var selectedPool = new FilteredElementCollector(doc, selectedIds).WherePasses(filter).WhereElementIsNotElementType();
                count = selectedPool.GetElementCount();
                foreach (Element e in selectedPool)
                {
                    if (budget?.Expired == true) break;
                    pool[RevitIds.IdOf(e.Id)] = e;
                }
            }

            int selectedCollected = pool.Count;
            if (budget?.Expired == true)
            {
                scope.SourcesIncomplete = true;
                scope.Uncollected = count;
                return scope;
            }
            int scanned = 0;
            foreach (Element e in inView)
            {
                if (budget?.Expired == true)
                {
                    scope.SourcesIncomplete = true;
                    scope.Uncollected = scope.HasSelection ? count - selectedCollected : count - scanned;
                    break;
                }
                scanned++;
                // Уровень вида: элементы соседних этажей, попавшие в глубину вида, исключаем.
                if (scope.LevelId != ElementId.InvalidElementId)
                {
                    ElementId level = LevelOf(e);
                    if (level != ElementId.InvalidElementId && level != scope.LevelId && !scope.SelectedIds.Contains(RevitIds.IdOf(e.Id)))
                    {
                        scope.SkippedOtherLevel++;
                        continue;
                    }
                }
                if (selectionLevels.Count != 0 && IsPipe(e) && !selectionLevels.Contains(LevelOf(e)))
                {
                    scope.SkippedOtherLevel++;
                    continue;
                }
                pool[RevitIds.IdOf(e.Id)] = e;
            }
            if (scope.SourcesIncomplete)
            {
                scope.Uncollected += scope.HasSelection ? selectedCollected : pool.Count;
                return scope;
            }
            int pending = scope.HasSelection ? selectedCollected : pool.Count;
            foreach (var entry in pool.OrderBy(x => x.Key))
            {
                if (budget?.Expired == true)
                {
                    scope.SourcesIncomplete = true;
                    scope.Uncollected += pending;
                    break;
                }
                Element e = entry.Value;
                bool editable = scope.IsEditable(e);
                if (editable) pending--;
                // Другие рабочие наборы: ни источники, ни кандидаты, ни выделенные элементы не участвуют. Выделение остаётся выделением.
                if (allowedWorksets != null && !allowedWorksets.Contains(e.WorksetId))
                {
                    if (scope.HasSelection && editable) otherWorksetSelected++;
                    continue;
                }
                if (e is MEPCurve curve && IsPipe(e))
                {
                    if (names.Count != 0 && !MatchesSystem(curve, names)) continue;
                    var info = CreateInfo(doc, curve, editable, scope.MatchParameter);
                    if (info == null) { scope.SkippedNotPipeLine++; continue; }
                    info.Index = scope.Pipes.Count;
                    scope.Pipes.Add(info);
                }
                else if (e is FamilyInstance instance)
                {
                    if (!editable)
                    {
                        if (IsPipeFitting(e) || IsCategory(e, BuiltInCategory.OST_PipeAccessory)) scope.ForeignFittings.Add(instance);
                        continue;
                    }
                    if (IsCategory(e, BuiltInCategory.OST_Sprinklers))
                    {
                        if (names.Count != 0 && !SprinklerMatches(instance, names)) continue;
                        scope.Sprinklers.Add(instance);
                    }
                    else if (IsCategory(e, BuiltInCategory.OST_PlumbingFixtures) || IsCategory(e, BuiltInCategory.OST_MechanicalEquipment))
                        scope.Equipment.Add(instance);
                    else scope.OtherOwners.Add(instance);
                }
            }
            if (otherWorksetSelected > 0)
                scope.Warnings.Add($"{OtherWorksetsPrefix} рабочих наборах: {otherWorksetSelected}, пропущены.");
            return scope;
        }

        /// <summary>
        /// Рабочие наборы из настроек: имена (без учёта регистра) в идентификаторы. null — фильтра нет (пустой список или файл без рабочих наборов).
        /// Ни одного найденного набора — ошибка настройки, часть найдена — предупреждение.
        /// </summary>
        private static HashSet<WorksetId> ResolveWorksets(Document doc, IEnumerable<string> worksets, PipeNetworkScope scope)
        {
            var names = (worksets ?? Enumerable.Empty<string>()).Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (names.Count == 0 || !doc.IsWorkshared) return null;
            var byName = new Dictionary<string, WorksetId>(StringComparer.OrdinalIgnoreCase);
            foreach (Workset workset in new FilteredWorksetCollector(doc).OfKind(WorksetKind.UserWorkset))
                if (!byName.ContainsKey(workset.Name)) byName[workset.Name] = workset.Id;
            var found = new HashSet<WorksetId>();
            var missing = new List<string>();
            foreach (string name in names)
            {
                if (byName.TryGetValue(name, out WorksetId id)) found.Add(id);
                else missing.Add(name);
            }
            if (found.Count == 0)
                throw new ArgumentException(MissingWorksetsPrefix + ": " + string.Join(", ", missing) + ".");
            if (missing.Count > 0)
                scope.Warnings.Add(MissingWorksetsPrefix + ": " + string.Join(", ", missing) + ".");
            return found;
        }

        /// <summary>Система сплинклера по его коннектору; null, если сплинклер не подключён.</summary>
        public static MEPSystem SystemOfSprinkler(FamilyInstance sprinkler)
        {
            foreach (Connector c in EndConnectors(sprinkler))
                if (c.MEPSystem != null) return c.MEPSystem;
            return null;
        }

        private static bool SprinklerMatches(FamilyInstance sprinkler, ISet<string> names)
        {
            MEPSystem system = SystemOfSprinkler(sprinkler);
            if (system == null) return true;
            var type = sprinkler.Document.GetElement(system.GetTypeId());
            string abbr = system.get_Parameter(BuiltInParameter.RBS_SYSTEM_ABBREVIATION_PARAM)?.AsString();
            return names.Contains(system.Name.Trim()) || (type != null && names.Contains(type.Name.Trim())) ||
                (abbr != null && names.Contains(abbr.Trim()));
        }

        public static PipeInfo CreateInfo(Document doc, MEPCurve curve, bool editable, string matchParameter = null)
        {
            if (!(curve.Location is LocationCurve location) || !(location.Curve is Line line) || !line.IsBound ||
                line.Length <= AxisTolerance) return null;
            var info = new PipeInfo
            {
                Pipe = curve,
                Id = RevitIds.IdOf(curve.Id),
                A = line.GetEndPoint(0),
                B = line.GetEndPoint(1),
                Length = line.Length,
                Editable = editable,
                SystemType = SystemTypeId(curve),
                Level = LevelOf(curve),
                Abbreviation = SystemAbbreviation(curve),
                Radius = (curve.get_Parameter(BuiltInParameter.RBS_PIPE_DIAMETER_PARAM)?.AsDouble() ?? 0) / 2,
            };
            if (!string.IsNullOrWhiteSpace(matchParameter))
            {
                info.SystemText = SprinklerTargetRules.Read(curve, matchParameter, "pipe_connections.system")?.Trim();
                info.SystemValue = SprinklerTargetRules.Normalize(info.SystemText);
            }
            info.Dir = (info.B - info.A).Normalize();
            info.Fire = IsFireSystemType(doc, info.SystemType);
            var connectors = EndConnectors(curve);
            info.Ends = new PipeEnd[2];
            for (int i = 0; i < 2; i++)
            {
                XYZ origin = i == 0 ? info.A : info.B;
                Connector nearest = connectors.OrderBy(c => c.Origin.DistanceTo(origin)).FirstOrDefault();
                info.Ends[i] = new PipeEnd
                {
                    Pipe = info,
                    Index = i,
                    Origin = origin,
                    Out = i == 0 ? -info.Dir : info.Dir,
                    Open = nearest != null && nearest.Origin.DistanceTo(origin) <= 2 * AxisTolerance && !nearest.IsConnected,
                };
            }
            return info;
        }

        /// <summary>Заглушка на конце трубы: элемент или null.</summary>
        public static Element CapAt(PipeInfo pipe, int endIndex)
        {
            if (pipe.Caps == null)
            {
                pipe.Caps = new Element[pipe.Ends.Length];
                foreach (var pair in PhysicalRefs(pipe.Pipe.ConnectorManager))
                {
                    if (!IsCap(pair.Remote.Owner)) continue;
                    for (int i = 0; i < pipe.Ends.Length; i++)
                        if (pipe.Caps[i] == null && pair.Local.Origin.DistanceTo(pipe.Ends[i].Origin) <= 2 * AxisTolerance)
                            pipe.Caps[i] = pair.Remote.Owner;
                }
            }
            return pipe.Caps[endIndex];
        }
    }
}
