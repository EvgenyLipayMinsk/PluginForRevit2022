using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Plumbing;
using Autodesk.Revit.UI;
using PluginForRevit2022.Core.Clashes;
using static PluginForRevit2022.Core.Piping.PipeGeometry;

namespace PluginForRevit2022.Core.Piping
{
    /// <summary>Выделенное соединение: что удаляется при перестройке, к чему оно было подключено и с чем пересекается.</summary>
    internal sealed class RebuildCheck
    {
        /// <summary>Трубы, детали и арматура соединения: удаляются и строятся заново.</summary>
        public List<long> Connection = new List<long>();
        /// <summary>Выделенные, но не удаляемые элементы: оросители, магистрали, тройники на магистрали.</summary>
        public List<long> Kept = new List<long>();
        /// <summary>Оросители, к которым было подключено соединение.</summary>
        public List<long> Sprinklers = new List<long>();
        /// <summary>Трубы и детали сети, к которым было подключено соединение (кроме оросителей).</summary>
        public List<long> Ends = new List<long>();
        public List<(long Source, ObstacleIndex.Hit Hit)> Clashes = new List<(long, ObstacleIndex.Hit)>();
        public List<string> Warnings = new List<string>();
        public bool TimedOut;
    }

    /// <summary>Кнопка «Проверить и перестроить»: коллизии выделенного соединения и его перестройка в обход.</summary>
    internal static class PipeConnectionRebuild
    {
        internal static bool IsSprinkler(Element e) => IsCategory(e, BuiltInCategory.OST_Sprinklers);

        private static bool IsMain(Element e, double mainMinDnMm) =>
            e is Pipe pipe && ToMm(pipe.Diameter) > mainMinDnMm + 0.5;

        private static IEnumerable<Element> Neighbours(Element e)
        {
            foreach (Connector c in EndConnectors(e))
            {
                if (!c.IsConnected) continue;
                foreach (Connector other in c.AllRefs)
                {
                    if (other.ConnectorType == ConnectorType.Logical) continue;
                    Element owner = other.Owner;
                    if (owner == null || owner is MEPSystem || owner.Id == e.Id) continue;
                    yield return owner;
                }
            }
        }

        /// <summary>Разбирает выделение и ищет коллизии соединения. Модель не меняет.</summary>
        internal static RebuildCheck Check(Document doc, ICollection<ElementId> selection, double mainMinDnMm, double timeLimitSec)
        {
            var budget = new OperationBudget(timeLimitSec);
            var check = new RebuildCheck();
            var selected = selection.Select(doc.GetElement).Where(e => e?.Category != null && ClashProfile.IsFireNetworkElement(e)).ToList();
            foreach (Element e in selected)
            {
                long id = RevitIds.IdOf(e.Id);
                if (IsSprinkler(e) || IsMain(e, mainMinDnMm)) { check.Kept.Add(id); continue; }
                // Тройник или врезка, соединяющие куски магистрали: удаление разорвало бы магистраль.
                if (!(e is Pipe) && Neighbours(e).Count(n => IsMain(n, mainMinDnMm)) >= 2)
                {
                    check.Kept.Add(id);
                    check.Warnings.Add($"Деталь {id} стоит на магистрали и не перестраивается.");
                    continue;
                }
                check.Connection.Add(id);
            }
            var connection = new HashSet<long>(check.Connection);
            foreach (long id in check.Connection)
            {
                foreach (Element n in Neighbours(doc.GetElement(RevitIds.ToElementId(id))))
                {
                    long nid = RevitIds.IdOf(n.Id);
                    if (connection.Contains(nid)) continue;
                    if (IsSprinkler(n)) { if (!check.Sprinklers.Contains(nid)) check.Sprinklers.Add(nid); }
                    else if (!check.Ends.Contains(nid)) check.Ends.Add(nid);
                }
            }

            var sources = check.Connection.Select(id => doc.GetElement(RevitIds.ToElementId(id))).Where(e => e != null).ToList();
            if (sources.Count == 0) return check;
            var profile = ClashProfile.Read(doc);
            Outline bounds = ClashProfileDetection.Bounds(sources, FromMm(profile.ClearanceMm));
            ObstacleIndex index = bounds == null ? null : ObstacleIndex.Build(doc, profile, bounds, budget);
            if (index == null) return check;
            check.Warnings.AddRange(index.Warnings);
            // Само соединение и то, к чему оно подключено, коллизией не считаются.
            var own = new HashSet<long>(check.Connection.Concat(check.Sprinklers).Concat(check.Ends).Concat(check.Kept));
            foreach (Element source in sources)
            {
                if (budget.Expired) { check.TimedOut = true; break; }
                foreach (ObstacleIndex.Hit hit in index.CheckElement(source, own, budget: budget))
                    check.Clashes.Add((RevitIds.IdOf(source.Id), hit));
            }
            check.TimedOut |= budget.Expired;
            return check;
        }

