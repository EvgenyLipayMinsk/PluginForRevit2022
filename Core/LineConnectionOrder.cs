using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.ExtensibleStorage;
using ARBM.CableJournalExporter.Models;

namespace PluginForRevit2022.Core
{
    internal static class LineConnectionOrder
    {
        private static readonly Guid SchemaId = new Guid("552a6388-e769-42d4-bba2-ef5b600defcf");
        private static readonly Guid AddressSchemaId = new Guid("9fb6e444-d6cd-4703-932d-4708f2c1f38e");

        internal sealed class Entry
        {
            public DataStorage Storage;
            public List<string> Order;
            public IDictionary<string, int> Addresses;
        }

        internal static Dictionary<string, Entry> Read(Document doc)
        {
            var result = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
            var schema = Schema.Lookup(SchemaId);
            if (schema == null) return result;
            var addressSchema = Schema.Lookup(AddressSchemaId);
            foreach (var storage in new FilteredElementCollector(doc).OfClass(typeof(DataStorage)).Cast<DataStorage>())
            {
                var entity = storage.GetEntity(schema);
                if (!entity.IsValid()) continue;
                string key = entity.Get<string>("LineKey");
                if (result.ContainsKey(key)) throw new InvalidOperationException("В модели несколько записей порядка для линии " + key + ".");
                var order = entity.Get<IList<string>>("Devices").ToList();
                var snapshot = addressSchema == null ? null : storage.GetEntity(addressSchema);
                var addresses = snapshot != null && snapshot.IsValid() ? snapshot.Get<IDictionary<string, int>>("Addresses") : null;
                result.Add(key, new Entry { Storage = storage, Order = order, Addresses = addresses });
            }
            return result;
        }

        internal static void Save(Document doc, string key, IReadOnlyList<string> order)
        {
            var entries = Read(doc);
            entries.TryGetValue(key, out Entry existing);
            if (order == null)
            {
                if (existing != null) doc.Delete(existing.Storage.Id);
                return;
            }
            var schema = Schema.Lookup(SchemaId);
            if (schema == null)
            {
                var builder = new SchemaBuilder(SchemaId);
                builder.SetSchemaName("AerBIMApsConnectionOrder");
                builder.SetReadAccessLevel(AccessLevel.Public);
                builder.SetWriteAccessLevel(AccessLevel.Public);
                builder.AddSimpleField("LineKey", typeof(string));
                builder.AddArrayField("Devices", typeof(string));
                schema = builder.Finish();
            }
            var entity = new Entity(schema);
            entity.Set("LineKey", key);
            entity.Set<IList<string>>("Devices", order.ToList());
            var storage = existing?.Storage ?? DataStorage.Create(doc);
            storage.SetEntity(entity);

            // Старая схема Revit неизменяема. Снимок адресов записывается рядом с порядком в том же DataStorage.
            var addressSchema = Schema.Lookup(AddressSchemaId);
            if (addressSchema == null)
            {
                var builder = new SchemaBuilder(AddressSchemaId);
                builder.SetSchemaName("AerBIMApsConnectionAddresses");
                builder.SetReadAccessLevel(AccessLevel.Public);
                builder.SetWriteAccessLevel(AccessLevel.Public);
                builder.AddMapField("Addresses", typeof(string), typeof(int));
                addressSchema = builder.Finish();
            }
            var snapshot = new Entity(addressSchema);
            snapshot.Set<IDictionary<string, int>>("Addresses", order.ToDictionary(id => id, id => Address(doc.GetElement(id) as FamilyInstance)));
            storage.SetEntity(snapshot);
        }

        internal sealed class Changes
        {
            public List<FamilyInstance> Retained;
            public readonly List<FamilyInstance> Added = new List<FamilyInstance>();
            public readonly List<(string UniqueId, int? Address)> Removed = new List<(string, int?)>();
            public readonly List<(FamilyInstance Device, int Previous, int Current)> Renamed = new List<(FamilyInstance, int, int)>();
            public bool NeedsReview => Added.Count != 0 || Removed.Count != 0 || Renamed.Count != 0;
            public List<string> Details => Added.Select(device => $"Добавлено · адрес {AddressLabel(device)} · ID {device.Id}")
                .Concat(Removed.Select(device => device.Address.HasValue ? $"Выбыло · прежний адрес {device.Address}" : $"Выбыло · UniqueId {device.UniqueId}"))
                .Concat(Renamed.Select(change => $"Изменён адрес · {change.Previous} → {change.Current} · ID {change.Device.Id}")).ToList();

