using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using static PluginForRevit2022.Core.Piping.PipeGeometry;

namespace PluginForRevit2022.Core.Piping
{
    /// <summary>
    /// Только чтение. Статистика готовых соединений оросителей: как ороситель подведён к ветке (вертикаль, вынос, врезка/тройник),
    /// какие ветки (число оросителей, Ду, заглушки, отводы) и как ветка врезана в магистраль (узел, угол, высота).
    /// Нужна, чтобы выводить правила соединения из эталонных моделей.
    /// </summary>
    internal static partial class SprinklerPatternAnalysis
    {
        private sealed class SprinklerPath
        {
            public long Id;
            public bool Upright;
            public string Pattern = "";
            public double VerticalMm, HorizontalMm;
            public int Elbows;
            public string Junction = "none";
            public Element Host;
            public double HostDnMm, HostDzMm, LateralMm;
            public XYZ Origin;
            public Line HostLine;
        }

        private sealed class Branch
        {
            public readonly HashSet<long> Elements = new HashSet<long>();
            public int Sprinklers, Caps, Taps, Tees, Reducers, Pipes;
            public double HorizontalMm;
            public readonly SortedSet<double> Dns = new SortedSet<double>();
            public readonly List<double> ElbowAngles = new List<double>();
            public readonly List<(string Kind, double AngleDeg, double DzMm, bool Riser, double DnMm, long Fitting)> Mains =
                new List<(string, double, double, bool, double, long)>();
            public readonly List<XYZ> Directions = new List<XYZ>();
            public long FirstSprinkler;
        }

        private static Dictionary<string, object> ReadSprinklers(UIDocument uiDoc, View view, OperationBudget budget,
            int maxElements, out bool selected, out int total, out List<FamilyInstance> sprinklers)
        {
            ClashOperations.ValidateMaxElements(maxElements);
            Document doc = uiDoc.Document;
            var selection = uiDoc.Selection.GetElementIds();
            selected = selection.Count > 0;
            var collector = (selected ? new FilteredElementCollector(doc, selection) : new FilteredElementCollector(doc, view.Id))
                .OfCategory(BuiltInCategory.OST_Sprinklers).WhereElementIsNotElementType();
            total = collector.GetElementCount();
            sprinklers = new List<FamilyInstance>();
            var request = selected ? null : ClashOperations.SelectionNeeded(total, maxElements, "view");
            if (request != null) return request;

            // Сохраняем порядок выделения для примеров и контрольных замеров.
            IEnumerable<Element> source = selected
                ? selection.TakeWhile(_ => !budget.Expired).Select(doc.GetElement)
                : collector;
            foreach (Element element in source)
            {
                if (budget.Expired) break;
                if (element is FamilyInstance sprinkler && IsCategory(sprinkler, BuiltInCategory.OST_Sprinklers))
                    sprinklers.Add(sprinkler);
            }
            if (!budget.Expired) total = sprinklers.Count;
            return null;
        }

