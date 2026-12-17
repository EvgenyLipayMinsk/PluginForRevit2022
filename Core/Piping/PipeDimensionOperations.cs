﻿using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using PluginForRevit2022.Core.Annotations;
using PluginForRevit2022.Core.Piping;

namespace PluginForRevit2022.Core
{
    internal static partial class DimensionOperations
    {
        private const double PipeReferenceTolerance = 1.0 / 304.8;
        // Revit отклоняет размер, если опорные элементы не параллельны (перпендикулярны линии) строго: в данных отклонялись уже 0.008 градуса.
        private const double PipeParallelSin = 1e-5;

        private sealed class PipeWitness
        {
            public Reference Reference;
            public XYZ Point;
            public string Kind;
            /// <summary>Направление опоры: нормаль плоскости (IsPlane) или направление линии; null — не проверяется.</summary>
            public XYZ Direction;
            public bool IsPlane;
            /// <summary>Точка у магистрали вместо её оси: ось неперпендикулярна ветке, и Revit такой размер отклоняет.</summary>
            public bool Substitute;
        }

        private sealed class PipeDimensionPlan
        {
            public bool Longitudinal;
            public XYZ Axis;
            public XYZ AlongPipe;
            public XYZ Placement;
            public XYZ Normal;
            public double OffsetFt;
            public XYZ Offset = XYZ.Zero;
            public List<PipeWitness> Witnesses;
            public List<long> PipeIds;
            public XYZ Shift = XYZ.Zero;
            public bool Overlap;
            public List<long> CoveredPipeIds;
            public double? StationMm;
            public double[] StationPointMm;
            public TextMetrics Text;
            public bool Created;
            public DimensionType Type;
            public string Profile;
            public PipeDimensionPlan AnchorPlan;
            public string PlacedType;
            /// <summary>Поперечная цепочка без стены или колонны (стены дальше anchorMaxMm или связи выгружены).</summary>
            public bool Unanchored;

            /// <summary>Та же цепочка (линия, сечение, тип) с другим набором опор.</summary>
            public PipeDimensionPlan WithWitnesses(List<PipeWitness> witnesses)
            {
                var copy = (PipeDimensionPlan)MemberwiseClone();
                copy.Witnesses = witnesses;
                copy.Unanchored = !witnesses.Any(w => w.Kind == "structure");
                return copy;
            }
        }

