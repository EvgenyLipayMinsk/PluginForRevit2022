using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Plumbing;
using PluginForRevit2022.Core.Clashes;
using static PluginForRevit2022.Core.Piping.PipeGeometry;

namespace PluginForRevit2022.Core.Piping
{
    internal static class PipeBranchResize
    {
        internal sealed class Change
        {
            public BranchWalkResult Branch;
            public int Before, After;
            public double DnMm;
            public string RequiredType;
            public readonly HashSet<(long Source, long? Link, long Element)> ExistingHits = new HashSet<(long, long?, long)>();
            public Dictionary<long, double> OldDiameters = new Dictionary<long, double>();
            public List<object> Clashes = new List<object>();
            public bool OutsideSelection;
            public ObstacleIndex Index;

            public object Describe() => new
            {
                mainIds = Branch.MainIds.OrderBy(x => x).ToArray(),
                before = Before, after = After, dnMm = DnMm,
                pipes = OldDiameters.OrderBy(x => x.Key).Select(x => new { id = x.Key, oldDnMm = x.Value, newDnMm = DnMm }).ToArray(),
                outsideSelection = OutsideSelection,
                clashes = Clashes
            };
        }

        private sealed class BranchPlan
        {
            public BranchWalkResult Branch;
            public List<PlannedAction> Accepted = new List<PlannedAction>();
            public Change Change;
        }

        private static bool IsBranchConnection(PlannedAction action) =>
            action.Type == "drop" || action.Type == "side_branch" || action.Type == "side_run" ||
            action.Type == "stub_extend" || action.Type == "end_connect";

        private static MEPCurve PipeAt(Document doc, long id) =>
            id > 0 ? doc.GetElement(RevitIds.ToElementId(id)) as MEPCurve : null;

        private static double Dn(Element pipe) =>
            ToMm(pipe?.get_Parameter(BuiltInParameter.RBS_PIPE_DIAMETER_PARAM)?.AsDouble() ?? 0);

        private static double AddedLength(PlannedAction action)
        {
            if (action.Type != "side_run") return 0;
            XYZ foot = action.PointB, start = new XYZ(foot.X, foot.Y, action.BranchZ);
            XYZ turn = action.Bend ?? start;
            return ToMm(foot.DistanceTo(start) + start.DistanceTo(turn) + turn.DistanceTo(action.PointA));
        }

        private static bool IsOpenEndConnection(PlannedAction action) =>
            action.Type == "end_connect" || action.Type == "stub_extend";

        private static HashSet<long> AddedSprinklers(IEnumerable<PlannedAction> actions) =>
            new HashSet<long>(actions.SelectMany(a => a.Members ?? new[] { a.Primary }));

