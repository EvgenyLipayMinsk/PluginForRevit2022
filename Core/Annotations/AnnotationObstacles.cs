using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;

namespace PluginForRevit2022.Core.Annotations
{
    /// <summary>Проекция на плоскость вида: координаты вправо (X) и вверх (Y) в футах.</summary>
    internal struct ViewFrame
    {
        public XYZ Right, Up;
        public static ViewFrame Of(View view) => new ViewFrame { Right = view.RightDirection, Up = view.UpDirection };
        public double X(XYZ p) => p.DotProduct(Right);
        public double Y(XYZ p) => p.DotProduct(Up);

        /// <summary>
        /// Сторона марки трубы на плане (решение пользователя, 2026-12-11): «верх» читаемого текста вдоль трубы —
        /// над горизонтальной трубой, слева от вертикальной. Размеры трубы ставятся с противоположной стороны.
        /// </summary>
        public XYZ TagSide(XYZ direction)
        {
            double x = X(direction), y = Y(direction);
            double length = Math.Sqrt(x * x + y * y);
            if (length < 1e-9) return Up;
            x /= length; y /= length;
            if (x < -1e-9 || (Math.Abs(x) <= 1e-9 && y < 0)) { x = -x; y = -y; }
            return Up * x - Right * y;
        }
    }

    /// <summary>Высота строки и ширина символа подписи в футах модели: размер текста типа × масштаб вида.</summary>
    internal struct TextMetrics
    {
        public double Height, CharWidth;
        public double Width(int chars) => CharWidth * chars;

        /// <summary>Параметры TEXT_SIZE и TEXT_WIDTH_SCALE типа размера (или типа текста); без типа — 2.5 мм на листе.</summary>
        public static TextMetrics Of(Element type, View view)
        {
            double size = type?.get_Parameter(BuiltInParameter.TEXT_SIZE)?.AsDouble() ?? 0;
            if (size <= 0) size = 2.5 / 304.8;
            double widthScale = type?.get_Parameter(BuiltInParameter.TEXT_WIDTH_SCALE)?.AsDouble() ?? 1;
            if (widthScale <= 0) widthScale = 1;
            double height = size * view.Scale;
            return new TextMetrics { Height = height, CharWidth = height * 0.8 * widthScale };
        }

        /// <summary>Число символов подписи размера по ValueString (не меньше 3).</summary>
        public static int Chars(string valueString) => Math.Max(3, (valueString ?? "").Length);
    }

    /// <summary>Габариты аннотаций на виде; для марок без габарита от Revit — оценка по тексту.</summary>
    internal static class AnnotationBounds
    {
        /// <summary>Габарит элемента на виде (get_BoundingBox) в координатах вида; null, если Revit его не вернул.</summary>
        public static ViewBox Of(Element element, View view)
        {
            BoundingBoxXYZ bbox = element.get_BoundingBox(view);
            // Если Revit не вернул габарит марки (чужие категории тоже), оцениваем по тексту вокруг головы: препятствие не теряется.
            if (bbox == null) return element is IndependentTag tag ? EstimatedTag(tag, view) : null;
            var frame = ViewFrame.Of(view);
            var corners = (from x in new[] { bbox.Min.X, bbox.Max.X }
                           from y in new[] { bbox.Min.Y, bbox.Max.Y }
                           from z in new[] { bbox.Min.Z, bbox.Max.Z }
                           select bbox.Transform.OfPoint(new XYZ(x, y, z))).ToList();
            return new ViewBox
            {
                Left = corners.Min(frame.X), Right = corners.Max(frame.X),
                Bottom = corners.Min(frame.Y), Top = corners.Max(frame.Y),
            };
        }