        public static Dictionary<string, object> DimensionPipes(Document doc, string viewName,
            ICollection<ElementId> selectedIds, IEnumerable<string> systems, string anchor, string dimensionType,
            double minLengthMm, double minDnMm, double parallelMaxMm, double groupGapMm, double anchorMaxMm,
            double offsetPaperMm, bool dryRun, bool arrange = true, bool moveTextNotes = true,
            string profile = null, IReadOnlyDictionary<string, string> systemMap = null, int? maxSegments = null, string targets = null)
        {
            var view = OpsCommon.ViewOrActive(doc, viewName) as ViewPlan;
            if (view == null || view.IsTemplate ||
                (view.ViewType != ViewType.FloorPlan && view.ViewType != ViewType.CeilingPlan))
                throw new ArgumentException("Размеры труб можно ставить только на плане этажа или потолка.");
            string anchorMode = (anchor ?? "structure").Trim().ToLowerInvariant();
            if (anchorMode != "structure" && anchorMode != "grids")
                throw new ArgumentException("anchor: structure или grids.");
            ValidatePipeDimensionDistance(anchorMaxMm, "anchorMaxMm");
            ValidatePipeDimensionDistance(offsetPaperMm, "offsetPaperMm");
            ValidatePipeDimensionDistance(parallelMaxMm, "parallelMaxMm");
            ValidatePipeDimensionDistance(groupGapMm, "groupGapMm");

            if (maxSegments.HasValue && (maxSegments.Value < 1 || maxSegments.Value > 12))
                throw new ArgumentException("maxSegments должен быть от 1 до 12.");

            string target = string.IsNullOrWhiteSpace(targets) ? "pipes" : targets.Trim().ToLowerInvariant();
            if (target == "sprinklers")
                return DimensionSprinklers(doc, view, selectedIds, systems, dimensionType, anchorMaxMm,
                    dryRun, arrange, moveTextNotes, profile, systemMap, maxSegments);
            if (target != "pipes") throw new ArgumentException("targets: pipes или sprinklers.");

            var pipes = PipeRuns.Build(doc, view, selectedIds, systems, minLengthMm, minDnMm, includeAccessories: true);
            var warnings = new List<string>();
            var skipped = pipes.Skipped.Select(skip => PipeDimensionSkip(skip.PipeIds, skip.Reason)).ToList();
            var profiles = AnnotationProfiles.Read(doc);
            var resolved = new Dictionary<PipeRun, AnnotationProfile>();
            var types = new Dictionary<string, DimensionType>(StringComparer.OrdinalIgnoreCase);
            foreach (PipeRun run in pipes.Runs.Where(run => !run.IsRiser))
            {
                var resolutions = run.Pipes.Select(pipe => AnnotationProfiles.Resolve(doc, view, pipe,
                    profile, systemMap, profiles)).ToList();
                var choices = resolutions.Where(r => r.Profile != null).Select(r => r.Profile).Distinct().ToList();
                if (resolutions.Any(r => r.Profile == null) || choices.Select(p => p.Name).Distinct().Count() != 1)
                {
                    var item = PipeDimensionSkip(PipeIds(run), "unknown_system");
                    item["systems"] = resolutions.Select(r => r.System).Where(value => !string.IsNullOrEmpty(value)).Distinct().ToArray();
                    item["matches"] = resolutions.SelectMany(r => r.Matches ?? Array.Empty<string>()).Distinct().ToArray();
                    item["details"] = resolutions.Select(r => r.Reason).Where(reason => !string.IsNullOrEmpty(reason)).Distinct().ToArray();
                    skipped.Add(item);
                    continue;
                }

                AnnotationProfile choice = choices[0];
                if (!types.TryGetValue(choice.Name, out DimensionType type))
                {
                    string typeName = string.IsNullOrWhiteSpace(dimensionType) ? choice.DimensionType : dimensionType;
                    type = new FilteredElementCollector(doc).OfClass(typeof(DimensionType)).Cast<DimensionType>()
                        .FirstOrDefault(candidate => candidate.StyleType == DimensionStyleType.Linear &&
                            string.Equals(candidate.Name, typeName, StringComparison.OrdinalIgnoreCase));
                    types.Add(choice.Name, type);
                }
                if (type == null)
                {
                    var item = PipeDimensionSkip(PipeIds(run), "unknown_dimension_type");
                    item["profile"] = choice.Name;
                    item["dimensionType"] = string.IsNullOrWhiteSpace(dimensionType) ? choice.DimensionType : dimensionType;
                    skipped.Add(item);
                    continue;
                }
                resolved.Add(run, choice);
            }
            // Ветка с «нырком» (отвод вниз/вверх) на плане — одна линия: соосные участки одного профиля и DN
            // объединяются, чтобы получить одну продольную цепочку и верное сечение поперечной.
            // Короткие куски (короче minLengthMm) участвуют только в объединении: через них ветка доходит до магистрали.
            // Сами по себе они размера не получают.
            var shortRuns = new HashSet<PipeRun>(pipes.ShortRuns.Where(run => !run.IsRiser && run.DnMm + 1e-6 >= minDnMm));
            foreach (PipeRun run in shortRuns)
            {
                var names = run.Pipes.Select(pipe => AnnotationProfiles.Resolve(doc, view, pipe, profile, systemMap, profiles).Profile).ToList();
                if (names.All(p => p != null) && names.Select(p => p.Name).Distinct().Count() == 1 &&
                    types.TryGetValue(names[0].Name, out DimensionType known) && known != null) resolved[run] = names[0];
            }
            var allRuns = PipeRuns.MergePlanCollinear(pipes.Runs.Concat(shortRuns.Where(resolved.ContainsKey)).ToList(),
                run => resolved.TryGetValue(run, out var p) ? p.Name : "\u0000" + RevitIds.IdOf(run.LongestPipe.Id),
                RevitText.ToFeet(500), RevitText.ToFeet(5), out var mergedMembers);
            foreach (var entry in mergedMembers)
                if (resolved.TryGetValue(entry.Value[0], out var memberProfile)) resolved[entry.Key] = memberProfile;
            allRuns.RemoveAll(run => shortRuns.Contains(run) ||
                (mergedMembers.TryGetValue(run, out var parts) && parts.All(shortRuns.Contains) && run.LengthMm + 1e-6 < minLengthMm));
            var usedPipeIds = new HashSet<long>(allRuns.SelectMany(PipeIds));
            skipped.RemoveAll(item => Equals(item["reason"], "short") && ((IEnumerable<long>)item["pipeIds"]).All(usedPipeIds.Contains));
            var fittingsWithoutReference = new List<Dictionary<string, object>>();
            var dimensions = new FilteredElementCollector(doc, view.Id).OfClass(typeof(Dimension)).Cast<Dimension>().ToList();
            // Препятствия вида собирает общий модуль Core/Annotations (подписи по TextPosition, полосы линий, марки, текст).
            var obstacles = AnnotationObstacles.Collect(doc, view).ForDimensions();
            var textMetrics = types.Values.Where(type => type != null).Distinct()
                .ToDictionary(type => type.Id, type => TextMetrics.Of(type, view));
            var anchorWarnings = new HashSet<string>();
            var anchoredPipeIds = new HashSet<long>(dimensions.Where(dimension => !(dimension is SpotDimension) &&
                HasBuildingWitness(dimension, anchorWarnings)).SelectMany(dimension => LocalDimensionPipes(dimension))
                .Select(pipe => RevitIds.IdOf(pipe.Id)));
            warnings.AddRange(anchorWarnings);
            var indexedReferences = IndexPipeDimensions(dimensions);
            var transverseAxes = new List<(Line Axis, XYZ Direction)>();
            foreach (var entry in indexedReferences)
            {
                if (!(doc.GetElement(RevitIds.ToElementId(entry.Key)) is MEPCurve referenced) ||
                    !((referenced.Location as LocationCurve)?.Curve is Line referencedAxis)) continue;
                foreach (var item in entry.Value.Where(item => !item.PipeEnds)) transverseAxes.Add((referencedAxis, item.Direction));
            }
            var ordinaryRuns = allRuns.Where(resolved.ContainsKey).ToList();
            // Шаг веток ПТ (2–3 м) больше общего groupGapMm: профиль может задать свой зазор поперечной группы.
            double GroupGap(IGrouping<string, PipeRun> group) =>
                resolved[group.First()].GroupGapMm is double own ? Math.Max(own, groupGapMm) : groupGapMm;
            var profileGroups = ordinaryRuns.GroupBy(run => resolved[run].Name, StringComparer.OrdinalIgnoreCase).ToList();
            var representatives = new HashSet<PipeRun>(profileGroups.SelectMany(group =>
                PipeRuns.LongitudinalRepresentatives(group.ToList(), parallelMaxMm)));
            var supportedRuns = new HashSet<PipeRun>(profileGroups.SelectMany(group =>
                PipeRuns.TransverseGroups(group.ToList(), GroupGap(group)))
                .Where(group => group.Count > 1 && group.Any(run => PipeIds(run).Any(anchoredPipeIds.Contains)))
                .SelectMany(group => group));
            var plans = new List<PipeDimensionPlan>();
            var links = LinkScope.LoadedLinks(doc);
            if (ordinaryRuns.Count > 0 && !HasStructureAnchors(doc, view, links))
                warnings.Add("Не найдены стены и колонны на виде и в загруженных связях. Проверьте связи АР/КЖ.");
            if (anchorMode == "grids")
                warnings.Add("Профили оформления требуют привязку к стене или колонне; ось не заменяет такую привязку.");
            double anchorMax = RevitText.ToFeet(anchorMaxMm);
            double offset = RevitText.ToFeet(offsetPaperMm * view.Scale);
            if (view.GenLevel == null) throw new ArgumentException("У плана нет связанного уровня, размеры труб поставить нельзя.");
            double z = view.GenLevel.ProjectElevation;
            var options = new Options { ComputeReferences = true, IncludeNonVisibleObjects = true, View = view };
            var pipeGeometry = new Dictionary<long, List<(GeometryObject Item, Transform Transform)>>();
            List<(GeometryObject Item, Transform Transform)> GeometryOf(MEPCurve pipe)
            {
                long id = RevitIds.IdOf(pipe.Id);
                if (!pipeGeometry.TryGetValue(id, out var existing))
                    pipeGeometry[id] = existing = DimensionGeometry(pipe.get_Geometry(options), Transform.Identity).ToList();
                return existing;
            }

            var plannedAnchors = new Dictionary<PipeRun, PipeDimensionPlan>();
            var pipeRun = new Dictionary<long, PipeRun>();
            foreach (var run in allRuns)
                foreach (var pipe in run.Pipes) pipeRun[RevitIds.IdOf(pipe.Id)] = run;
            double stationTolerance = RevitText.ToFeet(view.Scale); // 100 мм при 1:100
            foreach (var wholeGroup in profileGroups.SelectMany(group => PipeRuns.TransverseGroups(group.ToList(), GroupGap(group))))
            foreach (var part in TransverseStations(wholeGroup.ToList(), resolved, stationTolerance,
                allRuns.Where(other => resolved.TryGetValue(other, out var otherProfile) &&
                    string.Equals(otherProfile.Name, resolved[wholeGroup[0]].Name, StringComparison.OrdinalIgnoreCase)).ToList(), view.Scale))
            {
                // Цепочка ставится в сечении, через которое проходит максимум труб группы; остальные образуют подгруппы со своими сечениями.
                var group = part.Members;
                PipeRun main = group[0];
                XYZ along = main.Direction;
                XYZ across = XYZ.BasisZ.CrossProduct(along);
                XYZ centre = wholeGroup[0].Start + wholeGroup[0].Direction * part.Station;
                // Группировка не зависит от существующих размеров: сначала собраны все группы, потом решаем, нужна ли цепочка.
                // «Образмерена» определяется геометрией: поперёк есть размер со ссылкой на ось трубы, совпадающую
                // в плане (допуск 1 мм) с осью участка и перекрывающую протяжение группы вдоль трубы.
                double lo = group.Min(r => Math.Min((r.Start - main.Start).DotProduct(along), (r.End - main.Start).DotProduct(along)));
                double hi = group.Max(r => Math.Max((r.Start - main.Start).DotProduct(along), (r.End - main.Start).DotProduct(along)));
                bool Covered(PipeRun run) => transverseAxes.Any(item =>
                {
                    if (Math.Abs(item.Direction.DotProduct(across)) <= 0.999) return false;
                    XYZ axisDirection = new XYZ(item.Axis.Direction.X, item.Axis.Direction.Y, 0);
                    if (axisDirection.GetLength() < 1e-6 || axisDirection.Normalize().CrossProduct(along).GetLength() > 1e-3) return false;
                    if (Math.Abs((item.Axis.GetEndPoint(0) - run.Start).DotProduct(across)) > PipeReferenceTolerance) return false;
                    double a0 = (item.Axis.GetEndPoint(0) - main.Start).DotProduct(along), a1 = (item.Axis.GetEndPoint(1) - main.Start).DotProduct(along);
                    return Math.Min(Math.Max(a0, a1), hi) - Math.Max(Math.Min(a0, a1), lo) > 0;
                });
                var undimensioned = group.Where(run => !Covered(run)).ToList();
                foreach (var run in group.Except(undimensioned))
                    skipped.Add(PipeDimensionSkip(PipeIds(run), "already_dimensioned"));
                if (undimensioned.Count == 0) continue;
                var ids = undimensioned.SelectMany(PipeIds).ToList();
                // Участок без ссылки на ось или не параллельный остальным пропускается сам, остальные образуют размер: так повтор даёт 0.
                var members = new List<(PipeRun Run, PipeWitness Witness)>();
                foreach (var run in undimensioned)
                {
                    var reference = PipeAxisReference(run.LongestPipe, GeometryOf(run.LongestPipe), out XYZ axisDirection);
                    if (reference == null) { skipped.Add(PipeDimensionSkip(PipeIds(run), "no_reference")); continue; }
                    double station = (centre - run.Start).DotProduct(along) / run.Direction.DotProduct(along);
                    XYZ point = run.Start + run.Direction * station;
                    var member = new PipeWitness { Reference = reference, Point = point, Kind = "pipe_axis", Direction = axisDirection };
                    if (NotParallel(new[] { member }, across, out string memberKind, out double memberAngle))
                    { skipped.Add(PipeDimensionSkip(PipeIds(run), "not_parallel", memberKind, memberAngle)); continue; }
                    members.Add((run, member));
                }
                undimensioned = members.Select(item => item.Run).ToList();
                if (undimensioned.Count == 0) continue;
                ids = undimensioned.SelectMany(PipeIds).ToList();
                var witnesses = members.Select(item => item.Witness).ToList();

                AnnotationProfile choice = resolved[main];
                var type = types[choice.Name];
                int cap = maxSegments ?? choice.MaxSegments;
                var ordered = DistinctWitnesses(witnesses, across);
                // Решение пользователя (ПТ, 2026-12-11): без стены рядом поперечный размер между ветками всё равно
                // ставится и помечается unanchored; при двух трубах и более ему есть что связывать.
                bool allowUnanchored = choice.TagGroup == null && ordered.Count >= 2;
                foreach (var chain in PipeWitnessChains(ordered, across, cap, true, (point, side) =>
                    PipeStructureAnchor(doc, view, links, point, across, anchorMax, side), allowUnanchored))
                {
                    if (chain == null) { skipped.Add(PipeDimensionSkip(ids, "no_anchor")); continue; }
                    var plan = PlanPipeDimension(view, chain, across, along, centre, null, 0, z, false, ids,
                        obstacles, textMetrics[type.Id], out string reason);
                    if (plan == null) { skipped.Add(PipeDimensionSkip(ids, reason)); continue; }
                    var chosen = plan.Witnesses.Where(w => w.Kind == "pipe_axis")
                        .Select(w => (w.Point - main.Start).DotProduct(across)).ToList();
                    plan.CoveredPipeIds = undimensioned.Where(run => chosen.Any(c =>
                        Math.Abs(c - (run.Start - main.Start).DotProduct(across)) <= PipeReferenceTolerance))
                        .SelectMany(PipeIds).ToList();
                    plan.PipeIds = plan.CoveredPipeIds;
                    plan.StationMm = centre.DotProduct(along) * 304.8;
                    plan.StationPointMm = DimensionPointMm(centre);
                    plan.Type = type;
                    plan.Profile = choice.Name;
                    plan.Unanchored = !chain.Any(w => w.Kind == "structure");
                    plans.Add(plan);
                    if (group.Count > 1)
                        foreach (PipeRun run in group)
                            if (!plannedAnchors.ContainsKey(run)) plannedAnchors.Add(run, plan);
                }
            }

            // Куски, вошедшие в объединённую ветку, отдельно не берутся: иначе её собственный конец выглядел бы продолжением.
            var continuations = allRuns.Concat(pipes.ShortRuns.Where(run => !PipeIds(run).All(usedPipeIds.Contains))).ToList();
            foreach (PipeRun run in allRuns)
            {
                var ids = PipeIds(run);
                if (run.IsRiser) { skipped.Add(PipeDimensionSkip(ids, "riser")); continue; }
                if (!resolved.TryGetValue(run, out AnnotationProfile choice)) continue;
                if (!representatives.Contains(run)) { skipped.Add(PipeDimensionSkip(ids, "longer_parallel")); continue; }
                if (IsPipeDimensioned(ids, run.Direction, indexedReferences))
                { skipped.Add(PipeDimensionSkip(ids, "already_dimensioned")); continue; }

                var witnesses = new List<PipeWitness>();
                bool missing = false;
                foreach (MEPCurve pipe in run.Pipes)
                {
                    if (!((pipe.Location as LocationCurve)?.Curve is Line axis)) { missing = true; break; }
                    for (int end = 0; end < 2; end++)
                    {
                        XYZ point = axis.GetEndPoint(end);
                        // У объединённой ветки торцы в месте «нырка» — не размерные точки: нужны только крайние.
                        if (mergedMembers.ContainsKey(run) &&
                            Math.Abs((point - run.Start).DotProduct(run.Direction)) > PipeReferenceTolerance &&
                            Math.Abs((point - run.End).DotProduct(run.Direction)) > PipeReferenceTolerance) continue;
                        var reference = PipeEndReference(axis.Direction, point, GeometryOf(pipe), out XYZ endNormal);
                        if (reference == null) { missing = true; break; }
                        witnesses.Add(new PipeWitness { Point = point, Reference = reference, Kind = "pipe_end", Direction = endNormal, IsPlane = true });
                    }
                    if (missing) break;
                }
                var unreferenced = new List<FamilyInstance>();
                if (!missing)
                    missing = !AddFittingWitnesses(run, witnesses, GeometryOf, unreferenced,
                        mergedMembers.TryGetValue(run, out var runMembers) ? runMembers : null);
                // Врезка без опоры выпадает из цепочки и попадает в отчёт; если опоры нет ни у одной, остался бы
                // один общий размер, похожий на полный, — такая ветка пропускается.
                if (unreferenced.Count > 0)
                {
                    fittingsWithoutReference.AddRange(unreferenced.Select(fitting => new Dictionary<string, object>
                    {
                        ["fittingId"] = RevitIds.IdOf(fitting.Id), ["pipeIds"] = ids,
                        ["hand"] = DirectionValues(fitting.HandOrientation), ["facing"] = DirectionValues(fitting.FacingOrientation),
                    }));
                    if (!witnesses.Any(w => w.Kind == "fitting_centre" || w.Kind == "accessory_centre")) missing = true;
                }
                if (missing) { skipped.Add(PipeDimensionSkip(ids, "no_reference")); continue; }

                // Решение пользователя (ПТ, 2026-12-11): «размер диаметра» поперечной трубы не ставится. Точки ветки
                // у пересекаемой на плане поперечной трубы (врезки по обе стороны коллектора, торцы у тройника)
                // заменяются одной точкой — осью этой трубы.
                // Только трубы того же профиля: чужая система, проходящая над веткой, точкой цепочки не становится.
                foreach (var crossing in CrossingPipes(run, allRuns.Where(other => resolved.TryGetValue(other, out var otherProfile) &&
                    string.Equals(otherProfile.Name, choice.Name, StringComparison.OrdinalIgnoreCase)), view.Scale))
                {
                    var axisReference = PipeAxisReference(crossing.Pipe, GeometryOf(crossing.Pipe), out XYZ crossingDirection);
                    if (axisReference == null) continue;
                    double at = crossing.Point.DotProduct(run.Direction);
                    var trunkAxis = new PipeWitness { Point = crossing.Point, Reference = axisReference, Kind = "trunk_axis", Direction = crossingDirection };
                    if (NotParallel(new[] { trunkAxis }, run.Direction, out _, out _))
                    {
                        // Коллектор чуть неперпендикулярен ветке: вместо его оси — ближайшая к ней годная точка (врезка или торец).
                        var near = witnesses.Where(w => Math.Abs(w.Point.DotProduct(run.Direction) - at) <= crossing.Clearance).ToList();
                        var substitute = near.Where(w => !NotParallel(new[] { w }, run.Direction, out _, out _))
                            .OrderBy(w => Math.Abs(w.Point.DotProduct(run.Direction) - at)).FirstOrDefault();
                        if (substitute == null) continue;
                        witnesses.RemoveAll(near.Contains);
                        if (substitute.Kind != "trunk_axis") substitute.Substitute = true;
                        substitute.Kind = "trunk_axis";
                        witnesses.Add(substitute);
                        continue;
                    }
                    witnesses.RemoveAll(w => w.Kind != "trunk_axis" && Math.Abs(w.Point.DotProduct(run.Direction) - at) <= crossing.Clearance);
                    if (!witnesses.Any(w => w.Kind == "trunk_axis" && Math.Abs(w.Point.DotProduct(run.Direction) - at) <= crossing.Clearance))
                        witnesses.Add(trunkAxis);
                }

                // Если ветвь уходит из магистрали с «правого» конца, разворачиваем цепочку.
                XYZ along = run.Direction;
                var trunk = witnesses.FirstOrDefault(w => w.Kind == "trunk_axis");
                if (trunk != null && trunk.Point.DistanceTo(run.End) < trunk.Point.DistanceTo(run.Start)) along = -along;
                if (NotParallel(witnesses, along, out string badKind, out double badAngle))
                { skipped.Add(PipeDimensionSkip(ids, "not_parallel", badKind, badAngle)); continue; }
                XYZ normal = XYZ.BasisZ.CrossProduct(along);
                // Зазор задаётся от наружной стенки самой толстой трубы участка, а не от оси.
                double runOffset = offset + run.Pipes.Max(OuterRadius);
                int cap = maxSegments ?? choice.MaxSegments;
                var type = types[choice.Name];
                var ordered = DistinctWitnesses(witnesses, along);
                // Решение пользователя (ПТ): сегмент «ось магистрали → торец трубы у тройника» неинформативен при любой длине.
                // Торцы между осью магистрали и первой точкой ветки (врезкой, отводом) отбрасываются: цепочка идёт от оси магистрали.
                var trunkPoints = ordered.Where(w => w.Kind == "trunk_axis").Select(w => w.Point.DotProduct(along)).ToList();
                foreach (double t in trunkPoints)
                {
                    var inner = ordered.Where(w => w.Kind != "pipe_end" && w.Kind != "trunk_axis")
                        .Select(w => w.Point.DotProduct(along) - t).ToList();
                    double sign = inner.Count > 0 && inner.Sum() < 0 ? -1 : 1;
                    var forward = inner.Where(d => d * sign > RevitText.ToFeet(1)).Select(d => d * sign).ToList();
                    double limit = forward.Count > 0 ? forward.Min() : double.MaxValue;
                    var dropped = ordered.Where(w => w.Kind == "pipe_end" &&
                        (w.Point.DotProduct(along) - t) * sign < limit - RevitText.ToFeet(1)).ToList();
                    // Последний торец ветки без врезок (одна труба до заглушки) остаётся: иначе цепочке нечего мерить.
                    if (forward.Count == 0 && dropped.Count > 0)
                        dropped.Remove(dropped.OrderBy(w => (w.Point.DotProduct(along) - t) * sign).Last());
                    ordered = ordered.Except(dropped).ToList();
                }
                // Решение пользователя (ПТ, 2026-12-12): от последней врезки до свободного конца трубы не больше 500 мм —
                // сегмент до торца не ставится. Если за торцом ветка продолжается (переход DN), торец остаётся:
                // иначе разорвётся расстояние между соседними врезками.
                double tailMax = RevitText.ToFeet(500);
                bool tailDropped = false;
                foreach (var end in ordered.Where(w => choice.TagGroup == null && w.Kind == "pipe_end").ToList())
                {
                    double at = end.Point.DotProduct(along);
                    var inner = ordered.Where(w => w.Kind != "pipe_end").ToList();
                    if (inner.Count == 0 || !(inner.All(w => w.Point.DotProduct(along) > at) ||
                        inner.All(w => w.Point.DotProduct(along) < at))) continue; // только крайний торец
                    var nearest = inner.OrderBy(w => Math.Abs(w.Point.DotProduct(along) - at)).First();
                    if (Math.Abs(nearest.Point.DotProduct(along) - at) > tailMax) continue;
                    // «Ось магистрали — торец» без врезок — единственный размер ветки, он остаётся.
                    if (nearest.Kind == "trunk_axis" && ordered.Count <= 2) continue;
                    if (PipeRuns.ContinuesAt(run, end.Point, continuations)) continue;
                    ordered.Remove(end);
                    tailDropped = true;
                }
                if (tailDropped && ordered.Count < 2) { skipped.Add(PipeDimensionSkip(ids, "short_tail")); continue; }
                plannedAnchors.TryGetValue(run, out PipeDimensionPlan groupAnchor);
                bool hasExistingAnchor = supportedRuns.Contains(run);
                // Ветка от магистрали привязана к ней: положение задаёт ось магистрали (решение пользователя, ПТ).
                bool fromTrunk = ordered.Any(w => w.Kind == "trunk_axis");
                bool needsAnchor = ordered.Count - 1 > cap || (!fromTrunk && !hasExistingAnchor && groupAnchor == null);
                if (ordered.Count < 2 || (needsAnchor && cap < 2))
                {
                    skipped.Add(PipeDimensionSkip(ids, ordered.Count < 2 ? "coincident_references" : "segment_limit"));
                    continue;
                }
                foreach (var chain in PipeWitnessChains(ordered, along, cap, needsAnchor, (point, side) =>
                    PipeStructureAnchor(doc, view, links, point, along, anchorMax, side)))
                {
                    if (chain == null) { skipped.Add(PipeDimensionSkip(ids, "no_anchor")); continue; }
                    var plan = PlanPipeDimension(view, chain, along, along, run.Start, normal, runOffset, z, true, ids,
                        obstacles, textMetrics[type.Id], out string reason);
                    if (plan == null) { skipped.Add(PipeDimensionSkip(ids, reason)); continue; }
                    plan.Type = type;
                    plan.Profile = choice.Name;
                    if (!needsAnchor && !hasExistingAnchor && !fromTrunk) plan.AnchorPlan = groupAnchor;
                    plans.Add(plan);
                }
            }

            plans = WithoutRepeatedSegments(plans, pipeRun, dimensions, view.Scale, skipped);

            var report = plans.Select(plan => new Dictionary<string, object>
            {
                ["kind"] = plan.Longitudinal ? "longitudinal" : "transverse",
                ["profile"] = plan.Profile,
                ["dimensionType"] = plan.Type.Name,
                ["segments"] = plan.Witnesses.Count - 1,
                ["requiresRoundingType"] = NeedsRoundedDimensionType(plan.Type, warnings),
                ["overlap"] = plan.Overlap,
                ["unanchored"] = plan.Unanchored,
                ["pipeIds"] = plan.PipeIds,
                ["coveredPipeIds"] = plan.CoveredPipeIds ?? plan.PipeIds,
                ["stationMm"] = plan.StationMm,
                ["stationPointMm"] = plan.StationPointMm,
                ["startMm"] = DimensionPointMm(PipeDimensionLine(plan).GetEndPoint(0)),
                ["endMm"] = DimensionPointMm(PipeDimensionLine(plan).GetEndPoint(1)),
                ["references"] = plan.Witnesses.Select(w => new Dictionary<string, object>
                {
                    ["kind"] = w.Substitute ? "trunk_side" : w.Kind, ["elementId"] = RevitIds.IdOf(w.Reference.ElementId),
                    ["linkedElementId"] = w.Reference.LinkedElementId == ElementId.InvalidElementId
                        ? (long?)null : RevitIds.IdOf(w.Reference.LinkedElementId),
                    ["pointMm"] = DimensionPointMm(w.Point),
                }).ToList(),
            }).ToList();
            var result = new Dictionary<string, object>
            {
                ["dryRun"] = dryRun, ["view"] = view.Name,
                ["dimensionType"] = plans.Select(plan => plan.Type.Name).Distinct().Count() == 1 ? plans[0].Type.Name : null,
                ["plannedLongitudinal"] = plans.Count(p => p.Longitudinal),
                ["plannedTransverse"] = plans.Count(p => !p.Longitudinal),
                ["plan"] = report, ["skipped"] = skipped, ["warnings"] = warnings,
                ["fittingsWithoutReference"] = fittingsWithoutReference,
            };
            if (skipped.Any(item => Equals(item["reason"], "unknown_system")))
            {
                result["needsInput"] = "Укажите profile или systemMap, либо настройте профили проекта.";
                result["profiles"] = profiles.Select(item => item.Name).ToArray();
                result["dimensionTypes"] = ListDimensionTypes(doc);
            }
            if (skipped.Any(item => Equals(item["reason"], "unknown_dimension_type")))
            {
                result["needsInput"] = "Укажите существующий тип размера в профиле или в dimensionType.";
                result["dimensionTypes"] = ListDimensionTypes(doc);
            }
            var created = dryRun ? new int[2] : PlacePipeDimensions(doc, view, plans, skipped, warnings,
                arrange, moveTextNotes, result);
            if (!dryRun)
                for (int i = 0; i < plans.Count; i++)
                {
                    report[i]["overlap"] = plans[i].Overlap && plans[i].Created;
                    report[i]["placedDimensionType"] = plans[i].Created ? plans[i].PlacedType : null;
                }
            result["placedWithOverlap"] = plans.Count(p => p.Overlap && (dryRun || p.Created));
            result["created"] = created.Sum();
            result["createdLongitudinal"] = created[0];
            result["createdTransverse"] = created[1];
            return result;
        }

