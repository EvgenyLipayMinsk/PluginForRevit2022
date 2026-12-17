using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using PluginForRevit2022.Core.Piping;

namespace PluginForRevit2022.Core.Annotations
{
    internal static class AnnotationArranger
    {
        private sealed class Part
        {
            public long Id => RevitIds.IdOf(Source.Element.Id);
            public OwnedAnnotationObstacle Source;
            public OrientedBox Box;
            public XYZ Point;
            public List<XYZ> Ends;
            public bool HasLeader;
            /// <summary>Элементы, которые маркирует марка: марка на своём оборудовании не конфликтует с ним.</summary>
            public HashSet<long> Tagged;
            private ViewBox _extent;

            /// <summary>Габарит части вместе с выносками: быстрый отсев пар, которые не могут конфликтовать.</summary>
            public ViewBox Extent(ViewFrame frame)
            {
                if (_extent != null) return _extent;
                ViewBox box = Box.Aabb();
                var extent = new ViewBox { Left = box.Left, Right = box.Right, Bottom = box.Bottom, Top = box.Top };
                if (HasLeader && Point != null)
                {
                    foreach (XYZ point in Ends.Concat(new[] { Point }))
                    {
                        double x = frame.X(point), y = frame.Y(point);
                        extent.Left = Math.Min(extent.Left, x); extent.Right = Math.Max(extent.Right, x);
                        extent.Bottom = Math.Min(extent.Bottom, y); extent.Top = Math.Max(extent.Top, y);
                    }
                }
                return _extent = extent;
            }
        }

        private sealed class Move
        {
            public Part Source;
            public XYZ Delta;
            public List<Part> Replacement;
            public bool AddLeader;
            public ElementId LeaderType;
            public ElementId PreviousType;
            public TagOrientation PreviousOrientation;
            public double PreviousRotation;
            public int Cost;
            public double Shift;
        }