        /// <summary>
        /// Тело оборудования на виде: габарит твёрдых тел из геометрии вида. Габарит Revit у семейств с зоной действия
        /// (радиус рукава шкафа, зона орошения) охватывает полэтажа, поэтому линии в него не входят. Если тел нет
        /// (условное обозначение линиями), берём габарит, но не больше MaxEquipmentPaperMm на листе вокруг точки вставки.
        /// </summary>
        public static ViewBox EquipmentBody(Element element, View view)
        {
            var frame = ViewFrame.Of(view);
            ViewBox body = null;
            void Include(XYZ point)
            {
                double x = frame.X(point), y = frame.Y(point);
                if (body == null) { body = new ViewBox { Left = x, Right = x, Bottom = y, Top = y }; return; }
                body.Left = Math.Min(body.Left, x); body.Right = Math.Max(body.Right, x);
                body.Bottom = Math.Min(body.Bottom, y); body.Top = Math.Max(body.Top, y);
            }
            void Walk(GeometryElement geometry)
            {
                if (geometry == null) return;
                foreach (GeometryObject item in geometry)
                {
                    if (item is GeometryInstance instance) Walk(instance.GetInstanceGeometry());
                    else if (item is Solid solid && solid.Volume > 1e-9)
                        foreach (Edge edge in solid.Edges)
                            foreach (XYZ point in edge.Tessellate()) Include(point);
                }
            }
            Walk(element.get_Geometry(new Options { View = view }));
            if (body != null) return body;

            ViewBox box = Of(element, view);
            if (box == null) return null;
            XYZ origin = (element.Location as LocationPoint)?.Point;
            if (origin == null) return box;
            double half = RevitText.ToFeet(MaxEquipmentPaperMm / 2 * view.Scale);
            double cx = frame.X(origin), cy = frame.Y(origin);
            var clipped = new ViewBox
            {
                Left = Math.Max(box.Left, cx - half), Right = Math.Min(box.Right, cx + half),
                Bottom = Math.Max(box.Bottom, cy - half), Top = Math.Min(box.Top, cy + half),
            };
            return clipped.Right > clipped.Left && clipped.Top > clipped.Bottom ? clipped : ViewBox.Centered(cx, cy, 2 * half, 2 * half);
        }

        /// <summary>
        /// Реальные габариты голов марок с выносками: выноски временно выключаются, вид пересчитывается один раз,
        /// габариты читаются, изменения откатываются. Оценка по TagText ошибается у многострочных марок
        /// (строки склеены без перевода), а габарит с выноской охватывает всю линию.
        /// </summary>
        public static Dictionary<long, ViewBox> TagHeads(Document doc, View view)
        {
            var result = new Dictionary<long, ViewBox>();
            var tags = new FilteredElementCollector(doc, view.Id).OfClass(typeof(IndependentTag)).Cast<IndependentTag>()
                .Where(tag => tag.HasLeader).ToList();
            if (tags.Count == 0 || doc.IsReadOnly) return result;
            void Measure()
            {
                var heads = tags.ToDictionary(tag => tag.Id, tag => tag.TagHeadPosition);
                foreach (IndependentTag tag in tags)
                {
                    // Без выноски Revit может перенести голову к элементу: возвращаем её на место до пересчёта.
                    try { tag.HasLeader = false; tag.TagHeadPosition = heads[tag.Id]; }
                    catch (Autodesk.Revit.Exceptions.ApplicationException ex)
                    {
                        PluginLog.Warn("annotations.tag_head", $"Марка {RevitIds.IdOf(tag.Id)}: {ex.Message}");
                    }
                }
                doc.Regenerate();
                foreach (IndependentTag tag in tags)
                {
                    if (tag.HasLeader) continue;
                    BoundingBoxXYZ bbox = tag.get_BoundingBox(view);
                    if (bbox == null) continue;
                    // Если голова всё же сдвинулась, переносим габарит в исходное положение головы.
                    XYZ shift = heads[tag.Id] - tag.TagHeadPosition;
                    result[RevitIds.IdOf(tag.Id)] = Of(tag, view).Moved(shift.DotProduct(view.RightDirection), shift.DotProduct(view.UpDirection));
                }
            }
            if (doc.IsModifiable)
            {
                using (var probe = new SubTransaction(doc))
                {
                    RevitTransactions.Start(probe);
                    try { Measure(); }
                    finally
                    {
                        if (probe.RollBack() != TransactionStatus.RolledBack)
                            throw new InvalidOperationException("Revit не откатил временное выключение выносок.");
                    }
                }
            }
            else
            {
                // Предпросмотр: временная транзакция всегда откатывается (Dispose), модель не меняется.
                using (ModelTransaction.Start(doc, "AerBIM: габариты марок")) Measure();
            }
            return result;
        }

