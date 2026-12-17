using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Plumbing;
using PluginForRevit2022.Core.Clashes;
using static PluginForRevit2022.Core.Piping.PipeGeometry;

namespace PluginForRevit2022.Core.Piping
{
    internal static partial class PipeConnectionPlanner
    {
        private static bool IsBlockedWall(ConnectionPlan plan, ObstacleIndex.Hit hit) =>
            hit.ClashClass == "avoid_confirm" && !plan.ClashOptions.WallAllowed(hit, plan.Obstacles);

        internal sealed class PlannedPart
        {
            public XYZ Start, End;
            public double Radius;

            public bool Vertical => Math.Abs(Start.X - End.X) < 1e-8 && Math.Abs(Start.Y - End.Y) < 1e-8;
        }

        internal sealed class HeightBlock
        {
            public XYZ Anchor;
            public double Height, Radius;
            public ObstacleIndex.Hit Obstacle;
        }

        internal sealed class VariantCheck
        {
            public PlannedAction Action;
            public List<ObstacleIndex.Hit> Hits;
            public bool Pruned;
        }

        private static bool IsPruned(PlannedPart part, HeightBlock block, double height)
        {
            if (!part.Vertical || Math.Abs(part.Radius - block.Radius) > 1e-8) return false;
            XYZ anchor = Math.Abs(part.Start.Z - height) < 1e-8 ? part.End :
                Math.Abs(part.End.Z - height) < 1e-8 ? part.Start : null;
            return anchor != null && anchor.DistanceTo(block.Anchor) < 1e-8 &&
                PipeConnectionMath.BlocksFarther(anchor.Z, block.Height, height);
        }

        private static void RememberBlock(PlannedPart part, PlannedAction action, ObstacleIndex.Hit obstacle, List<HeightBlock> blocks)
        {
            if (!part.Vertical || obstacle.ClashClass != "avoid" || action.Members == null) return;
            XYZ anchor = Math.Abs(part.Start.Z - action.BranchZ) < 1e-8 ? part.End :
                Math.Abs(part.End.Z - action.BranchZ) < 1e-8 ? part.Start : null;
            if (anchor == null) return;
            blocks.Add(new HeightBlock { Anchor = anchor, Radius = part.Radius, Height = action.BranchZ, Obstacle = obstacle });
        }

        private static bool Overlap(PlannedPart first, PlannedPart second, double clearance)
        {
            XYZ a = first.Start, b = first.End, c = second.Start, d = second.End;
            double combined = first.Radius + second.Radius + clearance;
            if (Math.Max(a.X, b.X) + combined < Math.Min(c.X, d.X) || Math.Max(c.X, d.X) + combined < Math.Min(a.X, b.X) ||
                Math.Max(a.Y, b.Y) + combined < Math.Min(c.Y, d.Y) || Math.Max(c.Y, d.Y) + combined < Math.Min(a.Y, b.Y) ||
                Math.Max(a.Z, b.Z) + combined < Math.Min(c.Z, d.Z) || Math.Max(c.Z, d.Z) + combined < Math.Min(a.Z, b.Z)) return false;
            return PipeConnectionMath.SegmentDistanceSquared(a.X, a.Y, a.Z, b.X, b.Y, b.Z, c.X, c.Y, c.Z, d.X, d.Y, d.Z) <
                combined * combined;
        }

