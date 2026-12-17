using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Autodesk.Revit.DB;
using static PluginForRevit2022.Core.Piping.PipeGeometry;

namespace PluginForRevit2022.Core.Clashes
{
    internal sealed class ObstacleIndex
    {
        internal sealed class Hit
        {
            public long ElementId;
            public long? LinkId;
            public string LinkName, ClashClass;
            public double? DepthMm;
            public XYZ Min, Max;
            /// <summary>Препятствие — другое соединение этого же запуска; ElementId указывает на его исходный элемент.</summary>
            public bool PlannedConnection;

            public Dictionary<string, object> ToResult()
            {
                var result = new Dictionary<string, object>
                {
                    ["elementId"] = ElementId, ["linkId"] = LinkId, ["linkName"] = LinkName,
                    ["clashClass"] = ClashClass, ["depthMm"] = DepthMm.HasValue ? (object)Math.Round(DepthMm.Value, 2, MidpointRounding.AwayFromZero) : null,
                };
                if (PlannedConnection) result["plannedConnection"] = true;
                return result;
            }
        }

        private sealed class Item
        {
            public Element Element;
            public long GeometryId;
            public Transform ToHost;
            public Hit Hit;
            public string LegacyLabel;
            public List<Solid> Solids;
        }

        private readonly Document _document;
        private readonly ClashProfile _profile;
        private readonly Outline _bounds;
        private readonly ViewDetailLevel _detail;
        private readonly List<ClashProfile.LinkRule> _links = new List<ClashProfile.LinkRule>();
        private readonly SpatialGrid<Item> _grid = new SpatialGrid<Item>();
        private readonly Dictionary<long, Item> _hostGeometry = new Dictionary<long, Item>();
        private readonly Dictionary<long, List<Item>> _hostItems = new Dictionary<long, List<Item>>();
        private readonly HashSet<string> _geometryWarnings = new HashSet<string>(StringComparer.Ordinal);
        private readonly Stopwatch _checks = new Stopwatch();

        public List<string> Warnings { get; } = new List<string>();
        public double BuildMs { get; private set; }
        public double CheckMs => _checks.Elapsed.TotalMilliseconds;
        public double ClearanceMm => _profile.ClearanceMm;

        internal bool Covers(Outline bounds) => _bounds == null ||
            (_bounds.MinimumPoint.X <= bounds.MinimumPoint.X && _bounds.MinimumPoint.Y <= bounds.MinimumPoint.Y &&
            _bounds.MinimumPoint.Z <= bounds.MinimumPoint.Z && _bounds.MaximumPoint.X >= bounds.MaximumPoint.X &&
            _bounds.MaximumPoint.Y >= bounds.MaximumPoint.Y && _bounds.MaximumPoint.Z >= bounds.MaximumPoint.Z);
        public int Count { get; private set; }

        private ObstacleIndex(Document document, ClashProfile profile, Outline bounds, ViewDetailLevel detail)
        {
            _document = document;
            _profile = profile;
            _bounds = bounds;
            _detail = detail;
        }

        internal static ObstacleIndex Build(Document document, ClashProfile profile, Outline bounds = null, OperationBudget budget = null)
        {
            var watch = Stopwatch.StartNew();
            var index = new ObstacleIndex(document, profile, bounds, ViewDetailLevel.Fine);
            index._links.AddRange(profile.ResolveLinks(document, index.Warnings, true, budget));
            index.AddSource(document, Transform.Identity, null, null, profile.CategoriesFor(null),
                e => profile.Classify(e, null), budget: budget);
            foreach (ClashProfile.LinkRule link in index._links)
            {
                if (budget?.Expired == true) break;
                if (link.Document == null || link.ClashClass == ClashProfile.Ignore) continue;
                index.AddSource(link.Document, link.Instance.GetTotalTransform(), link.Id, link.Instance.Name,
                    profile.CategoriesFor(link), e => profile.Classify(e, link), budget: budget);
            }
            index.BuildMs = watch.Elapsed.TotalMilliseconds;
            return index;
        }

