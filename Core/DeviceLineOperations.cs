using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.ExtensibleStorage;

namespace PluginForRevit2022.Core
{
    /// <summary>Размеченная линия проекта. Публичный класс: на него привязана таблица окна выбора.</summary>
    public sealed class LineInfo
    {
        public string Key { get; set; }
        public string System { get; set; }
        public string Building { get; set; }
        public string Controller { get; set; }
        public string Line { get; set; }
        public int Devices { get; set; }
        public long AddressCount { get; set; }
        /// <summary>«Комментарии» линии, заданные при маркировке.</summary>
        public string Comment { get; set; }
        public bool ByConnection { get; set; }
        public string MarkingType => ByConnection ? "По подключению" : "По адресам";
        public string Occupied => $"{AddressCount} из {DeviceMarkingOperations.LineCapacity}";
        /// <summary>Номера прибора и линии числом — для сортировки (1, 3, 10, а не 1, 10, 3).</summary>
        public int ControllerOrder => NumberOrder(Controller);
        public int LineOrder => NumberOrder(Line);
        internal static int NumberOrder(string value) => int.TryParse((value ?? "").Trim(), out int n) ? n : int.MaxValue;
        /// <summary>Диапазон номеров «1–24».</summary>
        public string Numbers { get; set; }
        /// <summary>Пропуски и повторы номеров, «нет», если номера идут подряд.</summary>
        public string Problems { get; set; }
        /// <summary>Этажи устройств (параметр этажа системы).</summary>
        public string Floors { get; set; }
        /// <summary>Линия переполнена или в номерах есть пропуски/повторы.</summary>
        public bool HasIssues { get; set; }
        public string Title => $"{System}: " + (string.IsNullOrEmpty(Building) ? "" : $"корпус {Building}, ") + $"прибор {Controller}, линия {Line} — {Devices} устр.";
    }

    /// <summary>Правка уже размеченных линий: список линий, вставка устройства и удаление со сдвигом номеров.</summary>
    internal static class DeviceLineOperations
    {
        private const string Building = DeviceMarkingOperations.ParamBuilding;
        private const string Controller = DeviceMarkingOperations.ParamController;
        private const string Bco = DeviceMarkingOperations.ParamBco;
        private const string LineNumber = DeviceMarkingOperations.ParamLine;
        private const string Address = DeviceMarkingOperations.ParamAddress;
        private const string Mark = DeviceMarkingOperations.ParamMark;

        private sealed class LineMember
        {
            public FamilyInstance Device;
            public int Number;
            public int Width = 1;
            public ApsAddressBlock Block => new ApsAddressBlock(Number, Width);
        }

        // ===================== Линии проекта =====================

        /// <param name="withUncommented">Показать и устройства АПС без «Комментарии» (только для просмотра и удаления в «Диспетчере линий»).</param>
        public static List<LineInfo> ListLines(Document doc, bool withUncommented = false)
        {
            var groups = new Dictionary<string, List<FamilyInstance>>();
            foreach (FamilyInstance device in AllDevices(doc))
            {
                string key = KeyOf(device, withUncommented);
                if (key == null) continue;
                if (key.StartsWith("aps|", StringComparison.Ordinal) ? device.SuperComponent != null : !int.TryParse(Read(device, Mark), out _))
                    continue;
                if (!groups.TryGetValue(key, out List<FamilyInstance> list)) groups[key] = list = new List<FamilyInstance>();
                list.Add(device);
            }

            var connectionOrders = LineConnectionOrder.Read(doc);
            var titles = new Dictionary<string, string> { ["aps"] = "АПС", ["security"] = "СОТС", ["souye"] = "СОУЭ" };
            return groups.Select(g =>
            {
                FamilyInstance first = g.Value[0];
                bool aps = g.Key.StartsWith("aps|", StringComparison.Ordinal);
                int invalid = 0;
                var blocks = new List<ApsAddressBlock>();
                foreach (var device in g.Value)
                {
                    if (TryReadBlock(device, aps, out ApsAddressBlock block) && block.Start > 0) blocks.Add(block);
                    else invalid++;
                }
                var totals = ApsAddressBlock.Summarize(blocks);
                long min = blocks.Count == 0 ? 0 : blocks.Min(block => block.Start), max = totals.Last;
                bool byConnection = connectionOrders.ContainsKey(g.Key);
                var problems = new List<string>();
                if (invalid > 0) problems.Add($"некорректных адресных блоков: {invalid}");
                if (totals.Missing > 0 && !byConnection) problems.Add($"пропусков: {totals.Missing}");
                if (totals.Repeated > 0) problems.Add($"пересечений адресов: {totals.Repeated}");
                if (totals.Used > DeviceMarkingOperations.LineCapacity || aps && totals.Last > DeviceMarkingOperations.LineCapacity)
                    problems.Add($"больше ёмкости {DeviceMarkingOperations.LineCapacity}");
                string floorParam = MarkingSettings.CurrentFloorParameter();
                List<string> floors = g.Value.Select(d => Read(d, floorParam)).Where(f => !string.IsNullOrEmpty(f)).Distinct()
                    .OrderBy(f => int.TryParse(f, out int n) ? n : int.MaxValue).ThenBy(f => f).ToList();
                string[] address = (Read(first, Address) ?? "").Split('.');
                bool explicitLine = g.Key.StartsWith("aps|", StringComparison.Ordinal) || g.Key.StartsWith("souye|", StringComparison.Ordinal);
                return new LineInfo
                {
                    Key = g.Key,
                    ByConnection = byConnection,
                    System = titles[SystemOf(first)],
                    Building = Read(first, Building),
                    // СОТС: «прибор.шлейф»; СОУЭ: только номер шлейфа.
                    Controller = explicitLine ? Read(first, Controller) : (address.Length > 1 ? address[0] : ""),
                    Line = explicitLine ? Read(first, LineNumber) : (address.Length > 1 ? address[1] : address[0]),
                    Devices = g.Value.Count,
                    AddressCount = totals.Used,
                    Comment = DeviceMarkingOperations.CommentOf(first),
                    Numbers = blocks.Count == 0 ? "—" : min == max ? min.ToString() : aps ? $"{min}..{max}" : $"{min}–{max}",
                    Problems = problems.Count == 0 ? "нет" : string.Join(", ", problems),
                    Floors = floors.Count == 0 ? "—" : string.Join(", ", floors),
                    HasIssues = problems.Count > 0,
                };
            }).OrderBy(l => l.System).ThenBy(l => l.Building)
              .ThenBy(l => l.ControllerOrder).ThenBy(l => l.Controller).ThenBy(l => l.LineOrder).ThenBy(l => l.Line).ToList();
        }