        internal static Dictionary<string, object> Arrange(Document doc, View view, ICollection<ElementId> ids,
            IEnumerable<string> categories, bool onlyPlaced, double maxShiftMm, double noLeaderShiftMm,
            int batchSize, bool dryRun, bool moveTextNotes = true, bool includeConflictingNeighbors = false,
            string profile = null, IReadOnlyDictionary<string, string> systemMap = null)
        {
            if (view == null || view.IsTemplate ||
                !(view is ViewPlan || view is ViewSection || view is ViewDrafting || view.ViewType == ViewType.Legend || (view is View3D spatial && spatial.IsLocked && !spatial.IsPerspective)))
                throw new ArgumentException("Выберите 2D-вид с аннотациями или закреплённый ортогональный 3D-вид.");
            if (!ValidDistance(maxShiftMm) || maxShiftMm > 3000 || !ValidDistance(noLeaderShiftMm))
                throw new ArgumentException("Укажите допустимое смещение от 0 до 3000 мм и неотрицательный порог выноски.");
            if (batchSize <= 0) throw new ArgumentException("Размер пакета должен быть положительным.");
            if (!dryRun && !doc.IsModifiable) throw new InvalidOperationException("Разводка требует открытой транзакции.");

            ViewFrame frame = ViewFrame.Of(view);
            var warnings = new List<string>();
            var skipped = new List<Dictionary<string, object>>();
            var moved = new List<Dictionary<string, object>>();
            var errors = new Dictionary<long, string>();
            // Сдвиги, не подтверждённые после регенерации: на следующем проходе пробуем снова от реального габарита.
            var rejections = new Dictionary<long, string>();
            var chosenCategories = new HashSet<string>(categories ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);
            EquipmentCache = new Dictionary<long, ViewBox>();
            PipeTolerance = RevitText.ToFeet(0.5 * view.Scale);
            var scene = Capture(doc, view, warnings);
            var wanted = new HashSet<long>((ids ?? Array.Empty<ElementId>()).Select(RevitIds.IdOf));
            bool all = ids == null && !includeConflictingNeighbors;
            var tracked = new HashSet<long>(all ? scene.Where(part => Category(part) != null).Select(part => part.Id) : wanted);
            if (includeConflictingNeighbors)
            {
                foreach (var pair in Conflicts(scene, tracked, frame))
                {
                    if (Category(pair.A) != null) tracked.Add(pair.A.Id);
                    if (Category(pair.B) != null) tracked.Add(pair.B.Id);
                }
            }

            var movable = new HashSet<long>();
            var profiles = AnnotationProfiles.Read(doc);
            var activeProfiles = new Dictionary<long, AnnotationProfile>();
            var questions = new List<Dictionary<string, object>>();
            var tagTypes = new List<FamilySymbol>();
            if (scene.Any(part => part.Source.Element is IndependentTag))
                tagTypes = new FilteredElementCollector(doc).OfClass(typeof(FamilySymbol)).OfCategory(BuiltInCategory.OST_PipeTags)
                    .Cast<FamilySymbol>().ToList();
            var marked = new HashSet<long>();
            foreach (long id in tracked.OrderBy(item => item))
            {
                var part = scene.FirstOrDefault(item => item.Id == id && Category(item) != null);
                string category = part == null ? null : Category(part);
                string reason = category == null || (chosenCategories.Count > 0 && !chosenCategories.Contains(category)) ||
                    (!moveTextNotes && category == "textNotes") ||
                    (view is View3D && !(part?.Source.Element is IndependentTag || part?.Source.Element is SpotDimension))
                    ? "out_of_scope" : null;
                if (reason == null)
                {
                    if (part.Source.Element.Pinned) reason = "pinned";
                    else
                    {
                        bool isMarked = AnnotationMark.IsPlaced(part.Source.Element);
                        if (isMarked || (includeConflictingNeighbors && wanted.Contains(id))) marked.Add(id);
                        if (onlyPlaced && !isMarked) reason = "not_placed";
                    }
                }
                if (reason == null)
                {
                    var targets = ProfileTargets(part.Source.Element).Distinct().ToList();
                    if (targets.Count > 0)
                    {
                        var resolutions = targets.Select(element =>
                            AnnotationProfiles.Resolve(doc, view, element, profile, systemMap, profiles)).ToList();
                        var active = resolutions[0].Profile;
                        if (active == null || resolutions.Any(item => item.Profile != active))
                        {
                            reason = "unknown_system";
                            questions.Add(new Dictionary<string, object>
                            {
                                ["id"] = id, ["message"] = "Укажите profile или systemMap, либо настройте профили проекта.",
                                ["systems"] = resolutions.Select(item => item.System).Where(value => !string.IsNullOrEmpty(value)).Distinct().ToArray(),
                                ["matches"] = resolutions.SelectMany(item => item.Matches ?? Array.Empty<string>()).Distinct().ToArray(),
                                ["details"] = resolutions.Select(item => item.Reason).Where(value => !string.IsNullOrEmpty(value)).Distinct().ToArray(),
                            });
                        }
                        else activeProfiles[id] = active;
                    }
                }
                if (reason == null) movable.Add(id);
                else skipped.Add(new Dictionary<string, object> { ["id"] = id, ["reason"] = reason });
            }

            int before = Conflicts(scene, tracked, frame).Count;
            double shiftLimit = RevitText.ToFeet(maxShiftMm);
            double leaderLimit = RevitText.ToFeet(noLeaderShiftMm);
            var baseline = scene.Where(part => part.Point != null).ToDictionary(Key, part => part.Point);
            int iterations = 0;
            // Почему у аннотации не нашлось места: число отклонённых кандидатов по причинам (для отчёта).
            var blocked = new Dictionary<long, Dictionary<string, int>>();
            while (iterations < 3)
            {
                var available = new HashSet<long>(movable.Where(id => !errors.ContainsKey(id)));
                bool changed = false;
                while (available.Count > 0)
                {
                    var batch = new List<Move>();
                    var start = scene.ToList();
                    var conflicts = Conflicts(scene, tracked, frame);
                    var index = new SceneIndex(scene, frame, RevitText.ToFeet(20 * view.Scale));
                    // Пары разбираются по очереди: в каждой двигаем более дешёвого участника (порядок Q2),
                    // кандидаты строятся только для двух участников пары, а не для всего вида.
                    foreach (var pair in conflicts)
                    {
                        if (batch.Count >= batchSize) break;
                        Part first = Current(scene, pair.A), second = Current(scene, pair.B);
                        if (first == null || second == null || Conflict(first, second, frame, leaders: false) == null) continue;
                        var active = new HashSet<long>(new[] { first.Id, second.Id }.Where(available.Contains));
                        if (active.Count == 0) continue;
                        var actions = Candidates(doc, view, scene, active, baseline, shiftLimit, leaderLimit, frame, activeProfiles, tagTypes);
                        var firstParts = scene.Where(part => part.Id == first.Id).ToList();
                        var secondParts = scene.Where(part => part.Id == second.Id).ToList();
                        var choice = AnnotationLayout.ChooseMove(actions, action => active.Contains(action.Source.Id) &&
                                (action.Cost == 4 || Key(action.Source) == Key(action.Source.Id == first.Id ? first : second)),
                            action => action.Cost, action => marked.Contains(action.Source.Id), action => action.Shift,
                            shiftLimit, action => Resolves(action, action.Source.Id == first.Id ? secondParts : firstParts, frame)
                                ? EvaluateMove(action, index, frame) : new Verdict { Reason = "pair_unresolved", Score = 1 });
                        if (!choice.Found)
                        {
                            foreach (long id in active) blocked[id] = choice.Blocked;
                            continue;
                        }
                        Move actionChosen = choice.Chosen;
                        available.Remove(actionChosen.Source.Id);
                        foreach (Part old in scene.Where(part => part.Id == actionChosen.Source.Id)) index.Remove(old);
                        scene.RemoveAll(part => part.Id == actionChosen.Source.Id);
                        scene.AddRange(actionChosen.Replacement);
                        foreach (Part added in actionChosen.Replacement) index.Add(added);
                        batch.Add(actionChosen);
                    }
                    if (batch.Count == 0) break;
                    changed = true;
                    if (dryRun)
                    {
                        foreach (Move action in batch) moved.Add(MoveReport(action, action.Source.Point + action.Delta));
                        continue;
                    }

                    scene = ApplyVerifiedBatch(doc, view, batch, start, baseline, shiftLimit, frame, errors, rejections, warnings, moved);
                }

                if (!changed) break;
                iterations++;
            }

            var remaining = Conflicts(scene, tracked, frame);
            var unresolved = remaining.SelectMany(pair =>
                    new[] { (Part: pair.A, With: pair.B, pair.Reason), (Part: pair.B, With: pair.A, pair.Reason) })
                .Where(item => tracked.Contains(item.Part.Id))
                .GroupBy(item => (item.Part.Id, Other: item.With.Id))
                .Select(group => group.First())
                .OrderBy(item => item.Part.Id).ThenBy(item => item.With.Id)
                .Select(item => new Dictionary<string, object>
                {
                    ["id"] = item.Part.Id, ["conflictWithId"] = item.With.Id,
                    ["boxMm"] = BoxMm(item.Part.Box), ["withBoxMm"] = BoxMm(item.With.Box),
                    ["reason"] = errors.TryGetValue(item.Part.Id, out string error) ? error :
                        rejections.TryGetValue(item.Part.Id, out string rejection) ? rejection :
                        movable.Contains(item.Part.Id) ? item.Reason : "fixed_obstacle",
                    ["candidatesBlocked"] = blocked.TryGetValue(item.Part.Id, out var why) ? why : null,
                }).ToList();
            return new Dictionary<string, object>
            {
                ["estimated"] = dryRun, ["moved"] = moved, ["unresolved"] = unresolved, ["skipped"] = skipped, ["questions"] = questions,
                ["conflictsBefore"] = before, ["conflictsAfter"] = remaining.Count, ["iterations"] = iterations,
                ["warnings"] = warnings.Distinct().ToList(),
            };
        }

        private static Part Current(List<Part> scene, Part part)
        {
            var key = Key(part);
            return scene.FirstOrDefault(item => item.Id == part.Id && Key(item).Equals(key));
        }