        internal static List<object> Prepare(Document doc, PipeNetworkScope scope, ConnectionPlan plan,
            SprinklerConnectParams settings, PipeType newType)
        {
            var results = new List<object>();
            if (settings.Sizing == null) return results;
            var byPipe = new Dictionary<long, BranchPlan>();
            // Трубы с открытым концом, к которым план подключит ороситель: это опуски, а не трубы ветки.
            var plannedHeads = new HashSet<long>(plan.Actions.Where(IsOpenEndConnection).Select(a => a.Secondary));
            var uncheckedActions = new HashSet<PlannedAction>();
            void SkipUnchecked(PlannedAction action, string message)
            {
                uncheckedActions.Add(action);
                plan.RouteParts.Remove(action);
                plan.Remaining += action.Members?.Length ?? 1;
                plan.Skipped.Add(new PlannedSkip { Reason = "time_limit",
                    Ids = (action.Members ?? new[] { action.Primary }).Concat(new[] { action.Secondary }).ToArray(), Message = message });
            }
            foreach (PlannedAction action in plan.Actions.ToArray())
            {
                if (!IsBranchConnection(action)) continue;
                if (plan.TimedOut)
                {
                    SkipUnchecked(action, "Предел времени при проверке Ду существующей ветки.");
                    continue;
                }
                try
                {
                    MEPCurve source = PipeAt(doc, action.Secondary);
                    if (source == null || Dn(source) > settings.MainMinDnMm + 0.5) continue;
                    if (!byPipe.TryGetValue(action.Secondary, out BranchPlan state))
                    {
                        var branch = PipeBranchWalker.Walk(source, settings.MainMinDnMm, plan.Budget,
                            keepStartPipe: action.Type == "side_run", plannedHeads: plannedHeads);
                        state = new BranchPlan { Branch = branch };
                        foreach (long id in branch.NetworkPipeIds) byPipe[id] = state;
                        byPipe[action.Secondary] = state;
                    }
                    if (plan.TimedOut) throw new PlanFailure("time_limit", "Предел времени при обходе существующей ветки.");
                    if (!state.Branch.IsDefined)
                    {
                        string message = UndefinedBranchWarning(action, state.Branch);
                        if (!plan.Warnings.Contains(message)) plan.Warnings.Add(message);
                        continue;
                    }

                    var all = state.Accepted.Concat(new[] { action }).ToArray();
                    HashSet<long> members = AddedSprinklers(all);
                    Change change = Proposal(doc, state.Branch, settings.Sizing, members, all.Sum(AddedLength), plan.Budget, plan.Obstacles);
                    change.OutsideSelection = scope.HasSelection && change.OldDiameters.Keys.Any(id => !scope.SelectedIds.Contains(id));
                    if (change.OldDiameters.Count > 0)
                    {
                        VerifyAccess(doc, change);
                        CheckGrowth(doc, change, plan.ClashOptions, plan.Budget, plan.BranchIndexes);
                    }

                    var replacements = new Dictionary<PlannedAction, PlannedAction>();
                    foreach (var side in all.Where(x => x.Type == "side_run"))
                    {
                        double dn = Math.Max(change.DnMm, Dn(PipeAt(doc, side.Secondary)));
                        if (change.RequiredType != null && !string.Equals(change.RequiredType, newType.Name, StringComparison.OrdinalIgnoreCase))
                            throw new PlanFailure("pipe_type_by_table", $"Для нового отвода нужен тип «{change.RequiredType}».");
                        if (Math.Abs(side.DnMm - dn) <= 0.5) continue;
                        var copy = PipeConnectionPlanner.CopyForSideRunDn(doc, plan, side, newType, dn, out var clashes, out string reason);
                        if (plan.TimedOut) throw new PlanFailure("time_limit", "Предел времени при проверке отвода с новым Ду.");
                        if (copy == null) throw new PlanFailure(reason ?? "clash", "Боковой отвод с новым Ду не прошёл проверку.");
                        copy.PlannedClashes = clashes;
                        replacements.Add(side, copy);
                    }

                    state.Accepted.Clear();
                    foreach (var accepted in all)
                    {
                        if (!replacements.TryGetValue(accepted, out var copy)) { state.Accepted.Add(accepted); continue; }
                        int index = plan.Actions.IndexOf(accepted);
                        plan.RouteParts.Remove(accepted);
                        plan.Actions[index] = copy;
                        state.Accepted.Add(copy);
                    }
                    state.Change = change;
                }
                catch (PlanFailure ex)
                {
                    if (ex.Reason == "time_limit")
                    {
                        SkipUnchecked(action, ex.Message);
                        continue;
                    }
                    plan.Actions.Remove(action);
                    plan.RouteParts.Remove(action);
                    plan.Skipped.Add(new PlannedSkip { Reason = ex.Reason,
                        Ids = (action.Members ?? new[] { action.Primary }).Concat(new[] { action.Secondary }).ToArray(), Message = ex.Message });
                }
            }

            if (uncheckedActions.Count > 0) plan.Actions.RemoveAll(uncheckedActions.Contains);
            foreach (var state in byPipe.Values.Distinct())
            {
                Change change = state.Change;
                if (change == null || change.OldDiameters.Count == 0) continue;
                if (change.OutsideSelection)
                    plan.Warnings.Add($"Увеличение Ду до {change.DnMm:0.##}: трубы существующей ветки за пределами выделения.");
                results.Add(change.Describe());
            }
            return results;
        }

