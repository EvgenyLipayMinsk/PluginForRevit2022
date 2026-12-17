namespace ARBM.CableJournalExporter.Models
{
    using System;
    using System.Globalization;
    using System.Linq;
    using PluginForRevit2022.Core;

    public enum CableRouteStatus { Confirmed, Fallback, Unconfirmed }
    public enum CableLengthRule { Route, Bridge, Direct, Manual }

    internal static class JournalRecordText
    {
        internal static bool TryGetLength(string text, out double length, bool allowExponent = true)
        {
            var style = NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign;
            if (allowExponent) style |= NumberStyles.AllowExponent;
            return double.TryParse((text ?? "").Trim().Replace(',', '.'), style, CultureInfo.InvariantCulture, out length) &&
                !double.IsNaN(length) && !double.IsInfinity(length) && length >= 0;
        }

        internal static TunnelHint NearestJoint(TunnelFailure failure) => failure?.RelevantHints?.Where(hint => hint.Kind == TunnelHintKind.NearestOpenJoint && hint.MeasuredMm.HasValue && hint.RouteIds.Count == 2)
            .OrderBy(hint => hint.MeasuredMm).ThenBy(hint => hint.RouteIds[0]).ThenBy(hint => hint.RouteIds[1]).FirstOrDefault();

        internal static string DescribeFailure(TunnelFailure failure)
        {
            if (failure == null) return "Ход не подтверждён.";
            string cause;
            switch (failure.Reason)
            {
                case "route_graph_unavailable": cause = "граф трассы недоступен"; break;
                case "endpoint_not_attached": cause = "устройство не привязано к трассе"; break;
                case "from_has_no_reachable_shaft_port":
                case "to_has_no_reachable_shaft_port":
                case "neither_endpoint_reaches_shaft_port": cause = "подвод шахты недостижим"; break;
                case "ambiguous_shaft_port_pairs": cause = "несколько возможных пар подводов шахты"; break;
                case "eligible_pair_did_not_connect": cause = "подводы не образуют связный ход"; break;
                case "both_ports_already_have_continuations": cause = "подводы относятся к разным продолжениям"; break;
                default: cause = "не найдена общая подтверждённая шахта"; break;
            }
            string side;
            switch (failure.Side)
            {
                case TunnelFailureSide.From: side = ", со стороны начала"; break;
                case TunnelFailureSide.To: side = ", со стороны конца"; break;
                case TunnelFailureSide.Both: side = ", с обеих сторон"; break;
                default: side = ""; break;
            }
            TunnelHint joint = NearestJoint(failure);
            string nearest = joint == null ? "" : $" Ближайший стык: трассы ID {joint.RouteIds[0]} → ID {joint.RouteIds[1]}, {joint.MeasuredMm:0.##} мм.";
            string laneDetails = string.IsNullOrEmpty(failure.ReachableLaneDetails) ? "" : " " + failure.ReachableLaneDetails;
            return $"Ход не подтверждён, ID {failure.FromDeviceId} → ID {failure.ToDeviceId}{side}: {cause}.{nearest}{laneDetails}";
        }
    }

    /// <summary>
    /// Represents a single cable record extracted from Revit.
    /// Contains all properties required for exporting a cable journal.
    /// </summary>
    public class CableRecord
    {
        /// <summary>
        /// Floor number where the cable starts.
        /// </summary>
        public string StartLevel { get; set; }

        /// <summary>
        /// Starting point of the cable.
        /// </summary>
        public string StartPoint { get; set; }

        /// <summary>
        /// Floor number where the cable ends.
        /// </summary>
        public string EndLevel { get; set; }

        /// <summary>
        /// Ending point of the cable.
        /// </summary>
        public string EndPoint { get; set; }

        /// <summary>
        /// Cable type as defined in Revit.
        /// </summary>
        public string CableType { get; set; }

        /// <summary>
        /// Cable category (signal, power, etc.).
        /// </summary>
        public string CableCategory { get; set; }

        /// <summary>
        /// Purpose or functional designation of the cable line.
        /// </summary>
        public string Purpose { get; set; }

        /// <summary>
        /// Cable length in meters.
        /// </summary>
        public string Length { get; set; }

        public CableInstallationLengths InstallationLengths { get; set; }
        public double? RawLengthMeters { get; set; }
        public CableLengthRule? LengthRule { get; set; }
        public double CorrectionFactor { get; set; } = 1;
        public System.Collections.Generic.List<RouteTraceSegment> RouteTrace { get; set; }

        /// <summary>
        /// Indicates that the cable length was calculated using a fallback method
        /// instead of the primary route-based algorithm.
        /// </summary>
        public bool IsFallbackForLength { get; set; }

        public CableRouteStatus RouteStatus => RouteFailure != null ? CableRouteStatus.Unconfirmed :
            IsFallbackForLength ? CableRouteStatus.Fallback : CableRouteStatus.Confirmed;
        public string RouteFailureMessage => RouteFailure?.Message;
        internal PluginForRevit2022.Core.TunnelFailure RouteFailure { get; set; }

        /// <summary>
        /// Mapping between cable properties and Excel columns.
        /// </summary>
        public ExcelColumnMap ColumnMap { get; set; }
    }

}
