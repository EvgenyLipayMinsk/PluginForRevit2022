using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Plumbing;
using Autodesk.Revit.DB.Events;
using PluginForRevit2022.Core.Clashes;
using static PluginForRevit2022.Core.Piping.PipeGeometry;

namespace PluginForRevit2022.Core.Piping
{
    internal sealed class ExecutionResult
    {
        public Dictionary<string, int> Created = new Dictionary<string, int>();
        public List<PlannedSkip> Failed = new List<PlannedSkip>();
        public List<long> NewElements = new List<long>();
        public List<string> Warnings = new List<string>();
        public List<object> Clashes = new List<object>();
        public List<object> Annotations = new List<object>();
        public List<object> AppliedHeights = new List<object>();
        public List<object> Resizes = new List<object>();
        /// <summary>Смены типа системы соединяемых сторон (после фиксации).</summary>
        public List<object> SystemChanges = new List<object>();
        public bool TimedOut;
        public int Remaining;
        public int Highlighted;
        public string Error;
    }

    internal sealed class PlanFailure : Exception
    {
        public PlanFailure(string reason, string message) : base(message) => Reason = reason;
        public string Reason { get; }

        internal static void CheckTime(OperationBudget budget, string stage, long id)
        {
            if (budget?.Expired == true)
                throw new PlanFailure("time_limit", $"Предел времени. Не завершена проверка участка {id} ({stage}).");
        }
    }

    internal sealed class WarningCollector : IFailuresPreprocessor
    {
        private readonly bool _recoverAnnotations;
        public readonly List<string> Messages = new List<string>();
        public readonly List<string> Errors = new List<string>();
        public readonly List<PipeAnnotationRecovery> Removed = new List<PipeAnnotationRecovery>();

        internal WarningCollector(bool recoverAnnotations = false) => _recoverAnnotations = recoverAnnotations;

        public FailureProcessingResult PreprocessFailures(FailuresAccessor accessor)
        {
            Document doc = accessor.GetDocument();
            var removable = new HashSet<ElementId>();
            bool rollback = false;
            foreach (FailureMessageAccessor message in accessor.GetFailureMessages())
            {
                string description = message.GetDescriptionText();
                if (message.GetSeverity() == FailureSeverity.Warning)
                {
                    Messages.Add(description);
                    accessor.DeleteWarning(message);
                    continue;
                }

                var ids = message.GetFailingElementIds().Concat(message.GetAdditionalElementIds()).Distinct().ToList();
                bool onlyAnnotations = _recoverAnnotations && ids.Count > 0 &&
                    ids.All(id => PipeAnnotationRecovery.IsSupported(doc.GetElement(id)));
                if (onlyAnnotations)
                {
                    removable.UnionWith(ids);
                    continue;
                }
                rollback = true;
                Errors.Add(description + " [" + string.Join(", ", ids.Select(RevitIds.IdOf)) + "]");
            }
            if (rollback) return FailureProcessingResult.ProceedWithRollBack;
            if (removable.Count == 0) return FailureProcessingResult.Continue;

            try
            {
                List<string> access = ModelEditAccess.Check(doc, removable);
                if (access.Count > 0)
                {
                    Errors.AddRange(access);
                    return FailureProcessingResult.ProceedWithRollBack;
                }
                var snapshots = removable.Select(id => PipeAnnotationRecovery.Capture(doc, doc.GetElement(id))).ToList();
                accessor.DeleteElements(removable.ToList());
                Removed.AddRange(snapshots);
                return FailureProcessingResult.ProceedWithCommit;
            }
            catch (Exception ex)
            {
                Errors.Add($"Не удалось удалить аннотации {string.Join(", ", removable.Select(RevitIds.IdOf))}: {ex.Message}");
                return FailureProcessingResult.ProceedWithRollBack;
            }
        }
    }


    /// <summary>Выполняет план в группе транзакций: каждое соединение в своей транзакции, всё сливается в одну отмену.</summary>
    internal static class PipeConnectionExecutor
    {
        private sealed class Context
        {
            public Document Doc;
            public OperationBudget Budget;
            public ElementId PipeTypeId;
            public List<long> NewIds = new List<long>();
            public HashSet<long> ExistingPipeFragments = new HashSet<long>();
            /// <summary>Исходная труба -> трубы, появившиеся при её разбиении тройником.</summary>
            public Dictionary<long, List<long>> Splits = new Dictionary<long, List<long>>();
            public List<string> Warnings = new List<string>();
            /// <summary>Трубы, у которых в этом соединении увеличен Ду.</summary>
            public HashSet<long> Resized = new HashSet<long>();
            /// <summary>Врезка из правил выбранного типа трубы (кэш на одно соединение).</summary>
            public ElementId TapSymbol;
            public bool TapSymbolResolved;
        }

        private sealed class AttemptResult
        {
            public Context Context;
            public WarningCollector Warnings;
            public PlannedAction Actual;
            public PipeBranchResize.Change Resize;
            public SystemChange SystemChange;
            public string Reason, Message;
            public readonly List<object> BlockedWalls = new List<object>();
            public List<(long source, ObstacleIndex.Hit hit)> Clashes = new List<(long, ObstacleIndex.Hit)>();
            public HashSet<long> ChangedIds = new HashSet<long>();
            /// <summary>Соединение требовало увеличения Ду ветки (даже если попытка откатилась).</summary>
            public bool HadResize;
        }

