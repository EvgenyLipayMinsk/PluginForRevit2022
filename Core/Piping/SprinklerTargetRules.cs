using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Autodesk.Revit.DB;

namespace PluginForRevit2022.Core.Piping
{
    /// <summary>
    /// Ручные правила выбора трубы для оросителя: явный список целей (выделенные трубы, targetIds)
    /// и совпадение значений параметров (по умолчанию «Комментарии»).
    /// </summary>
    internal sealed class SprinklerTargetRules
    {
        private readonly HashSet<long> _targets;
        private readonly List<string> _parameters;
        private readonly Dictionary<long, string[]> _pipeValues = new Dictionary<long, string[]>();

        public SprinklerTargetRules(IEnumerable<long> targets, IEnumerable<string> parameters)
        {
            _targets = new HashSet<long>(targets ?? Enumerable.Empty<long>());
            _parameters = (parameters ?? Enumerable.Empty<string>()).Where(x => !string.IsNullOrWhiteSpace(x))
                .Select(x => x.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        public bool HasTargets => _targets.Count != 0;

        /// <summary>Нормализованные значения параметров оросителя; пустое значение правило по этому параметру не включает.</summary>
        public string[] ValuesOf(Element sprinkler) => _parameters.Select(name => Normalize(Read(sprinkler, name))).ToArray();

        /// <summary>Цель подключения (выделенные трубы, targetIds): строгое правило, параметры не смягчают его.</summary>
        public bool AllowsTarget(PipeInfo pipe) => _targets.Count == 0 || _targets.Contains(pipe.Id);

        /// <summary>Совпадение параметров отбора; пустое значение у оросителя не проверяется.</summary>
        public bool MatchesParameters(string[] sprinklerValues, PipeInfo pipe)
        {
            if (sprinklerValues == null || sprinklerValues.All(string.IsNullOrEmpty)) return true;
            string[] values = PipeValues(pipe);
            for (int i = 0; i < sprinklerValues.Length; i++)
                if (!string.IsNullOrEmpty(sprinklerValues[i]) && !string.Equals(sprinklerValues[i], values[i], StringComparison.Ordinal))
                    return false;
            return true;
        }

        /// <summary>
        /// Точное совпадение: у оросителя есть хотя бы одно непустое значение и все непустые совпали с трубой.
        /// Пустое значение оросителя (MatchesParameters = true) точным совпадением не считается.
        /// </summary>
        public bool ExactMatch(string[] sprinklerValues, PipeInfo pipe) =>
            sprinklerValues != null && sprinklerValues.Any(x => !string.IsNullOrEmpty(x)) && MatchesParameters(sprinklerValues, pipe);

        public bool Allows(string[] sprinklerValues, PipeInfo pipe) => AllowsTarget(pipe) && MatchesParameters(sprinklerValues, pipe);

        private string[] PipeValues(PipeInfo pipe)
        {
            if (!_pipeValues.TryGetValue(pipe.Id, out string[] values))
                _pipeValues[pipe.Id] = values = _parameters.Select(name => Normalize(Read(pipe.Pipe, name))).ToArray();
            return values;
        }

        /// <summary>Текст несовпадения параметров отбора оросителя и трубы; null — совпадают или оросителю нечего сравнивать.</summary>
        public string Mismatch(Element sprinkler, Element pipe)
        {
            if (sprinkler == null || pipe == null) return null;
            var parts = new List<string>();
            foreach (string name in _parameters)
            {
                string own = Read(sprinkler, name), other = Read(pipe, name);
                string normalizedOwn = Normalize(own);
                if (normalizedOwn == null || string.Equals(normalizedOwn, Normalize(other), StringComparison.Ordinal)) continue;
                string otherText = Normalize(other) == null ? "пусто" : $"«{other.Trim()}»";
                parts.Add($"{name.ToLowerInvariant()} различаются: у оросителя «{own.Trim()}», у трубы {otherText}");
            }
            return parts.Count == 0 ? null : string.Join("; ", parts);
        }

        public string MissMessage(string[] sprinklerValues)
        {
            var parts = new List<string>();
            if (_targets.Count != 0) parts.Add("не из указанных труб (выделение или targetIds)");
            if (sprinklerValues != null)
                for (int i = 0; i < sprinklerValues.Length; i++)
                    if (!string.IsNullOrEmpty(sprinklerValues[i])) parts.Add($"«{_parameters[i]}» не равно «{sprinklerValues[i]}»");
            return "Рядом есть трубы той же системы, но они не подходят по правилу подключения: " + string.Join("; ", parts) + ".";
        }

        public Dictionary<string, object> Describe() => new Dictionary<string, object>
        {
            ["targetIds"] = _targets.OrderBy(x => x).ToList(),
            ["matchParameters"] = _parameters.ToList(),
        };

        internal static string Read(Element element, string name, string source = "connect_sprinklers.rules")
        {
            try
            {
                return RevitText.ValueText(RevitText.FindParameter(element, name));
            }
            catch (InvalidOperationException ex)
            {
                // Конфликт общего параметра: правило по нему не применяем, причина уходит в лог.
                PluginLog.Warn(source, $"Элемент {RevitIds.IdOf(element.Id)}, параметр «{name}»: {ex.Message}");
                return null;
            }
        }

        // Латиница, похожая на кириллицу (B21.1-5 и В21.1-5), считается одним значением.
        private const string Latin = "ABCEHKMOPTXY";
        private const string Cyrillic = "АВСЕНКМОРТХУ";

        internal static string Normalize(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return null;
            var sb = new StringBuilder(value.Length);
            foreach (char c in value.Trim().ToUpperInvariant())
            {
                int i = Latin.IndexOf(c);
                sb.Append(i >= 0 ? Cyrillic[i] : c);
            }
            return sb.ToString();
        }
    }
}