        /// <summary>
        /// Обновляет подсветку на виде (своя транзакция): коллизии — красным, с элементов соединения без коллизий
        /// подсветка снимается (место исправлено). Возвращает число подсвеченных и снятых элементов.
        /// </summary>
        internal static (int Highlighted, int Cleared) Highlight(Document doc, View view, RebuildCheck check)
        {
            if (check.TimedOut && check.Clashes.Count == 0) return (0, 0);
            var clashing = new HashSet<long>(check.Clashes.Select(x => x.Source));
            var clean = check.Connection.Where(id => !clashing.Contains(id)).ToList();
            using (ViewSession.Open(doc, view))
            using (var transaction = ModelTransaction.Start(doc, "AerBIM: подсветка коллизий"))
            {
                transaction.SetFailuresPreprocessor(new WarningCollector(), silent: true);
                int cleared = check.TimedOut ? 0 : ClashProfileDetection.ClearElements(doc, view, clean);
                int count = check.Clashes.Count == 0 ? 0 : ClashProfileDetection.ApplyHighlights(doc, view, check.Clashes);
                if (count + cleared == 0) return (0, 0);
                transaction.Commit();
                return (count, cleared);
            }
        }

        /// <summary>
        /// Удаляет соединение и строит план заново. Вызывать внутри открытой TransactionGroup: при отказе её откатывают,
        /// и соединение возвращается как было.
        /// </summary>
        internal static ConnectionRun Detach(UIDocument uiDoc, RebuildCheck check, PipeConnectionSettings settings, string pipeTypeName)
        {
            Document doc = uiDoc.Document;
            var ids = check.Connection.Select(RevitIds.ToElementId).Where(id => doc.GetElement(id) != null).ToList();
            if (ids.Count == 0) throw new InvalidOperationException("В выделении нет труб и деталей соединения для перестройки.");
            ModelEditAccess.Require(doc, ids);
            using (var tx = ModelTransaction.Start(doc, "AerBIM: удалить соединение для перестройки"))
            {
                tx.SetFailuresPreprocessor(new WarningCollector(), silent: true);
                doc.Delete(ids);
                tx.Commit();
            }
            var alive = check.Sprinklers.Concat(check.Ends).Select(RevitIds.ToElementId).Where(id => doc.GetElement(id) != null).ToList();
            if (alive.Count == 0) throw new InvalidOperationException("Соединение ни к чему не было подключено: перестраивать нечего.");
            var clashes = settings.ClashOptions();
            clashes.AvoidClashes = true;
            if (check.Sprinklers.Count > 0)
            {
                SprinklerConnectParams p = settings.SprinklerParams();
                p.ConfirmBranches = true;
                return PipeConnectionOperations.PrepareSprinklers(uiDoc, null, null, pipeTypeName, p, clashes,
                    settings.TimeLimitSec, false, settings.MaxElements, alive, settings.WorksetList());
            }
            return PipeConnectionOperations.PreparePipes(uiDoc, null, null, pipeTypeName, settings.PipeParams(), clashes,
                settings.TimeLimitSec, false, settings.MaxElements, alive, settings.WorksetList());
        }
    }
}