        internal static ExecutionResult Execute(Document doc, ConnectionPlan plan, PipeType pipeType, string transactionName,
            View view = null, ObstacleIndex obstacles = null, ClashExecutionOptions clashes = null,
            SprinklerConnectParams settings = null, ISet<long> selection = null)
        {
            var result = new ExecutionResult();
            void SkipTimedOut(PlannedAction action, string message)
            {
                result.TimedOut = true;
                result.Remaining += action.Members?.Length ?? 1;
                result.Failed.Add(Failure(action, "time_limit", message));
            }
            var totalBudget = plan.Budget ?? new OperationBudget();
            if (totalBudget.Expired)
            {
                foreach (var action in plan.Actions) SkipTimedOut(action, "Не начато из-за предела времени.");
                return result;
            }
            var appliedClashes = new List<(long source, ObstacleIndex.Hit hit)>();
            bool highlight = clashes?.Highlight == true && view != null && obstacles != null;
            var splits = new Dictionary<long, List<long>>();
            var committedNewIds = new HashSet<long>();

            // Одна попытка соединения с запасными высотами. inBatch: внутри общей транзакции пачки.
            (PlannedAction actual, AttemptResult attempt, List<string> retries) Attempt(PlannedAction requested, OperationBudget budget, bool inBatch)
            {
                PlannedAction actual = requested;
                AttemptResult attempt = TryConnect(doc, actual, pipeType, transactionName, splits, obstacles, clashes, settings,
                    committedNewIds, budget, plan.BranchIndexes, inBatch);
                var retries = new List<string>();
                foreach (PlannedAction alternate in requested.AlternativeHeights ?? Enumerable.Empty<PlannedAction>())
                {
                    if (attempt.Reason != "no_routing_fitting" && attempt.Reason != "no_vertical_room") break;
                    retries.Add($"Высота ветки {ToMm(actual.BranchZ):0.##} мм: {attempt.Message}");
                    actual = alternate;
                    attempt = TryConnect(doc, actual, pipeType, transactionName, splits, obstacles, clashes, settings,
                        committedNewIds, budget, plan.BranchIndexes, inBatch);
                }
                // Если Ду ветки увеличить не удалось, ороситель не подключается (решение проектировщика).
                if (actual.Type == "end_connect" && attempt.HadResize &&
                    (attempt.Reason == "no_room" || attempt.Reason == "revit_error"))
                    attempt.Message = $"{attempt.Message} Ороситель не подключён, потому что не удалось увеличить Ду ветки.";
                return (actual, attempt, retries);
            }

            void RecordFailure(PlannedAction requested, PlannedAction actual, AttemptResult attempt, List<string> retries)
            {
                string message = string.Join(" ", retries.Append(attempt.Message));
                PluginLog.Warn("connect_pipes.item", $"{actual.Type} {actual.Primary}: {attempt.Reason}: {message}");
                // Предел одного соединения отменяет только его; остальные идут, пока не истёк общий бюджет.
                if (attempt.Reason == "time_limit" && totalBudget.Expired) SkipTimedOut(requested, message);
                else result.Failed.Add(Failure(actual, attempt.Reason, message, attempt.BlockedWalls));
            }

            // Учёт успешного соединения в состоянии запуска (до фиксации пачки).
            void Track(AttemptResult attempt, OperationBudget budget)
            {
                committedNewIds.UnionWith(attempt.Context.NewIds.Where(id => !attempt.Context.ExistingPipeFragments.Contains(id)));
                splits = attempt.Context.Splits;
                Refresh(attempt.ChangedIds, budget);
            }

            void Refresh(IEnumerable<long> ids, OperationBudget budget)
            {
                var list = ids.ToList();
                obstacles?.RefreshHostElements(list, budget);
                foreach (var index in plan.BranchIndexes)
                {
                    if (budget?.Expired == true) break;
                    index.RefreshHostElements(list, budget);
                }
            }

            // Запись результата после фиксации.
            void Report(PlannedAction actual, AttemptResult attempt, List<string> retries, IEnumerable<string> revitWarnings)
            {
                actual = attempt.Actual ?? actual;
                if (attempt.Resize?.OldDiameters.Count > 0)
                {
                    attempt.Resize.OutsideSelection = selection != null && attempt.Resize.OldDiameters.Keys.Any(id => !selection.Contains(id));
                    result.Resizes.Add(attempt.Resize.Describe());
                }
                if (attempt.SystemChange != null) result.SystemChanges.Add(attempt.SystemChange.Describe(selection));
                result.Created.TryGetValue(actual.Type, out int count);
                result.Created[actual.Type] = count + 1;
                result.NewElements.AddRange(attempt.Context.NewIds);
                appliedClashes.AddRange(attempt.Clashes);
                result.Warnings.AddRange(retries);
                result.Warnings.AddRange(attempt.Context.Warnings);
                result.Warnings.AddRange(revitWarnings);
                if (actual.Members != null && actual.PointB != null)
                    result.AppliedHeights.Add(new
                    {
                        elementId = actual.Primary,
                        members = actual.Members,
                        branchElevationMm = ToMm(actual.BranchZ),
                        mainRiserMm = ToMm(actual.BranchZ - actual.PointB.Z),
                    });
            }

            // Каждое соединение в своей транзакции: медленно на большой модели, но отказ Revit при фиксации касается одного соединения.
            void RunSingles(List<PlannedAction> batch)
            {
                foreach (PlannedAction requested in batch)
                {
                    if (totalBudget.Expired)
                    {
                        SkipTimedOut(requested, "Не начато из-за предела времени.");
                        continue;
                    }
                    var budget = totalBudget.ForConnection();
                    var (actual, attempt, retries) = Attempt(requested, budget, inBatch: false);
                    if (attempt.Reason != null)
                    {
                        RecordFailure(requested, actual, attempt, retries);
                        continue;
                    }
                    Track(attempt, budget);
                    Report(actual, attempt, retries, attempt.Warnings.Messages.Distinct());
                    foreach (PipeAnnotationRecovery annotation in attempt.Warnings.Removed)
                        result.Annotations.Add(annotation.Restore(doc, result.Warnings));
                    if (budget.Expired)
                    {
                        if (totalBudget.Expired) result.TimedOut = true;
                        result.Warnings.Add($"Соединение {actual.Primary} сохранено. При обработке после записи истёк предел времени.");
                    }
                }
            }

            // Пачка соединений в одной транзакции, каждое в подтранзакции: фиксация Revit одна на пачку.
            // Если Revit отказал при фиксации, пачка откатывается и успешные соединения повторяются по одному.
            bool RunBatch(List<PlannedAction> batch)
            {
                var splitsBefore = CopySplits(splits);
                var newIdsBefore = new HashSet<long>(committedNewIds);
                var done = new List<(PlannedAction requested, PlannedAction actual, AttemptResult attempt, List<string> retries)>();
                var failed = new List<(PlannedAction requested, PlannedAction actual, AttemptResult attempt, List<string> retries)>();
                var timedOut = new List<PlannedAction>();
                var collector = new WarningCollector(recoverAnnotations: true);
                var changed = new HashSet<long>();
                void Observe(object sender, DocumentChangedEventArgs args)
                {
                    if (!doc.Equals(args.GetDocument())) return;
                    changed.UnionWith(args.GetAddedElementIds().Select(RevitIds.IdOf));
                    changed.UnionWith(args.GetModifiedElementIds().Select(RevitIds.IdOf));
                    changed.UnionWith(args.GetDeletedElementIds().Select(RevitIds.IdOf));
                }
                var timer = System.Diagnostics.Stopwatch.StartNew();
                doc.Application.DocumentChanged += Observe;
                try
                {
                    using (var transaction = ModelTransaction.Start(doc, transactionName))
                    {
                        transaction.SetFailuresPreprocessor(collector, silent: true);
                        foreach (PlannedAction requested in batch)
                        {
                            if (totalBudget.Expired) { timedOut.Add(requested); continue; }
                            var budget = totalBudget.ForConnection();
                            var (actual, attempt, retries) = Attempt(requested, budget, inBatch: true);
                            if (attempt.Reason != null) { failed.Add((requested, actual, attempt, retries)); continue; }
                            Track(attempt, budget);
                            changed.UnionWith(attempt.ChangedIds);
                            done.Add((requested, actual, attempt, retries));
                        }
                        if (done.Count > 0)
                        {
                            long build = timer.ElapsedMilliseconds;
                            transaction.Commit();
                            PluginLog.Info("connect_pipes.timing",
                                $"пачка {done.Count} соединений: построение {build} мс, фиксация {timer.ElapsedMilliseconds - build} мс");
                        }
                    }
                }
                catch (RevitTransactionException ex)
                {
                    string errors = collector.Errors.Count > 0 ? string.Join("; ", collector.Errors.Distinct().Take(5)) : ex.Message;
                    PluginLog.Warn("connect_pipes.batch", $"Revit отказал при фиксации пачки из {done.Count}, повтор по одному: {errors}");
                    splits = splitsBefore;
                    committedNewIds = newIdsBefore;
                    Refresh(changed, null);
                    // Отказавшие в пачке не зависят от успешных: их результат остаётся, успешные повторяем по одному.
                    foreach (var item in failed) RecordFailure(item.requested, item.actual, item.attempt, item.retries);
                    RunSingles(done.Select(x => x.requested).Concat(timedOut).ToList());
                    return true;
                }
                finally
                {
                    doc.Application.DocumentChanged -= Observe;
                }
                Refresh(changed, null);
                foreach (var item in failed) RecordFailure(item.requested, item.actual, item.attempt, item.retries);
                foreach (var item in done) Report(item.actual, item.attempt, item.retries, Enumerable.Empty<string>());
                result.Warnings.AddRange(collector.Messages.Distinct());
                foreach (PipeAnnotationRecovery annotation in collector.Removed)
                    result.Annotations.Add(annotation.Restore(doc, result.Warnings));
                foreach (var action in timedOut) SkipTimedOut(action, "Не начато из-за предела времени.");
                return true;
            }

            try
            {
                using (highlight ? ViewSession.Open(doc, view) : null)
                using (var group = new TransactionGroup(doc, transactionName))
                {
                    RevitTransactions.Start(group);
                    var pause = SystemCalculationPause.Begin(doc, transactionName, result.Warnings);
                    try
                    {
                        int next = 0;
                        while (next < plan.Actions.Count)
                        {
                            var batch = plan.Actions.Skip(next).Take(BatchSize).ToList();
                            next += batch.Count;
                            if (totalBudget.Expired)
                            {
                                foreach (var action in batch) SkipTimedOut(action, "Не начато из-за предела времени.");
                                continue;
                            }
                            if (batch.Count == 1 || !RunBatch(batch)) RunSingles(batch);
                        }
                    }
                    finally { pause.End(); }

                    if (result.Created.Count > 0)
                    {
                        // Подсветка и при остановке по времени: записанные коллизии должны быть видны.
                        if (highlight && appliedClashes.Count > 0)
                            result.Highlighted = HighlightClashes(doc, view, appliedClashes, result.Warnings);
                        RevitTransactions.AssimilateOrThrow(group);
                        result.Clashes.AddRange(appliedClashes.Select(x => ClashProfileDetection.Describe(x.source, x.hit)));
                    }
                    else group.RollBack();
                }
            }
            catch (Exception ex)
            {
                result.Error = ex.Message;
                result.Created.Clear();
                result.NewElements.Clear();
                result.Highlighted = 0;
                result.Clashes.Clear();
                result.Annotations.Clear();
                result.AppliedHeights.Clear();
                result.Resizes.Clear();
                result.SystemChanges.Clear();
            }
            return result;
        }