        /// <summary>
        /// Текст марки: по ширине — внутри рамки Revit (меньшая из рамки и оценки), по высоте — строки над головой (на полке).
        /// Без рамки — сама оценка.
        /// </summary>
        public static ViewBox FitText(ViewBox frame, ViewBox estimate)
        {
            if (frame == null) return estimate;
            double width = Math.Min(frame.Right - frame.Left, estimate.Right - estimate.Left);
            double cx = Clamp((estimate.Left + estimate.Right) / 2, frame.Left + width / 2, frame.Right - width / 2);
            // По высоте рамке не верим: у марок с выноской её верх относительно головы гуляет на 0,3–1 м
            // (замер после снятия выноски устаревший). Текст стоит на полке у головы: от головы вверх на высоту
            // строк, с запасом в четверть строки вниз и вверх (проверено на «Марка труб» видов «Этаж -1» и «-2»).
            double lines = estimate.Top - estimate.Bottom;
            double head = (estimate.Bottom + estimate.Top) / 2;
            return new ViewBox { Left = cx - width / 2, Right = cx + width / 2, Bottom = head - lines / 4, Top = head + lines * 1.25 };
        }

        private static double Clamp(double value, double low, double high) => high < low ? (low + high) / 2 : Math.Max(low, Math.Min(high, value));

        /// <summary>Предел условного обозначения оборудования без тел, мм на листе.</summary>
        public const double MaxEquipmentPaperMm = 20;

        /// <summary>Оценка габарита марки по тексту (TagText) вокруг головы: 2.2 мм на символ, 3.5 мм на строку, на листе.</summary>
        public static ViewBox EstimatedTag(IndependentTag tag, View view)
        {
            string[] lines = (tag.TagText ?? "").Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            int chars = Math.Max(6, lines.Length == 0 ? 0 : lines.Max(line => line.Length));
            var frame = ViewFrame.Of(view);
            XYZ head = tag.TagHeadPosition;
            return ViewBox.Centered(frame.X(head), frame.Y(head),
                RevitText.ToFeet(2.2 * view.Scale * chars), RevitText.ToFeet(3.5 * view.Scale * Math.Max(1, lines.Length)));
        }

        /// <summary>
        /// Габарит марки для разводки: реальная рамка Revit, суженная до текста (как у всех марок вида в AnnotationObstacles.Collect).
        /// Без габарита от Revit — оценка по тексту.
        /// </summary>
        public static ViewBox TagBox(IndependentTag tag, View view) => FitText(Of(tag, view), EstimatedTag(tag, view));

        /// <summary>Габарит горизонтальной марки заданного размера с головой в (x, y).</summary>
        public static ViewBox HorizontalTag(double x, double y, double width, double height) => ViewBox.Centered(x, y, width, height);
    }

    internal sealed class OwnedAnnotationObstacle
    {
        public Element Element;
        public OrientedBox Shape;
        public string Kind;
        public int Segment = -1;
        public XYZ Position;
        public XYZ Origin;
        public double SegmentLength;
    }

    /// <summary>
    /// Препятствия на виде: подписи и линии размеров, марки, текст, оборудование. Подписи размеров берутся по реальному
    /// положению текста (TextPosition), а не по габариту размера целиком.
    /// </summary>
    internal sealed class AnnotationObstacles
    {
        internal readonly List<OwnedAnnotationObstacle> Owners = new List<OwnedAnnotationObstacle>();
        public List<ViewBox> Tags = new List<ViewBox>();
        public List<ViewBox> Texts = new List<ViewBox>();
        public List<ViewBox> Equipment = new List<ViewBox>();
        public List<OrientedBox> Pipes = new List<OrientedBox>();
        public List<OrientedBox> Labels = new List<OrientedBox>();
        public List<OrientedBox> Strips = new List<OrientedBox>();
        private Dictionary<OrientedBox, long> _pipeIds = new Dictionary<OrientedBox, long>();
        private List<ViewBox> _labelBoxes = new List<ViewBox>();
        private Dictionary<long, ViewBox> _tagHeads;

        public void AddLabel(OrientedBox label)
        {
            Labels.Add(label);
            _labelBoxes.Add(label.Aabb());
        }

        public AnnotationObstacles Copy() => new AnnotationObstacles
        {
            Tags = new List<ViewBox>(Tags), Texts = new List<ViewBox>(Texts), Equipment = new List<ViewBox>(Equipment),
            Pipes = new List<OrientedBox>(Pipes), _tagHeads = _tagHeads, _pipeIds = _pipeIds,
            Labels = new List<OrientedBox>(Labels), Strips = new List<OrientedBox>(Strips), _labelBoxes = new List<ViewBox>(_labelBoxes),
        };