        /// <summary>Габарит в мм (лево, низ, право, верх) по осям вида: для разбора оставшихся конфликтов.</summary>
        private static double[] BoxMm(OrientedBox box)
        {
            ViewBox aabb = box.Aabb();
            return new[] { RevitText.ToMm(aabb.Left), RevitText.ToMm(aabb.Bottom), RevitText.ToMm(aabb.Right), RevitText.ToMm(aabb.Top) }
                .Select(value => Math.Round(value, MidpointRounding.AwayFromZero)).ToArray();
        }

        internal static IEnumerable<(long Id, long OtherId, string Reason)> InspectConflicts(Document doc, View view,
            ISet<long> annotationIds, List<string> warnings)
        {
            EquipmentCache = new Dictionary<long, ViewBox>();
            PipeTolerance = RevitText.ToFeet(0.5 * view.Scale);
            var scene = Capture(doc, view, warnings);
            var conflicts = Conflicts(scene, new HashSet<long>(annotationIds), ViewFrame.Of(view));
            foreach (var pair in conflicts)
            {
                if (annotationIds.Contains(pair.A.Id)) yield return (pair.A.Id, pair.B.Id, pair.Reason);
                if (annotationIds.Contains(pair.B.Id)) yield return (pair.B.Id, pair.A.Id, pair.Reason);
            }
        }

        private static IEnumerable<Element> ProfileTargets(Element annotation)
        {
            if (annotation is IndependentTag tag)
                return ArrangeAnnotationsOperations.TagTargets(tag).Where(ArrangeAnnotationsOperations.IsPipe);
            if (annotation is Dimension dimension)
                return ArrangeAnnotationsOperations.AnnotationTargets(dimension).Where(element =>
                    ArrangeAnnotationsOperations.IsPipe(element) || ArrangeAnnotationsOperations.IsSprinkler(element));
            return Enumerable.Empty<Element>();
        }

        private static bool ValidDistance(double value) => value >= 0 && !double.IsInfinity(value);

        private static string Category(Part part)
        {
            if (part.Source.Element is IndependentTag) return "tags";
            if (part.Source.Element is Dimension) return "dimensions";
            if (part.Source.Element is TextNote) return "textNotes";
            return null;
        }

        private static (long, string, int) Key(Part part) => (part.Id, part.Source.Kind, part.Source.Segment);

        [ThreadStatic] private static Dictionary<long, ViewBox> EquipmentCache;
        [ThreadStatic] private static double PipeTolerance;

        private static OrientedBox Shrunk(OrientedBox box, double by) => new OrientedBox
        {
            Cx = box.Cx, Cy = box.Cy, Ux = box.Ux, Uy = box.Uy, IsStrip = box.IsStrip,
            Hu = Math.Max(0, box.Hu - by), Hv = Math.Max(0, box.Hv - by),
        };

        private static List<Part> Capture(Document doc, View view, List<string> warnings)
        {
            var result = new List<Part>();
            foreach (OwnedAnnotationObstacle owner in AnnotationObstacles.Collect(doc, view, owners: true, equipmentCache: EquipmentCache, exactTagHeads: true).Owners)
            {
                var part = new Part { Source = owner, Box = owner.Shape, Point = owner.Position, Ends = new List<XYZ>() };
                try
                {
                    if (owner.Element is IndependentTag tagged)
                        part.Tagged = new HashSet<long>(RevitCompat.TaggedLocalElements(tagged).Select(RevitIds.IdOf));
                    if (owner.Element is IndependentTag tag && tag.HasLeader)
                    {
                        part.HasLeader = true;
                        part.Ends.AddRange(RevitCompat.AnnotationTagEnds(tag));
                        if (part.Ends.Count == 0) part.Ends.AddRange(TagAnchors(tag));
                    }
                    else if (owner.Element is TextNote note)
                    {
                        part.Ends.AddRange(note.GetLeaders().Select(leader => leader.End));
                        part.HasLeader = part.Ends.Count > 0;
                    }
                    else if (owner.Kind == ObstacleKind.DimensionLabel && owner.Origin != null &&
                        owner.Element is Dimension dimension && dimension.HasLeader)
                    {
                        part.HasLeader = true;
                        part.Ends.Add(owner.Origin);
                    }
                }
                catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ApplicationException || ex is InvalidOperationException)
                {
                    warnings.Add($"ID {part.Id}: не удалось прочитать выноску: {ex.Message}");
                }
                result.Add(part);
            }
            return result.OrderBy(part => part.Id).ThenBy(part => part.Source.Segment).ToList();
        }

        private static IEnumerable<XYZ> TagAnchors(IndependentTag tag)
        {
            Document doc = tag.Document;
            foreach (LinkElementId id in RevitCompat.TaggedElements(tag))
            {
                if (id.HostElementId != ElementId.InvalidElementId)
                {
                    Element host = doc.GetElement(id.HostElementId);
                    if (host != null && LinkScope.LocationOf(host) is XYZ location) yield return location;
                }
                else if (doc.GetElement(id.LinkInstanceId) is RevitLinkInstance link &&
                    link.GetLinkDocument()?.GetElement(id.LinkedElementId) is Element linked &&
                    LinkScope.LocationOf(linked) is XYZ linkedLocation)
                    yield return link.GetTotalTransform().OfPoint(linkedLocation);
            }
        }

        /// <summary>
        /// Пары конфликтов. Пересечение выноски с подписью здесь не считается: пользователь разрешил пересечение линий,
        /// а запрет новых пересечений проверяется при выборе сдвига. Перебор пар отсечён сортировкой по габаритам.
        /// </summary>
        private static List<(Part A, Part B, string Reason)> Conflicts(List<Part> scene, HashSet<long> tracked, ViewFrame frame)
        {
            var pairs = new Dictionary<(long, long), (Part A, Part B, string Reason)>();
            var sorted = scene.OrderBy(part => part.Extent(frame).Left).ToList();
            for (int i = 0; i < sorted.Count; i++)
            {
                Part a = sorted[i];
                double right = a.Extent(frame).Right;
                for (int j = i + 1; j < sorted.Count && sorted[j].Extent(frame).Left <= right; j++)
                {
                    Part b = sorted[j];
                    if (a.Id == b.Id || (!tracked.Contains(a.Id) && !tracked.Contains(b.Id))) continue;
                    var key = (Math.Min(a.Id, b.Id), Math.Max(a.Id, b.Id));
                    if (pairs.ContainsKey(key)) continue;
                    string conflict = Conflict(a, b, frame, leaders: false);
                    if (conflict != null) pairs.Add(key, (a, b, conflict));
                }
            }
            return pairs.Values.ToList();
        }