            public string Hint
            {
                get
                {
                    if (!NeedsReview) return "";
                    var parts = new List<string>();
                    if (Added.Count > 0)
                        parts.Add($"Добавлено: {Added.Count} (адреса {string.Join(", ", Added.Take(12).Select(AddressLabel))}{(Added.Count > 12 ? ", …" : "")}).");
                    if (Removed.Count > 0)
                    {
                        var known = Removed.Where(item => item.Address.HasValue).Select(item => item.Address.Value).Take(12).ToList();
                        parts.Add($"Выбыло: {Removed.Count}" +
                            (known.Count == 0 ? "." : $" (прежние адреса {string.Join(", ", known)}{(Removed.Count > known.Count ? ", …" : "")})."));
                    }
                    if (Renamed.Count > 0)
                        parts.Add($"Адрес изменён у {Renamed.Count} устройств: {string.Join(", ", Renamed.Take(12).Select(item => $"{item.Previous} → {item.Current}"))}{(Renamed.Count > 12 ? ", …" : "")}.");
                    return "Состав или адреса шлейфа изменились. " + string.Join(" ", parts);
                }
            }
        }

        internal static Changes Compare(IReadOnlyList<FamilyInstance> devices, Entry entry)
        {
            var changes = new Changes { Retained = new List<FamilyInstance>() };
            var current = devices.ToDictionary(device => device.UniqueId);
            var seen = new HashSet<string>();
            foreach (string id in entry.Order)
            {
                int? previous = entry.Addresses != null && entry.Addresses.TryGetValue(id, out int oldAddress) ? (int?)oldAddress : null;
                if (!seen.Add(id) || !current.TryGetValue(id, out var device))
                {
                    changes.Removed.Add((id, previous));
                    continue;
                }

                changes.Retained.Add(device);
                if (previous.HasValue)
                {
                    int currentAddress = Address(device);
                    if (previous.Value != currentAddress)
                        changes.Renamed.Add((device, previous.Value, currentAddress));
                }
            }

            changes.Added.AddRange(devices.Where(device => !seen.Contains(device.UniqueId)).OrderBy(Address));
            return changes;
        }

        internal static string ApsKey(ApsLoopGroup loop) =>
            loop.Devices.Count == 0 ? null : DeviceLineOperations.KeyOf(loop.Devices[0].BaseInfo.Element);