        /// <summary>Препятствия для размеров: линии и подписи существующих размеров, марки и текст (без оборудования).</summary>
        public List<OrientedBox> ForDimensions() =>
            Strips.Concat(Labels).Concat(Tags.Concat(Texts).Select(OrientedBox.FromBox)).ToList();

        /// <summary>Собирает препятствия вида. Класс RoomTag в OfClass недопустим, марки помещений, пространств и зон берутся по категориям.</summary>
        public static AnnotationObstacles Collect(Document doc, View view, bool owners = false, Dictionary<long, ViewBox> equipmentCache = null,
            bool exactTagHeads = false)
        {
            var result = new AnnotationObstacles();
            result._tagHeads = exactTagHeads ? AnnotationBounds.TagHeads(doc, view) : null;
            var frame = ViewFrame.Of(view);
            double halfWidth = RevitText.ToFeet(0.5 * view.Scale);
            foreach (Dimension dimension in new FilteredElementCollector(doc, view.Id).OfClass(typeof(Dimension)).Cast<Dimension>())
            {
                if (dimension is SpotDimension spot && spot.DimensionType?.StyleType == DimensionStyleType.SpotElevation &&
                    spot.IsTextPositionAdjustable())
                {
                    XYZ position = spot.TextPosition;
                    TextMetrics text = TextMetrics.Of(spot.SpotDimensionType, view);
                    var shape = OrientedBox.Label(frame.X(position), frame.Y(position), 1, 0,
                        text.Width(TextMetrics.Chars(spot.ValueString)), text.Height);
                    result.AddLabel(shape);
                    if (owners) result.Owners.Add(new OwnedAnnotationObstacle
                    { Element = spot, Shape = shape, Kind = ObstacleKind.DimensionLabel, Segment = -1,
                        Position = position, Origin = spot.Origin });
                    continue;
                }
                if (!(dimension is SpotDimension) && dimension.Curve is Line line && TryDimensionExtent(dimension, line, out XYZ a, out XYZ b))
                {
                    var strip = OrientedBox.Strip(frame.X(a), frame.Y(a), frame.X(b), frame.Y(b), halfWidth);
                    result.Strips.Add(strip);
                    if (owners) result.Owners.Add(new OwnedAnnotationObstacle
                    { Element = dimension, Shape = strip, Kind = ObstacleKind.DimensionLine, Position = (a + b) * 0.5 });
                    TextMetrics text = TextMetrics.Of(doc.GetElement(dimension.GetTypeId()), view);
                    double dx = frame.X(line.Direction), dy = frame.Y(line.Direction);
                    void AddDimensionLabel(int index, XYZ position, XYZ origin, double value, string display)
                    {
                        var label = OrientedBox.Label(frame.X(position), frame.Y(position), dx, dy, text.Width(TextMetrics.Chars(display)), text.Height);
                        result.AddLabel(label);
                        if (owners) result.Owners.Add(new OwnedAnnotationObstacle
                        { Element = dimension, Shape = label, Kind = ObstacleKind.DimensionLabel, Segment = index, Position = position, Origin = origin, SegmentLength = value });
                    }
                    if (dimension.Segments.Size > 0)
                    {
                        int index = 0;
                        foreach (DimensionSegment segment in dimension.Segments)
                        {
                            XYZ position = segment.IsTextPositionAdjustable() ? segment.TextPosition : segment.Origin;
                            AddDimensionLabel(index++, position, segment.Origin, Convert.ToDouble(segment.Value), segment.ValueString);
                        }
                    }
                    else
                    {
                        XYZ position = dimension.IsTextPositionAdjustable() ? dimension.TextPosition : dimension.Origin;
                        AddDimensionLabel(-1, position, dimension.Origin, dimension.Value ?? 0, dimension.ValueString);
                    }
                    continue;
                }
                ViewBox box = AnnotationBounds.Of(dimension, view);
                if (box == null) continue;
                var fallback = OrientedBox.FromBox(box);
                result.AddLabel(fallback);
                if (owners) result.Owners.Add(new OwnedAnnotationObstacle
                { Element = dimension, Shape = fallback, Kind = ObstacleKind.DimensionLabel });
            }

            result.AddBoxes(result.Tags, new FilteredElementCollector(doc, view.Id).OfClass(typeof(IndependentTag)), view, ObstacleKind.Tag, owners);
            result.AddBoxes(result.Texts, new FilteredElementCollector(doc, view.Id).OfClass(typeof(TextNote)), view, ObstacleKind.Text, owners);
            var spatialTags = new ElementMulticategoryFilter(new[]
                { BuiltInCategory.OST_RoomTags, BuiltInCategory.OST_MEPSpaceTags, BuiltInCategory.OST_AreaTags });
            result.AddBoxes(result.Texts, new FilteredElementCollector(doc, view.Id).WherePasses(spatialTags).WhereElementIsNotElementType(), view, ObstacleKind.Text, owners);
            var equipment = new ElementMulticategoryFilter(RevitCompat.PipeDeviceCategories);
            result.AddBoxes(result.Equipment, new FilteredElementCollector(doc, view.Id).WherePasses(equipment).WhereElementIsNotElementType(), view, ObstacleKind.Equipment, owners, equipmentCache);
            result.AddPipes(doc, view, owners);
            return result;
        }