        public static Dictionary<string, object> ListLinesResult(Document doc) => new Dictionary<string, object>
        {
            ["lines"] = ListLines(doc).Select(l => new Dictionary<string, object>
            {
                ["line"] = l.Key, ["system"] = l.System, ["building"] = l.Building, ["controller"] = l.Controller,
                ["markingType"] = l.ByConnection ? "connection" : "sequential", ["number"] = l.Line, ["comment"] = l.Comment, ["devices"] = l.Devices, ["lineAddresses"] = l.AddressCount, ["addressRange"] = l.Numbers, ["hasIssues"] = l.HasIssues, ["problems"] = l.Problems, ["capacity"] = DeviceMarkingOperations.LineCapacity,
            }).ToList(),
        };

        /// <summary>АПС и новая СОУЭ: корпус, прибор, линия. СОТС и старая СОУЭ: адрес. БЦО различается у устройств одной линии.</summary>
        public static string KeyOf(Element device) => KeyOf(device, false);

        /// <param name="withUncommented">АПС без «Комментарии» тоже даёт ключ (с пустым комментарием в конце) —
        /// так «Диспетчер линий» показывает и снимает ручную разметку. Добавление и маркировка такие устройства не видят.</param>
        public static string KeyOf(Element device, bool withUncommented)
        {
            if (SouyeLineIdentity.TryKey(device, out string souyeKey)) return souyeKey;
            string controller = Read(device, Controller), line = Read(device, LineNumber), address = Read(device, Address);
            if (SouyeLineIdentity.IsDevice(device) && (!string.IsNullOrEmpty(controller) || !string.IsNullOrEmpty(line)))
                return null; // незавершённая новая маркировка СОУЭ
            if (!string.IsNullOrEmpty(controller) && !string.IsNullOrEmpty(line))
            {
                // АПС — линия вместе с комментарием, заданным при маркировке: без «Комментарии» (модули, разметка вручную)
                // номера прибора и линии линию не образуют; с другим комментарием — это другая линия
                string comment = DeviceMarkingOperations.CommentOf(device);
                return comment.Length == 0 && !withUncommented ? null : ApsKey(Read(device, Building), controller, line, comment);
            }
            // СОУЭ: адрес — только номер шлейфа, поэтому в ключе корпус (шлейф 1 корпусов M1 и M2 — разные линии).
            // СОТС: адрес «прибор.шлейф», корпус обычно пуст.
            return string.IsNullOrEmpty(address) ? null : $"addr|{Read(device, Building)}|{address}";
        }

        internal static string ApsKey(string building, string controller, string line, string comment)
        {
            string Number(string value) => int.TryParse(value, out int n) ? n.ToString() : value;
            return $"aps|{building?.Trim().ToUpperInvariant()}|{Number(controller)}|{Number(line)}|{comment.Trim().ToUpperInvariant()}";
        }

        public static HashSet<long> MemberIds(Document doc, string key) =>
            new HashSet<long>(Members(doc, key).Select(m => RevitIds.IdOf(m.Device.Id)));

        /// <summary>Устройство линии с наибольшим номером (для вставки в конец линии).</summary>
        public static long? LastMemberId(Document doc, string key)
        {
            LineMember last = Members(doc, key).OrderByDescending(m => m.Number).FirstOrDefault();
            return last == null ? (long?)null : RevitIds.IdOf(last.Device.Id);
        }

        /// <summary>Все устройства линий, в том числе без номера (маркировка снимается целиком).</summary>
        public static List<long> DeviceIdsOfLines(Document doc, IEnumerable<string> keys)
        {
            var set = new HashSet<string>(keys);
            return AllDevices(doc).Where(d => { string k = KeyOf(d, true); return k != null && set.Contains(k); })
                .Select(d => RevitIds.IdOf(d.Id)).ToList();
        }

