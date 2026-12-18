using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Plumbing;
using static PluginForRevit2022.Core.Piping.PipeGeometry;

namespace PluginForRevit2022.Core.Piping
{
    internal sealed class PipeConnectParams
    {
        public double PipeGapMm = 300, CornerMaxMm = 1000, LevelToleranceMm = 10, JogMaxMm = 300;
        /// <summary>Наибольшая разница высот ветки и магистрали для подъёма или опуска к магистрали.</summary>
        public double HeightMaxMm = 1500;
        public int MaxConnections = 100;
        /// <summary>Разрешить тройник в бок трубы большего Ду вне выделения (кнопка панели с предпросмотром). Для MCP выключено.</summary>
        public bool AllowUnselectedMain;
        /// <summary>
        /// Параметр экземпляра, по значению которого определяется система труб: равные непустые значения — одна система (даже при разных
        /// типах системы Revit), разные непустые — разные; при пустом значении или пустом параметре решает тип системы и сокращение.
        /// </summary>
        public string MatchParameter = "Комментарии";
    }

    internal sealed class SprinklerConnectParams
    {
        public double SearchMm = 1500, AlignMm = 50, ShiftMaxMm = 150, StubMaxMm = 300;
        /// <summary>Трубы больше этого Ду считаются магистралями: сплинклер идёт в них, только если рядом нет отвода.</summary>
        public double MainMinDnMm = 80;
        /// <summary>Свой отвод от магистрали к сплинклеру над ней: Ду ветки, высота её оси над коннектором, хвост под заглушку.</summary>
        public double BranchDnMm = 25, BranchRiseMm = 115, CapTailMm = 100, HeightMaxMm = 1500;
        public double UprightDropMm = 150, BranchRiseMinMm = 60, BranchLegMinMm = 200, OffsetMaxMm = 600;
        /// <summary>Ряд, отклонённый от перпендикуляра к магистрали не больше этого угла, врезается косо вдоль ряда без отвода (решение 2026-12-11).</summary>
        public double SlantMaxDeg = 15;
        /// <summary>Ороситель, у которого магистраль проходит рядом (перпендикуляр в пределах трубы не длиннее этого), получает свою врезку из неё, а не длинную ветку ряда (решение 2026-12-11). 0 — выключено.</summary>
        public double OwnTapMaxMm = 600;
        public string TapMode = "perpendicular", TapType;
        /// <summary>Строить свой отвод только после подтверждения проектировщиком расстановки сплинклеров.</summary>
        public bool ConfirmBranches;
        /// <summary>Гидравлическая таблица Ду проекта; null — Ду своего отвода берётся из BranchDnMm.</summary>
        public BranchSizingTable Sizing;
        /// <summary>Ряд: отклонение сплинклера от оси ряда в плане, наибольший шаг между соседними, разброс высот.</summary>
        public double RowToleranceMm = 50, RowGapMaxMm = 4000, RowHeightMaxMm = 1500;
        public int MaxConnections = 100;
        /// <summary>auto — как раньше; own_tap — у каждого оросителя своя врезка в магистраль, без рядов и чужих веток; row — только общие ветки рядов.</summary>
        public string ConnectMode = "auto";
        /// <summary>Режим отдельного оросителя (таблица правил по «Комментариям» кнопки панели); null — ConnectMode.</summary>
        public Func<Element, string> ModeOf;
        /// <summary>Ручное указание цели: подключать только к этим трубам (выделенные трубы и targetIds). Пусто — без ограничения.</summary>
        public HashSet<long> TargetIds = new HashSet<long>();
        /// <summary>Параметры, значения которых у оросителя и трубы должны совпадать (правило 2026-12-17: по «Комментариям»).</summary>
        public List<string> MatchParameters = new List<string> { "Комментарии" };
        /// <summary>
        /// Панель с предпросмотром: действия с несовпавшим параметром остаются в плане (галочка снята) и записываются только после явной отметки.
        /// Без предпросмотра и в MCP они не записываются, если ороситель не назван в ConfirmRuleMismatch.
        /// </summary>
        public bool RuleMismatchInPlan;
        public HashSet<long> ConfirmRuleMismatch = new HashSet<long>();
    }

    /// <summary>Одно запланированное действие. Элементы заданы идентификаторами: исполнитель берёт живые объекты заново.</summary>
    internal sealed class PlannedAction
    {
        /// <summary>drop, side_branch, stub_extend, coaxial_join, tee, elbow_corner, jog.</summary>
        public string Type;
        /// <summary>Подвид: tee|takeoff, straight|elbow.</summary>
        public string Variant;
        /// <summary>Основной элемент: труба или сплинклер.</summary>
        public long Primary;
        public int PrimaryEnd = -1;
        public long Secondary;
        public int SecondaryEnd = -1;
        public long Cap;
        public XYZ PointA, PointB;
        public double DnMm;
        public double GapMm, LateralMm, DeviationMm;
        public bool Transition;
        // Сдвиг ветки перед опуском.
        public long ShiftBranch, ShiftFitting, ShiftCap;
        public XYZ ShiftVector;
        public string Note;
        // Геометрия новой ветки: PointB на оси магистрали, Bend на оси ряда при повороте, PointA на конце хвоста.
        public XYZ Bend;
        public double BranchZ, BendAngleDeg;
        public long[] Members;
        public long[] OffsetMembers;
        public bool Upright;
        public FamilySymbol TapSymbol;
        public List<object> PlannedClashes;
        public int ClashRank;
        /// <summary>Ранг 2 только из-за зазора: настоящего пересечения тел нет.</summary>
        public bool ClashClearanceOnly;
        public double? DropTiltMm;
        public long[] OpenEnds;
        public List<PlannedAction> AlternativeHeights;
        /// <summary>Тройник или врезка в магистраль вне выделения: магистраль будет изменена.</summary>
        public bool OutsideMain;
        /// <summary>Несовпадение отбора по параметру: ороситель подключается к трубе с другим значением. null — совпадает.</summary>
        public string RuleMismatchText;
        /// <summary>Перед соединением меньшая сторона получает тип системы большей (null — выравнивание не нужно).</summary>
        public SystemChange SystemChange;
        public bool HasShift => ShiftBranch != 0;
        public PlannedAction Copy() => (PlannedAction)MemberwiseClone();
    }

    internal sealed class PlannedSkip
    {
        public string Reason;
        public IReadOnlyList<long> Ids;
        public string Message;
        public List<object> Clashes;
        public IReadOnlyList<string> Systems;
    }

    internal sealed class ConnectionPlan
    {
        public List<PlannedAction> Actions = new List<PlannedAction>();
        public List<PlannedSkip> Skipped = new List<PlannedSkip>();
        public List<PlannedSkip> SkippedRows = new List<PlannedSkip>();
        public int Remaining;
        public Core.Clashes.ObstacleIndex Obstacles;
        public readonly List<Core.Clashes.ObstacleIndex> BranchIndexes = new List<Core.Clashes.ObstacleIndex>();
        public ClashExecutionOptions ClashOptions;
        public OperationBudget Budget;
        public bool TimedOut => Budget?.Expired == true;
        public bool Verbose;
        public List<PipeConnectionPlanner.VariantCheck> VariantChecks = new List<PipeConnectionPlanner.VariantCheck>();
        public Dictionary<PlannedAction, List<PipeConnectionPlanner.PlannedPart>> RouteParts = new Dictionary<PlannedAction, List<PipeConnectionPlanner.PlannedPart>>();
        public List<PlannedAction> TemporaryActions = new List<PlannedAction>();
        public List<object> ClashVariantTried = new List<object>();
        public List<string> Warnings = new List<string>();
    }

    internal sealed class EndMatch
    {
        /// <summary>coaxial_gap, end_to_side, corner, parallel_offset.</summary>
        public string Class;
        public PipeInfo Target;
        public PipeEnd TargetEnd;
        public double GapMm, LateralMm, SkewMm, AngleDeg, Score;
        public bool SameSystem;
        /// <summary>true — система определена совпавшим значением параметра, false — различием значений, null — типом системы.</summary>
        public bool? ByValue;
    }

    /// <summary>Ветка над или под магистралью: в плане конец ветки упирается в ось магистрали.</summary>
    internal sealed class RiserMatch
    {
        public PipeInfo Main;
        /// <summary>Точка на оси магистрали под (над) продолженной осью ветки.</summary>
        public XYZ Point;
        public double PlanMm, RiseMm, Score;
        public bool SameSystem = true;
        public bool? ByValue;
    }

    internal sealed class RoutingInfo
    {
        public bool Elbow, Junction, Union, Transition;
        public PreferredJunctionType PreferredJunction;
    }

    /// <summary>Строит план соединений как данные. Модель не меняет.</summary>
    internal static partial class PipeConnectionPlanner
    {
        private const double AmbiguityRatio = 0.2;
        private const double SlantAngleToleranceDeg = 0.05;
        private const double RowVerticalDropToleranceMm = 1;
        private static readonly double[] StandardElbowAngles = { 30, 45, 60, 90 };

        // ---- Классификация открытого конца трубы относительно другой трубы (чистая геометрия) ----

        internal static EndMatch Evaluate(PipeEnd e, PipeInfo q, double gapLimitMm, double cornerMaxMm, double jogMaxMm, double levelTolMm)
        {
            XYZ u = e.Out, origin = e.Origin;
            double sin = u.CrossProduct(q.Dir).GetLength();
            double angle = Math.Asin(Math.Min(1, sin)) * 180 / Math.PI;
            bool? byValue = ByValue(e.Pipe, q);
            bool same = SameSystem(e.Pipe, q);

            if (sin < 1e-3)
            {
                EndMatch best = null;
                foreach (PipeEnd qe in q.Ends)
                {
                    if (!qe.Open || qe.Out.DotProduct(u) > -0.999) continue;
                    XYZ v = qe.Origin - origin;
                    double g = v.DotProduct(u);
                    double gMm = ToMm(g), latMm = ToMm((v - u * g).GetLength());
                    if (gMm < -1 || gMm > gapLimitMm) continue;
                    string cls = latMm <= 1 ? "coaxial_gap" : latMm <= jogMaxMm ? "parallel_offset" : null;
                    if (cls == null) continue;
                    double score = gMm + 2 * latMm;
                    if (best == null || score < best.Score)
                        best = new EndMatch { Class = cls, Target = q, TargetEnd = qe, GapMm = gMm, LateralMm = latMm, AngleDeg = angle, Score = score, SameSystem = same, ByValue = byValue };
                }
                return best;
            }
            if (sin < 0.5) return null;
            if (!LineLine(origin, u, q.A, q.Dir, out double t1, out double t2)) return null;
            XYZ x1 = origin + u * t1, x2 = q.A + q.Dir * t2;
            double skew = ToMm(x1.DistanceTo(x2));
            if (skew > levelTolMm) return null;
            double t1Mm = ToMm(t1);

            EndMatch corner = null;
            foreach (PipeEnd qe in q.Ends)
            {
                if (!qe.Open) continue;
                double dq = ToMm(qe.Origin.DistanceTo(x2));
                if (Math.Abs(t1Mm) > cornerMaxMm || dq > cornerMaxMm) continue;
                double score = Math.Abs(t1Mm) + dq;
                if (corner == null || score < corner.Score)
                    corner = new EndMatch { Class = "corner", Target = q, TargetEnd = qe, GapMm = Math.Abs(t1Mm), LateralMm = dq, SkewMm = skew, AngleDeg = angle, Score = score, SameSystem = same, ByValue = byValue };
            }
            if (corner != null) return corner;

            double margin = Math.Max(q.Radius, e.Pipe.Radius);
            if (t1Mm >= -1 && t1Mm <= gapLimitMm && t2 >= margin && t2 <= q.Length - margin)
                return new EndMatch { Class = "end_to_side", Target = q, GapMm = Math.Max(0, t1Mm), SkewMm = skew, AngleDeg = angle, Score = Math.Max(0, t1Mm) + skew, SameSystem = same, ByValue = byValue };
            return null;
        }

        /// <summary>Ближайшие кандидаты для конца: лучший и второй по оценке среди разных труб.</summary>
        internal static List<EndMatch> Matches(PipeEnd e, IEnumerable<PipeInfo> pool, double gapLimitMm, double cornerMaxMm, double jogMaxMm, double levelTolMm)
        {
            var result = new List<EndMatch>();
            double reach = Math.Max(Math.Max(gapLimitMm, cornerMaxMm), jogMaxMm) / MmPerFoot;
            foreach (PipeInfo q in pool)
            {
                if (q == e.Pipe || !q.Fire) continue;
                // Быстрая отсечка по сфере вокруг оси кандидата.
                if (e.Origin.DistanceTo(q.Mid) > q.Length / 2 + reach + q.Radius) continue;
                EndMatch m = Evaluate(e, q, gapLimitMm, cornerMaxMm, jogMaxMm, levelTolMm);
                if (m != null) result.Add(m);
            }
            return result.OrderBy(m => m.Score).ThenBy(m => m.Target.Id).ToList();
        }

        // ---- Ветка и магистраль на разных высотах ----

        /// <summary>Магистраль по порогу: Ду трубы больше mainMinDnMm. Нужен, когда сравнить не с чем.</summary>
        internal static bool IsMainDn(PipeInfo pipe, double mainMinDnMm) => ToMm(pipe.Radius * 2) > mainMinDnMm + 0.5;

        /// <summary>Магистраль крупнее ветки: диаметр больше хотя бы на полмиллиметра.</summary>
        internal static bool IsLarger(PipeInfo main, PipeInfo branch) => main.Radius - branch.Radius > 0.25 / MmPerFoot;