        private static List<ObstacleIndex.Hit> CheckVariant(Document doc, ConnectionPlan plan, PlannedAction action, PipeType pipeType,
            out bool pruned, bool includeClearance = true, List<HeightBlock> blocks = null, bool allowPrune = false,
            ISet<PlannedAction> excludedActions = null)
        {
            var excluded = new HashSet<long>((action.Members ?? new[] { action.Primary })
                .Concat(new[] { action.Secondary, action.Cap, action.ShiftBranch, action.ShiftFitting, action.ShiftCap }));
            var excludedLinks = new HashSet<(long linkId, long elementId)>();
            ClashProfileDetection.AddHosts(doc, action.Members ?? new[] { action.Primary }, excluded, excludedLinks);
            if (action.Type == "coaxial_join" || action.Type == "elbow_corner" || action.Type == "jog" ||
                action.Type == "riser_to_main" || action.Type == "stub_extend" || action.Type == "end_connect")
            {
                foreach (long id in new[] { action.Primary, action.Secondary })
                {
                    if (id > 0 && doc.GetElement(RevitIds.ToElementId(id)) is Element pipe && IsPipe(pipe))
                        excluded.UnionWith(ClashOperations.ConnectedThroughFitting(pipe));
                }
            }

            var geometry = PartsOf(doc, action, pipeType, plan);
            var hits = new List<ObstacleIndex.Hit>();
            pruned = false;
            if (allowPrune && blocks != null)
            {
                var cause = blocks.FirstOrDefault(b => geometry.Any(part => IsPruned(part, b, action.BranchZ)));
                if (cause != null)
                {
                    pruned = true;
                    hits.Add(cause.Obstacle);
                    return hits;
                }
            }

            foreach (var part in geometry)
            {
                if (plan.TimedOut) break;
                if (plan.Obstacles == null) continue;
                var found = plan.Obstacles.CheckSegment(part.Start, part.End, part.Radius, excluded, includeClearance, excludedLinks, plan.Budget);
                hits.AddRange(found);
                if (blocks != null && part.Vertical && found.Any(x => x.ClashClass == "avoid"))
                {
                    // Отсекаем дальние высоты только по настоящему пересечению: сближение ближе зазора
                    // на одной высоте не значит, что дальше препятствие задето.
                    var real = includeClearance
                        ? new HashSet<(long?, long)>(plan.Obstacles.CheckSegment(part.Start, part.End, part.Radius, excluded, false,
                            excludedLinks, plan.Budget).Select(x => (x.LinkId, x.ElementId)))
                        : null;
                    foreach (var hit in found)
                        if (real == null || real.Contains((hit.LinkId, hit.ElementId))) RememberBlock(part, action, hit, blocks);
                }
            }
            if (includeClearance)
            {
                double clearance = FromMm(plan.Obstacles?.ClearanceMm ?? 30);
                foreach (var earlier in plan.Actions.Concat(plan.TemporaryActions))
                {
                    if (plan.TimedOut) break;
                    if (earlier == action || excludedActions?.Contains(earlier) == true) continue;
                    PlannedPart contact = PartsOf(doc, earlier, pipeType, plan).FirstOrDefault(old =>
                        geometry.Any(part => Overlap(part, old, clearance)));
                    if (contact == null) continue;
                    hits.Add(new ObstacleIndex.Hit
                    {
                        ElementId = earlier.Primary, ClashClass = "avoid", LinkName = null,
                        Min = new XYZ(Math.Min(contact.Start.X, contact.End.X), Math.Min(contact.Start.Y, contact.End.Y), Math.Min(contact.Start.Z, contact.End.Z)),
                        Max = new XYZ(Math.Max(contact.Start.X, contact.End.X), Math.Max(contact.Start.Y, contact.End.Y), Math.Max(contact.Start.Z, contact.End.Z)),
                        PlannedConnection = true
                    });
                }
            }
            return hits.GroupBy(x => (x.LinkId, x.ElementId, x.PlannedConnection)).Select(group => group.First()).ToList();
        }