        /// <summary>Удаление линий: снимается принадлежность к линии. БЦО, этаж и комментарии сохраняются.</summary>
        public static Dictionary<string, object> RemoveLines(Document doc, List<string> keys, bool dryRun)
        {
            List<long> ids = DeviceIdsOfLines(doc, keys);
            if (ids.Count == 0) throw new InvalidOperationException("На выбранных линиях нет устройств.");
            Dictionary<string, object> result = Remove(doc, null, ids, dryRun, deletingLines: true);
            result["lines"] = keys.Count;
            result["summary"] = dryRun
                ? $"Предпросмотр: линий: {keys.Count}, устройств: {ids.Count} — маркировка будет снята."
                : $"Удалено линий: {keys.Count}, снята маркировка с устройств: {ids.Count}. Отменить можно через Ctrl+Z.";
            return result;
        }

        // ===================== Добавление =====================

        /// <summary>
        /// Вставляет устройство в линию: после afterId или, если он не задан, в начало линии. Следующие номера сдвигаются на 1.
        /// </summary>
        public static Dictionary<string, object> Add(Document doc, string lineKey, long? afterId, long deviceId, bool dryRun, bool renumberSuffix = false) =>
            Add(doc, lineKey, afterId, new List<long> { deviceId }, dryRun, renumberSuffix: renumberSuffix);

        /// <summary>
        /// Вставляет устройства в линию подряд, в порядке списка: после afterId или, если он не задан, в начало линии.
        /// Следующие номера линии сдвигаются на число вставленных устройств.
        /// </summary>
        public static Dictionary<string, object> Append(Document doc, string lineKey, List<long> ids, bool dryRun)
        {
            var devices = (ids ?? new List<long>()).Distinct().Select(id => Instance(doc, id)).ToList();
            FamilyInstance foreign = devices.FirstOrDefault(device =>
                KeyOf(device, true) is string key && key != lineKey);
            if (foreign != null)
                throw new InvalidOperationException($"Устройство ID {RevitIds.IdOf(foreign.Id)} уже на другой линии.");
            var unmarked = devices.Where(device => KeyOf(device, true) == null).Select(device => RevitIds.IdOf(device.Id)).ToList();
            if (unmarked.Count == 0)
                return new Dictionary<string, object>
                {
                    ["added"] = 0, ["dryRun"] = dryRun, ["line"] = lineKey, ["numbers"] = "",
                    ["warnings"] = new List<string>(), ["summary"] = "Выбранные устройства уже размечены на этой линии."
                };
            return Add(doc, lineKey, null, unmarked, dryRun, appendToEnd: true);
        }

