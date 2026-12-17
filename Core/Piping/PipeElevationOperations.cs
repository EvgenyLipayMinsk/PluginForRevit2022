using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using PluginForRevit2022.Core.Annotations;
using PluginForRevit2022.Core.Piping;

namespace PluginForRevit2022.Core
{
    internal static partial class DimensionOperations
    {
        private const double PipeElevationToleranceMm = 10;
        private sealed class PipeElevation
        {
            public PipeRun Run;
            public SpotDimensionType Type;
            public Level BaseLevel;
            public AnnotationProfile Profile;
            public string System;
            public MEPCurve Pipe;
            public Reference Reference;
            public XYZ Point;
            public XYZ Bend;
            public XYZ End;
            public long? ExistingId;
            public long? CreatedId;
        }

        public static Dictionary<string, object> ElevatePipes(Document doc, string viewName,
            ICollection<ElementId> selectedIds, IEnumerable<string> systems, string profile,
            IReadOnlyDictionary<string, string> systemMap, double minLengthMm, double minDnMm, double parallelMaxMm,
            bool dryRun, bool arrange, bool moveTextNotes)
        {
            var view = OpsCommon.ViewOrActive(doc, viewName);
            bool isPlan = view is ViewPlan && (view.ViewType == ViewType.FloorPlan || view.ViewType == ViewType.CeilingPlan);
            bool is3D = view is View3D;
            if (view == null || view.IsTemplate || (!isPlan && !is3D))
                throw new ArgumentException("Для отметок выберите план этажа, потолка или закреплённый 3D-вид.");
            if (view is View3D spatial && (!spatial.IsLocked || spatial.IsPerspective))
                throw new ArgumentException("Для отметок закрепите ортогональный 3D-вид.");
            ValidatePipeDimensionDistance(parallelMaxMm, nameof(parallelMaxMm));

            var settings = AnnotationProfiles.Read(doc);
            var types = new FilteredElementCollector(doc).OfClass(typeof(SpotDimensionType)).Cast<SpotDimensionType>()
                .Where(type => type.StyleType == DimensionStyleType.SpotElevation).ToList();
            var warnings = new List<string>();
            var plan = PipeRuns.Build(doc, view, null, systems, minLengthMm, minDnMm, includeAccessories: true);
            var selected = new HashSet<ElementId>(selectedIds ?? Array.Empty<ElementId>());
            bool InScope(PipeRun run) => selected.Count == 0 || run.Pipes.Any(pipe => selected.Contains(pipe.Id));
            var skipped = plan.Skipped.Where(skip => selected.Count == 0 || skip.PipeIds.Any(id => selected.Contains(RevitIds.ToElementId(id))))
                .Select(skip => PipeDimensionSkip(skip.PipeIds, skip.Reason)).ToList();
            var marked = PipeElevationIndex(doc, view, warnings);
            var candidates = new List<PipeElevation>();
            var options = new Options { View = view, ComputeReferences = true };
            foreach (PipeRun run in plan.Runs.Where(InScope))
            {
                void Skip(string reason) => skipped.Add(PipeDimensionSkip(PipeIds(run), reason));
                if (run.IsRiser) { Skip("riser"); continue; }
                var resolutions = ResolveRun(doc, view, run, profile, systemMap, settings);
                var choice = CommonRunProfile(resolutions);
                if (choice == null)
                {
                    var item = PipeDimensionSkip(PipeIds(run), "unknown_system");
                    item["systems"] = resolutions.Select(value => value.System).Where(value => !string.IsNullOrEmpty(value)).Distinct().ToArray();
                    item["matches"] = resolutions.SelectMany(value => value.Matches ?? Array.Empty<string>()).Distinct().ToArray();
                    item["details"] = resolutions.Select(value => value.Reason).Where(value => !string.IsNullOrEmpty(value))
                        .DefaultIfEmpty("conflicting_system").Distinct().ToArray();
                    skipped.Add(item);
                    continue;
                }
                string system = string.Join(", ", resolutions.Select(value => value.System).Where(value => !string.IsNullOrEmpty(value))
                    .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(value => value, StringComparer.OrdinalIgnoreCase));
                if (isPlan && !choice.ElevationsOnPlan) { Skip("profile_disallows_plan"); continue; }
                var type = types.FirstOrDefault(item =>
                    string.Equals(item.Name, choice.ElevationType, StringComparison.OrdinalIgnoreCase));
                string basis = ElevationBasis(type);
                var basisKind = ClassifyElevationBasis(basis);
                bool relativeType = basisKind == ElevationBasisKind.Relative;
                if (type == null || IsAbsolutePipeElevation(type) ||
                    (basisKind != ElevationBasisKind.ProjectBase && !relativeType))
                {
                    string reason = type == null ? "unknown_elevation_type" :
                        IsAbsolutePipeElevation(type) ? "absolute_elevation_type" : "project_elevation_type_required";
                    var item = PipeDimensionSkip(PipeIds(run), reason);
                    item["profile"] = choice.Name;
                    item["system"] = system;
                    item["elevationType"] = choice.ElevationType;
                    item["elevationBase"] = basis;
                    skipped.Add(item);
                    continue;
                }
                var line = (Line)((LocationCurve)run.LongestPipe.Location).Curve;
                bool constant = SamePipeElevation(run.Start.Z, run.End.Z);
                double[] stations = constant ? new[] { 0.5 } : new[] { 0.1, 0.9 };
                bool found = false;
                foreach (double station in stations)
                {
                    XYZ target = constant ? line.Evaluate(station, true) : run.Start + (run.End - run.Start) * station;
                    var host = run.Pipes.Select(pipe => (Pipe: pipe, Axis: (Line)((LocationCurve)pipe.Location).Curve))
                        .Select(item => (item.Pipe, Point: item.Axis.Evaluate(Math.Max(0.01, Math.Min(0.99,
                            item.Axis.ComputeNormalizedParameter(item.Axis.Project(target).Parameter))), true)))
                        .OrderBy(item => item.Point.DistanceTo(target)).First();
                    var existingId = run.Pipes.SelectMany(pipe => marked.TryGetValue(pipe.Id, out var marks)
                            ? marks : Enumerable.Empty<(long Id, double Elevation)>())
                        .Where(mark => SamePipeElevation(mark.Elevation, host.Point.Z))
                        .Select(mark => (long?)mark.Id).FirstOrDefault();
                    var reference = existingId.HasValue ? null : PipeAxisReference(host.Pipe,
                        DimensionGeometry(host.Pipe.get_Geometry(options), Transform.Identity).ToList(), out _);
                    if (reference == null && !existingId.HasValue) continue;
                    Level baseLevel = relativeType ? (view as ViewPlan)?.GenLevel ?? host.Pipe.ReferenceLevel : null;
                    if (relativeType && baseLevel == null && !existingId.HasValue)
                    { Skip("unknown_relative_level"); continue; }
                    double offset = RevitText.ToFeet(Math.Max(1, choice.LeaderOffsetPaperMm) * view.Scale);
                    XYZ bend = host.Point - view.UpDirection * offset + view.RightDirection * (offset / 2);
                    candidates.Add(new PipeElevation
                    {
                        Run = run, Profile = choice, Type = type, BaseLevel = baseLevel, System = system,
                        Pipe = host.Pipe, Point = host.Point, Reference = reference, Bend = bend,
                        End = bend + view.RightDirection * (offset / 2), ExistingId = existingId,
                    });
                    found = true;
                }
                if (!found && !skipped.Any(item => Equals(item["reason"], "unknown_relative_level") &&
                    ((IReadOnlyList<long>)item["pipeIds"]).SequenceEqual(PipeIds(run)))) Skip("no_reference");
            }

            var branchSkips = RepeatedPipeBranches(plan.Runs, candidates);
            var toPlace = new List<PipeElevation>();
            var representatives = new List<PipeElevation>();
            foreach (var candidate in candidates.OrderByDescending(item => item.ExistingId.HasValue)
                .ThenByDescending(item => item.Run.LengthMm).ThenBy(item => RevitIds.IdOf(item.Pipe.Id)))
            {
                // Проверяем каждого участника относительно выбранной отметки, чтобы цепочка допусков не скрывала разные высоты.
                bool parallel = !branchSkips.Extremes.Contains(candidate) && representatives.Any(other =>
                    ParallelElevation(other, candidate, parallelMaxMm));
                if (candidate.ExistingId.HasValue)
                {
                    representatives.Add(candidate);
                    skipped.Add(PipeDimensionSkip(PipeIds(candidate.Run), "already_elevated"));
                }
                else if (branchSkips.Omitted.Contains(candidate) || parallel)
                    skipped.Add(PipeDimensionSkip(PipeIds(candidate.Run), parallel ? "parallel_group" : "alternate_branch"));
                else
                {
                    representatives.Add(candidate);
                    toPlace.Add(candidate);
                }
            }

            var result = new Dictionary<string, object>
            {
                ["view"] = view.Name, ["dryRun"] = dryRun, ["planned"] = toPlace.Count,
                ["skipped"] = skipped, ["warnings"] = warnings,
            };
            if (skipped.Any(item => Equals(item["reason"], "unknown_system") ||
                Equals(item["reason"], "unknown_elevation_type") || Equals(item["reason"], "absolute_elevation_type") ||
                Equals(item["reason"], "project_elevation_type_required") || Equals(item["reason"], "unknown_relative_level")))
            {
                result["needsInput"] = "Укажите profile или systemMap, проверьте тип отметки: база «Базовая точка проекта» (±0.000) или «Относительно» с уровнем труб.";
                result["profiles"] = settings.Select(item => item.Name).ToArray();
                result["elevationTypes"] = types.Select(item => item.Name).OrderBy(name => name).ToArray();
            }
            if (!dryRun && toPlace.Count > 0) PlacePipeElevations(doc, view, toPlace, arrange, moveTextNotes, skipped, warnings, result);
            result["created"] = toPlace.Count(item => item.CreatedId.HasValue);
            result["plan"] = toPlace.Select(item => new
            {
                pipeId = RevitIds.IdOf(item.Pipe.Id), runPipeIds = PipeIds(item.Run), profile = item.Profile.Name,
                elevationType = item.Type.Name, relativeLevelId = item.BaseLevel == null ? (long?)null : RevitIds.IdOf(item.BaseLevel.Id), pointMm = DimensionPointMm(item.Point), bendMm = DimensionPointMm(item.Bend),
                endMm = DimensionPointMm(item.End), elevationId = item.CreatedId,
            }).ToArray();
            return result;
        }