        private static PlannedSkip Failure(PlannedAction action, string reason, string message, List<object> clashes = null) =>
            new PlannedSkip
            {
                Reason = reason,
                Ids = (action.Members ?? new[] { action.Primary }).Concat(new[] { action.Secondary })
                    .Where(id => id != 0).ToArray(),
                Message = message,
                Clashes = clashes,
            };

        private static AttemptResult TryConnect(Document doc, PlannedAction action, PipeType pipeType, string transactionName,
            Dictionary<long, List<long>> splits, ObstacleIndex obstacles, ClashExecutionOptions clashes, SprinklerConnectParams settings,
            ISet<long> committedNewIds, OperationBudget budget, List<ObstacleIndex> branchIndexes, bool inBatch = false)
        {
            var sizing = settings?.Sizing;
            var attempt = new AttemptResult
            {
                Context = new Context { Doc = doc, PipeTypeId = pipeType.Id, Splits = CopySplits(splits), Budget = budget },
                Warnings = new WarningCollector(recoverAnnotations: true),
            };
            var app = doc.Application;
            bool observing = false;
            var timing = new StageTimer();
            void Observe(object sender, DocumentChangedEventArgs args)
            {
                if (!doc.Equals(args.GetDocument())) return;
                attempt.ChangedIds.UnionWith(args.GetAddedElementIds().Select(RevitIds.IdOf));
                attempt.ChangedIds.UnionWith(args.GetModifiedElementIds().Select(RevitIds.IdOf));
                attempt.ChangedIds.UnionWith(args.GetDeletedElementIds().Select(RevitIds.IdOf));
            }

            try
            {
                PlanFailure.CheckTime(budget, "начало соединения", action.Primary);
                var access = PipeBranchResize.Recheck(doc, action, sizing, settings?.MainMinDnMm ?? 80,
                    obstacles, clashes, budget, branchIndexes, checkGeometry: false);
                PlanFailure.CheckTime(budget, "проверка доступа к ветке", action.Primary);
                attempt.HadResize = access?.OldDiameters.Count > 0;
                PipeBranchResize.RequireAccess(doc, access);
                PlanFailure.CheckTime(budget, "доступ к ветке", action.Primary);
                // Тип системы меньшей стороны по живой модели; доступ к её сети проверяется до изменений.
                SystemChange alignment = SystemTypeAlignment.Prepare(doc, action, attempt.Context.Splits, budget);
                timing.Mark("доступ к ветке");
                if (obstacles != null || branchIndexes.Count > 0 || access?.OldDiameters.Count > 0)
                {
                    app.DocumentChanged += Observe;
                    observing = true;
                }
                using (var transaction = ConnectionStep.Start(doc, transactionName, attempt.Warnings, inBatch))
                {
                    attempt.Resize = PipeBranchResize.Recheck(doc, action, sizing, settings?.MainMinDnMm ?? 80,
                        obstacles, clashes, budget, branchIndexes, warnings: attempt.Context.Warnings);
                    PipeBranchResize.Apply(doc, attempt.Resize, budget);
                    if (attempt.Resize?.OldDiameters.Count > 0) attempt.Context.Resized.UnionWith(attempt.Resize.OldDiameters.Keys);
                    timing.Mark("смена Ду");
                    if (action.Type == "side_run")
                    {
                        action = action.Copy();
                        action.DnMm = PipeBranchResize.SideRunDn(doc, action, attempt.Resize);
                        if (!PipeConnectionPlanner.SizeInSegment(doc, pipeType, FromMm(action.DnMm)))
                            throw new PlanFailure("size_not_in_segment", $"Ду {action.DnMm:0.##} нового отвода отсутствует в сегменте.");
                    }
                    attempt.Actual = action;
                    var resizedClashes = PipeBranchResize.VerifyActualClashes(doc, attempt.Resize, clashes, budget);
                    PlanFailure.CheckTime(budget, "коллизии увеличенной ветки", action.Primary);
                    string comments = ResolveComments(doc, action, out string warning);
                    if (warning != null) attempt.Context.Warnings.Add(warning);
                    if (alignment != null)
                    {
                        alignment.Apply(doc);
                        attempt.SystemChange = alignment;
                        timing.Mark("тип системы");
                    }
                    Perform(attempt.Context, action);
                    PlanFailure.CheckTime(budget, "создание соединения", action.Primary);
                    timing.Mark("построение");
                    ApplyComments(attempt.Context, comments);
                    doc.Regenerate();
                    timing.Mark("регенерация");
                    if (obstacles != null)
                    {
                        attempt.Clashes = CheckNewElements(attempt.Context, action, obstacles);
                        PlanFailure.CheckTime(budget, "коллизии нового соединения", action.Primary);
                        attempt.Clashes.AddRange(resizedClashes);
                        if (action.Type == "side_run")
                        {
                            var conflict = attempt.Clashes.FirstOrDefault(x => !x.hit.LinkId.HasValue && committedNewIds.Contains(x.hit.ElementId));
                            if (conflict.hit != null)
                            {
                                attempt.BlockedWalls.Add(conflict.hit.ToResult());
                                throw new PlanFailure("planned_connection_clash", $"Боковой отвод пересекает элемент {conflict.hit.ElementId}, созданный в этом запуске.");
                            }
                        }
                        var forbidden = attempt.Clashes.Where(x => x.hit.ClashClass == "avoid_confirm" &&
                            clashes?.WallAllowed(x.hit, obstacles) != true).Select(x => x.hit)
                            .GroupBy(x => (x.LinkId, x.ElementId)).Select(grouped => grouped.First()).ToList();
                        if (forbidden.Count != 0)
                        {
                            attempt.BlockedWalls.AddRange(forbidden.Select(wall => wall.ToResult()));
                            string walls = string.Join(", ", forbidden.Select(wall => wall.LinkId.HasValue
                                ? $"{wall.ElementId} (связь {wall.LinkId.Value})" : wall.ElementId.ToString()));
                            throw new PlanFailure("needs_wall_confirmation", $"Требуется разрешение пересечь несущую стену: {walls}.");
                        }
                    }
                    PlanFailure.CheckTime(budget, "проверка перед записью", action.Primary);
                    timing.Mark("коллизии");
                    transaction.CommitOrThrow();
                    timing.Mark("фиксация");
                }
                if (attempt.Resize?.OldDiameters.Count > 0)
                {
                    attempt.ChangedIds.UnionWith(attempt.Resize.OldDiameters.Keys);
                    attempt.ChangedIds.UnionWith(attempt.Resize.Branch.FittingIds);
                }
                if (attempt.SystemChange != null) attempt.ChangedIds.UnionWith(attempt.SystemChange.NetworkIds);
                attempt.ChangedIds.UnionWith(attempt.Context.NewIds);
                attempt.ChangedIds.UnionWith(new[] { action.Primary, action.Secondary, action.Cap,
                    action.ShiftBranch, action.ShiftFitting, action.ShiftCap }.Where(id => id != 0));
            }
            catch (PlanFailure ex)
            {
                attempt.Reason = ex.Reason;
                attempt.Message = ex.Message;
            }
            catch (RevitTransactionException ex)
            {
                attempt.Reason = "revit_error";
                attempt.Message = attempt.Warnings.Errors.Count > 0
                    ? "Revit отказал при фиксации: " + string.Join("; ", attempt.Warnings.Errors.Distinct().Take(5))
                    : ex.Message;
            }
            catch (Exception ex)
            {
                attempt.Reason = "revit_error";
                attempt.Message = ex.GetType().Name + ": " + ex.Message;
                // Место ошибки нужно для разбора: сообщение Revit его не называет.
                PluginLog.Error("connect_pipes.item", ex, $"{action.Type} {action.Primary} -> {action.Secondary}, ветка {ToMm(action.BranchZ):0.#} мм");
            }
            finally
            {
                if (observing) app.DocumentChanged -= Observe;
                // Медленные соединения в журнал по этапам: так видно, что занимает время на большой модели.
                if (timing.TotalMs >= SlowConnectionMs)
                    PluginLog.Info("connect_pipes.timing", $"{action.Type} {action.Primary}: {timing}");
            }
            if (attempt.Reason != null && attempt.Reason != "time_limit" && budget.Expired)
            {
                attempt.Reason = "time_limit";
                attempt.Message = $"Истёк предел времени при проверке соединения {action.Primary}. {attempt.Message}";
            }
            return attempt;
        }

