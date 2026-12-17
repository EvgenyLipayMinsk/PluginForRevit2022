using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using PluginForRevit2022.Core.Clashes;
using static PluginForRevit2022.Core.Piping.PipeGeometry;

namespace PluginForRevit2022.Core
{
    internal sealed class ClashRequest
    {
        public List<string> CategoriesA { get; set; } = new List<string>();
        public List<string> CategoriesB { get; set; } = new List<string>();
        public string View { get; set; }
        public bool IncludeLinks { get; set; } = true;
        public List<string> Links { get; set; } = new List<string>();
        public double MinVolumeCm3 { get; set; } = 50;
        public int Limit { get; set; } = 300;
        public ICollection<ElementId> Selection { get; set; }
        public int MaxElements { get; set; } = OperationBudget.DefaultMaxElements;
        public double TimeLimitSec { get; set; } = OperationBudget.DefaultTimeLimitSec;
    }

    /// <summary>
    /// Коллизии по твёрдой геометрии: элементы плагина в проекте (группа A) против конструкций и сетей
    /// в проекте и связях (группа B). Только чтение.
    /// </summary>
    internal static class ClashOperations
    {
        /// <summary>Семейства трасс кабельного журнала: условные линии, в проверке коллизий не участвуют.</summary>
        private static readonly string[] RouteFamilies = { "ARBM_Кабель", "ARBM_Межэтажный переход" };

        /// <summary>Категории плагина: лотки и короба с фитингами, оборудование слаботочных систем.</summary>
        public static readonly string[] PluginCategories =
        {
            "OST_CableTray", "OST_CableTrayFitting", "OST_Conduit", "OST_ConduitFitting",
            "OST_FireAlarmDevices", "OST_DataDevices", "OST_NurseCallDevices", "OST_CommunicationDevices", "OST_SecurityDevices",
            "OST_ElectricalEquipment", "OST_ElectricalFixtures", "OST_LightingDevices", "OST_TelephoneDevices",
        };

        /// <summary>С чем проверять по умолчанию: несущие и ограждающие конструкции и чужие сети.</summary>
        public static readonly string[] DefaultObstacles =
        {
            "OST_StructuralFraming", "OST_StructuralColumns", "OST_Columns", "OST_Walls", "OST_Floors",
            "OST_DuctCurves", "OST_DuctFitting", "OST_PipeCurves", "OST_PipeFitting",
        };

        private sealed class Item
        {
            public Element Element;
            public RevitLinkInstance Link;
            public Transform Transform;
            public XYZ Min, Max;
            public List<Solid> Solids;
            public int Order;
            public string Key => (Link == null ? "host" : RevitIds.IdOf(Link.Id).ToString()) + ":" + RevitIds.IdOf(Element.Id);
        }