        public static Dictionary<string, object> Add(Document doc, string lineKey, long? afterId, List<long> deviceIds,
            bool dryRun, int? fixedAddress = null, bool appendToEnd = false, bool renumberSuffix = false)
        {
            List<long> ids = (deviceIds ?? new List<long>()).Distinct().ToList();
            if (ids.Count == 0) throw new ArgumentException("Укажите устройства.");
            if (afterId != null && ids.Contains(afterId.Value)) throw new ArgumentException("Устройство, после которого вставляем, не может быть среди новых.");
            List<FamilyInstance> devices = ids.Select(id => Instance(doc, id)).ToList();
            FamilyInstance after = afterId == null ? null : Instance(doc, afterId.Value);
            string key = !string.IsNullOrWhiteSpace(lineKey) ? lineKey.Trim() : after != null ? KeyOf(after) : null;
            if (key == null) throw new ArgumentException("Укажите линию или устройство, после которого вставить.");
            if (after != null && KeyOf(after) != key) throw new InvalidOperationException($"Устройство id {afterId} не на выбранной линии.");

            var orders = LineConnectionOrder.Read(doc);
            orders.TryGetValue(key, out var connection);
            if (devices.Any(d => orders.ContainsKey(KeyOf(d, true) ?? "")))
                throw new InvalidOperationException("Устройство уже входит в линию по подключению. Сначала исключите его из неё в «Диспетчере линий».");
            if (connection != null && fixedAddress == null && !appendToEnd)
                throw new InvalidOperationException("Линия размечена по подключению. Добавьте устройство без перенумерации в «Диспетчере линий».");
            bool aps = key.StartsWith("aps|", StringComparison.Ordinal);
            if (fixedAddress != null && (connection == null || ids.Count != 1 || fixedAddress <= 0))
                throw new ArgumentException("Выберите линию по подключению, одно устройство и положительный начальный адрес.");
            List<LineMember> members = Members(doc, key, requireAddresses: aps).OrderBy(member => member.Number).ToList();
            if (members.Count == 0) throw new InvalidOperationException("На выбранной линии нет размеченных устройств.");
            int[] widths = devices.Select(device => aps ? ApsAddressBlock.Count(device) : 1).ToArray();
            if (aps && members.Zip(members.Skip(1), (left, right) => left.Block.End >= right.Number).Any(overlap => overlap))
                throw new InvalidOperationException("На линии уже есть отсутствующие, некорректные или пересекающиеся адреса. Проверьте её в «Диспетчере линий».");
            var usedNumbers = new HashSet<int>(members.Select(member => member.Number));
            var usedBlocks = members.Select(member => member.Block).ToList();
            if (appendToEnd)
            {
                after = members.OrderByDescending(member => member.Block.End).First().Device;
                if (members.Count != DevicesOf(doc, key).Count || usedNumbers.Count != members.Count)
                    throw new InvalidOperationException("На линии есть пустые или повторяющиеся адреса. Проверьте её в «Диспетчере линий».");
            }
            List<ApsAddressBlock> newBlocks = null;
            List<string> newOrder = null;
            if (connection != null)
            {
                foreach (FamilyInstance device in devices)
                {
                    if (device.SuperComponent != null || RevitIds.IdOf(device.Category.Id) == (long)DeviceCategories.NurseCall ||
                        !AllDevices(doc).Any(candidate => candidate.Id == device.Id))
                        throw new ArgumentException("Выберите отдельные устройства пожарной сигнализации или передачи данных.");
                    if (KeyOf(device, true) != null)
                        throw new ArgumentException("Новое устройство уже принадлежит линии. Сначала исключите его из прежней линии.");
                }
                if (fixedAddress.HasValue && usedBlocks.Any(block => block.Overlaps(fixedAddress.Value, (long)fixedAddress.Value + widths[0] - 1)))
                    throw new ArgumentException("Этот диапазон пересекает занятые адреса.");
                List<FamilyInstance> existing = DevicesOf(doc, key);
                if (appendToEnd)
                {
                    var comparison = LineConnectionOrder.Compare(existing, connection);
                    if (comparison.NeedsReview)
                        throw new InvalidOperationException(comparison.Hint + " Подтвердите порядок подключения в «Диспетчере линий».");
                }
                newOrder = LineConnectionOrder.Ordered(existing, connection.Order).Select(device => device.UniqueId).ToList();
                if (appendToEnd)
                {
                    long maximum = usedBlocks.Max(block => block.End);
                    var occupiedBlocks = new List<ApsAddressBlock>(usedBlocks);
                    newBlocks = new List<ApsAddressBlock>();
                    foreach (int width in widths)
                    {
                        long position = ApsAddressBlock.FirstFree(maximum + 1, width, occupiedBlocks);
                        if (position + width - 1 > DeviceMarkingOperations.LineCapacity)
                        {
                            long hole = ApsAddressBlock.FirstFree(1, width, occupiedBlocks);
                            if (hole + width - 1 <= DeviceMarkingOperations.LineCapacity) position = hole;
                        }
                        var block = ApsAddressBlock.Pack(position, new[] { width })[0];
                        occupiedBlocks.Add(block);
                        newBlocks.Add(block);
                        maximum = Math.Max(maximum, block.End);
                    }
                    newOrder.AddRange(devices.Select(device => device.UniqueId));
                }
                else
                {
                    int position = after == null ? 0 : newOrder.IndexOf(after.UniqueId) + 1;
                    newOrder.Insert(position, devices[0].UniqueId);
                }
            }
            FamilyInstance already = devices.FirstOrDefault(d => members.Any(m => m.Device.Id == d.Id));
            if (already != null) throw new InvalidOperationException($"Устройство id {RevitIds.IdOf(already.Id)} уже на этой линии.");

            LineMember source = after == null
                ? members.OrderBy(m => m.Number).First()
                : members.FirstOrDefault(m => m.Device.Id == after.Id) ?? throw new InvalidOperationException($"У устройства id {afterId} нет номера в линии.");
            FamilyInstance anchor = source.Device;
            string linkedRack = SouyeLineIdentity.IsDevice(anchor) ? SouyeLineIdentity.LinkedRack(anchor) : null;
            if (newBlocks == null)
            {
                long first = fixedAddress.HasValue ? fixedAddress.Value : after == null ? source.Number : source.Block.End + 1;
                newBlocks = ApsAddressBlock.Pack(first, widths);
            }
            int number = newBlocks[0].Start;
            long last = newBlocks.Max(block => block.End);
            if (!aps && appendToEnd && last > DeviceMarkingOperations.LineCapacity)
                throw new InvalidOperationException("В конце линии недостаточно свободных адресов. Проверьте номера в «Диспетчере линий».");

            string system = SystemOf(anchor);
            if (system == "souye" && devices.Any(device => !SouyeLineIdentity.IsDevice(device)))
                throw new ArgumentException("СОУЭ: выберите устройства категории «Устройства вызова и оповещения».");
            // Правило маркировки: в линию входят только устройства с её «Комментарии»
            string lineComment = DeviceMarkingOperations.CommentOf(anchor);
            MarkingSettings settings = MarkingSettings.Load();
            foreach (FamilyInstance device in devices)
            {
                if (!string.IsNullOrEmpty(lineComment) && !DeviceMarkingOperations.HasComment(device, lineComment))
                    throw new InvalidOperationException($"У устройства id {RevitIds.IdOf(device.Id)} нет «Комментарии» = «{lineComment}»: в линию оно не добавляется. Заполните комментарий и повторите.");
                if (!settings.IsInLine(device.Symbol.FamilyName, system))
                    throw new InvalidOperationException($"У семейства «{device.Symbol.FamilyName}» нет галочки этой системы в настройках маркировки.");
                if (string.IsNullOrWhiteSpace(settings.BcoOf(device.Symbol.FamilyName)))
                    throw new InvalidOperationException($"Не задано БЦО семейства «{device.Symbol.FamilyName}» в «Настройках маркировки».");
            }

            var warnings = new List<string>();
            int moved = devices.Count(d => KeyOf(d) != null);
            if (moved > 0) warnings.Add($"устройств с другой линии: {moved} — будут перенесены; номера той линии не изменятся — в ней останутся пропуски");
            var shifts = new Dictionary<LineMember, int>();
            bool requiresRenumber = false;
            if (fixedAddress == null && !appendToEnd)
            {
                if (aps)
                {
                    int overlap = ApsAddressBlock.FirstConflict(usedBlocks, number, last);
                    requiresRenumber = overlap >= 0;
                    if (requiresRenumber)
                    {
                        warnings.Add($"Новые адреса пересекают диапазон {members[overlap].Block.Display} устройства ID {members[overlap].Device.Id}. " +
                            "Будут перенумерованы устройства с начала пересечения.");
                        if (!dryRun && !renumberSuffix)
                            throw new InvalidOperationException("Для перенумерации адресов после пересечения требуется подтверждение.");
                        var suffix = ApsAddressBlock.Pack(last + 1, members.Skip(overlap).Select(member => member.Width));
                        for (int i = overlap; i < members.Count; i++)
                            if (members[i].Number != suffix[i - overlap].Start) shifts.Add(members[i], suffix[i - overlap].Start);
                    }
                }
                else
                {
                    foreach (LineMember member in members.Where(item => item.Number >= number))
                        shifts.Add(member, checked(member.Number + devices.Count));
                }
            }
            var shifted = shifts.Keys.ToList();
            long occupied = members.Sum(member => (long)member.Width) + newBlocks.Sum(block => (long)block.Width);
            long lastAddress = Math.Max(last, members.Max(member => (long)(shifts.TryGetValue(member, out int replacement) ? replacement : member.Number) + member.Width - 1));
            bool overflow = occupied > DeviceMarkingOperations.LineCapacity || aps && lastAddress > DeviceMarkingOperations.LineCapacity;
            if (overflow)
            {
                string message = $"Превышена ёмкость линии {DeviceMarkingOperations.LineCapacity}. Занято адресов: {occupied}, последний адрес: {lastAddress}.";
                if (aps) throw new InvalidOperationException(message);
                warnings.Add(message);
            }

            var lineParameters = new[] { Building, Controller, LineNumber, Address }
                .Where(name => name != Building || string.IsNullOrEmpty(linkedRack))
                .ToDictionary(name => name, name => Read(anchor, name) ?? "");
            foreach (FamilyInstance device in devices)
            {
                foreach (var entry in lineParameters)
                {
                    Parameter parameter = RevitText.FindParameter(device, entry.Key);
                    if ((parameter?.AsString() ?? "").Trim() == entry.Value) continue;
                    if (parameter == null || parameter.IsReadOnly)
                        throw new InvalidOperationException($"Устройство ID {RevitIds.IdOf(device.Id)}: параметр «{entry.Key}» недоступен для включения в линию.");
                }
            }

            var failures = new List<string>();
            var touched = devices.Select(device => device.Id).Concat(shifted.Select(member => member.Device.Id)).ToList();
            if (connection != null) touched.Add(connection.Storage.Id);
            FamilyInstance lineAnchor = connection == null && doc.IsWorkshared
                ? members.OrderBy(member => member.Device.UniqueId, StringComparer.Ordinal).First().Device : null;
            if (lineAnchor != null) touched.Add(lineAnchor.Id);
            if (doc.IsWorkshared)
            {
                var current = members.Select(member => member.Device.Id).ToList();
                ElementId profile = MarkingSettings.ProjectSettingsElement(doc);
                if (profile != null) current.Add(profile);
                List<string> outdated = ModelEditAccess.CheckCurrent(doc, current);
                if (outdated.Count > 0) throw new InvalidOperationException(string.Join("\n", outdated));
            }
            bool previewOnly = dryRun && doc.IsWorkshared;
            if (previewOnly)
            {
                failures.AddRange(ModelEditAccess.Check(doc, touched));
                foreach (LineMember member in shifted)
                {
                    Parameter mark = RevitText.FindParameter(member.Device, Mark);
                    if (mark == null || mark.IsReadOnly)
                        failures.Add($"Устройство ID {RevitIds.IdOf(member.Device.Id)}: параметр «{Mark}» недоступен для сдвига нумерации.");
                }
                foreach (FamilyInstance device in devices)
                {
                    foreach (string parameterName in new[] { Mark, Bco, MarkingSettings.CurrentFloorParameter() })
                    {
                        Parameter parameter = RevitText.FindParameter(device, parameterName);
                        if (parameter == null || parameter.IsReadOnly)
                            failures.Add($"Устройство ID {RevitIds.IdOf(device.Id)}: параметр «{parameterName}» недоступен.");
                    }
                }
                if (failures.Count != 0) throw new InvalidOperationException(string.Join("\n", failures));
            }
            if (!dryRun) ModelEditAccess.Require(doc, touched);
            if (!previewOnly)
            using (var transaction = new Transaction(doc, devices.Count == 1 ? "AerBIM: добавить устройство в линию" : "AerBIM: добавить устройства в линию"))
            {
                RevitTransactions.Start(transaction);
                foreach (var shift in shifts) Set(shift.Key.Device, Mark, ApsAddressBlock.Label(shift.Value, shift.Key.Width), failures);

                string floorParameter = MarkingSettings.CurrentFloorParameter();
                string[] floorParameters = PluginParameterCheck.IsStandardFloor(floorParameter)
                    ? new[] { floorParameter } : new[] { MarkingSettings.DefaultFloorParameter, floorParameter };
                string comments = anchor.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.AsString();
                for (int i = 0; i < devices.Count; i++)
                {
                    FamilyInstance device = devices[i];
                    foreach (var entry in lineParameters)
                    {
                        if ((Read(device, entry.Key) ?? "") != entry.Value)
                            Set(device, entry.Key, entry.Value, failures);
                    }
                    // Перенос из линии другой системы: её параметры очищаются, иначе устройство осталось бы на старой линии.
                    // При добавлении в старую линию СОУЭ сохраняется её адресное поле.
                    if (system == "souye" && !key.StartsWith("souye|", StringComparison.Ordinal))
                    {
                        foreach (string name in new[] { Controller, LineNumber })
                        {
                            if (!string.IsNullOrEmpty(Read(device, name))) Set(device, name, "", failures);
                        }
                    }
                    else DeviceMarkingOperations.ClearForeign(device, system, failures);
                    if (SouyeLineIdentity.IsDevice(device)) SouyeLineIdentity.LinkRack(device, linkedRack);
                    Set(device, Bco, settings.BcoOf(device.Symbol.FamilyName), failures); // БЦО — только из «Настроек маркировки», как при маркировке
                    Set(device, Mark, newBlocks[i].Display, failures);
                    foreach (string name in floorParameters)
                    {
                        string anchorFloor = Read(anchor, name);
                        if (string.IsNullOrEmpty(anchorFloor)) continue;
                        string deviceFloor = DeviceMarkingOperations.FloorOf(doc, device, null);
                        if (deviceFloor == null)
                            failures.Add($"Устройство ID {RevitIds.IdOf(device.Id)}: не удалось определить этаж по его уровню. Задайте этаж уровня в «Этажи уровней без номера».");
                        else Set(device, name, deviceFloor, failures);
                    }
                    if (!string.IsNullOrEmpty(comments))
                    {
                        string error = RevitText.TrySet(device.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS), "Комментарии", comments);
                        if (error != null) failures.Add($"id {RevitIds.IdOf(device.Id)}, Комментарии: {error}");
                    }
                    if (KeyOf(device, true) != key)
                        failures.Add($"Устройство ID {RevitIds.IdOf(device.Id)} не удалось включить в выбранную линию. Проверьте параметры принадлежности и «Комментарии».");
                }
                if (!dryRun && failures.Count == 0)
                {
                    if (newOrder != null) LineConnectionOrder.Save(doc, key, newOrder);
                    if (lineAnchor != null) StampAppend(lineAnchor);
                }
                Finish(transaction, dryRun, failures);
            }