        private static Change Proposal(Document doc, BranchWalkResult branch, BranchSizingTable table,
            HashSet<long> additions, double extraLength, OperationBudget budget, ObstacleIndex index)
        {
            int before = branch.SprinklerIds.Count;
            additions.UnionWith(branch.SprinklerIds);
            var sizing = table.Find(additions.Count, branch.LengthMm + extraLength);
            if (sizing == null) throw new PlanFailure("not_in_sizing_table", $"Нет строки для {additions.Count} оросителей.");
            if (branch.MainIds.Any(id => sizing.DnMm >= Dn(PipeAt(doc, id)) - 0.5))
                throw new PlanFailure("branch_not_smaller", $"Ду ветки {sizing.DnMm:0.##} должен быть меньше Ду магистрали.");

            var change = new Change { Branch = branch, Before = before, After = additions.Count, DnMm = sizing.DnMm, RequiredType = sizing.PipeType, Index = index };
            foreach (long id in branch.PipeIds)
            {
                PlanFailure.CheckTime(budget, "размер трубы ветки", id);
                MEPCurve pipe = PipeAt(doc, id);
                if (pipe == null) throw new PlanFailure("stale_plan", $"Труба ветки {id} больше недоступна.");
                if (Dn(pipe) >= sizing.DnMm - 0.5) continue;
                var type = doc.GetElement(pipe.GetTypeId()) as PipeType;
                if (sizing.PipeType != null && !string.Equals(sizing.PipeType, type?.Name, StringComparison.OrdinalIgnoreCase))
                    throw new PlanFailure("pipe_type_by_table", $"Труба {id}: таблица требует тип «{sizing.PipeType}».");
                if (type == null || !PipeConnectionPlanner.SizeInSegment(doc, type, FromMm(sizing.DnMm)))
                    throw new PlanFailure("size_not_in_segment", $"Труба {id}: Ду {sizing.DnMm:0.##} отсутствует в сегменте.");
                change.OldDiameters.Add(id, Dn(pipe));
            }
            return change;
        }

        private static ElementId[] EditIds(Change change) => change.OldDiameters.Keys.Concat(change.Branch.FittingIds)
            .Distinct().Select(RevitIds.ToElementId).ToArray();

        private static void VerifyAccess(Document doc, Change change)
        {
            var errors = ModelEditAccess.Check(doc, EditIds(change));
            if (errors.Count != 0) throw new PlanFailure("edit_access", string.Join(" ", errors));
        }

        private static double OuterRadius(Document doc, MEPCurve pipe, double dnMm)
        {
            var type = doc.GetElement(pipe.GetTypeId()) as PipeType;
            var rules = type?.RoutingPreferenceManager;
            if (rules != null)
            {
                for (int i = 0; i < rules.GetNumberOfRules(RoutingPreferenceRuleGroupType.Segments); i++)
                {
                    var rule = rules.GetRule(RoutingPreferenceRuleGroupType.Segments, i);
                    if (!(doc.GetElement(rule.MEPPartId) is PipeSegment segment)) continue;
                    var size = segment.GetSizes().FirstOrDefault(x => Math.Abs(ToMm(x.NominalDiameter) - dnMm) < 0.5);
                    if (size != null) return size.OuterDiameter / 2;
                }
            }
            return FromMm(dnMm) / 2;
        }