        internal static string ResolveComments(Document doc, PlannedAction action, out string warning)
        {
            Element primary = doc.GetElement(RevitIds.ToElementId(action.Primary));
            Element secondary = action.Secondary == 0 ? null : doc.GetElement(RevitIds.ToElementId(action.Secondary));
            bool primaryPreferred = primary is MEPCurve && action.Type != "tee" && action.Type != "riser_to_main" &&
                PipeDiameter(primary) > PipeDiameter(secondary);
            string preferred = ReadComments(primaryPreferred ? primary : secondary);
            var alternatives = (action.Members ?? new[] { action.Primary })
                .Select(id => ReadComments(doc.GetElement(RevitIds.ToElementId(id))));
            if (primaryPreferred) alternatives = new[] { ReadComments(secondary) };
            string chosen = PipeConnectionMath.ChooseComments(preferred, alternatives, out bool conflict);
            warning = conflict ? $"Соединение {action.Primary} → {action.Secondary}: «Комментарии» источников различаются. Выбрано «{chosen}»." : null;
            return chosen;
        }

        private static double PipeDiameter(Element element) =>
            element?.get_Parameter(BuiltInParameter.RBS_PIPE_DIAMETER_PARAM)?.AsDouble() ?? 0;

        private static string ReadComments(Element element) =>
            element?.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.AsString();

        private static void TryWriteComments(Context context, Element element, string comments)
        {
            if (element == null || string.IsNullOrWhiteSpace(comments)) return;
            string error = RevitText.TrySet(element.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS), "Комментарии", comments);
            if (error != null) context.Warnings.Add($"Элемент {RevitIds.IdOf(element.Id)}: {error}");
        }

        private static void ApplyComments(Context context, string comments)
        {
            if (string.IsNullOrWhiteSpace(comments)) return;
            foreach (long id in context.NewIds.Distinct().Where(id => !context.ExistingPipeFragments.Contains(id)))
            {
                PlanFailure.CheckTime(context.Budget, "комментарии", id);
                Element element = context.Doc.GetElement(RevitIds.ToElementId(id));
                TryWriteComments(context, element, comments);
            }
        }


        private static List<(long source, ObstacleIndex.Hit hit)> CheckNewElements(Context context, PlannedAction action, ObstacleIndex obstacles)
        {
            var exclusions = new HashSet<long>(action.Members ?? new[] { action.Primary });
            if (action.Secondary != 0) exclusions.Add(action.Secondary);
            var linkedExclusions = new HashSet<(long linkId, long elementId)>();
            ClashProfileDetection.AddHosts(context.Doc, action.Members ?? new[] { action.Primary }, exclusions, linkedExclusions);

            var result = new List<(long source, ObstacleIndex.Hit hit)>();
            foreach (long id in context.NewIds.Distinct())
            {
                PlanFailure.CheckTime(context.Budget, "коллизии нового элемента", id);
                if (context.ExistingPipeFragments.Contains(id)) continue;
                Element element = context.Doc.GetElement(RevitIds.ToElementId(id));
                if (element != null) result.AddRange(obstacles.CheckElement(element, exclusions, linkedExclusions, context.Budget).Select(hit => (id, hit)));
            }
            return result;
        }

        private static int HighlightClashes(Document doc, View view, IEnumerable<(long source, ObstacleIndex.Hit hit)> clashes,
            List<string> warnings)
        {
            try
            {
                using (var transaction = ModelTransaction.Start(doc, "AerBIM: подсветка коллизий"))
                {
                    transaction.SetFailuresPreprocessor(new WarningCollector(), silent: true);
                    int count = ClashProfileDetection.ApplyHighlights(doc, view, clashes);
                    transaction.Commit();
                    return count;
                }
            }
            catch (Exception ex)
            {
                warnings.Add($"Подсветка коллизий: {ex.Message}");
                return 0;
            }
        }

        private const long SlowConnectionMs = 2000;
        /// <summary>Длина короткой трубы Ду оросителя с переходом у конца увеличенной ветки.</summary>
        private const double TransitionRoomMm = 150;
        /// <summary>Соединений в одной фиксации: на большой модели фиксация занимает секунды при любом объёме изменений.</summary>
        internal const int BatchSize = 20;

        /// <summary>Шаг одного соединения: своя транзакция или подтранзакция внутри пачки.</summary>
        private sealed class ConnectionStep : IDisposable
        {
            private readonly ModelTransaction _transaction;
            private readonly SubTransaction _sub;

            private ConnectionStep(ModelTransaction transaction, SubTransaction sub)
            {
                _transaction = transaction;
                _sub = sub;
            }

            internal static ConnectionStep Start(Document doc, string name, WarningCollector warnings, bool inBatch)
            {
                if (!inBatch)
                {
                    var transaction = ModelTransaction.Start(doc, name);
                    transaction.SetFailuresPreprocessor(warnings, silent: true);
                    return new ConnectionStep(transaction, null);
                }
                var sub = new SubTransaction(doc);
                try
                {
                    RevitTransactions.Start(sub);
                    return new ConnectionStep(null, sub);
                }
                catch
                {
                    sub.Dispose();
                    throw;
                }
            }

            /// <summary>Фиксирует шаг; ошибка Revit бросается исключением.</summary>
            public void CommitOrThrow()
            {
                if (_transaction != null) CommitModel();
                else RevitTransactions.CommitOrThrow(_sub);
            }

            private void CommitModel() => _transaction.Commit();

            public void Dispose()
            {
                if (_transaction != null)
                {
                    _transaction.Dispose();
                    return;
                }
                try
                {
                    if (_sub.GetStatus() == TransactionStatus.Started && _sub.RollBack() != TransactionStatus.RolledBack)
                        PluginLog.Warn("transaction.rollback", "Подтранзакция соединения не откатилась.");
                }
                finally { _sub.Dispose(); }
            }
        }

        private sealed class StageTimer
        {
            private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
            private readonly List<string> _stages = new List<string>();
            private long _last;

            public long TotalMs => _clock.ElapsedMilliseconds;

            public void Mark(string stage)
            {
                long now = _clock.ElapsedMilliseconds;
                _stages.Add($"{stage} {now - _last} мс");
                _last = now;
            }

            public override string ToString() =>
                string.Join(", ", _stages) + (_stages.Count == 0 ? "" : ", ") + $"всего {TotalMs} мс";
        }

        private static Dictionary<long, List<long>> CopySplits(Dictionary<long, List<long>> source) =>
            source.ToDictionary(pair => pair.Key, pair => new List<long>(pair.Value));

        private static void Perform(Context c, PlannedAction a)
        {
            switch (a.Type)
            {
                case "coaxial_join": CoaxialJoin(c, a); break;
                case "tee": EndToSide(c, a); break;
                case "elbow_corner": Corner(c, a); break;
                case "jog": Jog(c, a); break;
                case "riser_to_main": RiserToMain(c, a); break;
                case "drop":
                case "side_branch": Feed(c, a); break;
                case "stub_extend": StubExtend(c, a); break;
                case "end_connect": EndConnect(c, a); break;
                case "fitting_gap": FittingGap(c, a); break;
                case "main_branch":
                case "main_row":
                case "side_run": MainBranch(c, a); break;
                default: throw new PlanFailure("no_candidate", "Неизвестный тип действия " + a.Type);
            }
        }

        // ---- Трубы ----

        private static MEPCurve PipeById(Context c, long id)
        {
            var pipe = id == 0 ? null : c.Doc.GetElement(RevitIds.ToElementId(id)) as MEPCurve;
            if (pipe == null || !pipe.IsValidObject) throw new PlanFailure("stale_plan", $"Труба {id} уже изменена или удалена.");
            return pipe;
        }

        private static Line LineOf(MEPCurve pipe)
        {
            if (pipe.Location is LocationCurve location && location.Curve is Line line && line.IsBound) return line;
            throw new PlanFailure("stale_plan", $"У трубы {RevitIds.IdOf(pipe.Id)} нет прямой оси.");
        }

        private static int NearestEnd(MEPCurve pipe, XYZ point)
        {
            Line line = LineOf(pipe);
            return line.GetEndPoint(0).DistanceTo(point) <= line.GetEndPoint(1).DistanceTo(point) ? 0 : 1;
        }

        /// <summary>Минимальная длина трубы: Revit не создаёт MEPCurve короче 1/10 дюйма, это больше ShortCurveTolerance.</summary>
        private static double MinCurve(Document doc) => Math.Max(doc.Application.ShortCurveTolerance, 0.1 / 12) + FromMm(0.5);

        private static XYZ OutwardAt(MEPCurve pipe, int end)
        {
            Line line = LineOf(pipe);
            XYZ dir = (line.GetEndPoint(1) - line.GetEndPoint(0)).Normalize();
            return end == 0 ? -dir : dir;
        }

