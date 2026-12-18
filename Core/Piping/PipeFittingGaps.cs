using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Plumbing;
using static PluginForRevit2022.Core.Piping.PipeGeometry;

namespace PluginForRevit2022.Core.Piping
{
    /// <summary>
    /// Свободный патрубок соединительной детали или арматуры, или свободный конец трубы, который смотрит на такой патрубок.
    /// </summary>
    internal sealed class OpenPort
    {
        public Element Owner;
        public long Id;
        public XYZ Origin;
        /// <summary>Единичное направление наружу от элемента.</summary>
        public XYZ Out;
        public double Radius;
        public ElementId SystemType;
        /// <summary>Нормализованное значение и исходный текст параметра системы (см. PipeNetworkScope.MatchParameter).</summary>
        public string SystemValue, SystemText;
        public bool Editable;
        /// <summary>Конец трубы, если порт принадлежит трубе.</summary>
        public PipeEnd PipeEnd;
    }

    /// <summary>Пара соосных портов, смотрящих друг на друга: патрубок детали и патрубок детали или конец трубы.</summary>
    internal sealed class PortGap
    {
        public OpenPort From, To;
        public double GapMm;
        /// <summary>null — можно соединить; иначе причина пропуска.</summary>
        public string Problem;
    }

    internal static partial class PipeConnectionPlanner
    {
        /// <summary>Допуск соосности и встречного направления патрубков, градусы.</summary>
        private const double PortAngleDeg = 2;
        /// <summary>Наибольший зазор, при котором патрубки соединяются напрямую, мм.</summary>
        private const double TouchMaxMm = 3;

        /// <summary>Предел сбора кандидатов: больший из pipeGapMm и heightMaxMm.</summary>
        internal static double PortGapMm(double pipeGapMm, double heightMaxMm) => Math.Max(pipeGapMm, heightMaxMm);

        /// <summary>
        /// Предел зазора между патрубками зависит от направления оси: вертикаль (|u.Z| &gt; 0,7) — heightMaxMm
        /// (решение 2026-12-17: стояк 744 мм между двумя отводами не находился при pipeGapMm=300), иначе pipeGapMm.
        /// </summary>
        internal static double PortAxisLimitMm(double axisZ, double pipeGapMm, double heightMaxMm) =>
            Math.Abs(axisZ) > 0.7 ? heightMaxMm : pipeGapMm;

        /// <summary>
        /// Пары свободных патрубков деталей (и концов труб), которые смотрят друг на друга по одной оси: по вертикали не дальше
        /// heightMaxMm, в остальных направлениях не дальше pipeGapMm.
        /// Каждый порт входит не больше чем в одну пару; для каждой детали берётся ближайший встречный порт.
        /// </summary>
        internal static List<PortGap> FittingGaps(Document doc, PipeNetworkScope scope, double pipeGapMm, double heightMaxMm,
            OperationBudget budget)
        {
            var result = new List<PortGap>();
            var fittings = new List<OpenPort>();
            foreach (FamilyInstance owner in scope.OtherOwners.Concat(scope.ForeignFittings).OrderBy(x => RevitIds.IdOf(x.Id)))
            {
                if (budget?.Expired == true) return result;
                if (!IsPipeFitting(owner) && !IsCategory(owner, BuiltInCategory.OST_PipeAccessory)) continue;
                ElementId system = SystemTypeId(owner);
                string systemText = null;
                if (!string.IsNullOrWhiteSpace(scope.MatchParameter))
                    systemText = SprinklerTargetRules.Read(owner, scope.MatchParameter, "pipe_connections.system")?.Trim();
                foreach (Connector c in EndConnectors(owner))
                {
                    if (c.IsConnected || c.Shape != ConnectorProfileType.Round) continue;
                    ElementId type = system != ElementId.InvalidElementId ? system : c.MEPSystem?.GetTypeId() ?? ElementId.InvalidElementId;
                    if (!IsFireSystemType(doc, type)) continue;
                    fittings.Add(new OpenPort
                    {
                        Owner = owner, Id = RevitIds.IdOf(owner.Id), Origin = c.Origin, Out = c.CoordinateSystem.BasisZ.Normalize(),
                        Radius = c.Radius, SystemType = type, Editable = scope.IsEditable(owner),
                        SystemText = systemText, SystemValue = SprinklerTargetRules.Normalize(systemText),
                    });
                }
            }
            if (fittings.Count == 0) return result;

            double reach = FromMm(PortGapMm(pipeGapMm, heightMaxMm));
            var pipeEnds = scope.Pipes.Where(x => x.Fire).SelectMany(x => x.Ends).Where(e => e.Open)
                .Select(e => new OpenPort
                {
                    Owner = e.Pipe.Pipe, Id = e.Pipe.Id, Origin = e.Origin, Out = e.Out, Radius = e.Pipe.Radius,
                    SystemType = e.Pipe.SystemType, Editable = e.Pipe.Editable, PipeEnd = e,
                    SystemValue = e.Pipe.SystemValue, SystemText = e.Pipe.SystemText,
                }).ToList();
            var candidates = fittings.Concat(pipeEnds).ToList();
            double cos = Math.Cos(PortAngleDeg * Math.PI / 180);
            var pairs = new List<PortGap>();
            foreach (OpenPort from in fittings.Where(x => x.Editable))
            {
                if (budget?.Expired == true) return result;
                foreach (OpenPort to in candidates)
                {
                    if (ReferenceEquals(from, to) || to.Id == from.Id) continue;
                    // Две детали из выделения проверяем один раз: от меньшего id.
                    if (to.PipeEnd == null && to.Editable && to.Id < from.Id) continue;
                    XYZ d = to.Origin - from.Origin;
                    double length = d.GetLength();
                    if (length > reach) continue;
                    if (from.Out.DotProduct(to.Out) > -cos) continue;
                    if (length > AxisTolerance)
                    {
                        XYZ u = d / length;
                        if (from.Out.DotProduct(u) < cos || to.Out.DotProduct(u) > -cos) continue;
                        if (ToMm(length) > PortAxisLimitMm(u.Z, pipeGapMm, heightMaxMm)) continue;
                    }
                    string problem = null;
                    if (Math.Abs(from.Radius - to.Radius) > FromMm(0.25)) problem = "dn_mismatch";
                    else if (PipeConnectionMath.SameByValue(from.SystemValue, to.SystemValue) == false) problem = "other_system";
                    else if (PipeConnectionMath.SameByValue(from.SystemValue, to.SystemValue) == null &&
                        from.SystemType != to.SystemType && from.SystemType != ElementId.InvalidElementId &&
                        to.SystemType != ElementId.InvalidElementId) problem = "other_system";
                    else if (!from.Editable || !to.Editable) problem = "not_in_selection";
                    pairs.Add(new PortGap { From = from, To = to, GapMm = ToMm(length), Problem = problem });
                }
            }
            var used = new HashSet<OpenPort>();
            foreach (PortGap pair in pairs.OrderBy(x => x.Problem == null ? 0 : 1).ThenBy(x => x.GapMm).ThenBy(x => x.From.Id))
            {
                if (used.Contains(pair.From) || used.Contains(pair.To)) continue;
                used.Add(pair.From);
                used.Add(pair.To);
                result.Add(pair);
            }
            return result.OrderBy(x => x.From.Id).ThenBy(x => x.To.Id).ToList();
        }

