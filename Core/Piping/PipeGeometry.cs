using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Plumbing;

namespace PluginForRevit2022.Core.Piping
{
    /// <summary>Общие помощники по трубам: допуски, категории, системы, коннекторы и чистая геометрия над XYZ.</summary>
    internal static class PipeGeometry
    {
        public const double MmPerFoot = 304.8;
        public const double AxisTolerance = 1.0 / MmPerFoot;
        public const double AngularTolerance = 1e-5;

        public static double ToMm(double feet) => feet * MmPerFoot;
        public static double FromMm(double mm) => mm / MmPerFoot;

        public static bool OnAxis(XYZ origin, XYZ direction, XYZ point) =>
            (point - origin).CrossProduct(direction).GetLength() <= AxisTolerance;

        public static bool IsCategory(Element element, BuiltInCategory category) =>
            element != null && element.Category != null && RevitIds.IdOf(element.Category.Id) == (long)category;

        public static bool IsPipe(Element element) => IsCategory(element, BuiltInCategory.OST_PipeCurves);
        public static bool IsPipeFitting(Element element) => IsCategory(element, BuiltInCategory.OST_PipeFitting);

        public static void ValidateDistance(double value, string argument)
        {
            if (double.IsNaN(value) || double.IsInfinity(value) || value < 0)
                throw new ArgumentOutOfRangeException(argument, "Укажите конечное неотрицательное значение в миллиметрах.");
        }

        // ---- Системы ----

        public static bool MatchesSystem(MEPCurve pipe, ISet<string> names)
        {
            MEPSystem system = pipe.MEPSystem;
            var type = system == null ? null : pipe.Document.GetElement(system.GetTypeId());
            return (system != null && names.Contains(system.Name.Trim())) ||
                (type != null && names.Contains(type.Name.Trim())) ||
                ReadSystem(pipe, BuiltInParameter.RBS_SYSTEM_NAME_PARAM, names) ||
                ReadSystem(pipe, BuiltInParameter.RBS_SYSTEM_ABBREVIATION_PARAM, names) ||
                (type != null && ReadSystem(type, BuiltInParameter.RBS_SYSTEM_ABBREVIATION_PARAM, names));
        }

        private static bool ReadSystem(Element element, BuiltInParameter parameter, ISet<string> names)
        {
            string value = element.get_Parameter(parameter)?.AsString();
            return value != null && names.Contains(value.Trim());
        }

        /// <summary>Тип системы трубы (элемент PipingSystemType) или InvalidElementId.</summary>
        public static ElementId SystemTypeId(Element pipe)
        {
            ElementId id = pipe.get_Parameter(BuiltInParameter.RBS_PIPING_SYSTEM_TYPE_PARAM)?.AsElementId();
            if (id != null && id != ElementId.InvalidElementId) return id;
            return (pipe as MEPCurve)?.MEPSystem?.GetTypeId() ?? ElementId.InvalidElementId;
        }

        public static string SystemAbbreviation(Element pipe) =>
            pipe.get_Parameter(BuiltInParameter.RBS_SYSTEM_ABBREVIATION_PARAM)?.AsString()?.Trim();

        public static bool IsFireSystemType(Document doc, ElementId typeId)
        {
            if (typeId == null || typeId == ElementId.InvalidElementId) return false;
            var type = doc.GetElement(typeId) as PipingSystemType;
            if (type == null) return false;
            return IsFireClassification(type.SystemClassification);
        }

        public static bool IsFireClassification(MEPSystemClassification c)
        {
            return c == MEPSystemClassification.FireProtectWet || c == MEPSystemClassification.FireProtectDry ||
                c == MEPSystemClassification.FireProtectPreaction || c == MEPSystemClassification.FireProtectOther;
        }