        internal static IEnumerable<string> KeysWithComment(IEnumerable<string> keys, string comment)
        {
            foreach (string key in keys)
            {
                string[] parts = key.Split(new[] { '|' }, 5);
                if (parts.Length == 5 && string.Equals(parts[0], "aps", StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(parts[4], comment?.Trim(), StringComparison.OrdinalIgnoreCase))
                    yield return key;
            }
        }

        internal static Dictionary<string, List<FamilyInstance>> Members(Document doc, IEnumerable<string> keys)
        {
            var result = keys.Distinct(StringComparer.OrdinalIgnoreCase)
                .ToDictionary(key => key, key => new List<FamilyInstance>(), StringComparer.OrdinalIgnoreCase);
            if (result.Count == 0) return result;
            foreach (var device in DeviceLineOperations.AllDevices(doc).Where(device => device.SuperComponent == null))
            {
                string key = DeviceLineOperations.KeyOf(device, true);
                if (key != null && result.TryGetValue(key, out var members)) members.Add(device);
            }
            return result;
        }

        internal static IEnumerable<string> EmptyWarnings(IReadOnlyDictionary<string, Entry> orders,
            IReadOnlyDictionary<string, List<FamilyInstance>> members)
        {
            foreach (var pair in members)
            {
                if (pair.Value.Count != 0 || !orders.TryGetValue(pair.Key, out var saved)) continue;

                string[] parts = pair.Key.Split(new[] { '|' }, 5);
                var addresses = saved.Order.Where(id => saved.Addresses?.ContainsKey(id) == true)
                    .Select(id => saved.Addresses[id]).Take(12).ToList();
                string previous = addresses.Count == 0 ? "" : " Прежние адреса: " +
                    string.Join(", ", addresses) + (saved.Order.Count > addresses.Count ? ", …" : ".");
                yield return $"В сохранённом шлейфе «{parts[1]}.ARK.{parts[2]} / {parts[3]}» больше нет устройств.{previous}";
            }
        }

        internal static void RequireMembers(ApsLoopGroup loop, IReadOnlyList<FamilyInstance> members)
        {
            var accepted = new HashSet<string>(loop.Devices.Select(device => device.BaseInfo.Element.UniqueId));
            if (accepted.SetEquals(members.Select(device => device.UniqueId))) return;
            var omitted = members.Where(device => !accepted.Contains(device.UniqueId)).Select(device => RevitIds.IdOf(device.Id)).Take(12);
            throw new InvalidOperationException("Часть устройств линии не прошла проверку КЖ. ID: " + string.Join(", ", omitted) + ".");
        }

        internal static void Apply(ApsLoopGroup loop, IReadOnlyList<string> order)
        {
            var byId = loop.Devices.ToDictionary(device => device.BaseInfo.Element.UniqueId);
            var ordered = Ordered(loop.Devices.Select(device => (FamilyInstance)device.BaseInfo.Element), order);
            loop.Devices = ordered.Select(device => byId[device.UniqueId]).ToList();
            loop.UsesConnectionOrder = true;
        }

        internal static int Address(FamilyInstance device) =>
            ApsAddressBlock.TryRead(device, out ApsAddressBlock block, out _) ? block.Start : 0;

        internal static List<FamilyInstance> Ordered(IEnumerable<FamilyInstance> devices, IReadOnlyList<string> order, bool checkAddresses = true)
        {
            var byId = devices.ToDictionary(d => d.UniqueId);
            if (order.Count != byId.Count || order.Distinct().Count() != order.Count || order.Any(id => !byId.ContainsKey(id)))
                throw new InvalidOperationException("Состав линии изменился. Проверьте и подтвердите порядок подключения заново.");
            if (checkAddresses) ValidateAddresses(byId.Values);
            return order.Select(id => byId[id]).ToList();
        }

        internal static string AddressLabel(FamilyInstance device) =>
            ApsAddressBlock.TryRead(device, out ApsAddressBlock block, out _) ? block.Display :
                RevitText.FindParameter(device, DeviceMarkingOperations.ParamMark)?.AsString() ?? "";

        internal static bool HasUsableAddresses(IEnumerable<FamilyInstance> devices)
        {
            try { RequireNonOverlappingBlocks(devices); return true; }
            catch (Exception ex) when (ex is ArgumentException || ex is InvalidOperationException) { return false; }
        }

        private static void RequireNonOverlappingBlocks(IEnumerable<FamilyInstance> devices)
        {
            var blocks = new List<(FamilyInstance Device, ApsAddressBlock Block)>();
            foreach (FamilyInstance device in devices)
            {
                if (!ApsAddressBlock.TryRead(device, out ApsAddressBlock block, out string error))
                    throw new ArgumentException(error);
                blocks.Add((device, block));
            }
            var ordered = blocks.OrderBy(item => item.Block.Start).ToList();
            for (int i = 1; i < ordered.Count; i++)
            {
                var left = ordered[i - 1];
                var right = ordered[i];
                if (left.Block.End >= right.Block.Start)
                    throw new ArgumentException($"Пересечение адресов: {left.Block.Display} (ID {left.Device.Id}) и {right.Block.Display} (ID {right.Device.Id}).");
            }
        }

        internal static void ValidateAddresses(IEnumerable<FamilyInstance> devices) =>
            RequireNonOverlappingBlocks(devices);

        internal static List<string> Parse(string text, IEnumerable<FamilyInstance> devices)
        {
            RequireNonOverlappingBlocks(devices);
            var byStart = devices.ToDictionary(Address);
            var seen = new HashSet<int>();
            var result = new List<string>();
            foreach (string token in Regex.Split(text.Trim(), @"[\s,;→]+").Where(s => s.Length > 0))
            {
                int separator = token.IndexOf("...", StringComparison.Ordinal);
                string start = separator < 0 ? token : token.Substring(0, separator);
                if (!int.TryParse(start, NumberStyles.None, CultureInfo.InvariantCulture, out int address) ||
                    !byStart.TryGetValue(address, out FamilyInstance device) ||
                    (separator >= 0 && !ApsAddressBlock.TryRead(token, ApsAddressBlock.Count(device), out _, out _)))
                    throw new ArgumentException("В выбранном шлейфе нет адреса «" + token + "».");
                if (!seen.Add(address)) throw new ArgumentException("Адрес " + address + " указан несколько раз.");
                result.Add(device.UniqueId);
            }
            var missing = byStart.Keys.Except(seen).OrderBy(x => x).ToList();
            if (missing.Count > 0) throw new ArgumentException("Добавьте адреса: " + string.Join(", ", missing));
            return result;
        }

        internal static List<string> ParseIds(string text, IEnumerable<FamilyInstance> devices)
        {
            var byId = devices.ToDictionary(d => RevitIds.IdOf(d.Id));
            var seen = new HashSet<long>();
            var result = new List<string>();
            foreach (string token in Regex.Split(text.Trim(), @"[\s,;→]+").Where(s => s.Length > 0))
            {
                if (!long.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out long id) || !byId.TryGetValue(id, out var device))
                    throw new ArgumentException("В выбранном шлейфе нет устройства с ID «" + token + "».");
                if (!seen.Add(id)) throw new ArgumentException("ID " + id + " указан несколько раз.");
                result.Add(device.UniqueId);
            }
            var missing = byId.Keys.Except(seen).OrderBy(x => x).ToList();
            if (missing.Count > 0) throw new ArgumentException("Добавьте устройства с ID: " + string.Join(", ", missing));
            return result;
        }