        /// <summary>
        /// Делит группу параллельных участков на подгруппы по сечениям вдоль трубы: сечение берётся там, где проходит больше всего участков
        /// (допуск toleranceFt), станция — середина общего перекрытия этих участков; оставшиеся участки делятся так же. Одиночка — своё сечение.
        /// </summary>
        /// <summary>
        /// Сечения поперечных цепочек. Для профиля ответвлений (ПТ) цепочка ставится у свободных концов веток —
        /// за последним спринклером, со стороны, противоположной магистрали (эталон пользователя). Иначе — середина общего участка.
        /// </summary>
        private static List<(List<PipeRun> Members, double Station)> TransverseStations(List<PipeRun> group,
            Dictionary<PipeRun, AnnotationProfile> resolved, double toleranceFt, IReadOnlyList<PipeRun> sameProfile, int scale)
        {
            XYZ origin = group[0].Start, along = group[0].Direction;
            var parts = PartitionByStation(group, origin, along, toleranceFt);
            if (!resolved.TryGetValue(group[0], out var profile) || profile.TagGroup != null) return parts;
            var result = new List<(List<PipeRun> Members, double Station)>();
            foreach (var part in parts)
            {
                // Сторона магистрали: у какого конца участков есть тройник с соосной магистралью поперёк.
                int vote = 0;
                // Решение пользователя (2026-12-11): магистраль — у того конца ветки, где на плане проходит поперечная труба
                // (через короткие вставки тоже). Тройник на конце участка — запасной признак.
                double reach = RevitText.ToFeet(3 * scale);
                var crossings = new List<(MEPCurve Pipe, XYZ Point, double Clearance)>();
                foreach (PipeRun run in part.Members)
                {
                    var near = CrossingPipes(run, sameProfile, scale, reach);
                    crossings.AddRange(near);
                    double s0 = run.Start.DotProduct(along), s1 = run.End.DotProduct(along);
                    bool atStart = near.Any(c => Math.Abs(c.Point.DotProduct(along) - s0) <= reach + c.Clearance);
                    bool atEnd = near.Any(c => Math.Abs(c.Point.DotProduct(along) - s1) <= reach + c.Clearance);
                    int side = atStart != atEnd ? (atStart ? -1 : 1) : TrunkSide(run);
                    if (side != 0) vote += (run.End - run.Start).DotProduct(along) >= 0 ? side : -side;
                }
                if (vote == 0) { result.Add(part); continue; }
                double lo = part.Members.Max(run => Math.Min((run.Start - origin).DotProduct(along), (run.End - origin).DotProduct(along)));
                double hi = part.Members.Min(run => Math.Max((run.Start - origin).DotProduct(along), (run.End - origin).DotProduct(along)));
                if (hi < lo) { result.Add(part); continue; }
                // Магистраль у «начала» (vote < 0) — ставим у дальнего конца, с запасом на текст.
                // Половина допуска: линия проходит между последним спринклером и заглушкой самой короткой ветки.
                double station = vote < 0 ? Math.Max(lo, hi - toleranceFt / 2) : Math.Min(hi, lo + toleranceFt / 2);
                // Защита: линия поперечного размера не ложится на трубу, идущую вдоль неё, — сдвиг внутрь веток на 3 мм листа.
                double inward = vote < 0 ? -1 : 1, gap = RevitText.ToFeet(3 * scale);
                foreach (var crossing in crossings.OrderBy(c => inward * c.Point.DotProduct(along)))
                {
                    double at = (crossing.Point - origin).DotProduct(along);
                    if (Math.Abs(at - station) < crossing.Clearance + gap)
                        station = at + inward * (crossing.Clearance + gap);
                }
                station = Math.Max(lo, Math.Min(hi, station));
                result.Add((part.Members, station));
            }
            return result;
        }