        // Preserve the estimator's category set, exclusions, bounds and Medium geometry used for OU measurements.
        internal static ObstacleIndex BuildLegacy(Document host,
            IEnumerable<(Document Document, Transform ToHost, string Discipline)> links, BuiltInCategory[] categories, Outline bounds,
            OperationBudget budget)
        {
            var watch = Stopwatch.StartNew();
            var index = new ObstacleIndex(host, null, bounds, ViewDetailLevel.Medium);
            foreach (var link in links)
            {
                if (budget.Expired) break;
                index.AddSource(link.Document, link.ToHost, null, null, categories, e =>
                {
                    bool pipe = IsPipe(e) || IsPipeFitting(e) || IsCategory(e, BuiltInCategory.OST_PipeAccessory);
                    return pipe && IsFireSystemType(e.Document, SystemTypeId(e)) ? ClashProfile.Ignore : ClashProfile.Avoid;
                }, link.Discipline, budget);
            }
            index.BuildMs = watch.Elapsed.TotalMilliseconds;
            return index;
        }

        private void AddSource(Document doc, Transform toHost, long? linkId, string linkName,
            IEnumerable<BuiltInCategory> categories, Func<Element, string> classify, string legacyDiscipline = null,
            OperationBudget budget = null)
        {
            if (budget?.Expired == true) return;
            var filterCategories = categories.Distinct().ToList();
            if (filterCategories.Count == 0) return;
            var elements = new FilteredElementCollector(doc).WherePasses(new ElementMulticategoryFilter(filterCategories))
                .WhereElementIsNotElementType();
            if (_bounds != null)
            {
                Bounds(_bounds.MinimumPoint, _bounds.MaximumPoint, toHost.Inverse, out XYZ lo, out XYZ hi);
                elements.WherePasses(new BoundingBoxIntersectsFilter(new Outline(lo, hi)));
            }

            foreach (Element element in elements)
            {
                if (budget?.Expired == true) break;
                AddItem(element, toHost, linkId, linkName, classify(element), legacyDiscipline);
            }
        }

        private void AddItem(Element element, Transform toHost, long? linkId, string linkName, string classification, string legacyDiscipline)
        {
            bool legacy = legacyDiscipline != null;
            if (classification == ClashProfile.Ignore) return;
            Element primary = legacy ? element : ClashProfile.Primary(element);
            BoundingBoxXYZ box = element.get_BoundingBox(null);
            if (box == null || primary == null) return;
            Transform boxToHost = legacy ? toHost : toHost.Multiply(box.Transform);
            Bounds(box.Min, box.Max, boxToHost, out XYZ min, out XYZ max);
            var item = new Item
            {
                Element = element, GeometryId = RevitIds.IdOf(element.Id), ToHost = toHost,
                Hit = new Hit { ElementId = RevitIds.IdOf(primary.Id), LinkId = linkId, LinkName = linkName,
                    ClashClass = classification, Min = min, Max = max },
                LegacyLabel = legacy ? legacyDiscipline + ": " + (element.Category?.Name ?? "?") : null,
            };
            if (_bounds != null)
            {
                if (!legacy && !Overlaps(min, max, _bounds.MinimumPoint, _bounds.MaximumPoint)) return;
                // В старом анализе начало перебора ограничено рабочим объёмом.
                min = Max(min, _bounds.MinimumPoint);
                max = Min(max, _bounds.MaximumPoint);
            }
            Count++;
            _grid.Add(item, item.Hit.Min.X, item.Hit.Min.Y, item.Hit.Max.X, item.Hit.Max.Y, min.X, min.Y, max.X, max.Y);
            if (legacy || linkId.HasValue) return;
            _hostGeometry.Add(item.GeometryId, item);
            if (!_hostItems.TryGetValue(item.Hit.ElementId, out var components))
                _hostItems[item.Hit.ElementId] = components = new List<Item>();
            components.Add(item);
        }