        /// <summary>Соединения свободных патрубков деталей: прямой отрезок трубы между ними или прямое соединение вплотную.</summary>
        private static void PlanFittingGaps(Document doc, PipeNetworkScope scope, PipeConnectParams p, ConnectionPlan plan,
            HashSet<long> usedEnds, PipeType pipeType)
        {
            foreach (PortGap gap in FittingGaps(doc, scope, p.PipeGapMm, p.HeightMaxMm, plan.Budget))
            {
                if (plan.TimedOut) return;
                if (gap.To.PipeEnd != null && usedEnds.Contains(gap.To.PipeEnd.Key)) continue;
                var ids = new[] { gap.From.Id, gap.To.Id };
                if (gap.Problem != null)
                {
                    plan.Skipped.Add(new PlannedSkip
                    {
                        Reason = gap.Problem,
                        Ids = ids,
                        Message = gap.Problem == "dn_mismatch" ? "Патрубки смотрят друг на друга, но Ду различается."
                            : gap.Problem == "other_system" ? OtherSystemMessage(scope.MatchParameter, gap.From.SystemText, gap.To.SystemText,
                                PipeConnectionMath.SameByValue(gap.From.SystemValue, gap.To.SystemValue), "Патрубки относятся к разным типам систем.")
                            : "Второй элемент не в выделении.",
                    });
                    if (gap.To.PipeEnd != null) usedEnds.Add(gap.To.PipeEnd.Key);
                    continue;
                }
                if (plan.Actions.Count >= p.MaxConnections)
                {
                    plan.Remaining++;
                    plan.Skipped.Add(new PlannedSkip { Reason = "limit", Ids = ids, Message = "Достигнут maxConnections." });
                    continue;
                }
                // Короче минимальной трубы Revit (1/10 дюйма = 2,54 мм) отрезок не построить: такие патрубки соединяем напрямую.
                bool touching = gap.GapMm <= TouchMaxMm;
                if (!touching && pipeType != null && !SizeInSegment(doc, pipeType, gap.From.Radius * 2))
                {
                    plan.Skipped.Add(new PlannedSkip { Reason = "size_not_in_segment", Ids = ids, Message = "Ду патрубка отсутствует в сегменте типа трубы." });
                    continue;
                }
                var action = new PlannedAction
                {
                    Type = "fitting_gap",
                    Variant = touching ? "connect" : "pipe",
                    Primary = gap.From.Id,
                    Secondary = gap.To.Id,
                    SecondaryEnd = gap.To.PipeEnd?.Index ?? -1,
                    PointA = gap.From.Origin,
                    PointB = gap.To.Origin,
                    DnMm = ToMm(gap.From.Radius * 2),
                    GapMm = gap.GapMm,
                    Note = "fitting_gap",
                };
                action = SelectCheckedAction(doc, plan, action, pipeType, () => Enumerable.Empty<PlannedAction>());
                if (action == null) continue;
                plan.Actions.Add(action);
                if (gap.To.PipeEnd != null) usedEnds.Add(gap.To.PipeEnd.Key);
            }
        }
    }
}