        internal static Dictionary<string, object> Run(UIDocument uiDoc, string viewValue, double mainMinDnMm,
            int maxExamples, double timeLimitSec, int maxElements)
        {
            var budget = new OperationBudget(timeLimitSec);
            Document doc = uiDoc.Document;
            ValidateDistance(mainMinDnMm, nameof(mainMinDnMm));
            if (maxExamples < 0) throw new ArgumentException("maxExamples не может быть отрицательным.");
            View view = OpsCommon.ViewOrActive(doc, viewValue);
            var request = ReadSprinklers(uiDoc, view, budget, maxElements, out bool selected, out int total, out var sprinklers);
            if (request != null) return request;

            var paths = new List<SprinklerPath>();
            int unconnected = 0, completed = 0;
            for (; completed < sprinklers.Count && !budget.Expired; completed++)
            {
                FamilyInstance spr = sprinklers[completed];
                Connector conn = EndConnectors(spr).FirstOrDefault(c => c.Domain == Domain.DomainPiping);
                if (conn == null) continue;
                if (!conn.IsConnected) { unconnected++; continue; }
                var path = Walk(spr, conn, budget);
                if (budget.Expired) break;
                paths.Add(path);
            }

            // Ветки: компоненты сети без магистралей (Ду > mainMinDnMm), начиная с трубы, к которой подведён ороситель.
            var branchOf = new Dictionary<long, Branch>();
            var branches = new List<Branch>();
            var starts = paths.Where(x => x.Host != null && x.HostDnMm <= mainMinDnMm + 0.5).ToList();
            int processedStarts = 0;
            for (; processedStarts < starts.Count && !budget.Expired; processedStarts++)
            {
                SprinklerPath path = starts[processedStarts];
                long hostId = RevitIds.IdOf(path.Host.Id);
                if (branchOf.ContainsKey(hostId)) continue;
                Branch branch = Collect(path.Host, mainMinDnMm, budget);
                if (budget.Expired) break;
                branch.FirstSprinkler = path.Id;
                branches.Add(branch);
                foreach (long id in branch.Elements) branchOf[id] = branch;
            }

            var sections = SectionTable(branchOf, doc, budget, out int pendingSections);
            int remaining = total - completed + starts.Count - processedStarts + pendingSections;
            bool timedOut = budget.Expired;

            return new Dictionary<string, object>
            {
                ["view"] = view.Name,
                ["selection"] = selected,
                ["timedOut"] = timedOut,
                ["remaining"] = remaining,
                ["remainingSprinklers"] = total - completed,
                ["remainingBranchStarts"] = starts.Count - processedStarts,
                ["remainingSectionElements"] = pendingSections,
                ["mainMinDnMm"] = mainMinDnMm,
                ["sprinklers"] = new Dictionary<string, object>
                {
                    ["total"] = total,
                    ["connected"] = paths.Count,
                    ["unconnected"] = unconnected,
                    ["byOrientation"] = new[] { true, false }.ToDictionary(up => up ? "upright" : "pendent", up => (object)Describe(paths.Where(x => x.Upright == up).ToList(), maxExamples)),
                },
                ["branches"] = DescribeBranches(branches, maxExamples),
                ["dnByDownstreamSprinklers"] = sections,
                ["summary"] = (timedOut ? $"Проверка неполная по времени. Осталось элементов по этапам: {remaining}. " : "") +
                    $"Оросителей {total}, подключено {paths.Count}, веток {branches.Count}.",
            };
        }

        /// <summary>Путь от коннектора оросителя до первого узла на ветке (врезка, тройник).</summary>
        private static SprinklerPath Walk(FamilyInstance spr, Connector start, OperationBudget budget = null)
        {
            var path = new SprinklerPath { Id = RevitIds.IdOf(spr.Id), Upright = start.CoordinateSystem.BasisZ.Z < -0.5 };
            XYZ origin = start.Origin;
            Connector incoming = start.AllRefs.Cast<Connector>().FirstOrDefault(c => IsPhysical(c) && c.Owner.Id != spr.Id);
            var tokens = new List<string>();
            for (int step = 0; incoming != null && step < 30; step++)
            {
                if (budget?.Expired == true) break;
                Element element = incoming.Owner;
                if (element is MEPCurve pipe && IsPipe(element))
                {
                    if (incoming.ConnectorType == ConnectorType.Curve) { SetHost(path, pipe, origin, "direct_on_pipe"); break; }
                    if (pipe.Location is LocationCurve lc && lc.Curve is Line line)
                    {
                        bool vertical = Math.Abs(line.Direction.Z) > 0.7;
                        double len = ToMm(line.Length);
                        if (vertical) path.VerticalMm += len; else path.HorizontalMm += len;
                        string t = vertical ? "V" : "H";
                        if (tokens.Count == 0 || tokens[tokens.Count - 1] != t) tokens.Add(t);
                    }
                    Connector other = EndConnectors(pipe).FirstOrDefault(c => c.Id != incoming.Id);
                    incoming = other == null ? null : Next(other);
                    if (incoming == null) { path.Junction = other != null && other.IsConnected ? "other" : "open"; break; }
                    continue;
                }
                if (IsPipeFitting(element) && element is FamilyInstance fitting)
                {
                    var ends = EndConnectors(fitting);
                    var onCurve = ends.Select(Next).FirstOrDefault(c => c != null && c.ConnectorType == ConnectorType.Curve);
                    if (onCurve != null) { SetHost(path, onCurve.Owner, origin, "tap"); break; }
                    if (ends.Count >= 3)
                    {
                        Element host = ends.Where(c => c.Id != incoming.Id).Select(Next).Where(c => c != null).Select(c => c.Owner)
                            .OrderByDescending(DnMm).FirstOrDefault();
                        SetHost(path, host, origin, ends.Count >= 4 ? "cross" : "tee");
                        break;
                    }
                    PartType part = PartOf(fitting);
                    if (part == PartType.Elbow) path.Elbows++;
                    if (part == PartType.Cap) { path.Junction = "cap"; break; }
                    Connector out1 = ends.FirstOrDefault(c => c.Id != incoming.Id);
                    incoming = out1 == null ? null : Next(out1);
                    if (incoming == null) { path.Junction = "open"; break; }
                    continue;
                }
                path.Junction = "other";
                break;
            }
            path.Pattern = tokens.Count == 0 ? "none" : string.Join("-", tokens);
            return path;
        }

