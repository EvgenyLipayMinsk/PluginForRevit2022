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
    /// <summary>Точки входа MCP: diagnose_pipe_connections, connect_pipes, connect_sprinklers.</summary>
    internal static class PipeConnectionOperations
    {
        internal static Dictionary<string, object> Diagnose(UIDocument uiDoc, string viewValue, IEnumerable<string> systems,
            double searchMm, int maxItems, double stubMaxMm, double levelToleranceMm, double mainMinDnMm = 80,
            double timeLimitSec = OperationBudget.DefaultTimeLimitSec, int maxElements = OperationBudget.DefaultMaxElements)
        {
            var budget = new OperationBudget(timeLimitSec);
            Document doc = uiDoc.Document;
            ValidateDistance(searchMm, nameof(searchMm));
            ValidateDistance(stubMaxMm, nameof(stubMaxMm));
            ValidateDistance(levelToleranceMm, nameof(levelToleranceMm));
            if (maxItems < 0) throw new ArgumentException("maxItems не может быть отрицательным.");
            View view = OpsCommon.ViewOrActive(doc, viewValue);
            var scope = PipeNetworkScope.Build(doc, view, uiDoc.Selection.GetElementIds(), systems, budget, maxElements: maxElements);
            if (scope.SelectionRequest != null) return scope.SelectionRequest;
            ValidateDistance(mainMinDnMm, nameof(mainMinDnMm));
            return PipeConnectionDiagnostics.Run(doc, scope, searchMm, maxItems, stubMaxMm, levelToleranceMm, mainMinDnMm: mainMinDnMm,
                sizing: BranchSizing.Read(doc), budget: budget);
        }

        internal static Dictionary<string, object> ConnectPipes(UIDocument uiDoc, string viewValue, IEnumerable<string> systems,
            string pipeTypeName, PipeConnectParams p, bool dryRun, bool selectSkipped, ClashExecutionOptions clashes = null,
            double timeLimitSec = OperationBudget.DefaultTimeLimitSec, bool verbose = false, int maxElements = OperationBudget.DefaultMaxElements)
        {
            var budget = new OperationBudget(timeLimitSec);
            Document doc = uiDoc.Document;
            ValidateDistance(p.PipeGapMm, "pipeGapMm");
            ValidateDistance(p.CornerMaxMm, "cornerMaxMm");
            ValidateDistance(p.LevelToleranceMm, "levelToleranceMm");
            ValidateDistance(p.JogMaxMm, "jogMaxMm");
            ValidateDistance(p.HeightMaxMm, "heightMaxMm");
            RequireLimit(p.MaxConnections);
            View view = OpsCommon.ViewOrActive(doc, viewValue);
            var needs = ResolvePipeType(doc, pipeTypeName, out PipeType pipeType);
            if (needs != null) return needs;

            var scope = PipeNetworkScope.Build(doc, view, uiDoc.Selection.GetElementIds(), systems, budget, connections: true, maxElements: maxElements);
            if (scope.SelectionRequest != null) return scope.SelectionRequest;
            if (scope.RequiresSelection) return NeedsSelection(view, dryRun);
            clashes = clashes ?? new ClashExecutionOptions();
            ObstacleIndex obstacles = BuildIndex(doc, scope, Math.Max(Math.Max(p.PipeGapMm, p.CornerMaxMm), Math.Max(p.JogMaxMm, p.HeightMaxMm)), budget);
            ConnectionPlan plan = PipeConnectionPlanner.PlanPipes(doc, scope, p, obstacles, clashes, budget, verbose);
            return Finish(uiDoc, doc, view, scope, plan, pipeType, dryRun, selectSkipped, "AerBIM: соединение труб", obstacles, clashes);
        }

        internal static Dictionary<string, object> ConnectSprinklers(UIDocument uiDoc, string viewValue, IEnumerable<string> systems,
            string pipeTypeName, SprinklerConnectParams p, bool dryRun, bool selectSkipped, ClashExecutionOptions clashes = null,
            double timeLimitSec = OperationBudget.DefaultTimeLimitSec, bool verbose = false, int maxElements = OperationBudget.DefaultMaxElements)
        {
            var budget = new OperationBudget(timeLimitSec);
            Document doc = uiDoc.Document;
            ValidateDistance(p.SearchMm, "sprinklerSearchMm");
            ValidateDistance(p.AlignMm, "alignToleranceMm");
            ValidateDistance(p.ShiftMaxMm, "shiftMaxMm");
            ValidateDistance(p.StubMaxMm, "stubMaxMm");
            ValidateDistance(p.MainMinDnMm, "mainMinDnMm");
            ValidateDistance(p.BranchDnMm, "branchDnMm");
            ValidateDistance(p.UprightDropMm, "uprightDropMm");
            ValidateDistance(p.BranchRiseMinMm, "branchRiseMinMm");
            ValidateDistance(p.BranchLegMinMm, "branchLegMinMm");
            ValidateDistance(p.OffsetMaxMm, "offsetMaxMm");
            ValidateDistance(p.BranchRiseMm, "branchRiseMm");
            ValidateDistance(p.CapTailMm, "capTailMm");
            ValidateDistance(p.HeightMaxMm, "heightMaxMm");
            ValidateDistance(p.RowToleranceMm, "rowToleranceMm");
            ValidateDistance(p.RowGapMaxMm, "rowGapMaxMm");
            ValidateDistance(p.RowHeightMaxMm, "rowHeightMaxMm");
            if (p.TapMode != "perpendicular" && p.TapMode != "along_row")
                throw new ArgumentException("tapMode должен быть perpendicular или along_row.");
            RequireLimit(p.MaxConnections);
            View view = OpsCommon.ViewOrActive(doc, viewValue);
            var needs = ResolvePipeType(doc, pipeTypeName, out PipeType pipeType);
            if (needs != null) return needs;

            var scope = PipeNetworkScope.Build(doc, view, uiDoc.Selection.GetElementIds(), systems, budget, connections: true, maxElements: maxElements);
            if (scope.SelectionRequest != null) return scope.SelectionRequest;
            if (scope.RequiresSelection) return NeedsSelection(view, dryRun);
            p.Sizing = BranchSizing.Read(doc);
            clashes = clashes ?? new ClashExecutionOptions();
            double search = Math.Max(Math.Max(p.SearchMm, p.HeightMaxMm), Math.Max(p.OffsetMaxMm, p.OwnTapMaxMm));
            ObstacleIndex obstacles = BuildIndex(doc, scope, search + p.CapTailMm, budget);
            ConnectionPlan plan = PipeConnectionPlanner.PlanSprinklers(doc, scope, p, pipeType, obstacles, clashes, budget, verbose);
            return Finish(uiDoc, doc, view, scope, plan, pipeType, dryRun, selectSkipped, "AerBIM: подключение сплинклеров", obstacles, clashes, p);
        }

        private static Dictionary<string, object> NeedsSelection(View view, bool dryRun) => new Dictionary<string, object>
        {
            ["view"] = view.Name,
            ["dryRun"] = dryRun,
            ["needsSelection"] = true,
            ["summary"] = "У активного вида нет уровня. Выделите трубы или оросители нужного участка.",
        };

        private static ObstacleIndex BuildIndex(Document doc, PipeNetworkScope scope, double searchMm, OperationBudget budget)
        {
            if (budget.Expired) return null;
            var profile = ClashProfile.Read(doc);
            IEnumerable<Element> sources = scope.HasSelection
                ? scope.SelectedIds.Select(id => doc.GetElement(RevitIds.ToElementId(id)))
                : scope.Pipes.Where(x => x.Fire).Select(x => (Element)x.Pipe).Concat(scope.Sprinklers);
            Outline bounds = ClashProfileDetection.Bounds(sources.TakeWhile(_ => !budget.Expired), FromMm(searchMm + profile.ClearanceMm));
            return bounds == null ? null : ObstacleIndex.Build(doc, profile, bounds, budget);
        }

        private static void RequireLimit(int value)
        {
            if (value < 1) throw new ArgumentException("maxConnections должен быть не меньше 1.");
        }

        /// <summary>Возвращает needsInput, если тип не задан; иначе null и найденный тип.</summary>
        private static Dictionary<string, object> ResolvePipeType(Document doc, string name, out PipeType type)
        {
            type = null;
            var types = new FilteredElementCollector(doc).OfClass(typeof(PipeType)).Cast<PipeType>()
                .OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ThenBy(x => RevitIds.IdOf(x.Id)).ToList();
            if (string.IsNullOrWhiteSpace(name))
            {
                return new Dictionary<string, object>
                {
                    ["needsInput"] = "pipeType",
                    ["pipeTypes"] = types.Select(x =>
                    {
                        RoutingInfo r = PipeConnectionPlanner.RoutingOf(x);
                        return new Dictionary<string, object>
                        {
                            ["name"] = x.Name,
                            ["id"] = RevitIds.IdOf(x.Id),
                            ["elbow"] = r.Elbow,
                            ["tee_or_takeoff"] = r.Junction,
                            ["preferredJunction"] = r.PreferredJunction.ToString(),
                            ["union"] = r.Union,
                            ["transition"] = r.Transition,
                        };
                    }).ToList(),
                    ["summary"] = "Укажите pipeType: тип труб для новых отрезков. Фитинги Revit подбирает по настройкам маршрутизации типа.",
                };
            }
            string trimmed = name.Trim();
            var matches = types.Where(x => string.Equals(x.Name, trimmed, StringComparison.OrdinalIgnoreCase) ||
                RevitIds.IdOf(x.Id).ToString() == trimmed).Take(2).ToList();
            if (matches.Count == 0) throw new ArgumentException($"Тип трубы «{name}» не найден.");
            if (matches.Count > 1) throw new ArgumentException($"Тип трубы «{name}» неоднозначен. Укажите id.");
            type = matches[0];
            return null;
        }

        private static Dictionary<string, object> Finish(UIDocument uiDoc, Document doc, View view, PipeNetworkScope scope, ConnectionPlan plan,
            PipeType pipeType, bool dryRun, bool selectSkipped, string transactionName, ObstacleIndex obstacles, ClashExecutionOptions clashes, SprinklerConnectParams settings = null)
        {
            var resizes = settings == null ? new List<object>() : PipeBranchResize.Prepare(doc, scope, plan, settings, pipeType);
            var warnings = new List<string>(plan.Warnings);
            var result = new Dictionary<string, object>
            {
                ["view"] = view.Name,
                ["dryRun"] = dryRun,
                ["pipeType"] = pipeType.Name,
                ["selection"] = scope.HasSelection,
                ["sourcesIncomplete"] = scope.SourcesIncomplete,
                ["planned"] = plan.Actions.Select(action => Describe(doc, action, warnings)).ToList(),
                ["resizes"] = resizes,
                ["openEnds"] = plan.Actions.SelectMany(a => a.OpenEnds ?? Array.Empty<long>()).Distinct().ToList(),
                ["skippedRows"] = plan.SkippedRows.Select(DescribeSkip).ToList(),
                ["clashVariantTried"] = plan.ClashVariantTried,
                ["avoidClashes"] = clashes.AvoidClashes,
                ["branchShifts"] = plan.Actions.Where(x => x.HasShift).Select(x => new Dictionary<string, object>
                {
                    ["branchId"] = x.ShiftBranch,
                    ["fittingId"] = x.ShiftFitting,
                    ["capId"] = x.ShiftCap == 0 ? null : (object)x.ShiftCap,
                    ["vectorMm"] = Mm(x.ShiftVector),
                    ["forSprinkler"] = x.Primary,
                }).ToList(),
            };
            var skipped = new List<PlannedSkip>(plan.Skipped);
            if (scope.Uncollected > 0)
                skipped.Add(new PlannedSkip { Reason = "time_limit", Ids = Array.Empty<long>(),
                    Message = $"Сбор элементов прерван. Не обработано {scope.Uncollected}." });
            var reportedClashes = dryRun ? plan.Actions.SelectMany(x => x.PlannedClashes ?? new List<object>()).ToList()
                : new List<object>();
            int remaining = plan.Remaining + scope.Uncollected;
            bool timedOut = plan.TimedOut;
            result["annotations"] = new List<object>();
            result["appliedHeights"] = new List<object>();

            if (!dryRun && plan.Actions.Count > 0)
            {
                ExecutionResult run = PipeConnectionExecutor.Execute(doc, plan, pipeType, transactionName, view, obstacles, clashes, settings, scope.HasSelection ? scope.SelectedIds : null);
                skipped.AddRange(run.Failed);
                warnings.AddRange(run.Warnings);
                result["created"] = run.Created;
                result["createdTotal"] = run.Created.Values.Sum();
                result["newElements"] = run.NewElements.Distinct().ToList();
                result["highlighted"] = run.Highlighted;
                result["annotations"] = run.Annotations;
                result["appliedHeights"] = run.AppliedHeights;
                result["resizes"] = run.Resizes;
                timedOut |= run.TimedOut;
                remaining += run.Remaining;
                reportedClashes.AddRange(run.Clashes);
                if (run.Error != null)
                {
                    result["error"] = run.Error;
                    warnings.Add("Транзакция откатана целиком, изменений в модели нет.");
                }
            }
            else
            {
                result["created"] = new Dictionary<string, int>();
                result["createdTotal"] = 0;
                result["newElements"] = new List<long>();
            }

            result["skipped"] = skipped.GroupBy(x => x.Reason).OrderBy(g => g.Key).Select(g => new Dictionary<string, object>
            {
                ["reason"] = g.Key,
                ["count"] = g.Count(),
                ["items"] = g.Select(DescribeSkip).ToList(),
            }).ToList();
            result["remaining"] = remaining;
            result["timedOut"] = timedOut;
            reportedClashes.AddRange(skipped.SelectMany(x => x.Clashes ?? new List<object>()));
            result["clashes"] = reportedClashes;
            result["obstacleCount"] = obstacles == null ? 0 : obstacles.Count;
            result["indexBuildMs"] = (obstacles?.BuildMs ?? 0) + plan.BranchIndexes.Sum(index => index.BuildMs);
            result["clashCheckMs"] = (obstacles?.CheckMs ?? 0) + plan.BranchIndexes.Sum(index => index.CheckMs);
            warnings.AddRange(plan.BranchIndexes.SelectMany(index => index.Warnings));
            if (obstacles != null) warnings.AddRange(obstacles.Warnings);
            result["warnings"] = warnings.Distinct().ToList();

            if (!timedOut && dryRun && selectSkipped && skipped.Count > 0)
            {
                // Выделение не меняет модель; позволяет увидеть проблемные элементы.
                var ids = skipped.SelectMany(x => x.Ids).Distinct().Select(RevitIds.ToElementId).ToList();
                uiDoc.Selection.SetElementIds(ids);
                result["selectedSkipped"] = ids.Count;
                ((List<string>)result["warnings"]).Add("Выделение заменено элементами с пропусками. Перед записью выделите нужные элементы заново.");
            }

            int count = plan.Actions.Count;
            result["summary"] = dryRun
                ? $"Предпросмотр: запланировано соединений {count}, пропусков {skipped.Count}, не обработано из-за лимита {remaining}."
                : $"Создано соединений: {result["createdTotal"]} из {count}, пропусков и отказов {skipped.Count}.";
            if (timedOut) result["summary"] += $" Проверка неполная. Осталось элементов {remaining}.";
            return result;
        }

        private static Dictionary<string, object> DescribeSkip(PlannedSkip skipped)
        {
            var result = new Dictionary<string, object>
            {
                ["reason"] = skipped.Reason,
                ["ids"] = skipped.Ids,
                ["message"] = skipped.Message,
            };
            if (skipped.Clashes?.Count > 0) result["clashes"] = skipped.Clashes;
            if (skipped.Systems?.Count > 0) result["systems"] = skipped.Systems;
            return result;
        }

        private static List<double> Mm(XYZ p) => p == null ? null : new List<double> { RevitText.ToMm(p.X), RevitText.ToMm(p.Y), RevitText.ToMm(p.Z) };

        private static Dictionary<string, object> Describe(Document doc, PlannedAction a, List<string> warnings)
        {
            string comments = PipeConnectionExecutor.ResolveComments(doc, a, out string warning);
            if (warning != null) warnings.Add(warning);
            var result = new Dictionary<string, object>
            {
                ["type"] = a.Type,
                ["variant"] = a.Variant,
                ["elementId"] = a.Primary,
                ["targetId"] = a.Secondary == 0 ? null : (object)a.Secondary,
                ["capId"] = a.Cap == 0 ? null : (object)a.Cap,
                ["pointMm"] = Mm(a.PointA),
                ["targetPointMm"] = Mm(a.PointB),
                ["dnMm"] = Math.Round(a.DnMm, 1, MidpointRounding.AwayFromZero),
                ["gapMm"] = Math.Round(a.GapMm, 1, MidpointRounding.AwayFromZero),
                ["lateralMm"] = Math.Round(a.LateralMm, 1, MidpointRounding.AwayFromZero),
                ["deviationMm"] = Math.Round(a.DeviationMm, 1, MidpointRounding.AwayFromZero),
                ["transition"] = a.Transition,
                ["shiftsBranch"] = a.HasShift,
                ["note"] = a.Note,
                ["members"] = a.Members,
                ["comments"] = comments,
            };
            if (a.PlannedClashes?.Count > 0) result["clashes"] = a.PlannedClashes;
            if (a.DropTiltMm.HasValue) result["dropTiltMm"] = a.DropTiltMm.Value;
            if (a.OpenEnds?.Length > 0) result["openEnds"] = a.OpenEnds;
            if (a.AlternativeHeights?.Count > 0)
                result["alternativeHeightsMm"] = a.AlternativeHeights.Select(x => ToMm(x.BranchZ)).ToList();
            if (a.TapSymbol != null)
            {
                result["tapType"] = PipeConnectionPlanner.TapLabel(a.TapSymbol);
                result["tapTypeId"] = RevitIds.IdOf(a.TapSymbol.Id);
                result["orientation"] = a.Upright ? "upright" : "pendent";
            }
            if (a.Members != null)
            {
                result["bendMm"] = Mm(a.Bend);
                result["bendAngleDeg"] = Math.Round(a.BendAngleDeg, 2, MidpointRounding.AwayFromZero);
                result["branchElevationMm"] = RevitText.ToMm(a.BranchZ);
                result["mainRiserMm"] = Math.Round(a.DeviationMm, 1, MidpointRounding.AwayFromZero);
                result["offsetSprinklers"] = a.OffsetMembers;
                result["branchTapType"] = PipeConnectionPlanner.TapLabel(a.TapSymbol);
            }
            return result;
        }
    }
}