        private static void SetEnd(Context c, MEPCurve pipe, int end, XYZ point)
        {
            Line line = LineOf(pipe);
            XYZ a = end == 0 ? point : line.GetEndPoint(0), b = end == 1 ? point : line.GetEndPoint(1);
            if (a.DistanceTo(b) <= MinCurve(c.Doc))
                throw new PlanFailure("no_room", $"Труба {RevitIds.IdOf(pipe.Id)} стала бы короче минимальной длины Revit.");
            XYZ old = line.Direction, now = (b - a).Normalize();
            if (old.DotProduct(now) <= 0)
                throw new PlanFailure("no_room", $"Труба {RevitIds.IdOf(pipe.Id)} не может быть укорочена до этой точки.");
            if (a.DistanceTo(line.GetEndPoint(0)) < 1e-9 && b.DistanceTo(line.GetEndPoint(1)) < 1e-9) return;
            ((LocationCurve)pipe.Location).Curve = Line.CreateBound(a, b);
        }

        private static Pipe NewPipe(Context c, ElementId systemType, ElementId level, XYZ a, XYZ b, double diameter)
        {
            if (a.DistanceTo(b) <= MinCurve(c.Doc))
                throw new PlanFailure("no_vertical_room", "Новая труба короче минимальной длины Revit.");
            Pipe pipe = Pipe.Create(c.Doc, systemType, c.PipeTypeId, level, a, b);
            c.NewIds.Add(RevitIds.IdOf(pipe.Id));
            Parameter size = pipe.get_Parameter(BuiltInParameter.RBS_PIPE_DIAMETER_PARAM);
            if (size == null || size.IsReadOnly || !size.Set(diameter))
                throw new PlanFailure("size_not_in_segment", "Не удалось задать диаметр новой трубы.");
            return pipe;
        }

        private static Connector Open(Element element, XYZ near, string what)
        {
            // Revit удаляет трубу, которую фитинги на концах съели целиком (короткий стояк между отводом и врезкой).
            if (element == null || !element.IsValidObject)
                throw new PlanFailure("no_vertical_room", $"{what}: Revit удалил трубу после установки фитинга, отрезок короче фитингов.");
            Connector connector = FindOpen(element, near);
            if (connector == null)
                throw new PlanFailure("stale_plan", $"{what}: нет свободного коннектора у элемента {RevitIds.IdOf(element.Id)}.");
            return connector;
        }

        private static void Note(Context c, FamilyInstance fitting)
        {
            if (fitting == null) throw new PlanFailure("no_routing_fitting", "Revit не создал фитинг.");
            c.NewIds.Add(RevitIds.IdOf(fitting.Id));
        }

        private static void RequireConnected(string what, params Connector[] connectors)
        {
            bool open;
            try
            {
                open = connectors.Any(x => !x.IsConnected);
            }
            catch (Exception ex) when (IsInvalidObject(ex))
            {
                // Revit удалил трубу, которую фитинг съел целиком: короткий стояк между отводом и врезкой.
                throw new PlanFailure("no_vertical_room", $"{what}: Revit удалил трубу после установки фитинга, отрезок короче фитингов.");
            }
            if (open)
                throw new PlanFailure("no_routing_fitting", $"{what}: после соединения коннекторы остались свободными.");
        }

        /// <summary>В Revit 2024 приходит InvalidObjectExceptionProxy; проверяем и базовый тип, и имя.</summary>
        private static bool IsInvalidObject(Exception ex) =>
            ex is Autodesk.Revit.Exceptions.InvalidObjectException || ex.GetType().Name.StartsWith("InvalidObjectException", StringComparison.Ordinal);

        private static ElementId LevelFor(Context c, Element source)
        {
            ElementId level = LevelOf(source);
            if (level == ElementId.InvalidElementId)
                throw new PlanFailure("stale_plan", "Не определён уровень исходного элемента.");
            return level;
        }

        // ---- Труба с трубой ----

        private static void CoaxialJoin(Context c, PlannedAction a)
        {
            MEPCurve p = PipeById(c, a.Primary), q = PipeById(c, a.Secondary);
            int pe = NearestEnd(p, a.PointA), qe = NearestEnd(q, a.PointB);
            XYZ target = LineOf(q).GetEndPoint(qe);
            Open(p, LineOf(p).GetEndPoint(pe), "coaxial_join");
            Open(q, target, "coaxial_join");
            if (LineOf(p).GetEndPoint(pe).DistanceTo(target) > AxisTolerance / 10) SetEnd(c, p, pe, target);
            c.Doc.Regenerate();
            Connector cp = Open(p, target, "coaxial_join"), cq = Open(q, target, "coaxial_join");
            FamilyInstance fitting = a.Transition
                ? c.Doc.Create.NewTransitionFitting(cp, cq)
                : c.Doc.Create.NewUnionFitting(cp, cq);
            Note(c, fitting);
            RequireConnected("coaxial_join", cp, cq);
        }

        /// <summary>Свободный патрубок детали: соединение вплотную или прямой отрезок трубы до встречного патрубка или конца трубы.</summary>
        private static void FittingGap(Context c, PlannedAction a)
        {
            Element owner = c.Doc.GetElement(RevitIds.ToElementId(a.Primary));
            Element partner = c.Doc.GetElement(RevitIds.ToElementId(a.Secondary));
            if (owner == null || partner == null || !owner.IsValidObject || !partner.IsValidObject)
                throw new PlanFailure("stale_plan", $"Элемент {a.Primary} или {a.Secondary} уже изменён или удалён.");
            Connector cp = Open(owner, a.PointA, "fitting_gap"), cq = Open(partner, a.PointB, "fitting_gap");
            if (cp.Origin.DistanceTo(a.PointA) > 2 * AxisTolerance || cq.Origin.DistanceTo(a.PointB) > 2 * AxisTolerance)
                throw new PlanFailure("stale_plan", $"Патрубки {a.Primary} и {a.Secondary} сместились после предпросмотра.");
            if (a.Variant == "connect")
            {
                cp.ConnectTo(cq);
                RequireConnected("fitting_gap", cp, cq);
                return;
            }
            ElementId system = SystemTypeId(partner);
            if (system == ElementId.InvalidElementId) system = SystemTypeId(owner);
            if (system == ElementId.InvalidElementId) system = cp.MEPSystem?.GetTypeId() ?? ElementId.InvalidElementId;
            if (system == ElementId.InvalidElementId)
                throw new PlanFailure("stale_plan", $"Не определён тип системы у элементов {a.Primary} и {a.Secondary}.");
            Pipe pipe = NewPipe(c, system, LevelFor(c, partner is MEPCurve ? partner : owner), cp.Origin, cq.Origin, cp.Radius * 2);
            c.Doc.Regenerate();
            Connector start = Open(pipe, cp.Origin, "fitting_gap"), end = Open(pipe, cq.Origin, "fitting_gap");
            start.ConnectTo(cp);
            end.ConnectTo(cq);
            RequireConnected("fitting_gap", cp, cq, start, end);
        }

        private static void EndToSide(Context c, PlannedAction a)
        {
            MEPCurve p = PipeById(c, a.Primary), q = MainFor(c, a.Secondary, a.PointA);
            int pe = NearestEnd(p, a.PointA);
            Line pl = LineOf(p), ql = LineOf(q);
            XYZ origin = pl.GetEndPoint(pe), u = OutwardAt(p, pe);
            if (!LineLine(origin, u, ql.GetEndPoint(0), ql.Direction, out double t1, out double t2))
                throw new PlanFailure("stale_plan", "Трубы стали параллельны.");
            XYZ x = ql.GetEndPoint(0) + ql.Direction * t2;
            if (t2 <= 0 || t2 >= ql.Length) throw new PlanFailure("stale_plan", "Точка врезки вне трубы.");
            Open(p, origin, "tee");
            // Для врезки труба заканчивается на стенке магистрали, для тройника — на её оси.
            XYZ end = JunctionPoint(a, q, x, origin);
            SetEnd(c, p, pe, end);
            c.Doc.Regenerate();
            Connector cp = Open(p, end, "tee");
            Junction(c, a, q, x, cp);
        }