        private static bool Near(Part a, Part b, ViewFrame frame)
        {
            ViewBox x = a.Extent(frame), y = b.Extent(frame);
            return x.Left <= y.Right && y.Left <= x.Right && x.Bottom <= y.Top && y.Bottom <= x.Top;
        }

        private static string Conflict(Part a, Part b, ViewFrame frame, bool leaders = true)
        {
            if (a.Id == b.Id || !Near(a, b, frame)) return null;
            bool IsEquipment(Part part) => part.Source.Kind == ObstacleKind.Equipment;
            bool IsHead(Part part) => part.Source.Kind == ObstacleKind.Tag;
            bool IsPipe(Part part) => part.Source.Kind == ObstacleKind.Pipe;
            if (IsPipe(a) || IsPipe(b))
            {
                // Труба мешает только тексту: голове марки, подписи размера, примечанию. Линии и выноски через трубу допустимы.
                Part text = IsPipe(a) ? b : a;
                Part pipe = IsPipe(a) ? a : b;
                if (IsPipe(text) || IsEquipment(text) || text.Box.IsStrip ||
                    (IsHead(text) && !text.HasLeader && text.Tagged?.Contains(pipe.Id) == true)) return null;
                // Касание на краю не считается: оценка текста приблизительная, допуск PipeTolerance.
                return Shrunk(text.Box, PipeTolerance).Overlaps(IsPipe(a) ? a.Box : b.Box) ? ObstacleKind.Pipe : null;
            }
            if (IsEquipment(a) || IsEquipment(b))
            {
                Part head = IsHead(a) ? a : IsHead(b) ? b : null;
                Part body = IsEquipment(a) ? a : b;
                // Голова марки на своём же оборудовании не конфликт; выноска через оборудование допустима.
                if (head == null || (head.Tagged != null && head.Tagged.Contains(body.Id))) return null;
                return a.Box.Overlaps(b.Box) ? ObstacleKind.Equipment : null;
            }
            if (a.Box.IsStrip && b.Box.IsStrip)
                return a.Box.ConflictsWith(b.Box) ? ObstacleKind.DimensionLine : null;
            if (a.Box.IsStrip || b.Box.IsStrip)
            {
                OrientedBox line = a.Box.IsStrip ? a.Box : b.Box;
                OrientedBox text = a.Box.IsStrip ? b.Box : a.Box;
                if (line.IsParallelTo(text.Ux, text.Uy) && line.Overlaps(text)) return ObstacleKind.DimensionLine;
            }
            else if (a.Box.Overlaps(b.Box)) return b.Source.Kind;
            if (leaders && (HitsLeader(a, b, frame) || HitsLeader(b, a, frame))) return ObstacleKind.LeaderCross;
            return null;
        }

        private static bool HitsLeader(Part leader, Part obstruction, ViewFrame frame)
        {
            if (!leader.HasLeader || leader.Point == null || obstruction.Box.IsStrip) return false;
            ViewBox box = obstruction.Box.Aabb();
            return leader.Ends.Any(end => AnnotationGeometry.SegmentHitsBox(frame.X(leader.Point), frame.Y(leader.Point),
                frame.X(end), frame.Y(end), box));
        }

        /// <summary>
        /// Сдвиг засчитывается, только если снимает конфликт пары целиком: иначе, например, текст размера
        /// при наложении параллельных линий ходил бы туда и обратно между итерациями.
        /// </summary>
        /// <summary>
        /// Сдвигаемая часть больше не задевает второго участника пары. Остальные подписи того же размера
        /// (соседние сегменты цепочки, стоящие на том же месте) разбираются своими сдвигами следом.
        /// </summary>
        private static bool Resolves(Move move, List<Part> others, ViewFrame frame) =>
            move.Replacement.Where(part => move.Cost == 4 || Key(part) == Key(move.Source))
                .All(part => others.All(other => Conflict(part, other, frame, leaders: false) == null));

        /// <summary>Сетка по габаритам частей сцены: проверка кандидата смотрит только соседей, а не весь вид.</summary>
        private sealed class SceneIndex
        {
            private readonly Dictionary<(long, long), List<Part>> _cells = new Dictionary<(long, long), List<Part>>();
            private readonly ViewFrame _frame;
            private readonly double _size;

            public SceneIndex(IEnumerable<Part> parts, ViewFrame frame, double size)
            {
                _frame = frame;
                _size = Math.Max(size, 1e-3);
                foreach (Part part in parts) Add(part);
            }

            private IEnumerable<(long, long)> Cells(ViewBox box)
            {
                long x0 = (long)Math.Floor(box.Left / _size), x1 = (long)Math.Floor(box.Right / _size);
                long y0 = (long)Math.Floor(box.Bottom / _size), y1 = (long)Math.Floor(box.Top / _size);
                for (long x = x0; x <= x1; x++)
                    for (long y = y0; y <= y1; y++) yield return (x, y);
            }

            public void Add(Part part)
            {
                foreach (var cell in Cells(part.Extent(_frame)))
                {
                    if (!_cells.TryGetValue(cell, out var list)) _cells[cell] = list = new List<Part>();
                    list.Add(part);
                }
            }

            public void Remove(Part part)
            {
                foreach (var cell in Cells(part.Extent(_frame)))
                    if (_cells.TryGetValue(cell, out var list)) list.Remove(part);
            }

            public IEnumerable<Part> Near(ViewBox box)
            {
                var seen = new HashSet<Part>();
                foreach (var cell in Cells(box))
                    if (_cells.TryGetValue(cell, out var list))
                        foreach (Part part in list)
                            if (seen.Add(part)) yield return part;
            }
        }