        internal static IEnumerable<(FamilyInstance Sprinkler, MEPCurve Host, XYZ Axis)> DimensionTargets(
            IEnumerable<FamilyInstance> sprinklers)
        {
            foreach (FamilyInstance sprinkler in sprinklers)
            {
                var connector = EndConnectors(sprinkler).FirstOrDefault(end => end.Domain == Domain.DomainPiping && end.IsConnected);
                var host = connector == null ? null : Walk(sprinkler, connector).Host as MEPCurve;
                var line = (host?.Location as LocationCurve)?.Curve as Line;
                XYZ direction = line?.Direction;
                XYZ projected = direction == null ? null : new XYZ(direction.X, direction.Y, 0);
                yield return (sprinkler, host, projected != null && projected.GetLength() > AxisTolerance
                    ? projected.Normalize() : null);
            }
        }

        private static Connector Next(Connector local)
        {
            if (local == null || !local.IsConnected) return null;
            foreach (Connector c in local.AllRefs)
                if (IsPhysical(c) && c.Owner.Id != local.Owner.Id) return c;
            return null;
        }

        private static void SetHost(SprinklerPath path, Element host, XYZ origin, string junction)
        {
            path.Junction = junction;
            path.Host = host;
            if (!(host is MEPCurve pipe) || !(pipe.Location is LocationCurve lc) || !(lc.Curve is Line line)) return;
            path.HostDnMm = DnMm(host);
            path.Origin = origin;
            path.HostLine = line;
            XYZ a = line.GetEndPoint(0), d = line.Direction;
            XYZ foot = a + d * (origin - a).DotProduct(d);
            path.HostDzMm = ToMm(foot.Z - origin.Z);
            path.LateralMm = ToMm(Horizontal(foot - origin).GetLength());
        }

        private static double DnMm(Element e) =>
            ToMm(e?.get_Parameter(BuiltInParameter.RBS_PIPE_DIAMETER_PARAM)?.AsDouble() ?? 0);

        private static PartType PartOf(FamilyInstance fitting)
        {
            int? value = fitting.Symbol?.Family?.get_Parameter(BuiltInParameter.FAMILY_CONTENT_PART_TYPE)?.AsInteger();
            return value == null ? PartType.Undefined : (PartType)value.Value;
        }

        private static double AngleOf(FamilyInstance fitting)
        {
            Parameter p = fitting.LookupParameter("Угол") ?? fitting.LookupParameter("Angle");
            return p != null && p.StorageType == StorageType.Double ? R(p.AsDouble() * 180 / Math.PI, 1) : double.NaN;
        }