        /// <summary>
        /// Ветка на другой высоте, чем магистраль: конец ветки доводится в плане до оси магистрали,
        /// дальше отвод, вертикальная труба и врезка (тройник) в магистраль.
        /// </summary>
        private static void RiserToMain(Context c, PlannedAction a)
        {
            MEPCurve p = PipeById(c, a.Primary);
            MEPCurve main = MainFor(c, a.Secondary, a.PointB);
            int pe = NearestEnd(p, a.PointA);
            if (a.Cap != 0)
            {
                Element cap = c.Doc.GetElement(RevitIds.ToElementId(a.Cap));
                if (cap == null || !cap.IsValidObject) throw new PlanFailure("stale_plan", "Заглушка уже удалена.");
                c.Doc.Delete(cap.Id);
                c.Doc.Regenerate();
            }
            XYZ origin = LineOf(p).GetEndPoint(pe);
            XYZ u = Horizontal(OutwardAt(p, pe));
            Open(p, origin, "riser_to_main");
            Line ml = LineOf(main);
            XYZ qa = ml.GetEndPoint(0), qd = Horizontal(ml.Direction);
            if (u.GetLength() < 1e-6 || qd.GetLength() < 1e-6 ||
                !LineLine(Horizontal(origin), u.Normalize(), Horizontal(qa), qd.Normalize(), out double t1, out double t2))
                throw new PlanFailure("stale_plan", "Ветка и магистраль стали параллельны.");
            XYZ foot = qa + ml.Direction * (t2 / qd.GetLength());
            if (t2 <= 0 || t2 >= qd.GetLength() * ml.Length)
                throw new PlanFailure("stale_plan", "Точка врезки вне магистрали.");
            var corner = new XYZ(foot.X, foot.Y, origin.Z);
            XYZ bottom = JunctionPoint(a, main, foot, corner);
            double dn = p.get_Parameter(BuiltInParameter.RBS_PIPE_DIAMETER_PARAM)?.AsDouble() ?? 0;
            SetEnd(c, p, pe, corner);
            c.Doc.Regenerate();
            Pipe riser = NewPipe(c, SystemTypeId(main), LevelFor(c, p), corner, bottom, dn);
            c.Doc.Regenerate();
            Connector cb = Open(p, corner, "riser_to_main"), r1 = Open(riser, corner, "riser_to_main");
            Note(c, c.Doc.Create.NewElbowFitting(cb, r1));
            RequireConnected("отвод", cb, r1);
            Connector r2 = Open(riser, bottom, "riser_to_main");
            Junction(c, a, main, foot, r2);
            c.Doc.Regenerate();
            if (!(riser.Location is LocationCurve lc) || lc.Curve.Length <= MinCurve(c.Doc))
                throw new PlanFailure("no_vertical_room", "Вертикальная труба после установки фитингов короче минимальной длины Revit.");
            if (EndConnectors(riser).Any(x => !x.IsConnected))
                throw new PlanFailure("no_routing_fitting", "У вертикальной трубы остался свободный коннектор.");
        }

        /// <summary>Разбивает трубу в точке и возвращает два свободных коннектора на разрезе.</summary>
        private static Connector[] SplitAndOpen(Context c, MEPCurve pipe, XYZ point, out MEPCurve second)
        {
            string comments = ReadComments(pipe);
            ElementId newId = PlumbingUtils.BreakCurve(c.Doc, pipe.Id, point);
            second = c.Doc.GetElement(newId) as MEPCurve;
            if (second == null) throw new PlanFailure("no_routing_fitting", "Revit не разбил трубу.");
            long original = RevitIds.IdOf(pipe.Id);
            if (!c.Splits.TryGetValue(original, out var list)) c.Splits[original] = list = new List<long>();
            long fragment = RevitIds.IdOf(second.Id);
            list.Add(fragment);
            c.NewIds.Add(fragment);
            c.ExistingPipeFragments.Add(fragment);
            if (ReadComments(second) != comments) TryWriteComments(c, second, comments);
            c.Doc.Regenerate();
            return new[] { Open(pipe, point, "break"), Open(second, point, "break") };
        }

        private static void Corner(Context c, PlannedAction a)
        {
            MEPCurve p = PipeById(c, a.Primary), q = PipeById(c, a.Secondary);
            int pe = NearestEnd(p, a.PointA), qe = NearestEnd(q, a.PointB);
            Line pl = LineOf(p), ql = LineOf(q);
            XYZ u = OutwardAt(p, pe);
            if (!LineLine(pl.GetEndPoint(pe), u, ql.GetEndPoint(0), ql.Direction, out double t1, out double t2))
                throw new PlanFailure("stale_plan", "Трубы стали параллельны.");
            XYZ x = (pl.GetEndPoint(pe) + u * t1 + ql.GetEndPoint(0) + ql.Direction * t2) * 0.5;
            Open(p, pl.GetEndPoint(pe), "elbow_corner");
            Open(q, ql.GetEndPoint(qe), "elbow_corner");
            SetEnd(c, p, pe, x);
            SetEnd(c, q, qe, x);
            c.Doc.Regenerate();
            Connector cp = Open(p, x, "elbow_corner"), cq = Open(q, x, "elbow_corner");
            Note(c, c.Doc.Create.NewElbowFitting(cp, cq));
            RequireConnected("elbow_corner", cp, cq);
        }

        private static void Jog(Context c, PlannedAction a)
        {
            MEPCurve p = PipeById(c, a.Primary), q = PipeById(c, a.Secondary);
            int pe = NearestEnd(p, a.PointA), qe = NearestEnd(q, a.PointB);
            XYZ e = LineOf(p).GetEndPoint(pe), qEnd = LineOf(q).GetEndPoint(qe), u = OutwardAt(p, pe);
            Open(p, e, "jog");
            Open(q, qEnd, "jog");
            XYZ v = qEnd - e;
            double g = v.DotProduct(u);
            if (g < -AxisTolerance) throw new PlanFailure("no_room", "Концы труб перекрываются, места для утки нет.");
            XYZ w = v - u * g;
            XYZ a1 = e + u * (g / 2), a2 = a1 + w;
            ElementId system = SystemTypeId(p), level = LevelFor(c, p);
            double dn = (p.get_Parameter(BuiltInParameter.RBS_PIPE_DIAMETER_PARAM)?.AsDouble() ?? 0);
            if (a1.DistanceTo(e) > AxisTolerance / 10) SetEnd(c, p, pe, a1);
            if (a2.DistanceTo(qEnd) > AxisTolerance / 10) SetEnd(c, q, qe, a2);
            c.Doc.Regenerate();
            Pipe middle = NewPipe(c, system, level, a1, a2, dn);
            c.Doc.Regenerate();
            Connector cp = Open(p, a1, "jog"), m1 = Open(middle, a1, "jog");
            Note(c, c.Doc.Create.NewElbowFitting(cp, m1));
            Connector cq = Open(q, a2, "jog"), m2 = Open(middle, a2, "jog");
            Note(c, c.Doc.Create.NewElbowFitting(cq, m2));
            RequireConnected("jog", cp, m1, cq, m2);
        }

        // ---- Сплинклеры ----

        private static FamilyInstance SprinklerOf(Context c, PlannedAction a, out Connector connector)
        {
            var spr = c.Doc.GetElement(RevitIds.ToElementId(a.Primary)) as FamilyInstance;
            if (spr == null || !spr.IsValidObject) throw new PlanFailure("stale_plan", "Сплинклер удалён.");
            connector = FindOpen(spr, a.PointA ?? spr.GetTransform().Origin);
            if (connector == null) throw new PlanFailure("stale_plan", "Сплинклер уже подключён.");
            return spr;
        }

        private static void MoveBranch(Context c, PlannedAction a)
        {
            var ids = new List<ElementId> { RevitIds.ToElementId(a.ShiftBranch), RevitIds.ToElementId(a.ShiftFitting) };
            if (a.ShiftCap != 0) ids.Add(RevitIds.ToElementId(a.ShiftCap));
            var branch = PipeById(c, a.ShiftBranch);
            XYZ before = LineOf(branch).GetEndPoint(0);
            int connectedBefore = ids.Sum(id => EndConnectors(c.Doc.GetElement(id)).Count(x => x.IsConnected));
            ElementTransformUtils.MoveElements(c.Doc, ids, a.ShiftVector);
            c.Doc.Regenerate();
            XYZ after = LineOf(PipeById(c, a.ShiftBranch)).GetEndPoint(0);
            int connectedAfter = ids.Sum(id => EndConnectors(c.Doc.GetElement(id)).Count(x => x.IsConnected));
            if (after.DistanceTo(before + a.ShiftVector) > 2 * AxisTolerance || connectedAfter < connectedBefore)
                throw new PlanFailure("shift_breaks_branch", "После сдвига ветка не осталась соединённой с магистралью.");
        }