        private static Verdict EvaluateMove(Move move, SceneIndex scene, ViewFrame frame)
        {
            foreach (Part changed in move.Replacement)
            {
                if (changed.Source != move.Source.Source && move.Cost != 4) continue;
                Part before = changed.Source == move.Source.Source ? move.Source : null;
                foreach (Part other in scene.Near(changed.Extent(frame)))
                {
                    string reason = Conflict(changed, other, frame);
                    // Пересечение выноски, которое было до сдвига, не мешает: новые пересечения не создаём.
                    if (reason == ObstacleKind.LeaderCross && before != null && Conflict(before, other, frame) == ObstacleKind.LeaderCross)
                        continue;
                    if (reason != null) return new Verdict { Reason = reason, Score = 1 };
                }
            }
            return new Verdict();
        }

        private static IEnumerable<Move> Candidates(Document doc, View view, List<Part> scene, HashSet<long> active,
            Dictionary<(long, string, int), XYZ> baseline, double limit, double leaderLimit, ViewFrame frame,
            IReadOnlyDictionary<long, AnnotationProfile> profiles, List<FamilySymbol> tagTypes)
        {
            double minStep = RevitText.ToFeet(0.5 * view.Scale);
            var sceneById = scene.Where(part => active.Contains(part.Id)).GroupBy(part => part.Id);
            foreach (var group in sceneById)
            {
                var parts = group.ToList();
                foreach (Part part in parts.Where(value => value.Point != null))
                {
                    if (!baseline.TryGetValue(Key(part), out XYZ original)) continue;
                    OrientedBox box = part.Box;
                    XYZ along = frame.Right * box.Ux + frame.Up * box.Uy;
                    XYZ normal = frame.Right * -box.Uy + frame.Up * box.Ux;
                    double step = Math.Max(minStep, Math.Max(box.Hv, box.Hu / 4));
                    profiles.TryGetValue(part.Id, out AnnotationProfile profile);
                    double allowedShift = profile == null ? limit : Math.Min(limit, RevitText.ToFeet(profile.MaxShiftMm));
                    double allowedInline = profile == null ? leaderLimit : Math.Min(leaderLimit, RevitText.ToFeet(profile.NoLeaderShiftMm));
                    double leaderOffset = RevitText.ToFeet((profile?.LeaderOffsetPaperMm ?? 12) * view.Scale);
                    var distances = Steps(step, allowedShift);
                    ElementId leaderType = null;
                    IEnumerable<(XYZ Delta, int Cost, bool Leader)> moves;
                    if (part.Source.Element is IndependentTag tag)
                    {
                        var ends = part.Ends.Count > 0 ? part.Ends : TagAnchors(tag).ToList();
                        var candidates = AnnotationLayout.Around(distances)
                            .Select(point => frame.Right * point.Dx + frame.Up * point.Dy);
                        if (!part.HasLeader && ends.Count > 0)
                        {
                            XYZ anchor = ends[0];
                            XYZ origin = part.Point + frame.Right * frame.X(anchor - part.Point) + frame.Up * frame.Y(anchor - part.Point);
                            candidates = candidates.Concat(AnnotationLayout.Around(Steps(Math.Max(leaderOffset, minStep), allowedShift))
                                .Select(point => origin + frame.Right * point.Dx + frame.Up * point.Dy - part.Point));
                        }
                        bool FarEnough(XYZ delta) => ends.Count > 0 &&
                            ends.All(end => PlanDistance(part.Point + delta, end, frame) + 1e-8 >= leaderOffset);
                        var pipe = part.Tagged?.Count == 1 ? doc.GetElement(RevitIds.ToElementId(part.Tagged.First())) as MEPCurve : null;
                        // Марка трубы не переходит на сторону размеров (ViewFrame.TagSide): только своя сторона.
                        var firstTagged = part.Tagged?.Count > 0 ? doc.GetElement(RevitIds.ToElementId(part.Tagged.First())) as MEPCurve : null;
                        if (firstTagged != null && (firstTagged.Location as LocationCurve)?.Curve is Line taggedAxis &&
                            Math.Abs(taggedAxis.Direction.DotProduct(XYZ.BasisZ)) < 0.99)
                        {
                            XYZ tagSide = frame.TagSide(taggedAxis.Direction);
                            XYZ axisPoint = taggedAxis.GetEndPoint(0);
                            candidates = candidates.Where(delta =>
                                frame.X(part.Point + delta - axisPoint) * frame.X(tagSide) +
                                frame.Y(part.Point + delta - axisPoint) * frame.Y(tagSide) > 0).ToList();
                        }
                        bool profileInline = !part.HasLeader && profile != null && !PipeTagOperations.IsGrouped(profile) &&
                            pipe != null && RevitText.ToMm(pipe.Diameter) + 0.001 < profile.MainDnMm;
                        if (profileInline)
                        {
                            leaderType = PipeTagOperations.ResolveType(tagTypes, profile.TagBranchLeader)?.Id;
                            moves = InlineTagMoves(pipe, frame, part.Point, original, allowedInline, step)
                                .Select(delta => (delta, 1, false));
                            if (leaderType != null)
                                moves = moves.Concat(candidates.Where(FarEnough).Select(delta => (delta, 2, true)));
                        }
                        else if (profile != null)
                            moves = candidates.Where(delta => part.HasLeader || FarEnough(delta)).Select(delta => (delta, 1, !part.HasLeader));
                        else
                            moves = candidates.Where(delta => part.HasLeader || (part.Point + delta).DistanceTo(original) <= allowedInline || FarEnough(delta))
                                .Select(delta => (delta, 1, !part.HasLeader && (part.Point + delta).DistanceTo(original) > allowedInline));
                    }
                    else if (part.Source.Element is SpotDimension spot && part.Source.Origin != null && part.HasLeader)
                        moves = AnnotationLayout.Around(distances)
                            .Select(point => frame.Right * point.Dx + frame.Up * point.Dy)
                            .Where(delta => (part.Point + delta - part.Source.Origin).DotProduct(frame.Up) < 0)
                            .Select(delta => (delta, 3, false));
                    else if (part.Source.Element is TextNote)
                        moves = AnnotationLayout.Around(distances)
                            .Select(point => (frame.Right * point.Dx + frame.Up * point.Dy, 2, false));
                    else if (part.Source.Element is Dimension dimension && part.Source.Kind == ObstacleKind.DimensionLabel &&
                        part.Source.Origin != null && CanMoveText(dimension, part.Source.Segment))
                    {
                        var shifts = AnnotationLayout.AlongShifts(limit, Math.Max(minStep, box.Hu)).Where(delta => Math.Abs(delta) > 1e-8);
                        bool Inside(double delta) => Math.Abs((part.Point + along * delta - part.Source.Origin).DotProduct(along)) + box.Hu
                            <= Math.Max(0, part.Source.SegmentLength / 2) + 1e-8;
                        var inline = shifts.Where(Inside).Select(delta => (along * delta, 0, false));
                        // Текст, не влезающий в сегмент (Q3): вынос вдоль линии за сегмент с выноской, как и на другую сторону.
                        // За концом сегмента текст можно и отступить от линии в любую сторону: за цепочкой часто
                        // стоят соседний размер или труба, а сбоку от линии свободно.
                        var sideways = new[] { 0.0 }.Concat(distances.Take(4).SelectMany(distance => new[] { distance, -distance })).ToList();
                        var beyond = shifts.Where(delta => !Inside(delta))
                            .SelectMany(delta => sideways.Select(side => (along * delta + normal * side, 3, true)));
                        double oldSide = (part.Point - part.Source.Origin).DotProduct(normal);
                        var flipped = distances.SelectMany(distance => new[] { distance, -distance })
                            .Where(distance => Math.Abs(oldSide) < 1e-6 || distance * oldSide < 0)
                            .Select(distance => (normal * (distance - oldSide), 3, true));
                        moves = inline.Concat(flipped).Concat(beyond);
                    }
                    else if (part.Source.Element is Dimension pipeDimension && box.IsStrip)
                        moves = PipeLineShifts(doc, view, pipeDimension, part.Point, along, normal)
                            .Select(delta => (delta, 4, false));
                    else continue;

                    foreach (var option in moves)
                    {
                        double shift = (part.Point + option.Delta).DistanceTo(original);
                        if (shift > allowedShift + 1e-9 || option.Delta.GetLength() < 1e-8) continue;
                        var replacement = parts.Select(item => item == part || option.Cost == 4
                            ? MovePart(item, option.Delta, option.Leader && item == part, frame)
                            : item).ToList();
                        if (replacement.Any(item => item.Point != null && baseline.TryGetValue(Key(item), out XYZ anchor) &&
                            item.Point.DistanceTo(anchor) > limit + 1e-9)) continue;
                        yield return new Move
                        {
                            Source = part, Delta = option.Delta, AddLeader = option.Leader,
                            Cost = option.Cost, Shift = shift, Replacement = replacement,
                            LeaderType = option.Leader ? leaderType : null,
                        };
                    }
                }
            }
        }

