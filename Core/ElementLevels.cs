using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;

namespace PluginForRevit2022.Core
{
    /// <summary>
    /// Уровень элемента для графа этажа: единое правило журнала, проверок, назначения устройств линиям, ЗКПС и обхода при маркировке.
    /// Порядок: параметр этажа (имя или номер уровня) → высота точки, если параметр этажа число (ближайший уровень не выше точки, +50 мм)
    /// → уровень-основа → уровень основы → «Уровень» экземпляра → (устройства) «Уровень спецификации» → (устройства) ближайший по
    /// <see cref="Level.ProjectElevation"/>. С высотой сравнивается только <c>ProjectElevation</c>.
    /// </summary>
    internal static class ElementLevels
    {
        private const double HeightToleranceFeet = 50.0 / 304.8;

        /// <param name="nearestFallback">Устройство: если ничего не найдено, взять «Уровень спецификации» и ближайший уровень по высоте точки.</param>
        /// <returns>Id уровня или −1.</returns>
        internal static long GraphLevel(Element element, string floorParameter, bool nearestFallback)
        {
            if (element == null) return -1;
            Document doc = element.Document;
            IReadOnlyList<Level> levels = CableWalk.ProjectLevels(doc);
            Level configured = CableWalk.ConfiguredLevel(element, floorParameter, levels);
            if (configured != null) return RevitIds.IdOf(configured.Id);

            if (int.TryParse(RevitText.ValueText(RevitText.FindParameter(element, floorParameter))?.Trim(), out _))
            {
                XYZ point = MidPoint(element);
                Level byHeight = point == null ? null : levels.LastOrDefault(l => l.ProjectElevation <= point.Z + HeightToleranceFeet);
                if (byHeight != null) return RevitIds.IdOf(byHeight.Id);
            }

            Element host = (element as FamilyInstance)?.Host;
            if (host is Level hostLevel) return RevitIds.IdOf(hostLevel.Id);
            if (host != null && host.LevelId != ElementId.InvalidElementId) return RevitIds.IdOf(host.LevelId);
            if (element.LevelId != ElementId.InvalidElementId) return RevitIds.IdOf(element.LevelId);
            if (!nearestFallback) return -1;

            ElementId schedule = element.get_Parameter(BuiltInParameter.INSTANCE_SCHEDULE_ONLY_LEVEL_PARAM) is Parameter p &&
                                 p.StorageType == StorageType.ElementId ? p.AsElementId() : null;
            if (schedule != null && schedule != ElementId.InvalidElementId) return RevitIds.IdOf(schedule);

            if (!(element.Location is LocationPoint location)) return -1;
            Level nearest = levels.OrderBy(l => System.Math.Abs(l.ProjectElevation - location.Point.Z)).FirstOrDefault();
            return nearest == null ? -1 : RevitIds.IdOf(nearest.Id);
        }

        private static XYZ MidPoint(Element element) =>
            element.Location is LocationPoint lp ? lp.Point
            : element.Location is LocationCurve lc ? (lc.Curve.GetEndPoint(0) + lc.Curve.GetEndPoint(1)) / 2 : null;
    }
}