        /// <summary>Компонента ветки: всё, что связано с трубой без прохода через магистраль.</summary>
        private static Branch Collect(Element start, double mainMinDnMm, OperationBudget budget)
        {
            var b = new Branch();
            var queue = new Queue<Element>();
            queue.Enqueue(start);
            b.Elements.Add(RevitIds.IdOf(start.Id));
            while (queue.Count > 0 && b.Elements.Count < 20000)
            {
                if (budget.Expired) break;
                Element e = queue.Dequeue();
                if (IsCategory(e, BuiltInCategory.OST_Sprinklers)) { b.Sprinklers++; continue; }
                if (e is MEPCurve pipe && IsPipe(e))
                {
                    b.Pipes++;
                    b.Dns.Add(R(DnMm(e)));
                    if (pipe.Location is LocationCurve lc && lc.Curve is Line line && Math.Abs(line.Direction.Z) < 0.05)
                    {
                        b.HorizontalMm += ToMm(line.Length);
                        b.Directions.Add(Horizontal(line.Direction).Normalize());
                    }
                }
                else if (e is FamilyInstance f && IsPipeFitting(e))
                {
                    PartType part = PartOf(f);
                    if (part == PartType.Cap) b.Caps++;
                    else if (part == PartType.Elbow) b.ElbowAngles.Add(AngleOf(f));
                    else if (part == PartType.Transition) b.Reducers++;
                    else if (part == PartType.Tee || part == PartType.Cross) b.Tees++;
                    else if (part == PartType.TapPerpendicular || part == PartType.TapAdjustable || part == PartType.SpudPerpendicular || part == PartType.SpudAdjustable) b.Taps++;
                }
                foreach (var pair in PhysicalRefs(ManagerOf(e)))
                {
                    if (budget.Expired) break;
                    Element other = pair.Remote.Owner;
                    if (other == null) continue;
                    if (other is MEPCurve main && IsPipe(other) && DnMm(other) > mainMinDnMm + 0.5)
                    {
                        b.Mains.Add(MainContact(e, pair.Local, main));
                        continue;
                    }
                    if (b.Elements.Add(RevitIds.IdOf(other.Id))) queue.Enqueue(other);
                }
            }
            return b;
        }

        /// <summary>Узел ветки на магистрали: тип узла, угол ветки к магистрали в плане, высота ветки над осью магистрали.</summary>
        private static (string, double, double, bool, double, long) MainContact(Element at, Connector local, MEPCurve main)
        {
            string kind = "direct";
            long fittingId = 0;
            Element branchPipe = at;
            if (at is FamilyInstance f && IsPipeFitting(at))
            {
                PartType part = PartOf(f);
                kind = part == PartType.Tee ? "tee" : part == PartType.Cross ? "cross" : part == PartType.Elbow ? "elbow" :
                    part == PartType.Transition ? "reducer" : "tap";
                fittingId = RevitIds.IdOf(f.Id);
                branchPipe = EndConnectors(f).Where(c => c.Id != local.Id).Select(Next).Where(c => c != null)
                    .Select(c => c.Owner).FirstOrDefault(o => o is MEPCurve && DnMm(o) <= DnMm(main) - 0.5);
            }
            double angle = double.NaN, dz = double.NaN;
            bool riser = false;
            if (main.Location is LocationCurve ml && ml.Curve is Line mainLine && branchPipe is MEPCurve bp && bp.Location is LocationCurve bl && bl.Curve is Line branchLine)
            {
                riser = Math.Abs(branchLine.Direction.Z) > 0.7;
                XYZ md = Horizontal(mainLine.Direction), bd = Horizontal(branchLine.Direction);
                if (!riser && md.GetLength() > 1e-6 && bd.GetLength() > 1e-6)
                    angle = R(Math.Acos(Math.Min(1, Math.Abs(md.Normalize().DotProduct(bd.Normalize())))) * 180 / Math.PI);
                XYZ a = mainLine.GetEndPoint(0), d = mainLine.Direction;
                XYZ near = riser ? (branchLine.GetEndPoint(0).Z > branchLine.GetEndPoint(1).Z ? branchLine.GetEndPoint(0) : branchLine.GetEndPoint(1)) : branchLine.Evaluate(0.5, true);
                XYZ foot = a + d * (near - a).DotProduct(d);
                dz = R(ToMm(near.Z - foot.Z));
            }
            return (kind, angle, dz, riser, R(DnMm(branchPipe)), fittingId);
        }