        private static IEnumerable<XYZ> InlineTagMoves(MEPCurve pipe, ViewFrame frame, XYZ point, XYZ original,
            double limit, double step)
        {
            if (!((pipe.Location as LocationCurve)?.Curve is Line line) || !line.IsBound) yield break;
            XYZ start = line.GetEndPoint(0), vector = line.GetEndPoint(1) - start;
            XYZ projected = frame.Right * frame.X(vector) + frame.Up * frame.Y(vector);
            double length = projected.GetLength();
            if (length < 1e-9) yield break;
            XYZ axis = projected / length;
            double projectedLimit = limit * length / vector.GetLength();
            foreach (double distance in Steps(step, projectedLimit))
                foreach (double signed in new[] { distance, -distance })
                {
                    double position = (original + axis * signed - start).DotProduct(axis);
                    if (position >= 0 && position <= length) yield return original + axis * signed - point;
                }
        }

        private static List<double> Steps(double preferred, double limit)
        {
            if (limit <= 0) return new List<double>();
            double step = Math.Max(preferred, limit / 16);
            return Enumerable.Range(1, (int)Math.Min(16, Math.Floor(limit / step)))
                .Select(index => index * step).Concat(new[] { limit }).Distinct().OrderBy(distance => distance).ToList();
        }

        private static double PlanDistance(XYZ a, XYZ b, ViewFrame frame)
        {
            XYZ delta = a - b;
            double x = frame.X(delta), y = frame.Y(delta);
            return Math.Sqrt(x * x + y * y);
        }

        private static Part MovePart(Part old, XYZ delta, bool leader, ViewFrame frame)
        {
            var newBox = new OrientedBox
            {
                Cx = old.Box.Cx + frame.X(delta), Cy = old.Box.Cy + frame.Y(delta), Ux = old.Box.Ux, Uy = old.Box.Uy,
                Hu = old.Box.Hu, Hv = old.Box.Hv, IsStrip = old.Box.IsStrip,
            };
            var ends = old.Ends;
            if (leader && ends.Count == 0)
                ends = old.Source.Element is IndependentTag tag ? TagAnchors(tag).ToList() :
                    old.Source.Origin != null ? new List<XYZ> { old.Source.Origin } : new List<XYZ>();
            return new Part
            {
                Source = old.Source, Box = newBox, Point = old.Point == null ? null : old.Point + delta, Ends = ends,
                HasLeader = old.HasLeader || leader, Tagged = old.Tagged,
            };
        }

        private static bool CanMoveText(Dimension dimension, int segment) => segment < 0
            ? dimension.IsTextPositionAdjustable()
            : dimension.Segments.get_Item(segment).IsTextPositionAdjustable();

