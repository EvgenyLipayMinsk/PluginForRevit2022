using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using PluginForRevit2022.Core.Annotations;

namespace PluginForRevit2022.Core.Piping
{
    internal static class PipeTagOperations
    {
        private const double EstimatedWidthPaperMm = 24;
        private const double EstimatedHeightPaperMm = 5;

        private sealed class Placement
        {
            public IReadOnlyList<PipeRun> Group;
            public PipeRun Run => Group[0];
            public IReadOnlyDictionary<long, XYZ> LeaderEnds;
            public FamilySymbol Symbol;
            public string Profile;
            public HashSet<long> InlinePipes;
            public XYZ Head;
            public List<Candidate> Candidates;
            public bool Overlap;
            public double DirX, DirY;
            public XYZ CreatedHead;
            public double Rotation;
            /// <summary>Почему не встала марка без выноски (диагностика выбора выноски).</summary>
            public string InlineRejected;
        }

        /// <summary>Голова марки вместе с концами выносок: при сдвиге вдоль трубы они двигаются вместе.</summary>
        private sealed class Candidate
        {
            public XYZ Head;
            public FamilySymbol Symbol;
            public double Rotation;
            public IReadOnlyDictionary<long, XYZ> Ends;
        }

        internal static Dictionary<string, object> TagPipes(
            Document doc, string viewValue, ICollection<ElementId> selectedIds, IEnumerable<string> systems,
            string tagType, string riserTagType, double minLengthMm, double minDnMm, double tagGroupMaxMm, double tagGroupHeightMm,
            double offsetPaperMm, double distancePaperMm, double maxDistancePaperMm, bool allowOverlap, bool dryRun,
            bool arrange = true, bool moveTextNotes = true, bool tagRisers = false, string profile = null,
            IReadOnlyDictionary<string, string> systemMap = null)
        {
            View view = OpsCommon.ViewOrActive(doc, viewValue);
            bool isPlan = view is ViewPlan && (view.ViewType == ViewType.FloorPlan || view.ViewType == ViewType.CeilingPlan);
            if (view == null || view.IsTemplate || (!isPlan && !(view is View3D)))
                throw new ArgumentException("Для марок выберите план этажа, потолка или закреплённый 3D-вид.");
            if (view is View3D spatial && (!spatial.IsLocked || spatial.IsPerspective))
                throw new ArgumentException("Для марок закрепите ортогональный 3D-вид.");
            foreach (double value in new[] { tagGroupMaxMm, tagGroupHeightMm })
                if (double.IsNaN(value) || double.IsInfinity(value) || value < 0)
                    throw new ArgumentException("tagGroupMaxMm и tagGroupHeightMm должны быть конечными неотрицательными числами.");
            foreach (double value in new[] { distancePaperMm, maxDistancePaperMm })
                if (double.IsNaN(value) || double.IsInfinity(value) || value < 0)
                    throw new ArgumentException("distancePaperMm и maxDistancePaperMm должны быть конечными неотрицательными числами.");
            if (double.IsNaN(offsetPaperMm) || double.IsInfinity(offsetPaperMm) || offsetPaperMm < 0)
                throw new ArgumentException("offsetPaperMm должен быть конечным неотрицательным числом.");

            var profiles = AnnotationProfiles.Read(doc);
            var resolutions = new Dictionary<ElementId, AnnotationProfileResolution>();
            AnnotationProfileResolution Resolve(MEPCurve pipe)
            {
                if (!resolutions.TryGetValue(pipe.Id, out var resolution))
                    resolutions[pipe.Id] = resolution = AnnotationProfiles.Resolve(doc, view, pipe, profile, systemMap, profiles);
                return resolution;
            }

            var plan = PipeRuns.Build(doc, view, selectedIds, systems, minLengthMm, minDnMm, canJoin: (first, firstDn, second, secondDn) =>
            {
                var a = Resolve(first).Profile;
                var b = Resolve(second).Profile;
                return a == b && (a == null || IsGrouped(a) || Math.Abs(firstDn - secondDn) <= 0.001);
            });
            var viewTags = new FilteredElementCollector(doc, view.Id).OfClass(typeof(IndependentTag)).Cast<IndependentTag>();
            var taggedIds = new HashSet<long>(viewTags.SelectMany(RevitCompat.TaggedLocalElements).Select(RevitIds.IdOf));
            var branches = PipeRuns.DeviceBranches(plan.Runs.Concat(plan.ShortRuns), minLengthMm, minDnMm);
            var eligible = plan.Runs.Concat(branches.SelectMany(branch => branch)).Distinct().ToList();
            // Профиль ответвлений (ПТ): участок короче minLengthMm маркируется, если он не короче
            // TagMinLengthMm профиля или на нём меняется DN (марку смены диаметра не теряем).
            var known = new HashSet<PipeRun>(eligible);
            var allRuns = plan.Runs.Concat(plan.ShortRuns).Distinct().ToList();
            eligible.AddRange(plan.ShortRuns.Where(run => !known.Contains(run) && !run.IsRiser && run.DnMm + 1e-6 >= minDnMm &&
                Resolve(run.LongestPipe).Profile is AnnotationProfile owner && !IsGrouped(owner) &&
                ((owner.TagMinLengthMm.HasValue && run.LengthMm + 1e-6 >= owner.TagMinLengthMm.Value) ||
                    PipeRuns.ChangesDn(run, allRuns))));
            // Решение пользователя (ПТ, 2026-12-12): одиночное ответвление короче 500 мм без врезок
            // не маркируется, если на нём не меняется DN.
            var shortBranches = eligible.Where(run => !run.IsRiser && run.LengthMm < 500 &&
                Resolve(run.LongestPipe).Profile is AnnotationProfile shortOwner && !IsGrouped(shortOwner) &&
                IsSinglePiece(run) && !PipeRuns.ChangesDn(run, allRuns)).ToList();
            // Ветка с «нырком» (соосные на плане части одного DN): одна марка на самой длинной части.
            var dipParts = new List<PipeRun>();
            PipeRuns.MergePlanCollinear(eligible.Where(run => !run.IsRiser).ToList(),
                run => Resolve(run.LongestPipe).Profile is AnnotationProfile owner && !IsGrouped(owner)
                    ? owner.Name : "\u0000" + RevitIds.IdOf(run.LongestPipe.Id),
                RevitText.ToFeet(500), RevitText.ToFeet(5), out var dipGroups);
            foreach (var parts in dipGroups.Values)
                dipParts.AddRange(parts.OrderByDescending(part => part.LengthMm).Skip(1));
            eligible = eligible.Except(shortBranches).Except(dipParts).ToList();
            var eligibleIds = new HashSet<long>(eligible.SelectMany(run => run.Pipes).Select(pipe => RevitIds.IdOf(pipe.Id)));
            var skipped = plan.Skipped.Where(skip => !skip.PipeIds.Any(eligibleIds.Contains)).Select(skip => (object)new Dictionary<string, object>
            {
                ["pipeIds"] = skip.PipeIds, ["reason"] = skip.Reason,
            }).ToList();
            foreach (var run in shortBranches)
                skipped.Add(Skip(run, "short_single_branch", "Одиночное ответвление короче 500 мм не маркируется."));
            foreach (var run in dipParts)
                skipped.Add(Skip(run, "dip_part", "Часть ветки с перепадом: марка стоит на самой длинной части."));
            var questions = new List<object>();
            var untagged = new List<PipeRun>();
            foreach (PipeRun run in eligible)
            {
                if (run.IsRiser && !tagRisers)
                    skipped.Add(Skip(run, "riser", "Опуски и подъёмы не маркируются (tagRisers=false)."));
                else if (run.Pipes.Any(pipe => taggedIds.Contains(RevitIds.IdOf(pipe.Id))))
                    skipped.Add(Skip(run, "already_tagged", "На участке уже есть марка."));
                else if (Resolve(run.LongestPipe).Profile == null)
                {
                    var issues = run.Pipes.Select(Resolve).ToList();
                    var question = Skip(run, "unknown_system", "Укажите profile или systemMap, либо настройте профили проекта.");
                    question["systems"] = issues.Select(r => r.System).Where(value => !string.IsNullOrEmpty(value)).Distinct().ToArray();
                    question["matches"] = issues.SelectMany(r => r.Matches ?? Array.Empty<string>()).Distinct().ToArray();
                    question["details"] = issues.Select(r => r.Reason).Where(reason => !string.IsNullOrEmpty(reason)).Distinct().ToArray();
                    skipped.Add(question);
                    questions.Add(question);
                }
                else untagged.Add(run);
            }

            var groups = untagged.GroupBy(run => Resolve(run.LongestPipe).Profile).SelectMany(runs =>
                RevitCompat.SupportsMultiReferenceTags && IsGrouped(runs.Key)
                    ? PipeRuns.TagGroups(runs.Where(run => !run.IsRiser), tagGroupMaxMm, tagGroupHeightMm)
                        .Concat(runs.Where(run => run.IsRiser).Select(run => (IReadOnlyList<PipeRun>)new[] { run }))
                    : runs.Select(run => (IReadOnlyList<PipeRun>)new[] { run }))
                .Select(group => group.ToList()).ToList();

            var symbols = new FilteredElementCollector(doc).OfClass(typeof(FamilySymbol)).OfCategory(BuiltInCategory.OST_PipeTags)
                .Cast<FamilySymbol>().OrderBy(x => x.FamilyName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ThenBy(x => RevitIds.IdOf(x.Id)).ToList();
            var result = new Dictionary<string, object>
            {
                ["view"] = view.Name,
                ["dryRun"] = dryRun,
                ["created"] = 0,
                ["planned"] = new List<object>(),
                ["skipped"] = skipped,
                ["warnings"] = new List<string>(),
                ["questions"] = questions,
            };

            var settings = groups.ToDictionary(group => group, group =>
            {
                PipeRun run = group[0];
                AnnotationProfile active = Resolve(run.LongestPipe).Profile;
                bool inline = !run.IsRiser && !IsGrouped(active) && run.DnMm + 0.001 < active.MainDnMm;
                string lead = IsGrouped(active) ? active.TagGroup : inline ? active.TagBranchLeader : active.TagMain;
                if (run.IsRiser && !string.IsNullOrWhiteSpace(riserTagType)) lead = riserTagType;
                return (Profile: active, Inline: inline, InlineType: inline ? ResolveType(symbols, active.TagBranch) : null,
                    LeaderType: ResolveType(symbols, lead));
            });

            XYZ right = view.RightDirection;
            XYZ up = view.UpDirection;
            double width = RevitText.ToFeet(EstimatedWidthPaperMm * view.Scale);
            double height = RevitText.ToFeet(EstimatedHeightPaperMm * view.Scale);
            // Существующие размеры: подписи по реальному положению текста (DimensionOperations), чтобы голова марки не ложилась на них.
            // Препятствия вида (подписи и линии размеров, марки, текст, оборудование) собирает общий модуль Core/Annotations.
            var baseObstacles = AnnotationObstacles.Collect(doc, view);
            var frame = ViewFrame.Of(view);
            var working = baseObstacles.Copy();
            var blockedTotals = new Dictionary<string, int>();
            var placements = new List<Placement>();
            var warnings = (List<string>)result["warnings"];
            if (!string.IsNullOrWhiteSpace(tagType))
                warnings.Add("Типы марок берутся из профиля. Аргумент tagType больше не применяется.");
            if (Math.Abs(distancePaperMm - 12) > 1e-9)
                warnings.Add("Расстояние до выноски задаёт профиль. Измените leaderOffsetPaperMm в настройках профиля.");
            if (!RevitCompat.SupportsMultiReferenceTags && settings.Values.Any(item => IsGrouped(item.Profile)))
                warnings.Add("Revit 2021: для ВПВ создаётся отдельная марка каждой трубы.");
            // Реальные рамки марок: пробные марки создаются и откатываются, габарит читается один раз после Regenerate.
            // Рамка не центрирована на голове (текст идёт от головы в одну сторону), оценка по центру ошибалась на сотни миллиметров.
            var probes = settings.SelectMany(item => new[]
                {
                    (Group: item.Key, Symbol: item.Value.InlineType, Inline: true),
                    (Group: item.Key, Symbol: item.Value.LeaderType, Inline: false),
                }).Where(item => item.Symbol != null);
            var frames = dryRun ? new Dictionary<(List<PipeRun>, bool), ViewBox>() : MeasureTagFrames(doc, view, probes);
            foreach (List<PipeRun> group in groups)
            {
                PipeRun run = group[0];
                var policy = settings[group];
                if ((policy.Inline && policy.InlineType == null) || (!policy.Inline && policy.LeaderType == null))
                {
                    foreach (PipeRun member in group)
                        skipped.Add(Skip(member, "unknown_tag_type", $"Проверьте тип марки в профиле «{policy.Profile.Name}»."));
                    continue;
                }
                frames.TryGetValue((group, false), out ViewBox measuredFrame);
                frames.TryGetValue((group, true), out ViewBox inlineFrame);
                ViewBox FrameAt(Candidate item)
                {
                    double x = frame.X(item.Head), y = frame.Y(item.Head);
                    ViewBox measured = item.Ends == null ? inlineFrame : measuredFrame;
                    if (measured != null) return measured.Moved(x, y);
                    double sin = Math.Abs(Math.Sin(item.Rotation)), cos = Math.Abs(Math.Cos(item.Rotation));
                    double textWidth = item.Ends == null ? RevitText.ToFeet(8 * view.Scale) : width;
                    return AnnotationBounds.HorizontalTag(x, y, textWidth * cos + height * sin, textWidth * sin + height * cos);
                }
                double groupWidth = measuredFrame != null ? measuredFrame.Right - measuredFrame.Left : width;
                MEPCurve pipe = run.LongestPipe;
                if (!(pipe.Location is LocationCurve pipeLocation))
                {
                    foreach (PipeRun member in group) skipped.Add(Skip(member, "no_reference", "Не найдена ось трубы для марки."));
                    continue;
                }

                XYZ axis = run.IsRiser ? right : right * run.Direction.DotProduct(right) + up * run.Direction.DotProduct(up);
                if (axis.GetLength() < 1e-9)
                {
                    foreach (PipeRun member in group) skipped.Add(Skip(member, "no_reference", "Не определено направление трубы на плане."));
                    continue;
                }

                axis = axis.Normalize();
                if (axis.DotProduct(right) < -1e-9 || (Math.Abs(axis.DotProduct(right)) <= 1e-9 && axis.DotProduct(up) < 0))
                    axis = axis.Negate();
                XYZ normal = up * axis.DotProduct(right) - right * axis.DotProduct(up);
                XYZ pipeMiddle = pipeLocation.Curve.Evaluate(0.5, true);

                // Середина перекрытия проекций всех участков группы вдоль направления главного участка.
                double middleShift = 0;
                if (!run.IsRiser)
                {
                    double low = double.MinValue, high = double.MaxValue;
                    foreach (PipeRun member in group)
                    {
                        double a0 = (member.Start - run.Start).DotProduct(run.Direction), a1 = (member.End - run.Start).DotProduct(run.Direction);
                        low = Math.Max(low, Math.Min(a0, a1));
                        high = Math.Min(high, Math.Max(a0, a1));
                    }
                    middleShift = group.Count > 1 && high > low
                        ? (low + high) / 2 : (pipeMiddle - run.Start).DotProduct(run.Direction);
                }
                XYZ middle = run.IsRiser ? pipeMiddle : run.Start + run.Direction * middleShift;

                double minAcross = 0, maxAcross = 0;
                foreach (PipeRun member in group)
                {
                    foreach (XYZ point in new[] { member.Start, member.End })
                    {
                        double across = (point - run.Start).DotProduct(normal);
                        minAcross = Math.Min(minAcross, across);
                        maxAcross = Math.Max(maxAcross, across);
                    }
                }

                // Концы выносок: ближайшая точка оси каждой трубы к точке на оси группы, сдвинутой на shift (у стояка — сама труба).

                Dictionary<long, XYZ> EndsAt(double shift)
                {
                    var ends = new Dictionary<long, XYZ>();
                    foreach (PipeRun member in group)
                    {
                        XYZ end;
                        if (member.LongestPipe.Location is LocationCurve memberLocation)
                        {
                            Curve curve = memberLocation.Curve;
                            XYZ target = run.IsRiser ? member.Start : middle + run.Direction * shift;
                            XYZ start = curve.GetEndPoint(0), direction = curve.GetEndPoint(1) - start;
                            double x = frame.X(direction), y = frame.Y(direction);
                            double length = x * x + y * y;
                            double fraction = length < 1e-12 ? 0.5 :
                                (frame.X(target - start) * x + frame.Y(target - start) * y) / length;
                            end = curve.Evaluate(Math.Max(0, Math.Min(1, fraction)), true);
                        }
                        else end = middle;
                        ends[RevitIds.IdOf(member.LongestPipe.Id)] = end;
                    }
                    return ends;
                }

                double available = run.IsRiser ? 2 * groupWidth :
                    Math.Abs((pipeLocation.Curve.GetEndPoint(1) - pipeLocation.Curve.GetEndPoint(0)).DotProduct(axis)) / 2;
                var candidates = new List<Candidate>();
                var inlinePipes = policy.Inline ? new HashSet<long>(run.Pipes.Select(pipeMember => RevitIds.IdOf(pipeMember.Id))) : null;
                if (policy.Inline)
                {
                    double angle = InlineAngle(frame, run);
                    // При расстановке марка без выноски ищет место по всей трубе (эталон ПТ): выноска — крайний случай.
                    // Предел noLeaderShiftMm относится к разводке уже стоящих марок, а не к выбору места новой.
                    double maxInline = available;
                    double fit = inlineFrame == null ? RevitText.ToFeet(4 * view.Scale) :
                        Math.Max(Math.Abs(inlineFrame.Left), Math.Abs(inlineFrame.Right)) * Math.Abs(Math.Cos(angle)) +
                        Math.Max(Math.Abs(inlineFrame.Bottom), Math.Abs(inlineFrame.Top)) * Math.Abs(Math.Sin(angle));
                    if (available >= fit)
                    {
                        maxInline = Math.Min(maxInline, available - fit);
                        // Текст над осью трубы (эталон ПТ: ≈1,5 мм на листе), «верх» текста поворачивается вместе с маркой.
                        XYZ textUp = up * Math.Cos(angle) - right * Math.Sin(angle);
                        XYZ lift = textUp * RevitText.ToFeet(Math.Max(0, policy.Profile.InlineOffsetPaperMm) * view.Scale);
                        foreach (double shift in AnnotationLayout.AlongShifts(maxInline, height))
                            candidates.Add(new Candidate { Head = middle + axis * shift + lift, Rotation = angle, Symbol = policy.InlineType });
                    }
                }
                double preferred = Math.Min(policy.Profile.LeaderOffsetPaperMm,
                    policy.Profile.MaxShiftMm / Math.Max(1, view.Scale));
                double maximum = Math.Min(maxDistancePaperMm, policy.Profile.MaxShiftMm / Math.Max(1, view.Scale));
                var distances = policy.LeaderType == null
                    ? new List<double>()
                    : AnnotationLayout.Distances(Math.Min(offsetPaperMm, preferred), preferred, maximum, view.Scale);
                if (run.IsRiser)
                {
                    var ends = EndsAt(0);
                    candidates.AddRange(AnnotationLayout.Around(distances)
                        .Select(step => new Candidate { Head = middle + right * step.Dx + up * step.Dy, Ends = ends, Symbol = policy.LeaderType }));
                }
                else
                {
                    // Голова и конец выноски сдвигаются вдоль трубы вместе: ближние сдвиги первыми.
                    var endsByShift = new Dictionary<double, Dictionary<long, XYZ>>();
                    // normal — сторона марки (ViewFrame.TagSide): другая сторона трубы отдана размерам.
                    foreach (SideCandidate side in AnnotationLayout.Sides(distances, AnnotationLayout.AlongShifts(available, groupWidth), true)
                        .Where(candidate => candidate.Side > 0))
                    {
                        if (!endsByShift.TryGetValue(side.Shift, out var ends)) endsByShift[side.Shift] = ends = EndsAt(side.Shift);
                        XYZ head = (side.Side > 0 ? middle + normal * maxAcross + normal * side.Distance
                            : middle + normal * minAcross - normal * side.Distance) + axis * side.Shift;
                        candidates.Add(new Candidate { Head = head, Ends = ends, Symbol = policy.LeaderType });
                    }
                }

                Verdict EvaluateCandidate(Candidate candidate) => working.Evaluate(
                    FrameAt(candidate), frame.X(candidate.Head), frame.Y(candidate.Head), LeaderEnds2D(candidate, frame),
                    Math.Cos(candidate.Rotation), Math.Sin(candidate.Rotation), candidate.Ends == null ? inlinePipes : null);
                var choice = AnnotationLayout.Choose(candidates, EvaluateCandidate, allowOverlap: allowOverlap);
                string inlineRejected = null;
                if (policy.Inline && choice.Found && choice.Chosen.Ends != null)
                {
                    var inlineOnly = candidates.Where(candidate => candidate.Ends == null).ToList();
                    inlineRejected = inlineOnly.Count == 0 ? "no_room_on_pipe"
                        : AnnotationLayout.Choose(inlineOnly, EvaluateCandidate, allowOverlap: false).Primary ?? "blocked";
                }
                bool overlap = choice.Overlap;
                Candidate chosen = choice.Found ? choice.Chosen : null;
                var blocked = choice.Blocked;
                if (chosen == null)
                {
                    string primary = choice.Primary;
                    blockedTotals[primary] = blockedTotals.TryGetValue(primary, out int total) ? total + 1 : 1;
                    foreach (PipeRun member in group)
                    {
                        bool missingLeader = policy.Inline && policy.LeaderType == null;
                        var skip = missingLeader
                            ? Skip(member, "unknown_tag_type", $"Для тесного участка задайте тип марки с выноской в профиле «{policy.Profile.Name}».")
                            : Skip(member, "no_reference", "Нет допустимой точки для марки рядом с трубой.");
                        skip["blockedBy"] = blocked;
                        skip["primaryBlocker"] = primary;
                        skipped.Add(skip);
                    }
                    continue;
                }

                placements.Add(new Placement
                {
                    Group = group,
                    Symbol = chosen.Symbol,
                    Profile = policy.Profile.Name,
                    InlinePipes = inlinePipes,
                    Head = chosen.Head,
                    CreatedHead = chosen.Head,
                    Candidates = candidates,
                    Rotation = chosen.Rotation,
                    LeaderEnds = chosen.Ends,
                    Overlap = overlap,
                    DirX = Math.Cos(chosen.Rotation),
                    DirY = Math.Sin(chosen.Rotation),
                    InlineRejected = inlineRejected,
                });
                working.Tags.Add(FrameAt(chosen));
            }
            if (!RevitCompat.SupportsPipeTagRotation && placements.Any(x =>
                Math.Abs(Math.Sin(x.Rotation)) > 1e-6 && Math.Abs(Math.Cos(x.Rotation)) > 1e-6))
                warnings.Add("Revit 2021: наклонная марка ориентируется по ближайшему горизонтальному или вертикальному направлению.");
            if (dryRun && placements.Count > 0 && frames.Count < placements.Count)
                warnings.Add("В предпросмотре габариты оценочные. При записи Revit проверяет реальные габариты марок.");

            var preview = placements.Select(p => new Dictionary<string, object>
            {
                ["pipeId"] = RevitIds.IdOf(p.Run.LongestPipe.Id),
                ["pipeIds"] = p.Group.SelectMany(member => member.Pipes).Select(pipe => RevitIds.IdOf(pipe.Id)).ToList(),
                ["groupSize"] = p.Group.Count,
                ["profile"] = p.Profile,
                ["hasLeader"] = p.LeaderEnds != null,
                ["leaderEndsMm"] = (p.LeaderEnds ?? new Dictionary<long, XYZ>()).ToDictionary(item => item.Key.ToString(),
                    item => (object)new[] { RevitText.ToMm(item.Value.X), RevitText.ToMm(item.Value.Y), RevitText.ToMm(item.Value.Z) }),
                ["tagTypeId"] = RevitIds.IdOf(p.Symbol.Id),
                ["isRiser"] = p.Run.IsRiser,
                ["headMm"] = new[] { RevitText.ToMm(p.Head.X), RevitText.ToMm(p.Head.Y), RevitText.ToMm(p.Head.Z) },
                ["angleDegrees"] = p.Rotation * 180 / Math.PI,
                ["overlap"] = p.Overlap,
                ["inlineRejected"] = p.InlineRejected,
            }).ToList();
            result["planned"] = preview;
            result["collisionReasons"] = blockedTotals;
            if (allowOverlap && placements.Any(p => p.Overlap))
                warnings.Add("Марки с наложениями сохраняются. Для снятия наложений включите arrange или вызовите arrange_annotations.");
            int placedWithOverlap = placements.Count(p => p.Overlap);
            if (!dryRun && placements.Count > 0)
                result["created"] = PlaceTags(doc, view, baseObstacles, placements, right, up, skipped, warnings, arrange, moveTextNotes, result, out placedWithOverlap, profile, systemMap, allowOverlap);
            if (!dryRun)
                for (int i = 0; i < placements.Count; i++) preview[i]["overlap"] = placements[i].Overlap;
            result["placedWithOverlap"] = placedWithOverlap;

            result["summary"] = dryRun
                ? $"Предпросмотр: запланировано марок {placements.Count}, пропущено {skipped.Count}."
                : $"Создано марок: {result["created"]}, пропущено {skipped.Count}.";
            return result;
        }

        private static int PlaceTags(Document doc, View view, AnnotationObstacles baseObstacles,
            List<Placement> placements, XYZ right, XYZ up, List<object> skipped, List<string> warnings,
            bool arrange, bool moveTextNotes, Dictionary<string, object> report, out int withOverlap,
            string profile, IReadOnlyDictionary<string, string> systemMap, bool allowOverlap)
        {
            var occupied = baseObstacles.Copy();
            int created = 0;
            withOverlap = 0;
            using (ViewSession.Open(doc, view))
            using (var transaction = ModelTransaction.Start(doc, "AerBIM: марки труб"))
            {
                var provisional = new List<(Placement Placement, IndependentTag Tag)>();
                var createdIds = new List<ElementId>();
                foreach (Placement placement in placements)
                {
                    IndependentTag tag = null;
                    try
                    {
                        if (!placement.Symbol.IsActive) placement.Symbol.Activate();
                        tag = RevitCompat.CreatePipeTag(doc, placement.Symbol.Id, view.Id, placement.Run.LongestPipe,
                            placement.Head, placement.Rotation, placement.Run.IsRiser);
                        RevitCompat.SetPipeTagRotation(tag, placement.Rotation, placement.Run.IsRiser);
                        provisional.Add((placement, tag));
                    }
                    catch (Exception ex) when (!(ex is Autodesk.Revit.Exceptions.RegenerationFailedException))
                    {
                        if (tag != null && tag.IsValidObject) doc.Delete(tag.Id);
                        AddFailure(placement, ex, skipped);
                    }
                }

                if (provisional.Count == 0) return 0;
                // После создания габариты всех марок становятся доступны за одно обновление модели.
                if (!arrange) doc.Regenerate();
                foreach (var item in provisional)
                {
                    Placement placement = item.Placement;
                    IndependentTag tag = item.Tag;
                    try
                    {
                        ViewBox bounds = arrange ? null : AnnotationBounds.TagBox(tag, view);
                        // Реальный габарит созданной марки (после общего Regenerate) сдвигается на каждого кандидата вместе с концами выносок.
                        var frame = ViewFrame.Of(view);
                        var choice = arrange || bounds == null ? new Choice<Candidate>() : AnnotationLayout.Choose(placement.Candidates.Where(candidate => candidate.Symbol.Id == placement.Symbol.Id &&
                            (candidate.Ends == null) == (placement.LeaderEnds == null)), candidate =>
                        {
                            XYZ delta = candidate.Head - placement.CreatedHead;
                            return occupied.Evaluate(bounds.Moved(delta.DotProduct(right), delta.DotProduct(up)),
                                frame.X(candidate.Head), frame.Y(candidate.Head), LeaderEnds2D(candidate, frame), placement.DirX, placement.DirY,
                                candidate.Ends == null ? placement.InlinePipes : null);
                        }, allowOverlap);
                        if (!arrange && bounds != null && !choice.Found && !allowOverlap)
                        {
                            doc.Delete(tag.Id);
                            skipped.Add(Skip(placement.Run, "overlap", "Реальные габариты марки пересекаются с аннотациями или моделью."));
                            continue;
                        }
                        Candidate chosen = choice.Found ? choice.Chosen : new Candidate
                        {
                            Head = placement.CreatedHead, Ends = placement.LeaderEnds,
                        };
                        bool overlap = choice.Found ? choice.Overlap : placement.Overlap;
                        if (!arrange && bounds == null)
                            warnings.Add($"Марка ID {RevitIds.IdOf(tag.Id)}: Revit не вернул габариты. Проверьте наложения на виде.");

                        XYZ movement = chosen.Head - placement.CreatedHead;
                        if (movement.GetLength() > 1e-9) tag.TagHeadPosition += movement;
                        placement.LeaderEnds = chosen.Ends;
                        placement.Overlap = overlap;
                        if (overlap) withOverlap++;
                        if (!arrange && bounds != null)
                            occupied.Tags.Add(bounds.Moved(movement.DotProduct(right), movement.DotProduct(up)));
                        // Выноски добавляем после выбора места: габарит марки без выносок не раздувается длиной линий.
                        if (placement.LeaderEnds != null) AddLeaders(tag, placement, warnings);
                        AnnotationMark.Set(tag, "tag_pipes");
                        createdIds.Add(tag.Id);
                        created++;
                    }
                    catch (Exception ex) when (!(ex is Autodesk.Revit.Exceptions.RegenerationFailedException))
                    {
                        if (tag.IsValidObject) doc.Delete(tag.Id);
                        AddFailure(placement, ex, skipped);
                    }
                }
                if (created > 0)
                {
                    if (arrange)
                    {
                        doc.Regenerate();
                        var left = ArrangeAnnotationsOperations.ArrangePlaced(doc, view, createdIds, moveTextNotes, warnings, report, profile, systemMap);
                        // После разводки наложение отмечается по самой марке, а не по оценке при планировании.
                        if (left != null)
                        {
                            withOverlap = 0;
                            foreach (var item in provisional.Where(item => item.Tag.IsValidObject))
                            {
                                item.Placement.Overlap = left.Contains(RevitIds.IdOf(item.Tag.Id));
                                if (item.Placement.Overlap) withOverlap++;
                            }
                        }
                    }
                    transaction.Commit();
                }
            }

            return created;
        }

        /// <summary>
        /// Рамка каждой марки относительно головы по пробным маркам. Пробные марки создаются в откатываемой транзакции (без записи в модель),
        /// один Regenerate на все. Если создать марку не удалось, группы в результате нет, планирование берёт оценку по умолчанию.
        /// </summary>
        private static Dictionary<(List<PipeRun>, bool), ViewBox> MeasureTagFrames(Document doc, View view,
            IEnumerable<(List<PipeRun> Group, FamilySymbol Symbol, bool Inline)> groups)
        {
            var result = new Dictionary<(List<PipeRun>, bool), ViewBox>();
            var targets = groups.Where(group => group.Group[0].LongestPipe.Location is LocationCurve).ToList();
            if (targets.Count == 0) return result;
            var frame = ViewFrame.Of(view);
            void Measure()
            {
                var created = new List<(List<PipeRun> Group, bool Inline, IndependentTag Tag)>();
                foreach (var target in targets)
                {
                    PipeRun run = target.Group[0];
                    MEPCurve pipe = run.LongestPipe;
                    FamilySymbol symbol = target.Symbol;
                    try
                    {
                        if (!symbol.IsActive) symbol.Activate();
                        XYZ head = ((LocationCurve)pipe.Location).Curve.Evaluate(0.5, true);
                        double rotation = target.Inline ? InlineAngle(frame, run) : 0;
                        var tag = RevitCompat.CreatePipeTag(doc, symbol.Id, view.Id, pipe, head, rotation, run.IsRiser);
                        RevitCompat.SetPipeTagRotation(tag, rotation, run.IsRiser);
                        created.Add((target.Group, target.Inline, tag));
                    }
                    catch (Autodesk.Revit.Exceptions.ApplicationException ex) when (!(ex is Autodesk.Revit.Exceptions.RegenerationFailedException))
                    {
                        PluginLog.Warn("tag_pipes.probe", $"Пробная марка для трубы {RevitIds.IdOf(pipe.Id)}: {ex.Message}");
                    }
                }
                if (created.Count == 0) return;
                doc.Regenerate();
                foreach (var item in created)
                {
                    XYZ head = item.Tag.TagHeadPosition;
                    var box = AnnotationBounds.TagBox(item.Tag, view);
                    if (box != null) result[(item.Group, item.Inline)] = box.Moved(-frame.X(head), -frame.Y(head));
                }
            }
            try
            {
                if (doc.IsModifiable)
                {
                    using (var probe = new SubTransaction(doc))
                    {
                        RevitTransactions.Start(probe);
                        try { Measure(); }
                        finally
                        {
                            if (probe.RollBack() != TransactionStatus.RolledBack)
                                throw new InvalidOperationException("Revit не откатил пробные марки.");
                        }
                    }
                }
                else
                {
                    // Транзакция не фиксируется: Dispose откатывает пробные марки.
                    using (ModelTransaction.Start(doc, "AerBIM: габариты марок")) Measure();
                }
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException ex) when (!(ex is Autodesk.Revit.Exceptions.RegenerationFailedException))
            {
                // Габариты не измерены: планирование идёт по оценке, причина в журнале.
                PluginLog.Warn("tag_pipes.probe", ex.Message);
                result.Clear();
            }
            return result;
        }

        private static void AddLeaders(IndependentTag tag, Placement placement, List<string> warnings)
        {
            var pipes = placement.Group.Select(run => (Element)run.LongestPipe).ToList();
            try
            {
                int tagged = RevitCompat.ConfigurePipeTagLeaders(tag, pipes, placement.LeaderEnds);
                if (tagged < pipes.Count && RevitCompat.SupportsMultiReferenceTags)
                    warnings.Add($"Марка трубы {RevitIds.IdOf(placement.Run.LongestPipe.Id)} охватила {tagged} из {pipes.Count} труб группы; остальные при повторе получат свою марку.");
            }
            catch (Exception ex) when (!(ex is Autodesk.Revit.Exceptions.RegenerationFailedException))
            {
                long id = RevitIds.IdOf(placement.Run.LongestPipe.Id);
                PluginLog.Warn("tag_pipes.leader", $"Труба ID {id}: {ex.Message}");
                warnings.Add($"Марка трубы {id}: не удалось охватить все трубы группы ({ex.Message}); при повторе остальные получат свою марку.");
                try { RevitCompat.ConfigurePipeTagLeaders(tag, pipes.Take(1).ToList(), placement.LeaderEnds); }
                catch (Exception inner) when (!(inner is Autodesk.Revit.Exceptions.RegenerationFailedException))
                {
                    PluginLog.Warn("tag_pipes.leader", $"Труба ID {id}: {inner.Message}");
                    warnings.Add($"Марка трубы {id}: выноска не задана ({inner.Message}).");
                }
            }
        }

        private static void AddFailure(Placement placement, Exception ex, List<object> skipped)
        {
            PluginLog.Warn("tag_pipes.item", $"Труба ID {RevitIds.IdOf(placement.Run.LongestPipe.Id)}: {ex.Message}");
            skipped.Add(Skip(placement.Run, "no_reference", ex.Message));
        }

        internal static FamilySymbol ResolveType(List<FamilySymbol> symbols, string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return null;
            var parts = name.Split(new[] { ':' }, 2);
            var matches = symbols.Where(x =>
                string.Equals(x.Name, parts[parts.Length - 1].Trim(), StringComparison.OrdinalIgnoreCase) &&
                (parts.Length == 1 || string.Equals(x.FamilyName, parts[0].Trim(), StringComparison.OrdinalIgnoreCase)))
                .Take(2).ToList();
            return matches.Count == 1 ? matches[0] : null;
        }

        private static double InlineAngle(ViewFrame frame, PipeRun run)
        {
            double angle = Math.Atan2(frame.Y(run.Direction), frame.X(run.Direction));
            if (angle > Math.PI / 2 + 1e-9) return angle - Math.PI;
            return angle < -Math.PI / 2 + 1e-9 ? angle + Math.PI : angle;
        }

        internal static bool IsGrouped(AnnotationProfile profile) =>
            string.Equals(profile.Name, "ВПВ", StringComparison.OrdinalIgnoreCase) ||
            (!string.IsNullOrWhiteSpace(profile.TagGroup) && string.IsNullOrWhiteSpace(profile.TagBranch));

        /// <summary>Одиночный участок: между его концами нет врезок и тройников.</summary>
        private static bool IsSinglePiece(PipeRun run) =>
            (run.Points ?? Array.Empty<PipeRunPoint>()).All(point => point.Fitting == null ||
                point.Position.DistanceTo(run.Start) <= RevitText.ToFeet(5) || point.Position.DistanceTo(run.End) <= RevitText.ToFeet(5));

        private static Dictionary<string, object> Skip(PipeRun run, string reason, string message) =>
            new Dictionary<string, object>
            {
                ["pipeId"] = RevitIds.IdOf(run.LongestPipe.Id),
                ["reason"] = reason,
                ["message"] = message,
            };

        private static IEnumerable<(double X, double Y)> LeaderEnds2D(Candidate candidate, ViewFrame frame) =>
            candidate.Ends?.Values.Select(end => (frame.X(end), frame.Y(end)));
    }
}