        private static Dictionary<string, object> Describe(List<SprinklerPath> list, int maxExamples)
        {
            return new Dictionary<string, object>
            {
                ["count"] = list.Count,
                ["patterns"] = Groups(list, x => x.Pattern + (x.Elbows > 0 ? $" ({x.Elbows} отв.)" : ""), x => x.Id, maxExamples),
                ["junction"] = Groups(list, x => x.Junction, x => x.Id, maxExamples),
                ["hostDnMm"] = Groups(list, x => x.HostDnMm.ToString("0"), x => x.Id, 0),
                ["verticalMm"] = Quartiles(list.Select(x => x.VerticalMm)),
                ["horizontalArmMm"] = Quartiles(list.Where(x => x.HorizontalMm > 0).Select(x => x.HorizontalMm)),
                ["hostAboveConnectorMm"] = Quartiles(list.Where(x => x.Host != null).Select(x => x.HostDzMm)),
                ["lateralToHostMm"] = Quartiles(list.Where(x => x.Host != null).Select(x => x.LateralMm)),
                ["lateralBands"] = Groups(list.Where(x => x.Host != null).ToList(), x => Band(x.LateralMm, new[] { 5.0, 50, 150, 300, 600 }), x => x.Id, maxExamples),
            };
        }

        private static Dictionary<string, object> DescribeBranches(List<Branch> branches, int maxExamples)
        {
            var contacts = branches.SelectMany(b => b.Mains.Select(m => (b, m))).ToList();
            return new Dictionary<string, object>
            {
                ["count"] = branches.Count,
                ["sprinklersPerBranch"] = Groups(branches, b => Band(b.Sprinklers, new[] { 1.0, 2, 3, 4, 6, 10, 15, 20, 30 }), b => b.FirstSprinkler, maxExamples),
                ["mainContactsPerBranch"] = Groups(branches, b => b.Mains.Count.ToString(), b => b.FirstSprinkler, maxExamples),
                ["dnCountPerBranch"] = Groups(branches, b => b.Dns.Count.ToString(), b => b.FirstSprinkler, 0),
                ["capsPerBranch"] = Groups(branches, b => b.Caps.ToString(), b => b.FirstSprinkler, 0),
                ["reducersPerBranch"] = Groups(branches, b => b.Reducers.ToString(), b => b.FirstSprinkler, 0),
                ["teesPerBranch"] = Groups(branches, b => b.Tees.ToString(), b => b.FirstSprinkler, 0),
                ["straightInPlan"] = Groups(branches, b => Straight(b) ? "straight" : "with_turns", b => b.FirstSprinkler, maxExamples),
                ["elbowAngles"] = branches.SelectMany(b => b.ElbowAngles).GroupBy(a => double.IsNaN(a) ? "?" : a.ToString("0"))
                    .OrderByDescending(g => g.Count()).Take(10).ToDictionary(g => g.Key, g => (object)g.Count()),
                ["horizontalLengthMm"] = Quartiles(branches.Select(b => b.HorizontalMm)),
                ["mainJoint"] = Groups(contacts, x => x.m.Kind, x => x.m.Fitting, maxExamples),
                ["angleToMainDeg"] = Groups(contacts, x => double.IsNaN(x.m.AngleDeg) ? "riser" : Band(x.m.AngleDeg, new[] { 5.0, 40, 50, 85, 95 }), x => x.m.Fitting, maxExamples),
                ["heightVsMain"] = Groups(contacts, x => x.m.Riser ? (x.m.DzMm >= 0 ? "riser_up" : "riser_down")
                    : Math.Abs(x.m.DzMm) <= 50 ? "same_height" : x.m.DzMm > 0 ? "above" : "below", x => x.m.Fitting, maxExamples),
                ["branchDnAtMainBySprinklers"] = contacts.GroupBy(x => x.m.DnMm).OrderBy(g => g.Key).ToDictionary(g => g.Key.ToString("0"),
                    g => (object)Quartiles(g.Select(x => (double)x.b.Sprinklers))),
            };
        }

        private static bool Straight(Branch b)
        {
            if (b.Directions.Count == 0) return true;
            XYZ d0 = b.Directions[0];
            return b.Directions.All(d => Math.Abs(d.DotProduct(d0)) > 0.996);
        }