        private static bool ParallelElevation(PipeElevation other, PipeElevation candidate, double gapMm) =>
            other.Run != candidate.Run && Together(other, candidate) &&
            SamePipeElevation(other.Run.Start.Z, other.Run.End.Z) &&
            SamePipeElevation(candidate.Run.Start.Z, candidate.Run.End.Z) &&
            PipeRuns.ParallelNeighbors(other.Run, candidate.Run, gapMm, 0.7);

        internal static IEnumerable<(long Id, string Reason)> DuplicatePipeElevations(Document doc, View view,
            IReadOnlyList<AnnotationProfile> profiles, string profile, IReadOnlyDictionary<string, string> systemMap,
            List<string> warnings)
        {
            var marks = PipeElevationIndex(doc, view, warnings);
            if (marks.Count == 0) yield break;
            var runs = PipeRuns.Build(doc, view, null, null, 0, 0, includeAccessories: true).Runs
                .Where(run => !run.IsRiser).ToList();
            var candidates = new List<PipeElevation>();
            var spots = new List<PipeElevation>();
            foreach (var run in runs)
            {
                var resolutions = ResolveRun(doc, view, run, profile, systemMap, profiles);
                var choice = CommonRunProfile(resolutions);
                string system = string.Join(", ", resolutions.Select(value => value.System).Where(value => !string.IsNullOrEmpty(value))
                    .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(value => value, StringComparer.OrdinalIgnoreCase));
                var midpoint = (run.Start + run.End) / 2;
                if (choice != null)
                    candidates.Add(new PipeElevation { Run = run, Point = midpoint, Profile = choice, System = system });
                foreach (var mark in run.Pipes.SelectMany(pipe => marks.TryGetValue(pipe.Id, out var matches)
                    ? matches : Enumerable.Empty<(long Id, double Elevation)>()).Distinct())
                    spots.Add(new PipeElevation { Run = run, Point = new XYZ(midpoint.X, midpoint.Y, mark.Elevation),
                        Profile = choice, System = system, ExistingId = mark.Id });
            }

            var branches = RepeatedPipeBranches(runs, candidates);
            var omitted = new HashSet<PipeRun>(branches.Omitted.Select(item => item.Run));
            var extremes = new HashSet<PipeRun>(branches.Extremes.Select(item => item.Run));
            var representatives = new List<PipeElevation>();
            foreach (var spot in spots.OrderBy(item => item.ExistingId))
            {
                long id = spot.ExistingId.Value;
                var earlier = representatives.FirstOrDefault(item =>
                    (item.Run == spot.Run && SamePipeElevation(item.Point.Z, spot.Point.Z)) ||
                    (spot.Profile != null && !extremes.Contains(spot.Run) && ParallelElevation(item, spot, 1000)));
                if (earlier != null)
                    yield return (id, $"Отметка ID {earlier.ExistingId} уже показывает ту же высоту прямого участка или пачки (допуск 10 мм).");
                else if (omitted.Contains(spot.Run))
                    yield return (id, "Лишняя отметка в ряду одинаковых ответвлений: отмечаются крайние и ответвления через одно.");
                else
                    representatives.Add(spot);
            }
        }
        private static bool Together(PipeElevation a, PipeElevation b) => a.Profile == b.Profile &&
            string.Equals(a.System, b.System, StringComparison.OrdinalIgnoreCase) && SamePipeElevation(a.Point.Z, b.Point.Z);