        /// <summary>Трубы вида как области по наружному диаметру (стояк — квадрат). Минимальная толщина 0.5 мм на листе.</summary>
        private void AddPipes(Document doc, View view, bool owners)
        {
            var frame = ViewFrame.Of(view);
            double minHalf = RevitText.ToFeet(0.25 * view.Scale);
            foreach (MEPCurve pipe in new FilteredElementCollector(doc, view.Id).OfCategory(BuiltInCategory.OST_PipeCurves)
                .WhereElementIsNotElementType().OfType<MEPCurve>())
            {
                if (!((pipe.Location as LocationCurve)?.Curve is Line axis) || !axis.IsBound) continue;
                double outer = pipe.get_Parameter(BuiltInParameter.RBS_PIPE_OUTER_DIAMETER)?.AsDouble() ?? 0;
                double half = Math.Max(minHalf, (outer > 0 ? outer : pipe.Diameter) / 2);
                XYZ a = axis.GetEndPoint(0), b = axis.GetEndPoint(1);
                double ax = frame.X(a), ay = frame.Y(a), bx = frame.X(b), by = frame.Y(b);
                double length = Math.Sqrt((bx - ax) * (bx - ax) + (by - ay) * (by - ay));
                var shape = OrientedBox.Label((ax + bx) / 2, (ay + by) / 2, bx - ax, by - ay, Math.Max(length, 2 * half), 2 * half);
                Pipes.Add(shape);
                _pipeIds[shape] = RevitIds.IdOf(pipe.Id);
                if (owners) Owners.Add(new OwnedAnnotationObstacle { Element = pipe, Shape = shape, Kind = ObstacleKind.Pipe });
            }
        }

        private static bool TryDimensionExtent(Dimension dimension, Line line, out XYZ start, out XYZ end)
        {
            if (line.IsBound)
            {
                start = line.GetEndPoint(0);
                end = line.GetEndPoint(1);
                return true;
            }
            double min = double.PositiveInfinity, max = double.NegativeInfinity;
            void Include(XYZ center, double length)
            {
                double offset = (center - line.Origin).DotProduct(line.Direction);
                min = Math.Min(min, offset - length * 0.5);
                max = Math.Max(max, offset + length * 0.5);
            }
            if (dimension.Segments.Size > 0)
                foreach (DimensionSegment segment in dimension.Segments) Include(segment.Origin, Convert.ToDouble(segment.Value));
            else if (dimension.Value is double value) Include(dimension.Origin, value);
            start = end = null;
            if (!(max > min)) return false;
            start = line.Origin + line.Direction * min;
            end = line.Origin + line.Direction * max;
            return true;
        }

