using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using PluginForRevit2022.Core.Annotations;
using PluginForRevit2022.Core.Piping;

namespace PluginForRevit2022.Core
{
    internal static class ArrangeAnnotationsOperations
    {
        internal const double MaxShiftMm = 3000;
        internal const double NoLeaderShiftMm = 300;
        internal const int BatchSize = 200;

        internal static Dictionary<string, object> Arrange(UIDocument ui, long? viewId,
            IEnumerable<long> ids, IEnumerable<string> categories, bool onlyPlaced,
            double maxShiftMm, double noLeaderShiftMm, int batchSize, bool dryRun, string mode = null,
            string profile = null, IReadOnlyDictionary<string, string> systemMap = null, int maxItems = 200)
        {
            Document doc = ui.Document;
            View view = viewId.HasValue ? doc.GetElement(RevitIds.ToElementId(viewId.Value)) as View : ui.ActiveView;
            string requestedMode = string.IsNullOrWhiteSpace(mode) ? "arrange" : mode.Trim().ToLowerInvariant();
            if (requestedMode != "arrange" && requestedMode != "check")
                throw new ArgumentException("mode: arrange или check.");
            bool check = requestedMode == "check";
            if (view is View3D view3D && (!view3D.IsLocked || view3D.IsPerspective))
                throw new ArgumentException("Для разводки аннотаций выберите закреплённый ортогональный 3D-вид.");
            if (view == null || view.IsTemplate || !(view is ViewPlan || view is ViewSection || view is ViewDrafting ||
                view.ViewType == ViewType.Legend || view is View3D))
                throw new ArgumentException("Разводка аннотаций доступна на планах, разрезах, фасадах и чертёжных видах.");
            if (!(maxShiftMm >= 0 && maxShiftMm <= MaxShiftMm))
                throw new ArgumentException($"maxShiftMm должен быть от 0 до {MaxShiftMm} мм.");
            if (!(noLeaderShiftMm >= 0 && noLeaderShiftMm <= MaxShiftMm))
                throw new ArgumentException($"noLeaderShiftMm должен быть от 0 до {MaxShiftMm} мм.");
            if (batchSize < 1)
                throw new ArgumentException("batchSize должен быть положительным целым числом.");

            ICollection<ElementId> selectedIds = ids?.Distinct().Select(RevitIds.ToElementId).ToList();
            if (selectedIds == null)
            {
                var selection = ui.Selection.GetElementIds();
                if (selection.Count > 0) selectedIds = selection;
            }
            if (categories != null && !categories.Any()) categories = null;
            if (check)
                return Check(doc, view, selectedIds, categories, onlyPlaced, profile, systemMap, maxItems);
            if (dryRun)
                return AnnotationArranger.Arrange(doc, view, selectedIds, categories, onlyPlaced,
                    maxShiftMm, noLeaderShiftMm, batchSize, true, profile: profile, systemMap: systemMap);

            const string transactionName = "AerBIM: разводка аннотаций";
            using (ViewSession.Open(doc, view))
            using (var group = new TransactionGroup(doc, transactionName))
            {
                RevitTransactions.Start(group);
                Dictionary<string, object> result;
                using (var transaction = ModelTransaction.Start(doc, transactionName))
                {
                    result = AnnotationArranger.Arrange(doc, view, selectedIds, categories, onlyPlaced,
                        maxShiftMm, noLeaderShiftMm, batchSize, false, profile: profile, systemMap: systemMap);
                    if (result["moved"] is ICollection<Dictionary<string, object>> moved && moved.Count > 0)
                        transaction.Commit();
                    else return result;
                }
                RevitTransactions.AssimilateOrThrow(group);
                return result;
            }
        }

        /// <summary>
        /// Решение пользователя (ПТ, 2026-12-11): продольная цепочка ветки, начинающаяся на оси магистрали, привязана к ней.
        /// Признак — среди ссылок есть труба вдоль линии размера (ветка) и труба поперёк неё (магистраль).
        /// </summary>
        private static bool FromTrunkAxis(Dimension dimension, IEnumerable<MEPCurve> pipes)
        {
            if (!(dimension.Curve is Line line)) return false;
            XYZ direction = new XYZ(line.Direction.X, line.Direction.Y, 0);
            if (direction.GetLength() < 1e-9) return false;
            direction = direction.Normalize();
            bool along = false, across = false;
            foreach (var pipe in pipes)
            {
                if (!((pipe.Location as LocationCurve)?.Curve is Line axis)) continue;
                XYZ flat = new XYZ(axis.Direction.X, axis.Direction.Y, 0);
                if (flat.GetLength() < 1e-6) continue;
                double dot = Math.Abs(flat.Normalize().DotProduct(direction));
                if (dot > 0.999) along = true;
                else if (dot < 0.001) across = true;
            }
            return along && across;
        }

