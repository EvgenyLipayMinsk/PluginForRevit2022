using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using static PluginForRevit2022.Core.Piping.PipeGeometry;

namespace PluginForRevit2022.Core.Piping
{
    internal sealed class PipeRunPoint
    {
        public XYZ Position { get; set; }
        public MEPCurve Pipe { get; set; }
        public int Endpoint { get; set; }
        public Element Fitting { get; set; }
        public IReadOnlyList<MEPCurve> Branches { get; set; }
    }

    internal sealed class PipeRun
    {
        public IReadOnlyList<MEPCurve> Pipes { get; set; }
        public MEPCurve LongestPipe { get; set; }
        public bool IsRiser { get; set; }
        public XYZ Start { get; set; }
        public XYZ End { get; set; }
        /// <summary>Единичное направление на плане, для стояка — XYZ.BasisZ.</summary>
        public XYZ Direction { get; set; }
        public double LengthMm { get; set; }
        public double DnMm { get; set; }
        public IReadOnlyList<PipeRunPoint> Points { get; set; }
    }

    internal sealed class PipeRunSkip
    {
        public IReadOnlyList<long> PipeIds { get; set; }
        public string Reason { get; set; }
    }

    internal sealed class PipeRunPlan
    {
        public IReadOnlyList<PipeRun> Runs { get; set; }
        public IReadOnlyList<PipeRunSkip> Skipped { get; set; }
        /// <summary>Участки короче minLengthMm (они же в Skipped): нужны для ответвлений к приборам, где отсечка по длине не применяется.</summary>
        public IReadOnlyList<PipeRun> ShortRuns { get; set; }
    }

    internal static class PipeRuns
    {
        private sealed class Segment
        {
            public Segment(MEPCurve pipe, Line line)
            {
                Pipe = pipe;
                Id = RevitIds.IdOf(pipe.Id);
                Start = line.GetEndPoint(0);
                End = line.GetEndPoint(1);
                Direction = (End - Start).Normalize();
                Length = line.Length;
                DnMm = (pipe.get_Parameter(BuiltInParameter.RBS_PIPE_DIAMETER_PARAM)?.AsDouble() ?? 0) * MmPerFoot;
            }

            public MEPCurve Pipe { get; }
            public long Id { get; }
            public XYZ Start { get; }
            public XYZ End { get; }
            public XYZ Direction { get; }
            public double Length { get; }
            public double DnMm { get; }
        }