        private void AddBoxes(List<ViewBox> target, FilteredElementCollector collector, View view, string kind, bool owners,
            Dictionary<long, ViewBox> cache = null)
        {
            foreach (Element element in collector)
            {
                OrientedBox shape = element is TextNote note ? TextNoteShape(note, view) : null;
                ViewBox box = shape?.Aabb();
                if (box == null && kind == ObstacleKind.Equipment)
                {
                    // Оборудование разводка не двигает: тело считается один раз за прогон.
                    long id = RevitIds.IdOf(element.Id);
                    if (cache == null || !cache.TryGetValue(id, out box))
                    {
                        box = AnnotationBounds.EquipmentBody(element, view);
                        if (cache != null) cache[id] = box;
                    }
                }
                else if (box == null) box = AnnotationBounds.Of(element, view);
                if (element is IndependentTag tag)
                {
                    // Габарит Revit у марки — рамка метки семейства (часто шире и выше текста), а с выноской ещё и вся выноска.
                    // Берём рамку без выноски (замер или габарит марки без выноски) и сужаем её до оценки по тексту у головы.
                    ViewBox frame = null;
                    if (!tag.HasLeader) frame = box;
                    else if (_tagHeads != null && _tagHeads.TryGetValue(RevitIds.IdOf(tag.Id), out ViewBox measured)) frame = measured;
                    box = AnnotationBounds.FitText(frame, AnnotationBounds.EstimatedTag(tag, view));
                }
                if (box == null) continue;
                target.Add(box);
                if (!owners) continue;
                XYZ position = element is IndependentTag independent ? independent.TagHeadPosition :
                    element is TextNote text ? text.Coord : null;
                Owners.Add(new OwnedAnnotationObstacle
                { Element = element, Shape = shape ?? OrientedBox.FromBox(box), Kind = kind, Position = position });
            }
        }

        private static OrientedBox TextNoteShape(TextNote note, View view)
        {
            double width = note.Width * view.Scale, height = note.Height * view.Scale;
            if (!(width > 0) || !(height > 0)) return null;
            var frame = ViewFrame.Of(view);
            XYZ direction = note.BaseDirection;
            double offset = note.HorizontalAlignment == HorizontalTextAlignment.Center ? 0 :
                note.HorizontalAlignment == HorizontalTextAlignment.Right ? -width / 2 : width / 2;
            XYZ center = note.Coord + direction * offset - note.UpDirection * (height / 2);
            return OrientedBox.Label(frame.X(center), frame.Y(center), frame.X(direction), frame.Y(direction), width, height);
        }

        /// <summary>
        /// Проверка места для головы аннотации с габаритом box: марки, текст, подписи размеров и оборудование — любое наложение;
        /// линия размера — только параллельная направлению текста (dirX, dirY); выноска из точки (headX, headY) не должна пересекать подписи.
        /// </summary>
        public Verdict Evaluate(ViewBox box, double headX, double headY, IEnumerable<(double X, double Y)> leaderEnds, double dirX, double dirY, HashSet<long> inlinePipes = null)
        {
            string first = null;
            double score = 0;
            void Hit(string reason, double amount) { if (first == null) first = reason; score += amount; }
            foreach (ViewBox other in Tags) if (other.Overlaps(box)) Hit(ObstacleKind.Tag, other.OverlapArea(box));
            foreach (ViewBox other in Texts) if (other.Overlaps(box)) Hit(ObstacleKind.Text, other.OverlapArea(box));
            foreach (ViewBox other in _labelBoxes) if (other.Overlaps(box)) Hit(ObstacleKind.DimensionLabel, other.OverlapArea(box));
            foreach (ViewBox other in Equipment) if (other.Overlaps(box)) Hit(ObstacleKind.Equipment, other.OverlapArea(box));
            OrientedBox oriented = OrientedBox.FromBox(box);
            foreach (OrientedBox pipe in Pipes)
                if ((inlinePipes == null || !_pipeIds.TryGetValue(pipe, out long id) || !inlinePipes.Contains(id)) && pipe.Overlaps(oriented))
                    Hit(ObstacleKind.Pipe, 0.5 * box.Area);
            foreach (OrientedBox strip in Strips)
            {
                // Голова на линии размера мешает, только если линия параллельна тексту марки; под углом — допустимо.
                if (strip.IsParallelTo(dirX, dirY) && strip.Overlaps(oriented)) Hit(ObstacleKind.DimensionLine, 0.1 * box.Area);
            }
            if (leaderEnds != null && AnnotationGeometry.LeaderCrosses(headX, headY, leaderEnds, _labelBoxes))
                Hit(ObstacleKind.LeaderCross, 0.25 * box.Area);
            return new Verdict { Reason = first, Score = score };
        }
    }
}