        internal sealed class Suggestion
        {
            public List<FamilyInstance> Devices = new List<FamilyInstance>();
            public HashSet<string> Estimated = new HashSet<string>();
            public HashSet<string> Review = new HashSet<string>();
            public string Hint;
        }

        internal static Suggestion Suggest(Document doc, FamilyInstance controller, List<FamilyInstance> devices,
            string key, List<FamilyInstance> retained, bool estimateFromPlan, bool useRouteGrouping)
        {
            var suggestion = new Suggestion();
            if (devices.Count == 0)
            {
                suggestion.Hint = "В шлейфе нет устройств.";
                return suggestion;
            }

            if (!(controller?.Location is LocationPoint))
            {
                suggestion.Devices = retained ?? new List<FamilyInstance>();
                suggestion.Hint = "У прибора нет однозначной точки начала. Укажите недостающий порядок вручную.";
                return suggestion;
            }
            string comment = DeviceMarkingOperations.CommentOf(devices[0]);
            var routes = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_MechanicalEquipment)
                .WhereElementIsNotElementType().OfType<FamilyInstance>()
                .Where(c => c.Location is LocationCurve && c.Symbol.FamilyName != CableWalk.TransitionFamily &&
                    DeviceMarkingOperations.HasComment(c, comment) && (!useRouteGrouping || IsRoute(c, key))).ToList();
            var walk = CableWalk.Order(doc, routes, controller, devices, out var missed, out string problem, comment);
            if (!estimateFromPlan)
            {
                suggestion.Devices = walk ?? new List<FamilyInstance>();
                suggestion.Hint = problem != null ? "Обход трассы: " + problem + ". Укажите порядок вручную." :
                    missed.Count > 0 ? "Обход не нашёл адреса: " + string.Join(", ", missed.Select(Address)) + ". Добавьте их в нужные места." :
                    "Порядок предложен по трассе. Сверьте направление обхода и развилки.";
                return suggestion;
            }
            if (retained == null && walk != null && missed.Count == 0)
            {
                suggestion.Devices = walk;
                suggestion.Hint = "Порядок предложен по трассе. Сверьте направление обхода и развилки.";
                return suggestion;
            }