        /// <summary>
        /// Конец горизонтальной ветки и горизонтальная магистраль большего диаметра той же системы.
        /// Проверка в плане: продолженная ось ветки пересекает ось магистрали не дальше planGapMm от её стенки.
        /// По высоте ветка выше или ниже магистрали больше чем на levelTolMm и не больше heightMaxMm.
        /// </summary>
        internal static RiserMatch EvaluateRiser(PipeEnd e, PipeInfo q, double planGapMm, double levelTolMm, double heightMaxMm,
            bool anySystem = false)
        {
            PipeInfo b = e.Pipe;
            if (q == b || !q.Fire || !IsLarger(q, b)) return null;
            if (Math.Abs(b.Dir.Z) > 0.05 || Math.Abs(q.Dir.Z) > 0.05) return null;
            bool sameSystem = SameSystem(b, q);
            if (!sameSystem && !anySystem) return null;
            XYZ u = Horizontal(e.Out), qd = Horizontal(q.Dir);
            if (u.GetLength() < 1e-6 || qd.GetLength() < 1e-6) return null;
            u = u.Normalize();
            qd = qd.Normalize();
            double cross = u.X * qd.Y - u.Y * qd.X;
            if (Math.Abs(cross) < 0.5) return null;
            XYZ w = Horizontal(q.A) - Horizontal(e.Origin);
            double t1 = (w.X * qd.Y - w.Y * qd.X) / cross;
            double t2 = (w.X * u.Y - w.Y * u.X) / cross;
            double t1Mm = ToMm(t1), qrMm = ToMm(q.Radius);
            // Конец может не доходить до магистрали или заходить за её ось, но ветка после укорочения должна остаться.
            if (t1Mm > planGapMm + qrMm || t1Mm < -planGapMm || -t1 >= b.Length - FromMm(50)) return null;
            double horizontalLength = Horizontal(q.B - q.A).GetLength();
            if (t2 < q.Radius || t2 > horizontalLength - q.Radius) return null;
            XYZ point = q.A + (q.B - q.A) * (t2 / horizontalLength);
            double riseMm = ToMm(e.Origin.Z - point.Z);
            if (Math.Abs(riseMm) <= levelTolMm || Math.Abs(riseMm) > heightMaxMm) return null;
            return new RiserMatch
            {
                Main = q, Point = point, PlanMm = t1Mm, RiseMm = riseMm, Score = Math.Abs(t1Mm) + 0.25 * Math.Abs(riseMm),
                SameSystem = sameSystem, ByValue = ByValue(b, q),
            };
        }

        /// <summary>Магистрали той же системы. Есть совпавшие по значению параметра — остаются только они (пустое значение не создаёт неоднозначность).</summary>
        internal static List<RiserMatch> RiserMatches(PipeEnd e, IEnumerable<PipeInfo> pool, double planGapMm, double levelTolMm, double heightMaxMm)
        {
            var list = pool.Select(q => EvaluateRiser(e, q, planGapMm, levelTolMm, heightMaxMm)).Where(m => m != null).ToList();
            if (list.Any(m => m.ByValue == true)) list = list.Where(m => m.ByValue == true).ToList();
            return list.OrderBy(m => m.Score).ThenBy(m => m.Main.Id).ToList();
        }

        /// <summary>Ближайшая магистраль, подходящая по геометрии, но другой системы (для причины other_system вместо no_candidate).</summary>
        internal static RiserMatch ForeignRiser(PipeEnd e, IEnumerable<PipeInfo> pool, double planGapMm, double levelTolMm, double heightMaxMm) =>
            pool.Select(q => EvaluateRiser(e, q, planGapMm, levelTolMm, heightMaxMm, anySystem: true)).Where(m => m != null && !m.SameSystem)
                .OrderBy(m => m.Score).ThenBy(m => m.Main.Id).FirstOrDefault();

        /// <summary>Текст отказа по системе: различие значений параметра или общее сообщение о другой системе.</summary>
        internal static string OtherSystemMessage(string parameter, string textA, string textB, bool? byValue, string generic) =>
            byValue == false ? $"Параметр «{parameter}» различается: «{textA}» и «{textB}»." : generic;

        /// <summary>
        /// Ветка уже питается от трубы большего диаметра: обходим соединённые элементы.
        /// Такую ветку к другой магистрали не подключаем, иначе получится кольцо. Слишком большая сеть считается питаемой.
        /// </summary>
        internal static bool FedFromLarger(PipeInfo branch, int limit = 500, OperationBudget budget = null)
        {
            var seen = new HashSet<long> { branch.Id };
            var queue = new Queue<Element>();
            queue.Enqueue(branch.Pipe);
            while (queue.Count > 0 && budget?.Expired != true)
            {
                Element element = queue.Dequeue();
                foreach (var pair in PhysicalRefs(ManagerOf(element)))
                {
                    Element other = pair.Remote.Owner;
                    if (other == null || !seen.Add(RevitIds.IdOf(other.Id))) continue;
                    if (seen.Count > limit) return true;
                    if (other is MEPCurve pipe && IsPipe(other) &&
                        (pipe.get_Parameter(BuiltInParameter.RBS_PIPE_DIAMETER_PARAM)?.AsDouble() ?? 0) / 2 - branch.Radius > 0.25 / MmPerFoot)
                        return true;
                    queue.Enqueue(other);
                }
            }
            return false;
        }

        private static bool IsAmbiguous(IList<EndMatch> sorted) =>
            sorted.Count >= 2 && sorted[1].Score - sorted[0].Score <= AmbiguityRatio * sorted[1].Score;

        // ---- Типы труб и настройки маршрутизации ----

        internal static RoutingInfo RoutingOf(PipeType type)
        {
            RoutingPreferenceManager manager = type.RoutingPreferenceManager;
            return new RoutingInfo
            {
                Elbow = manager.GetNumberOfRules(RoutingPreferenceRuleGroupType.Elbows) > 0,
                Junction = manager.GetNumberOfRules(RoutingPreferenceRuleGroupType.Junctions) > 0,
                Union = manager.GetNumberOfRules(RoutingPreferenceRuleGroupType.Unions) > 0,
                Transition = manager.GetNumberOfRules(RoutingPreferenceRuleGroupType.Transitions) > 0,
                PreferredJunction = manager.PreferredJunctionType,
            };
        }

        /// <summary>Есть ли диаметр (в футах) в сегментах типа трубы.</summary>
        internal static bool SizeInSegment(Document doc, PipeType type, double diameterFeet)
        {
            RoutingPreferenceManager manager = type.RoutingPreferenceManager;
            int count = manager.GetNumberOfRules(RoutingPreferenceRuleGroupType.Segments);
            for (int i = 0; i < count; i++)
            {
                RoutingPreferenceRule rule = manager.GetRule(RoutingPreferenceRuleGroupType.Segments, i);
                var segment = doc.GetElement(rule.MEPPartId) as PipeSegment;
                if (segment == null) continue;
                foreach (MEPSize size in segment.GetSizes())
                    if (Math.Abs(size.NominalDiameter - diameterFeet) < 0.5 / MmPerFoot) return true;
            }
            return false;
        }

        private static PipeType TypeOf(Document doc, PipeInfo pipe) => doc.GetElement(pipe.Pipe.GetTypeId()) as PipeType;

        // ---- Труба с трубой ----

        internal static ConnectionPlan PlanPipes(Document doc, PipeNetworkScope scope, PipeConnectParams p,
            Core.Clashes.ObstacleIndex obstacles = null, ClashExecutionOptions clashes = null, OperationBudget budget = null, bool verbose = false,
            PipeType pipeType = null)
        {
            var plan = new ConnectionPlan { Obstacles = obstacles, ClashOptions = clashes ?? new ClashExecutionOptions(), Budget = budget, Verbose = verbose };
            var used = new HashSet<long>();
            // Сначала свободные патрубки деталей: конец трубы, который смотрит на патрубок, иначе ушёл бы в no_candidate.
            PlanFittingGaps(doc, scope, p, plan, used, pipeType);
            var routing = new Dictionary<long, RoutingInfo>();
            RoutingInfo Route(PipeInfo pipe)
            {
                PipeType type = TypeOf(doc, pipe);
                long key = type == null ? 0 : RevitIds.IdOf(type.Id);
                if (!routing.TryGetValue(key, out RoutingInfo info))
                    routing[key] = info = type == null ? new RoutingInfo() : RoutingOf(type);
                return info;
            }

            // Концы с заглушкой проверяем только на подключение ветки к магистрали на другой высоте.
            var ends = scope.Pipes.Where(x => x.Fire && x.Editable).SelectMany(x => x.Ends)
                .Where(x => x.Open || Math.Abs(x.Pipe.Dir.Z) <= 0.05)
                .OrderBy(x => x.Pipe.Id).ThenBy(x => x.Index).ToList();
            var fed = new Dictionary<long, bool>();
            foreach (PipeEnd e in ends)
            {
                if (plan.TimedOut) break;
                if (plan.TimedOut) break;
                if (used.Contains(e.Key)) continue;
                double reach = FromMm(Math.Max(Math.Max(p.PipeGapMm, p.CornerMaxMm), p.JogMaxMm));
                var all = e.Open ? Matches(e, scope.Near(e.Origin, reach).TakeWhile(q => !plan.TimedOut).Where(q => scope.MatchesLevel(e.Pipe.Level, q)), p.PipeGapMm, p.CornerMaxMm, p.JogMaxMm, p.LevelToleranceMm) : new List<EndMatch>();
                if (plan.TimedOut) break;
                var same = all.Where(x => x.SameSystem).ToList();
                // Есть совпавшие по значению параметра — остальные не конкурируют (труба с пустым значением не делает выбор неоднозначным).
                if (same.Any(x => x.ByValue == true)) same = same.Where(x => x.ByValue == true).ToList();
                if (same.Count == 0)
                {
                    string riserSkip = TryRiser(doc, scope, e, p, plan, used, fed, Route);
                    if (plan.TimedOut) break;
                    if (riserSkip != null || !e.Open) continue;
                }
                if (same.Count == 0)
                {
                    if (all.Count == 0)
                    {
                        PlannedSkip foreign = ForeignRiserSkip(scope, e, p, plan, fed);
                        plan.Skipped.Add(foreign ?? new PlannedSkip { Reason = "no_candidate", Ids = new[] { e.Pipe.Id }, Message = "Рядом нет подходящей трубы." });
                    }
                    else
                        plan.Skipped.Add(new PlannedSkip
                        {
                            Reason = "other_system",
                            Ids = new[] { e.Pipe.Id, all[0].Target.Id },
                            Message = OtherSystemMessage(scope.MatchParameter, e.Pipe.SystemText, all[0].Target.SystemText, all[0].ByValue,
                                "Ближайшая труба относится к другой системе."),
                        });
                    continue;
                }
                if (IsAmbiguous(same))
                {
                    plan.Skipped.Add(new PlannedSkip { Reason = "ambiguous", Ids = new[] { e.Pipe.Id, same[0].Target.Id, same[1].Target.Id }, Message = "Два близких кандидата." });
                    continue;
                }

                EndMatch m = same[0];
                var ids = new[] { e.Pipe.Id, m.Target.Id };
                bool outsideMain = false;
                if (!m.Target.Editable)
                {
                    // Только тройник в бок трубы большего Ду; торцы, углы, сдвиги и вставки вне выделения запрещены.
                    if (!(p.AllowUnselectedMain && m.Class == "end_to_side" && IsLarger(m.Target, e.Pipe)))
                    {
                        plan.Skipped.Add(new PlannedSkip { Reason = "not_in_selection", Ids = ids, Message = "Вторая труба не в выделении." });
                        continue;
                    }
                    List<string> access = ModelEditAccess.Check(doc, new[] { RevitIds.ToElementId(m.Target.Id) });
                    if (access.Count != 0)
                    {
                        plan.Skipped.Add(new PlannedSkip { Reason = "edit_access", Ids = ids, Message = string.Join(" ", access) });
                        continue;
                    }
                    outsideMain = true;
                }
                if (plan.Actions.Count >= p.MaxConnections)
                {
                    plan.Remaining++;
                    plan.Skipped.Add(new PlannedSkip { Reason = "limit", Ids = ids, Message = "Достигнут maxConnections." });
                    continue;
                }

                PlannedAction action = BuildPipeJoin(e, m, Route, out string skip);
                if (action == null)
                {
                    plan.Skipped.Add(new PlannedSkip { Reason = skip, Ids = ids, Message = "Для сопряжения нет подходящего правила или размера." });
                    continue;
                }
                action.OutsideMain = outsideMain;
                action = SelectCheckedAction(doc, plan, action, TypeOf(doc, e.Pipe), () => same.Skip(1)
                    .Where(x => x.Target.Editable && (x.TargetEnd == null || !used.Contains(x.TargetEnd.Key)))
                    .Select(x => BuildPipeJoin(e, x, Route, out _)));
                if (action == null) continue;
                plan.Actions.Add(action);
                used.Add(e.Key);
                if (action.SecondaryEnd >= 0) used.Add(action.Secondary * 2 + action.SecondaryEnd);
            }
            if (!plan.TimedOut) SystemTypeAlignment.PlanAll(doc, scope, plan);
            RecordTimeout(plan, ends.Where(x => !used.Contains(x.Key)).Select(x => x.Pipe.Id));
            SummarizeVariants(plan);
            return plan;
        }

