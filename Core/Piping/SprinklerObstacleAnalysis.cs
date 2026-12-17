using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using PluginForRevit2022.Core.Clashes;
using static PluginForRevit2022.Core.Piping.PipeGeometry;

namespace PluginForRevit2022.Core.Piping
{
    /// <summary>
    /// Только чтение. Объясняет выбор способа подключения препятствиями из связей ОВ, ВК, КЖ:
    /// для оросителей с выносом проверяет, свободен ли прямой путь (вертикаль под/над оросителем и ветка над ним),
    /// для веток со стояком у магистрали — свободна ли та же ветка на высоте магистрали. Прямые подключения — контроль.
    /// </summary>
    internal static partial class SprinklerPatternAnalysis
    {
        private static readonly string[] DefaultDisciplines = { "ОВ", "ВК", "КЖ" };

        private static readonly BuiltInCategory[] ObstacleCategories =
        {
            BuiltInCategory.OST_DuctCurves, BuiltInCategory.OST_DuctFitting, BuiltInCategory.OST_DuctAccessory,
            BuiltInCategory.OST_FlexDuctCurves, BuiltInCategory.OST_DuctTerminal, BuiltInCategory.OST_MechanicalEquipment,
            BuiltInCategory.OST_PipeCurves, BuiltInCategory.OST_PipeFitting, BuiltInCategory.OST_PipeAccessory,
            BuiltInCategory.OST_PlumbingFixtures, BuiltInCategory.OST_StructuralFraming, BuiltInCategory.OST_StructuralColumns,
            BuiltInCategory.OST_Columns, BuiltInCategory.OST_Floors, BuiltInCategory.OST_Walls,
        };

        private sealed class ObstacleLink
        {
            public string Name, Discipline;
            public Document Doc;
            public Transform ToLink;
        }

        private sealed class Probe
        {
            public string Group, Test;
            public long Id;
            public List<string> Hits = new List<string>();
        }