        public static PipeRunPlan Build(Document doc, View view, ICollection<ElementId> selectedIds,
            IEnumerable<string> systems, double minLengthMm = 1000, double minDnMm = 25, bool includeAccessories = false,
            Func<MEPCurve, double, MEPCurve, double, bool> canJoin = null)
        {
            ValidateDistance(minLengthMm, nameof(minLengthMm));
            ValidateDistance(minDnMm, nameof(minDnMm));
            var names = new HashSet<string>((systems ?? Enumerable.Empty<string>())
                .Where(name => !string.IsNullOrWhiteSpace(name)).Select(name => name.Trim()), StringComparer.OrdinalIgnoreCase);
            var collector = selectedIds != null && selectedIds.Count != 0
                ? new FilteredElementCollector(doc, selectedIds)
                : new FilteredElementCollector(doc, view.Id);
            var segments = new List<Segment>();
            var skipped = new List<PipeRunSkip>();
            foreach (var pipe in collector.OfCategory(BuiltInCategory.OST_PipeCurves).WhereElementIsNotElementType()
                .OfType<MEPCurve>().OrderBy(pipe => RevitIds.IdOf(pipe.Id)))
            {
                if (names.Count != 0 && !MatchesSystem(pipe, names)) continue;
                if ((pipe.Location as LocationCurve)?.Curve is Line line && line.IsBound && line.Length > AxisTolerance)
                    segments.Add(new Segment(pipe, line));
                else
                    skipped.Add(new PipeRunSkip { PipeIds = new[] { RevitIds.IdOf(pipe.Id) }, Reason = "unsupported_axis" });
            }

            var byId = segments.ToDictionary(segment => segment.Id);
            var neighbors = segments.ToDictionary(segment => segment.Id, segment => new HashSet<long>());
            var fittingRefs = new Dictionary<long, IReadOnlyList<(Connector Local, Connector Remote)>>();
            var fittings = segments.ToDictionary(segment => segment.Id, segment => new Dictionary<long, (FamilyInstance Fitting, XYZ PipePort)>());
            foreach (var segment in segments)
            {
                foreach (var connector in PhysicalRefs(segment.Pipe.ConnectorManager))
                {
                    if (connector.Remote.Owner is MEPCurve adjacent && IsPipe(adjacent))
                        Join(segment, adjacent);
                    else if (connector.Remote.Owner is FamilyInstance fitting && IsRunFitting(fitting))
                    {
                        fittings[segment.Id][RevitIds.IdOf(fitting.Id)] = (fitting, connector.Local.Origin);
                        if (OnSegmentAxis(segment, connector.Local.Origin) && OnSegmentAxis(segment, connector.Remote.Origin))
                            JoinThroughFittings(segment, fitting);
                    }
                }
            }

            bool IsRunFitting(Element element) => IsPipeFitting(element) || (includeAccessories &&
                element.Category != null && RevitIds.IdOf(element.Category.Id) == (long)BuiltInCategory.OST_PipeAccessory);

            void JoinThroughFittings(Segment segment, FamilyInstance first)
            {
                var visited = new HashSet<long>();
                var pending = new Queue<FamilyInstance>();
                pending.Enqueue(first);
                while (pending.Count != 0)
                {
                    FamilyInstance fitting = pending.Dequeue();
                    long id = RevitIds.IdOf(fitting.Id);
                    if (!visited.Add(id)) continue;
                    if (!fittingRefs.TryGetValue(id, out var attached))
                    {
                        attached = PhysicalRefs(fitting.MEPModel?.ConnectorManager).ToList();
                        fittingRefs.Add(id, attached);
                    }
                    foreach (var connection in attached)
                    {
                        if (!OnSegmentAxis(segment, connection.Local.Origin) || !OnSegmentAxis(segment, connection.Remote.Origin))
                            continue;
                        if (connection.Remote.Owner is MEPCurve adjacent && IsPipe(adjacent)) Join(segment, adjacent);
                        else if (connection.Remote.Owner is FamilyInstance next && IsRunFitting(next)) pending.Enqueue(next);
                    }
                }
            }

            void Join(Segment segment, MEPCurve adjacent)
            {
                long id = RevitIds.IdOf(adjacent.Id);
                if (id == segment.Id || !byId.TryGetValue(id, out var other) || !Coaxial(segment, other)) return;
                if (canJoin != null && !canJoin(segment.Pipe, segment.DnMm, other.Pipe, other.DnMm)) return;
                neighbors[segment.Id].Add(id);
                neighbors[id].Add(segment.Id);
            }

            var runs = new List<PipeRun>();
            var shortRuns = new List<PipeRun>();
            var seen = new HashSet<long>();
            foreach (var segment in segments)
            {
                if (!seen.Add(segment.Id)) continue;
                var members = new List<Segment>();
                var queue = new Queue<long>();
                queue.Enqueue(segment.Id);
                while (queue.Count != 0)
                {
                    long id = queue.Dequeue();
                    members.Add(byId[id]);
                    foreach (long neighbor in neighbors[id].OrderBy(value => value))
                        if (seen.Add(neighbor)) queue.Enqueue(neighbor);
                }

                PipeRun run = CreateRun(members, fittings);
                string reason = run.LengthMm + 1e-6 < minLengthMm ? "short" : run.DnMm + 1e-6 < minDnMm ? "small_dn" : null;
                if (run.LengthMm + 1e-6 < minLengthMm) shortRuns.Add(run);
                if (reason == null)
                    runs.Add(run);
                else
                    skipped.Add(new PipeRunSkip { PipeIds = members.Select(item => item.Id).OrderBy(id => id).ToList(), Reason = reason });
            }
            return new PipeRunPlan { Runs = runs, Skipped = skipped, ShortRuns = shortRuns };
        }