        /// <summary>
        /// Свободный открытый конец ветки, у которой подходящая по геометрии магистраль есть, но другой системы: other_system с id магистрали.
        /// null — такой магистрали нет, ветка уже питается от большей трубы или конец не подходит.
        /// </summary>
        private static PlannedSkip ForeignRiserSkip(PipeNetworkScope scope, PipeEnd e, PipeConnectParams p, ConnectionPlan plan, Dictionary<long, bool> fed)
        {
            if (!e.Open || Math.Abs(e.Pipe.Dir.Z) > 0.05) return null;
            double reach = FromMm(p.PipeGapMm) + 2;
            RiserMatch foreign = ForeignRiser(e, scope.Near(e.Origin, reach).TakeWhile(q => !plan.TimedOut)
                .Where(q => scope.MatchesLevel(e.Pipe.Level, q)), p.PipeGapMm, p.LevelToleranceMm, p.HeightMaxMm);
            if (plan.TimedOut || foreign == null) return null;
            if (!fed.TryGetValue(e.Pipe.Id, out bool isFed)) fed[e.Pipe.Id] = isFed = FedFromLarger(e.Pipe, budget: plan.Budget);
            if (isFed) return null;
            return new PlannedSkip
            {
                Reason = "other_system",
                Ids = new[] { e.Pipe.Id, foreign.Main.Id },
                Message = OtherSystemMessage(scope.MatchParameter, e.Pipe.SystemText, foreign.Main.SystemText, foreign.ByValue,
                    "Рядом есть магистраль для подключения ветки, но она относится к другой системе."),
            };
        }

        private static PlannedAction BuildPipeJoin(PipeEnd e, EndMatch m, Func<PipeInfo, RoutingInfo> route, out string skip)
        {
            PlannedAction action = null;
            skip = null;
            RoutingInfo hostRoute = route(m.Target);
            RoutingInfo ownRoute = route(e.Pipe);
            switch (m.Class)
            {
                case "coaxial_gap":
                    bool differ = Math.Abs(e.Pipe.Radius - m.Target.Radius) > 0.5 / MmPerFoot / 2;
                    if (differ ? !(ownRoute.Transition) : !(ownRoute.Union)) skip = "no_routing_fitting";
                    else action = new PlannedAction { Type = "coaxial_join", Transition = differ };
                    break;
                case "end_to_side":
                    if (!hostRoute.Junction) skip = "no_routing_fitting";
                    else action = new PlannedAction { Type = "tee", Variant = hostRoute.PreferredJunction == PreferredJunctionType.Tap ? "takeoff" : "tee" };
                    break;
                case "corner":
                    if (!ownRoute.Elbow) skip = "no_routing_fitting";
                    else action = new PlannedAction { Type = "elbow_corner" };
                    break;
                default:
                    if (!ownRoute.Elbow) skip = "no_routing_fitting";
                    else if (Math.Abs(e.Pipe.Radius - m.Target.Radius) > 0.5 / MmPerFoot / 2) skip = "dn_mismatch";
                    else action = new PlannedAction { Type = "jog" };
                    break;
            }
            if (action == null) return null;
            action.Primary = e.Pipe.Id;
            action.PrimaryEnd = e.Index;
            action.Secondary = m.Target.Id;
            action.SecondaryEnd = m.TargetEnd?.Index ?? -1;
            action.PointA = e.Origin;
            action.PointB = m.TargetEnd?.Origin;
            action.DnMm = e.Pipe.Radius * 2 * MmPerFoot;
            action.GapMm = m.GapMm;
            action.LateralMm = m.LateralMm;
            action.Note = m.Class;
            return action;
        }

        /// <summary>
        /// Подключение конца ветки к магистрали на другой высоте: отвод, вертикальная труба, врезка или тройник.
        /// Возвращает "planned", причину пропуска или null, если кандидата нет.
        /// </summary>
        private static string TryRiser(Document doc, PipeNetworkScope scope, PipeEnd e, PipeConnectParams p, ConnectionPlan plan,
            HashSet<long> used, Dictionary<long, bool> fed, Func<PipeInfo, RoutingInfo> route)
        {
            if (Math.Abs(e.Pipe.Dir.Z) > 0.05) return null;
            double reach = FromMm(p.PipeGapMm) + 2;
            var matches = RiserMatches(e, scope.Near(e.Origin, reach).TakeWhile(q => !plan.TimedOut).Where(q => scope.MatchesLevel(e.Pipe.Level, q)), p.PipeGapMm, p.LevelToleranceMm, p.HeightMaxMm);
            if (plan.TimedOut || matches.Count == 0) return null;
            // Обход коннекторов дорогой: заглушку ищем только при найденной магистрали.
            Element cap = null;
            if (!e.Open)
            {
                cap = PipeNetworkScope.CapAt(e.Pipe, e.Index);
                if (cap == null) return null;
            }
            if (!fed.TryGetValue(e.Pipe.Id, out bool isFed)) fed[e.Pipe.Id] = isFed = FedFromLarger(e.Pipe, budget: plan.Budget);
            // Ветка уже подключена к магистрали: заглушка на её конце штатная, открытый конец разбирают другие правила.
            if (isFed) return null;

            RiserMatch m = matches[0];
            var ids = new[] { e.Pipe.Id, m.Main.Id };
            string skip = null, message = null;
            if (matches.Count >= 2 && matches[1].Main != m.Main && matches[1].Score - m.Score <= AmbiguityRatio * matches[1].Score)
            { skip = "ambiguous"; message = "Две магистрали на близком расстоянии."; ids = new[] { e.Pipe.Id, m.Main.Id, matches[1].Main.Id }; }
            else if (plan.Actions.Count >= p.MaxConnections) { skip = "limit"; message = "Достигнут maxConnections."; plan.Remaining++; }
            RoutingInfo hostRoute = route(m.Main), ownRoute = route(e.Pipe);
            string variant = hostRoute.PreferredJunction == PreferredJunctionType.Tap ? "takeoff" : "tee";
            if (skip == null && (!hostRoute.Junction || !ownRoute.Elbow)) { skip = "no_routing_fitting"; message = "В настройках типа трубы нет отвода или врезки (тройника)."; }
            if (skip == null && variant == "tee" && !m.Main.Editable)
            {
                if (!p.AllowUnselectedMain) { skip = "not_in_selection"; message = "Врезка тройником разбивает магистраль вне выделения."; }
                else
                {
                    List<string> access = ModelEditAccess.Check(doc, new[] { RevitIds.ToElementId(m.Main.Id) });
                    if (access.Count != 0) { skip = "edit_access"; message = string.Join(" ", access); }
                }
            }
            if (skip == null && Math.Abs(m.RiseMm) < ToMm(m.Main.Radius + e.Pipe.Radius) + 50)
            { skip = "no_vertical_room"; message = "Ветка слишком близко по высоте к магистрали для отвода и врезки."; }
            if (skip != null)
            {
                plan.Skipped.Add(new PlannedSkip { Reason = skip, Ids = ids, Message = message });
                used.Add(e.Key);
                return skip;
            }
            PlannedAction BuildRiser(RiserMatch option, string junction) => new PlannedAction
            {
                Type = "riser_to_main",
                Variant = junction,
                Primary = e.Pipe.Id,
                PrimaryEnd = e.Index,
                Secondary = option.Main.Id,
                Cap = cap == null ? 0 : RevitIds.IdOf(cap.Id),
                PointA = e.Origin,
                PointB = option.Point,
                DnMm = e.Pipe.Radius * 2 * MmPerFoot,
                GapMm = option.PlanMm,
                DeviationMm = option.RiseMm,
                Note = option.RiseMm > 0 ? "branch_above_main" : "branch_below_main",
                OutsideMain = !option.Main.Editable,
            };
            IEnumerable<PlannedAction> OtherRisers()
            {
                foreach (RiserMatch option in matches.Skip(1))
                {
                    RoutingInfo routing = route(option.Main);
                    bool takeoff = routing.PreferredJunction == PreferredJunctionType.Tap;
                    // Запасную магистраль вне выделения сами не подставляем: разрешена только однозначно найденная.
                    if (!routing.Junction || (!takeoff && !option.Main.Editable) ||
                        Math.Abs(option.RiseMm) < ToMm(option.Main.Radius + e.Pipe.Radius) + 50) continue;
                    yield return BuildRiser(option, takeoff ? "takeoff" : "tee");
                }
            }

            var chosen = SelectCheckedAction(doc, plan, BuildRiser(m, variant), TypeOf(doc, e.Pipe), OtherRisers);
            if (chosen != null) plan.Actions.Add(chosen);
            used.Add(e.Key);
            return "planned";
        }

        // ---- Сплинклеры ----