        private static Dictionary<string, object> Check(Document doc, View view, ICollection<ElementId> selectedIds,
            IEnumerable<string> categories, bool onlyPlaced, string profile,
            IReadOnlyDictionary<string, string> systemMap, int maxItems)
        {
            if (maxItems < 1 || maxItems > 1000)
                throw new ArgumentException("maxItems должен быть от 1 до 1000.");
            var warnings = new List<string>();
            var anchorWarnings = new HashSet<string>();
            var counts = new[] { "rounding", "unanchored_chain", "long_chain", "absolute_elevation",
                "mixed_elevation_direction", "duplicate_elevation", "overlap", "unknown_system", "profile_missing" }
                .ToDictionary(kind => kind, _ => 0);
            var issues = new List<Dictionary<string, object>>();
            var counted = new HashSet<(long Id, string Kind)>();
            void Report(long id, string kind, string reason, Dictionary<string, object> details = null)
            {
                if (!counted.Add((id, kind))) return;
                counts[kind]++;
                if (issues.Count < maxItems)
                {
                    var item = details ?? new Dictionary<string, object>();
                    item["id"] = id;
                    item["kind"] = kind;
                    item["reason"] = reason;
                    issues.Add(item);
                }
            }

            var profiles = AnnotationProfiles.Read(doc);
            var annotations = new FilteredElementCollector(doc, view.Id).WhereElementIsNotElementType()
                .ToElements().Where(element => AnnotationCategory(element) != null).OrderBy(element => RevitIds.IdOf(element.Id)).ToList();
            var chosenCategories = new HashSet<string>(categories ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);
            var selected = selectedIds == null ? null : new HashSet<ElementId>(selectedIds);
            var scope = new HashSet<long>(annotations.Where(element =>
                (selected == null || selected.Contains(element.Id)) &&
                (chosenCategories.Count == 0 || chosenCategories.Contains(AnnotationCategory(element))) &&
                (!onlyPlaced || AnnotationMark.IsPlaced(element))).Select(element => RevitIds.IdOf(element.Id)));

            var dimensions = annotations.OfType<Dimension>().Where(d => !(d is SpotDimension) && d.Curve is Line).ToList();
            var referencedPipes = dimensions.ToDictionary(dimension => dimension.Id,
                dimension => DimensionOperations.LocalDimensionPipes(dimension).Distinct().ToList());
            var anchored = new HashSet<ElementId>(dimensions.Where(dimension => referencedPipes[dimension.Id].Count > 0 &&
                DimensionOperations.HasBuildingWitness(dimension, anchorWarnings)).Select(dimension => dimension.Id));
            var anchoredPipes = new HashSet<ElementId>(anchored.SelectMany(id => referencedPipes[id]).Select(pipe => pipe.Id));
            var groupedPipes = new HashSet<ElementId>();
            if (anchoredPipes.Count > 0)
            {
                var runs = PipeRuns.Build(doc, view, null, null, 0, 0, includeAccessories: true).Runs;
                foreach (var group in PipeRuns.TransverseGroups(runs.Where(run => !run.IsRiser), 1000)
                    .Where(group => group.Count > 1 && group.SelectMany(run => run.Pipes).Any(pipe => anchoredPipes.Contains(pipe.Id))))
                    foreach (var pipe in group.SelectMany(run => run.Pipes))
                        groupedPipes.Add(pipe.Id);
            }

            AnnotationProfile Resolve(long id, IEnumerable<Element> elements)
            {
                var resolutions = elements.Select(element =>
                    AnnotationProfiles.Resolve(doc, view, element, profile, systemMap, profiles)).ToList();
                if (resolutions.Count == 0) return null;
                var matching = resolutions.Where(r => r.Profile != null).Select(r => r.Profile)
                    .GroupBy(item => item.Name, StringComparer.OrdinalIgnoreCase).ToList();
                if (matching.Count == 1 && resolutions.All(r => r.Profile != null)) return matching[0].First();
                bool missingProfile = resolutions.All(r => r.Reason == "profile_not_configured");
                Report(id, missingProfile ? "profile_missing" : "unknown_system",
                    missingProfile ? "Система определена, но профиль не записан в проект: set_annotation_profile."
                        : "Укажите profile или systemMap, либо настройте профили проекта.",
                    new Dictionary<string, object>
                    {
                        ["systems"] = resolutions.Select(r => r.System).Where(value => !string.IsNullOrEmpty(value)).Distinct().ToArray(),
                        ["matches"] = resolutions.SelectMany(r => r.Matches ?? Array.Empty<string>()).Distinct().ToArray(),
                        ["details"] = resolutions.Select(r => r.Reason).Where(reason => !string.IsNullOrEmpty(reason)).Distinct().ToArray(),
                    });
                return null;
            }

            foreach (var dimension in dimensions.Where(dimension => scope.Contains(RevitIds.IdOf(dimension.Id))))
            {
                var pipes = referencedPipes[dimension.Id];
                var targets = pipes.Cast<Element>().Concat(AnnotationTargets(dimension).Where(IsSprinkler)).Distinct().ToList();
                if (targets.Count == 0) continue;
                long id = RevitIds.IdOf(dimension.Id);
                AnnotationProfile resolved = Resolve(id, targets);
                if (doc.GetElement(dimension.GetTypeId()) is DimensionType type)
                {
                    try
                    {
                        double mm = DimensionOperations.DimensionAccuracyMm(type);
                        if (mm > 10.000001) Report(id, "rounding", $"Точность типа размера — {mm:0.###} мм, предел — 10 мм.");
                    }
                    catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ApplicationException || ex is InvalidOperationException)
                    {
                        warnings.Add($"Размер {id}: не удалось прочитать точность. {ex.Message}");
                    }
                }
                if (!anchored.Contains(dimension.Id) && !FromTrunkAxis(dimension, pipes) &&
                    !DimensionOperations.HasBuildingWitness(dimension, anchorWarnings) &&
                    (pipes.Count == 0 || pipes.Any(pipe => !groupedPipes.Contains(pipe.Id))))
                    Report(id, "unanchored_chain", "У цепочки нет привязки к стене или колонне и подтверждённой привязанной цепочки в группе.");
                int cap = resolved?.MaxSegments ?? 12;
                int segments = Math.Max(1, dimension.NumberOfSegments);
                if (segments > cap) Report(id, "long_chain", $"Сегментов: {segments}, предел: {cap}.");
            }