        private static PipeRun CreateRun(List<Segment> members, Dictionary<long, Dictionary<long, (FamilyInstance Fitting, XYZ PipePort)>> fittings)
        {
            var longest = members.OrderByDescending(member => member.Length).ThenBy(member => member.Id).First();
            XYZ axis = longest.Direction;
            XYZ horizontal = new XYZ(axis.X, axis.Y, 0);
            bool isRiser = horizontal.GetLength() < AngularTolerance;
            if (isRiser ? axis.Z < 0 : Math.Abs(axis.X) > AngularTolerance ? axis.X < 0 : axis.Y < 0) axis = -axis;
            XYZ origin = longest.Start;
            double Along(XYZ position) => (position - origin).DotProduct(axis);
            XYZ OnAxis(XYZ position) => origin + axis * Along(position);

            var endpoints = members.SelectMany(member => new[]
            {
                new PipeRunPoint { Position = member.Start, Pipe = member.Pipe, Endpoint = 0 },
                new PipeRunPoint { Position = member.End, Pipe = member.Pipe, Endpoint = 1 },
            }).OrderBy(point => Along(point.Position)).ToList();
            var first = endpoints[0];
            var last = endpoints[endpoints.Count - 1];
            double begin = Along(first.Position), end = Along(last.Position);
            var memberIds = new HashSet<long>(members.Select(member => member.Id));
            var branches = new List<PipeRunPoint>();
            if (!isRiser)
            {
                foreach (long fittingId in members.SelectMany(member => fittings[member.Id].Keys).Distinct().OrderBy(id => id))
                {
                    var ports = members.Where(member => fittings[member.Id].ContainsKey(fittingId))
                        .Select(member => (Member: member, Attachment: fittings[member.Id][fittingId])).ToList();
                    FamilyInstance fitting = ports[0].Attachment.Fitting;
                    var offAxis = PhysicalRefs(fitting.MEPModel?.ConnectorManager).Select(connection => connection.Remote.Owner)
                        .OfType<MEPCurve>().Where(pipe => IsPipe(pipe) && !memberIds.Contains(RevitIds.IdOf(pipe.Id)) &&
                            (pipe.Location as LocationCurve)?.Curve is Line branch &&
                            branch.Direction.CrossProduct(axis).GetLength() > AngularTolerance)
                        .GroupBy(pipe => RevitIds.IdOf(pipe.Id)).Select(group => group.First()).OrderBy(pipe => RevitIds.IdOf(pipe.Id)).ToList();
                    if (offAxis.Count == 0 || !(fitting.Location is LocationPoint location)) continue;

                    var attachment = ports.OrderBy(port => port.Attachment.PipePort.DistanceTo(location.Point)).First();
                    double portPosition = Along(attachment.Attachment.PipePort);
                    XYZ center = OnAxis(location.Point);
                    var pointAtFitting = new PipeRunPoint
                    {
                        Position = center, Pipe = attachment.Member.Pipe, Endpoint = -1,
                        Fitting = fitting, Branches = offAxis
                    };
                    foreach (var endpoint in endpoints.Where(point => point.Pipe.Id == attachment.Member.Pipe.Id))
                        if (endpoint.Position.DistanceTo(attachment.Attachment.PipePort) <= AxisTolerance)
                            pointAtFitting.Endpoint = endpoint.Endpoint;
                    if (pointAtFitting.Endpoint >= 0 && Math.Abs(portPosition - begin) <= AxisTolerance) first = pointAtFitting;
                    else if (pointAtFitting.Endpoint >= 0 && Math.Abs(portPosition - end) <= AxisTolerance) last = pointAtFitting;
                    else if (Along(center) > begin + AxisTolerance && Along(center) < end - AxisTolerance) branches.Add(pointAtFitting);
                }
            }

            var points = new[] { first }.Concat(branches.OrderBy(point => Along(point.Position))).Concat(new[] { last }).ToList();
            return new PipeRun
            {
                Pipes = members.OrderBy(member => Math.Min(Along(member.Start), Along(member.End))).ThenBy(member => member.Id)
                    .Select(member => member.Pipe).ToList(),
                LongestPipe = longest.Pipe,
                IsRiser = isRiser,
                Start = OnAxis(first.Position),
                End = OnAxis(last.Position),
                Direction = isRiser ? XYZ.BasisZ : new XYZ(axis.X, axis.Y, 0).Normalize(),
                LengthMm = Math.Abs(Along(last.Position) - Along(first.Position)) * MmPerFoot,
                // Для перехода отсечку определяет наименьший номинальный диаметр участка.
                DnMm = members.Min(member => member.DnMm),
                Points = points,
            };
        }