        internal static ConnectionPlan PlanSprinklers(Document doc, PipeNetworkScope scope, SprinklerConnectParams p, PipeType pipeType,
            Core.Clashes.ObstacleIndex obstacles = null, ClashExecutionOptions clashes = null, OperationBudget budget = null, bool verbose = false)
        {
            var plan = new ConnectionPlan { Obstacles = obstacles, ClashOptions = clashes ?? new ClashExecutionOptions(), Budget = budget, Verbose = verbose };
            var rules = new SprinklerTargetRules(p.TargetIds, p.MatchParameters);
            FamilySymbol tap = plan.TimedOut ? null : ResolveTap(doc, pipeType, p.TapType, plan);
            var usedStubs = new HashSet<long>();
            var lockedBranches = new HashSet<long>();
            var usedEnds = new HashSet<long>();
            double minRise = 10.0 / MmPerFoot;
            var sizeCache = new Dictionary<long, bool>();
            var connectedTypes = scope.HasSystemFilter ? new HashSet<ElementId>() : ConnectedSprinklerTypes(doc, scope, plan);

            var connected = new HashSet<long>();
            var sprinklerIds = new HashSet<long>(scope.Sprinklers.Select(x => RevitIds.IdOf(x.Id)));
            // Ороситель, у которого подходящая по системе труба отброшена только из-за параметра отбора (не из-за targetIds).
            var parameterMissed = new HashSet<long>();

            // Один проход по оросителям. relaxed: параметр отбора не проверяется (второй проход для оросителей, пропущенных rule_mismatch).
            void Pass(IEnumerable<FamilyInstance> sprinklers, bool relaxed)
            {
                // Сплинклеры без отвода рядом: после обхода собираем их в ряды к магистрали (свой отвод).
                var orphans = new List<SprinklerPoint>();
                var sideRunCandidates = new List<SprinklerPoint>();
                var deferred = new Dictionary<long, (PlannedAction Action, PlannedSkip Skip)>();
                foreach (FamilyInstance spr in sprinklers)
                {
                    if (plan.TimedOut) break;
                    Connector conn = EndConnectors(spr).FirstOrDefault(c => !c.IsConnected && c.Domain == Domain.DomainPiping);
                    long sprId = RevitIds.IdOf(spr.Id);
                    if (conn == null) { connected.Add(sprId); continue; }
                    XYZ s = conn.Origin;
                    XYZ d = conn.CoordinateSystem.BasisZ.Normalize();
                    if (conn.Shape != ConnectorProfileType.Round)
                    {
                        plan.Skipped.Add(new PlannedSkip { Reason = "no_candidate", Ids = new[] { sprId }, Message = "Коннектор сплинклера не круглый." });
                        continue;
                    }
                    double dn = conn.Radius * 2;
                    long sizeKey = (long)Math.Round(ToMm(dn) * 10, MidpointRounding.AwayFromZero);
                    if (!sizeCache.TryGetValue(sizeKey, out bool sizeOk)) sizeCache[sizeKey] = sizeOk = SizeInSegment(doc, pipeType, dn);
                    if (!sizeOk)
                    {
                        plan.Skipped.Add(new PlannedSkip { Reason = "size_not_in_segment", Ids = new[] { sprId }, Message = $"DN {ToMm(dn):0.#} нет в сегменте типа трубы." });
                        continue;
                    }
                    if (Math.Abs(d.Z) < 0.7)
                    {
                        plan.Skipped.Add(new PlannedSkip { Reason = "no_candidate", Ids = new[] { sprId }, Message = "Коннектор сплинклера не вертикален: не поддерживается." });
                        continue;
                    }
                    if (plan.Actions.Count >= p.MaxConnections)
                    {
                        plan.Remaining++;
                        plan.Skipped.Add(new PlannedSkip { Reason = "limit", Ids = new[] { sprId }, Message = "Достигнут maxConnections." });
                        continue;
                    }

                    MEPSystem system = PipeNetworkScope.SystemOfSprinkler(spr);
                    ElementId sType = system?.GetTypeId();
                    string sAbbr = system?.get_Parameter(BuiltInParameter.RBS_SYSTEM_ABBREVIATION_PARAM)?.AsString()?.Trim();
                    ElementId level = LevelOf(spr);
                    ElementId inferred = null;
                    var ruleValues = rules.ValuesOf(spr);
                    if (system == null && !scope.HasSystemFilter && connectedTypes.Count == 0)
                    {
                        var choices = LocalSystemChoices(scope, s, level, p, plan);
                        if (plan.TimedOut) break;
                        // Рядом есть труба ПТ нужного уровня с точным совпадением параметра: система определена значением.
                        if (choices.Count > 1 && !HasExactPipeNearby(scope, s, level, p, plan, rules, ruleValues))
                        {
                            plan.Skipped.Add(new PlannedSkip { Reason = "needs_system", Ids = new[] { sprId },
                                Systems = choices.Select(x => doc.GetElement(x)?.Name ?? RevitIds.IdOf(x).ToString()).ToList(),
                                Message = "У оросителя нет системы. Укажите systems: рядом несколько типов систем ПТ." });
                            continue;
                        }
                        // Несколько типов рядом и труба с точным совпадением: подходят только трубы с совпавшим значением.
                        inferred = choices.Count > 1 ? null : choices.FirstOrDefault();
                    }
                    SprinklerPoint sprinklerPoint = null;
                    string mode = p.ModeOf?.Invoke(spr) ?? p.ConnectMode;
                    bool Compatible(PipeInfo q)
                    {
                        if (!scope.MatchesLevel(level, q)) return false;
                        // Точное совпадение значения параметра определяет систему независимо от типа системы Revit.
                        bool exact = q.Fire && rules.ExactMatch(ruleValues, q);
                        if (!exact && !(system != null
                            ? SameSystem(sType, sAbbr, q.SystemType, q.Abbreviation)
                            : scope.HasSystemFilter || (inferred != null ? q.SystemType == inferred : connectedTypes.Contains(q.SystemType))))
                            return false;
                        if (!rules.AllowsTarget(q)) { sprinklerPoint.RuleMiss = true; return false; }
                        if (rules.MatchesParameters(ruleValues, q) || relaxed) return true;
                        sprinklerPoint.RuleMiss = true;
                        parameterMissed.Add(sprId);
                        return false;
                    }

                    sprinklerPoint = new SprinklerPoint
                    {
                        Id = sprId, Point = s, Upright = d.Z < 0, Diameter = dn, Fits = Compatible, RuleValues = ruleValues, Mode = mode,
                    };
                    sideRunCandidates.Add(sprinklerPoint);
                    void FindOwnBranch() => orphans.Add(sprinklerPoint);

                    // Приоритет 0: открытый конец трубы уже стоит в коннекторе сплинклера, нужно только соединить.
                    PipeEnd touching = TouchingEnd(scope, s, d, usedEnds, Compatible);
                    if (touching != null)
                    {
                        plan.Actions.Add(new PlannedAction
                        {
                            Type = "end_connect",
                            Primary = sprId,
                            Secondary = touching.Pipe.Id,
                            SecondaryEnd = touching.Index,
                            PointA = s,
                            PointB = touching.Origin,
                            DnMm = ToMm(dn),
                            DeviationMm = ToMm(touching.Origin.DistanceTo(s)),
                            Note = "pipe_end_at_sprinkler",
                        });
                        usedEnds.Add(touching.Key);
                        continue;
                    }

                    // Приоритет 1: патрубок с заглушкой.
                    var stub = FindStub(scope, s, d, dn, p, usedStubs, Compatible, out PlannedAction stubAction, out bool stubAmbiguous);
                    if (stubAmbiguous)
                    {
                        plan.Skipped.Add(new PlannedSkip { Reason = "ambiguous", Ids = new[] { sprId }, Message = "Два близких патрубка с заглушкой." });
                        continue;
                    }
                    if (stub != null)
                    {
                        stubAction.Primary = sprId;
                        stubAction.DnMm = ToMm(dn);
                        if (AddCheckedAction(doc, plan, stubAction, pipeType)) usedStubs.Add(stub.Id);
                        continue;
                    }

                    // Режим own_tap: своя врезка в магистраль, существующие ветки не используем.
                    if (mode == "own_tap") { FindOwnBranch(); continue; }

                    // Приоритеты 2 и 3: врезка в трубу.
                    var found = new List<(PipeInfo Pipe, double H, double Rise, XYZ Foot, double T)>();
                    bool otherSystem = false;
                    foreach (PipeInfo q in scope.Near(s, FromMm(p.SearchMm)))
                    {
                        if (plan.TimedOut) break;
                        if (!q.Fire || q.Length < FromMm(p.StubMaxMm) || Math.Abs(q.Dir.Z) > 0.5 || lockedBranches.Contains(q.Id)) continue;
                        XYZ a2 = Horizontal(q.A), ab = Horizontal(q.B) - a2;
                        double l2 = ab.DotProduct(ab);
                        if (l2 < 1e-12) continue;
                        double t = (Horizontal(s) - a2).DotProduct(ab) / l2;
                        double margin = Math.Max(q.Radius, 0) / Math.Sqrt(l2);
                        if (t < margin || t > 1 - margin) continue;
                        XYZ foot = q.A + (q.B - q.A) * t;
                        double h = ToMm(Horizontal(s - foot).GetLength());
                        if (h > p.SearchMm) continue;
                        double rise = (foot - s).DotProduct(d);
                        if (rise <= 0) continue;
                        if (!Compatible(q)) { otherSystem = true; continue; }
                        found.Add((q, h, rise, foot, t));
                    }
                    // Ветка рядом приоритетна, но не должна притянуть ороситель с другого уровня.
                    var branches = found.Where(x => !IsMainDn(x.Pipe, p.MainMinDnMm) && ToMm(x.Rise) <= p.HeightMaxMm).ToList();
                    var directMains = found.Where(x => IsMainDn(x.Pipe, p.MainMinDnMm) && x.H <= p.AlignMm &&
                        ToMm(x.Rise) <= p.HeightMaxMm).ToList();
                    if (plan.TimedOut) break;
                    var withinOffset = branches.Where(x => x.H <= p.OffsetMaxMm || x.H <= p.AlignMm).ToList();
                    if (withinOffset.Count == 0 && branches.Count != 0)
                    {
                        var distant = branches.OrderBy(x => x.H).ThenBy(x => x.Pipe.Id).First();
                        deferred[sprId] = (null, new PlannedSkip { Reason = "offset_too_far", Ids = new[] { sprId, distant.Pipe.Id },
                            Message = $"Вынос {distant.H:0} мм больше offsetMaxMm ({p.OffsetMaxMm:0} мм)." });
                        FindOwnBranch();
                        continue;
                    }
                    found = withinOffset.Count > 0 ? withinOffset : directMains;
                    if (found.Count == 0)
                    {
                        sprinklerPoint.OtherSystem = otherSystem;
                        FindOwnBranch();
                        continue;
                    }
                    var ranked = found.OrderBy(x => x.H + 0.25 * ToMm(x.Rise)).ThenBy(x => x.Pipe.Id).ToList();
                    if (ranked.Count >= 2)
                    {
                        double s0 = ranked[0].H + 0.25 * ToMm(ranked[0].Rise), s1 = ranked[1].H + 0.25 * ToMm(ranked[1].Rise);
                        if (s1 - s0 <= AmbiguityRatio * s1)
                        {
                            plan.Skipped.Add(new PlannedSkip { Reason = "ambiguous", Ids = new[] { sprId, ranked[0].Pipe.Id, ranked[1].Pipe.Id }, Message = "Два близких кандидата." });
                            continue;
                        }
                    }

                    var best = ranked[0];
                    PipeInfo main = best.Pipe;
                    PipeType mainType = TypeOf(doc, main);
                    RoutingInfo route = mainType == null ? new RoutingInfo() : RoutingOf(mainType);
                    bool alignedNow = best.H <= p.AlignMm;
                    PlannedAction shiftPlan = null;
                    if (!alignedNow && best.H > p.OffsetMaxMm)
                    {
                        plan.Skipped.Add(new PlannedSkip { Reason = "offset_too_far", Ids = new[] { sprId, main.Id },
                            Message = $"Вынос {best.H:0} мм больше offsetMaxMm ({p.OffsetMaxMm:0} мм)." });
                        continue;
                    }
                    if (!alignedNow && best.H <= p.ShiftMaxMm && !plan.Actions.Any(x => x.Secondary == main.Id || x.ShiftBranch == main.Id))
                        shiftPlan = TryBranchShift(scope, main, s, p, lockedBranches, out _);

                    if (best.Rise < main.Radius + minRise)
                    {
                        plan.Skipped.Add(new PlannedSkip { Reason = "no_vertical_room", Ids = new[] { sprId, main.Id }, Message = "Сплинклер слишком близко по высоте к оси трубы." });
                        continue;
                    }
                    bool needElbow = !alignedNow && shiftPlan == null;
                    if (!route.Junction || (needElbow && !HasElbow(doc, pipeType, dn, 90)))
                    {
                        plan.Skipped.Add(new PlannedSkip { Reason = "no_routing_fitting", Ids = new[] { sprId, main.Id },
                            Message = "В настройках типов труб нет врезки или отвода 90° для выноса." });
                        continue;
                    }
                    var existingTaps = TapSymbols(doc, mainType);
                    if (existingTaps.Count == 0)
                    {
                        plan.Skipped.Add(new PlannedSkip { Reason = "no_routing_fitting", Ids = new[] { sprId, main.Id },
                            Message = "В настройках существующей трубы нет врезки для подключения оросителя." });
                        continue;
                    }
                    if (tap == null) WarnAmbiguousTap(plan, mainType, existingTaps);
                    var action = new PlannedAction
                    {
                        Type = alignedNow || shiftPlan != null ? "drop" : "side_branch",
                        Variant = "takeoff",
                        TapSymbol = tap ?? existingTaps[0],
                        Upright = d.Z < 0,
                        Primary = sprId,
                        Secondary = main.Id,
                        PointA = s,
                        PointB = best.Foot,
                        DnMm = ToMm(dn),
                        DeviationMm = best.H,
                        Note = alignedNow ? "under_axis" : shiftPlan != null ? "after_branch_shift" : "side",
                    };
                    if (shiftPlan != null)
                    {
                        action.ShiftBranch = shiftPlan.ShiftBranch;
                        action.ShiftFitting = shiftPlan.ShiftFitting;
                        action.ShiftCap = shiftPlan.ShiftCap;
                        action.ShiftVector = shiftPlan.ShiftVector;
                        action.DeviationMm = 0;
                        lockedBranches.Add(main.Id);
                    }
                    IEnumerable<PlannedAction> OtherFeeds()
                    {
                        if (shiftPlan != null && HasElbow(doc, pipeType, dn, 90))
                        {
                            yield return new PlannedAction
                            {
                                Type = "side_branch", Variant = "takeoff", TapSymbol = action.TapSymbol, Upright = action.Upright,
                                Primary = sprId, Secondary = main.Id, PointA = s, PointB = best.Foot, DnMm = ToMm(dn),
                                DeviationMm = best.H, Note = "side"
                            };
                        }
                        // Можно выбрать уже существующую ветку с другой стороны оросителя.
                        foreach (var other in ranked.Skip(1))
                        {
                            bool aligned = other.H <= p.AlignMm;
                            if ((!aligned && other.H > p.OffsetMaxMm) || other.Rise < other.Pipe.Radius + minRise ||
                                (!aligned && !HasElbow(doc, pipeType, dn, 90))) continue;
                            var otherTaps = TapSymbols(doc, TypeOf(doc, other.Pipe));
                            if (otherTaps.Count == 0) continue;
                            yield return new PlannedAction
                            {
                                Type = aligned ? "drop" : "side_branch", Variant = "takeoff", TapSymbol = tap ?? otherTaps[0],
                                Upright = d.Z < 0, Primary = sprId, Secondary = other.Pipe.Id, PointA = s, PointB = other.Foot,
                                DnMm = ToMm(dn), DeviationMm = other.H, Note = aligned ? "under_axis" : "side"
                            };
                        }
                    }
                    var chosen = SelectCheckedAction(doc, plan, action, pipeType, OtherFeeds, false);
                    if (shiftPlan != null && (chosen != action || chosen.ClashRank >= 2)) lockedBranches.Remove(main.Id);
                    if (plan.TimedOut) break;
                    if (chosen?.ClashRank >= 2 && plan.ClashOptions.AvoidClashes)
                    {
                        deferred[sprId] = (chosen, null);
                        FindOwnBranch();
                    }
                    else if (chosen?.ClashRank == 3) SkipWall(plan, chosen);
                    else if (chosen != null) plan.Actions.Add(chosen);
                }
                if (!plan.TimedOut) PlanRows(doc, scope, orphans, p, pipeType, tap, plan, rules);
                foreach (var choice in deferred)
                {
                    if (plan.TimedOut) break;
                    var planned = plan.Actions.FirstOrDefault(x => (x.Members ?? new[] { x.Primary }).Contains(choice.Key));
                    var fallback = choice.Value.Action;
                    if (planned != null)
                    {
                        if (fallback == null || fallback.HasShift || fallback.ClashRank > planned.ClashRank || planned.Members?.Length != 1) continue;
                        // Бесколлизионный вариант основной ветки уже проверен; при одинаковых препятствиях сохраняется первоначальный способ.
                        if (planned.ClashRank < 2) continue;
                        plan.Actions.Remove(planned);
                    }
                    KeepFinalSkip(plan, choice.Key, sprinklerIds);
                    if (fallback == null) plan.Skipped.Add(choice.Value.Skip);
                    else MergeDeferredFeed(doc, plan, fallback, choice.Key, pipeType, p.MaxConnections);
                }

                if (!plan.TimedOut) PlanSideRuns(doc, scope, sideRunCandidates, lockedBranches, sprinklerIds, p, pipeType, tap, plan);
            }

            Pass(scope.Sprinklers, relaxed: false);
            if (!plan.TimedOut) RetryRuleMismatch(doc, scope, p, rules, plan, parameterMissed, sprinklers => Pass(sprinklers, relaxed: true));

            RecordTimeout(plan, sprinklerIds.Except(connected));
            DescribeOpenEnds(scope, plan);
            SummarizeVariants(plan);
            return plan;
        }

        /// <summary>
        /// Параметр отбора — приоритет, а не запрет. Оросители, пропущенные только из-за него, планируются вторым проходом
        /// без проверки параметра, с учётом уже занятых концов, патрубков и действий. Такие действия получают текст несовпадения.
        /// </summary>
        private static void RetryRuleMismatch(Document doc, PipeNetworkScope scope, SprinklerConnectParams p, SprinklerTargetRules rules,
            ConnectionPlan plan, ISet<long> parameterMissed, Action<List<FamilyInstance>> relaxedPass)
        {
            if (parameterMissed.Count == 0) return;
            var held = plan.Skipped.Where(x => x.Reason == "rule_mismatch" && x.Ids != null && x.Ids.Any(parameterMissed.Contains)).ToList();
            var retry = new HashSet<long>(held.SelectMany(x => x.Ids).Where(parameterMissed.Contains));
            if (retry.Count == 0) return;
            plan.Skipped.RemoveAll(held.Contains);
            var skippedBefore = new HashSet<PlannedSkip>(plan.Skipped);
            relaxedPass(scope.Sprinklers.Where(x => retry.Contains(RevitIds.IdOf(x.Id))).ToList());

            foreach (PlannedAction action in plan.Actions)
            {
                var members = action.Members ?? new[] { action.Primary };
                if (!members.Any(retry.Contains)) continue;
                Element pipe = doc.GetElement(RevitIds.ToElementId(action.Secondary));
                var texts = new List<string>();
                foreach (long id in members.Where(retry.Contains))
                {
                    string text = rules.Mismatch(doc.GetElement(RevitIds.ToElementId(id)), pipe);
                    if (text != null) texts.Add(members.Length > 1 ? $"ороситель {id}: {text}" : text);
                }
                if (texts.Count != 0) action.RuleMismatchText = string.Join("; ", texts);
            }

            // Оставшиеся без действия сохраняют причину rule_mismatch, если новой причины пропуска у них нет.
            foreach (PlannedSkip skip in held)
            {
                bool unresolved = skip.Ids.Where(retry.Contains).All(id =>
                    !plan.Actions.Any(a => (a.Members ?? new[] { a.Primary }).Contains(id)) &&
                    !plan.Skipped.Any(x => !skippedBefore.Contains(x) && x.Ids != null && x.Ids.Contains(id)));
                if (unresolved) plan.Skipped.Add(skip);
            }
        }