            foreach (var tag in annotations.OfType<IndependentTag>().Where(tag => scope.Contains(RevitIds.IdOf(tag.Id))))
                Resolve(RevitIds.IdOf(tag.Id), TagTargets(tag).Where(IsPipe));

            var spots = annotations.OfType<SpotDimension>().Where(spot =>
                RevitIds.IdOf(spot.Category.Id) == (long)BuiltInCategory.OST_SpotElevations).ToList();
            var directions = new Dictionary<long, int>();
            var elevations = new Dictionary<ElementId, List<(long Id, double Value)>>();
            foreach (var spot in spots)
            {
                long id = RevitIds.IdOf(spot.Id);
                var targets = AnnotationTargets(spot).Where(IsPipe).Distinct().ToList();
                if (targets.Count == 0) continue;
                bool inScope = scope.Contains(id);
                if (inScope)
                {
                    Resolve(id, targets);
                    var type = doc.GetElement(spot.GetTypeId());

                    if (DimensionOperations.IsAbsolutePipeElevation(type))
                        Report(id, "absolute_elevation", "Тип отметки использует абсолютную высоту.");
                }

                try
                {
                    if (spot.HasLeader)
                    {
                        double vertical = (spot.LeaderEndPosition - spot.Origin).DotProduct(view.UpDirection);
                        if (Math.Abs(vertical) > 1e-6) directions.Add(id, Math.Sign(vertical));
                    }
                    foreach (Element target in targets)
                    {
                        if (!elevations.TryGetValue(target.Id, out var seen))
                            elevations[target.Id] = seen = new List<(long Id, double Value)>();
                        double? elevation = spot.Value;
                        if (!elevation.HasValue) continue;
                        long? earlier = seen.Where(value => DimensionOperations.SamePipeElevation(value.Value, elevation.Value))
                            .Select(value => (long?)value.Id).FirstOrDefault();
                        if (inScope && earlier.HasValue)
                            Report(id, "duplicate_elevation", $"На этой трубе уже есть отметка ID {earlier.Value} с той же высотой (допуск 10 мм).");
                        seen.Add((id, elevation.Value));
                    }
                }
                catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ApplicationException || ex is InvalidOperationException)
                {
                    warnings.Add($"Отметка {id}: не удалось прочитать геометрию. {ex.Message}");
                }
            }