        private static List<PlannedPart> PartsOf(Document doc, PlannedAction action, PipeType pipeType, ConnectionPlan plan)
        {
            if (plan.RouteParts.TryGetValue(action, out var cached)) return cached;
            var parts = new List<PlannedPart>();
            void Segment(XYZ a, XYZ b, double radius)
            {
                if (a == null || b == null || a.DistanceTo(b) < 1e-6) return;
                parts.Add(new PlannedPart { Start = a, End = b, Radius = radius });
            }

            Element ElementOf(long id) => id > 0 ? doc.GetElement(RevitIds.ToElementId(id)) : null;
            Connector SprinklerConnector(Element sprinkler, XYZ near) => sprinkler == null ? null : FindOpen(sprinkler, near);

            double Radius(Element source, double nominal)
            {
                double outer = source?.get_Parameter(BuiltInParameter.RBS_PIPE_OUTER_DIAMETER)?.AsDouble() ?? 0;
                if (outer > 0 && source is Pipe pipe)
                    return outer / 2 + InsulationLiningBase.GetInsulationIds(doc, pipe.Id)
                        .Select(id => (doc.GetElement(id) as PipeInsulation)?.Thickness ?? 0).DefaultIfEmpty().Max();
                if (pipeType != null)
                {
                    var rules = pipeType.RoutingPreferenceManager;
                    for (int i = 0; i < rules.GetNumberOfRules(RoutingPreferenceRuleGroupType.Segments); i++)
                    {
                        var rule = rules.GetRule(RoutingPreferenceRuleGroupType.Segments, i);
                        if (!(doc.GetElement(rule.MEPPartId) is PipeSegment sizeTable)) continue;
                        var size = sizeTable.GetSizes().FirstOrDefault(x => Math.Abs(x.NominalDiameter - nominal) < FromMm(0.5));
                        if (size != null) return size.OuterDiameter / 2;
                    }
                }
                return nominal / 2;
            }

            if (action.Members != null && action.Members.Length > 0)
            {
                var supplies = action.Members.Select(id => SprinklerConnector(ElementOf(id), action.PointA)).ToList();
                XYZ foot = action.PointB;
                XYZ start = new XYZ(foot.X, foot.Y, action.BranchZ);
                XYZ turn = action.Bend ?? start;
                XYZ end = action.PointA;
                double radius = Radius(null, FromMm(action.DnMm));
                Segment(foot, start, radius);
                Segment(start, turn, radius);
                Segment(turn, end, radius);
                XYZ direction = Horizontal(end - turn).Normalize();
                foreach (Connector connector in supplies.Where(x => x != null))
                {
                    XYZ point = connector.Origin;
                    XYZ station = turn + direction * Horizontal(point - turn).DotProduct(direction);
                    double dropRadius = Radius(null, connector.Radius * 2);
                    if (action.OffsetMembers.Contains(RevitIds.IdOf(connector.Owner.Id)))
                    {
                        XYZ el = new XYZ(point.X, point.Y, station.Z);
                        Segment(station, el, dropRadius);
                        Segment(el, point, dropRadius);
                    }
                    else Segment(station, point, dropRadius);
                }
            }
            else
            {
                XYZ a = action.PointA, b = action.PointB;
                Element primary = ElementOf(action.Primary), secondary = ElementOf(action.Secondary);
                Connector sprinkler = primary is FamilyInstance ? SprinklerConnector(primary, a) : null;
                Line axis = (primary?.Location as LocationCurve)?.Curve as Line;
                Line target = (secondary?.Location as LocationCurve)?.Curve as Line;
                double radius = Radius(primary, FromMm(action.DnMm));
                XYZ outward = axis != null && a != null
                    ? axis.Direction * (a.DistanceTo(axis.GetEndPoint(0)) < a.DistanceTo(axis.GetEndPoint(1)) ? -1 : 1)
                    : null;
                switch (action.Type)
                {
                    case "stub_extend":
                        if (sprinkler != null)
                        {
                            if (action.Variant == "elbow") Segment(a, b, Radius(secondary, FromMm(action.DnMm)));
                            Segment(action.Variant == "elbow" ? b : a, sprinkler.Origin, radius);
                        }
                        break;
                    case "drop":
                        Segment(a, action.HasShift ? b + action.ShiftVector : b, radius);
                        break;
                    case "riser_to_main":
                        XYZ corner = new XYZ(b.X, b.Y, a.Z);
                        Segment(a, corner, radius);
                        Segment(corner, b, radius);
                        break;
                    case "side_branch":
                        XYZ offset = new XYZ(a.X, a.Y, b.Z);
                        Segment(b, offset, radius);
                        Segment(offset, a, radius);
                        break;
                    case "jog":
                        if (outward != null)
                        {
                            XYZ half = outward * ((b - a).DotProduct(outward) / 2);
                            Segment(a, a + half, radius);
                            Segment(a + half, b - half, radius);
                            Segment(b - half, b, radius);
                        }
                        break;
                    case "elbow_corner":
                        if (outward != null && target != null &&
                            LineLine(a, outward, target.GetEndPoint(0), target.Direction, out double t, out double u))
                        {
                            XYZ x = (a + outward * t + target.GetEndPoint(0) + target.Direction * u) / 2;
                            Segment(a, x, radius);
                            Segment(b, x, radius);
                        }
                        break;
                    case "tee":
                        if (outward != null && target != null &&
                            LineLine(a, outward, target.GetEndPoint(0), target.Direction, out double t1, out _))
                            Segment(a, a + outward * t1, radius);
                        break;
                    default:
                        Segment(a, b, radius);
                        break;
                }
            }
            plan.RouteParts[action] = parts;
            return parts;
        }