        private static bool BlocksSideRun(string reason) =>
            reason == "needs_confirmation" || reason == "needs_system" || reason == "limit" || reason == "time_limit";

        private static void PlanSideRuns(Document doc, PipeNetworkScope scope, List<SprinklerPoint> heads,
            ISet<long> lockedBranches, ISet<long> sprinklerIds, SprinklerConnectParams p, PipeType type, FamilySymbol tap,
            ConnectionPlan plan)
        {
            var pipes = scope.Pipes.ToDictionary(x => x.Id);
            var mainByHost = new Dictionary<long, PipeInfo>();
            var shifted = new HashSet<long>(lockedBranches.Concat(plan.Actions.Where(a => a.HasShift).Select(a => a.ShiftBranch)));
            var prior = plan.Actions.SelectMany(a => (a.Members ?? new[] { a.Primary }).Select(id => (Id: id, Action: a)))
                .GroupBy(x => x.Id).ToDictionary(g => g.Key, g => g.First().Action);
            var blocked = new HashSet<long>(plan.Skipped.Where(x => BlocksSideRun(x.Reason))
                .SelectMany(x => x.Ids ?? Array.Empty<long>()));
            var available = heads.Where(x => !blocked.Contains(x.Id) &&
                (!prior.TryGetValue(x.Id, out var old) || (plan.ClashOptions.AvoidClashes && old.ClashRank >= 2)))
                .OrderBy(x => x.Id).ToList();
            var options = new Dictionary<long, List<RowOption>>();

            PipeInfo MainForSideHost(PipeInfo host)
            {
                if (mainByHost.TryGetValue(host.Id, out var cached)) return cached;
                var branch = PipeBranchWalker.Walk(host.Pipe, p.MainMinDnMm, plan.Budget);
                var main = branch.IsDefined && branch.PipeIds.Contains(host.Id) &&
                    !branch.PipeIds.Any(shifted.Contains) && branch.MainIds.Count == 1 &&
                    pipes.TryGetValue(branch.MainIds.Single(), out var found) ? found : null;
                // Магистраль может быть вне отбора труб текущего вида, но остаётся границей ветки.
                if (main == null && branch.IsDefined && branch.PipeIds.Contains(host.Id) &&
                    !branch.PipeIds.Any(shifted.Contains) && branch.MainIds.Count == 1)
                {
                    long id = branch.MainIds.Single();
                    if (doc.GetElement(RevitIds.ToElementId(id)) is MEPCurve curve)
                    {
                        double diameter = curve.get_Parameter(BuiltInParameter.RBS_PIPE_DIAMETER_PARAM)?.AsDouble() ?? 0;
                        if (diameter > 0) main = new PipeInfo { Id = id, Pipe = curve, Radius = diameter / 2 };
                    }
                }
                if (main != null)
                    foreach (long id in branch.PipeIds) mainByHost[id] = main;
                mainByHost[host.Id] = main;
                return main;
            }

            foreach (var head in available)
            {
                if (plan.TimedOut) return;
                var candidates = BranchFootOptions(scope, head, p, pipe => pipe.Fire &&
                    Math.Abs(pipe.Dir.Z) <= 0.05 && !IsMainDn(pipe, p.MainMinDnMm) && !shifted.Contains(pipe.Id) && head.Fits(pipe))
                    .Where(x => !plan.TimedOut && (x.SideRunMain = MainForSideHost(x.Main)) != null).ToList();
                if (candidates.Count >= 2 && candidates[1].First - candidates[0].First <= AmbiguityRatio * candidates[1].First)
                {
                    if (!prior.ContainsKey(head.Id))
                    {
                        KeepFinalSkip(plan, head.Id, sprinklerIds);
                        plan.Skipped.Add(new PlannedSkip { Reason = "ambiguous",
                            Ids = new[] { head.Id, candidates[0].Main.Id, candidates[1].Main.Id },
                            Message = "Две ветки на близком расстоянии для бокового отвода." });
                    }
                    continue;
                }
                if (candidates.Count > 0) options[head.Id] = candidates;
            }

            var used = new HashSet<long>();
            foreach (var head in available)
            {
                if (plan.TimedOut) return;
                if (used.Contains(head.Id) || !options.TryGetValue(head.Id, out var candidates)) continue;

                PlannedAction chosen = null;
                PlannedSkip failure = null;
                List<PlannedAction> replaced = null;
                foreach (RowOption foot in candidates)
                {
                    if (plan.TimedOut) return;
                    var sameSide = available.Where(x => !used.Contains(x.Id) && x.Upright == head.Upright &&
                        options.TryGetValue(x.Id, out var list) && list[0].Main.Id == foot.Main.Id &&
                        Horizontal(x.Point - foot.Foot).DotProduct(foot.Dir) > 0).ToList();
                    var rows = new List<RowOption>();
                    foreach (var member in sameSide)
                    {
                        if (plan.TimedOut) return;
                        if (member.Id == head.Id) continue;
                        XYZ axis = Horizontal(member.Point - head.Point);
                        double length = axis.GetLength();
                        if (length < FromMm(100) || length > FromMm(p.RowGapMaxMm)) continue;
                        var row = RowAlong(foot.Main, head, axis / length, sameSide, used, p);
                        if (row == null) continue;
                        row.SideRunMain = foot.SideRunMain;
                        if (!rows.Any(r => r.Members.Select(x => x.Id).SequenceEqual(row.Members.Select(x => x.Id))))
                            rows.Add(row);
                    }
                    rows = rows.OrderByDescending(x => x.Members.Count).ThenBy(x => x.Lateral).ToList();
                    rows.Add(foot);

                    foreach (var row in rows)
                    {
                        if (plan.TimedOut) return;
                        var ids = new HashSet<long>(row.Members.Select(x => x.Id));
                        var originals = row.Members.Where(x => prior.ContainsKey(x.Id)).Select(x => prior[x.Id]).Distinct().ToList();
                        if (originals.Any(a => !(a.Members ?? new[] { a.Primary }).All(ids.Contains))) continue;
                        if (plan.Actions.Count - originals.Count >= p.MaxConnections)
                        {
                            failure = failure ?? new PlannedSkip { Reason = "limit", Ids = new[] { head.Id },
                                Message = "Достигнут maxConnections." };
                            continue;
                        }

                        var choice = ChooseBranch(doc, row, p, type, tap, plan, new HashSet<PlannedAction>(originals));
                        var action = choice.Trial.Actions.SingleOrDefault();
                        if (action == null)
                        {
                            // Отклонённый ряд не мешает попробовать отдельный отвод.
                            if (row.Members.Count == 1) failure = failure ?? choice.Rejected ?? choice.Trial.Skipped.FirstOrDefault();
                            continue;
                        }
                        var covered = new HashSet<long>(action.Members);
                        if (originals.Any(a => !(a.Members ?? new[] { a.Primary }).All(covered.Contains))) continue;
                        if (choice.Rank < 3 && originals.All(a => choice.Rank < a.ClashRank))
                        {
                            if (chosen == null || choice.Rank < chosen.ClashRank)
                            {
                                chosen = action;
                                replaced = originals;
                            }
                            // В пределах одной ветки при равном ранге сохраняем общий отвод.
                            if (chosen.ClashRank == 0) break;
                        }
                        else if (row.Members.Count == 1 && choice.Rank >= 3)
                        {
                            failure = failure ?? new PlannedSkip
                            {
                                Ids = new[] { head.Id, foot.Main.Id },
                                Reason = choice.Rank == 4 ? "planned_connection_clash" : "needs_wall_confirmation",
                                Message = choice.Rank == 4 ? "Боковой отвод пересекает соединение из текущего плана." :
                                    "Боковому отводу нужно разрешение пересечь несущую стену КЖ.",
                                Clashes = action.PlannedClashes
                            };
                        }
                    }
                    if (chosen?.ClashRank == 0) break;
                }

                if (plan.TimedOut) return;
                if (chosen == null)
                {
                    if (failure != null && !prior.ContainsKey(head.Id) &&
                        (failure.Reason == "planned_connection_clash" || failure.Reason == "needs_wall_confirmation" ||
                        failure.Reason == "needs_confirmation" || failure.Reason == "limit"))
                    {
                        KeepFinalSkip(plan, head.Id, sprinklerIds);
                        plan.Skipped.Add(failure);
                        if (failure.Reason == "limit") plan.Remaining++;
                    }
                    continue;
                }

                foreach (var action in replaced) plan.Actions.Remove(action);
                plan.Actions.Add(chosen);
                foreach (long id in chosen.Members)
                {
                    used.Add(id);
                    KeepFinalSkip(plan, id, sprinklerIds);
                }
            }
        }

        private static void MergeDeferredFeed(Document doc, ConnectionPlan plan, PlannedAction fallback, long id,
            PipeType pipeType, int limit)
        {
            // Отложенное подключение могло получить новое препятствие от ранее выбранной ветки.
            if (fallback.HasShift && plan.Actions.Any(x => x.Secondary == fallback.Secondary || x.ShiftBranch == fallback.ShiftBranch))
            {
                if (!HasElbow(doc, pipeType, FromMm(fallback.DnMm), 90))
                {
                    plan.Skipped.Add(new PlannedSkip { Reason = "no_routing_fitting", Ids = new[] { id, fallback.Secondary },
                        Message = "Сдвиг общей ветки невозможен, а для бокового подвода нет отвода 90°." });
                    return;
                }
                fallback.ShiftBranch = fallback.ShiftFitting = fallback.ShiftCap = 0;
                fallback.ShiftVector = null;
                fallback.Type = "side_branch";
                fallback.Note = "side";
                fallback.DeviationMm = ToMm(Horizontal(fallback.PointA - fallback.PointB).GetLength());
                plan.RouteParts.Remove(fallback);
            }
            if (plan.Obstacles != null) MeasureVariant(doc, plan, fallback, pipeType);
            if (plan.TimedOut) return;
            if (fallback.ClashRank == 3) SkipWall(plan, fallback);
            else if (plan.Actions.Count < limit) plan.Actions.Add(fallback);
            else
            {
                plan.Remaining++;
                plan.Skipped.Add(new PlannedSkip { Reason = "limit", Ids = new[] { id }, Message = "Достигнут maxConnections." });
            }
        }

        private static void KeepFinalSkip(ConnectionPlan plan, long sprinkler, ISet<long> sprinklers)
        {
            var outdated = plan.Skipped.Where(x => x.Ids != null && x.Ids.Contains(sprinkler)).ToList();
            foreach (var skip in outdated)
            {
                plan.Skipped.Remove(skip);
                var otherHeads = skip.Ids.Where(x => x != sprinkler && sprinklers.Contains(x)).ToList();
                if (otherHeads.Count == 0) continue;
                plan.SkippedRows.Add(skip);
                foreach (long other in otherHeads)
                    plan.Skipped.Add(new PlannedSkip { Reason = skip.Reason, Ids = new[] { other },
                        Clashes = skip.Clashes, Message = skip.Message });
            }
        }

        private static void RecordTimeout(ConnectionPlan plan, IEnumerable<long> candidates)
        {
            if (!plan.TimedOut) return;
            var handled = new HashSet<long>(plan.Actions.SelectMany(x => x.Members ?? new[] { x.Primary })
                .Concat(plan.Skipped.SelectMany(x => x.Ids ?? Array.Empty<long>())));
            foreach (long id in candidates.Distinct())
            {
                if (handled.Contains(id)) continue;
                plan.Skipped.Add(new PlannedSkip { Reason = "time_limit", Ids = new[] { id },
                    Message = "Истёк лимит времени. Выделите меньший участок и повторите." });
                plan.Remaining++;
            }
        }

        private const double ModelSprinklerScanSec = 3;

