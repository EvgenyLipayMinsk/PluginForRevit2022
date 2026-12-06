using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;

namespace PluginForRevit2022.Core
{
    /// <summary>
    /// Разбор группирования «СПС_АЛС.прибор.линия» (две последние части после точки) в одном месте.
    /// Формат СОУЭ «ЛРО.N[.M]» разбирает <see cref="SouyeLineIdentity"/>.
    /// </summary>
    internal static class LineGrouping
    {
        /// <summary>Значение ADSK_Группирование после Trim; null, если параметр не строковый.</summary>
        internal static string Read(Element element)
        {
            Parameter parameter = RevitText.FindParameter(element, "ADSK_Группирование");
            return parameter?.StorageType == StorageType.String ? parameter.AsString()?.Trim() : null;
        }

        /// <summary>Не меньше трёх частей, две последние — целые числа: «СПС_АЛС.01.2» → (1, 2).</summary>
        internal static bool TryParse(string grouping, out int controller, out int line)
        {
            controller = 0;
            line = 0;
            if (string.IsNullOrWhiteSpace(grouping)) return false;
            string[] parts = grouping.Split('.');
            return parts.Length >= 3 &&
                   int.TryParse(parts[parts.Length - 2].Trim(), out controller) &&
                   int.TryParse(parts[parts.Length - 1].Trim(), out line);
        }

        /// <summary>Ключ «прибор.линия» трассы; null, если вида прибор.линия нет. Межэтажные переходы не исключаются.</summary>
        internal static string KeyOf(Element element) =>
            TryParse(Read(element), out int controller, out int line) ? $"{controller}.{line}" : null;

        /// <summary>
        /// Трасса принадлежит линии: переходы исключаются, части сравниваются числом, а если обе стороны не числа — строкой после Trim.
        /// </summary>
        internal static bool Matches(Element element, string controller, string line)
        {
            if (CableWalk.IsTransition(element)) return false;
            string value = Read(element);
            if (string.IsNullOrWhiteSpace(value)) return false;
            string[] parts = value.Split('.');
            if (parts.Length < 3) return false;
            return Same(parts[parts.Length - 2], controller) && Same(parts[parts.Length - 1], line);
        }

        /// <summary>Ключи «прибор.линия» в порядке прибор, затем линия.</summary>
        internal static IEnumerable<string> Order(IEnumerable<string> keys) =>
            keys.Select(key => new { key, parts = key.Split('.') })
                .OrderBy(x => int.Parse(x.parts[0])).ThenBy(x => int.Parse(x.parts[1]))
                .Select(x => x.key);

        private static bool Same(string a, string b) =>
            int.TryParse(a.Trim(), out int x) && int.TryParse(b.Trim(), out int y) ? x == y : a.Trim() == b.Trim();
    }
}