            string numbers = aps ? string.Join(", ", newBlocks.Select(block => block.Display)) :
                devices.Count == 1 ? number.ToString() : $"{number}–{last}";
            return new Dictionary<string, object>
            {
                ["dryRun"] = dryRun,
                ["line"] = key,
                ["number"] = number,
                ["numbers"] = numbers,
                ["added"] = devices.Count,
                ["shifted"] = shifted.Count,
                ["requiresRenumber"] = requiresRenumber,
                ["lineAddresses"] = occupied,
                ["lineCapacity"] = DeviceMarkingOperations.LineCapacity,
                ["warnings"] = warnings,
                ["summary"] = dryRun
                    ? $"Предпросмотр: устройств {devices.Count}, {numbers}, сдвинется номеров: {shifted.Count}."
                    : $"Добавлено устройств: {devices.Count}, адреса {numbers}, сдвинуто номеров: {shifted.Count}. Отменить можно через Ctrl+Z." +
                        (overflow ? $" Превышена ёмкость линии {DeviceMarkingOperations.LineCapacity}." : ""),
            };
        }

        private static void StampAppend(FamilyInstance anchor)
        {
            var id = new Guid("EF80EEFB-83BC-4C64-9826-DF1E7AC8AC49");
            Schema schema = Schema.Lookup(id);
            if (schema == null)
            {
                var builder = new SchemaBuilder(id);
                builder.SetSchemaName("AerBIMLineAppendRevision");
                builder.SetReadAccessLevel(AccessLevel.Public);
                builder.SetWriteAccessLevel(AccessLevel.Public);
                builder.AddSimpleField("Token", typeof(string));
                schema = builder.Finish();
            }
            var entity = new Entity(schema);
            entity.Set("Token", Guid.NewGuid().ToString("N"));
            anchor.SetEntity(entity);
        }