        /// <summary>Типы систем ПТ, к которым уже подключены оросители. Сначала рабочий набор, затем оросители модели,
        /// пока не найдены все типы систем труб рабочего набора или не истёк бюджет: выделение из одних
        /// неподключённых оросителей не должно терять систему (иначе дальний ороситель ряда выпадает).</summary>
        private static HashSet<ElementId> ConnectedSprinklerTypes(Document doc, PipeNetworkScope scope, ConnectionPlan plan)
        {
            var types = new HashSet<ElementId>();
            var candidates = new HashSet<ElementId>(scope.Pipes.Where(x => x.Fire && x.SystemType != null).Select(x => x.SystemType));
            if (candidates.Count == 0) return types;
            bool Done() => plan.TimedOut || candidates.All(types.Contains);
            void Read(FamilyInstance sprinkler)
            {
                foreach (Connector connector in EndConnectors(sprinkler))
                {
                    if (!connector.IsConnected || connector.MEPSystem == null) continue;
                    ElementId id = connector.MEPSystem.GetTypeId();
                    if (candidates.Contains(id) || IsFireSystemType(doc, id)) types.Add(id);
                }
            }
            var checkedIds = new HashSet<long>();
            foreach (var sprinkler in scope.Sprinklers)
            {
                if (Done()) return types;
                checkedIds.Add(RevitIds.IdOf(sprinkler.Id));
                Read(sprinkler);
            }
            // Обход оросителей модели ограничен отдельно, чтобы не съесть бюджет самого подключения.
            var watch = System.Diagnostics.Stopwatch.StartNew();
            using (var collector = new FilteredElementCollector(doc)
                .OfCategory(BuiltInCategory.OST_Sprinklers).WhereElementIsNotElementType())
            {
                foreach (Element element in collector)
                {
                    if (Done()) break;
                    if (watch.Elapsed.TotalSeconds > ModelSprinklerScanSec)
                    {
                        plan.Warnings.Add($"Поиск систем подключённых оросителей остановлен через {ModelSprinklerScanSec:0} с. При пропусках no_candidate укажите systems.");
                        break;
                    }
                    if (element is FamilyInstance sprinkler && checkedIds.Add(RevitIds.IdOf(sprinkler.Id))) Read(sprinkler);
                }
            }
            return types;
        }

        /// <summary>Рядом (в радиусе LocalSystemChoices) есть труба ПТ нужного уровня, значение параметра которой точно совпало со значением оросителя.</summary>
        private static bool HasExactPipeNearby(PipeNetworkScope scope, XYZ point, ElementId level, SprinklerConnectParams settings,
            ConnectionPlan plan, SprinklerTargetRules rules, string[] ruleValues)
        {
            if (ruleValues == null || ruleValues.All(string.IsNullOrEmpty)) return false;
            double search = FromMm(Math.Max(settings.SearchMm, TouchMm));
            double height = FromMm(settings.HeightMaxMm + Math.Max(settings.UprightDropMm, settings.BranchRiseMm));
            foreach (var pipe in scope.Near(point, search))
            {
                if (plan.TimedOut) return false;
                if (!pipe.Fire || !scope.MatchesLevel(level, pipe) || !rules.ExactMatch(ruleValues, pipe)) continue;
                XYZ vector = Horizontal(pipe.B - pipe.A);
                double denominator = vector.DotProduct(vector);
                double t = denominator <= 1e-12 ? 0 : Horizontal(point - pipe.A).DotProduct(vector) / denominator;
                XYZ nearest = pipe.A + (pipe.B - pipe.A) * Math.Max(0, Math.Min(1, t));
                if (Math.Abs(nearest.Z - point.Z) <= height && Horizontal(nearest - point).GetLength() <= search) return true;
            }
            return false;
        }

        private static List<ElementId> LocalSystemChoices(PipeNetworkScope scope, XYZ point, ElementId level,
            SprinklerConnectParams settings, ConnectionPlan plan)
        {
            var types = new HashSet<ElementId>();
            double search = FromMm(Math.Max(settings.SearchMm, TouchMm));
            double height = FromMm(settings.HeightMaxMm + Math.Max(settings.UprightDropMm, settings.BranchRiseMm));
            foreach (var pipe in scope.Near(point, search))
            {
                if (plan.TimedOut) break;
                if (!pipe.Fire || !scope.MatchesLevel(level, pipe)) continue;
                XYZ vector = Horizontal(pipe.B - pipe.A);
                double denominator = vector.DotProduct(vector);
                double t = denominator <= 1e-12 ? 0 : Horizontal(point - pipe.A).DotProduct(vector) / denominator;
                XYZ nearest = pipe.A + (pipe.B - pipe.A) * Math.Max(0, Math.Min(1, t));
                if (Math.Abs(nearest.Z - point.Z) <= height && Horizontal(nearest - point).GetLength() <= search)
                    types.Add(pipe.SystemType);
            }
            return types.OrderBy(RevitIds.IdOf).ToList();
        }

        private static void DescribeOpenEnds(PipeNetworkScope scope, ConnectionPlan plan)
        {
            var pipes = scope.Pipes.ToDictionary(x => x.Id);
            var plannedEnds = new HashSet<(long, int)>(plan.Actions.Where(a => a.Type == "end_connect")
                .Select(a => (a.Secondary, a.SecondaryEnd)));
            foreach (var action in plan.Actions)
            {
                if ((action.Type != "drop" && action.Type != "side_branch" && action.Type != "side_run") || !pipes.TryGetValue(action.Secondary, out var host))
                    continue;
                if (host.Ends.Any(e => e.Open && !plannedEnds.Contains((host.Id, e.Index)))) action.OpenEnds = new[] { host.Id };
                if (action.Type == "drop" && action.DeviationMm > RowVerticalDropToleranceMm) action.DropTiltMm = action.DeviationMm;
            }
        }


        private sealed class SprinklerPoint
        {
            public long Id;
            public XYZ Point;
            public bool Upright, OtherSystem, RuleMiss;
            /// <summary>auto, own_tap или row.</summary>
            public string Mode = "auto";
            public double Diameter;
            public Func<PipeInfo, bool> Fits;
            public string[] RuleValues;
        }

        private sealed class RowOption
        {
            public PipeInfo Main;
            public XYZ Foot, Dir;
            public List<SprinklerPoint> Members = new List<SprinklerPoint>();
            public double First, Last, Lateral;
            public int OnAxisCount;
            public PipeInfo SideRunMain;
        }

        private static void PlanRows(Document doc, PipeNetworkScope scope, List<SprinklerPoint> orphans,
            SprinklerConnectParams p, PipeType pipeType, FamilySymbol tap, ConnectionPlan plan, SprinklerTargetRules rules)
        {
            var used = new HashSet<long>();
            double gapMax = FromMm(p.RowGapMaxMm);
            double search = FromMm(p.SearchMm);
            var proposed = new Dictionary<string, RowOption>();
            // own_tap: рядов не строим, каждый такой ороситель получает свою врезку.
            var rowable = orphans.Where(o => o.Mode != "own_tap").ToList();
            foreach (var first in rowable)
            {
                if (plan.TimedOut) return;
                var mains = scope.Near(first.Point, search + gapMax).Where(q => IsBranchMain(q, p, first)).ToList();
                foreach (var second in rowable)
                {
                    if (plan.TimedOut) return;
                    if (first.Id >= second.Id) continue;
                    XYZ dir = Horizontal(second.Point - first.Point);
                    double distance = dir.GetLength();
                    if (distance < FromMm(100) || distance > gapMax) continue;
                    dir = dir / distance;
                    foreach (PipeInfo main in mains)
                    {
                        if (plan.TimedOut) return;
                        RowOption row = RowAlong(main, first, dir, rowable, used, p);
                        if (row == null || !row.Members.Contains(second)) continue;
                        string key = main.Id + ":" + string.Join(",", row.Members.Select(x => x.Id).OrderBy(x => x));
                        if (!proposed.TryGetValue(key, out RowOption previous) || row.OnAxisCount > previous.OnAxisCount ||
                            (row.OnAxisCount == previous.OnAxisCount && row.Lateral < previous.Lateral))
                            proposed[key] = row;
                    }
                }
            }

            // Сначала закрепляем оси рядов, чтобы вынос не забрал ороситель соседнего ряда.
            var rows = new List<RowOption>();
            foreach (var proposal in proposed.Values.OrderByDescending(x => x.OnAxisCount).ThenBy(x => x.Lateral)
                .ThenByDescending(x => x.Members.Count).ThenBy(x => x.First).ThenBy(x => x.Main.Id))
            {
                if (plan.TimedOut) return;
                var anchor = proposal.Members.FirstOrDefault(x => !used.Contains(x.Id) &&
                    Math.Abs(Cross2(Horizontal(x.Point) - Horizontal(proposal.Foot), proposal.Dir)) <= FromMm(p.RowToleranceMm));
                if (anchor == null) continue;
                RowOption row = RowAlong(proposal.Main, anchor, proposal.Dir, rowable, used, p, proposal.Foot);
                if (row == null) continue;
                foreach (var member in row.Members) used.Add(member.Id);
                rows.Add(row);
            }

            // Свои врезки заменяют ряд только целиком, до присоединения оросителей с выносом.
            var nearbyMain = new HashSet<long>(orphans.Where(o => p.OwnTapMaxMm > 0 && o.Mode != "row" &&
                MainBranchOptions(scope, o, p).FirstOrDefault()?.First <= FromMm(p.OwnTapMaxMm)).Select(o => o.Id));
            var direct = new List<SprinklerPoint>();
            var directRows = new List<RowOption>();
            rows.RemoveAll(row =>
            {
                if (!row.Members.All(x => nearbyMain.Contains(x.Id))) return false;
                if (plan.Obstacles == null) direct.AddRange(row.Members);
                else directRows.Add(row);
                return true;
            });

            var singles = new List<SprinklerPoint>();
            foreach (var sprinkler in orphans.Where(o => !used.Contains(o.Id)))
            {
                if (plan.TimedOut) return;
                if (nearbyMain.Contains(sprinkler.Id))
                {
                    direct.Add(sprinkler);
                    continue;
                }

                var options = rows.Where(x => sprinkler.Fits(x.Main)).Select(row =>
                {
                    XYZ v = Horizontal(sprinkler.Point - row.Foot);
                    return (Row: row, Along: v.DotProduct(row.Dir), Offset: Math.Abs(Cross2(v, row.Dir)));
                }).Where(x => x.Offset <= search && x.Along >= x.Row.Main.Radius + FromMm(150) &&
                    x.Along <= x.Row.Last + gapMax && x.Along >= x.Row.First - gapMax &&
                    (x.Offset <= FromMm(p.OffsetMaxMm) || (x.Along >= x.Row.First && x.Along <= x.Row.Last)) &&
                    x.Row.Members.All(m => Math.Abs(ToMm(m.Point.Z - sprinkler.Point.Z)) <= p.RowHeightMaxMm))
                    .OrderBy(x => x.Offset).ThenBy(x => x.Row.Main.Id).Take(2).ToList();
                if (options.Count == 0)
                {
                    singles.Add(sprinkler);
                    continue;
                }
                var best = options[0];
                if (options.Count > 1 && options[1].Offset - best.Offset <= FromMm(p.AlignMm))
                {
                    plan.Skipped.Add(new PlannedSkip { Reason = "ambiguous", Ids = new[] { sprinkler.Id, best.Row.Main.Id, options[1].Row.Main.Id },
                        Message = "Рядом две оси рядов, к которым можно подвести ороситель." });
                    continue;
                }
                if (best.Offset > FromMm(p.OffsetMaxMm))
                {
                    plan.Skipped.Add(new PlannedSkip { Reason = "offset_too_far", Ids = new[] { sprinkler.Id, best.Row.Main.Id },
                        Message = $"Вынос {ToMm(best.Offset):0} мм больше offsetMaxMm ({p.OffsetMaxMm:0} мм)." });
                    continue;
                }
                if (best.Row.Members.Any(m => Math.Abs(Horizontal(m.Point - best.Row.Foot).DotProduct(best.Row.Dir) - best.Along) <=
                    doc.Application.ShortCurveTolerance))
                {
                    plan.Skipped.Add(new PlannedSkip { Reason = "no_room", Ids = new[] { sprinkler.Id, best.Row.Main.Id },
                        Message = "В точке выноса на ветке уже запланирована врезка другого оросителя." });
                    continue;
                }
                best.Row.Members.Add(sprinkler);
            }

            foreach (var row in rows)
            {
                if (plan.TimedOut) return;
                row.Members = row.Members.OrderBy(x => Horizontal(x.Point - row.Foot).DotProduct(row.Dir)).ToList();
                row.First = Horizontal(row.Members[0].Point - row.Foot).DotProduct(row.Dir);
                PlannedSkip rejected = AddRowVariant(doc, scope, row, p, pipeType, tap, plan, false);
                if (rejected == null) continue;
                plan.SkippedRows.Add(rejected);
                plan.Warnings.Add($"{rejected.Reason}: ряд [{string.Join(", ", rejected.Ids)}]. {rejected.Message} Проверены отдельные подключения.");
                singles.AddRange(row.Members);
            }

            foreach (var row in directRows)
            {
                if (plan.TimedOut) return;
                AddRowVariant(doc, scope, row, p, pipeType, tap, plan, true);
            }

            foreach (var sprinkler in direct.Concat(singles))
            {
                if (plan.TimedOut) return;
                if (!TryMainBranch(doc, scope, sprinkler, p, pipeType, tap, plan))
                    plan.Skipped.Add(sprinkler.RuleMiss
                        ? new PlannedSkip { Reason = "rule_mismatch", Ids = new[] { sprinkler.Id }, Message = rules.MissMessage(sprinkler.RuleValues) }
                        : new PlannedSkip { Reason = sprinkler.OtherSystem ? "other_system" : "no_candidate",
                            Ids = new[] { sprinkler.Id }, Message = "Нет подходящей магистрали для ветки оросителя." });
            }
        }

        private static double Cross2(XYZ a, XYZ b) => a.X * b.Y - a.Y * b.X;

        private static bool IsBranchMain(PipeInfo pipe, SprinklerConnectParams p, SprinklerPoint sprinkler) =>
            pipe.Fire && Math.Abs(pipe.Dir.Z) <= 0.05 && IsMainDn(pipe, p.MainMinDnMm) && sprinkler.Fits(pipe);