        /// <summary>Эмпирическая таблица «Ду участка → оросителей ниже по потоку» по горизонтальным трубам веток.</summary>
        private static Dictionary<string, object> SectionTable(Dictionary<long, Branch> branchOf, Document doc,
            OperationBudget budget, out int remaining)
        {
            var byDn = new Dictionary<double, List<double>>();
            int unresolved = 0;
            var ids = branchOf.Keys.ToList();
            int completed = 0;
            for (; completed < ids.Count && !budget.Expired; completed++)
            {
                long id = ids[completed];
                if (!(doc.GetElement(RevitIds.ToElementId(id)) is MEPCurve pipe) || !IsPipe(pipe)) continue;
                if (!(pipe.Location is LocationCurve lc) || !(lc.Curve is Line line) || Math.Abs(line.Direction.Z) > 0.05) continue;
                double dn = DnMm(pipe);
                var sides = EndConnectors(pipe).TakeWhile(_ => !budget.Expired).Select(c => Side(pipe, c, dn, budget)).ToList();
                if (budget.Expired) break;
                if (sides.Count != 2 || sides.Count(x => x.Larger) != 1) { unresolved++; continue; }
                int down = sides.First(x => !x.Larger).Sprinklers;
                double key = R(dn);
                if (!byDn.TryGetValue(key, out var list)) byDn[key] = list = new List<double>();
                list.Add(down);
            }
            remaining = ids.Count - completed;
            var result = byDn.OrderBy(x => x.Key).ToDictionary(x => x.Key.ToString("0"), x => (object)Quartiles(x.Value));
            result["unresolvedSections"] = unresolved;
            return result;
        }

        private static (bool Larger, int Sprinklers) Side(MEPCurve start, Connector end, double dn, OperationBudget budget)
        {
            bool larger = false;
            int count = 0;
            var seen = new HashSet<long> { RevitIds.IdOf(start.Id) };
            var queue = new Queue<Element>();
            Connector first = Next(end);
            if (first != null && seen.Add(RevitIds.IdOf(first.Owner.Id))) queue.Enqueue(first.Owner);
            int steps = 0;
            while (queue.Count > 0 && ++steps < 3000 && !budget.Expired)
            {
                Element e = queue.Dequeue();
                if (IsCategory(e, BuiltInCategory.OST_Sprinklers)) { count++; continue; }
                if (e is MEPCurve && IsPipe(e) && DnMm(e) > dn + 0.5) { larger = true; continue; }
                foreach (var pair in PhysicalRefs(ManagerOf(e)).TakeWhile(_ => !budget.Expired))
                    if (pair.Remote.Owner != null && seen.Add(RevitIds.IdOf(pair.Remote.Owner.Id))) queue.Enqueue(pair.Remote.Owner);
            }
            return (larger, count);
        }

        private static double R(double v, int digits = 0) => Math.Round(v, digits, MidpointRounding.AwayFromZero);

        private static string Band(double v, double[] edges)
        {
            double lo = 0;
            foreach (double e in edges)
            {
                if (v <= e) return lo == 0 && e == edges[0] ? $"≤{e:0}" : $"{lo:0}–{e:0}";
                lo = e;
            }
            return $">{edges[edges.Length - 1]:0}";
        }

        private static Dictionary<string, object> Groups<T>(IList<T> items, Func<T, string> key, Func<T, long> id, int maxExamples) =>
            items.GroupBy(key).OrderByDescending(g => g.Count()).ToDictionary(g => g.Key, g => maxExamples == 0
                ? (object)g.Count()
                : new Dictionary<string, object> { ["count"] = g.Count(), ["examples"] = g.Select(id).Where(x => x != 0).Distinct().Take(maxExamples).ToList() });

        private static Dictionary<string, object> Quartiles(IEnumerable<double> values)
        {
            var list = values.Where(v => !double.IsNaN(v)).OrderBy(v => v).ToList();
            if (list.Count == 0) return new Dictionary<string, object> { ["n"] = 0 };
            double Q(double p) => list[(int)R(p * (list.Count - 1))];
            return new Dictionary<string, object>
            {
                ["n"] = list.Count,
                ["min"] = R(list[0]), ["q1"] = R(Q(0.25)), ["median"] = R(Q(0.5)),
                ["q3"] = R(Q(0.75)), ["max"] = R(list[list.Count - 1]),
            };
        }
    }
}