        internal static Dictionary<string, object> RunObstacles(UIDocument uiDoc, string viewValue, double mainMinDnMm,
            double clearanceMm, IList<string> disciplines, int maxExamples, double timeLimitSec, int maxElements)
        {
            var budget = new OperationBudget(timeLimitSec);
            var watch = System.Diagnostics.Stopwatch.StartNew();
            Document doc = uiDoc.Document;
            ValidateDistance(mainMinDnMm, nameof(mainMinDnMm));
            ValidateDistance(clearanceMm, nameof(clearanceMm));
            if (maxExamples < 0) throw new ArgumentException("maxExamples не может быть отрицательным.");
            View view = OpsCommon.ViewOrActive(doc, viewValue);
            var request = ReadSprinklers(uiDoc, view, budget, maxElements, out bool selected, out int total, out var sprinklers);
            if (request != null) return request;
            var keys = disciplines != null && disciplines.Count > 0 ? disciplines.ToList() : DefaultDisciplines.ToList();
            var links = ObstacleLinks(doc, keys, budget, out List<string> skippedLinks);
            if (!budget.Expired && links.Count == 0) throw new InvalidOperationException("Не найдено загруженных связей: " + string.Join(", ", keys) + ".");

            double indexStart = watch.Elapsed.TotalSeconds;
            var origins = sprinklers.TakeWhile(_ => !budget.Expired)
                .Select(x => (x.Location as LocationPoint)?.Point).Where(x => x != null).ToList();
            if (!budget.Expired && origins.Count == 0) throw new InvalidOperationException("На виде или в выделении нет оросителей.");
            var margin = new XYZ(FromMm(4000), FromMm(4000), FromMm(2500));
            var grid = budget.Expired ? null : ObstacleIndex.BuildLegacy(doc, links.Select(l => (l.Doc, l.ToLink.Inverse, l.Discipline)), ObstacleCategories, new Outline(
                new XYZ(origins.Min(x => x.X), origins.Min(x => x.Y), origins.Min(x => x.Z)) - margin,
                new XYZ(origins.Max(x => x.X), origins.Max(x => x.Y), origins.Max(x => x.Z)) + margin), budget);
            double indexSeconds = watch.Elapsed.TotalSeconds - indexStart;
            double clearance = FromMm(clearanceMm), dropRadius = FromMm(10) + clearance;
            var probes = new List<Probe>();
            void Test(string test, string group, long id, XYZ a, XYZ b, double radius)
            {
                if (budget.Expired) return;
                var probe = new Probe { Test = test, Group = group, Id = id };
                if (a.DistanceTo(b) >= FromMm(5)) probe.Hits.AddRange(grid.LegacyHits(a, b, radius, budget));
                // Прерванную проверку пути нельзя считать свободным проходом.
                if (!budget.Expired) probes.Add(probe);
            }

            var branchStarts = new Dictionary<long, Element>();
            int completed = 0;
            for (; completed < sprinklers.Count && !budget.Expired; completed++)
            {
                FamilyInstance spr = sprinklers[completed];
                Connector conn = EndConnectors(spr).FirstOrDefault(c => c.Domain == Domain.DomainPiping);
                if (conn == null || !conn.IsConnected) continue;
                SprinklerPath path = Walk(spr, conn, budget);
                if (budget.Expired) break;
                if (path.Host == null || path.HostLine == null) continue;
                if (path.HostDnMm <= mainMinDnMm + 0.5) branchStarts[RevitIds.IdOf(path.Host.Id)] = path.Host;
                string group = (path.LateralMm <= 5 ? "direct" : "offset") + "_" + (path.Upright ? "upright" : "pendent");
                XYZ o = path.Origin, d = path.HostLine.Direction;
                double hostZ = (path.HostLine.GetEndPoint(0) + d * (o - path.HostLine.GetEndPoint(0)).DotProduct(d)).Z;
                // 1. Прямой опуск: вертикаль от коннектора до высоты ветки ровно над/под оросителем.
                if (Math.Abs(hostZ - o.Z) > FromMm(20))
                    Test("drop_at_sprinkler", group, path.Id, o, new XYZ(o.X, o.Y, hostZ), dropRadius);
                if (budget.Expired) break;
                // 2. Ветка над оросителем: отрезок ±300 мм по направлению ветки на её высоте, через ось оросителя.
                XYZ h = Horizontal(d);
                if (h.GetLength() > 1e-6)
                {
                    h = h.Normalize();
                    XYZ c = new XYZ(o.X, o.Y, hostZ);
                    double r = FromMm(path.HostDnMm / 2) + clearance;
                    Test("branch_over_sprinkler", group, path.Id, c - h * FromMm(300), c + h * FromMm(300), r);
                    if (budget.Expired) break;
                }
            }

            // 3. Ветки у магистрали: та же горизонтальная ветка на высоте оси магистрали.
            var seen = new HashSet<long>();
            foreach (Element start in branchStarts.Values)
            {
                if (budget.Expired) break;
                if (seen.Contains(RevitIds.IdOf(start.Id))) continue;
                Branch branch = Collect(start, mainMinDnMm, budget);
                if (budget.Expired) break;
                foreach (var contact in BranchMainContacts(doc, branch, mainMinDnMm, budget))
                {
                    if (budget.Expired) break;
                    string group = contact.Riser ? (contact.RiserTop.Z > contact.MainZ ? "riser_up" : "riser_down") : "same_height";
                    Line run = contact.Run;
                    double dz = contact.MainZ - run.GetEndPoint(0).Z;
                    XYZ a = run.GetEndPoint(0) + XYZ.BasisZ * dz, b = run.GetEndPoint(1) + XYZ.BasisZ * dz;
                    if (a.DistanceTo(b) > FromMm(3000))
                    {
                        XYZ near = Horizontal(a).DistanceTo(Horizontal(contact.RiserTop)) <= Horizontal(b).DistanceTo(Horizontal(contact.RiserTop)) ? a : b;
                        XYZ far = near.IsAlmostEqualTo(a) ? b : a;
                        a = near; b = near + (far - near).Normalize() * FromMm(3000);
                    }
                    double r = FromMm(contact.DnMm / 2) + clearance;
                    // Отступаем от магистрали на её радиус с зазором, чтобы не ловить саму врезку.
                    XYZ dir = (b - a).Normalize();
                    XYZ from = Horizontal(a).DistanceTo(Horizontal(contact.RiserTop)) < FromMm(1) ? a + dir * (contact.MainRadius + r) : a;
                    Test("branch_at_main_height", group, contact.FittingId, from, b, r);
                }
                if (budget.Expired) break;
                seen.UnionWith(branch.Elements);
            }

            bool timedOut = budget.Expired;
            int pendingStarts = branchStarts.Keys.Count(id => !seen.Contains(id));
            int remaining = total - completed + pendingStarts;
            return new Dictionary<string, object>
            {
                ["view"] = view.Name,
                ["selection"] = selected,
                ["clearanceMm"] = clearanceMm,
                ["links"] = links.Select(l => l.Discipline + ": " + l.Name).ToList(),
                ["linksSkipped"] = skippedLinks,
                ["tests"] = probes.GroupBy(p => p.Test).ToDictionary(t => t.Key, t => (object)t.GroupBy(p => p.Group).OrderBy(g => g.Key)
                    .ToDictionary(g => g.Key, g => (object)new Dictionary<string, object>
                    {
                        ["n"] = g.Count(),
                        ["blocked"] = g.Count(p => p.Hits.Count > 0),
                        ["blockedShare"] = R(100.0 * g.Count(p => p.Hits.Count > 0) / g.Count(), 1),
                        ["byObstacle"] = g.SelectMany(p => p.Hits.Distinct()).GroupBy(x => x).OrderByDescending(x => x.Count())
                            .ToDictionary(x => x.Key, x => (object)x.Count()),
                        ["examplesBlocked"] = g.Where(p => p.Hits.Count > 0).Select(p => p.Id).Take(maxExamples).ToList(),
                        ["examplesFree"] = g.Where(p => p.Hits.Count == 0).Select(p => p.Id).Take(maxExamples).ToList(),
                    })),
                ["obstacles"] = grid?.Count ?? 0,
                ["indexSeconds"] = R(indexSeconds, 1),
                ["timedOut"] = timedOut,
                ["remaining"] = remaining,
                ["remainingSprinklers"] = total - completed,
                ["remainingBranchStarts"] = pendingStarts,
                ["seconds"] = R(watch.Elapsed.TotalSeconds, 1),
                ["summary"] = (timedOut ? $"Проверка неполная по времени. Осталось элементов по этапам: {remaining}. " : "") +
                    $"Проверок {probes.Count}, связей {links.Count}. blockedShare — доля, где путь пересекает препятствие с зазором {clearanceMm:0} мм.",
            };
        }