        private static RowOption RowAlong(PipeInfo main, SprinklerPoint anchor, XYZ dir, List<SprinklerPoint> orphans,
            HashSet<long> used, SprinklerConnectParams p, XYZ establishedFoot = null)
        {
            XYZ qa = Horizontal(main.A), qd = Horizontal(main.B) - qa;
            double length = qd.GetLength();
            if (length < 1e-9) return null;
            qd = qd / length;
            double cross = Cross2(dir, qd);
            if (Math.Abs(cross) < 1e-3) return null;
            XYZ point = Horizontal(establishedFoot ?? anchor.Point), w = qa - point;
            double t = Cross2(w, qd) / cross;
            double u = Cross2(w, dir) / cross;
            if (u < 0 || u > length) return null;
            XYZ foot = point + dir * t;
            XYZ outward = (Horizontal(anchor.Point) - foot).DotProduct(dir) >= 0 ? dir : -dir;
            double margin = main.Radius + FromMm(150);
            double axisTol = FromMm(p.RowToleranceMm);
            var candidates = orphans.Where(x => !used.Contains(x.Id) && x.Fits(main)).Select(x =>
            {
                XYZ v = Horizontal(x.Point) - foot;
                return (Sprinkler: x, Along: v.DotProduct(outward), Offset: Math.Abs(Cross2(v, outward)));
            }).Where(x => x.Along > margin && x.Offset <= axisTol).OrderBy(x => x.Along).ThenBy(x => x.Offset).ToList();
            double maxGap = FromMm(p.RowGapMaxMm);
            var row = new RowOption { Main = main, Dir = outward };
            double previous = 0;
            foreach (var candidate in candidates)
            {
                if (row.Members.Count == 0 && candidate.Along > FromMm(p.SearchMm)) break;
                if (row.Members.Count > 0 && candidate.Along - previous > maxGap) break;
                if (row.Members.Count == 0) row.First = candidate.Along;
                row.Members.Add(candidate.Sprinkler);
                row.Lateral += candidate.Offset;
                previous = candidate.Along;
            }
            row.OnAxisCount = row.Members.Count;
            if (row.OnAxisCount < 2 || !row.Members.Contains(anchor)) return null;
            var z = row.Members.Select(x => x.Point.Z).ToList();
            if (ToMm(z.Max() - z.Min()) > p.RowHeightMaxMm) return null;
            row.Foot = new XYZ(foot.X, foot.Y, main.A.Z + (main.B.Z - main.A.Z) * u / length);
            row.Last = previous;
            return row;
        }