        // ===================== Удаление =====================

        /// <summary>Снимает устройства с линии и закрывает пропуски. Очищаются маркировка и «Комментарии»; этаж и ЗКПС остаются.</summary>
        public static Dictionary<string, object> Remove(Document doc, string lineKey, List<long> ids, bool dryRun, bool preserveAddresses = false, bool deletingLines = false)
        {
            if (ids == null || ids.Count == 0) throw new ArgumentException("Укажите устройства.");
            List<FamilyInstance> devices = ids.Distinct().Select(id => Instance(doc, id)).ToList();
            // Ключ с линиями без комментария: снять можно и ручную разметку (из «Диспетчера линий»)
            FamilyInstance unmarked = devices.FirstOrDefault(d => KeyOf(d, true) == null);
            if (unmarked != null) throw new InvalidOperationException($"Устройство id {RevitIds.IdOf(unmarked.Id)} не размечено: нет линии.");
            if (!string.IsNullOrWhiteSpace(lineKey))
            {
                FamilyInstance foreign = devices.FirstOrDefault(d => KeyOf(d, true) != lineKey.Trim());
                if (foreign != null) throw new InvalidOperationException($"Устройство id {RevitIds.IdOf(foreign.Id)} не на выбранной линии.");
            }

            var orders = LineConnectionOrder.Read(doc);
            var protectedKeys = devices.Select(d => KeyOf(d, true)).Distinct().Where(orders.ContainsKey).ToList();
            if (protectedKeys.Count > 0 && !preserveAddresses && !deletingLines)
                throw new InvalidOperationException("Линия размечена по подключению. Исключите устройство без перенумерации в «Диспетчере линий».");
            if (preserveAddresses && (protectedKeys.Count != 1 || devices.Any(d => KeyOf(d, true) != protectedKeys[0])))
                throw new ArgumentException("Выберите устройства одной линии по подключению.");
            var connectionOrder = preserveAddresses ? LineConnectionOrder.Ordered(DevicesOf(doc, protectedKeys[0]), orders[protectedKeys[0]].Order) : null;
            var removedIds = new HashSet<long>(devices.Select(d => RevitIds.IdOf(d.Id)));
            bool clearsConnectionOrder = connectionOrder != null && connectionOrder.All(device => removedIds.Contains(RevitIds.IdOf(device.Id)));
            var failures = new List<string>();
            var shifts = new List<(LineMember Member, ApsAddressBlock Block)>();
            var inspected = new List<ElementId>();
            long left = 0;
            if (!deletingLines)
            {
                foreach (var line in devices.GroupBy(device => KeyOf(device, true)))
                {
                    bool aps = line.Key.StartsWith("aps|", StringComparison.Ordinal);
                    var members = Members(doc, line.Key, requireAddresses: aps);
                    inspected.AddRange(members.Select(member => member.Device.Id));
                    var removed = members.Where(member => removedIds.Contains(RevitIds.IdOf(member.Device.Id))).Select(member => member.Block).ToList();
                    var remaining = members.Where(member => !removedIds.Contains(RevitIds.IdOf(member.Device.Id))).ToList();
                    left += remaining.Sum(member => (long)member.Width);
                    if (orders.ContainsKey(line.Key)) continue;
                    if (aps && ApsAddressBlock.Summarize(members.Select(member => member.Block)).Repeated > 0)
                        throw new InvalidOperationException("В линии пересекаются адреса. Исправьте диапазоны перед снятием устройств с перенумерацией.");
                    foreach (LineMember member in remaining)
                    {
                        ApsAddressBlock block = ApsAddressBlock.ShiftAfterRemoval(member.Block, removed);
                        if (block.Start != member.Number) shifts.Add((member, block));
                    }
                }
            }

            var touched = devices.Select(device => device.Id).Concat(protectedKeys.Select(key => orders[key].Storage.Id))
                .Concat(shifts.Select(shift => shift.Member.Device.Id)).Distinct().ToList();
            if (doc.IsWorkshared)
            {
                failures.AddRange(ModelEditAccess.CheckCurrent(doc, inspected.Except(touched)));
                if (failures.Count > 0) throw new InvalidOperationException(string.Join("\n", failures));
            }
            bool previewOnly = dryRun && doc.IsWorkshared;
            var fields = deletingLines ? new[] { Building, Controller, LineNumber, Address, Mark }
                : new[] { Building, Controller, Bco, LineNumber, Address, Mark };
            if (previewOnly)
            {
                failures.AddRange(ModelEditAccess.Check(doc, touched));
                foreach (var shift in shifts)
                {
                    Element device = shift.Member.Device;
                    Parameter mark = RevitText.FindParameter(device, Mark);
                    if (mark == null || mark.IsReadOnly)
                        failures.Add($"Устройство ID {device.Id}: параметр «{Mark}» недоступен для сдвига нумерации.");
                }
                foreach (FamilyInstance device in devices)
                    foreach (string name in fields)
                    {
                        Parameter parameter = RevitText.FindParameter(device, name);
                        if (!string.IsNullOrEmpty(parameter?.AsString()) && parameter.IsReadOnly)
                            failures.Add($"Устройство ID {RevitIds.IdOf(device.Id)}: параметр «{name}» только для чтения.");
                    }
                if (failures.Count > 0) throw new InvalidOperationException(string.Join("\n", failures));
            }
            if (!dryRun) ModelEditAccess.Require(doc, touched);
            int shiftedCount = shifts.Count;
            if (!previewOnly)
            using (var transaction = new Transaction(doc, "AerBIM: удалить устройство из линии"))
            {
                RevitTransactions.Start(transaction);
                foreach (var shift in shifts)
                    Set(shift.Member.Device, Mark, shift.Block.Display, failures);
                foreach (FamilyInstance device in devices)
                {
                    // ЗКПС — зона на плане, а не данные линии: остаётся (её переписывает assign_zkps).
                    // Удаление линии сохраняет настройки устройств для повторной маркировки.
                    foreach (string name in fields)
                    {
                        if (!string.IsNullOrEmpty(Read(device, name))) Set(device, name, "", failures);
                    }
                    if (SouyeLineIdentity.IsDevice(device)) SouyeLineIdentity.LinkRack(device, null);
                    Parameter comments = device.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS);
                    if (!deletingLines && !preserveAddresses && !string.IsNullOrEmpty(comments?.AsString()))
                    {
                        string error = RevitText.TrySet(comments, "Комментарии", "");
                        if (error != null) failures.Add($"id {RevitIds.IdOf(device.Id)}, Комментарии: {error}");
                    }
                }
                if (!dryRun && failures.Count == 0)
                {
                    if (deletingLines)
                        foreach (string key in protectedKeys) LineConnectionOrder.Save(doc, key, null);
                    if (connectionOrder != null)
                    {
                        var remaining = connectionOrder.Where(d => !removedIds.Contains(RevitIds.IdOf(d.Id))).Select(d => d.UniqueId).ToList();
                        LineConnectionOrder.Save(doc, protectedKeys[0], remaining.Count == 0 ? null : remaining);
                    }
                }
                Finish(transaction, dryRun, failures);
            }

