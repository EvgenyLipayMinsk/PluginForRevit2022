using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Mechanical;
using static PluginForRevit2022.Core.Piping.PipeGeometry;

namespace PluginForRevit2022.Core.Piping
{
    internal static class PipeBranchWalker
    {
        internal static BranchWalkResult Walk(MEPCurve start, double mainMinDnMm,
            OperationBudget budget = null, bool keepStartPipe = false, ISet<long> plannedHeads = null)
        {
            Document doc = start.Document;
            return BranchTopology.Walk(RevitIds.IdOf(start.Id), id =>
            {
                Element element = doc.GetElement(RevitIds.ToElementId(id));
                return element == null ? null : ReadNode(element, mainMinDnMm);
            }, budget == null ? (Func<bool>)null : () => budget.Expired, keepStartPipe, plannedHeads);
        }

        private static BranchNode ReadNode(Element element, double mainMinDnMm)
        {
            long id = RevitIds.IdOf(element.Id);
            if (IsCategory(element, BuiltInCategory.OST_Sprinklers))
                return new BranchNode(id, BranchNodeKind.Sprinkler, false, 0, false, NeighborIds(element));

            if (element is MEPCurve pipe && IsPipe(pipe))
            {
                double diameter = pipe.get_Parameter(BuiltInParameter.RBS_PIPE_DIAMETER_PARAM)?.AsDouble() ?? 0;
                if (PipeConnectionPlanner.IsMainDn(new PipeInfo { Radius = diameter / 2 }, mainMinDnMm))
                    return new BranchNode(id, BranchNodeKind.Main, false, 0, false);

                var curve = (pipe.Location as LocationCurve)?.Curve;
                bool horizontal = curve is Line line && Math.Abs(line.Direction.Z) < 0.05;
                var refs = PhysicalRefs(ManagerOf(pipe)).ToList();
                return new BranchNode(id, BranchNodeKind.Pipe, horizontal, ToMm(curve?.Length ?? 0),
                    refs.Any(x => x.Local.ConnectorType == ConnectorType.Curve),
                    refs.Select(x => RevitIds.IdOf(x.Remote.Owner.Id)).ToArray());
            }

            BranchNodeKind kind = BranchNodeKind.Other;
            bool junction = false;
            if (element is FamilyInstance fitting && IsCategory(fitting, BuiltInCategory.OST_PipeFitting))
            {
                var part = (fitting.MEPModel as MechanicalFitting)?.PartType;
                kind = part == PartType.Cap ? BranchNodeKind.Cap : BranchNodeKind.Fitting;
                junction = part == PartType.TapPerpendicular || part == PartType.TapAdjustable ||
                    part == PartType.SpudPerpendicular || part == PartType.SpudAdjustable ||
                    part == PartType.Tee || part == PartType.Cross;
            }
            return new BranchNode(id, kind, false, 0, junction, NeighborIds(element));
        }

        private static long[] NeighborIds(Element element) =>
            PhysicalRefs(ManagerOf(element)).Select(x => RevitIds.IdOf(x.Remote.Owner.Id)).ToArray();
    }
}