        /// <summary>-1: магистраль у Start участка, +1: у End, 0: не найдена.</summary>
        private static int TrunkSide(PipeRun run)
        {
            foreach (var point in run.Points.Where(p => p.Fitting != null))
            {
                var branches = point.Branches?.Where(pipe => (pipe.Location as LocationCurve)?.Curve is Line line &&
                    Math.Abs(line.Direction.DotProduct(run.Direction)) < 0.01).ToList();
                if (branches == null || !branches.Any(branch => TrunkAt(branch, branches, point.Position))) continue;
                if (point.Position.DistanceTo(run.Start) <= PipeReferenceTolerance) return -1;
                if (point.Position.DistanceTo(run.End) <= PipeReferenceTolerance) return 1;
            }
            return 0;
        }

        private static List<(List<PipeRun> Members, double Station)> PartitionByStation(List<PipeRun> group, XYZ origin, XYZ along, double toleranceFt)
        {
            var result = new List<(List<PipeRun>, double)>();
            var remaining = group.ToList();
            (double Lo, double Hi) Span(PipeRun run)
            {
                double a = (run.Start - origin).DotProduct(along), b = (run.End - origin).DotProduct(along);
                return (Math.Min(a, b), Math.Max(a, b));
            }
            while (remaining.Count > 0)
            {
                var spans = remaining.Select(Span).ToList();
                var points = spans.SelectMany(span => new[] { span.Lo - toleranceFt, span.Hi + toleranceFt }).Distinct().OrderBy(x => x).ToList();
                double bestMid = double.NaN, bestLength = -1;
                int bestCount = 0;
                for (int i = 0; i + 1 < points.Count; i++)
                {
                    double mid = (points[i] + points[i + 1]) / 2;
                    int count = spans.Count(span => span.Lo - toleranceFt <= mid && mid <= span.Hi + toleranceFt);
                    double length = points[i + 1] - points[i];
                    if (count > bestCount || (count == bestCount && length > bestLength + 1e-9))
                    { bestCount = count; bestMid = mid; bestLength = length; }
                }
                if (double.IsNaN(bestMid)) bestMid = (spans[0].Lo + spans[0].Hi) / 2;
                var members = new List<PipeRun>();
                double commonLo = double.MinValue, commonHi = double.MaxValue;
                for (int i = 0; i < remaining.Count; i++)
                {
                    if (!(spans[i].Lo - toleranceFt <= bestMid && bestMid <= spans[i].Hi + toleranceFt)) continue;
                    members.Add(remaining[i]);
                    commonLo = Math.Max(commonLo, spans[i].Lo);
                    commonHi = Math.Min(commonHi, spans[i].Hi);
                }
                if (members.Count == 0) members.Add(remaining[0]);
                double station = commonLo <= commonHi && members.Count > 0 ? (commonLo + commonHi) / 2 : bestMid;
                result.Add((members, station));
                remaining = remaining.Except(members).ToList();
            }
            return result;
        }

        /// <summary>
        /// Трубы, пересекающие участок на плане поперёк (коллектор, магистраль), и зона вокруг их оси, где точки ветки
        /// не ставятся: наружный радиус трубы плюс 1 мм на листе (там врезки и торцы, дающие «размер диаметра»).
        /// </summary>
        private static List<(MEPCurve Pipe, XYZ Point, double Clearance)> CrossingPipes(PipeRun run, IEnumerable<PipeRun> runs, int scale,
            double reachFt = 0)
        {
            var result = new List<(MEPCurve, XYZ, double)>();
            XYZ along = new XYZ(run.Direction.X, run.Direction.Y, 0);
            if (along.GetLength() < 1e-9) return result;
            along = along.Normalize();
            double lo = Math.Min(run.Start.DotProduct(along), run.End.DotProduct(along));
            double hi = Math.Max(run.Start.DotProduct(along), run.End.DotProduct(along));
            XYZ across = XYZ.BasisZ.CrossProduct(along);
            double line = run.Start.DotProduct(across);
            var own = new HashSet<long>(run.Pipes.Select(pipe => RevitIds.IdOf(pipe.Id)));
            foreach (var pipe in runs.SelectMany(other => other.Pipes).Distinct())
            {
                if (own.Contains(RevitIds.IdOf(pipe.Id)) || !((pipe.Location as LocationCurve)?.Curve is Line axis)) continue;
                XYZ direction = new XYZ(axis.Direction.X, axis.Direction.Y, 0);
                if (direction.GetLength() < 1e-6 || Math.Abs(direction.Normalize().DotProduct(along)) > 0.01) continue;
                double at = axis.GetEndPoint(0).DotProduct(along);
                double clearance = OuterRadius(pipe) + RevitText.ToFeet(scale);
                if (at < lo - clearance - reachFt || at > hi + clearance + reachFt) continue;
                double a0 = axis.GetEndPoint(0).DotProduct(across), a1 = axis.GetEndPoint(1).DotProduct(across);
                if (line < Math.Min(a0, a1) - clearance || line > Math.Max(a0, a1) + clearance) continue;
                XYZ point = run.Start + along * (at - run.Start.DotProduct(along));
                result.Add((pipe, point, clearance));
            }
            return result;
        }