        internal static bool SamePipeElevation(double left, double right) =>
            Math.Abs(left - right) * 304.8 <= PipeElevationToleranceMm + 1e-6;

        private static AnnotationProfileResolution[] ResolveRun(Document doc, View view, PipeRun run, string profile,
            IReadOnlyDictionary<string, string> systemMap, IReadOnlyList<AnnotationProfile> profiles) =>
            run.Pipes.Select(pipe => AnnotationProfiles.Resolve(doc, view, pipe, profile, systemMap, profiles)).ToArray();

        private static AnnotationProfile CommonRunProfile(AnnotationProfileResolution[] resolutions)
        {
            var choices = resolutions.Select(value => value.Profile).Distinct().ToArray();
            return choices.Length == 1 ? choices[0] : null;
        }

        private static string ElevationBasis(Element type) =>
            type?.get_Parameter(BuiltInParameter.SPOT_ELEV_BASE)?.AsValueString()?.Trim();

        internal enum ElevationBasisKind { Unknown, ProjectBase, Relative, Survey }

        /// <summary>Классифицирует базу отметки по отображаемому значению SPOT_ELEV_BASE (RU/EN).</summary>
        internal static ElevationBasisKind ClassifyElevationBasis(string basis)
        {
            if (string.IsNullOrEmpty(basis)) return ElevationBasisKind.Unknown;
            bool Has(params string[] parts) => parts.Any(part => basis.IndexOf(part, StringComparison.OrdinalIgnoreCase) >= 0);
            if (Has("survey", "съёмк", "съемк", "геодез")) return ElevationBasisKind.Survey;
            if (Has("relative", "относит")) return ElevationBasisKind.Relative;
            if (Has("project", "проект")) return ElevationBasisKind.ProjectBase;
            return ElevationBasisKind.Unknown;
        }

