using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;

namespace PluginForRevit2022.Core
{
    internal static class SouyeRouteJointDiagnostics
    {
        internal sealed class EndpointGap
        {
            public long SourceId;
            public long OtherId;
            public int Endpoint;
            public XYZ Source;
            public XYZ SpatialProjection;
            public XYZ PlanProjection;
            public bool Interior;
            public bool NativeProjection;
            public double DistanceMm => RevitText.ToMm(Source.DistanceTo(SpatialProjection));

            public bool SameBoundary(EndpointGap other)
            {
                const double tolerance = 1.0 / 304.8;
                return (SourceId == other.SourceId && Source.DistanceTo(other.Source) <= tolerance &&
                    SpatialProjection.DistanceTo(other.SpatialProjection) <= tolerance) ||
                    (SourceId == other.OtherId && Source.DistanceTo(other.SpatialProjection) <= tolerance &&
                    SpatialProjection.DistanceTo(other.Source) <= tolerance);
            }

            public Dictionary<string, object> ToResult()
            {
                double planGap = RevitText.ToMm(PlanDistance(Source, PlanProjection));
                double height = RevitText.ToMm(Source.Z - PlanProjection.Z);
                return new Dictionary<string, object>
                {
                    ["sourceRouteElementId"] = SourceId, ["otherRouteElementId"] = OtherId,
                    ["endpointIndex"] = Endpoint, ["sourcePointMm"] = PointMm(Source),
                    ["xyzProjectionMm"] = PointMm(SpatialProjection), ["planProjectionMm"] = PointMm(PlanProjection),
                    ["xyzGapMm"] = DistanceMm, ["planGapMm"] = planGap, ["verticalOffsetAtPlanProjectionMm"] = height,
                    ["projectsToInterior"] = Interior, ["nativeCurveProjection"] = NativeProjection,
                    ["xyOnlyCoincidence"] = planGap <= 1.0 && DistanceMm > 1.0,
                };
            }
        }

        internal static Curve BoundedCurve(Element element) =>
            element.Location is LocationCurve location && location.Curve != null && location.Curve.IsBound
                ? location.Curve : throw new ArgumentException($"У кабеля ID {element.Id} нет ограниченной кривой.");

        internal static Dictionary<string, object> CurveInfo(Element element, Curve curve) => new Dictionary<string, object>
        {
            ["elementId"] = RevitIds.IdOf(element.Id),
            ["name"] = element.Name,
            ["comments"] = DeviceMarkingOperations.CommentOf(element),
            ["curveKind"] = curve.GetType().Name,
            ["endpointsMm"] = new[] { PointMm(curve.GetEndPoint(0)), PointMm(curve.GetEndPoint(1)) },
        };

        internal static IEnumerable<EndpointGap> EndpointGaps(long sourceId, Curve source, long otherId, Curve other)
        {
            XYZ a = other.GetEndPoint(0), b = other.GetEndPoint(1);
            var points = other.Tessellate();
            for (int index = 0; index < 2; index++)
            {
                XYZ sourceEnd = source.GetEndPoint(index);
                XYZ spatial = sourceEnd.DistanceTo(a) <= sourceEnd.DistanceTo(b) ? a : b;
                bool native = false;
                try
                {
                    IntersectionResult projected = other.Project(sourceEnd);
                    if (projected?.XYZPoint != null && other.IsInside(projected.Parameter))
                    {
                        spatial = projected.XYZPoint;
                        native = true;
                    }
                }
                catch (Autodesk.Revit.Exceptions.InvalidOperationException repositoryRuleException)
                {
                    // У отдельных кривых нет единственной нормальной проекции. Показываем ближайший конец и отмечаем это в ответе.
                    PluginForRevit2022.Core.PluginLog.Warn("SouyeRouteJointDiagnostics.handled", repositoryRuleException.Message);
                }

                XYZ planPoint = a;
                for (int i = 1; i < points.Count; i++)
                {
                    XYZ from = points[i - 1], direction = points[i] - from;
                    double lengthSquared = direction.X * direction.X + direction.Y * direction.Y;
                    if (lengthSquared < 1e-12) continue;
                    double t = ((sourceEnd.X - from.X) * direction.X + (sourceEnd.Y - from.Y) * direction.Y) / lengthSquared;
                    XYZ candidate = from + Math.Max(0, Math.Min(1, t)) * direction;
                    if (PlanDistance(sourceEnd, candidate) < PlanDistance(sourceEnd, planPoint)) planPoint = candidate;
                }

                double tolerance = 1.0 / 304.8;
                yield return new EndpointGap
                {
                    SourceId = sourceId, OtherId = otherId, Endpoint = index, Source = sourceEnd,
                    SpatialProjection = spatial, PlanProjection = planPoint,
                    Interior = native && spatial.DistanceTo(a) > tolerance && spatial.DistanceTo(b) > tolerance,
                    NativeProjection = native,
                };
            }
        }

        internal static Dictionary<string, object> ConnectorEvidence(Element element, long otherId)
        {
            var references = new HashSet<long>();
            var direct = new List<Dictionary<string, object>>();
            int count = 0;
            string warning = null;
            try
            {
                ConnectorManager manager = (element as MEPCurve)?.ConnectorManager ?? (element as FamilyInstance)?.MEPModel?.ConnectorManager;
                if (manager != null)
                {
                    foreach (Connector connector in manager.Connectors)
                    {
                        if (connector.ConnectorType == ConnectorType.Logical) continue;
                        count++;
                        foreach (Connector connected in connector.AllRefs)
                        {
                            if (connected.ConnectorType == ConnectorType.Logical || connected.Owner == null || connected.Owner.Id == element.Id)
                                continue;
                            long owner = RevitIds.IdOf(connected.Owner.Id);
                            references.Add(owner);
                            if (owner == otherId)
                                direct.Add(new Dictionary<string, object>
                                {
                                    ["pointMm"] = PointMm(connector.Origin), ["otherPointMm"] = PointMm(connected.Origin),
                                });
                        }
                    }
                }
            }
            catch (Autodesk.Revit.Exceptions.InvalidOperationException ex)
            {
                warning = ex.Message;
            }

            return new Dictionary<string, object>
            {
                ["readablePhysicalConnectorCount"] = count,
                ["directReferenceToOtherRoute"] = direct.Count > 0,
                ["directReferencesMm"] = direct,
                ["referencedOwnerIds"] = references.OrderBy(id => id).ToList(),
                ["readWarning"] = warning,
            };
        }

        internal static double[] PointMm(XYZ point) =>
            new[] { point.X * 304.8, point.Y * 304.8, point.Z * 304.8 };

        private static double PlanDistance(XYZ a, XYZ b)
        {
            double dx = a.X - b.X, dy = a.Y - b.Y;
            return Math.Sqrt(dx * dx + dy * dy);
        }
    }
}