        internal void RefreshHostElements(IEnumerable<long> elementIds, OperationBudget budget = null)
        {
            if (_profile == null) return;
            var owners = new HashSet<long>();
            foreach (long id in elementIds)
            {
                if (budget?.Expired == true) return;
                Element element = _document.GetElement(RevitIds.ToElementId(id));
                if (_hostGeometry.TryGetValue(id, out Item old))
                    owners.Add(old.Hit.ElementId);
                Element primary = ClashProfile.Primary(element);
                if (primary != null) owners.Add(RevitIds.IdOf(primary.Id));
            }

            foreach (long owner in owners)
            {
                if (budget?.Expired == true) return;
                if (_hostItems.TryGetValue(owner, out var oldItems))
                {
                    foreach (Item item in oldItems)
                    {
                        _grid.Remove(item);
                        _hostGeometry.Remove(item.GeometryId);
                        Count--;
                    }
                    _hostItems.Remove(owner);
                }

                Element current = _document.GetElement(RevitIds.ToElementId(owner));
                if (current == null) continue;
                string classification = _profile.Classify(current, null);
                if (classification == ClashProfile.Ignore) continue;
                AddItem(current, Transform.Identity, null, null, classification, null);
                foreach (Element insulation in InsulationsOf(current))
                    AddItem(insulation, Transform.Identity, null, null, classification, null);
            }
        }

        internal static IEnumerable<Element> InsulationsOf(Element element)
        {
            if (!(element is MEPCurve) && !IsPipeFitting(element) &&
                !IsCategory(element, BuiltInCategory.OST_PipeAccessory) &&
                !IsCategory(element, BuiltInCategory.OST_DuctFitting) &&
                !IsCategory(element, BuiltInCategory.OST_DuctAccessory)) yield break;
            foreach (ElementId id in InsulationLiningBase.GetInsulationIds(element.Document, element.Id))
            {
                Element insulation = element.Document.GetElement(id);
                if (insulation != null) yield return insulation;
            }
        }

        private IEnumerable<Item> Candidates(XYZ min, XYZ max) =>
            _grid.Search(min.X, min.Y, max.X, max.Y).Where(item => Overlaps(min, max, item.Hit.Min, item.Hit.Max));

        private static bool Overlaps(XYZ a, XYZ b, XYZ c, XYZ d) =>
            a.X <= d.X && c.X <= b.X && a.Y <= d.Y && c.Y <= b.Y && a.Z <= d.Z && c.Z <= b.Z;

        private static XYZ Min(XYZ a, XYZ b) => new XYZ(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Min(a.Z, b.Z));
        private static XYZ Max(XYZ a, XYZ b) => new XYZ(Math.Max(a.X, b.X), Math.Max(a.Y, b.Y), Math.Max(a.Z, b.Z));

        internal static void Bounds(XYZ min, XYZ max, Transform transform, out XYZ lower, out XYZ upper)
        {
            lower = upper = transform.OfPoint(min);
            foreach (double x in new[] { min.X, max.X })
                foreach (double y in new[] { min.Y, max.Y })
                    foreach (double z in new[] { min.Z, max.Z })
                    {
                        XYZ point = transform.OfPoint(new XYZ(x, y, z));
                        lower = Min(lower, point);
                        upper = Max(upper, point);
                    }
        }

        internal bool HasUniqueWallId(long id)
        {
            ElementId elementId = RevitIds.ToElementId(id);
            int count = IsCategory(_document.GetElement(elementId), BuiltInCategory.OST_Walls) ? 1 : 0;
            foreach (ClashProfile.LinkRule link in _links)
            {
                if (link.Document == null || !IsCategory(link.Document.GetElement(elementId), BuiltInCategory.OST_Walls)) continue;
                if (++count > 1) return false;
            }
            return count == 1;
        }

        internal List<Hit> CheckSegment(XYZ start, XYZ end, double radiusFeet, ISet<long> excludedHostIds = null,
            bool includeClearance = true, ISet<(long linkId, long elementId)> excludedLinkedIds = null, OperationBudget budget = null)
        {
            _checks.Start();
            try
            {
                double radius = Math.Max(0, radiusFeet) + (includeClearance ? FromMm(_profile.ClearanceMm) : 0);
                return SegmentHits(start, end, radius, excludedHostIds, false, excludedLinkedIds, budget)
                    .GroupBy(x => (x.Hit.LinkId, x.Hit.ElementId)).Select(group => group.First().Hit).ToList();
            }
            finally { _checks.Stop(); }
        }

        internal HashSet<string> LegacyHits(XYZ start, XYZ end, double radiusFeet, OperationBudget budget) =>
            new HashSet<string>(SegmentHits(start, end, radiusFeet, null, true, budget: budget).Select(x => x.LegacyLabel));