        private static void CheckGrowth(Document doc, Change change, ClashExecutionOptions options, OperationBudget budget,
            List<ObstacleIndex> branchIndexes)
        {
            var profile = ClashProfile.Read(doc);
            var pipes = new List<MEPCurve>();
            double margin = FromMm(change.DnMm + profile.ClearanceMm);
            foreach (long id in change.OldDiameters.Keys)
            {
                PlanFailure.CheckTime(budget, "границы увеличиваемой ветки", id);
                var pipe = PipeAt(doc, id);
                pipes.Add(pipe);
                margin = Math.Max(margin, OuterRadius(doc, pipe, change.DnMm) + Insulation(doc, pipe) + FromMm(profile.ClearanceMm));
            }
            var bounds = ClashProfileDetection.Bounds(pipes, margin);
            if (bounds == null) throw new PlanFailure("resize_check_incomplete", "Габариты увеличиваемых труб недоступны.");
            if (change.Index == null || !change.Index.Covers(bounds))
            {
                change.Index = branchIndexes.FirstOrDefault(index => index.Covers(bounds));
                if (change.Index == null)
                {
                    var index = ObstacleIndex.Build(doc, profile, bounds, budget);
                    PlanFailure.CheckTime(budget, "индекс препятствий для ветки", RevitIds.IdOf(pipes[0].Id));
                    branchIndexes.Add(index);
                    change.Index = index;
                }
            }
            var excluded = new HashSet<long>(change.Branch.NetworkPipeIds);
            excluded.UnionWith(change.Branch.FittingIds);
            excluded.UnionWith(change.Branch.DropIds);
            excluded.UnionWith(change.Branch.SprinklerIds);
            excluded.UnionWith(change.Branch.MainIds);
            // Коллизии существующих тел считаются «бывшими раньше», как и при записи (VerifyActualClashes).
            foreach (var hit in ExactHits(doc, change, budget))
                change.ExistingHits.Add((hit.source, hit.hit.LinkId, hit.hit.ElementId));
            foreach (MEPCurve pipe in pipes)
            {
                long id = RevitIds.IdOf(pipe.Id);
                PlanFailure.CheckTime(budget, "коллизии при увеличении Ду", id);
                if (!((pipe.Location as LocationCurve)?.Curve is Line axis))
                    throw new PlanFailure("resize_check_incomplete", $"Труба {id}: нужна проверка непрямолинейного участка.");
                double insulation = Insulation(doc, pipe);
                double outer = pipe.get_Parameter(BuiltInParameter.RBS_PIPE_OUTER_DIAMETER)?.AsDouble() ?? 0;
                double before = (outer > 0 ? outer / 2 : OuterRadius(doc, pipe, Dn(pipe))) + insulation;
                double after = OuterRadius(doc, pipe, change.DnMm) + insulation;
                XYZ start = axis.GetEndPoint(0), end = axis.GetEndPoint(1);
                var old = new HashSet<(long?, long)>(change.Index.CheckSegment(start, end, before, excluded, false, budget: budget)
                    .Select(hit => (hit.LinkId, hit.ElementId)));
                foreach (var oldHit in old) change.ExistingHits.Add((id, oldHit.Item1, oldHit.Item2));
                foreach (var hit in change.Index.CheckSegment(start, end, after, excluded, false, budget: budget))
                {
                    PlanFailure.CheckTime(budget, "коллизии при увеличении Ду", id);
                    bool existed = old.Contains((hit.LinkId, hit.ElementId)) ||
                        change.ExistingHits.Contains((id, hit.LinkId, hit.ElementId));
                    var item = hit.ToResult();
                    item["sourceElementId"] = id;
                    item["existedBefore"] = existed;
                    change.Clashes.Add(item);
                    if (!existed && hit.ClashClass == ClashProfile.AvoidConfirm && options?.WallAllowed(hit, change.Index) != true)
                        throw new PlanFailure("needs_wall_confirmation", $"Увеличение Ду трубы {id} пересекает стену {hit.ElementId} (связь {hit.LinkId}).");
                }
                PlanFailure.CheckTime(budget, "коллизии при увеличении Ду", id);
            }
        }

        private static double Insulation(Document doc, MEPCurve pipe) =>
            InsulationLiningBase.GetInsulationIds(doc, pipe.Id)
                .Select(id => (doc.GetElement(id) as PipeInsulation)?.Thickness ?? 0).DefaultIfEmpty().Max();

        private static string UndefinedBranchWarning(PlannedAction action, BranchWalkResult branch) =>
            $"Ду трубы {action.Secondary} оставлен прежним: ветка не определена ({branch.FailureReason}).";

