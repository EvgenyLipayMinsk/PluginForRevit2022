using System;
using System.Collections.Generic;
using System.Linq;
using System.Web.Script.Serialization;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.ExtensibleStorage;
using Autodesk.Revit.UI;
using PluginForRevit2022.Core.Clashes;
using PluginForRevit2022.Core.Piping;
using static PluginForRevit2022.Core.Piping.PipeGeometry;

namespace PluginForRevit2022.Core
{
    internal sealed class ClashExecutionOptions
    {
        public bool AvoidClashes = true;
        public bool Highlight = true;
        public bool AllowAllWalls;
        public HashSet<long> AllowedWallIds = new HashSet<long>();

        public bool WallAllowed(long wallId) => AllowAllWalls || AllowedWallIds.Contains(wallId);

        public bool WallAllowed(ObstacleIndex.Hit hit, ObstacleIndex index) =>
            AllowAllWalls || WallAllowed(hit.ElementId) && index.HasUniqueWallId(hit.ElementId);
    }

    internal static class ClashProfileDetection
    {
        private const int Red = 0xff0000;
        private const int Green = 0x008000;
        private static readonly Guid HighlightSchemaId = new Guid("9546956e-33a0-4790-a18f-e7e47898fc2d");

        public static Dictionary<string, object> Run(UIDocument uiDoc, string viewValue, bool highlight, bool clear,
            int maxElements = OperationBudget.DefaultMaxElements, double timeLimitSec = OperationBudget.DefaultTimeLimitSec)
        {
            Document doc = uiDoc.Document;
            View view = OpsCommon.ViewOrActive(doc, viewValue);
            if (clear)
            {
                return new Dictionary<string, object>
                {
                    ["view"] = view.Name,
                    ["profile"] = true,
                    ["cleared"] = Clear(doc, view),
                };
            }

            ClashOperations.ValidateMaxElements(maxElements);
            var budget = new OperationBudget(timeLimitSec);
            var selected = uiDoc.Selection.GetElementIds();
            var networkCategories = new ElementMulticategoryFilter(new List<BuiltInCategory>
            {
                BuiltInCategory.OST_PipeCurves, BuiltInCategory.OST_PipeFitting,
                BuiltInCategory.OST_PipeAccessory, BuiltInCategory.OST_Sprinklers,
            });
            var candidates = selected.Count != 0
                ? new FilteredElementCollector(doc, selected).WherePasses(networkCategories).WhereElementIsNotElementType()
                : new FilteredElementCollector(doc, view.Id).WherePasses(networkCategories).WhereElementIsNotElementType();
            string scope = selected.Count != 0 ? "selection" : "view";
            var sources = new List<Element>();
            int pending = candidates.GetElementCount();
            foreach (Element e in candidates)
            {
                if (budget.Expired) break;
                pending--;
                if (e?.Category != null && ClashProfile.IsFireNetworkElement(e)) sources.Add(e);
            }
            var requestSelection = selected.Count == 0 && pending == 0 ? ClashOperations.SelectionNeeded(sources.Count, maxElements, scope) : null;
            if (requestSelection != null) return requestSelection;
            var profile = ClashProfile.Read(doc);
            var bounds = Bounds(sources.TakeWhile(_ => !budget.Expired), FromMm(profile.ClearanceMm));
            var index = budget.Expired || bounds == null ? null : ObstacleIndex.Build(doc, profile, bounds, budget);
            var hits = new List<(long source, ObstacleIndex.Hit hit)>();
            int completed = 0;
            if (index != null)
            {
                // Сеть ПТ есть и среди проверяемых, и среди препятствий: пара A–B попадает в отчёт один раз.
                var pairs = new HashSet<(long, long)>();
                foreach (Element source in sources)
                {
                    if (budget.Expired) break;
                    long id = RevitIds.IdOf(source.Id);
                    foreach (ObstacleIndex.Hit hit in index.CheckElement(source, budget: budget))
                    {
                        if (!hit.LinkId.HasValue && !pairs.Add((Math.Min(id, hit.ElementId), Math.Max(id, hit.ElementId)))) continue;
                        hits.Add((id, hit));
                    }
                    if (!budget.Expired) completed++;
                }
            }

            bool timedOut = budget.Expired || pending != 0 || (index != null && completed < sources.Count);
            int highlighted = 0;
            if (!timedOut && highlight && hits.Count != 0)
            {
                using (ViewSession.Open(doc, view))
                using (var transaction = ModelTransaction.Start(doc, "AerBIM: подсветка коллизий"))
                {
                    transaction.SetFailuresPreprocessor(new WarningCollector(), silent: true);
                    highlighted = ApplyHighlights(doc, view, hits);
                    transaction.Commit();
                }
            }
            return new Dictionary<string, object>
            {
                ["view"] = view.Name,
                ["profile"] = true,
                ["selection"] = selected.Count != 0,
                ["scope"] = scope,
                ["checked"] = completed,
                ["timedOut"] = timedOut,
                ["unchecked"] = pending + sources.Count - completed,
                ["summary"] = timedOut ? "Проверка неполная. Истёк предел времени." : $"Коллизий найдено {hits.Count}.",
                ["sourcesIncomplete"] = pending != 0,
                ["toleranceMm"] = profile.ToleranceMm,
                ["clearanceMm"] = profile.ClearanceMm,
                ["clashes"] = hits.Select(x => Describe(x.source, x.hit)).ToList(),
                ["countsByClass"] = hits.GroupBy(x => x.hit.ClashClass).ToDictionary(g => g.Key, g => g.Count()),
                ["obstacleCount"] = index == null ? 0 : index.Count,
                ["indexBuildMs"] = index == null ? 0 : index.BuildMs,
                ["clashCheckMs"] = index == null ? 0 : index.CheckMs,
                ["warnings"] = index?.Warnings.ToList() ?? new List<string>(),
                ["highlighted"] = highlighted,
            };
        }