        private IEnumerable<Item> SegmentHits(XYZ start, XYZ end, double radiusFeet, ISet<long> excluded, bool legacy,
            ISet<(long linkId, long elementId)> excludedLinkedIds = null, OperationBudget budget = null)
        {
            if (start.DistanceTo(end) <= _document.Application.ShortCurveTolerance) yield break;
            var pad = new XYZ(radiusFeet, radiusFeet, radiusFeet);
            XYZ lower = Min(start, end) - pad, upper = Max(start, end) + pad;
            using (var options = new SolidCurveIntersectionOptions())
            {
                var checkedLabels = legacy ? new HashSet<string>(StringComparer.Ordinal) : null;
                var lines = ProbeLines(start, end, radiusFeet);
                try
                {
                    foreach (Item item in Candidates(lower, upper))
                    {
                        if (budget?.Expired == true) yield break;
                        if (item.Hit.LinkId.HasValue ? excludedLinkedIds?.Contains((item.Hit.LinkId.Value, item.Hit.ElementId)) == true :
                            excluded?.Contains(item.Hit.ElementId) == true) continue;
                        if (checkedLabels?.Contains(item.LegacyLabel) == true) continue;
                        if (!Intersects(item, lines, options, legacy, budget)) continue;
                        checkedLabels?.Add(item.LegacyLabel);
                        yield return item;
                    }
                }
                finally
                {
                    foreach (Line line in lines) line.Dispose();
                }
            }
        }

        private static List<Line> ProbeLines(XYZ start, XYZ end, double radius)
        {
            XYZ direction = (end - start).Normalize();
            XYZ u = (Math.Abs(direction.Z) < 0.9 ? XYZ.BasisZ : XYZ.BasisX).CrossProduct(direction).Normalize();
            XYZ v = direction.CrossProduct(u);
            var lines = new List<Line> { Line.CreateBound(start, end) };
            for (int i = 0; i < 8; i++)
            {
                XYZ shift = (u * Math.Cos(i * Math.PI / 4) + v * Math.Sin(i * Math.PI / 4)) * radius;
                lines.Add(Line.CreateBound(start + shift, end + shift));
            }
            return lines;
        }

        private bool Intersects(Item item, List<Line> lines, SolidCurveIntersectionOptions options, bool legacy, OperationBudget budget)
        {
            try
            {
                foreach (Solid solid in GeometryOf(item))
                    foreach (Line line in lines)
                    {
                        if (budget?.Expired == true) return false;
                        using (SolidCurveIntersection intersection = solid.IntersectWithCurve(line, options))
                            if (intersection.SegmentCount > 0) return true;
                    }
            }
            catch (Exception ex) when (!legacy && IsGeometryError(ex))
            {
                WarnGeometry(item.Hit, ex);
                return item.Hit.ClashClass == ClashProfile.AvoidConfirm;
            }
            return false;
        }

        private List<Solid> GeometryOf(Item item) => item.Solids ?? (item.Solids = GeometryOf(item.Element, item.ToHost));

        private List<Solid> GeometryOf(Element element, Transform transform)
        {
            var result = new List<Solid>();
            GeometryElement geometry = element.get_Geometry(new Options { DetailLevel = _detail });
            if (geometry != null) ClashOperations.Gather(geometry, result);
            return transform.IsIdentity ? result : result.Select(s => SolidUtils.CreateTransformed(s, transform)).ToList();
        }