        internal static Change Recheck(Document doc, PlannedAction action, BranchSizingTable table, double mainMinDnMm,
            ObstacleIndex index, ClashExecutionOptions options, OperationBudget budget, List<ObstacleIndex> branchIndexes,
            bool checkGeometry = true, List<string> warnings = null)
        {
            if (table == null || !IsBranchConnection(action)) return null;
            MEPCurve pipe = PipeAt(doc, action.Secondary);
            if (pipe == null || Dn(pipe) > mainMinDnMm + 0.5) return null;
            var heads = IsOpenEndConnection(action) ? new HashSet<long> { action.Secondary } : null;
            var branch = PipeBranchWalker.Walk(pipe, mainMinDnMm, budget, keepStartPipe: action.Type == "side_run", plannedHeads: heads);
            PlanFailure.CheckTime(budget, "обход ветки", action.Secondary);
            if (!branch.IsDefined)
            {
                warnings?.Add(UndefinedBranchWarning(action, branch));
                return null;
            }
            Change change = Proposal(doc, branch, table, AddedSprinklers(new[] { action }), AddedLength(action), budget, index);
            if (change.OldDiameters.Count > 0)
            {
                VerifyAccess(doc, change);
                if (checkGeometry)
                {
                    // CheckGrowth заполняет ExistingHits: точные тела и цилиндр по оси со старым радиусом.
                    CheckGrowth(doc, change, options, budget, branchIndexes);
                }
            }
            return change;
        }

        internal static void RequireAccess(Document doc, Change change)
        {
            if (change == null || change.OldDiameters.Count == 0) return;
            try { ModelEditAccess.Require(doc, EditIds(change)); }
            catch (InvalidOperationException ex) { throw new PlanFailure("edit_access", ex.Message); }
        }

        private static IEnumerable<(long source, ObstacleIndex.Hit hit)> ExactHits(Document doc, Change change, OperationBudget budget)
        {
            if (change.Index == null || change.OldDiameters.Count == 0) yield break;
            var excluded = new HashSet<long>(change.Branch.NetworkPipeIds);
            excluded.UnionWith(change.Branch.FittingIds);
            excluded.UnionWith(change.Branch.DropIds);
            excluded.UnionWith(change.Branch.SprinklerIds);
            excluded.UnionWith(change.Branch.MainIds);
            foreach (ElementId id in EditIds(change))
            {
                PlanFailure.CheckTime(budget, "пересечения тел ветки", RevitIds.IdOf(id));
                Element element = doc.GetElement(id);
                if (element == null) continue;
                foreach (var hit in change.Index.CheckElement(element, excluded, budget: budget))
                {
                    PlanFailure.CheckTime(budget, "пересечения тел ветки", RevitIds.IdOf(id));
                    yield return (RevitIds.IdOf(id), hit);
                }
                PlanFailure.CheckTime(budget, "пересечения тел ветки", RevitIds.IdOf(id));
            }
        }

        internal static List<(long source, ObstacleIndex.Hit hit)> VerifyActualClashes(
            Document doc, Change change, ClashExecutionOptions options, OperationBudget budget)
        {
            var results = new List<(long source, ObstacleIndex.Hit hit)>();
            if (change == null || change.OldDiameters.Count == 0) return results;
            change.Clashes.Clear();
            foreach (var pair in ExactHits(doc, change, budget))
            {
                bool existed = change.ExistingHits.Contains((pair.source, pair.hit.LinkId, pair.hit.ElementId));
                var item = pair.hit.ToResult();
                item["sourceElementId"] = pair.source;
                item["existedBefore"] = existed;
                change.Clashes.Add(item);
                if (existed) continue;
                if (pair.hit.ClashClass == ClashProfile.AvoidConfirm && options?.WallAllowed(pair.hit, change.Index) != true)
                    throw new PlanFailure("needs_wall_confirmation",
                        $"Увеличение Ду элемента {pair.source} пересекает стену {pair.hit.ElementId} (связь {pair.hit.LinkId}).");
                results.Add(pair);
            }
            return results;
        }

        internal static double SideRunDn(Document doc, PlannedAction action, Change change) =>
            Math.Max(change?.DnMm ?? 0, Dn(PipeAt(doc, action.Secondary)));

        private static IEnumerable<long> ConnectedIds(Element element) =>
            PhysicalRefs(ManagerOf(element)).Select(x => RevitIds.IdOf(x.Remote.Owner.Id)).Distinct();

        private static double DistanceToAxis(Line line, XYZ point)
        {
            XYZ first = line.GetEndPoint(0);
            return (point - first).CrossProduct(line.Direction).GetLength();
        }

        internal static bool ShouldResizeConnector(ConnectorType pipeConnector, ConnectorProfileType fittingShape,
            bool pipeGrows) => pipeGrows && pipeConnector == ConnectorType.End && fittingShape == ConnectorProfileType.Round;