            suggestion.Devices = retained ?? walk ?? new List<FamilyInstance>();
            var known = new HashSet<string>(suggestion.Devices.Select(device => device.UniqueId));
            List<FamilyInstance> remaining = devices.Where(device => !known.Contains(device.UniqueId))
                .OrderBy(Address).ThenBy(device => RevitIds.IdOf(device.Id)).ToList();
            int retainedCount = suggestion.Devices.Count;
            if (remaining.Count == 0)
            {
                suggestion.Hint = "Сохранён относительный порядок оставшихся устройств. Проверьте соединения.";
                return suggestion;
            }

            string floorParameter = MarkingSettings.CurrentFloorParameter();
            PlanConnectionOrder.Point PointOf(FamilyInstance device, int index)
            {
                if (!(device.Location is LocationPoint location)) return null;
                XYZ point = location.Point;
                return new PlanConnectionOrder.Point
                {
                    Index = index, Level = CableWalk.LevelOf(device, floorParameter),
                    X = point.X, Y = point.Y, Z = point.Z,
                };
            }

            var start = suggestion.Devices.Select(device => PointOf(device, -1)).LastOrDefault(point => point != null)
                ?? PointOf(controller, -1);
            var points = remaining.Select(PointOf).ToList();
            PlanConnectionOrder.Point Shaft(CableWalk.ShaftPort port) => new PlanConnectionOrder.Point
            {
                Index = -1, Level = port.Level, X = port.Point.X, Y = port.Point.Y, Z = port.Point.Z,
            };
            var tunnelPlan = CableWalk.PlanTunnels(doc, Array.Empty<CableWalk.RouteSpan>(), comment);
            var transitions = tunnelPlan.Shafts.Select(pair => (Shaft(pair.Lower), Shaft(pair.Upper)));
            var estimated = PlanConnectionOrder.Build(start, points.Where(point => point != null), transitions, out var review);
            for (int i = 0; i < points.Count; i++)
            {
                if (points[i] != null) continue;
                estimated.Add(i);
                review.Add(i);
            }

            suggestion.Devices.AddRange(estimated.Select(i => remaining[i]));
            suggestion.Estimated.UnionWith(remaining.Select(device => device.UniqueId));
            suggestion.Review.UnionWith(review.Select(i => remaining[i].UniqueId));
            if (retained != null)
                suggestion.Hint = $"Сохранён относительный порядок {retainedCount} устройств. Новые адреса добавлены в конец по плану. Проверьте их место в шлейфе.";
            else if (retainedCount > 0)
                suggestion.Hint = $"По трассе найдено {retainedCount} из {devices.Count} устройств. Остальные добавлены в конец по плану. Проверьте их место в шлейфе.";
            else
                suggestion.Hint = (problem == null ? "" : "Обход трассы: " + problem + ". ") +
                    "Подставлен черновик по расположению устройств на плане. Проверьте фактический порядок подключения.";
            if (points.Any(point => point == null))
                suggestion.Hint += " Устройства без точки на плане добавлены в конец по адресам.";
            return suggestion;
        }

        internal static bool IsRoute(Element route, string key)
        {
            string[] parts = key.Split('|');
            string building = RevitText.FindParameter(route, DeviceMarkingOperations.ParamBuilding)?.AsString()?.Trim();
            return DeviceMarkingOperations.IsLineRoute(route, parts[2], parts[3]) &&
                (string.IsNullOrEmpty(building) || string.Equals(building, parts[1], StringComparison.OrdinalIgnoreCase));
        }

        internal static FamilyInstance Controller(Document doc, string key, string comment)
        {
            string[] parts = key.Split('|');
            if (!int.TryParse(parts[2], out int number)) return null;
            var parser = new ARBM.CableJournalExporter.Services.ApsElementParser();
            var matches = new FilteredElementCollector(doc).OfCategory(DeviceCategories.Controller)
                .WhereElementIsNotElementType().OfType<FamilyInstance>()
                .Where(d => d.SuperComponent == null && d.Location is LocationPoint && DeviceMarkingOperations.HasComment(d, comment))
                .Where(d =>
                {
                    var id = parser.ParseApsControllerId(d);
                    return id != null && id.DeviceNumber == number && string.Equals(id.BuildingNumber, parts[1], StringComparison.OrdinalIgnoreCase);
                }).Take(2).ToList();
            return matches.Count == 1 ? matches[0] : null;
        }
    }
}