        private static MEPCurve MainFor(Context c, long mainId, XYZ point)
        {
            var ids = new List<long> { mainId };
            if (c.Splits.TryGetValue(mainId, out var extra)) ids.AddRange(extra);
            MEPCurve best = null;
            double bestDistance = double.MaxValue;
            foreach (long id in ids)
            {
                PlanFailure.CheckTime(c.Budget, "выбор участка магистрали", id);
                var pipe = c.Doc.GetElement(RevitIds.ToElementId(id)) as MEPCurve;
                if (pipe == null || !pipe.IsValidObject || !(pipe.Location is LocationCurve lc) || !(lc.Curve is Line line)) continue;
                XYZ a = Horizontal(line.GetEndPoint(0)), ab = Horizontal(line.GetEndPoint(1)) - a;
                double l2 = ab.DotProduct(ab);
                if (l2 < 1e-12) continue;
                double t = Math.Max(0, Math.Min(1, (Horizontal(point) - a).DotProduct(ab) / l2));
                double distance = (Horizontal(point) - (a + ab * t)).GetLength();
                if (distance < bestDistance) { best = pipe; bestDistance = distance; }
            }
            if (best == null) throw new PlanFailure("stale_plan", "Магистральная труба удалена.");
            return best;
        }

        private static XYZ FootOn(MEPCurve pipe, XYZ point)
        {
            Line line = LineOf(pipe);
            XYZ a = Horizontal(line.GetEndPoint(0)), ab = Horizontal(line.GetEndPoint(1)) - a;
            double t = (Horizontal(point) - a).DotProduct(ab) / ab.DotProduct(ab);
            if (t <= 0 || t >= 1) throw new PlanFailure("stale_plan", "Основание перпендикуляра вне трубы.");
            return line.GetEndPoint(0) + (line.GetEndPoint(1) - line.GetEndPoint(0)) * t;
        }

        private static void Junction(Context c, PlannedAction a, MEPCurve main, XYZ foot, Connector branch)
        {
            if (a.Variant == "takeoff")
            {
                FamilyInstance takeoff = c.Doc.Create.NewTakeoffFitting(branch, main);
                Note(c, takeoff);
                RequireConnected("врезка", branch);
                c.Doc.Regenerate();
                UseOwnTap(c, takeoff, branch, a.TapSymbol?.Id);
                // Врезка должна стоять на стенке магистрали, а не внутри трубы.
                Line axis = LineOf(main);
                XYZ onAxis = axis.GetEndPoint(0) + axis.Direction * (branch.Origin - axis.GetEndPoint(0)).DotProduct(axis.Direction);
                if (branch.Origin.DistanceTo(onAxis) < OuterRadius(main) * 0.9)
                    throw new PlanFailure("no_routing_fitting", "Врезка встала внутри магистрали, а не на её стенке.");
                return;
            }
            Connector[] run = SplitAndOpen(c, main, foot, out MEPCurve second);
            Note(c, c.Doc.Create.NewTeeFitting(run[0], run[1], branch));
            RequireConnected("тройник", branch, run[0], run[1]);
        }

        /// <summary>
        /// Revit берёт семейство врезки из маршрутизации типа магистрали. Ставим врезку из правил выбранного pipeType:
        /// первую по приоритету врезку среди правил соединений. Если в правилах врезки нет, оставляем как есть.
        /// </summary>
        private static void UseOwnTap(Context c, FamilyInstance takeoff, Connector branch, ElementId selected)
        {
            ElementId wanted = selected ?? TapSymbol(c);
            if (wanted == null || takeoff.GetTypeId() == wanted) return;
            var symbol = c.Doc.GetElement(wanted) as FamilySymbol;
            if (symbol != null && !symbol.IsActive) symbol.Activate();
            string before = takeoff.Symbol?.Family?.Name;
            ElementId oldId = takeoff.Id;
            ElementId replacement = takeoff.ChangeTypeId(wanted);
            if (replacement != ElementId.InvalidElementId)
            {
                c.NewIds.Remove(RevitIds.IdOf(oldId));
                takeoff = c.Doc.GetElement(replacement) as FamilyInstance;
                if (takeoff != null) Note(c, takeoff);
            }
            c.Doc.Regenerate();
            if (takeoff == null || !takeoff.IsValidObject || !branch.IsConnected)
                throw new PlanFailure("no_routing_fitting", $"Не удалось заменить врезку «{before}» на «{symbol?.Family?.Name}»: соединение распалось.");
        }

        private static ElementId TapSymbol(Context c)
        {
            if (c.TapSymbolResolved) return c.TapSymbol;
            c.TapSymbolResolved = true;
            if (!(c.Doc.GetElement(c.PipeTypeId) is PipeType type)) return null;
            RoutingPreferenceManager manager = type.RoutingPreferenceManager;
            int count = manager.GetNumberOfRules(RoutingPreferenceRuleGroupType.Junctions);
            for (int i = 0; i < count; i++)
            {
                var symbol = c.Doc.GetElement(manager.GetRule(RoutingPreferenceRuleGroupType.Junctions, i).MEPPartId) as FamilySymbol;
                int? part = symbol?.Family?.get_Parameter(BuiltInParameter.FAMILY_CONTENT_PART_TYPE)?.AsInteger();
                if (part == null) continue;
                var kind = (PartType)part.Value;
                if (kind == PartType.TapPerpendicular || kind == PartType.TapAdjustable ||
                    kind == PartType.SpudPerpendicular || kind == PartType.SpudAdjustable)
                    return c.TapSymbol = symbol.Id;
            }
            return null;
        }

        private static double OuterRadius(MEPCurve pipe)
        {
            double outer = pipe.get_Parameter(BuiltInParameter.RBS_PIPE_OUTER_DIAMETER)?.AsDouble() ?? 0;
            if (outer <= 0) outer = pipe.get_Parameter(BuiltInParameter.RBS_PIPE_DIAMETER_PARAM)?.AsDouble() ?? 0;
            return outer / 2;
        }

        /// <summary>Точка, где ответвление встречает магистраль: для врезки — стенка трубы, для тройника — ось.</summary>
        private static XYZ JunctionPoint(PlannedAction a, MEPCurve main, XYZ foot, XYZ toward)
        {
            if (a.Variant != "takeoff") return foot;
            XYZ direction = toward - foot;
            if (direction.GetLength() < 1e-9) throw new PlanFailure("no_room", "Не определено направление ответвления.");
            return foot + direction.Normalize() * OuterRadius(main);
        }

        private static void Feed(Context c, PlannedAction a)
        {
            SprinklerOf(c, a, out Connector conn);
            if (a.HasShift) MoveBranch(c, a);
            MEPCurve main = MainFor(c, a.Secondary, conn.Origin);
            XYZ foot = FootOn(main, conn.Origin);
            FeedSprinkler(c, a, main, foot, conn, a.Type == "side_branch", SystemTypeId(main), LevelFor(c, main));
        }

        private static void FeedSprinkler(Context c, PlannedAction a, MEPCurve pipe, XYZ foot, Connector sprinkler,
            bool offset, ElementId system, ElementId level)
        {
            XYZ s = sprinkler.Origin;
            double dn = sprinkler.Radius * 2;
            XYZ corner = offset ? new XYZ(s.X, s.Y, foot.Z) : null;
            XYZ start = JunctionPoint(a, pipe, foot, corner ?? s);
            CheckLength(c, s, corner ?? start);
            Pipe drop = NewPipe(c, system, level, s, corner ?? start, dn);
            var created = new List<Pipe> { drop };
            sprinkler.ConnectTo(Open(drop, s, "sprinkler_feed"));
            if (corner != null)
            {
                CheckLength(c, start, corner);
                Pipe lateral = NewPipe(c, system, level, start, corner, dn);
                created.Add(lateral);
                JoinElbow(c, lateral, drop, corner, 90);
            }
            c.Doc.Regenerate();
            Pipe first = created[created.Count - 1];
            Junction(c, a, pipe, foot, Open(first, start, "sprinkler_feed"));
            c.Doc.Regenerate();
            if (!sprinkler.IsConnected)
                throw new PlanFailure("no_routing_fitting", "Ороситель остался неподключённым.");
            RequireClosedPipes(c, created);
        }

        private static void CheckLength(Context c, XYZ from, XYZ to)
        {
            if (from.DistanceTo(to) <= MinCurve(c.Doc))
                throw new PlanFailure("no_vertical_room", "Отрезок после учёта стенки трубы короче минимальной длины Revit.");
        }