        /// <summary>
        /// Решение пользователя (ПТ, 2026-12-12): из поперечных цепочек убираются только сегменты, которые повторяют
        /// продольную цепочку питающей трубы: обе ветки сегмента доходят до этой трубы, и их оси уже есть среди её точек.
        /// Остальные сегменты остаются; цепочка с вырезанной серединой делится на части.
        /// Учитываются и запланированные цепочки, и размеры труб, которые уже стоят на виде (повторный запуск).
        /// </summary>
        private static List<PipeDimensionPlan> WithoutRepeatedSegments(List<PipeDimensionPlan> plans, Dictionary<long, PipeRun> pipeRun,
            IEnumerable<Dimension> existing, int scale, List<Dictionary<string, object>> skipped)
        {
            double tolerance = RevitText.ToFeet(5);
            // Запас от конца ветки до линии: 3 мм листа до оси питающей трубы; готовый размер стоит ещё в стороне от трубы.
            double reach = RevitText.ToFeet(3 * scale), existingReach = RevitText.ToFeet(13 * scale);
            var chains = new List<(XYZ Origin, XYZ Axis, List<XYZ> Points, double Reach, string Profile, List<long> PipeIds)>();
            foreach (var plan in plans.Where(plan => plan.Longitudinal))
                chains.Add((plan.Placement, plan.Axis, plan.Witnesses.Where(w => w.Kind != "pipe_end").Select(w => w.Point).ToList(),
                    reach + plan.PipeIds.Where(pipeRun.ContainsKey).SelectMany(id => pipeRun[id].Pipes).Select(OuterRadius).DefaultIfEmpty(0).Max(),
                    plan.Profile, plan.PipeIds));
            foreach (var dimension in existing)
            {
                if (dimension is SpotDimension || !(dimension.Curve is Line line) || !LocalDimensionPipes(dimension).Any()) continue;
                var points = new List<XYZ>();
                void AddSegment(XYZ middle, double length)
                {
                    points.Add(middle - line.Direction * (length / 2));
                    points.Add(middle + line.Direction * (length / 2));
                }
                if (dimension.Segments.Size > 0)
                    foreach (DimensionSegment segment in dimension.Segments) AddSegment(segment.Origin, Convert.ToDouble(segment.Value));
                else if (dimension.Value is double value) AddSegment(dimension.Origin, value);
                if (points.Count > 0)
                    chains.Add((points[0], line.Direction, points, existingReach, null,
                        LocalDimensionPipes(dimension).Select(pipe => RevitIds.IdOf(pipe.Id)).Distinct().ToList()));
            }

            PipeRun RunOf(PipeWitness witness) => witness.Kind == "pipe_axis" &&
                pipeRun.TryGetValue(RevitIds.IdOf(witness.Reference.ElementId), out var owner) ? owner : null;
            bool Reaches(PipeRun run, XYZ across, XYZ origin, double limit)
            {
                XYZ along = XYZ.BasisZ.CrossProduct(across);
                double a = run.Start.DotProduct(along), b = run.End.DotProduct(along), at = origin.DotProduct(along);
                return at >= Math.Min(a, b) - limit && at <= Math.Max(a, b) + limit;
            }

            var result = new List<PipeDimensionPlan>();
            var replaced = new Dictionary<PipeDimensionPlan, List<PipeDimensionPlan>>();
            foreach (var plan in plans)
            {
                if (plan.Longitudinal) { result.Add(plan); continue; }
                var feeders = new HashSet<long>();
                var repeated = new List<bool>();
                for (int i = 1; i < plan.Witnesses.Count; i++)
                {
                    PipeWitness first = plan.Witnesses[i - 1], second = plan.Witnesses[i];
                    PipeRun a = RunOf(first), b = RunOf(second);
                    bool found = false;
                    if (a != null && b != null)
                        foreach (var chain in chains)
                        {
                            if ((chain.Profile != null && chain.Profile != plan.Profile) ||
                                Math.Abs(chain.Axis.DotProduct(plan.Axis)) <= 0.999 ||
                                !Reaches(a, plan.Axis, chain.Origin, chain.Reach) || !Reaches(b, plan.Axis, chain.Origin, chain.Reach) ||
                                !AnnotationLayout.ContainsSegment(chain.Points.Select(p => p.DotProduct(plan.Axis)),
                                    first.Point.DotProduct(plan.Axis), second.Point.DotProduct(plan.Axis), tolerance)) continue;
                            found = true;
                            feeders.UnionWith(chain.PipeIds);
                            break;
                        }
                    repeated.Add(found);
                }
                if (!repeated.Contains(true)) { result.Add(plan); continue; }

                var parts = new List<PipeDimensionPlan>();
                foreach (var (from, to) in AnnotationLayout.KeptRanges(repeated))
                {
                    var part = plan.WithWitnesses(plan.Witnesses.GetRange(from, to - from + 1));
                    part.PipeIds = part.CoveredPipeIds = part.Witnesses.Select(RunOf).Where(run => run != null)
                        .Distinct().SelectMany(PipeIds).ToList();
                    parts.Add(part);
                }
                replaced[plan] = parts;
                result.AddRange(parts);
                foreach (var run in plan.Witnesses.Select(RunOf).Where(run => run != null).Distinct())
                {
                    if (parts.Any(part => part.Witnesses.Any(w => RunOf(w) == run))) continue;
                    var item = PipeDimensionSkip(PipeIds(run), "covered_by_feeder");
                    item["feederPipeIds"] = feeders.ToList();
                    skipped.Add(item);
                }
            }
            // Продольная цепочка ветки опиралась на поперечную: теперь на её оставшуюся часть, а если ветка целиком
            // ушла в цепочку питающей трубы — положение задаёт та цепочка, отдельная опора не нужна.
            foreach (var plan in result.Where(plan => plan.AnchorPlan != null && replaced.ContainsKey(plan.AnchorPlan)))
                plan.AnchorPlan = replaced[plan.AnchorPlan].FirstOrDefault(part => part.PipeIds.Intersect(plan.PipeIds).Any());
            return result;
        }

        private static bool AddFittingWitnesses(PipeRun run, List<PipeWitness> witnesses,
            Func<MEPCurve, List<(GeometryObject Item, Transform Transform)>> geometryOf, List<FamilyInstance> unreferenced,
            IReadOnlyList<PipeRun> members = null)
        {
            var placed = new HashSet<long>();
            foreach (var point in run.Points.Where(p => p.Fitting != null))
            {
                var branches = point.Branches?.Where(pipe => (pipe.Location as LocationCurve)?.Curve is Line line &&
                    Math.Abs(line.Direction.DotProduct(run.Direction)) < 0.01).ToList();
                bool endpoint = point.Position.DistanceTo(run.Start) <= PipeReferenceTolerance ||
                    point.Position.DistanceTo(run.End) <= PipeReferenceTolerance;
                // Отводы «нырка» объединённой ветки стоят на концах её частей: это не врезки, размерной точки у них нет.
                bool junction = members != null && members.Any(member =>
                    point.Position.DistanceTo(member.Start) <= PipeReferenceTolerance ||
                    point.Position.DistanceTo(member.End) <= PipeReferenceTolerance);
                if (!endpoint && junction) continue;
                // Магистраль определяется двумя противоположными портами тройника либо осью
                // трубы, внутри которой находится точка врезки. Одиночный отвод не превращаем в магистраль.
                if (endpoint && branches != null && branches.Any(branch => TrunkAt(branch, branches, point.Position)))
                {
                    MEPCurve trunk = branches.First(branch => TrunkAt(branch, branches, point.Position));
                    var axis = PipeAxisReference(trunk, geometryOf(trunk), out XYZ trunkDirection);
                    if (axis == null) return false;
                    witnesses.Add(new PipeWitness { Point = point.Position, Reference = axis, Kind = "trunk_axis", Direction = trunkDirection });
                    placed.Add(RevitIds.IdOf(point.Fitting.Id));
                    continue;
                }
                if (!endpoint && point.Fitting is FamilyInstance fitting)
                {
                    placed.Add(RevitIds.IdOf(fitting.Id));
                    var reference = PipeFittingPlane(fitting, run.Direction, out XYZ planeNormal);
                    if (reference == null) { unreferenced.Add(fitting); continue; }
                    witnesses.Add(new PipeWitness { Point = point.Position, Reference = reference, Kind = "fitting_centre", Direction = planeNormal, IsPlane = true });
                }
            }

            foreach (var fitting in run.Pipes.SelectMany(PipeConnectedFamilies)
                .Where(e => e.Category != null && RevitIds.IdOf(e.Category.Id) == (long)BuiltInCategory.OST_PipeAccessory))
            {
                if (!placed.Add(RevitIds.IdOf(fitting.Id)) || !(fitting.Location is LocationPoint location)) continue;
                var reference = PipeFittingPlane(fitting, run.Direction, out XYZ planeNormal);
                if (reference == null) { unreferenced.Add(fitting); continue; }
                witnesses.Add(new PipeWitness { Point = location.Point, Reference = reference, Kind = "accessory_centre", Direction = planeNormal, IsPlane = true });
            }
            return true;
        }

        private static bool TrunkAt(MEPCurve branch, List<MEPCurve> others, XYZ point)
        {
            var axis = (Line)((LocationCurve)branch.Location).Curve;
            double a = (axis.GetEndPoint(0) - point).DotProduct(axis.Direction);
            double b = (axis.GetEndPoint(1) - point).DotProduct(axis.Direction);
            if (Math.Min(a, b) < -PipeReferenceTolerance && Math.Max(a, b) > PipeReferenceTolerance) return true;
            double direction = Math.Sign(a + b);
            foreach (var other in others.Where(pipe => pipe.Id != branch.Id))
            {
                var line = (Line)((LocationCurve)other.Location).Curve;
                if (Math.Abs(line.Direction.DotProduct(axis.Direction)) < 0.99) continue;
                if (Math.Sign(((line.GetEndPoint(0) + line.GetEndPoint(1)) * 0.5 - point)
                    .DotProduct(axis.Direction)) != direction) return true;
            }
            return false;
        }

        private static IEnumerable<FamilyInstance> PipeConnectedFamilies(MEPCurve pipe)
        {
            ConnectorManager manager = pipe.ConnectorManager;
            if (manager == null) yield break;
            foreach (Connector connector in manager.Connectors)
            {
                if (connector.ConnectorType == ConnectorType.Logical || !connector.IsConnected) continue;
                foreach (Connector remote in connector.AllRefs)
                    if (remote.ConnectorType != ConnectorType.Logical && remote.Owner is FamilyInstance family)
                        yield return family;
            }
        }