        private static PlannedSkip AddBranch(Document doc, RowOption row, SprinklerConnectParams p, PipeType pipeType,
            FamilySymbol tap, ConnectionPlan plan, double? elevation = null)
        {
            string reason = null, message = null;
            var ids = row.Members.Select(x => x.Id).Concat(new[] { row.Main.Id }).ToArray();
            PlannedSkip RowSkip(string code, string text) => new PlannedSkip { Reason = code, Ids = ids, Message = text };
            void Skip(string code, string text) => plan.Skipped.Add(RowSkip(code, text));

            bool upright = row.Members[0].Upright;
            if (row.Members.Any(x => x.Upright != upright))
            {
                Skip("mixed_orientation", "В одном ряду есть оросители «вверх» и «вниз».");
                return null;
            }

            XYZ rowOrigin = Horizontal(row.Foot);
            if (row.Members.Count > 1)
            {
                var offAxis = row.Members.Select(x => (x.Id, Mm: ToMm(Math.Abs(Cross2(Horizontal(x.Point) - rowOrigin, row.Dir)))))
                    .Where(x => x.Mm > RowVerticalDropToleranceMm && x.Mm <= p.AlignMm).ToList();
                if (offAxis.Count > 0)
                    return RowSkip("off_axis", $"Отклонение от оси ряда при прямом опуске: {string.Join(", ", offAxis.Select(x => $"ID {x.Id}: {x.Mm:0.###} мм"))}; предел {RowVerticalDropToleranceMm:0.###} мм.");
            }

            XYZ foot = row.Foot;
            XYZ bend = null;
            double angle = 0;
            XYZ mainDirection = Horizontal(row.Main.B - row.Main.A).Normalize();
            XYZ normal = new XYZ(-mainDirection.Y, mainDirection.X, 0);
            if (normal.DotProduct(row.Dir) < 0) normal = -normal;
            if (p.TapMode == "perpendicular" && row.Members.Count > 1)
            {
                angle = row.Dir.AngleTo(normal) * 180 / Math.PI;
                if (angle > Math.Max(1, p.SlantMaxDeg) + SlantAngleToleranceDeg)
                {
                    if (!StandardElbowAngles.Any(x => Math.Abs(x - angle) <= 1))
                    {
                        return RowSkip("nonstandard_angle", $"Поворот на ось ряда: {angle:0.##}°. Допустимы 30°, 45°, 60° или 90° с отклонением до 1°; до {p.SlantMaxDeg:0.##}° ряд врезается косо без отвода.");
                    }
                    double elbowClearance = Math.Max(doc.Application.ShortCurveTolerance, row.Main.Radius);
                    double maxAlong = row.First - elbowClearance;
                    double minNormal = Math.Max(FromMm(p.BranchLegMinMm), row.Main.Radius + doc.Application.ShortCurveTolerance);
                    double along = minNormal / row.Dir.DotProduct(normal);
                    // Ограничиваем сдвиг точки врезки так, чтобы она не вышла за торец магистрали.
                    double mainLength = Horizontal(row.Main.B - row.Main.A).GetLength();
                    double mainStation = (Horizontal(row.Foot) - Horizontal(row.Main.A)).DotProduct(mainDirection);
                    double mainFraction = row.Dir.DotProduct(mainDirection);
                    double mainMargin = row.Main.Radius + doc.Application.ShortCurveTolerance;
                    double stationA = (mainMargin - mainStation) / mainFraction;
                    double stationB = (mainLength - mainMargin - mainStation) / mainFraction;
                    along = Math.Max(along, Math.Min(stationA, stationB));
                    maxAlong = Math.Min(maxAlong, Math.Max(stationA, stationB));
                    if (along > maxAlong)
                    {
                        Skip("no_room", $"До первого оросителя нет места для перпендикулярной врезки и отвода {angle:0.##}°.");
                        return null;
                    }
                    bend = Horizontal(row.Foot) + row.Dir * along;
                    XYZ mainPoint = bend - normal * (along * row.Dir.DotProduct(normal));
                    double t = (mainPoint - Horizontal(row.Main.A)).DotProduct(mainDirection) / mainLength;
                    foot = new XYZ(mainPoint.X, mainPoint.Y, row.Main.A.Z + (row.Main.B.Z - row.Main.A.Z) * t);
                }
                else angle = 0;
            }

            double mainProjection = (Horizontal(foot) - Horizontal(row.Main.A)).DotProduct(mainDirection);
            double horizontalMainLength = Horizontal(row.Main.B - row.Main.A).GetLength();
            if (mainProjection < row.Main.Radius || mainProjection > horizontalMainLength - row.Main.Radius)
            {
                Skip("no_room", "Врезка в магистраль попадает слишком близко к её торцу.");
                return null;
            }

            var offsets = new List<SprinklerPoint>();
            foreach (var sprinkler in row.Members)
            {
                double offsetMm = ToMm(Math.Abs(Cross2(Horizontal(sprinkler.Point) - rowOrigin, row.Dir)));
                if (offsetMm <= p.AlignMm) continue;
                if (offsetMm > p.OffsetMaxMm)
                {
                    plan.Skipped.Add(new PlannedSkip { Reason = "offset_too_far", Ids = new[] { sprinkler.Id, row.Main.Id },
                        Message = $"Вынос {offsetMm:0} мм больше offsetMaxMm ({p.OffsetMaxMm:0} мм)." });
                    continue;
                }
                offsets.Add(sprinkler);
            }
            var accepted = row.Members.Where(x => ToMm(Math.Abs(Cross2(Horizontal(x.Point) - rowOrigin, row.Dir))) <=
                Math.Max(p.AlignMm, p.OffsetMaxMm)).ToList();
            if (accepted.Count == 0) return null;

            double extreme = upright ? accepted.Min(x => x.Point.Z) : accepted.Max(x => x.Point.Z);
            double sign = upright ? -1 : 1;
            double mainGapMm = ToMm((foot.Z - extreme) * sign);
            bool flat = mainGapMm >= (upright ? p.UprightDropMm : p.BranchRiseMinMm) && mainGapMm <= p.HeightMaxMm;
            double zb = elevation ?? (flat ? foot.Z : extreme + sign * FromMm(upright ? p.UprightDropMm : p.BranchRiseMm));
            flat = Math.Abs(zb - foot.Z) < 1e-8;
            double riseMm = ToMm(zb - foot.Z);
            if (Math.Abs(riseMm) > p.HeightMaxMm)
            {
                Skip("height_limit", $"Стояк до расчётной высоты ветки {Math.Abs(riseMm):0} мм, предел {p.HeightMaxMm:0} мм.");
                return null;
            }
            if (!flat && Math.Abs(zb - foot.Z) <= row.Main.Radius + doc.Application.ShortCurveTolerance)
            {
                Skip("no_vertical_room", "Между стенкой магистрали и осью ветки нет места для стояка.");
                return null;
            }

            XYZ end = rowOrigin + row.Dir * (accepted.Max(x => (Horizontal(x.Point) - rowOrigin).DotProduct(row.Dir)) + FromMm(p.CapTailMm));
            double horizontalLength = bend == null ? Horizontal(foot).DistanceTo(end) :
                Horizontal(foot).DistanceTo(bend) + bend.DistanceTo(end);
            double lengthMm = ToMm(horizontalLength) + Math.Abs(riseMm);
            bool isSideRun = row.SideRunMain != null;
            BranchSizingRow sizing = isSideRun ? null : p.Sizing?.Find(accepted.Count, lengthMm);
            double dn = isSideRun ? ToMm(row.Main.Radius * 2) : sizing?.DnMm ?? p.BranchDnMm;
            double mainDn = ToMm((row.SideRunMain ?? row.Main).Radius * 2);
            PipeType mainType = TypeOf(doc, row.Main);
            var mainTaps = TapSymbols(doc, mainType);
            if (!isSideRun && p.Sizing != null && sizing == null)
            { reason = "not_in_sizing_table"; message = $"В таблице Ду нет строки для {accepted.Count} оросителей и ветки {lengthMm:0} мм."; }
            else if (sizing?.PipeType != null && !string.Equals(sizing.PipeType, pipeType.Name, StringComparison.OrdinalIgnoreCase))
            { reason = "pipe_type_by_table"; message = $"По таблице Ду проекта для Ду{dn:0} нужен тип «{sizing.PipeType}». Повторите с pipeType этого типа."; }
            else if (dn >= mainDn - 0.5)
            { reason = "branch_not_smaller"; message = $"Ду ветки {dn:0} не меньше Ду магистрали {mainDn:0}."; }
            else if (tap == null || TapSymbols(doc, pipeType).Count == 0 || mainTaps.Count == 0)
            { reason = "no_routing_fitting"; message = "В настройках типов магистрали или ветки нет врезки."; }
            else if (bend != null && !HasElbow(doc, pipeType, FromMm(dn), angle))
            { reason = "no_routing_fitting"; message = $"В маршрутизации типа трубы нет отвода {angle:0.##}° для Ду{dn:0}."; }
            else if ((!flat && !HasElbow(doc, pipeType, FromMm(dn), 90)) || offsets.Any(x => !HasElbow(doc, pipeType, x.Diameter, 90)))
            { reason = "no_routing_fitting"; message = "В маршрутизации типа трубы нет отвода 90° для стояка или выноса."; }
            else if (!SizeInSegment(doc, pipeType, FromMm(dn)))
            { reason = "size_not_in_segment"; message = $"Ду {dn:0} ветки нет в сегменте типа трубы."; }
            else if (!p.ConfirmBranches && !accepted.All(x => x.Mode == "own_tap"))
            { reason = "needs_confirmation"; message = $"Оросителей без ветки: {accepted.Count}. Для построения повторите с confirmBranches=true."; }
            else if (plan.Actions.Count >= p.MaxConnections)
            { reason = "limit"; message = "Достигнут maxConnections."; plan.Remaining++; }
            if (reason != null)
            {
                Skip(reason, message);
                return null;
            }

            plan.Actions.Add(new PlannedAction
            {
                Type = isSideRun ? "side_run" : accepted.Count == 1 ? "main_branch" : "main_row",
                Variant = "takeoff",
                TapSymbol = tap,
                Primary = accepted[0].Id,
                Secondary = row.Main.Id,
                Members = accepted.Select(x => x.Id).ToArray(),
                PointA = new XYZ(end.X, end.Y, zb),
                PointB = foot,
                Bend = bend == null ? null : new XYZ(bend.X, bend.Y, zb),
                BendAngleDeg = angle,
                BranchZ = zb,
                DnMm = dn,
                LateralMm = ToMm(row.First),
                DeviationMm = riseMm,
                OffsetMembers = offsets.Select(x => x.Id).ToArray(),
                Upright = upright,
                Note = isSideRun ? $"side_run_{accepted.Count}" : accepted.Count == 1 ? "sprinkler_beside_main" : $"row_{accepted.Count}",
            });
            return null;
        }

        private static bool TryMainBranch(Document doc, PipeNetworkScope scope, SprinklerPoint sprinkler, SprinklerConnectParams p,
            PipeType pipeType, FamilySymbol tap, ConnectionPlan plan)
        {
            var ranked = MainBranchOptions(scope, sprinkler, p);
            if (ranked.Count == 0) return false;
            if (ranked.Count >= 2 && ranked[1].First - ranked[0].First <= AmbiguityRatio * ranked[1].First)
                plan.Skipped.Add(new PlannedSkip { Reason = "ambiguous", Ids = new[] { sprinkler.Id, ranked[0].Main.Id, ranked[1].Main.Id },
                    Message = "Две магистрали на близком расстоянии." });
            else if (plan.Obstacles == null)
                AddBranch(doc, ranked[0], p, pipeType, tap, plan);
            else
                MergeBranchChoice(plan, ChooseSingleBranch(doc, ranked, p, pipeType, tap, plan), p.MaxConnections);
            return true;
        }

        /// <summary>Магистрали, на которые из оросителя опускается перпендикуляр в пределах трубы, по возрастанию расстояния.</summary>
        private static List<RowOption> MainBranchOptions(PipeNetworkScope scope, SprinklerPoint sprinkler, SprinklerConnectParams p)
            => BranchFootOptions(scope, sprinkler, p, pipe => IsBranchMain(pipe, p, sprinkler));

        private static List<RowOption> BranchFootOptions(PipeNetworkScope scope, SprinklerPoint sprinkler, SprinklerConnectParams p,
            Func<PipeInfo, bool> matches)
        {
            XYZ s = sprinkler.Point;
            var options = new List<RowOption>();
            foreach (PipeInfo main in scope.Near(s, FromMm(p.SearchMm)))
            {
                if (!matches(main)) continue;
                XYZ a = Horizontal(main.A), delta = Horizontal(main.B) - a;
                double lengthSquared = delta.DotProduct(delta);
                if (lengthSquared < 1e-12) continue;
                double t = (Horizontal(s) - a).DotProduct(delta) / lengthSquared;
                double margin = main.Radius / Math.Sqrt(lengthSquared);
                if (t <= margin || t >= 1 - margin) continue;
                XYZ foot = main.A + (main.B - main.A) * t;
                XYZ leg = Horizontal(s - foot);
                double distance = leg.GetLength();
                if (distance > FromMm(p.SearchMm) || distance < main.Radius + FromMm(150)) continue;
                options.Add(new RowOption { Main = main, Foot = foot, Dir = leg / distance, First = distance,
                    Members = new List<SprinklerPoint> { sprinkler } });
            }
            return options.OrderBy(x => x.First).ThenBy(x => x.Main.Id).ToList();
        }

        internal static List<FamilySymbol> TapSymbols(Document doc, PipeType type)
        {
            var result = new List<FamilySymbol>();
            if (type == null) return result;
            var manager = type.RoutingPreferenceManager;
            var group = RoutingPreferenceRuleGroupType.Junctions;
            var seen = new HashSet<ElementId>();
            for (int i = 0; i < manager.GetNumberOfRules(group); ++i)
            {
                ElementId id = manager.GetRule(group, i).MEPPartId;
                if (seen.Add(id) && doc.GetElement(id) is FamilySymbol symbol && IsTap(symbol)) result.Add(symbol);
            }
            return result;
        }

        private static bool IsTap(FamilySymbol symbol)
        {
            var kind = (PartType?)symbol.Family?.get_Parameter(BuiltInParameter.FAMILY_CONTENT_PART_TYPE)?.AsInteger();
            return kind == PartType.TapPerpendicular || kind == PartType.TapAdjustable ||
                kind == PartType.SpudPerpendicular || kind == PartType.SpudAdjustable;
        }

        private static FamilySymbol ResolveTap(Document doc, PipeType pipeType, string tapType, ConnectionPlan plan)
        {
            if (string.IsNullOrWhiteSpace(tapType))
            {
                var symbols = TapSymbols(doc, pipeType);
                WarnAmbiguousTap(plan, pipeType, symbols);
                return symbols.FirstOrDefault();
            }

            string name = tapType.Trim();
            var matches = new FilteredElementCollector(doc).OfClass(typeof(FamilySymbol)).OfCategory(BuiltInCategory.OST_PipeFitting)
                .Cast<FamilySymbol>().TakeWhile(_ => !plan.TimedOut).Where(x => IsTap(x) &&
                    (RevitIds.IdOf(x.Id).ToString() == name || string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(x.FamilyName, name, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(TapLabel(x), name, StringComparison.OrdinalIgnoreCase))).Take(2).ToList();
            if (plan.TimedOut) return null;
            if (matches.Count == 0) throw new ArgumentException($"Типоразмер врезки «{tapType}» не найден.");
            if (matches.Count > 1) throw new ArgumentException($"Типоразмер врезки «{tapType}» неоднозначен. Укажите id.");
            return matches[0];
        }

        private static void WarnAmbiguousTap(ConnectionPlan plan, PipeType type, IList<FamilySymbol> symbols)
        {
            if (symbols.Count > 1)
            {
                string message = $"tap_type_ambiguous: у типа трубы «{type.Name}» несколько врезок. Выбрана «{TapLabel(symbols[0])}».";
                if (!plan.Warnings.Contains(message)) plan.Warnings.Add(message);
            }
        }

        internal static string TapLabel(FamilySymbol symbol) => symbol == null ? null : $"{symbol.FamilyName}: {symbol.Name}";

        private static bool HasElbow(Document doc, PipeType type, double diameter, double angleDeg)
        {
            var group = RoutingPreferenceRuleGroupType.Elbows;
            var manager = type.RoutingPreferenceManager;
            for (int i = 0; i < manager.GetNumberOfRules(group); ++i)
            {
                RoutingPreferenceRule rule = manager.GetRule(group, i);
                if (!(doc.GetElement(rule.MEPPartId) is FamilySymbol fitting)) continue;
                if (Enumerable.Range(0, rule.NumberOfCriteria).Any(j => rule.GetCriterion(j) is PrimarySizeCriterion size &&
                    (diameter < size.MinimumSize - 1e-9 || diameter > size.MaximumSize + 1e-9))) continue;
                // Семейство может параметризовать угол экземпляра. Для такого семейства возможность подтверждает Revit при построении.
                Parameter fixedAngle = fitting.LookupParameter("Угол") ?? fitting.LookupParameter("Angle");
                double typeAngle = fixedAngle?.StorageType == StorageType.Double ? fixedAngle.AsDouble() * 180 / Math.PI : 0;
                if (typeAngle <= 1 || Math.Abs(typeAngle - angleDeg) <= 1) return true;
            }
            return false;
        }

        /// <summary>Наибольшее расстояние от открытого конца трубы до коннектора сплинклера, при котором их просто соединяем.</summary>
        internal const double TouchMm = 10;

        /// <summary>Открытый конец трубы в коннекторе сплинклера (до TouchMm), обращённый к нему. Ближайший или null.</summary>
        internal static PipeEnd TouchingEnd(PipeNetworkScope scope, XYZ s, XYZ d, ICollection<long> usedEnds, Func<PipeInfo, bool> compatible)
        {
            PipeEnd best = null;
            double bestMm = double.MaxValue;
            foreach (PipeInfo q in scope.Near(s, FromMm(TouchMm) + 0.5))
                foreach (PipeEnd e in q.Ends)
                {
                    if (!e.Open || (usedEnds != null && usedEnds.Contains(e.Key))) continue;
                    double mm = ToMm(e.Origin.DistanceTo(s));
                    // Конец трубы смотрит на сплинклер: навстречу направлению его коннектора.
                    if (mm > TouchMm || mm >= bestMm || e.Out.DotProduct(d) > -0.9) continue;
                    // Подтянуть конец можно только у изменяемой трубы; совпадающий конец соединяем без изменения.
                    if (mm > 1 && !q.Editable) continue;
                    if (compatible != null && !compatible(q)) continue;
                    best = e;
                    bestMm = mm;
                }
            return best;
        }

        private static PipeInfo FindStub(PipeNetworkScope scope, XYZ s, XYZ d, double dn, SprinklerConnectParams p,
            HashSet<long> used, Func<PipeInfo, bool> compatible, out PlannedAction action, out bool ambiguous)
        {
            action = null;
            ambiguous = false;
            var options = new List<(PipeInfo Pipe, PlannedAction Action, double Cost)>();
            foreach (PipeInfo q in scope.Near(s, FromMm(p.SearchMm)))
            {
                if (!q.Fire || !q.Editable || q.Length > FromMm(p.StubMaxMm) || used.Contains(q.Id) || !compatible(q)) continue;
                // Переход на патрубке не строим: DN патрубка должен совпасть с DN коннектора сплинклера.
                if (Math.Abs(q.Radius * 2 - dn) > 0.5 / MmPerFoot) continue;
                for (int i = 0; i < 2; i++)
                {
                    PipeEnd e = q.Ends[i];
                    if (e.Open || q.Ends[1 - i].Open) continue;
                    XYZ v = s - e.Origin;
                    double distance = ToMm(v.GetLength());
                    if (distance > p.SearchMm) continue;
                    Element cap = PipeNetworkScope.CapAt(q, i);
                    if (cap == null) continue;
                    // Концевая заглушка должна быть обращена к сплинклеру.
                    if (v.DotProduct(d) > 0 && Math.Abs(v.DotProduct(d)) > q.Radius) continue;
                    double f = v.DotProduct(e.Out);
                    if (f < -AxisTolerance) continue;
                    XYZ foot = e.Origin + e.Out * f;
                    XYZ lateral = s - foot;
                    double latMm = ToMm(lateral.GetLength());
                    var a = new PlannedAction { PrimaryEnd = i, Secondary = q.Id, Cap = RevitIds.IdOf(cap.Id), PointA = e.Origin, PointB = foot, Type = "stub_extend" };
                    if (latMm <= 2 && Math.Abs(e.Out.DotProduct(d)) > 0.99)
                    {
                        a.Variant = "straight";
                        a.DeviationMm = latMm;
                    }
                    else if (Math.Abs(e.Out.DotProduct(d)) < 0.1 && latMm > 0 &&
                        ToMm(Horizontal(lateral).GetLength()) <= p.AlignMm && Math.Abs(lateral.Normalize().DotProduct(d)) > 0.98)
                    {
                        a.Variant = "elbow";
                        a.DeviationMm = ToMm(Horizontal(lateral).GetLength());
                    }
                    else continue;
                    options.Add((q, a, distance));
                }
            }
            if (options.Count == 0) return null;
            var sorted = options.OrderBy(x => x.Cost).ThenBy(x => x.Pipe.Id).ToList();
            if (sorted.Count >= 2 && sorted[1].Pipe != sorted[0].Pipe && sorted[1].Cost - sorted[0].Cost <= AmbiguityRatio * sorted[1].Cost)
            {
                ambiguous = true;
                return null;
            }
            action = sorted[0].Action;
            return sorted[0].Pipe;
        }

        /// <summary>Сдвиг концевой ветки вдоль магистрали под сплинклер. Возвращает данные сдвига или null.</summary>
        private static PlannedAction TryBranchShift(PipeNetworkScope scope, PipeInfo branch, XYZ s, SprinklerConnectParams p,
            HashSet<long> locked, out string why)
        {
            why = null;
            if (!branch.Editable || Math.Abs(branch.Dir.Z) > 0.05) { why = "not_editable_or_not_horizontal"; return null; }
            Element fitting = null;
            Element cap = null;
            var trunks = new List<PipeInfo>();
            bool hasTail = false;
            // Врезки по длине ветки (подключённые сплинклеры, отводы) сдвиг порвёт: такую ветку не двигаем.
            foreach (Connector connector in branch.Pipe.ConnectorManager.Connectors)
                if (connector.Domain == Domain.DomainPiping && connector.ConnectorType == ConnectorType.Curve && connector.IsConnected)
                { why = "branch_has_taps"; return null; }
            for (int i = 0; i < 2; i++)
            {
                PipeEnd end = branch.Ends[i];
                if (end.Open) { hasTail = true; continue; }
                Element capHere = PipeNetworkScope.CapAt(branch, i);
                if (capHere != null) { cap = capHere; hasTail = true; continue; }
                foreach (var pair in PhysicalRefs(branch.Pipe.ConnectorManager))
                {
                    if (pair.Local.Origin.DistanceTo(end.Origin) > 2 * AxisTolerance) continue;
                    if (!(pair.Remote.Owner is FamilyInstance f) || !IsPipeFitting(f)) { why = "end_not_fitting"; return null; }
                    if (fitting != null) { why = "several_fittings"; return null; }
                    fitting = f;
                }
            }
            if (fitting == null || !hasTail) { why = "not_dead_end"; return null; }
            foreach (var pair in PhysicalRefs(((FamilyInstance)fitting).MEPModel?.ConnectorManager))
            {
                if (pair.Remote.Owner.Id == branch.Pipe.Id) continue;
                if (pair.Remote.Owner is MEPCurve other && pair.Remote.ConnectorType == ConnectorType.Curve)
                {
                    PipeInfo info = scope.Pipes.FirstOrDefault(x => x.Id == RevitIds.IdOf(other.Id));
                    if (info == null) { why = "trunk_unknown"; return null; }
                    trunks.Add(info);
                }
                else { why = "fitting_has_other_connections"; return null; }
            }
            if (trunks.Count != 1) { why = "trunk_count"; return null; }
            PipeInfo trunk = trunks[0];
            XYZ td = Horizontal(trunk.Dir);
            if (td.GetLength() < 0.99 || Math.Abs(branch.Dir.DotProduct(trunk.Dir)) > 0.02) { why = "not_perpendicular"; return null; }
            td = td.Normalize();
            // Движение допустимо только вдоль оси ветки-перпендикуляра, то есть вдоль магистрали.
            XYZ along = (s - branch.A);
            double m = along.DotProduct(td);
            double mMm = Math.Abs(ToMm(m));
            if (mMm > p.ShiftMaxMm || mMm <= p.AlignMm) { why = "shift_range"; return null; }
            XYZ shift = td * m;
            var location = (fitting.Location as LocationPoint)?.Point;
            if (location == null) { why = "no_location"; return null; }
            double position = (location + shift - trunk.A).DotProduct(trunk.Dir);
            if (position < trunk.Radius || position > trunk.Length - trunk.Radius) { why = "shift_breaks_branch"; return null; }
            return new PlannedAction
            {
                ShiftBranch = branch.Id,
                ShiftFitting = RevitIds.IdOf(fitting.Id),
                ShiftCap = cap == null ? 0 : RevitIds.IdOf(cap.Id),
                ShiftVector = shift,
            };
        }
    }
}
