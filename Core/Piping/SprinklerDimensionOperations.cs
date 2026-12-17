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
        private static Dictionary<string, object> DimensionSprinklers(Document doc, ViewPlan view,
            ICollection<ElementId> selectedIds, IEnumerable<string> systems, string dimensionType, double anchorMaxMm,
            bool dryRun, bool arrange, bool moveTextNotes, string profile,
            IReadOnlyDictionary<string, string> systemMap, int? maxSegments)
        {
            if (view.GenLevel == null) throw new ArgumentException("У плана нет связанного уровня.");
            var warnings = new List<string>();
            var skipped = new List<Dictionary<string, object>>();
            var plans = new List<PipeDimensionPlan>();
            var profiles = AnnotationProfiles.Read(doc);
            var systemNames = new HashSet<string>((systems ?? Enumerable.Empty<string>()).Where(name =>
                !string.IsNullOrWhiteSpace(name)).Select(name => name.Trim()), StringComparer.OrdinalIgnoreCase);
            var collector = new FilteredElementCollector(doc, view.Id).OfCategory(BuiltInCategory.OST_Sprinklers)
                .WhereElementIsNotElementType().OfType<FamilyInstance>();
            var selection = new HashSet<ElementId>(selectedIds ?? Array.Empty<ElementId>());
            var targets = SprinklerPatternAnalysis.DimensionTargets(collector.OrderBy(e => RevitIds.IdOf(e.Id)))
                .Where(target => selection.Count == 0 || selection.Contains(target.Sprinkler.Id) ||
                    (target.Host != null && selection.Contains(target.Host.Id)));
            var linked = LinkScope.LoadedLinks(doc);
            var existing = new FilteredElementCollector(doc, view.Id).OfClass(typeof(Dimension)).Cast<Dimension>()
                .Where(dimension => !(dimension is SpotDimension) && dimension.Curve is Line).ToList();
            string ChainKey(IEnumerable<Reference> references) => string.Join("|", references
                .Select(reference => reference.ConvertToStableRepresentation(doc)).OrderBy(value => value, StringComparer.Ordinal));
            var anchorWarnings = new HashSet<string>();
            var anchored = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in existing.Where(dimension => HasBuildingWitness(dimension, anchorWarnings)))
            {
                try { anchored.Add(ChainKey(item.References.Cast<Reference>())); }
                catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ApplicationException || ex is InvalidOperationException)
                {
                    warnings.Add($"Размер ID {RevitIds.IdOf(item.Id)}: {ex.Message}");
                }
            }
            warnings.AddRange(anchorWarnings);
            var obstacles = AnnotationObstacles.Collect(doc, view).ForDimensions();
            var dimensionTypes = new FilteredElementCollector(doc).OfClass(typeof(DimensionType)).Cast<DimensionType>()
                .Where(type => type.StyleType == DimensionStyleType.Linear).ToList();
            var types = new Dictionary<DimensionType, TextMetrics>();
            var rows = new List<(XYZ Axis, string System, AnnotationProfile Profile, DimensionType Type, List<PipeWitness> Witnesses)>();
            foreach (var target in targets)
            {
                var sprinkler = target.Sprinkler;
                var id = RevitIds.IdOf(sprinkler.Id);
                void Skip(string reason) => skipped.Add(SprinklerSkip(new[] { id }, reason));
                if (systemNames.Count != 0 && (target.Host == null || !PipeGeometry.MatchesSystem(target.Host, systemNames))) continue;
                if (target.Axis == null || !(sprinkler.Location is LocationPoint location))
                { Skip("no_branch_axis"); continue; }
                var resolution = AnnotationProfiles.Resolve(doc, view, target.Host, profile, systemMap, profiles);
                var settings = resolution.Profile;
                if (settings == null)
                {
                    var item = SprinklerSkip(new[] { id }, "unknown_system");
                    item["system"] = resolution.System;
                    item["matches"] = resolution.Matches ?? Array.Empty<string>();
                    item["details"] = resolution.Reason;
                    skipped.Add(item);
                    continue;
                }
                string typeName = string.IsNullOrWhiteSpace(dimensionType) ? settings.DimensionType : dimensionType;
                var type = dimensionTypes.FirstOrDefault(item => string.Equals(item.Name, typeName, StringComparison.OrdinalIgnoreCase));
                if (type == null)
                {
                    var item = SprinklerSkip(new[] { id }, "unknown_dimension_type");
                    item["profile"] = settings.Name;
                    item["system"] = resolution.System;
                    item["dimensionType"] = typeName;
                    skipped.Add(item);
                    continue;
                }
                var reference = PipeFittingPlane(sprinkler, target.Axis, out XYZ normal);
                var witness = new PipeWitness { Point = location.Point, Direction = normal, IsPlane = true,
                    Reference = reference, Kind = "sprinkler_axis" };
                if (reference == null || NotParallel(new[] { witness }, target.Axis, out _, out _))
                { Skip("no_family_axis_reference"); continue; }
                var row = rows.FirstOrDefault(item => item.Profile == settings &&
                    string.Equals(item.System, resolution.System, StringComparison.OrdinalIgnoreCase) &&
                    item.Axis.CrossProduct(target.Axis).GetLength() <= PipeParallelSin &&
                    Math.Abs((witness.Point - item.Witnesses[0].Point).DotProduct(XYZ.BasisZ.CrossProduct(item.Axis))) <= PipeReferenceTolerance);
                if (row.Witnesses == null)
                {
                    row = (target.Axis, resolution.System, settings, type, new List<PipeWitness>());
                    rows.Add(row);
                }
                row.Witnesses.Add(witness);
            }

            foreach (var row in rows)
            {
                var ordered = DistinctWitnesses(row.Witnesses, row.Axis);
                var ids = ordered.Select(w => RevitIds.IdOf(w.Reference.ElementId)).ToList();
                double limit = RevitText.ToFeet(anchorMaxMm);
                var left = PipeStructureAnchor(doc, view, linked, ordered[0].Point, row.Axis, limit, -1);
                var right = PipeStructureAnchor(doc, view, linked, ordered[ordered.Count - 1].Point, row.Axis, limit, 1);
                if (left == null || right == null || NotParallel(new[] { left, right }, row.Axis, out _, out _))
                { skipped.Add(SprinklerSkip(ids, "no_two_parallel_structure_anchors")); continue; }
                int cap = maxSegments ?? row.Profile.MaxSegments;
                if (cap == 1 && ordered.Count > 1)
                { skipped.Add(SprinklerSkip(ids, "segment_limit_cannot_link_row")); continue; }
                if (!types.TryGetValue(row.Type, out TextMetrics metrics))
                    types[row.Type] = metrics = TextMetrics.Of(row.Type, view);
                foreach (var chain in SprinklerChains(ordered, left, right, cap))
                {
                    var chainIds = chain.Where(w => w.Kind == "sprinkler_axis")
                        .Select(w => RevitIds.IdOf(w.Reference.ElementId)).ToList();
                    if (anchored.Contains(ChainKey(chain.Select(w => w.Reference))))
                    { skipped.Add(SprinklerSkip(chainIds, "already_dimensioned")); continue; }
                    XYZ normal = XYZ.BasisZ.CrossProduct(row.Axis);
                    XYZ centre = (chain[0].Point + chain[chain.Count - 1].Point) * 0.5;
                    var plan = PlanPipeDimension(view, chain, row.Axis, normal, centre, null, 0,
                        view.GenLevel.ProjectElevation, false, chainIds, obstacles, metrics, out string reason);
                    if (plan == null) { skipped.Add(SprinklerSkip(chainIds, reason)); continue; }
                    plan.Type = row.Type;
                    plan.Profile = row.Profile.Name;
                    plans.Add(plan);
                }
            }

            var result = new Dictionary<string, object>
            {
                ["view"] = view.Name, ["targets"] = "sprinklers", ["dryRun"] = dryRun,
                ["planned"] = plans.Count, ["skipped"] = skipped, ["warnings"] = warnings,
            };
            if (skipped.Any(item => Equals(item["reason"], "unknown_system") || Equals(item["reason"], "unknown_dimension_type")))
            {
                result["needsInput"] = "Укажите profile или systemMap и проверьте тип линейного размера.";
                result["profiles"] = profiles.Select(item => item.Name).ToArray();
                result["dimensionTypes"] = ListDimensionTypes(doc);
            }
            var placementSkipped = new List<Dictionary<string, object>>();
            result["created"] = dryRun ? 0 : PlacePipeDimensions(doc, view, plans, placementSkipped, warnings,
                arrange, moveTextNotes, result).Sum();
            skipped.AddRange(placementSkipped.Select(item =>
            {
                item["sprinklerIds"] = item["pipeIds"];
                item.Remove("pipeIds");
                return item;
            }));
            result["plan"] = plans.Select(plan => new
            {
                sprinklerIds = plan.PipeIds, profile = plan.Profile, dimensionType = plan.Type.Name,
                segments = plan.Witnesses.Count - 1,
                references = plan.Witnesses.Select(w => new { kind = w.Kind, elementId = RevitIds.IdOf(w.Reference.ElementId),
                    linkedElementId = w.Reference.LinkedElementId == ElementId.InvalidElementId ? (long?)null : RevitIds.IdOf(w.Reference.LinkedElementId),
                    pointMm = DimensionPointMm(w.Point) }).ToArray(),
                overlap = plan.Overlap, created = plan.Created,
            }).ToArray();
            return result;
        }

        private static IEnumerable<List<PipeWitness>> SprinklerChains(List<PipeWitness> ordered, PipeWitness left, PipeWitness right, int cap)
        {
            if (ordered.Count + 1 <= cap)
            {
                yield return new[] { left }.Concat(ordered).Concat(new[] { right }).ToList();
                yield break;
            }
            for (int first = 0; first < ordered.Count;)
            {
                int count = Math.Min(cap, ordered.Count - first);
                bool last = first + count == ordered.Count && first != 0;
                var chain = ordered.GetRange(first, count);
                if (last) chain.Add(right);
                else chain.Insert(0, left);
                yield return chain;
                if (last) yield break;
                first = count == 1 ? first + 1 : first + count - 1;
            }
            if (cap == 1) yield return new List<PipeWitness> { ordered[0], right };
        }

        private static Dictionary<string, object> SprinklerSkip(IReadOnlyList<long> ids, string reason) =>
            new Dictionary<string, object> { ["sprinklerIds"] = ids, ["reason"] = reason };
    }
}
