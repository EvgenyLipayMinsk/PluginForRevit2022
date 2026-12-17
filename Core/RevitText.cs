using System;
using System.Collections.Generic;
using System.Globalization;
using Autodesk.Revit.DB;

namespace PluginForRevit2022.Core
{
    /// <summary>Единицы и запись значений параметров по тексту — общие помощники для операций.</summary>
    internal static class RevitText
    {
        private const double MmPerFoot = 304.8;

        public static double ToMm(double feet) => Math.Round(feet * MmPerFoot, 1, System.MidpointRounding.ToEven);

        public static double ToFeet(double mm) => mm / MmPerFoot;

        public static Parameter FindParameter(Element element, string name)
        {
            if (element == null || string.IsNullOrWhiteSpace(name)) return null;
            name = name.Trim();
            if (PluginParameterCheck.TryResolveSharedGuid(name, out Guid guid))
            {
                Parameter parameter = element.get_Parameter(guid);
                if (parameter != null && PluginParameterCheck.TryGetSharedGuid(parameter.Definition?.Name, out Guid definedGuid) && definedGuid != guid)
                    throw new InvalidOperationException(SharedIdentityError(element, parameter, definedGuid));
                if (parameter == null && TryFindConflictingParameter(element, guid, out string conflict))
                    throw new InvalidOperationException(conflict);
                return parameter;
            }
            if (char.IsLetter(name[0]) && name.IndexOf(',') < 0 &&
                Enum.TryParse(name, true, out BuiltInParameter builtIn) && builtIn != BuiltInParameter.INVALID &&
                Enum.IsDefined(typeof(BuiltInParameter), builtIn)) return element.get_Parameter(builtIn);
            return element.LookupParameter(name);
        }

        private static bool TryFindConflictingParameter(Element element, Guid expectedGuid, out string message)
        {
            message = null;
            if (!PluginParameterCheck.IsKnownSharedGuid(expectedGuid)) return false;
            foreach (Parameter other in element.Parameters)
            {
                string actualName = other.Definition?.Name;
                if (!PluginParameterCheck.TryGetSharedGuid(actualName, out Guid namedGuid) || namedGuid != expectedGuid) continue;
                message = SharedIdentityError(element, other, expectedGuid);
                return true;
            }
            return false;
        }

        private static string SharedIdentityError(Element element, Parameter parameter, Guid expectedGuid)
        {
            string actualGuid = parameter.IsShared ? parameter.GUID.ToString() : "без GUID";
            return $"Элемент ID {element.Id}: параметр «{parameter.Definition?.Name}» ({actualGuid}). Ожидается общий параметр с GUID {expectedGuid}.";
        }

        public static string ValueText(Parameter parameter)
        {
            if (parameter == null || !parameter.HasValue)
            {
                return null;
            }
            switch (parameter.StorageType)
            {
                case StorageType.String:
                    return parameter.AsString();
                case StorageType.Integer:
                    return parameter.AsValueString() ?? parameter.AsInteger().ToString(CultureInfo.InvariantCulture);
                case StorageType.Double:
                    return parameter.AsValueString() ?? parameter.AsDouble().ToString("G17", CultureInfo.InvariantCulture);
                case StorageType.ElementId:
                    ElementId id = parameter.AsElementId();
                    return parameter.AsValueString() ?? (id == null ? null : RevitIds.IdOf(id).ToString(CultureInfo.InvariantCulture));
                default:
                    return null;
            }
        }

        /// <summary>
        /// Записывает значение параметра из текста. Возвращает null при успехе, иначе текст предупреждения.
        /// Числа с единицами («5000», «5 м») передаются Revit через SetValueString.
        /// </summary>
        public static string TrySet(Element element, string parameterName, string value) =>
            TrySet(FindParameter(element, parameterName), parameterName, value);

        public static string TrySet(Parameter parameter, string parameterName, string value)
        {
            if (parameter == null)
            {
                return $"параметр «{parameterName}» не найден";
            }
            if (parameter.IsReadOnly)
            {
                return $"параметр «{parameterName}» только для чтения";
            }

            try
            {
                bool ok;
                switch (parameter.StorageType)
                {
                    case StorageType.String:
                        ok = parameter.Set(value ?? string.Empty);
                        break;
                    case StorageType.Integer:
                        ok = TryParseInt(value, out int number)
                            ? parameter.Set(number)
                            : parameter.SetValueString(value);
                        break;
                    case StorageType.Double:
                        ok = parameter.SetValueString(value);
                        break;
                    default:
                        return $"параметр «{parameterName}»: тип {parameter.StorageType} не поддерживается";
                }
                return ok ? null : $"параметр «{parameterName}»: Revit не принял значение «{value}»";
            }
            catch (Exception ex)
            {
                return $"параметр «{parameterName}»: {ex.Message}";
            }
        }

        private static bool TryParseInt(string value, out int number)
        {
            string text = (value ?? string.Empty).Trim().ToLowerInvariant();
            switch (text)
            {
                case "да":
                case "yes":
                case "true":
                    number = 1;
                    return true;
                case "нет":
                case "no":
                case "false":
                    number = 0;
                    return true;
                default:
                    return int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out number);
            }
        }

        public static Dictionary<string, object> Size(double widthMm, double heightMm) => new Dictionary<string, object>
        {
            ["widthMm"] = Math.Round(widthMm, 1, System.MidpointRounding.ToEven),
            ["heightMm"] = Math.Round(heightMm, 1, System.MidpointRounding.ToEven),
        };
    }
}