        internal List<Hit> CheckElement(Element element, ISet<long> excludedHostIds = null,
            ISet<(long linkId, long elementId)> excludedLinkedIds = null, OperationBudget budget = null)
        {
            _checks.Start();
            try
            {
                var hits = new List<Hit>();
                BoundingBoxXYZ box = element.get_BoundingBox(null);
                if (box == null) return hits;
                Bounds(box.Min, box.Max, box.Transform, out XYZ min, out XYZ max);
                var sourceParts = new[] { element }.Concat(InsulationsOf(element)).ToList();
                foreach (Element insulation in sourceParts.Skip(1))
                {
                    BoundingBoxXYZ insulationBox = insulation.get_BoundingBox(null);
                    if (insulationBox == null) continue;
                    Bounds(insulationBox.Min, insulationBox.Max, insulationBox.Transform, out XYZ lo, out XYZ hi);
                    min = Min(min, lo);
                    max = Max(max, hi);
                }
                long own = RevitIds.IdOf(element.Id);
                var connected = ClashOperations.ConnectedThroughFitting(element);
                Reference hostFace = (element as FamilyInstance)?.HostFace;
                long host = RevitIds.IdOf((element as FamilyInstance)?.Host?.Id ?? ElementId.InvalidElementId);
                long faceLink = RevitIds.IdOf(hostFace?.ElementId ?? ElementId.InvalidElementId);
                long faceElement = RevitIds.IdOf(hostFace?.LinkedElementId ?? ElementId.InvalidElementId);
                List<Solid> solids = null;
                foreach (Item item in Candidates(min, max))
                {
                    if (budget?.Expired == true) break;
                    Hit hit = item.Hit;
                    if (hit.LinkId == null && (hit.ElementId == own || hit.ElementId == host ||
                        excludedHostIds?.Contains(hit.ElementId) == true || connected.Contains(hit.ElementId))) continue;
                    if (hit.LinkId.HasValue && ((hit.LinkId.Value == faceLink && hit.ElementId == faceElement) ||
                        excludedLinkedIds?.Contains((hit.LinkId.Value, hit.ElementId)) == true)) continue;
                    try
                    {
                        if (solids == null) solids = sourceParts.SelectMany(part => GeometryOf(part, Transform.Identity)).ToList();
                        double depth = IntersectionDepth(solids, GeometryOf(item), budget);
                        if (depth > _profile.ToleranceMm) hits.Add(WithDepth(hit, depth));
                    }
                    catch (Exception ex) when (IsGeometryError(ex))
                    {
                        WarnGeometry(hit, ex);
                        if (hit.ClashClass == ClashProfile.AvoidConfirm) hits.Add(WithDepth(hit, null));
                    }
                }
                return hits.GroupBy(hit => (hit.LinkId, hit.ElementId)).Select(group =>
                    group.OrderByDescending(hit => hit.DepthMm ?? double.MaxValue).First()).ToList();
            }
            finally { _checks.Stop(); }
        }

        private static Hit WithDepth(Hit hit, double? depth) => new Hit
        {
            ElementId = hit.ElementId, LinkId = hit.LinkId, LinkName = hit.LinkName, ClashClass = hit.ClashClass,
            DepthMm = depth, Min = hit.Min, Max = hit.Max,
        };

        // Smallest local box dimension of each disconnected intersection component, largest across components.
        // This is a geometric thickness estimate, not the insertion length along the pipe axis.
        private static double IntersectionDepth(List<Solid> source, List<Solid> obstacles, OperationBudget budget)
        {
            double maximum = 0;
            foreach (Solid a in source)
                foreach (Solid b in obstacles)
                {
                    if (budget?.Expired == true) return maximum;
                    using (Solid intersection = BooleanOperationsUtils.ExecuteBooleanOperation(a, b, BooleanOperationsType.Intersect))
                    {
                        if (intersection == null || intersection.Volume <= 1e-9) continue;
                        foreach (Solid part in SolidUtils.SplitVolumes(intersection))
                        {
                            BoundingBoxXYZ box = part.GetBoundingBox();
                            XYZ extent = box.Max - box.Min;
                            double thickness = ToMm(Math.Min(extent.X, Math.Min(extent.Y, extent.Z)));
                            maximum = Math.Max(maximum, thickness);
                        }
                    }
                }
            return maximum;
        }

        private static bool IsGeometryError(Exception exception) =>
            exception is Autodesk.Revit.Exceptions.ArgumentException ||
            exception is Autodesk.Revit.Exceptions.InvalidOperationException ||
            exception is ArgumentException || exception is InvalidOperationException;

        private void WarnGeometry(Hit item, Exception exception)
        {
            if (_geometryWarnings.Count >= 30) return;
            string message = $"Геометрия препятствия {item.ElementId}" +
                (item.LinkId.HasValue ? $" в связи {item.LinkId}" : "") + $": {exception.Message}";
            if (_geometryWarnings.Add(message)) Warnings.Add(message);
        }
    }
}