        private static bool IsDevice(Element element) =>
            element.Category != null && RevitCompat.PipeDeviceCategories.Any(category => IsCategory(element, category));

        /// <summary>
        /// Ответвления к прибору: участки одной системы и DN, соединённые между собой через фитинги и арматуру без тройников
        /// (в фитинге не больше двух физических коннекторов) и ведущие ровно к одному прибору. Нужен хотя бы один участок короче
        /// minLengthMm (иначе обычная группировка); сама отсечка по длине к ответвлению не применяется, по DN — применяется.
        /// </summary>
        /// <summary>
        /// Участок продолжает соосный участок другого DN (между ними переход): на нём меняется диаметр.
        /// Допуск стыка — 300 мм (длина перехода), бокового смещения — 50 мм.
        /// </summary>
        public static bool ChangesDn(PipeRun run, IEnumerable<PipeRun> others)
        {
            if (run.IsRiser) return false;
            var different = others.Where(other => Math.Abs(other.DnMm - run.DnMm) > 0.001).ToList();
            return ContinuesAt(run, run.Start, different) || ContinuesAt(run, run.End, different);
        }

        /// <summary>Продолжается ли труба на плане за точкой end: рядом (300 мм) начинается другой соосный участок, например после перехода DN.</summary>
        public static bool ContinuesAt(PipeRun run, XYZ end, IEnumerable<PipeRun> others)
        {
            if (run.IsRiser) return false;
            const double gap = 300 / MmPerFoot, lateral = 50 / MmPerFoot;
            XYZ Flat(XYZ point) => new XYZ(point.X, point.Y, 0);
            XYZ direction = Flat(run.Direction);
            if (direction.GetLength() < 1e-9) return false;
            direction = direction.Normalize();
            XYZ mine = Flat(end);
            foreach (PipeRun other in others)
            {
                if (other == run || other.IsRiser) continue;
                XYZ otherDirection = Flat(other.Direction);
                if (otherDirection.GetLength() < 1e-9 || Math.Abs(direction.CrossProduct(otherDirection.Normalize()).Z) > 1e-3) continue;
                foreach (XYZ theirs in new[] { Flat(other.Start), Flat(other.End) })
                {
                    XYZ delta = theirs - mine;
                    if (Math.Abs(delta.DotProduct(direction)) <= gap && Math.Abs(delta.CrossProduct(direction).Z) <= lateral) return true;
                }
            }
            return false;
        }