            foreach (var duplicate in DimensionOperations.DuplicatePipeElevations(doc, view, profiles, profile, systemMap, warnings))
                if (scope.Contains(duplicate.Id)) Report(duplicate.Id, "duplicate_elevation", duplicate.Reason);

            if (directions.Values.Contains(-1) && directions.Values.Contains(1))
                foreach (var item in directions.Where(item => item.Value > 0 && scope.Contains(item.Key)))
                    Report(item.Key, "mixed_elevation_direction", "Выноска направлена вверх, на этом виде есть и выноски вниз.");

            if (scope.Count > 0)
                foreach (var conflict in AnnotationArranger.InspectConflicts(doc, view, scope, warnings))
                    Report(conflict.Id, "overlap", conflict.Reason,
                        new Dictionary<string, object> { ["otherId"] = conflict.OtherId });
            warnings.AddRange(anchorWarnings);
            return new Dictionary<string, object>
            {
                ["mode"] = "check", ["dryRun"] = true, ["view"] = view.Name, ["checked"] = scope.Count,
                ["counts"] = counts, ["items"] = issues, ["truncated"] = counts.Values.Sum() > issues.Count,
                ["profiles"] = profiles.Select(item => item.Name).ToArray(), ["warnings"] = warnings,
            };
        }

        private static string AnnotationCategory(Element element)
        {
            if (element is IndependentTag) return "tags";
            if (element is Dimension) return "dimensions";
            if (element is TextNote) return "textNotes";
            return null;
        }

        internal static IEnumerable<Element> AnnotationTargets(Dimension dimension)
        {
            if (dimension.References == null) yield break;
            foreach (Reference reference in dimension.References)
            {
                var element = dimension.Document.GetElement(reference.ElementId);
                if (element is RevitLinkInstance link && reference.LinkedElementId != ElementId.InvalidElementId)
                    element = link.GetLinkDocument()?.GetElement(reference.LinkedElementId);
                if (element != null) yield return element;
            }
        }

        internal static IEnumerable<Element> TagTargets(IndependentTag tag)
        {
            foreach (LinkElementId id in RevitCompat.TaggedElements(tag))
            {
                var target = tag.Document.GetElement(id.HostElementId);
                if (target == null && tag.Document.GetElement(id.LinkInstanceId) is RevitLinkInstance link)
                    target = link.GetLinkDocument()?.GetElement(id.LinkedElementId);
                if (target != null) yield return target;
            }
        }

        internal static bool IsPipe(Element element) => element is MEPCurve && element.Category != null &&
            RevitIds.IdOf(element.Category.Id) == (long)BuiltInCategory.OST_PipeCurves;

        internal static bool IsSprinkler(Element element) => element.Category != null &&
            RevitIds.IdOf(element.Category.Id) == (long)BuiltInCategory.OST_Sprinklers;

        // Расстановщики уже работают в транзакции. При обычной ошибке разводки
        // оставляем созданные аннотации и сообщаем, что осталось проверить.
        /// <summary>Возвращает id новых аннотаций, у которых наложение осталось; null, если разводка не выполнена.</summary>
        internal static HashSet<long> ArrangePlaced(Document doc, View view, ICollection<ElementId> createdIds,
            bool moveTextNotes, List<string> warnings, Dictionary<string, object> report,
            string profile = null, IReadOnlyDictionary<string, string> systemMap = null)
        {
            if (createdIds.Count == 0) return new HashSet<long>();
            try
            {
                var result = AnnotationArranger.Arrange(doc, view, createdIds, null, false,
                    MaxShiftMm, NoLeaderShiftMm, BatchSize, false, moveTextNotes, includeConflictingNeighbors: true, profile: profile, systemMap: systemMap);
                report["arrangement"] = result;
                report["conflictsAfter"] = result["conflictsAfter"];
                if (result["unresolved"] is IEnumerable<Dictionary<string, object>> unresolved)
                {
                    var newIds = new HashSet<long>(createdIds.Select(RevitIds.IdOf));
                    var left = new HashSet<long>(unresolved.Select(item => item["id"]).OfType<long>().Where(newIds.Contains));
                    report["overlap"] = left.Count;
                    return left;
                }
                return new HashSet<long>();
            }
            catch (Exception ex) when (!(ex is Autodesk.Revit.Exceptions.RegenerationFailedException))
            {
                warnings.Add($"Аннотации установлены. Разводка не завершена: {ex.Message}");
                report["conflictsAfter"] = null;
                PluginLog.Error("annotations.arrange_after_placement", ex);
                return null;
            }
        }
    }
}