        /// <summary>Одна система: тот же тип системы и, если заданы у обоих, то же сокращение.</summary>
        public static bool SameSystem(ElementId typeA, string abbrA, ElementId typeB, string abbrB)
        {
            if (typeA == null || typeB == null || typeA != typeB) return false;
            return string.IsNullOrEmpty(abbrA) || string.IsNullOrEmpty(abbrB) ||
                string.Equals(abbrA, abbrB, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Решение по значению параметра системы (PipeInfo.SystemValue): true — равны, false — различаются, null — решает тип.</summary>
        public static bool? ByValue(PipeInfo a, PipeInfo b) => PipeConnectionMath.SameByValue(a.SystemValue, b.SystemValue);

        /// <summary>Одна система труб: сначала значение параметра, при пустом значении — тип системы и сокращение.</summary>
        public static bool SameSystem(PipeInfo a, PipeInfo b) =>
            ByValue(a, b) ?? SameSystem(a.SystemType, a.Abbreviation, b.SystemType, b.Abbreviation);

        // ---- Уровень ----

        public static ElementId LevelOf(Element element)
        {
            ElementId id = element.get_Parameter(BuiltInParameter.RBS_START_LEVEL_PARAM)?.AsElementId();
            if (id == null || id == ElementId.InvalidElementId) id = element.LevelId;
            if (id == null || id == ElementId.InvalidElementId)
                id = element.get_Parameter(BuiltInParameter.FAMILY_LEVEL_PARAM)?.AsElementId();
            if (id == null || id == ElementId.InvalidElementId)
                id = element.get_Parameter(BuiltInParameter.INSTANCE_SCHEDULE_ONLY_LEVEL_PARAM)?.AsElementId();
            return id ?? ElementId.InvalidElementId;
        }

        // ---- Коннекторы ----

        public static bool IsPhysical(Connector connector) =>
            connector.Domain == Domain.DomainPiping &&
            (connector.ConnectorType == ConnectorType.End || connector.ConnectorType == ConnectorType.Curve);

        public static IEnumerable<(Connector Local, Connector Remote)> PhysicalRefs(ConnectorManager manager)
        {
            if (manager == null) yield break;
            foreach (Connector connector in manager.Connectors)
            {
                if (!IsPhysical(connector) || !connector.IsConnected) continue;
                foreach (Connector connected in connector.AllRefs)
                    if (IsPhysical(connected) && connected.Owner.Id != connector.Owner.Id) yield return (connector, connected);
            }
        }

        public static ConnectorManager ManagerOf(Element element)
        {
            if (element is MEPCurve curve) return curve.ConnectorManager;
            return (element as FamilyInstance)?.MEPModel?.ConnectorManager;
        }

        /// <summary>Физические торцевые коннекторы трубопровода элемента.</summary>
        public static List<Connector> EndConnectors(Element element)
        {
            var list = new List<Connector>();
            ConnectorManager manager = ManagerOf(element);
            if (manager == null) return list;
            foreach (Connector connector in manager.Connectors)
                if (connector.Domain == Domain.DomainPiping && connector.ConnectorType == ConnectorType.End) list.Add(connector);
            return list;
        }

        /// <summary>Свободный торцевой коннектор элемента, ближайший к точке, или null.</summary>
        public static Connector FindOpen(Element element, XYZ near)
        {
            Connector best = null;
            double bestDistance = double.MaxValue;
            foreach (Connector connector in EndConnectors(element))
            {
                if (connector.IsConnected) continue;
                double distance = connector.Origin.DistanceTo(near);
                if (distance < bestDistance) { best = connector; bestDistance = distance; }
            }
            return best;
        }

        public static bool IsCap(Element element)
        {
            var instance = element as FamilyInstance;
            if (instance == null) return false;
            if (instance.MEPModel is Autodesk.Revit.DB.Mechanical.MechanicalFitting fitting && fitting.PartType == PartType.Cap)
                return true;
            string name = (instance.Symbol?.FamilyName ?? "") + " " + instance.Name;
            return name.IndexOf("заглуш", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("cap", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        // ---- Чистая геометрия ----

        /// <summary>Ближайшие точки двух прямых: параметры t1, t2 вдоль единичных направлений. false, если прямые параллельны.</summary>
        public static bool LineLine(XYZ p1, XYZ d1, XYZ p2, XYZ d2, out double t1, out double t2)
        {
            XYZ w = p1 - p2;
            double b = d1.DotProduct(d2), d = d1.DotProduct(w), e = d2.DotProduct(w);
            double den = 1 - b * b;
            if (Math.Abs(den) < 1e-9) { t1 = t2 = 0; return false; }
            t1 = (b * e - d) / den;
            t2 = (e - b * d) / den;
            return true;
        }

        public static XYZ Horizontal(XYZ v) => new XYZ(v.X, v.Y, 0);
    }
}
