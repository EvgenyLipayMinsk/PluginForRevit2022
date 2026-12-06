using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Autodesk.Revit.DB;

namespace PluginForRevit2022.Core
{
    internal readonly struct ApsAddressBlock
    {
        internal const string ParameterName = PluginParameterCheck.AddressCountName;
        internal const string MarkParameterName = "ARBM_SP_ElementMark";
        private const string RangeSeparator = "...";
        internal int Start { get; }
        internal int Width { get; }
        internal long End => (long)Start + Width - 1;
        internal string Display => Label(Start, Width);

        internal ApsAddressBlock(int start, int count)
        {
            Start = start;
            Width = count;
        }

        internal bool Overlaps(long start, long end) => Start <= end && End >= start;
        internal static string Label(long start, int count) => count == 1
            ? start.ToString(CultureInfo.InvariantCulture)
            : start.ToString(CultureInfo.InvariantCulture) + RangeSeparator + (start + count - 1).ToString(CultureInfo.InvariantCulture);

        internal static ApsAddressBlock Read(Element device)
        {
            if (TryRead(device, out ApsAddressBlock block, out string error)) return block;
            throw new InvalidOperationException(error);
        }

        internal static bool TryRead(Element device, out ApsAddressBlock block, out string error)
        {
            block = default;
            if (!TryCount(device, out int count, out error)) return false;
            string value = RevitText.FindParameter(device, MarkParameterName)?.AsString();
            if (TryRead(value, count, out block, out error)) return true;
            error = $"Устройство ID {device.Id}: «{MarkParameterName}» = «{value}». {error}";
            return false;
        }

        internal static bool TryRead(string value, int count, out ApsAddressBlock block, out string error)
        {
            block = default;
            error = null;
            string[] parts = (value ?? "").Trim().Split(new[] { RangeSeparator }, StringSplitOptions.None);
            if (parts.Length > 2 || !PositiveAddress(parts[0], out int start) || count < 1 ||
                (long)start + count - 1 > int.MaxValue)
            {
                error = "Укажите положительный адрес или диапазон вида 95...98.";
                return false;
            }

            var expected = new ApsAddressBlock(start, count);
            if (parts.Length == 2)
            {
                if (!PositiveAddress(parts[1], out int end) || end < start)
                {
                    error = "Конечный адрес должен быть целым числом и не меньше начального.";
                    return false;
                }
                if (end != expected.End)
                {
                    error = $"Конец диапазона не соответствует «{ParameterName}» ({count}). Ожидается {expected.Display}.";
                    return false;
                }
            }

            block = expected;
            return true;
        }

        private static bool PositiveAddress(string value, out int address) =>
            int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out address) && address > 0;

        internal static ApsAddressBlock ShiftAfterRemoval(ApsAddressBlock block, IEnumerable<ApsAddressBlock> removed) =>
            new ApsAddressBlock(block.Start - removed.Where(item => item.End < block.Start).Sum(item => item.Width), block.Width);

        internal static bool TryCount(Element element, out int count) => TryCount(element, out count, out _);

        private static bool TryCount(Element element, out int count, out string error)
        {
            count = 1;
            error = null;
            var parameter = RevitText.FindParameter(element, ParameterName);
            if (parameter == null && element is FamilyInstance instance &&
                RevitText.FindParameter(instance.Symbol, ParameterName) != null)
            {
                error = $"Устройство ID {element.Id}: «{ParameterName}» задан на типе. Нужен параметр экземпляра.";
                return false;
            }
            if (parameter == null || !parameter.HasValue) return true;
            if (parameter.StorageType == StorageType.Integer)
            {
                count = parameter.AsInteger();
                if (count > 0) return true;
            }
            error = $"Устройство ID {element.Id}: «{ParameterName}» должен быть положительным целым числом.";
            return false;
        }

        internal static int Count(Element element)
        {
            if (TryCount(element, out int count, out string error)) return count;
            throw new InvalidOperationException(error);
        }

        internal static List<ApsAddressBlock> Pack(long start, IEnumerable<int> counts)
        {
            var blocks = new List<ApsAddressBlock>();
            foreach (int count in counts)
            {
                if (start < 1 || count < 1 || start + count - 1 > int.MaxValue)
                    throw new InvalidOperationException("Диапазон адресов должен состоять из положительных целых чисел.");
                var block = new ApsAddressBlock((int)start, count);
                blocks.Add(block);
                start = block.End + 1;
            }
            return blocks;
        }

        internal static int FirstConflict(IReadOnlyList<ApsAddressBlock> ordered, long start, long end)
        {
            for (int i = 0; i < ordered.Count; i++)
                if (ordered[i].Overlaps(start, end)) return i;
            return -1;
        }

        internal static (long Used, long Last, long Missing, long Repeated) Summarize(IEnumerable<ApsAddressBlock> blocks)
        {
            long used = 0, last = 0, unique = 0;
            foreach (var block in blocks.OrderBy(item => item.Start))
            {
                used += block.Width;
                unique += Math.Max(0, block.End - Math.Max(last, (long)block.Start - 1));
                last = Math.Max(last, block.End);
            }
            return (used, last, last - unique, used - unique);
        }

        internal static long FirstFree(long start, int count, IEnumerable<ApsAddressBlock> blocks)
        {
            foreach (var block in blocks.OrderBy(item => item.Start))
            {
                if (block.End < start) continue;
                if (start + count - 1 < block.Start) break;
                start = block.End + 1;
            }
            return start;
        }
    }
}
