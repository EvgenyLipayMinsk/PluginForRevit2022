using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;

namespace PluginForRevit2022.Core
{
    internal static class DeviceCategories
    {
        internal const BuiltInCategory Data = BuiltInCategory.OST_DataDevices;
        internal const BuiltInCategory FireAlarm = BuiltInCategory.OST_FireAlarmDevices;
        internal const BuiltInCategory NurseCall = BuiltInCategory.OST_NurseCallDevices;
        internal const BuiltInCategory Controller = BuiltInCategory.OST_ElectricalEquipment;

        internal static IReadOnlyList<BuiltInCategory> Aps { get; } = Array.AsReadOnly(new[] { Data, FireAlarm });
        internal static IReadOnlyList<BuiltInCategory> Security { get; } = Array.AsReadOnly(new[] { Data });
        internal static IReadOnlyList<BuiltInCategory> Souye { get; } = Array.AsReadOnly(new[] { NurseCall });
        internal static IReadOnlyList<BuiltInCategory> LineDevices { get; } =
            Array.AsReadOnly(Aps.Concat(Security).Concat(Souye).Distinct().ToArray());
        internal static IReadOnlyList<BuiltInCategory> UnmarkedLowCurrent { get; } = Array.AsReadOnly(new[]
        {
            BuiltInCategory.OST_SecurityDevices, BuiltInCategory.OST_CommunicationDevices,
            BuiltInCategory.OST_TelephoneDevices, BuiltInCategory.OST_LightingDevices,
            BuiltInCategory.OST_ElectricalFixtures,
        });

        internal static IReadOnlyList<BuiltInCategory> For(string system)
        {
            switch (system)
            {
                case "aps": return Aps;
                case "security": return Security;
                case "souye": return Souye;
                default: throw new ArgumentException($"Неизвестная система маркировки «{system}».", nameof(system));
            }
        }

        internal static bool IsLineDevice(Element element) =>
            element?.Category != null && LineDevices.Any(category => (long)category == RevitIds.IdOf(element.Category.Id));
    }
}