        internal static Dictionary<string, object> Describe(long sourceId, ObstacleIndex.Hit hit)
        {
            var data = new Dictionary<string, object>(hit.ToResult());
            data["sourceElementId"] = sourceId;
            return data;
        }

        internal static Outline Bounds(IEnumerable<Element> sources, double padding)
        {
            XYZ min = null, max = null;
            foreach (Element element in sources)
            {
                BoundingBoxXYZ box = element?.get_BoundingBox(null);
                if (box == null) continue;
                for (int i = 0; i < 8; ++i)
                {
                    XYZ corner = box.Transform.OfPoint(new XYZ(
                        (i & 1) == 0 ? box.Min.X : box.Max.X,
                        (i & 2) == 0 ? box.Min.Y : box.Max.Y,
                        (i & 4) == 0 ? box.Min.Z : box.Max.Z));
                    min = min == null ? corner : new XYZ(Math.Min(min.X, corner.X), Math.Min(min.Y, corner.Y), Math.Min(min.Z, corner.Z));
                    max = max == null ? corner : new XYZ(Math.Max(max.X, corner.X), Math.Max(max.Y, corner.Y), Math.Max(max.Z, corner.Z));
                }
            }
            if (min == null) return null;
            double offset = Math.Max(padding, 1e-6);
            XYZ margin = new XYZ(offset, offset, offset);
            return new Outline(min - margin, max + margin);
        }

        internal static void AddHosts(Document doc, IEnumerable<long> ownerIds, ISet<long> hostIds,
            ISet<(long linkId, long elementId)> linkedIds)
        {
            foreach (long id in ownerIds)
            {
                if (!(doc.GetElement(RevitIds.ToElementId(id)) is FamilyInstance element)) continue;
                if (element.Host != null) hostIds.Add(RevitIds.IdOf(element.Host.Id));
                Reference face = element.HostFace;
                if (face != null && face.LinkedElementId != ElementId.InvalidElementId)
                    linkedIds.Add((RevitIds.IdOf(face.ElementId), RevitIds.IdOf(face.LinkedElementId)));
            }
        }

        // Вызывается внутри транзакции. В хранилище записываются только те свойства, которые меняет подсветка.
        internal static int ApplyHighlights(Document doc, View view, IEnumerable<(long source, ObstacleIndex.Hit hit)> clashes)
        {
            if (!view.AreGraphicsOverridesAllowed())
                throw new InvalidOperationException($"На виде «{view.Name}» нельзя переопределять графику элементов.");

            var colors = new Dictionary<long, int>();
            foreach (var item in clashes)
            {
                int color = item.hit.ClashClass == "prefer" ? Green : Red;
                AddColor(colors, item.source, color);
                if (!item.hit.LinkId.HasValue) AddColor(colors, item.hit.ElementId, color);
            }

            Schema schema = HighlightSchema();
            var records = ReadHighlights(view, schema);
            int count = 0;
            foreach (var entry in colors)
            {
                Element element = doc.GetElement(RevitIds.ToElementId(entry.Key));
                if (element == null) continue;
                using (OverrideGraphicSettings settings = view.GetElementOverrides(element.Id))
                {
                    int projection = Pack(settings.ProjectionLineColor);
                    int cut = Pack(settings.CutLineColor);
                    if (records.TryGetValue(element.UniqueId, out HighlightRecord previous))
                    {
                        if (projection == previous.Applied) projection = previous.Projection;
                        if (cut == previous.Applied) cut = previous.Cut;
                    }
                    Color color = Unpack(entry.Value);
                    settings.SetProjectionLineColor(color);
                    settings.SetCutLineColor(color);
                    view.SetElementOverrides(element.Id, settings);
                    records[element.UniqueId] = new HighlightRecord { Projection = projection, Cut = cut, Applied = entry.Value };
                    ++count;
                }
            }
            if (count > 0) WriteHighlights(view, schema, records);
            return count;
        }