        private static bool NameSaysAbsolute(string name) => !string.IsNullOrEmpty(name) &&
            (name.IndexOf("абсолют", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("absolute", StringComparison.OrdinalIgnoreCase) >= 0);

        /// <summary>
        /// Отметка нарушает правило «от ±0.000 проекта»: база — точка съёмки, либо имя типа
        /// «Абсолютная» расходится с базой (шаблон настроен с ошибкой и вводит в заблуждение).
        /// </summary>
        internal static bool IsAbsolutePipeElevation(Element type)
        {
            var kind = ClassifyElevationBasis(ElevationBasis(type));
            return kind == ElevationBasisKind.Survey || NameSaysAbsolute(type?.Name);
        }

        private static Dictionary<ElementId, List<(long Id, double Elevation)>> PipeElevationIndex(Document doc, View view,
            List<string> warnings)
        {
            var result = new Dictionary<ElementId, List<(long Id, double Elevation)>>();
            foreach (var spot in new FilteredElementCollector(doc, view.Id).OfClass(typeof(Dimension)).OfType<SpotDimension>()
                .Where(item => item.DimensionType?.StyleType == DimensionStyleType.SpotElevation)
                .OrderBy(item => RevitIds.IdOf(item.Id)))
            {
                try
                {
                    foreach (Reference reference in spot.References)
                    {
                        if (reference.LinkedElementId != ElementId.InvalidElementId ||
                            !PipeGeometry.IsPipe(doc.GetElement(reference.ElementId))) continue;
                        if (!result.TryGetValue(reference.ElementId, out var items))
                            result[reference.ElementId] = items = new List<(long, double)>();
                        items.Add((RevitIds.IdOf(spot.Id), spot.Origin.Z));
                    }
                }
                catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ApplicationException || ex is InvalidOperationException)
                {
                    warnings.Add($"Отметка ID {RevitIds.IdOf(spot.Id)}: {ex.Message}");
                }
            }
            return result;
        }