        private static int MeasureVariant(Document doc, ConnectionPlan plan, PlannedAction action, PipeType type,
            List<HeightBlock> blocks = null, bool allowPrune = false, ISet<PlannedAction> excludedActions = null,
            bool log = true)
        {
            if (plan.TimedOut) return int.MaxValue;
            var hits = CheckVariant(doc, plan, action, type, out bool pruned, true, blocks, allowPrune, excludedActions);
            if (plan.TimedOut) return int.MaxValue;
            int rank;
            if (pruned) rank = 2;
            else if (action.Type == "side_run" && hits.Any(x => x.PlannedConnection)) rank = 4;
            else if (hits.Any(x => IsBlockedWall(plan, x)) &&
                CheckVariant(doc, plan, action, type, out _, false).Any(x => IsBlockedWall(plan, x))) rank = 3;
            else if (hits.Any(x => x.ClashClass == "avoid" || x.ClashClass == "avoid_confirm")) rank = 2;
            else rank = hits.Any(x => x.ClashClass == "prefer") ? 1 : 0;
            if (plan.TimedOut) return int.MaxValue;
            // При равном ранге «ближе зазора» лучше настоящего пересечения тел.
            action.ClashClearanceOnly = rank == 2 && !pruned &&
                !CheckVariant(doc, plan, action, type, out _, false).Any(x => x.ClashClass == "avoid" || x.ClashClass == "avoid_confirm");
            if (plan.TimedOut) return int.MaxValue;
            action.PlannedClashes = hits.Select(x => (object)x.ToResult()).ToList();
            action.ClashRank = rank;
            if (log) plan.VariantChecks.Add(new VariantCheck { Action = action, Hits = hits, Pruned = pruned });
            return rank;
        }