        public static IReadOnlyList<IReadOnlyList<PipeRun>> DeviceBranches(IEnumerable<PipeRun> candidates, double minLengthMm, double minDnMm)
        {
            var list = candidates.Where(run => run.DnMm + 1e-6 >= minDnMm).ToList();
            var runOf = new Dictionary<long, PipeRun>();
            foreach (PipeRun run in list) foreach (MEPCurve pipe in run.Pipes) runOf[RevitIds.IdOf(pipe.Id)] = run;
            var parent = list.ToDictionary(run => run, run => run);
            PipeRun Find(PipeRun run)
            {
                while (parent[run] != run) { parent[run] = parent[parent[run]]; run = parent[run]; }
                return run;
            }
            void Union(PipeRun a, PipeRun b) { PipeRun ra = Find(a), rb = Find(b); if (ra != rb) parent[ra] = rb; }
            var devices = new Dictionary<PipeRun, HashSet<long>>();

            void Walk(PipeRun run, FamilyInstance fitting, HashSet<long> visited)
            {
                if (!visited.Add(RevitIds.IdOf(fitting.Id))) return;
                ConnectorManager manager = fitting.MEPModel?.ConnectorManager;
                if (manager == null) return;
                int ports = 0;
                foreach (Connector connector in manager.Connectors) if (IsPhysical(connector)) ports++;
                if (ports >= 3) return; // тройник и крестовина разрывают ответвление
                foreach (var connection in PhysicalRefs(manager))
                    Reach(run, connection.Remote.Owner, visited);
            }

            void Reach(PipeRun run, Element owner, HashSet<long> visited)
            {
                if (IsPipe(owner)) { if (runOf.TryGetValue(RevitIds.IdOf(owner.Id), out PipeRun other)) Union(run, other); }
                else if (owner is FamilyInstance family)
                {
                    if (IsPipeFitting(family) || IsCategory(family, BuiltInCategory.OST_PipeAccessory)) Walk(run, family, visited);
                    else if (IsDevice(family))
                    {
                        if (!devices.TryGetValue(run, out var set)) devices[run] = set = new HashSet<long>();
                        set.Add(RevitIds.IdOf(family.Id));
                    }
                }
            }

            foreach (PipeRun run in list)
                foreach (MEPCurve pipe in run.Pipes)
                    foreach (var connection in PhysicalRefs(pipe.ConnectorManager))
                        Reach(run, connection.Remote.Owner, new HashSet<long> { RevitIds.IdOf(pipe.Id) });

            var result = new List<IReadOnlyList<PipeRun>>();
            foreach (var component in list.GroupBy(Find))
            {
                var members = component.ToList();
                var deviceIds = new HashSet<long>(members.Where(devices.ContainsKey).SelectMany(run => devices[run]));
                bool anyShort = members.Any(run => run.LengthMm + 1e-6 < minLengthMm);
                bool uniform = members.All(run => Math.Abs(run.DnMm - members[0].DnMm) <= 0.001 &&
                    string.Equals(SystemKey(run), SystemKey(members[0]), StringComparison.OrdinalIgnoreCase));
                if (deviceIds.Count == 1 && anyShort && uniform) result.Add(members);
            }
            return result;
        }