        private static (HashSet<PipeElevation> Omitted, HashSet<PipeElevation> Extremes) RepeatedPipeBranches(
            IReadOnlyList<PipeRun> allRuns, IReadOnlyList<PipeElevation> candidates)
        {
            var omitted = new HashSet<PipeElevation>();
            var extremes = new HashSet<PipeElevation>();
            var byPipe = candidates.Where(item => SamePipeElevation(item.Run.Start.Z, item.Run.End.Z))
                .SelectMany(item => item.Run.Pipes.Select(pipe => (pipe.Id, Item: item)))
                .ToDictionary(item => item.Id, item => item.Item);
            var branchOwners = new Dictionary<PipeElevation, HashSet<PipeRun>>();
            var alongMain = new Dictionary<PipeRun, List<(PipeElevation Branch, XYZ Away)>>();
            foreach (PipeRun main in allRuns)
            {
                var entries = new List<(PipeElevation Branch, XYZ Away)>();
                var seen = new HashSet<PipeElevation>();
                foreach (var station in main.Points)
                foreach (var pipe in station.Branches ?? Array.Empty<MEPCurve>())
                {
                    if (!byPipe.TryGetValue(pipe.Id, out var branch) || branch.Run.DnMm > main.DnMm + 0.5 ||
                        branch.Run.LengthMm >= main.LengthMm || !seen.Add(branch)) continue;
                    if (!branchOwners.TryGetValue(branch, out var owners)) branchOwners[branch] = owners = new HashSet<PipeRun>();
                    owners.Add(main);
                    var ends = new[] { branch.Run.Start, branch.Run.End };
                    XYZ away = ends.OrderByDescending(end => end.DistanceTo(station.Position)).First() -
                        ends.OrderBy(end => end.DistanceTo(station.Position)).First();
                    entries.Add((branch, away.Normalize()));
                }
                if (entries.Count > 0) alongMain.Add(main, entries);
            }
            foreach (var entries in alongMain.Values)
            {
                var rows = new List<List<(PipeElevation Branch, XYZ Away)>>();
                foreach (var entry in entries.Where(item => branchOwners[item.Branch].Count == 1))
                {
                    var row = rows.FirstOrDefault(items =>
                        Together(items[0].Branch, entry.Branch) &&
                        items[0].Away.DotProduct(entry.Away) > 0.999 &&
                        Math.Abs(items[0].Branch.Run.DnMm - entry.Branch.Run.DnMm) <= 0.5 &&
                        Math.Abs(items[0].Branch.Run.LengthMm - entry.Branch.Run.LengthMm) <= PipeElevationToleranceMm);
                    if (row == null) { row = new List<(PipeElevation, XYZ)>(); rows.Add(row); }
                    row.Add(entry);
                }
                foreach (var row in rows.Where(items => items.Count >= 3))
                {
                    extremes.Add(row[0].Branch);
                    extremes.Add(row[row.Count - 1].Branch);
                    for (int i = 1; i < row.Count - 1; i += 2) omitted.Add(row[i].Branch);
                }
            }
            return (omitted, extremes);
        }