        private static void SummarizeVariants(ConnectionPlan plan)
        {
            var selected = new HashSet<PlannedAction>(plan.Actions);
            if (plan.Verbose)
            {
                foreach (var check in plan.VariantChecks)
                {
                    var action = check.Action;
                    plan.ClashVariantTried.Add(new
                    {
                        type = action.Type, elementId = action.Primary, targetId = action.Secondary,
                        riseMm = action.DeviationMm, branchElevationMm = Elevation(action),
                        clashes = action.PlannedClashes, pruned = check.Pruned, selected = selected.Contains(action)
                    });
                }
                return;
            }

            foreach (var group in plan.VariantChecks.GroupBy(x => string.Join(",", x.Action.Members ?? new[] { x.Action.Primary })))
            {
                var checkedVariants = group.ToList();
                // Высоты, где препятствие задето проверкой, отдельно от отсечённых без проверки:
                // min..max по всем вариантам выглядел как сплошной запрет.
                var blockers = checkedVariants.SelectMany(x => x.Hits.Select(hit => (hit, height: Elevation(x.Action), x.Pruned)))
                    .GroupBy(x => (x.hit.LinkId, x.hit.ElementId, x.hit.PlannedConnection, x.hit.ClashClass))
                    .Select(g => new
                    {
                        elementId = g.Key.ElementId, linkId = g.Key.LinkId, linkName = g.First().hit.LinkName,
                        clashClass = g.Key.ClashClass, plannedConnection = g.Key.PlannedConnection,
                        fromElevationMm = g.Min(x => x.height), toElevationMm = g.Max(x => x.height),
                        hitElevationsMm = g.Where(x => !x.Pruned && x.height.HasValue)
                            .Select(x => Math.Round(x.height.Value, 1, MidpointRounding.AwayFromZero)).Distinct().OrderBy(x => x).ToList(),
                        prunedCount = g.Count(x => x.Pruned)
                    }).ToList();
                plan.ClashVariantTried.Add(new
                {
                    elementIds = checkedVariants[0].Action.Members ?? new[] { checkedVariants[0].Action.Primary },
                    checkedCount = checkedVariants.Count(x => !x.Pruned), prunedCount = checkedVariants.Count(x => x.Pruned),
                    obstacles = blockers,
                    selected = checkedVariants.Where(x => selected.Contains(x.Action)).Select(x => new
                    {
                        type = x.Action.Type, targetId = x.Action.Secondary, branchElevationMm = Elevation(x.Action)
                    }).ToList()
                });
            }
        }

        private static double? Elevation(PlannedAction action) => action.Members == null ? (double?)null : ToMm(action.BranchZ);

        // Порядок вариантов: на магистрали, ниже, выше. В каждом направлении — ближайшая допустимая высота.
        private static IEnumerable<double> CandidateElevations(Document doc, PlannedAction current, RowOption row,
            SprinklerConnectParams settings, ConnectionPlan plan, List<ObstacleIndex.Hit> hits)
        {
            double axis = current.PointB.Z;
            double max = FromMm(settings.HeightMaxMm);
            double clearance = FromMm((plan.Obstacles?.ClearanceMm ?? 30) + current.DnMm / 2 + 5);
            double minRiser = row.Main.Radius + doc.Application.ShortCurveTolerance + FromMm(2);
            double low = axis - max, high = axis + max;
            if (current.Upright)
                high = Math.Min(high, row.Members.Min(x => x.Point.Z) - FromMm(settings.UprightDropMm));
            else
                low = Math.Max(low, row.Members.Max(x => x.Point.Z) + FromMm(settings.BranchRiseMinMm));
            var candidates = new List<double> { axis, low, high, axis - minRiser, axis + minRiser, current.BranchZ };
            foreach (var hit in hits)
            {
                candidates.Add(hit.Min.Z - clearance);
                candidates.Add(hit.Max.Z + clearance);
            }

            // Проверяем промежутки между препятствиями, отсутствовавшими на исходной высоте.
            double step = FromMm(25);
            for (double offset = minRiser; offset <= max; offset += step)
            {
                candidates.Add(axis - offset);
                candidates.Add(axis + offset);
            }
            return candidates.Where(z => z >= low - 1e-8 && z <= high + 1e-8 &&
                    (Math.Abs(z - axis) < 1e-8 || Math.Abs(z - axis) >= minRiser))
                .GroupBy(z => Math.Round(ToMm(z), 2, MidpointRounding.AwayFromZero)).Select(x => x.First())
                .OrderBy(z => z == axis ? 0 : z < axis ? 1 : 2).ThenBy(z => Math.Abs(axis - z));
        }