        private static void RequireClosedPipes(Context c, IEnumerable<Pipe> pipes)
        {
            foreach (Pipe pipe in pipes)
            {
                if (!pipe.IsValidObject || !(pipe.Location is LocationCurve lc) || lc.Curve.Length <= MinCurve(c.Doc))
                    throw new PlanFailure("no_vertical_room", "После установки фитингов труба стала короче минимальной длины Revit.");
                if (EndConnectors(pipe).Any(x => !x.IsConnected))
                    throw new PlanFailure("no_routing_fitting", "У новой трубы остался свободный коннектор.");
            }
        }

        private static void JoinElbow(Context c, Pipe first, Pipe second, XYZ point, double angleDeg)
        {
            c.Doc.Regenerate();
            Connector a = Open(first, point, "sprinkler_elbow"), b = Open(second, point, "sprinkler_elbow");
            try
            {
                Note(c, c.Doc.Create.NewElbowFitting(a, b));
            }
            catch (Autodesk.Revit.Exceptions.ArgumentException ex)
            {
                throw new PlanFailure("no_routing_fitting", $"Revit не установил отвод {angleDeg:0.##}°: {ex.Message}");
            }
            catch (Autodesk.Revit.Exceptions.InvalidOperationException ex)
            {
                throw new PlanFailure("no_routing_fitting", $"Revit не установил отвод {angleDeg:0.##}°: {ex.Message}");
            }
            RequireConnected("отвод", a, b);
        }

        private static void MainBranch(Context c, PlannedAction a)
        {
            XYZ foot = a.PointB, end = a.PointA, bend = a.Bend;
            var top = new XYZ(foot.X, foot.Y, a.BranchZ);
            MEPCurve main = MainFor(c, a.Secondary, foot);
            ElementId system = SystemTypeId(main), level = LevelFor(c, main);
            double branchDn = FromMm(a.DnMm);
            bool flat = Math.Abs(top.Z - foot.Z) < 1e-9;
            XYZ next = bend ?? end;
            XYZ start = flat ? JunctionPoint(a, main, foot, next) : top;
            CheckLength(c, start, next);
            Pipe leg = NewPipe(c, system, level, start, next, branchDn);
            var run = new List<Pipe> { leg };

            if (flat)
            {
                c.Doc.Regenerate();
                Junction(c, a, main, foot, Open(leg, start, a.Type));
            }
            else
            {
                XYZ fromWall = JunctionPoint(a, main, foot, top);
                CheckLength(c, fromWall, top);
                Pipe riser = NewPipe(c, system, level, fromWall, top, branchDn);
                run.Add(riser);
                JoinElbow(c, riser, leg, top, 90);
                Junction(c, a, main, foot, Open(riser, fromWall, a.Type));
            }

            Pipe branch = leg;
            if (bend != null)
            {
                CheckLength(c, bend, end);
                branch = NewPipe(c, system, level, bend, end, branchDn);
                run.Add(branch);
                JoinElbow(c, leg, branch, bend, a.BendAngleDeg);
            }

            XYZ rowStart = bend ?? top;
            XYZ direction = Horizontal(end - rowStart).Normalize();
            var offsets = new HashSet<long>(a.OffsetMembers);
            foreach (long id in a.Members)
            {
                PlanFailure.CheckTime(c.Budget, "подключение оросителя", id);
                SprinklerOf(c, new PlannedAction { Primary = id }, out Connector connector);
                XYZ over = rowStart + direction * Horizontal(connector.Origin - rowStart).DotProduct(direction);
                FeedSprinkler(c, a, branch, over, connector, offsets.Contains(id), system, level);
            }

            CapTail(c, branch, end);
            RequireClosedPipes(c, run);
        }

        /// <summary>Заглушка на хвосте ветки: тип из правил заглушек выбранного типа трубы.</summary>
        private static void CapTail(Context c, Pipe tail, XYZ end)
        {
            Open(tail, end, "branch_cap");
            ElementId capType = ElementId.InvalidElementId;
            if (c.Doc.GetElement(c.PipeTypeId) is PipeType type &&
                type.RoutingPreferenceManager.GetNumberOfRules(RoutingPreferenceRuleGroupType.Caps) > 0)
                capType = type.RoutingPreferenceManager.GetRule(RoutingPreferenceRuleGroupType.Caps, 0).MEPPartId;
            try
            {
                PlumbingUtils.PlaceCapOnOpenEnds(c.Doc, tail.Id, capType);
                c.Doc.Regenerate();
                foreach (Element cap in PhysicalRefs(tail.ConnectorManager).Select(x => x.Remote.Owner).Where(IsCap))
                    c.NewIds.Add(RevitIds.IdOf(cap.Id));
            }
            catch (Exception ex)
            {
                throw new PlanFailure("no_routing_fitting", $"Заглушка на хвосте ветки не поставлена: {ex.Message}");
            }
        }

        /// <summary>Конец трубы уже в коннекторе сплинклера: при необходимости подтягиваем на миллиметры и соединяем.</summary>
        private static void EndConnect(Context c, PlannedAction a)
        {
            SprinklerOf(c, a, out Connector conn);
            MEPCurve pipe = PipeById(c, a.Secondary);
            int end = NearestEnd(pipe, a.PointB);
            XYZ e = LineOf(pipe).GetEndPoint(end), s = conn.Origin;
            Connector pc = Open(pipe, e, "end_connect");
            if (e.DistanceTo(s) > 1.0 / MmPerFoot)
            {
                SetEnd(c, pipe, end, s);
                c.Doc.Regenerate();
                pc = Open(pipe, s, "end_connect");
            }
            // После увеличения Ду ветки труба шире патрубка оросителя: прямое соединение Revit не сохраняет
            // («Семейство подключено к сети и больше не может сохранять соединение»). Ставим переход на короткой трубе Ду оросителя.
            double sprinklerDn = conn.Radius * 2;
            // Только если Ду этой трубы увеличен сейчас: прежнее несовпадение Ду Revit принимает при прямом соединении.
            if (c.Resized.Contains(RevitIds.IdOf(pipe.Id)) && Math.Abs(PipeDiameter(pipe) - sprinklerDn) > FromMm(1))
            {
                XYZ cut = s - OutwardAt(pipe, end) * FromMm(TransitionRoomMm);
                SetEnd(c, pipe, end, cut);
                c.Doc.Regenerate();
                Pipe tail = NewPipe(c, SystemTypeId(pipe), LevelFor(c, pipe), cut, s, sprinklerDn);
                c.Doc.Regenerate();
                Connector pipeEnd = Open(pipe, cut, "end_connect"), tailStart = Open(tail, cut, "end_connect");
                Note(c, c.Doc.Create.NewTransitionFitting(pipeEnd, tailStart));
                RequireConnected("end_connect", pipeEnd, tailStart);
                pc = Open(tail, s, "end_connect");
            }
            conn.ConnectTo(pc);
            if (!conn.IsConnected) throw new PlanFailure("no_routing_fitting", "Сплинклер не соединился с концом трубы.");
        }

        private static void StubExtend(Context c, PlannedAction a)
        {
            FamilyInstance spr = SprinklerOf(c, a, out Connector conn);
            MEPCurve stub = PipeById(c, a.Secondary);
            int end = NearestEnd(stub, a.PointA);
            Element cap = c.Doc.GetElement(RevitIds.ToElementId(a.Cap));
            if (cap == null || !cap.IsValidObject) throw new PlanFailure("stale_plan", "Заглушка уже удалена.");
            c.Doc.Delete(cap.Id);
            c.Doc.Regenerate();
            XYZ s = conn.Origin;
            XYZ e = LineOf(stub).GetEndPoint(end), u = OutwardAt(stub, end);
            Open(stub, e, "stub_extend");
            double dn = conn.Radius * 2;
            if (a.Variant == "straight")
            {
                SetEnd(c, stub, end, s);
                c.Doc.Regenerate();
                Connector at = Open(stub, s, "stub_extend");
                conn.ConnectTo(at);
            }
            else
            {
                double f = (s - e).DotProduct(u);
                XYZ corner = e + u * f;
                if (f > AxisTolerance) SetEnd(c, stub, end, corner);
                c.Doc.Regenerate();
                Pipe drop = NewPipe(c, SystemTypeId(stub), LevelFor(c, stub), corner, s, dn);
                c.Doc.Regenerate();
                conn.ConnectTo(Open(drop, s, "stub_extend"));
                Connector cs = Open(stub, corner, "stub_extend"), cd = Open(drop, corner, "stub_extend");
                Note(c, c.Doc.Create.NewElbowFitting(cs, cd));
                RequireConnected("stub_extend", cs, cd);
            }
            if (!conn.IsConnected) throw new PlanFailure("no_routing_fitting", "Сплинклер остался неподключённым.");
        }
    }
}