        private static void PlacePipeElevations(Document doc, View view, List<PipeElevation> plan, bool arrange,
            bool moveTextNotes, List<Dictionary<string, object>> skipped, List<string> warnings, Dictionary<string, object> report)
        {
            using (ViewSession.Open(doc, view))
            using (var group = new TransactionGroup(doc, "AerBIM: отметки труб"))
            {
                RevitTransactions.Start(group);
                var created = new List<ElementId>();
                using (var transaction = ModelTransaction.Start(doc, "AerBIM: установка отметок труб"))
                {
                    foreach (var item in plan)
                    {
                        try
                        {
                            using (var sub = new SubTransaction(doc))
                            {
                                RevitTransactions.Start(sub);
                                var spot = doc.Create.NewSpotElevation(view, item.Reference, item.Point, item.Bend, item.End, item.Point, true);
                                if (spot == null) throw new InvalidOperationException("Revit не создал отметку.");
                                ElementId replacement = spot.ChangeTypeId(item.Type.Id);
                                if (replacement != ElementId.InvalidElementId) spot = (SpotDimension)doc.GetElement(replacement);
                                Parameter relativeBase = spot.get_Parameter(BuiltInParameter.SPOT_ELEV_RELATIVE_BASE);
                                if (item.BaseLevel != null && (relativeBase == null || relativeBase.StorageType != StorageType.ElementId ||
                                    (relativeBase.AsElementId() != item.BaseLevel.Id &&
                                        (relativeBase.IsReadOnly || !relativeBase.Set(item.BaseLevel.Id) ||
                                            relativeBase.AsElementId() != item.BaseLevel.Id))))
                                    throw new InvalidOperationException($"Не удалось задать уровень «{item.BaseLevel.Name}» для относительной базы отметки.");
                                AnnotationMark.Set(spot, "elevate_pipes");
                                RevitTransactions.CommitOrThrow(sub);
                                created.Add(spot.Id);
                                item.CreatedId = RevitIds.IdOf(spot.Id);
                            }
                        }
                        catch (Exception ex) when (!(ex is Autodesk.Revit.Exceptions.RegenerationFailedException) &&
                            (ex is Autodesk.Revit.Exceptions.ApplicationException || ex is InvalidOperationException || ex is ArgumentException))
                        {
                            warnings.Add($"Труба ID {RevitIds.IdOf(item.Pipe.Id)}: {ex.Message}");
                            skipped.Add(PipeDimensionSkip(PipeIds(item.Run), "revit_rejected"));
                        }
                    }
                    if (created.Count > 0) transaction.Commit();
                }
                if (arrange && created.Count > 0)
                {
                    using (var transaction = ModelTransaction.Start(doc, "AerBIM: разводка отметок труб"))
                    {
                        ArrangeAnnotationsOperations.ArrangePlaced(doc, view, created, moveTextNotes, warnings, report);
                        transaction.Commit();
                    }
                }
                RevitTransactions.AssimilateOrThrow(group);
            }
        }
    }
}