        private sealed class BranchChoice
        {
            public ConnectionPlan Trial;
            public PlannedSkip Rejected;
            public int Rank = int.MaxValue;
            public bool ClearanceOnly => Rank == 2 && Trial?.Actions.Count > 0 && Trial.Actions.All(x => x.ClashClearanceOnly);
        }

        /// <summary>Лучше по рангу коллизий; при ранге 2 вариант с одним нарушением зазора лучше пересечения.</summary>
        private static bool Better(BranchChoice candidate, BranchChoice best) =>
            candidate.Rank < best.Rank || (candidate.Rank == best.Rank && candidate.ClearanceOnly && !best.ClearanceOnly);

        private static BranchChoice ChooseBranch(Document doc, RowOption row, SprinklerConnectParams p, PipeType pipeType,
            FamilySymbol tap, ConnectionPlan plan, ISet<PlannedAction> excludedActions = null)
        {
            BranchChoice Trial(double? height)
            {
                var fit = new ConnectionPlan();
                var skip = AddBranch(doc, row, p, pipeType, tap, fit, height);
                return new BranchChoice { Trial = fit, Rejected = skip };
            }

            var original = Trial(null);
            var baseline = original.Trial.Actions.SingleOrDefault();
            if (baseline == null) return original;

            var blocks = new List<HeightBlock>();
            original.Rank = MeasureVariant(doc, plan, baseline, pipeType, blocks, excludedActions: excludedActions);
            if (original.Rank == int.MaxValue) return new BranchChoice { Trial = new ConnectionPlan() };
            // Исходный прямой вариант без коллизий не требует перебора высот.
            if (original.Rank == 0 && Math.Abs(baseline.DeviationMm) < 1e-8) return original;

            BranchChoice best = original;
            var accepted = new List<BranchChoice> { original };
            var hits = plan.VariantChecks.Last().Hits;
            foreach (double height in CandidateElevations(doc, baseline, row, p, plan, hits))
            {
                if (plan.TimedOut) break;
                if (Math.Abs(height - baseline.BranchZ) < 1e-8) continue;
                if (best.Rank == 0 && Math.Abs(best.Trial.Actions[0].DeviationMm) < 1e-8) break;

                BranchChoice candidate = Trial(height);
                var action = candidate.Trial.Actions.SingleOrDefault();
                if (action == null) continue;
                candidate.Rank = MeasureVariant(doc, plan, action, pipeType, blocks,
                    best.Rank < 3 && action.Type != "side_run", excludedActions);
                if (candidate.Rank == int.MaxValue) break;

                if (Better(candidate, best) && plan.ClashOptions.AvoidClashes) best = candidate;
                if (candidate.Rank < 3 && !plan.VariantChecks.Last().Pruned) accepted.Add(candidate);
                if (best.Rank == 0 && accepted.Count(x => x.Rank == 0) >= 4) break;
            }

            var chosen = best.Trial.Actions.SingleOrDefault();
            if (chosen != null && best.Rank < 3 && Math.Abs(chosen.DeviationMm) >= 1e-8)
                chosen.AlternativeHeights = accepted.Where(x => x != best && x.Rank <= best.Rank).Take(3)
                    .Select(x => x.Trial.Actions[0]).ToList();
            return best;
        }