        /// <summary>
        /// Вызывается внутри транзакции. Снимает подсветку AerBIM только с указанных элементов (исправленное соединение),
        /// остальные подсвеченные места остаются.
        /// </summary>
        internal static int ClearElements(Document doc, View view, IEnumerable<long> ids)
        {
            Schema schema = Schema.Lookup(HighlightSchemaId);
            if (schema == null || !view.AreGraphicsOverridesAllowed()) return 0;
            var records = ReadHighlights(view, schema);
            int count = 0;
            foreach (long id in ids.Distinct())
            {
                Element element = doc.GetElement(RevitIds.ToElementId(id));
                if (element == null || !records.TryGetValue(element.UniqueId, out HighlightRecord previous)) continue;
                using (OverrideGraphicSettings settings = view.GetElementOverrides(element.Id))
                {
                    if (Pack(settings.ProjectionLineColor) == previous.Applied) settings.SetProjectionLineColor(Unpack(previous.Projection));
                    if (Pack(settings.CutLineColor) == previous.Applied) settings.SetCutLineColor(Unpack(previous.Cut));
                    view.SetElementOverrides(element.Id, settings);
                }
                records.Remove(element.UniqueId);
                ++count;
            }
            if (count == 0) return 0;
            if (records.Count == 0) view.DeleteEntity(schema);
            else WriteHighlights(view, schema, records);
            return count;
        }

        private static int Clear(Document doc, View view)
        {
            Schema schema = Schema.Lookup(HighlightSchemaId);
            if (schema == null) return 0;
            var records = ReadHighlights(view, schema);
            if (records.Count == 0) return 0;
            if (!view.AreGraphicsOverridesAllowed())
                throw new InvalidOperationException($"На виде «{view.Name}» нельзя переопределять графику элементов.");

            int count = 0;
            using (ViewSession.Open(doc, view))
            using (var transaction = ModelTransaction.Start(doc, "AerBIM: снять подсветку коллизий"))
            {
                transaction.SetFailuresPreprocessor(new WarningCollector(), silent: true);
                foreach (var entry in records)
                {
                    Element element = doc.GetElement(entry.Key);
                    if (element == null) continue;
                    using (OverrideGraphicSettings settings = view.GetElementOverrides(element.Id))
                    {
                        HighlightRecord previous = entry.Value;
                        bool projection = Pack(settings.ProjectionLineColor) == previous.Applied;
                        bool cut = Pack(settings.CutLineColor) == previous.Applied;
                        if (!projection && !cut) continue;
                        if (projection) settings.SetProjectionLineColor(Unpack(previous.Projection));
                        if (cut) settings.SetCutLineColor(Unpack(previous.Cut));
                        view.SetElementOverrides(element.Id, settings);
                        ++count;
                    }
                }
                view.DeleteEntity(schema);
                transaction.Commit();
            }
            return count;
        }

        private static void AddColor(Dictionary<long, int> colors, long id, int color)
        {
            if (!colors.TryGetValue(id, out int current) || current != Red) colors[id] = color;
        }

        private static int Pack(Color color) => color == null || !color.IsValid
            ? -1 : (color.Red << 16) | (color.Green << 8) | color.Blue;

        private static Color Unpack(int rgb) => rgb < 0 ? Color.InvalidColorValue
            : new Color((byte)((rgb >> 16) & 0xff), (byte)((rgb >> 8) & 0xff), (byte)(rgb & 0xff));

        private sealed class HighlightRecord
        {
            public int Projection { get; set; }
            public int Cut { get; set; }
            public int Applied { get; set; }
        }

        private static Schema HighlightSchema()
        {
            Schema schema = Schema.Lookup(HighlightSchemaId);
            if (schema != null) return schema;
            var builder = new SchemaBuilder(HighlightSchemaId);
            builder.SetSchemaName("AerBimClashViewHighlights");
            builder.SetReadAccessLevel(AccessLevel.Public);
            builder.SetWriteAccessLevel(AccessLevel.Public);
            builder.AddSimpleField("ElementLineColors", typeof(string));
            return builder.Finish();
        }

        private static Dictionary<string, HighlightRecord> ReadHighlights(View view, Schema schema)
        {
            Entity entity = view.GetEntity(schema);
            if (!entity.IsValid()) return new Dictionary<string, HighlightRecord>();
            string data = entity.Get<string>("ElementLineColors");
            return new JavaScriptSerializer().Deserialize<Dictionary<string, HighlightRecord>>(data)
                ?? new Dictionary<string, HighlightRecord>();
        }

        private static void WriteHighlights(View view, Schema schema, Dictionary<string, HighlightRecord> records)
        {
            var entity = new Entity(schema);
            entity.Set("ElementLineColors", new JavaScriptSerializer().Serialize(records));
            view.SetEntity(entity);
        }
    }
}