        private static Reference PipeFittingPlane(FamilyInstance fitting, XYZ axis, out XYZ normal)
        {
            normal = null;
            if (Math.Abs(fitting.HandOrientation.Normalize().DotProduct(axis)) > 0.99)
            {
                normal = fitting.HandOrientation.Normalize();
                return fitting.GetReferences(FamilyInstanceReferenceType.CenterLeftRight).FirstOrDefault();
            }
            if (Math.Abs(fitting.FacingOrientation.Normalize().DotProduct(axis)) > 0.99)
            {
                normal = fitting.FacingOrientation.Normalize();
                return fitting.GetReferences(FamilyInstanceReferenceType.CenterFrontBack).FirstOrDefault();
            }
            // Третья ось семейства: у вертикальной врезки (опуск к спринклеру) вдоль трубы может идти она.
            XYZ third = fitting.HandOrientation.CrossProduct(fitting.FacingOrientation).Normalize();
            if (Math.Abs(third.DotProduct(axis)) > 0.99)
            {
                normal = third;
                return fitting.GetReferences(FamilyInstanceReferenceType.CenterElevation).FirstOrDefault();
            }
            return null;
        }

        private static double[] DirectionValues(XYZ direction) =>
            new[] { direction.X, direction.Y, direction.Z }.Select(v => Math.Round(v, 5, MidpointRounding.AwayFromZero)).ToArray();

        /// <summary>
        /// Опоры должны быть параллельны (плоскости) или перпендикулярны (линии) направлению размера в пределах PipeParallelSin: иначе
        /// Revit при фиксации отклоняет размер. Сравнение в 3D, поэтому уклон трубы и малый поворот в плане учитываются.
        /// Возвращает наибольшее отклонение и вид опоры.
        /// </summary>
        private static bool NotParallel(IEnumerable<PipeWitness> witnesses, XYZ dimension, out string kind, out double angleDegrees)
        {
            kind = null; angleDegrees = 0;
            double worst = PipeParallelSin;
            foreach (var witness in witnesses.Where(w => w.Direction != null))
            {
                double sin = witness.IsPlane ? witness.Direction.CrossProduct(dimension).GetLength() : Math.Abs(witness.Direction.DotProduct(dimension));
                if (sin <= worst) continue;
                worst = sin;
                kind = witness.Kind;
                angleDegrees = Math.Round(Math.Asin(Math.Min(1, sin)) * 180 / Math.PI, 4, MidpointRounding.AwayFromZero);
            }
            return kind != null;
        }

        private static Reference PipeEndReference(XYZ direction, XYZ endpoint,
            IEnumerable<(GeometryObject Item, Transform Transform)> geometry, out XYZ normal)
        {
            var found = geometry.Where(g => g.Item is PlanarFace face && face.Reference != null &&
                    Math.Abs(g.Transform.OfVector(face.FaceNormal).Normalize().DotProduct(direction)) > 0.999)
                .Select(g => (Face: (PlanarFace)g.Item, g.Transform))
                .Where(g => Math.Abs((g.Transform.OfPoint(g.Face.Origin) - endpoint).DotProduct(direction)) <= PipeReferenceTolerance)
                .OrderBy(g => g.Transform.OfPoint(g.Face.Origin).DistanceTo(endpoint))
                .Select(g => (Reference: g.Face.Reference, Normal: g.Transform.OfVector(g.Face.FaceNormal).Normalize()))
                .FirstOrDefault();
            normal = found.Reference == null ? null : found.Normal;
            return found.Reference;
        }

        private static Reference PipeAxisReference(MEPCurve pipe,
            IEnumerable<(GeometryObject Item, Transform Transform)> geometry, out XYZ direction)
        {
            direction = null;
            if (!((pipe.Location as LocationCurve)?.Curve is Line axis)) return null;
            var origin = axis.GetEndPoint(0);
            var found = geometry.Where(g => g.Item is Line line && line.IsBound && line.Reference != null &&
                    Math.Abs(g.Transform.OfVector(line.Direction).Normalize().DotProduct(axis.Direction)) > 0.999 &&
                    (g.Transform.OfPoint(line.GetEndPoint(0)) - origin).CrossProduct(axis.Direction).GetLength() <= PipeReferenceTolerance)
                .Select(g => (Reference: ((Line)g.Item).Reference, Direction: g.Transform.OfVector(((Line)g.Item).Direction).Normalize()))
                .FirstOrDefault();
            if (found.Reference != null) { direction = found.Direction; return found.Reference; }
            direction = axis.Direction;
            return axis.Reference?.ElementReferenceType == ElementReferenceType.REFERENCE_TYPE_LINEAR ? axis.Reference : null;
        }

        private static IEnumerable<(GeometryObject Item, Transform Transform)> DimensionGeometry(GeometryElement geometry, Transform transform)
        {
            if (geometry == null) yield break;
            foreach (GeometryObject item in geometry)
            {
                if (item is GeometryInstance instance)
                {
                    foreach (var nested in DimensionGeometry(instance.GetSymbolGeometry(), transform.Multiply(instance.Transform)))
                        yield return nested;
                }
                else if (item is Solid solid)
                {
                    foreach (Face face in solid.Faces)
                        if (face is PlanarFace) yield return (face, transform);
                }
                else if (item is Line) yield return (item, transform);
            }
        }

        private static PipeWitness PipeStructureAnchor(Document doc, View view, IReadOnlyList<RevitLinkInstance> links,
            XYZ centre, XYZ across, double limit, int side = 0)
        {
            if (limit <= PipeReferenceTolerance) return null;
            PipeWitness best = null;
            double bestDistance = limit;
            bool bestExact = false;
            var cats = new[] { BuiltInCategory.OST_Walls, BuiltInCategory.OST_StructuralColumns, BuiltInCategory.OST_Columns };
            var filter = new ElementMulticategoryFilter(cats);
            var basis = new[] { (Doc: doc, Link: (RevitLinkInstance)null) }.Concat(
                links.Where(link => link.IsValidObject && !link.IsHidden(view)).Select(link => (Doc: link.GetLinkDocument(), Link: link)));

            foreach (var entry in basis)
            {
                if (entry.Doc == null) continue;
                Transform toHost = entry.Link?.GetTotalTransform() ?? Transform.Identity;
                XYZ a = toHost.Inverse.OfPoint(centre - across * limit);
                XYZ b = toHost.Inverse.OfPoint(centre + across * limit);
                const double pad = 0.05;
                var min = new XYZ(Math.Min(a.X, b.X) - pad, Math.Min(a.Y, b.Y) - pad, Math.Min(a.Z, b.Z) - pad);
                var max = new XYZ(Math.Max(a.X, b.X) + pad, Math.Max(a.Y, b.Y) + pad, Math.Max(a.Z, b.Z) + pad);
                var collector = entry.Link == null ? new FilteredElementCollector(doc, view.Id) : new FilteredElementCollector(entry.Doc);
                var options = new Options { ComputeReferences = true, IncludeNonVisibleObjects = true };
                if (entry.Link == null) options.View = view;
                foreach (var element in collector.WherePasses(filter).WherePasses(new BoundingBoxIntersectsFilter(new Outline(min, max)))
                    .WhereElementIsNotElementType().Where(IsBuildingAnchor).OrderBy(e => RevitIds.IdOf(e.Id)))
                foreach (var item in DimensionGeometry(element.get_Geometry(options), toHost))
                {
                    if (!(item.Item is PlanarFace face) || face.Reference == null ||
                        Math.Abs(item.Transform.OfVector(face.FaceNormal).Normalize().DotProduct(across)) < 0.999) continue;
                    Transform inverse = item.Transform.Inverse;
                    var probe = Line.CreateBound(inverse.OfPoint(centre - across * limit), inverse.OfPoint(centre + across * limit));
                    face.Intersect(probe, out IntersectionResultArray crossings);
                    if (crossings == null) continue;
                    foreach (IntersectionResult crossing in crossings)
                    {
                        XYZ hit = item.Transform.OfPoint(crossing.XYZPoint);
                        if (side != 0 && side * (hit - centre).DotProduct(across) <= PipeReferenceTolerance) continue;
                        double distance = hit.DistanceTo(centre);
                        XYZ faceNormal = item.Transform.OfVector(face.FaceNormal).Normalize();
                        bool exact = faceNormal.CrossProduct(across).GetLength() <= PipeParallelSin;
                        // Строго параллельная грань предпочтительнее ближайшей почти параллельной.
                        if (distance <= PipeReferenceTolerance || distance > limit || (bestExact && !exact) ||
                            (best != null && bestExact == exact && (distance > bestDistance || Math.Abs(distance - bestDistance) <= 1e-8))) continue;
                        bestDistance = distance;
                        bestExact = exact;
                        best = new PipeWitness { Point = hit, Kind = "structure", Direction = faceNormal, IsPlane = true,
                            Reference = entry.Link == null ? face.Reference : face.Reference.CreateLinkReference(entry.Link) };
                    }
                }
            }
            return best;
        }

        // PipeEnds: размер содержит торец трубы, то есть это продольная цепочка (в ней ось магистрали — не поперечная привязка).
        private static Dictionary<long, List<(XYZ Direction, bool PipeEnds)>> IndexPipeDimensions(IEnumerable<Dimension> dimensions)
        {
            var result = new Dictionary<long, List<(XYZ Direction, bool PipeEnds)>>();
            foreach (var dimension in dimensions)
            {
                if (!(dimension.Curve is Line line) || dimension.References == null) continue;
                var local = dimension.References.Cast<Reference>()
                    .Where(reference => reference.LinkedElementId == ElementId.InvalidElementId).ToList();
                bool pipeEnds = local.Any(reference => reference.ElementReferenceType == ElementReferenceType.REFERENCE_TYPE_SURFACE &&
                    dimension.Document.GetElement(reference.ElementId)?.Category is Category category &&
                    RevitIds.IdOf(category.Id) == (long)BuiltInCategory.OST_PipeCurves);
                foreach (Reference reference in local)
                {
                    long id = RevitIds.IdOf(reference.ElementId);
                    if (!result.TryGetValue(id, out var directions)) result[id] = directions = new List<(XYZ Direction, bool PipeEnds)>();
                    directions.Add((line.Direction, pipeEnds));
                }
            }
            return result;
        }