        internal static PlannedAction CopyForSideRunDn(Document doc, ConnectionPlan plan, PlannedAction original,
            PipeType type, double dn, out List<object> clashes, out string reason)
        {
            clashes = null;
            reason = null;
            if (plan.TimedOut) { reason = "time_limit"; return null; }
            if (!SizeInSegment(doc, type, FromMm(dn))) { reason = "size_not_in_segment"; return null; }

            var excluded = new HashSet<PlannedAction> { original };
            PlannedAction Check(PlannedAction source, out string failure)
            {
                failure = null;
                if ((source.Bend != null && !HasElbow(doc, type, FromMm(dn), source.BendAngleDeg)) ||
                    (Math.Abs(source.DeviationMm) > 1e-8 && !HasElbow(doc, type, FromMm(dn), 90)))
                {
                    failure = "no_routing_fitting";
                    return null;
                }
                var resized = source.Copy();
                resized.DnMm = dn;
                resized.AlternativeHeights = null;
                int rank = MeasureVariant(doc, plan, resized, type, excludedActions: excluded, log: false);
                plan.RouteParts.Remove(resized);
                if (rank == int.MaxValue) failure = "time_limit";
                else if (rank == 4) failure = "planned_connection_clash";
                else if (rank == 3) failure = "needs_wall_confirmation";
                return resized;
            }

            var chosen = Check(original, out reason);
            clashes = chosen?.PlannedClashes;
            if (reason != null || chosen == null) return null;
            if (original.AlternativeHeights?.Count > 0)
            {
                chosen.AlternativeHeights = new List<PlannedAction>();
                foreach (var alternate in original.AlternativeHeights)
                {
                    if (plan.TimedOut) break;
                    var resized = Check(alternate, out string failure);
                    if (failure == null && resized != null && resized.ClashRank <= chosen.ClashRank)
                        chosen.AlternativeHeights.Add(resized);
                }
            }
            return chosen;
        }

        private static void MergeBranchChoice(ConnectionPlan plan, BranchChoice choice, int limit)
        {
            plan.Skipped.AddRange(choice.Trial.Skipped);
            foreach (var action in choice.Trial.Actions)
            {
                if (choice.Rank == 3) SkipWall(plan, action);
                else if (plan.Actions.Count < limit) plan.Actions.Add(action);
                else
                {
                    plan.Remaining++;
                    plan.Skipped.Add(new PlannedSkip { Reason = "limit", Ids = action.Members, Message = "Достигнут maxConnections." });
                }
            }
        }

        private static BranchChoice ChooseSingleBranch(Document doc, List<RowOption> ranked, SprinklerConnectParams p,
            PipeType pipeType, FamilySymbol tap, ConnectionPlan plan)
        {
            BranchChoice best = ChooseBranch(doc, ranked[0], p, pipeType, tap, plan);
            if (!plan.ClashOptions.AvoidClashes || best.Rank == int.MaxValue) return best;
            for (int i = 1; i < ranked.Count && best.Rank > 0 && !plan.TimedOut; i++)
            {
                BranchChoice candidate = ChooseBranch(doc, ranked[i], p, pipeType, tap, plan);
                if (Better(candidate, best)) best = candidate;
            }
            return best;
        }

        private static BranchChoice ChooseDirectGroup(Document doc, PipeNetworkScope scope, RowOption row,
            SprinklerConnectParams p, PipeType type, FamilySymbol tap, ConnectionPlan plan)
        {
            var combined = new BranchChoice { Trial = new ConnectionPlan(), Rank = 0 };
            int start = plan.TemporaryActions.Count;
            try
            {
                foreach (var member in row.Members)
                {
                    if (plan.TimedOut) break;
                    var candidates = MainBranchOptions(scope, member, p);
                    if (candidates.Count == 0)
                    {
                        combined.Trial.Skipped.Add(new PlannedSkip { Reason = "no_candidate", Ids = new[] { member.Id },
                            Message = "Нет подходящей магистрали для ветки оросителя." });
                        combined.Rank = int.MaxValue;
                        continue;
                    }
                    if (candidates.Count >= 2 && candidates[1].First - candidates[0].First <= AmbiguityRatio * candidates[1].First)
                    {
                        combined.Trial.Skipped.Add(new PlannedSkip { Reason = "ambiguous",
                            Ids = new[] { member.Id, candidates[0].Main.Id, candidates[1].Main.Id },
                            Message = "Две магистрали на близком расстоянии." });
                        combined.Rank = int.MaxValue;
                        continue;
                    }
                    var individual = ChooseSingleBranch(doc, candidates, p, type, tap, plan);
                    combined.Rank = Math.Max(combined.Rank, individual.Rank);
                    combined.Trial.Skipped.AddRange(individual.Trial.Skipped);
                    foreach (var action in individual.Trial.Actions)
                    {
                        if (individual.Rank == 3) SkipWall(combined.Trial, action);
                        else
                        {
                            combined.Trial.Actions.Add(action);
                            plan.TemporaryActions.Add(action);
                        }
                    }
                }
            }
            finally { plan.TemporaryActions.RemoveRange(start, plan.TemporaryActions.Count - start); }
            return combined;
        }

