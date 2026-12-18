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
    /// <summary>
    /// Рассчитанный, но ещё не записанный план соединения. MCP завершает его сразу; кнопки панели «Трубопроводы»
    /// показывают предпросмотр, дают снять отдельные действия и записывают тот же план.
    /// </summary>
    internal sealed class ConnectionRun
    {
        internal UIDocument UiDoc;
        internal Document Doc;
        internal View View;
        internal PipeNetworkScope Scope;
        internal ConnectionPlan Plan;
        internal PipeType PipeType;
        internal ObstacleIndex Obstacles;
        internal ClashExecutionOptions Clashes;
        internal SprinklerConnectParams Sprinklers;
        internal string TransactionName;
        internal double TimeLimitSec;
        /// <summary>Ответ без плана: нужен тип трубы, нужно выделение и т. п.</summary>
        internal Dictionary<string, object> Stop;
        internal Dictionary<string, object> Rules;
        /// <summary>Тот же расчёт заново: перед записью план строится свежим, как MCP-запись после предпросмотра.</summary>
        internal Func<ConnectionRun> Replan;
    }

    /// <summary>Точки входа MCP и кнопок: diagnose_pipe_connections, connect_pipes, connect_sprinklers.</summary>
    internal static class PipeConnectionOperations
    {
        internal static Dictionary<string, object> Diagnose(UIDocument uiDoc, string viewValue, IEnumerable<string> systems,
            double searchMm, int maxItems, double stubMaxMm, double levelToleranceMm, double mainMinDnMm = 80,
            double timeLimitSec = OperationBudget.DefaultTimeLimitSec, int maxElements = OperationBudget.DefaultMaxElements,
            string matchParameter = "Комментарии")
        {
            var budget = new OperationBudget(timeLimitSec);
            Document doc = uiDoc.Document;
            ValidateDistance(searchMm, nameof(searchMm));
            ValidateDistance(stubMaxMm, nameof(stubMaxMm));
            ValidateDistance(levelToleranceMm, nameof(levelToleranceMm));
            if (maxItems < 0) throw new ArgumentException("maxItems не может быть отрицательным.");
            View view = OpsCommon.ViewOrActive(doc, viewValue);
            var scope = PipeNetworkScope.Build(doc, view, uiDoc.Selection.GetElementIds(), systems, budget, maxElements: maxElements,
                matchParameter: matchParameter);
            if (scope.SelectionRequest != null) return scope.SelectionRequest;
            ValidateDistance(mainMinDnMm, nameof(mainMinDnMm));
            return PipeConnectionDiagnostics.Run(doc, scope, searchMm, maxItems, stubMaxMm, levelToleranceMm, mainMinDnMm: mainMinDnMm,
                sizing: BranchSizing.Read(doc), budget: budget);
        }

        internal static Dictionary<string, object> ConnectPipes(UIDocument uiDoc, string viewValue, IEnumerable<string> systems,
            string pipeTypeName, PipeConnectParams p, bool dryRun, bool selectSkipped, ClashExecutionOptions clashes = null,
            double timeLimitSec = OperationBudget.DefaultTimeLimitSec, bool verbose = false, int maxElements = OperationBudget.DefaultMaxElements)
        {
            ConnectionRun run = PreparePipes(uiDoc, viewValue, systems, pipeTypeName, p, clashes, timeLimitSec, verbose, maxElements);
            return Stopped(run, dryRun) ?? Complete(run, dryRun, selectSkipped);
        }

        internal static Dictionary<string, object> ConnectSprinklers(UIDocument uiDoc, string viewValue, IEnumerable<string> systems,
            string pipeTypeName, SprinklerConnectParams p, bool dryRun, bool selectSkipped, ClashExecutionOptions clashes = null,
            double timeLimitSec = OperationBudget.DefaultTimeLimitSec, bool verbose = false, int maxElements = OperationBudget.DefaultMaxElements)
        {
            ConnectionRun run = PrepareSprinklers(uiDoc, viewValue, systems, pipeTypeName, p, clashes, timeLimitSec, verbose, maxElements);
            return Stopped(run, dryRun) ?? Complete(run, dryRun, selectSkipped);
        }

        private static Dictionary<string, object> Stopped(ConnectionRun run, bool dryRun)
        {
            if (run.Stop == null) return null;
            if (run.Stop.ContainsKey("dryRun")) run.Stop["dryRun"] = dryRun;
            return run.Stop;
        }

        /// <summary>Предпросмотр (dryRun) или запись плана. Модель меняет только запись.</summary>
        internal static Dictionary<string, object> Complete(ConnectionRun run, bool dryRun, bool selectSkipped = false)
        {
            var result = Finish(run.UiDoc, run.Doc, run.View, run.Scope, run.Plan, run.PipeType, dryRun, selectSkipped,
                run.TransactionName, run.Obstacles, run.Clashes, run.Sprinklers);
            if (run.Rules != null) result["connectRules"] = run.Rules;
            return result;
        }

        /// <summary>Ключ действия для сопоставления строки предпросмотра с действием свежего плана.</summary>
        /// <remarks>Состав ряда входит в ключ: ряд с другими оросителями в предпросмотре не показывали.</remarks>
        internal static string ActionKey(string type, long primary, long secondary, IEnumerable<long> members) =>
            $"{type}:{primary}:{secondary}:{string.Join(",", (members ?? Enumerable.Empty<long>()).OrderBy(x => x))}";

        /// <summary>Начало предупреждения о соединениях из предпросмотра, которых нет в свежем плане.</summary>
        internal const string MissingPrefix = "Не найдено при повторном расчёте";

        /// <summary>
        /// Запись после предпросмотра. Предпросмотр меняет план (подбор Ду ветки), и пока проектировщик смотрел окно,
        /// бюджет времени истёк, поэтому план строится заново тем же расчётом. Записываются только действия, показанные
        /// в предпросмотре (shown) и не снятые в окне (excluded). Показанное, чего нет в новом плане, попадает в предупреждения.
        /// shown == null — предпросмотра не было, записывается весь свежий план.
        /// </summary>
        internal static Dictionary<string, object> Commit(ConnectionRun run, ISet<string> shown, ISet<string> excluded)
        {
            if (run.Stop != null || run.Replan == null) throw new InvalidOperationException("План не построен.");
            ConnectionRun fresh = run.Replan();
            if (fresh.Stop != null)
                throw new InvalidOperationException("Повторный расчёт перед записью не выполнен: " + StopText(fresh.Stop));
            string KeyOf(PlannedAction a) => ActionKey(a.Type, a.Primary, a.Secondary, a.Members);
            var freshKeys = new HashSet<string>(fresh.Plan.Actions.Select(KeyOf));
            var wanted = shown == null ? null : new HashSet<string>(shown.Where(k => excluded == null || !excluded.Contains(k)));
            var missing = wanted == null ? new List<string>() : wanted.Where(k => !freshKeys.Contains(k)).OrderBy(k => k, StringComparer.Ordinal).ToList();
            foreach (PlannedAction action in fresh.Plan.Actions.Where(a =>
                (excluded != null && excluded.Contains(KeyOf(a))) || (shown != null && !shown.Contains(KeyOf(a)))).ToList())
            {
                fresh.Plan.Actions.Remove(action);
                fresh.Plan.RouteParts.Remove(action);
            }
            Dictionary<string, object> result = Complete(fresh, dryRun: false);
            if (missing.Count > 0)
            {
                string ids = string.Join(", ", missing.Take(10).Select(k => k.Split(':')[1]));
                string text = $"{MissingPrefix}, не записано соединений: {missing.Count} (элементы {ids}{(missing.Count > 10 ? " и др." : "")}).";
                if (result.TryGetValue("warnings", out object list) && list is List<string> warnings) warnings.Add(text);
                else result["warnings"] = new List<string> { text };
            }
            return result;
        }

        /// <summary>Понятный текст ответа без плана.</summary>
        internal static string StopText(Dictionary<string, object> stop)
        {
            if (stop == null) return null;
            if (stop.TryGetValue("needsInput", out object input) && Equals(input, "pipeType")) return "Не выбран тип трубы для новых элементов.";
            if (stop.TryGetValue("message", out object message) && message != null) return message.ToString();
            if (stop.TryGetValue("summary", out object summary) && summary != null) return summary.ToString();
            return "Нужны дополнительные данные.";
        }

        internal static ConnectionRun PreparePipes(UIDocument uiDoc, string viewValue, IEnumerable<string> systems,
            string pipeTypeName, PipeConnectParams p, ClashExecutionOptions clashes, double timeLimitSec, bool verbose, int maxElements,
            ICollection<ElementId> selection = null, IEnumerable<string> worksets = null)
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
            var run = new ConnectionRun { UiDoc = uiDoc, Doc = doc, View = view, TimeLimitSec = timeLimitSec, TransactionName = "AerBIM: соединение труб" };
            var fixedSelection = selection ?? uiDoc.Selection.GetElementIds();
            run.Replan = () => PreparePipes(uiDoc, viewValue, systems, pipeTypeName, p, clashes, timeLimitSec, verbose, maxElements, fixedSelection, worksets);
            run.Stop = ResolvePipeType(doc, pipeTypeName, out PipeType pipeType);
            if (run.Stop != null) return run;

            var scope = PipeNetworkScope.Build(doc, view, fixedSelection, systems, budget, connections: true, maxElements: maxElements,
                worksets: worksets, matchParameter: p.MatchParameter);
            run.Stop = scope.SelectionRequest ?? (scope.RequiresSelection ? NeedsSelection(view, true) : null);
            if (run.Stop != null) return run;
            clashes = clashes ?? new ClashExecutionOptions();
            ObstacleIndex obstacles = BuildIndex(doc, scope, Math.Max(Math.Max(p.PipeGapMm, p.CornerMaxMm), Math.Max(p.JogMaxMm, p.HeightMaxMm)), budget);
            run.Scope = scope;
            run.PipeType = pipeType;
            run.Clashes = clashes;
            run.Obstacles = obstacles;
            run.Plan = PipeConnectionPlanner.PlanPipes(doc, scope, p, obstacles, clashes, budget, verbose, pipeType);
            run.Plan.Warnings.AddRange(scope.Warnings);
            return run;
        }

        internal static ConnectionRun PrepareSprinklers(UIDocument uiDoc, string viewValue, IEnumerable<string> systems,
            string pipeTypeName, SprinklerConnectParams p, ClashExecutionOptions clashes, double timeLimitSec, bool verbose, int maxElements,
            ICollection<ElementId> selection = null, IEnumerable<string> worksets = null)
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
            p.ConnectMode = string.IsNullOrWhiteSpace(p.ConnectMode) ? "auto" : p.ConnectMode.Trim().ToLowerInvariant();
            if (p.ConnectMode != "auto" && p.ConnectMode != "own_tap" && p.ConnectMode != "row")
                throw new ArgumentException("connectMode должен быть auto, own_tap или row.");
            // own_tap — явная команда проектировщика строить свои врезки; row — свои врезки вместо ряда не подставляются.
            if (p.ConnectMode == "own_tap") p.ConfirmBranches = true;
            if (p.ConnectMode == "row") p.OwnTapMaxMm = 0;
            RequireLimit(p.MaxConnections);
            View view = OpsCommon.ViewOrActive(doc, viewValue);
            var run = new ConnectionRun { UiDoc = uiDoc, Doc = doc, View = view, TimeLimitSec = timeLimitSec, TransactionName = "AerBIM: подключение сплинклеров" };
            var fixedSelection = selection ?? uiDoc.Selection.GetElementIds();
            run.Replan = () => PrepareSprinklers(uiDoc, viewValue, systems, pipeTypeName, p, clashes, timeLimitSec, verbose, maxElements, fixedSelection, worksets);
            run.Stop = ResolvePipeType(doc, pipeTypeName, out PipeType pipeType);
            if (run.Stop != null) return run;

            var scope = PipeNetworkScope.Build(doc, view, fixedSelection, systems, budget, connections: true, maxElements: maxElements,
                worksets: worksets);
            run.Stop = scope.SelectionRequest ?? (scope.RequiresSelection ? NeedsSelection(view, true) : null);
            if (run.Stop != null) return run;
            p.Sizing = BranchSizing.Read(doc);
            clashes = clashes ?? new ClashExecutionOptions();
            // Выделенные вместе с оросителями трубы — ручное указание, куда подключать.
            var selectedPipes = scope.HasSelection ? scope.Pipes.Where(x => x.Editable).Select(x => x.Id).ToList() : new List<long>();
            var missingTargets = p.TargetIds.Where(id => scope.Pipes.All(x => x.Id != id)).OrderBy(x => x).ToList();
            foreach (long id in selectedPipes) p.TargetIds.Add(id);
            double search = Math.Max(Math.Max(p.SearchMm, p.HeightMaxMm), Math.Max(p.OffsetMaxMm, p.OwnTapMaxMm));
            ObstacleIndex obstacles = BuildIndex(doc, scope, search + p.CapTailMm, budget);
            ConnectionPlan plan = PipeConnectionPlanner.PlanSprinklers(doc, scope, p, pipeType, obstacles, clashes, budget, verbose);
            plan.Warnings.AddRange(scope.Warnings);
            if (missingTargets.Count != 0)
                plan.Warnings.Add($"targetIds вне участка (другой уровень или не труба ПТ): {string.Join(", ", missingTargets)}.");
            var rules = new SprinklerTargetRules(p.TargetIds, p.MatchParameters).Describe();
            rules["connectMode"] = p.ConnectMode;
            rules["selectedPipeTargets"] = selectedPipes.Count;
            run.Scope = scope;
            run.PipeType = pipeType;
            run.Clashes = clashes;
            run.Obstacles = obstacles;
            run.Plan = plan;
            run.Sprinklers = p;
            run.Rules = rules;
            return run;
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
            // Несовпадение параметра отбора не записывается без подтверждения (MCP) или отметки в предпросмотре (панель).
            var heldBack = settings == null ? new List<PlannedSkip>() : HoldRuleMismatch(plan, settings);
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
            skipped.AddRange(heldBack);
            if (scope.Uncollected > 0)
                skipped.Add(new PlannedSkip { Reason = "time_limit", Ids = Array.Empty<long>(),
                    Message = $"Сбор элементов прерван. Не обработано {scope.Uncollected}." });
            var reportedClashes = dryRun ? plan.Actions.SelectMany(x => x.PlannedClashes ?? new List<object>()).ToList()
                : new List<object>();
            int remaining = plan.Remaining + scope.Uncollected;
            bool timedOut = plan.TimedOut;
            result["annotations"] = new List<object>();
            result["appliedHeights"] = new List<object>();
            result["systemChanges"] = new List<object>();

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
                result["systemChanges"] = run.SystemChanges;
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

        /// <summary>
        /// Убирает из плана действия с несовпавшим параметром, если оросители не названы в confirmRuleMismatch.
        /// Возвращает отказы rule_mismatch с предложенной трубой. Панель с предпросмотром (RuleMismatchInPlan) оставляет их в плане.
        /// </summary>
        private static List<PlannedSkip> HoldRuleMismatch(ConnectionPlan plan, SprinklerConnectParams p)
        {
            var held = new List<PlannedSkip>();
            if (p.RuleMismatchInPlan) return held;
            foreach (PlannedAction action in plan.Actions.Where(a => a.RuleMismatchText != null).ToList())
            {
                var members = action.Members ?? new[] { action.Primary };
                if (members.All(id => p.ConfirmRuleMismatch != null && p.ConfirmRuleMismatch.Contains(id))) continue;
                plan.Actions.Remove(action);
                plan.RouteParts.Remove(action);
                held.Add(new PlannedSkip
                {
                    Reason = "rule_mismatch",
                    Ids = members.Concat(new[] { action.Secondary }).Where(id => id != 0).Distinct().ToArray(),
                    Message = $"Предложена труба {action.Secondary}: {action.RuleMismatchText}. Чтобы подключить, передайте id оросителей в confirmRuleMismatch.",
                });
            }
            return held;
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
            if (a.OutsideMain) result["outsideSelection"] = true;
            if (a.SystemChange != null) result["systemChange"] = a.SystemChange.Describe();
            if (a.RuleMismatchText != null)
            {
                result["ruleMismatch"] = true;
                result["ruleMismatchText"] = a.RuleMismatchText;
            }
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