        /// <summary>
        /// Объединяет участки, соосные на плане и разделённые только перепадом высоты (отвод вниз и обратно):
        /// одна ветка спринклеров с «нырком» на плане — одна линия, и размер ей нужен один. Объединяются участки
        /// одного ключа (профиля) и DN, с поперечным смещением осей не больше lateralMaxFt и зазором вдоль не больше gapMaxFt.
        /// Возвращает новый участок для каждой объединённой группы и исходный — для остальных; members — состав.
        /// </summary>
        public static List<PipeRun> MergePlanCollinear(IReadOnlyList<PipeRun> runs, Func<PipeRun, string> key,
            double gapMaxFt, double lateralMaxFt, out Dictionary<PipeRun, IReadOnlyList<PipeRun>> members)
        {
            XYZ Flat(XYZ p) => new XYZ(p.X, p.Y, 0);
            var parent = Enumerable.Range(0, runs.Count).ToArray();
            int Find(int i) { while (parent[i] != i) i = parent[i] = parent[parent[i]]; return i; }
            for (int i = 0; i < runs.Count; i++)
            for (int j = i + 1; j < runs.Count; j++)
            {
                PipeRun a = runs[i], b = runs[j];
                if (a.IsRiser || b.IsRiser || Math.Abs(a.DnMm - b.DnMm) > 0.5) continue;
                if (!string.Equals(key(a), key(b), StringComparison.OrdinalIgnoreCase)) continue;
                XYZ along = Flat(a.Direction);
                if (along.GetLength() < 1e-6) continue;
                along = along.Normalize();
                if (Flat(b.Direction).CrossProduct(along).GetLength() > 1e-3) continue;
                XYZ across = XYZ.BasisZ.CrossProduct(along);
                if (Math.Abs(Flat(b.Start - a.Start).DotProduct(across)) > lateralMaxFt) continue;
                double a0 = Math.Min(a.Start.DotProduct(along), a.End.DotProduct(along));
                double a1 = Math.Max(a.Start.DotProduct(along), a.End.DotProduct(along));
                double b0 = Math.Min(b.Start.DotProduct(along), b.End.DotProduct(along));
                double b1 = Math.Max(b.Start.DotProduct(along), b.End.DotProduct(along));
                double gap = Math.Max(b0 - a1, a0 - b1);
                if (gap < -lateralMaxFt || gap > gapMaxFt) continue;
                parent[Find(i)] = Find(j);
            }
            members = new Dictionary<PipeRun, IReadOnlyList<PipeRun>>();
            var result = new List<PipeRun>();
            foreach (var group in Enumerable.Range(0, runs.Count).GroupBy(Find))
            {
                var parts = group.Select(i => runs[i]).ToList();
                if (parts.Count == 1) { result.Add(parts[0]); continue; }
                XYZ along = Flat(parts.OrderByDescending(run => run.LengthMm).First().Direction).Normalize();
                var ordered = parts.OrderBy(run => Math.Min(run.Start.DotProduct(along), run.End.DotProduct(along))).ToList();
                XYZ start = ordered.SelectMany(run => new[] { run.Start, run.End }).OrderBy(p => p.DotProduct(along)).First();
                XYZ end = ordered.SelectMany(run => new[] { run.Start, run.End }).OrderBy(p => p.DotProduct(along)).Last();
                var merged = new PipeRun
                {
                    Pipes = ordered.SelectMany(run => run.Pipes).ToList(),
                    LongestPipe = ordered.OrderByDescending(run => run.LengthMm).First().LongestPipe,
                    IsRiser = false,
                    Start = start,
                    End = end,
                    Direction = along,
                    LengthMm = Math.Abs((end - start).DotProduct(along)) * MmPerFoot,
                    DnMm = ordered[0].DnMm,
                    Points = ordered.SelectMany(run => run.Points ?? Array.Empty<PipeRunPoint>()).ToList(),
                };
                members[merged] = ordered;
                result.Add(merged);
            }
            return result;
        }

        public static IReadOnlyList<PipeRun> LongitudinalRepresentatives(IEnumerable<PipeRun> runs, double parallelMaxMm) =>
            Groups(runs, parallelMaxMm, sameDn: true, minOverlapRatio: 0.7).Select(group => group[0]).ToList();

        public static IReadOnlyList<IReadOnlyList<PipeRun>> TransverseGroups(IEnumerable<PipeRun> runs, double groupGapMm) =>
            Groups(runs, groupGapMm, sameDn: false, minOverlapRatio: 0);

        /// <summary>Группы одной марки: та же система и DN, близкие в плане и по высоте, перекрытие проекций не меньше 70%. Стояки не входят.</summary>
        public static IReadOnlyList<IReadOnlyList<PipeRun>> TagGroups(IEnumerable<PipeRun> runs, double maxMm, double heightMm)
        {
            ValidateDistance(heightMm, nameof(heightMm));
            return Groups(runs, maxMm, sameDn: true, minOverlapRatio: 0.7, extra: (a, b) =>
                string.Equals(SystemKey(a), SystemKey(b), StringComparison.OrdinalIgnoreCase) &&
                Math.Abs((a.Start.Z + a.End.Z) - (b.Start.Z + b.End.Z)) / 2 * MmPerFoot <= heightMm + 1e-6);
        }