        private static IEnumerable<XYZ> PipeLineShifts(Document doc, View view, Dimension dimension, XYZ position, XYZ along, XYZ normal)
        {
            var pipes = dimension.References.Cast<Reference>()
                .Where(reference => reference.LinkedElementId == ElementId.InvalidElementId)
                .Select(reference => doc.GetElement(reference.ElementId)).OfType<MEPCurve>()
                .Where(pipe => RevitIds.IdOf(pipe.Category.Id) == (long)BuiltInCategory.OST_PipeCurves)
                .Select(pipe => (Pipe: pipe, Axis: (pipe.Location as LocationCurve)?.Curve as Line))
                .Where(item => item.Axis != null).ToList();
            double min = RevitText.ToFeet(4 * view.Scale);
            double max = 2 * min;
            var bands = new List<(double Low, double High)>();
            foreach (var item in pipes)
            {
                var axis = item.Axis;
                if (Math.Abs(axis.Direction.DotProduct(along)) < 0.996) continue;
                double center = (axis.GetEndPoint(0) - position).DotProduct(normal);
                double radius = (item.Pipe.get_Parameter(BuiltInParameter.RBS_PIPE_OUTER_DIAMETER)?.AsDouble() ?? item.Pipe.Diameter) / 2;
                bands.Add((center - radius, center + radius));
            }
            if (bands.Count == 0) yield break;
            double low = bands.Min(band => band.Low), high = bands.Max(band => band.High);
            // Только ближайшая к текущей линии сторона участка и допустимая полоса от наружной стенки трубы.
            double side = Math.Abs(low) < Math.Abs(high) ? -1 : 1;
            double edge = side < 0 ? low : high;
            foreach (double offset in new[] { min, (min + max) / 2, max })
                yield return normal * (edge + side * offset);
        }

        private static List<Part> ApplyVerifiedBatch(Document doc, View view, IReadOnlyList<Move> batch, List<Part> start,
            Dictionary<(long, string, int), XYZ> baseline, double limit, ViewFrame frame,
            Dictionary<long, string> errors, Dictionary<long, string> rejections, List<string> warnings, List<Dictionary<string, object>> moved)
        {
            var applied = new List<Move>();
            var accepted = new List<Move>();
            using (var trial = new SubTransaction(doc))
            {
                RevitTransactions.Start(trial);
                foreach (Move action in batch)
                {
                    if (errors.ContainsKey(action.Source.Id)) continue;
                    try { Apply(doc, view, action); applied.Add(action); }
                    catch (Exception ex) when (!(ex is Autodesk.Revit.Exceptions.RegenerationFailedException) &&
                        (ex is Autodesk.Revit.Exceptions.ApplicationException || ex is InvalidOperationException || ex is ArgumentException))
                    {
                        errors[action.Source.Id] = ex.Message;
                        warnings.Add($"ID {action.Source.Id}: {ex.Message}");
                    }
                }

                if (applied.Count > 0) doc.Regenerate();
                var actual = Trusted(Capture(doc, view, warnings), applied);
                var positions = actual.Where(part => part.Point != null).ToDictionary(Key);
                // Причина отказа после регенерации (null — сдвиг подтверждён); с ожидаемым и фактическим габаритом для разбора.
                string Rejection(Move action)
                {
                    if (!positions.TryGetValue(Key(action.Source), out Part found) ||
                        found.Point.DistanceTo(action.Source.Point) < 1e-8) return "Revit не сдвинул аннотацию.";
                    foreach (Part affected in actual.Where(part => part.Id == action.Source.Id &&
                        (action.Cost == 4 || Key(part) == Key(action.Source))))
                    {
                        if (affected.Point != null && baseline.TryGetValue(Key(affected), out XYZ original) &&
                            affected.Point.DistanceTo(original) > limit + 1e-7) return "Сдвиг превысил допустимый предел.";
                        // Реальный габарит марки после регенерации может отличаться от оценки. Сдвиг, который
                        // уменьшил число наложений, оставляем: следующий проход доводит его от реального габарита.
                        int after = actual.Count(other => Conflict(affected, other, frame, leaders: false) != null);
                        if (after == 0) continue;
                        Part previous = start.FirstOrDefault(part => Key(part) == Key(affected));
                        if (previous != null && after < start.Count(other => Conflict(previous, other, frame, leaders: false) != null)) continue;
                        foreach (Part other in actual)
                        {
                            string reason = Conflict(affected, other, frame, leaders: false);
                            if (reason == null) continue;
                            Part expected = action.Replacement.FirstOrDefault(part => Key(part) == Key(affected));
                            return $"После регенерации конфликт {reason} с ID {other.Id}: ожидался габарит " +
                                $"[{string.Join(", ", expected == null ? new double[0] : BoxMm(expected.Box))}], " +
                                $"фактический [{string.Join(", ", BoxMm(affected.Box))}], " +
                                $"точка {string.Join(", ", new[] { affected.Point.X, affected.Point.Y }.Select(v => RevitText.ToMm(v)))} " +
                                $"(ожидалась {string.Join(", ", new[] { action.Source.Point.X + action.Delta.X, action.Source.Point.Y + action.Delta.Y }.Select(v => RevitText.ToMm(v)))}).";
                        }
                    }
                    return null;
                }

                var why = applied.ToDictionary(action => action, Rejection);
                var rejected = applied.Where(action => why[action] != null).ToList();
                if (rejected.Count == 0)
                {
                    RevitTransactions.CommitOrThrow(trial);
                    foreach (Move action in applied)
                    {
                        rejections.Remove(action.Source.Id);
                        moved.Add(MoveReport(action, positions[Key(action.Source)].Point));
                    }
                    return actual;
                }

                // Один пересчёт на пакет: подтвердившиеся сдвиги остаются, неподтверждённые возвращаются на место поштучно,
                // без повторного применения и пересчёта всего пакета.
                foreach (Move action in rejected)
                {
                    try { Revert(doc, view, action); }
                    catch (Exception ex) when (!(ex is Autodesk.Revit.Exceptions.RegenerationFailedException) &&
                        (ex is Autodesk.Revit.Exceptions.ApplicationException || ex is InvalidOperationException || ex is ArgumentException))
                    {
                        // Вернуть не удалось: откатываем весь пакет, чтобы не оставить неподтверждённый сдвиг.
                        warnings.Add($"ID {action.Source.Id}: не удалось вернуть на место ({ex.Message}); пакет откатан.");
                        foreach (Move item in applied) errors[item.Source.Id] = "Пакет откатан: сдвиг не вернулся на место.";
                        if (trial.RollBack() != TransactionStatus.RolledBack)
                            throw new InvalidOperationException("Revit не откатил пробный пакет разводки.");
                        return Capture(doc, view, warnings);
                    }
                    rejections[action.Source.Id] = why[action];
                }
                doc.Regenerate();
                RevitTransactions.CommitOrThrow(trial);
                accepted = applied.Except(rejected).ToList();
                foreach (Move action in applied.Except(rejected))
                {
                    rejections.Remove(action.Source.Id);
                    moved.Add(MoveReport(action, positions[Key(action.Source)].Point));
                }
            }
            return Trusted(Capture(doc, view, warnings), accepted);
        }