        internal static void Apply(Document doc, Change change, OperationBudget budget)
        {
            if (change == null || change.OldDiameters.Count == 0) return;
            var elements = EditIds(change);
            var topology = new Dictionary<ElementId, HashSet<long>>();
            foreach (var id in elements)
            {
                PlanFailure.CheckTime(budget, "связи до увеличения Ду", RevitIds.IdOf(id));
                topology.Add(id, new HashSet<long>(ConnectedIds(doc.GetElement(id))));
            }
            foreach (long id in change.OldDiameters.Keys)
            {
                PlanFailure.CheckTime(budget, "увеличение Ду", id);
                var parameter = PipeAt(doc, id)?.get_Parameter(BuiltInParameter.RBS_PIPE_DIAMETER_PARAM);
                if (parameter == null || parameter.IsReadOnly || !parameter.Set(FromMm(change.DnMm)))
                    throw new PlanFailure("resize_failed", $"Не удалось увеличить Ду трубы {id}.");
            }

            doc.Regenerate();
            foreach (long id in change.Branch.FittingIds)
            {
                PlanFailure.CheckTime(budget, "размер фитинга", id);
                Element fitting = doc.GetElement(RevitIds.ToElementId(id));
                if (fitting == null) throw new PlanFailure("resize_failed", $"Фитинг {id} исчез при смене Ду.");
                var targets = PhysicalRefs(ManagerOf(fitting)).Where(x => ShouldResizeConnector(
                    x.Remote.ConnectorType, x.Local.Shape, change.OldDiameters.ContainsKey(RevitIds.IdOf(x.Remote.Owner.Id))))
                    .Select(x => x.Local).Distinct().ToList();
                foreach (var local in targets)
                    if (Math.Abs(ToMm(2 * local.Radius) - change.DnMm) > 0.5)
                        local.Radius = FromMm(change.DnMm) / 2;
            }

            doc.Regenerate();
            foreach (var pair in topology)
            {
                PlanFailure.CheckTime(budget, "связи после увеличения Ду", RevitIds.IdOf(pair.Key));
                Element element = doc.GetElement(pair.Key);
                long id = RevitIds.IdOf(pair.Key);
                if (element == null || !pair.Value.SetEquals(ConnectedIds(element)) ||
                    (change.OldDiameters.ContainsKey(id) && Math.Abs(Dn(element) - change.DnMm) > 0.5) ||
                    PhysicalRefs(ManagerOf(element)).Any(x => x.Local.Shape == ConnectorProfileType.Round &&
                        x.Remote.Shape == ConnectorProfileType.Round && x.Local.ConnectorType == ConnectorType.End &&
                        x.Remote.ConnectorType == ConnectorType.End && Math.Abs(ToMm(2 * (x.Local.Radius - x.Remote.Radius))) > 0.5))
                    throw new PlanFailure("resize_failed", $"После смены Ду нарушено соединение элемента {id} или изменена топология фитингов.");
            }

            foreach (long id in change.Branch.FittingIds)
            {
                PlanFailure.CheckTime(budget, "положение врезки", id);
                var fitting = doc.GetElement(RevitIds.ToElementId(id));
                var junction = PhysicalRefs(ManagerOf(fitting)).ToList();
                foreach (var host in junction.Where(x => x.Remote.ConnectorType == ConnectorType.Curve && x.Remote.Owner is MEPCurve))
                {
                    var pipe = (MEPCurve)host.Remote.Owner;
                    if (!((pipe.Location as LocationCurve)?.Curve is Line axis)) continue;
                    double radius = (pipe.get_Parameter(BuiltInParameter.RBS_PIPE_OUTER_DIAMETER)?.AsDouble() ?? 0) / 2;
                    if (radius <= 0) radius = FromMm(Dn(pipe)) / 2;
                    if (junction.Any(x => x.Remote.ConnectorType == ConnectorType.End &&
                        x.Remote.Owner is MEPCurve && DistanceToAxis(axis, x.Remote.Origin) < radius * 0.9))
                        throw new PlanFailure("resize_failed", $"Врезка {id} после увеличения Ду находится внутри трубы.");
                }
            }
        }
    }
}