        private static string SystemKey(PipeRun run)
        {
            MEPCurve pipe = run.LongestPipe;
            string abbreviation = pipe.get_Parameter(BuiltInParameter.RBS_SYSTEM_ABBREVIATION_PARAM)?.AsString();
            return string.IsNullOrWhiteSpace(abbreviation) ? pipe.MEPSystem?.Name ?? "" : abbreviation.Trim();
        }

        private static IReadOnlyList<IReadOnlyList<PipeRun>> Groups(IEnumerable<PipeRun> runs, double gapMm, bool sameDn,
            double minOverlapRatio, Func<PipeRun, PipeRun, bool> extra = null)
        {
            ValidateDistance(gapMm, nameof(gapMm));
            var all = runs.Where(run => !run.IsRiser).OrderByDescending(run => run.LengthMm)
                .ThenBy(run => RevitIds.IdOf(run.LongestPipe.Id)).ToList();
            var groups = new List<IReadOnlyList<PipeRun>>();
            var remaining = new HashSet<PipeRun>(all);
            foreach (var first in all)
            {
                if (!remaining.Remove(first)) continue;
                var group = new List<PipeRun> { first };
                for (int index = 0; index < group.Count; index++)
                {
                    PipeRun current = group[index];
                    foreach (var candidate in all)
                    {
                        if (!remaining.Contains(candidate) || (sameDn && Math.Abs(candidate.DnMm - current.DnMm) > 0.001) ||
                            !ParallelNeighbors(current, candidate, gapMm, minOverlapRatio) ||
                            (extra != null && !extra(current, candidate))) continue;
                        remaining.Remove(candidate);
                        group.Add(candidate);
                    }
                }
                groups.Add(group);
            }
            return groups;
        }

        /// <summary>Синус угла, до которого трубы в плане считаются параллельными при группировке (0.5°).</summary>
        private const double PlanParallelSin = 0.0087;

        internal static bool ParallelNeighbors(PipeRun first, PipeRun second, double gapMm, double minOverlapRatio)
        {
            // Соседство в плане: трубы, нарисованные с отклонением в сотые доли градуса (в модели встречается 0.008°),
            // на чертеже параллельны. Строгий допуск AngularTolerance здесь разбивал группы — до 0.5° считаем параллельными.
            XYZ a = new XYZ(first.Direction.X, first.Direction.Y, 0), b = new XYZ(second.Direction.X, second.Direction.Y, 0);
            if (a.GetLength() < AxisTolerance || b.GetLength() < AxisTolerance ||
                Math.Abs(a.Normalize().CrossProduct(b.Normalize()).Z) > PlanParallelSin) return false;
            XYZ perpendicular = XYZ.BasisZ.CrossProduct(first.Direction);
            double separation = Math.Abs((second.Start - first.Start).DotProduct(perpendicular));
            if (separation * MmPerFoot > gapMm) return false;
            double firstEnd = (first.End - first.Start).DotProduct(first.Direction);
            double secondStart = (second.Start - first.Start).DotProduct(first.Direction);
            double secondEnd = (second.End - first.Start).DotProduct(first.Direction);
            double overlap = Math.Min(firstEnd, Math.Max(secondStart, secondEnd)) - Math.Max(0, Math.Min(secondStart, secondEnd));
            double shorter = Math.Min(Math.Abs(firstEnd), Math.Abs(secondEnd - secondStart));
            return overlap > AxisTolerance && overlap + 1e-9 >= shorter * minOverlapRatio;
        }

        private static bool Coaxial(Segment first, Segment second) =>
            first.Direction.CrossProduct(second.Direction).GetLength() <= AngularTolerance &&
            OnSegmentAxis(first, second.Start);

        private static bool OnSegmentAxis(Segment segment, XYZ point) => OnAxis(segment.Start, segment.Direction, point);

    }
}