        private static PlannedSkip AddRowVariant(Document doc, PipeNetworkScope scope, RowOption row, SprinklerConnectParams p,
            PipeType type, FamilySymbol tap, ConnectionPlan plan, bool ownFirst)
        {
            if (plan.Obstacles == null) return AddBranch(doc, row, p, type, tap, plan);
            BranchChoice first = ownFirst ? ChooseDirectGroup(doc, scope, row, p, type, tap, plan) :
                ChooseBranch(doc, row, p, type, tap, plan);
            if (first.Rejected != null) return first.Rejected;
            if (plan.ClashOptions.AvoidClashes && first.Rank > 0 && first.Rank != int.MaxValue)
            {
                BranchChoice alternative = ownFirst ? ChooseBranch(doc, row, p, type, tap, plan) :
                    ChooseDirectGroup(doc, scope, row, p, type, tap, plan);
                if (Better(alternative, first)) first = alternative;
            }
            if (ownFirst && first.Trial.Actions.Count > 0 && first.Trial.Actions.All(x => x.Members.Length == 1))
            {
                // Проверка стен сделана отдельно для каждого оросителя, при этом другие врезки годны.
                first.Rank = 0;
            }
            MergeBranchChoice(plan, first, p.MaxConnections);
            return null;
        }

        private static PlannedAction SelectCheckedAction(Document doc, ConnectionPlan plan, PlannedAction original,
            PipeType type, Func<IEnumerable<PlannedAction>> alternatives, bool rejectWall = true)
        {
            if (plan.Obstacles == null) return original;
            int rank = MeasureVariant(doc, plan, original, type);
            PlannedAction chosen = original;
            if (rank != 0 && plan.ClashOptions.AvoidClashes)
            {
                foreach (PlannedAction alternate in alternatives())
                {
                    if (plan.TimedOut) break;
                    if (alternate == null) continue;
                    int alternateRank = MeasureVariant(doc, plan, alternate, type);
                    if (alternateRank >= rank) continue;
                    chosen = alternate;
                    rank = alternateRank;
                    if (rank == 0) break;
                }
            }
            if (plan.TimedOut) return null;
            if (rank != 3 || !rejectWall) return chosen;
            SkipWall(plan, original);
            return null;
        }

        private static bool AddCheckedAction(Document doc, ConnectionPlan plan, PlannedAction action, PipeType type)
        {
            if (plan.TimedOut) return false;
            if (plan.Obstacles != null && MeasureVariant(doc, plan, action, type) == 3)
            {
                SkipWall(plan, action);
                return false;
            }
            if (plan.TimedOut) return false;
            plan.Actions.Add(action);
            return true;
        }

        private static void SkipWall(ConnectionPlan plan, PlannedAction action)
        {
            plan.Skipped.Add(new PlannedSkip
            {
                Reason = "needs_wall_confirmation",
                Ids = (action.Members ?? new[] { action.Primary }).Concat(new[] { action.Secondary }).ToArray(),
                Message = "Нужно подтвердить пересечение несущей стены КЖ. Идентификаторы препятствий указаны в clashes.",
                Clashes = action.PlannedClashes
            });
        }
    }
}