        // Поперечная цепочка считается существующей, если поперёк участка есть размер без торцов труб,
        // в ссылках которого есть любая труба группы (тип ссылки не проверяем: он зависит от версии и способа создания).
        private static bool IsPipeDimensioned(IEnumerable<long> ids, XYZ axis,
            Dictionary<long, List<(XYZ Direction, bool PipeEnds)>> indexed, bool transverse = false) =>
            ids.Any(id => indexed.TryGetValue(id, out var directions) && directions.Any(item =>
                (!transverse || !item.PipeEnds) && Math.Abs(item.Direction.DotProduct(axis)) > 0.999));

        private static bool HasStructureAnchors(Document doc, View view, IReadOnlyList<RevitLinkInstance> links)
        {
            var filter = new ElementMulticategoryFilter(new[]
                { BuiltInCategory.OST_Walls, BuiltInCategory.OST_StructuralColumns, BuiltInCategory.OST_Columns });
            if (new FilteredElementCollector(doc, view.Id).WherePasses(filter).WhereElementIsNotElementType().FirstElementId()
                != ElementId.InvalidElementId) return true;
            foreach (var link in links)
            {
                if (!link.IsValidObject || link.IsHidden(view)) continue;
                Document linked = link.GetLinkDocument();
                if (linked != null && new FilteredElementCollector(linked).WherePasses(filter).WhereElementIsNotElementType()
                    .FirstElementId() != ElementId.InvalidElementId) return true;
            }
            return false;
        }

        private static List<PipeWitness> DistinctWitnesses(IEnumerable<PipeWitness> witnesses, XYZ axis)
        {
            var references = new List<PipeWitness>();
            foreach (var witness in witnesses.OrderBy(w => w.Point.DotProduct(axis)))
            {
                if (references.Count == 0 || Math.Abs((witness.Point - references.Last().Point).DotProduct(axis)) > 1e-6)
                    references.Add(witness);
            }
            return references;
        }

        private static IEnumerable<List<PipeWitness>> PipeWitnessChains(List<PipeWitness> ordered, XYZ axis,
            int cap, bool needsAnchor, Func<XYZ, int, PipeWitness> findAnchor, bool allowUnanchored = false)
        {
            if (ordered.Count == 0) yield break;
            if (!needsAnchor)
            {
                yield return ordered;
                yield break;
            }
            int next = 0;
            while (next < ordered.Count)
            {
                int count = Math.Min(cap, ordered.Count - next);
                var part = ordered.GetRange(next, count);
                XYZ first = part[0].Point;
                XYZ last = part[part.Count - 1].Point;
                var support = findAnchor(first, -1) ?? findAnchor(last, 1);
                if (support != null && NotParallel(new[] { support }, axis, out _, out _))
                    support = null;
                if (support != null) part.Add(support);
                yield return support == null ? (allowUnanchored && part.Count >= 2 ? part : null) : part;
                if (next + count == ordered.Count) yield break;
                // При наличии места в лимите опор соседние части имеют общий свидетель.
                next += Math.Max(1, count - 1);
            }
        }

        internal static IEnumerable<MEPCurve> LocalDimensionPipes(Dimension dimension)
        {
            if (dimension.References == null) yield break;
            foreach (Reference reference in dimension.References)
                if (reference.LinkedElementId == ElementId.InvalidElementId &&
                    dimension.Document.GetElement(reference.ElementId) is MEPCurve pipe &&
                    RevitIds.IdOf(pipe.Category.Id) == (long)BuiltInCategory.OST_PipeCurves)
                    yield return pipe;
        }

        internal static bool HasBuildingWitness(Dimension dimension, ICollection<string> warnings)
        {
            if (dimension.References == null) return false;
            var references = dimension.References.Cast<Reference>().ToList();
            if (references.Count == 0) return false;
            foreach (Reference reference in new[] { references[0], references[references.Count - 1] })
            {
                Element element = dimension.Document.GetElement(reference.ElementId);
                if (element is RevitLinkInstance link && reference.LinkedElementId != ElementId.InvalidElementId)
                {
                    element = link.GetLinkDocument()?.GetElement(reference.LinkedElementId);
                    if (element?.Category == null)
                    {
                        string name = link.Name;
                        string warning = $"Связь «{name}»: категория элементов недоступна (связь не загружена?), привязка размеров проверена по имени связи.";
                        if (!warnings.Contains(warning)) warnings.Add(warning);
                        var tokens = System.Text.RegularExpressions.Regex.Split(name, @"[^\p{L}\p{Nd}]+");
                        if (tokens.Any(token => new[] { "АР", "КЖ", "КР", "AR", "KJ", "KR" }
                            .Contains(token, StringComparer.OrdinalIgnoreCase))) return true;
                    }
                }
                if (IsBuildingAnchor(element)) return true;
            }
            return false;
        }

        private static bool IsBuildingAnchor(Element element)
        {
            if (element?.Category == null) return false;
            long category = RevitIds.IdOf(element.Category.Id);
            return category == (long)BuiltInCategory.OST_Columns ||
                category == (long)BuiltInCategory.OST_StructuralColumns ||
                (category == (long)BuiltInCategory.OST_Walls &&
                    (!(element is Wall wall) || wall.WallType.Kind != WallKind.Curtain));
        }

        private static FormatOptions EffectiveDimensionFormat(DimensionType type)
        {
            FormatOptions local = type.GetUnitsFormatOptions();
            return local == null || local.UseDefault ? type.Document.GetUnits().GetFormatOptions(SpecTypeId.Length) : local;
        }

        internal static double DimensionAccuracyMm(DimensionType type)
        {
            var format = EffectiveDimensionFormat(type);
            return UnitUtils.ConvertToInternalUnits(format.Accuracy, format.GetUnitTypeId()) * 304.8;
        }

        private static bool NeedsRoundedDimensionType(DimensionType type, ICollection<string> warnings)
        {
            try { return DimensionAccuracyMm(type) > 10.000001; }
            catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ApplicationException || ex is InvalidOperationException)
            {
                warnings.Add($"Тип «{type.Name}»: не удалось прочитать точность. {ex.Message}");
                return false;
            }
        }

        private static DimensionType RoundedDimensionType(Document doc, DimensionType original, ICollection<string> warnings)
        {
            try
            {
                if (DimensionAccuracyMm(original) <= 10.000001) return original;
                string name = original.Name + "_Округление до 10 мм";
                var existing = new FilteredElementCollector(doc).OfClass(typeof(DimensionType)).Cast<DimensionType>()
                    .FirstOrDefault(type => string.Equals(type.Name, name, StringComparison.OrdinalIgnoreCase));
                if (existing != null)
                {
                    if (existing.StyleType == DimensionStyleType.Linear && DimensionAccuracyMm(existing) <= 10.000001)
                        return existing;
                    throw new InvalidOperationException($"Тип «{name}» уже существует с другими настройками.");
                }
                using (var sub = new SubTransaction(doc))
                {
                    if (sub.Start() != TransactionStatus.Started)
                        throw new InvalidOperationException("Не удалось начать изменение типа размера.");
                    var copy = (DimensionType)original.Duplicate(name);
                    var format = EffectiveDimensionFormat(original);
                    format.Accuracy = UnitUtils.ConvertFromInternalUnits(10 / 304.8, format.GetUnitTypeId());
                    copy.SetUnitsFormatOptions(format);
                    if (DimensionAccuracyMm(copy) > 10.000001)
                        throw new InvalidOperationException("Revit не применил точность 10 мм.");
                    if (sub.Commit() != TransactionStatus.Committed)
                        throw new InvalidOperationException("Revit отклонил изменение типа размера.");
                    return copy;
                }
            }
            catch (Exception ex) when (!(ex is Autodesk.Revit.Exceptions.RegenerationFailedException))
            {
                warnings.Add($"Тип «{original.Name}»: не удалось настроить округление до 10 мм. {ex.Message}");
                return original;
            }
        }

        private static PipeDimensionPlan PlanPipeDimension(View view, List<PipeWitness> witnesses, XYZ axis, XYZ alongPipe,
            XYZ position, XYZ normal, double offsetFt, double z, bool longitudinal, List<long> ids,
            List<OrientedBox> obstacles, TextMetrics text, out string reason)
        {
            var references = DistinctWitnesses(witnesses, axis);
            reason = "coincident_references";
            if (references.Count < 2) return null;
            var plan = new PipeDimensionPlan
            {
                Axis = axis, AlongPipe = alongPipe, Placement = new XYZ(position.X, position.Y, z), Normal = normal,
                OffsetFt = offsetFt, Longitudinal = longitudinal, Witnesses = references, PipeIds = ids, Text = text,
            };
            reason = "no_reference";

            // Продольный размер всегда рядом с трубой: ±1 offset, а сдвиг вдоль трубы относится только к подписям;
            // поперечный сдвигается вдоль трубы целиком. Порядок и выбор — общий модуль AnnotationLayout.
            var shifts = AnnotationLayout.UniformShifts(RevitText.ToFeet(3 * view.Scale), 3);
            IEnumerable<(XYZ Offset, XYZ Shift)> candidates = longitudinal
                ? AnnotationLayout.Sides(new[] { offsetFt }, shifts, false)
                    // Продольный размер — со стороны, противоположной марке (ViewFrame.TagSide).
                    .Where(c => (normal * c.Side).DotProduct(ViewFrame.Of(view).TagSide(alongPipe)) < 0)
                    .Select(c => (Offset: normal * (c.Side * c.Distance), Shift: alongPipe * c.Shift))
                : shifts.Select(shift => (Offset: XYZ.Zero, Shift: alongPipe * shift));
            var choice = AnnotationLayout.Choose(candidates, candidate =>
            {
                plan.Offset = candidate.Offset;
                plan.Shift = candidate.Shift;
                string first = null;
                double score = 0;
                foreach (var rect in PipeDimensionRects(view, plan))
                    foreach (var obstacle in obstacles)
                        if (rect.ConflictsWith(obstacle))
                        {
                            if (first == null) first = rect.IsStrip ? ObstacleKind.DimensionLine : ObstacleKind.DimensionLabel;
                            score += rect.OverlapArea(obstacle) + 1e-12;
                        }
                return new Verdict { Reason = first, Score = score };
            }, allowOverlap: true);
            // Обе ориентации сохраняем при наложении: разводка использует реальные габариты.
            if (!choice.Found) return null;
            plan.Offset = choice.Chosen.Offset;
            plan.Shift = choice.Chosen.Shift;
            plan.Overlap = choice.Overlap;
            obstacles.AddRange(PipeDimensionRects(view, plan));
            return plan;
        }