        public static Dictionary<string, object> Find(Document doc, ClashRequest request)
        {
            List<string> namesA = request.CategoriesA != null && request.CategoriesA.Count > 0 ? request.CategoriesA : PluginCategories.ToList();
            List<string> namesB = request.CategoriesB != null && request.CategoriesB.Count > 0 ? request.CategoriesB : DefaultObstacles.ToList();
            double minVolume = request.MinVolumeCm3 / 28316.846592; // см³ → фут³

            ValidateMaxElements(request.MaxElements);
            var budget = new OperationBudget(request.TimeLimitSec);
            bool byView = !string.IsNullOrWhiteSpace(request.View);
            var selection = byView ? null : request.Selection;
            bool bySelection = selection?.Count > 0;
            string scope = bySelection ? "selection" : byView ? "view" : "project";

            var sourceIds = Elements(doc, namesA, request.View, selection, null)?.ToElementIds() ?? Array.Empty<ElementId>();
            var requestSelection = bySelection ? null : SelectionNeeded(sourceIds.Count, request.MaxElements, scope);
            if (requestSelection != null) return requestSelection;
            var groupA = new List<Item>();
            int remainingA = sourceIds.Count;
            foreach (ElementId id in sourceIds)
            {
                if (budget.Expired) break;
                remainingA--;
                Item item = MakeItem(doc.GetElement(id), null, Transform.Identity);
                if (item != null) groupA.Add(item);
            }

            var groupB = new List<Item>();
            var warnings = new List<string>();
            if (groupA.Count > 0 && !budget.Expired)
            {
                const double pad = 1e-8;
                var margin = new XYZ(pad, pad, pad);
                var scopeBounds = new Outline(
                    new XYZ(groupA.Min(x => x.Min.X), groupA.Min(x => x.Min.Y), groupA.Min(x => x.Min.Z)) - margin,
                    new XYZ(groupA.Max(x => x.Max.X), groupA.Max(x => x.Max.Y), groupA.Max(x => x.Max.Z)) + margin);
                CollectObstacles(doc, null, Transform.Identity, namesB, scopeBounds, groupB, budget);
                if (request.IncludeLinks && !budget.Expired)
                {
                    List<RevitLinkInstance> links = request.Links != null && request.Links.Count > 0
                        ? LinkScope.ResolveLinks(doc, request.Links, warnings) : LinkScope.LoadedLinks(doc);
                    foreach (RevitLinkInstance link in links)
                    {
                        if (budget.Expired) break;
                        CollectObstacles(link.GetLinkDocument(), link, link.GetTotalTransform(), namesB, scopeBounds, groupB, budget);
                    }
                }
            }

            var index = new SpatialGrid<Item>();
            foreach (Item b in groupB)
            {
                if (budget.Expired) break;
                index.Add(b, b.Min.X, b.Min.Y, b.Max.X, b.Max.Y);
            }
            var pairs = new List<Dictionary<string, object>>();
            var seen = new HashSet<string>();
            int skipped = 0, completed = 0;
            foreach (Item a in groupA)
            {
                if (budget.Expired) break;
                HashSet<string> connected = Connected(a.Element);
                long hostOfA = a.Element is FamilyInstance fi && fi.Host != null ? RevitIds.IdOf(fi.Host.Id) : -1;
                var neighbors = index.Search(a.Min.X, a.Min.Y, a.Max.X, a.Max.Y)
                    .TakeWhile(_ => !budget.Expired).OrderBy(b => b.Min.X).ThenBy(b => b.Order);
                foreach (Item b in neighbors)
                {
                    if (budget.Expired) break;
                    if (!Overlap(a, b) || a.Key == b.Key || connected.Contains(b.Key)) continue;
                    if (b.Link == null && RevitIds.IdOf(b.Element.Id) == hostOfA) continue; // основа семейства
                    string pair = string.CompareOrdinal(a.Key, b.Key) < 0 ? a.Key + "|" + b.Key : b.Key + "|" + a.Key;
                    if (seen.Contains(pair)) continue;

                    double volume = 0;
                    XYZ at = null;
                    try
                    {
                        foreach (Solid sa in SolidsOf(a))
                        {
                            if (budget.Expired) break;
                            foreach (Solid sb in SolidsOf(b))
                            {
                                if (budget.Expired) break;
                                using (Solid common = BooleanOperationsUtils.ExecuteBooleanOperation(sa, sb, BooleanOperationsType.Intersect))
                                {
                                    if (common == null || common.Volume <= 1e-9) continue;
                                    volume += common.Volume;
                                    at = at ?? common.ComputeCentroid();
                                }
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        skipped++;
                        if (skipped <= 8)
                            warnings.Add($"Не удалось проверить пересечение элементов {a.Key} и {b.Key}: {ex.Message}");
                        else if (skipped == 9)
                            warnings.Add("Остальные ошибки пересечений отражены только в счётчике skipped.");
                        continue;
                    }
                    if (budget.Expired) break;
                    if (volume < minVolume) continue;
                    seen.Add(pair);
                    pairs.Add(new Dictionary<string, object>
                    {
                        ["a"] = RevitIds.IdOf(a.Element.Id),
                        ["aName"] = $"{a.Element.Category?.Name}: {a.Element.Name}",
                        ["b"] = RevitIds.IdOf(b.Element.Id),
                        ["bName"] = $"{b.Element.Category?.Name}: {b.Element.Name}",
                        ["bLink"] = b.Link?.Name,
                        ["volumeCm3"] = Math.Round(volume * 28316.846592, 1, System.MidpointRounding.ToEven),
                        ["at"] = OpsCommon.Point(at),
                    });
                    if (pairs.Count >= request.Limit) break;
                }
                if (budget.Expired) break;
                completed++;
                if (pairs.Count >= request.Limit) break;
            }

            return new Dictionary<string, object>
            {
                ["checkedA"] = groupA.Count,
                ["scope"] = scope,
                ["timedOut"] = budget.Expired,
                ["summary"] = budget.Expired ? "Проверка неполная. Истёк предел времени." : $"Коллизий найдено {pairs.Count}.",
                ["unchecked"] = remainingA + groupA.Count - completed,
                ["checkedB"] = groupB.Count,
                ["byCategoryA"] = groupA.GroupBy(x => x.Element.Category.Name).ToDictionary(g => g.Key, g => g.Count()),
                ["clashes"] = pairs.Count,
                ["byPair"] = pairs.GroupBy(p => ((string)p["aName"]).Split(':')[0] + " × " + ((string)p["bName"]).Split(':')[0])
                    .ToDictionary(g => g.Key, g => g.Count()),
                ["pairs"] = pairs,
                ["skipped"] = skipped,
                ["truncated"] = pairs.Count >= request.Limit,
                ["warnings"] = warnings,
                ["note"] = "Группа A — элементы проекта, группа B — проект и связи. Пересечение считается по твёрдой геометрии; меньше minVolumeCm3 не учитывается. " +
                           "Соседние участки одной трассы (соединённые напрямую) и основа семейства не считаются коллизией. Показать: show_elements.",
            };
        }

        internal static void ValidateMaxElements(int maxElements)
        {
            if (maxElements < 1)
                throw new ArgumentOutOfRangeException(nameof(maxElements), "Допустимое число элементов должно быть не меньше одного.");
        }

        internal static Dictionary<string, object> SelectionNeeded(int count, int maxElements, string scope) =>
            count <= maxElements ? null : new Dictionary<string, object>
            {
                ["needsSelection"] = true, ["totalElements"] = count, ["maxElements"] = maxElements, ["scope"] = scope,
                ["message"] = $"В области проверки {count} элементов. Выделите участок или явно увеличьте maxElements.",
            };

        private static FilteredElementCollector Elements(Document doc, List<string> names, string view,
            ICollection<ElementId> ids, Outline bounds)
        {
            List<ElementId> categories = SharedParameterOperations.ResolveCategories(doc, names).Select(c => c.Id).ToList();
            if (categories.Count == 0) return null;
            FilteredElementCollector collector = ids?.Count > 0
                ? new FilteredElementCollector(doc, ids)
                : string.IsNullOrWhiteSpace(view) ? new FilteredElementCollector(doc)
                : new FilteredElementCollector(doc, OpsCommon.ViewOrActive(doc, view).Id);
            if (bounds != null) collector.WherePasses(new BoundingBoxIntersectsFilter(bounds));
            return collector.WherePasses(new ElementMulticategoryFilter(categories)).WhereElementIsNotElementType();
        }

        private static void CollectObstacles(Document doc, RevitLinkInstance link, Transform toHost, List<string> names,
            Outline bounds, List<Item> result, OperationBudget budget)
        {
            if (doc == null) return;
            ObstacleIndex.Bounds(bounds.MinimumPoint, bounds.MaximumPoint, toHost.Inverse, out XYZ min, out XYZ max);
            var collector = Elements(doc, names, null, null, new Outline(min, max));
            if (collector == null) return;
            foreach (Element element in collector)
            {
                if (budget.Expired) break;
                Item item = MakeItem(element, link, toHost);
                if (item == null) continue;
                item.Order = result.Count;
                result.Add(item);
            }
        }

        private static Item MakeItem(Element element, RevitLinkInstance link, Transform toHost)
        {
            if (element == null || IsRouteFamily(element)) return null;
            BoundingBoxXYZ box = element.get_BoundingBox(null);
            if (box == null) return null;
            ObstacleIndex.Bounds(box.Min, box.Max, toHost.Multiply(box.Transform), out XYZ min, out XYZ max);
            return new Item { Element = element, Link = link, Transform = toHost, Min = min, Max = max };
        }

        internal static bool IsRouteFamily(Element element)
        {
            string family = (element as FamilyInstance)?.Symbol?.FamilyName ?? "";
            return RouteFamilies.Any(prefix => family.StartsWith(prefix, StringComparison.CurrentCultureIgnoreCase));
        }

        private static bool Overlap(Item a, Item b) =>
            a.Min.X <= b.Max.X && b.Min.X <= a.Max.X && a.Min.Y <= b.Max.Y && b.Min.Y <= a.Max.Y && a.Min.Z <= b.Max.Z && b.Min.Z <= a.Max.Z;

        internal static HashSet<long> ConnectedThroughFitting(Element element)
        {
            var result = new HashSet<long>();
            long id = RevitIds.IdOf(element.Id);
            foreach (var connection in PhysicalRefs(ManagerOf(element)))
            {
                Element neighbor = connection.Remote.Owner;
                result.Add(RevitIds.IdOf(neighbor.Id));
                if (!IsPipeFitting(neighbor) && !IsCategory(neighbor, BuiltInCategory.OST_DuctFitting)) continue;
                foreach (var next in PhysicalRefs(ManagerOf(neighbor)))
                    result.Add(RevitIds.IdOf(next.Remote.Owner.Id));
            }
            result.Remove(id);
            return result;
        }

        private static List<Solid> SolidsOf(Item item)
        {
            if (item.Solids != null) return item.Solids;
            var result = new List<Solid>();
            GeometryElement geometry = item.Element.get_Geometry(new Options { DetailLevel = ViewDetailLevel.Fine });
            if (geometry != null) Gather(geometry, result);
            bool identity = item.Transform.IsIdentity;
            item.Solids = identity ? result : result.Select(s => SolidUtils.CreateTransformed(s, item.Transform)).ToList();
            return item.Solids;
        }

        internal static void Gather(GeometryElement geometry, List<Solid> result)
        {
            foreach (GeometryObject obj in geometry)
            {
                if (obj is Solid solid && solid.Volume > 1e-9) result.Add(solid);
                else if (obj is GeometryInstance instance) Gather(instance.GetInstanceGeometry(), result);
            }
        }

        /// <summary>Элементы, соединённые с этим через соединители (участки трассы и фитинги).</summary>
        internal static HashSet<string> Connected(Element element)
        {
            var result = new HashSet<string>();
            ConnectorManager manager = (element as MEPCurve)?.ConnectorManager ?? (element as FamilyInstance)?.MEPModel?.ConnectorManager;
            if (manager == null) return result;
            foreach (Connector c in manager.Connectors)
            {
                foreach (Connector r in c.AllRefs)
                {
                    if (r.Owner != null && r.Owner.Id != element.Id) result.Add("host:" + RevitIds.IdOf(r.Owner.Id));
                }
            }
            return result;
        }
    }
}