        private static List<ObstacleLink> ObstacleLinks(Document doc, List<string> keys, OperationBudget budget, out List<string> skipped)
        {
            var result = new List<ObstacleLink>();
            skipped = new List<string>();
            if (budget.Expired) return result;
            foreach (RevitLinkInstance link in new FilteredElementCollector(doc).OfClass(typeof(RevitLinkInstance)).Cast<RevitLinkInstance>())
            {
                if (budget.Expired) break;
                string[] tokens = link.Name.Split('_', ' ', '.', ':');
                string key = keys.FirstOrDefault(k => tokens.Any(t => t.StartsWith(k, StringComparison.Ordinal)));
                if (key == null) continue;
                Document linkDoc = link.GetLinkDocument();
                if (linkDoc == null) { skipped.Add(link.Name + " (не загружена)"); continue; }
                result.Add(new ObstacleLink { Name = linkDoc.Title, Discipline = key, Doc = linkDoc, ToLink = link.GetTotalTransform().Inverse });
            }
            return result;
        }

        private sealed class MainContactRun
        {
            public long FittingId;
            public bool Riser;
            public XYZ RiserTop;
            public double MainZ, MainRadius, DnMm;
            public Line Run;
        }

        /// <summary>Узлы ветки на магистрали и первый горизонтальный участок ветки от узла.</summary>
        private static IEnumerable<MainContactRun> BranchMainContacts(Document doc, Branch branch, double mainMinDnMm, OperationBudget budget)
        {
            var horizontal = branch.Elements.TakeWhile(_ => !budget.Expired).Select(id => doc.GetElement(RevitIds.ToElementId(id))).OfType<MEPCurve>()
                .Where(p => IsPipe(p) && p.Location is LocationCurve lc && lc.Curve is Line l && Math.Abs(l.Direction.Z) < 0.05)
                .Select(p => (Pipe: p, Line: (Line)((LocationCurve)p.Location).Curve)).ToList();
            if (horizontal.Count == 0) yield break;
            foreach (long id in branch.Elements)
            {
                if (budget.Expired) yield break;
                if (!(doc.GetElement(RevitIds.ToElementId(id)) is FamilyInstance fitting) || !IsPipeFitting(fitting)) continue;
                MEPCurve main = PhysicalRefs(ManagerOf(fitting)).Select(x => x.Remote.Owner).OfType<MEPCurve>()
                    .FirstOrDefault(o => IsPipe(o) && DnMm(o) > mainMinDnMm + 0.5);
                if (main == null || !(main.Location is LocationCurve ml) || !(ml.Curve is Line mainLine)) continue;
                XYZ at = (fitting.Location as LocationPoint)?.Point;
                if (at == null) continue;
                XYZ md = mainLine.Direction, ma = mainLine.GetEndPoint(0);
                double mainZ = (ma + md * (at - ma).DotProduct(md)).Z;
                // Стояк: вертикальная труба ветки, начинающаяся у узла.
                var riser = branch.Elements.TakeWhile(_ => !budget.Expired).Select(x => doc.GetElement(RevitIds.ToElementId(x))).OfType<MEPCurve>()
                    .Where(p => IsPipe(p) && p.Location is LocationCurve lc && lc.Curve is Line l && Math.Abs(l.Direction.Z) > 0.7)
                    .Select(p => (Line)((LocationCurve)p.Location).Curve)
                    .FirstOrDefault(l => Horizontal(l.GetEndPoint(0)).DistanceTo(Horizontal(at)) < FromMm(300) ||
                                         Horizontal(l.GetEndPoint(1)).DistanceTo(Horizontal(at)) < FromMm(300));
                if (budget.Expired) yield break;
                XYZ top = riser == null ? at : (Math.Abs(riser.GetEndPoint(0).Z - mainZ) > Math.Abs(riser.GetEndPoint(1).Z - mainZ) ? riser.GetEndPoint(0) : riser.GetEndPoint(1));
                var run = horizontal.TakeWhile(_ => !budget.Expired).OrderBy(h => Math.Min(Horizontal(h.Line.GetEndPoint(0)).DistanceTo(Horizontal(top)),
                    Horizontal(h.Line.GetEndPoint(1)).DistanceTo(Horizontal(top)))).FirstOrDefault();
                if (budget.Expired) yield break;
                bool isRiser = riser != null && Math.Abs(top.Z - mainZ) > FromMm(50);
                yield return new MainContactRun
                {
                    FittingId = id, Riser = isRiser, RiserTop = top, MainZ = mainZ,
                    MainRadius = FromMm(DnMm(main) / 2), DnMm = DnMm(run.Pipe), Run = run.Line,
                };
            }
        }
    }
}