        private static XYZ PipeDimensionOrigin(PipeDimensionPlan plan) =>
            plan.Placement + plan.Offset + (plan.Longitudinal ? XYZ.Zero : plan.Shift);

        private static Line PipeDimensionLine(PipeDimensionPlan plan)
        {
            XYZ p = PipeDimensionOrigin(plan);
            double start = (plan.Witnesses[0].Point - p).DotProduct(plan.Axis);
            double end = (plan.Witnesses.Last().Point - p).DotProduct(plan.Axis);
            const double pad = 100.0 / 304.8;
            return Line.CreateBound(p + plan.Axis * (start - pad), p + plan.Axis * (end + pad));
        }

        /// <summary>Тонкая полоса линии и область подписи каждого сегмента (размер текста типа размера × масштаб).</summary>
        private static List<OrientedBox> PipeDimensionRects(View view, PipeDimensionPlan plan)
        {
            var frame = ViewFrame.Of(view);
            var line = PipeDimensionLine(plan);
            XYZ start = line.GetEndPoint(0), end = line.GetEndPoint(1);
            var rects = new List<OrientedBox>
            {
                OrientedBox.Strip(frame.X(start), frame.Y(start), frame.X(end), frame.Y(end), RevitText.ToFeet(0.5 * view.Scale)),
            };
            XYZ origin = PipeDimensionOrigin(plan);
            for (int i = 1; i < plan.Witnesses.Count; i++)
            {
                double from = (plan.Witnesses[i - 1].Point - origin).DotProduct(plan.Axis);
                double to = (plan.Witnesses[i].Point - origin).DotProduct(plan.Axis);
                XYZ centre = origin + plan.Axis * ((from + to) / 2) + (plan.Longitudinal ? plan.Shift : XYZ.Zero);
                int chars = Math.Max(3, Math.Round(Math.Abs(to - from) * 304.8, MidpointRounding.AwayFromZero).ToString("0").Length);
                rects.Add(OrientedBox.Label(frame.X(centre), frame.Y(centre), frame.X(plan.Axis), frame.Y(plan.Axis),
                    plan.Text.Width(chars), plan.Text.Height));
            }
            return rects;
        }

        private static int[] PlacePipeDimensions(Document doc, View view, List<PipeDimensionPlan> plans,
            List<Dictionary<string, object>> skipped, List<string> warnings,
            bool arrange, bool moveTextNotes, Dictionary<string, object> report)
        {
            var created = new int[2];
            if (plans.Count == 0) return created;
            using (ViewSession.Open(doc, view))
            using (var transaction = ModelTransaction.Start(doc, "AerBIM: размеры труб"))
            {
                // Ошибки Revit при фиксации: размер, на который указывает ошибка, удаляется и попадает в отчёт, остальные записываются.
                var handler = new PipeDimensionFailureHandler();
                transaction.SetFailuresPreprocessor(handler);
                var roundedTypes = new Dictionary<ElementId, DimensionType>();
                foreach (var plan in plans)
                {
                    if (plan.AnchorPlan != null && !plan.AnchorPlan.Created)
                    {
                        skipped.Add(PipeDimensionSkip(plan.PipeIds, "group_anchor_rejected"));
                        continue;
                    }
                    try
                    {
                        if (!roundedTypes.TryGetValue(plan.Type.Id, out DimensionType rounded))
                            roundedTypes[plan.Type.Id] = rounded = RoundedDimensionType(doc, plan.Type, warnings);
                        handler.Created[RevitIds.IdOf(TryPlacePipeDimension(doc, view, rounded, plan))] = plan;
                        plan.Created = true;
                        plan.PlacedType = rounded.Name;
                        created[plan.Longitudinal ? 0 : 1]++;
                    }
                    catch (Exception ex) when (!(ex is Autodesk.Revit.Exceptions.RegenerationFailedException))
                    {
                        warnings.Add($"Трубы {string.Join(", ", plan.PipeIds)}: {ex.Message}");
                        skipped.Add(PipeDimensionSkip(plan.PipeIds, "revit_rejected"));
                    }
                }
                if (created.Sum() > 0)
                {
                    if (arrange)
                    {
                        doc.Regenerate();
                        var left = ArrangeAnnotationsOperations.ArrangePlaced(doc, view,
                            handler.Created.Keys.Select(RevitIds.ToElementId).ToList(), moveTextNotes, warnings, report);
                        // После разводки наложение отмечается по самому размеру, а не по оценке при планировании.
                        if (left != null)
                            foreach (var item in handler.Created) item.Value.Overlap = left.Contains(item.Key);
                    }
                    try { transaction.Commit(); }
                    catch (RevitTransactionException ex) when (handler.Errors.Count > 0)
                    {
                        throw new InvalidOperationException(
                            "Revit отклонил запись размеров, изменения откачены: " + string.Join("; ", handler.Errors.Distinct().Take(10)), ex);
                    }
                    foreach (var removed in handler.Removed)
                    {
                        removed.Plan.Created = false;
                        created[removed.Plan.Longitudinal ? 0 : 1]--;
                        warnings.Add($"Трубы {string.Join(", ", removed.Plan.PipeIds)}: Revit отклонил размер при фиксации ({removed.Text}); размер удалён.");
                        skipped.Add(PipeDimensionSkip(removed.Plan.PipeIds, "revit_error_removed"));
                    }
                }
            }
            return created;
        }

        private sealed class PipeDimensionFailureHandler : IFailuresPreprocessor
        {
            public readonly Dictionary<long, PipeDimensionPlan> Created = new Dictionary<long, PipeDimensionPlan>();
            public readonly List<(PipeDimensionPlan Plan, string Text)> Removed = new List<(PipeDimensionPlan, string)>();
            public readonly List<string> Errors = new List<string>();

            public FailureProcessingResult PreprocessFailures(FailuresAccessor accessor)
            {
                var toDelete = new List<ElementId>();
                bool unresolved = false;
                foreach (FailureMessageAccessor message in accessor.GetFailureMessages())
                {
                    if (message.GetSeverity() == FailureSeverity.Warning) { accessor.DeleteWarning(message); continue; }
                    string text = message.GetDescriptionText();
                    var failing = message.GetFailingElementIds();
                    var mine = failing.Where(id => Created.ContainsKey(RevitIds.IdOf(id))).ToList();
                    if (mine.Count == 0)
                    {
                        // Ошибку не удалить нашими размерами: откат с текстом причины.
                        Errors.Add($"{text} [id {string.Join(", ", failing.Select(RevitIds.IdOf))}]");
                        unresolved = true;
                        continue;
                    }
                    foreach (ElementId id in mine)
                    {
                        PipeDimensionPlan plan = Created[RevitIds.IdOf(id)];
                        PluginLog.Warn("dimension_pipes.failure", $"{text}; размер {RevitIds.IdOf(id)}, трубы {string.Join(", ", plan.PipeIds)}");
                        if (Removed.All(item => item.Plan != plan)) Removed.Add((plan, text));
                        toDelete.Add(id);
                    }
                }
                if (unresolved) return FailureProcessingResult.ProceedWithRollBack;
                if (toDelete.Count == 0) return FailureProcessingResult.Continue;
                var removedPlans = new HashSet<PipeDimensionPlan>(toDelete.Select(id => Created[RevitIds.IdOf(id)]));
                foreach (var item in Created.Where(item => item.Value.AnchorPlan != null && removedPlans.Contains(item.Value.AnchorPlan)))
                {
                    if (Removed.All(removed => removed.Plan != item.Value))
                        Removed.Add((item.Value, "удалена привязанная цепочка группы"));
                    toDelete.Add(RevitIds.ToElementId(item.Key));
                }
                accessor.DeleteElements(toDelete.Distinct().ToList());
                return FailureProcessingResult.ProceedWithCommit;
            }
        }

        private static ElementId TryPlacePipeDimension(Document doc, View view, DimensionType type, PipeDimensionPlan plan)
        {
            var references = new ReferenceArray();
            foreach (var witness in plan.Witnesses) references.Append(witness.Reference);
            using (var sub = new SubTransaction(doc))
            {
                RevitTransactions.Start(sub);
                var dimension = doc.Create.NewDimension(view, PipeDimensionLine(plan), references, type);
                if (dimension == null) throw new InvalidOperationException("Revit не создал размер.");
                if (plan.Longitudinal && plan.Shift.GetLength() > 0)
                {
                    if (dimension.Segments.Size > 0)
                    {
                        foreach (DimensionSegment segment in dimension.Segments)
                            if (segment.IsTextPositionAdjustable()) segment.TextPosition += plan.Shift;
                    }
                    else if (dimension.IsTextPositionAdjustable()) dimension.TextPosition += plan.Shift;
                }
                AnnotationMark.Set(dimension, "dimension_pipes");
                RevitTransactions.CommitOrThrow(sub);
                return dimension.Id;
            }
        }

        /// <summary>Наружный радиус в футах: у трубы по «Внешний диаметр», иначе по номинальному диаметру MEPCurve.</summary>
        private static double OuterRadius(MEPCurve curve)
        {
            Parameter outer = curve.get_Parameter(BuiltInParameter.RBS_PIPE_OUTER_DIAMETER);
            if (outer != null && outer.HasValue && outer.AsDouble() > 0) return outer.AsDouble() / 2;
            try { return curve.Diameter / 2; }
            catch (Autodesk.Revit.Exceptions.InvalidOperationException) { return 0; }
        }

        private static List<long> PipeIds(PipeRun run) => run.Pipes.Select(pipe => RevitIds.IdOf(pipe.Id)).ToList();
        private static double[] DimensionPointMm(XYZ point) => new[] { point.X * 304.8, point.Y * 304.8, point.Z * 304.8 };
        private static Dictionary<string, object> PipeDimensionSkip(IReadOnlyList<long> ids, string reason) =>
            new Dictionary<string, object> { ["pipeIds"] = ids, ["reason"] = reason };

        /// <summary>Пропуск из-за непараллельных опор: вид опоры и угол отклонения в градусах.</summary>
        private static Dictionary<string, object> PipeDimensionSkip(IReadOnlyList<long> ids, string reason, string kind, double angleDegrees)
        {
            var skip = PipeDimensionSkip(ids, reason);
            skip["referenceKind"] = kind;
            skip["angleDegrees"] = angleDegrees;
            return skip;
        }

        private static void ValidatePipeDimensionDistance(double value, string name)
        {
            if (double.IsNaN(value) || double.IsInfinity(value) || value < 0)
                throw new ArgumentException($"{name}: требуется конечное неотрицательное число.");
        }
    }
}

