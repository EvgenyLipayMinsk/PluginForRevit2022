using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace PluginForRevit2022.Core
{
    internal static class AnnotationInspection
    {
        public static object Inspect(UIDocument ui, IReadOnlyList<long> ids)
        {
            Document doc = ui.Document;
            IEnumerable<ElementId> selected = ids == null
                ? ui.Selection.GetElementIds()
                : ids.Select(RevitIds.ToElementId);
            var results = new List<object>();
            var skipped = new List<object>();
            foreach (ElementId id in selected.Distinct())
            {
                Element element = doc.GetElement(id);
                try
                {
                    if (element is Dimension dimension) results.Add(DescribeDimension(doc, dimension));
                    else if (element is IndependentTag tag) results.Add(DescribeTag(doc, tag));
                    else skipped.Add(new { id = RevitIds.IdOf(id), reason = element == null ? "Элемент не найден." : "Элемент не является размером или маркой." });
                }
                catch (Exception ex)
                {
                    PluginLog.Warn("annotation.inspect", $"ID {RevitIds.IdOf(id)}: {ex.Message}");
                    skipped.Add(new { id = RevitIds.IdOf(id), reason = ex.Message });
                }
            }

            return new { annotations = results, skipped };
        }

        private static object DescribeDimension(Document doc, Dimension dimension)
        {
            var segments = dimension.Segments.Cast<DimensionSegment>()
                .Select(segment => new { value = (double?)segment.Value, text = segment.ValueString }).ToList();
            var view = doc.GetElement(dimension.OwnerViewId) as View;
            Curve curve = dimension.Curve;
            XYZ start = curve?.IsBound == true ? curve.GetEndPoint(0) : (curve as Line)?.Origin;
            XYZ direction = curve is Line line ? line.Direction
                : curve?.IsBound == true ? curve.ComputeDerivatives(0, true).BasisX.Normalize() : null;
            var warnings = new List<string>();
            var references = new List<Dictionary<string, object>>();
            foreach (Reference reference in dimension.References)
                references.Add(DescribeReference(doc, view, start, curve as Line, reference, warnings));

            return new
            {
                id = RevitIds.IdOf(dimension.Id),
                kind = "dimension",
                type = doc.GetElement(dimension.GetTypeId())?.Name,
                viewId = RevitIds.IdOf(dimension.OwnerViewId),
                view = view?.Name,
                valueMm = segments.Count == 0 ? Mm(dimension.Value) : null,
                valueText = segments.Count == 0 ? dimension.ValueString : null,
                totalMm = segments.Count == 0 ? Mm(dimension.Value) :
                    segments.All(segment => segment.value.HasValue) ? Mm(segments.Sum(segment => segment.value)) : null,
                segments = segments.Select(segment => new { valueMm = Mm(segment.value), valueText = segment.text }).ToList(),
                curve = curve == null ? null : new { type = curve.GetType().Name, startMm = PointMm(start), direction = Components(direction) },
                references,
                warnings,
            };
        }

        private static Dictionary<string, object> DescribeReference(Document doc, View view, XYZ linePoint, Line dimensionLine,
            Reference reference, List<string> warnings)
        {
            Element host = doc.GetElement(reference.ElementId);
            var link = reference.LinkedElementId != ElementId.InvalidElementId ? host as RevitLinkInstance : null;
            Document source = link == null ? doc : link.GetLinkDocument();
            ElementId targetId = link == null ? reference.ElementId : reference.LinkedElementId;
            Element target = source?.GetElement(targetId);
            string kind = "unknown";
            string stable = null;
            string familyReferenceType = null;
            XYZ point = null;
            string pointSource = null;
            try
            {
                stable = reference.ConvertToStableRepresentation(doc);
                if (target != null)
                {
                    Reference local = link == null ? reference : reference.CreateReferenceInLink();
                    kind = ReferenceKind(source, target, local, out familyReferenceType, out point);
                    if (point != null) pointSource = "referenceGeometry";
                    else if (target.Location is LocationPoint placement)
                    {
                        point = placement.Point;
                        pointSource = "elementLocation";
                    }
                    else if (target.Location is LocationCurve centre && centre.Curve.IsBound)
                    {
                        point = centre.Curve.Evaluate(0.5, true);
                        pointSource = "elementLocation";
                    }
                    if (point != null && link != null) point = link.GetTotalTransform().OfPoint(point);
                }
            }
            catch (Exception ex)
            {
                warnings.Add($"Ссылка ID {RevitIds.IdOf(targetId)}: {ex.Message}");
            }

            double? offsetMm = null;
            if (point != null && linePoint != null && dimensionLine != null && view != null)
            {
                XYZ perpendicular = view.ViewDirection.CrossProduct(dimensionLine.Direction);
                if (perpendicular.GetLength() > 1e-9)
                    offsetMm = RevitText.ToMm(Math.Abs((point - linePoint).DotProduct(perpendicular.Normalize())));
            }

            return new Dictionary<string, object>
            {
                ["elementId"] = RevitIds.IdOf(targetId),
                ["category"] = target?.Category?.Name,
                ["elementName"] = target?.Name,
                ["linkInstanceId"] = link == null ? (long?)null : RevitIds.IdOf(link.Id),
                ["linkName"] = link?.Name,
                ["elementReferenceType"] = reference.ElementReferenceType.ToString(),
                ["stableRepresentation"] = stable,
                ["kind"] = kind,
                ["familyReferenceType"] = familyReferenceType,
                ["offsetMm"] = offsetMm,
                ["offsetPointSource"] = pointSource,
            };
        }

        private static string ReferenceKind(Document doc, Element element, Reference reference, out string familyType, out XYZ point)
        {
            familyType = null;
            point = null;
            if (element is Grid) return "axis";
            if (element is ReferencePlane) return "referencePlane";
            if (element is FamilyInstance family)
            {
                var type = family.GetReferenceType(reference);
                if (type != FamilyInstanceReferenceType.NotAReference)
                {
                    familyType = type.ToString();
                    return "referencePlane";
                }
            }

            GeometryObject geometry = element.GetGeometryObjectFromReference(reference);
            if (geometry is PlanarFace face)
            {
                point = face.Origin;
                return "face";
            }
            if (geometry is Face) return "face";

            Curve axis = (element.Location as LocationCurve)?.Curve;
            if (axis?.IsBound == true)
            {
                string stable = reference.ConvertToStableRepresentation(doc);
                if (axis.Reference != null && string.Equals(stable, axis.Reference.ConvertToStableRepresentation(doc), StringComparison.Ordinal))
                {
                    point = axis.Evaluate(0.5, true);
                    return "centerline";
                }
                for (int i = 0; i < 2; i++)
                {
                    Reference endpoint = axis.GetEndPointReference(i);
                    if (endpoint != null && string.Equals(stable, endpoint.ConvertToStableRepresentation(doc), StringComparison.Ordinal))
                    {
                        point = axis.GetEndPoint(i);
                        return "endpoint";
                    }
                }
            }

            if (geometry is Point geometryPoint)
            {
                point = geometryPoint.Coord;
                if (axis?.IsBound == true && (point.IsAlmostEqualTo(axis.GetEndPoint(0)) || point.IsAlmostEqualTo(axis.GetEndPoint(1))))
                    return "endpoint";
                return "point";
            }

            if (geometry is Curve curve && curve.IsBound)
            {
                point = curve.Evaluate(0.5, true);
                if (axis?.IsBound == true &&
                    (curve.GetEndPoint(0).IsAlmostEqualTo(axis.GetEndPoint(0)) && curve.GetEndPoint(1).IsAlmostEqualTo(axis.GetEndPoint(1)) ||
                     curve.GetEndPoint(0).IsAlmostEqualTo(axis.GetEndPoint(1)) && curve.GetEndPoint(1).IsAlmostEqualTo(axis.GetEndPoint(0))))
                    return "centerline";
                return "curve";
            }

            return "unknown";
        }

        private static object DescribeTag(Document doc, IndependentTag tag)
        {
            var type = doc.GetElement(tag.GetTypeId()) as FamilySymbol;
            var targets = RevitCompat.TaggedElements(tag).Select(target =>
            {
                if (target.LinkedElementId == ElementId.InvalidElementId)
                {
                    Element element = doc.GetElement(target.HostElementId);
                    return new { elementId = RevitIds.IdOf(target.HostElementId), linkInstanceId = (long?)null, linkName = (string)null, category = element?.Category?.Name };
                }

                var link = doc.GetElement(target.LinkInstanceId) as RevitLinkInstance;
                Element linked = link?.GetLinkDocument()?.GetElement(target.LinkedElementId);
                return new { elementId = RevitIds.IdOf(target.LinkedElementId), linkInstanceId = (long?)RevitIds.IdOf(target.LinkInstanceId), linkName = link?.Name, category = linked?.Category?.Name };
            }).ToList();

            return new
            {
                id = RevitIds.IdOf(tag.Id),
                kind = "tag",
                type = type?.Name,
                family = type?.FamilyName,
                viewId = RevitIds.IdOf(tag.OwnerViewId),
                view = doc.GetElement(tag.OwnerViewId)?.Name,
                taggedElements = targets,
                headMm = PointMm(tag.TagHeadPosition),
                hasLeader = tag.HasLeader,
                orientation = tag.TagOrientation.ToString(),
                text = tag.TagText,
            };
        }

        private static double? Mm(double? value) => value.HasValue ? (double?)RevitText.ToMm(value.Value) : null;
        private static double[] PointMm(XYZ point) => point == null ? null : new[] { RevitText.ToMm(point.X), RevitText.ToMm(point.Y), RevitText.ToMm(point.Z) };
        private static double[] Components(XYZ vector) => vector == null ? null : new[] { vector.X, vector.Y, vector.Z };
    }
}