        /// <summary>
        /// Габарит марки, прочитанный сразу после сдвига в той же транзакции, Revit отдаёт устаревшим: один край
        /// остаётся на старом месте (проверено на видах «Этаж -1» и «Этаж -2»). Голова при этом встаёт точно
        /// в расчётную точку, поэтому для сдвинутых марок берём расчётный габарит, сдвинутый вместе с головой.
        /// </summary>
        private static List<Part> Trusted(List<Part> captured, IEnumerable<Move> moves)
        {
            var expected = new Dictionary<(long, string, int), Part>();
            foreach (Move move in moves.Where(item => item.Source.Source.Element is IndependentTag))
                foreach (Part part in move.Replacement.Where(part => Key(part) == Key(move.Source)))
                    expected[Key(part)] = part;
            if (expected.Count == 0) return captured;
            return captured.Select(part => part.Point != null && expected.TryGetValue(Key(part), out Part estimate) &&
                    estimate.Point != null && part.Point.DistanceTo(estimate.Point) < RevitText.ToFeet(1)
                ? new Part { Source = part.Source, Box = estimate.Box, Point = part.Point, Ends = part.Ends, HasLeader = part.HasLeader, Tagged = part.Tagged }
                : part).ToList();
        }

        /// <summary>Возвращает аннотацию в положение до сдвига (голова, текст, примечание, линия) и прежнее состояние выноски.</summary>
        private static void Revert(Document doc, View view, Move move)
        {
            using (var sub = new SubTransaction(doc))
            {
                RevitTransactions.Start(sub);
                XYZ original = move.Source.Point;
                switch (move.Source.Source.Element)
                {
                    case IndependentTag tag:
                        if (move.AddLeader)
                        {
                            tag.HasLeader = false;
                            if (move.PreviousType != null) tag.ChangeTypeId(move.PreviousType);
                            tag.TagOrientation = move.PreviousOrientation;
                            RevitCompat.SetPipeTagRotation(tag, move.PreviousRotation, false);
                        }
                        tag.TagHeadPosition = original;
                        break;
                    case TextNote note:
                        var ends = note.GetLeaders().Select(leader => leader.End).ToList();
                        note.Coord = original;
                        var leaders = note.GetLeaders();
                        for (int i = 0; i < leaders.Count && i < ends.Count; i++) leaders[i].End = ends[i];
                        break;
                    case SpotDimension spot:
                        spot.TextPosition = original;
                        break;
                    case Dimension dimension when move.Cost == 4:
                        ElementTransformUtils.MoveElement(doc, dimension.Id, move.Delta.Negate());
                        break;
                    case Dimension dimension:
                        if (move.Source.Source.Segment < 0) dimension.TextPosition = original;
                        else dimension.Segments.get_Item(move.Source.Source.Segment).TextPosition = original;
                        if (move.AddLeader) dimension.HasLeader = move.Source.HasLeader;
                        break;
                }
                RevitTransactions.CommitOrThrow(sub);
            }
        }

        private static void Apply(Document doc, View view, Move move)
        {
            using (var sub = new SubTransaction(doc))
            {
                RevitTransactions.Start(sub);
                XYZ destination = move.Source.Point + move.Delta;
                switch (move.Source.Source.Element)
                {
                    case IndependentTag tag:
                        if (move.AddLeader)
                        {
                            move.PreviousOrientation = tag.TagOrientation;
                            move.PreviousRotation = RevitCompat.PipeTagRotation(tag);
                        }
                        if (move.LeaderType != null && tag.GetTypeId() != move.LeaderType)
                        {
                            move.PreviousType = tag.GetTypeId();
                            if (tag.ChangeTypeId(move.LeaderType) != ElementId.InvalidElementId)
                                throw new InvalidOperationException("Revit заменил элемент марки при смене её типа.");
                        }
                        RevitCompat.MoveAnnotationTag(tag, destination, move.AddLeader, view);
                        break;
                    case TextNote note:
                        var ends = note.GetLeaders().Select(leader => leader.End).ToList();
                        note.Coord = destination;
                        var leaders = note.GetLeaders();
                        for (int i = 0; i < leaders.Count && i < ends.Count; i++) leaders[i].End = ends[i];
                        break;
                    case SpotDimension spot:
                        spot.TextPosition = destination;
                        break;
                    case Dimension dimension when move.Cost == 4:
                        ElementTransformUtils.MoveElement(doc, dimension.Id, move.Delta);
                        break;
                    case Dimension dimension:
                        if (move.AddLeader) dimension.HasLeader = true;
                        if (move.Source.Source.Segment < 0) dimension.TextPosition = destination;
                        else dimension.Segments.get_Item(move.Source.Source.Segment).TextPosition = destination;
                        break;
                }
                RevitTransactions.CommitOrThrow(sub);
            }
        }

        private static Dictionary<string, object> MoveReport(Move move, XYZ actual)
        {
            XYZ before = move.Source.Point;
            double[] PointMm(XYZ point) => new[] { RevitText.ToMm(point.X), RevitText.ToMm(point.Y), RevitText.ToMm(point.Z) };
            return new Dictionary<string, object>
            {
                ["id"] = move.Source.Id, ["kind"] = Category(move.Source),
                ["what"] = move.Cost == 4 ? "line" : move.Cost == 1 ? "head" : move.Cost == 2 ? "textNote" : "text",
                ["oldPositionMm"] = PointMm(before), ["newPositionMm"] = PointMm(actual),
                ["shiftMm"] = RevitText.ToMm(actual.DistanceTo(before)), ["leaderEnabled"] = move.AddLeader,
            };
        }
    }
}