            return new Dictionary<string, object>
            {
                ["dryRun"] = dryRun,
                ["removed"] = devices.Count,
                ["shifted"] = shiftedCount,
                ["lineAddresses"] = left,
                ["lineCapacity"] = DeviceMarkingOperations.LineCapacity,
                ["summary"] = dryRun
                    ? $"Предпросмотр: будет снято устройств: {devices.Count}, сдвинется номеров: {shiftedCount}." +
                        (clearsConnectionOrder ? " Порядок подключения пустого шлейфа будет удалён." : "")
                    : $"Снято устройств: {devices.Count}, сдвинуто номеров: {shiftedCount}." +
                        (clearsConnectionOrder ? " Порядок подключения пустого шлейфа удалён." : "") + " Отменить можно через Ctrl+Z.",
            };
        }

        // ===================== Общее =====================

        private static void Finish(Transaction transaction, bool dryRun, List<string> failures) => RevitTransactions.Finish(transaction, dryRun, failures);

        internal static IEnumerable<FamilyInstance> AllDevices(Document doc)
        {
            var categories = DeviceCategories.LineDevices.ToList();
            return new FilteredElementCollector(doc).WherePasses(new ElementMulticategoryFilter(categories))
                .WhereElementIsNotElementType().OfType<FamilyInstance>();
        }

        internal static List<FamilyInstance> DevicesOf(Document doc, string key) =>
            AllDevices(doc).Where(d => d.SuperComponent == null && KeyOf(d, true) == key).ToList();

        internal static void SaveConnectionOrder(Document doc, string key, List<string> order)
        {
            if (order != null) LineConnectionOrder.Ordered(DevicesOf(doc, key), order);
            using (var transaction = new Transaction(doc, "AerBIM: тип маркировки и порядок подключения"))
            {
                RevitTransactions.Start(transaction);
                LineConnectionOrder.Save(doc, key, order);
                Finish(transaction, false, new List<string>());
            }
        }

        internal static void Renumber(Document doc, string key, List<string> order)
        {
            if (LineConnectionOrder.Read(doc).ContainsKey(key))
                throw new InvalidOperationException("Для линии по подключению перенумерация недоступна.");
            var devices = LineConnectionOrder.Ordered(DevicesOf(doc, key), order, checkAddresses: false);
            bool aps = key.StartsWith("aps|", StringComparison.Ordinal);
            var planned = ApsAddressBlock.Pack(1, devices.Select(device => aps ? ApsAddressBlock.Count(device) : 1));
            if (planned.Count > 0 && planned[planned.Count - 1].End > DeviceMarkingOperations.LineCapacity)
                throw new InvalidOperationException($"Превышена ёмкость линии {DeviceMarkingOperations.LineCapacity}.");
            var failures = new List<string>();
            using (var transaction = new Transaction(doc, "AerBIM: обновить маркировку по порядку"))
            {
                RevitTransactions.Start(transaction);
                for (int i = 0; i < devices.Count; i++)
                    if (Read(devices[i], Mark) != planned[i].Display) Set(devices[i], Mark, planned[i].Display, failures);
                Finish(transaction, false, failures);
            }
        }

        private static bool TryReadBlock(FamilyInstance device, bool aps, out ApsAddressBlock block)
        {
            if (aps) return ApsAddressBlock.TryRead(device, out block, out _);
            bool parsed = int.TryParse(Read(device, Mark), out int number);
            block = new ApsAddressBlock(number, 1);
            return parsed;
        }

        private static List<LineMember> Members(Document doc, string key, bool requireAddresses = false)
        {
            var result = new List<LineMember>();
            bool aps = key.StartsWith("aps|", StringComparison.Ordinal);
            var devices = aps ? DevicesOf(doc, key) : AllDevices(doc).Where(device => KeyOf(device, key.EndsWith("|")) == key);
            foreach (FamilyInstance device in devices)
            {
                ApsAddressBlock block;
                if (aps && requireAddresses) block = ApsAddressBlock.Read(device);
                else if (!TryReadBlock(device, aps, out block)) continue;
                result.Add(new LineMember { Device = device, Number = block.Start, Width = block.Width });
            }
            return result;
        }

        private static string SystemOf(Element device)
        {
            if (SouyeLineIdentity.TryKey(device, out _)) return "souye";
            if (!string.IsNullOrEmpty(Read(device, LineNumber))) return "aps";
            return string.IsNullOrEmpty(Read(device, Building)) ? "security" : "souye";
        }

        private static string Read(Element element, string name) => RevitText.FindParameter(element, name)?.AsString()?.Trim();

        private static void Set(Element element, string name, string value, List<string> failures)
        {
            string error = RevitText.TrySet(element, name, value);
            if (error != null) failures.Add($"id {RevitIds.IdOf(element.Id)}, {name}: {error}");
        }

        private static FamilyInstance Instance(Document doc, long id) =>
            doc.GetElement(RevitIds.ToElementId(id)) as FamilyInstance ?? throw new ArgumentException($"Экземпляр семейства id {id} не найден в проекте.");
    }
}
