using System;
using System.Collections.Generic;
using System.Linq;

namespace PluginForRevit2022.Core.Annotations
{
    /// <summary>Прямоугольник в координатах вида (вправо, вверх), в футах. Не зависит от Revit API.</summary>
    internal sealed class ViewBox
    {
        public double Left, Right, Bottom, Top;

        public double Area => Math.Max(0, Right - Left) * Math.Max(0, Top - Bottom);

        public static ViewBox Centered(double x, double y, double width, double height) =>
            new ViewBox { Left = x - width / 2, Right = x + width / 2, Bottom = y - height / 2, Top = y + height / 2 };

        public bool Overlaps(ViewBox other) =>
            Left < other.Right && other.Left < Right && Bottom < other.Top && other.Bottom < Top;

        public double OverlapArea(ViewBox other) =>
            Math.Max(0, Math.Min(Right, other.Right) - Math.Max(Left, other.Left)) *
            Math.Max(0, Math.Min(Top, other.Top) - Math.Max(Bottom, other.Bottom));

        public ViewBox Moved(double dx, double dy) =>
            new ViewBox { Left = Left + dx, Right = Right + dx, Bottom = Bottom + dy, Top = Top + dy };
    }

    /// <summary>
    /// Ориентированный прямоугольник вида: полоса линии размера (IsStrip) или область текста (подпись, голова марки, заметка).
    /// </summary>
    internal sealed class OrientedBox
    {
        public double Cx, Cy, Ux, Uy, Hu, Hv;
        public bool IsStrip;

        public static OrientedBox FromBox(ViewBox box) => new OrientedBox
        {
            Cx = (box.Left + box.Right) / 2, Cy = (box.Bottom + box.Top) / 2, Ux = 1, Uy = 0,
            Hu = (box.Right - box.Left) / 2, Hv = (box.Top - box.Bottom) / 2,
        };

        /// <summary>Тонкая полоса вдоль отрезка a-b.</summary>
        public static OrientedBox Strip(double ax, double ay, double bx, double by, double halfWidth)
        {
            double length = Math.Sqrt((bx - ax) * (bx - ax) + (by - ay) * (by - ay));
            return new OrientedBox
            {
                IsStrip = true, Cx = (ax + bx) / 2, Cy = (ay + by) / 2,
                Ux = length < 1e-9 ? 1 : (bx - ax) / length, Uy = length < 1e-9 ? 0 : (by - ay) / length,
                Hu = length / 2, Hv = halfWidth,
            };
        }

        /// <summary>Область текста с центром в (cx, cy), вытянутая вдоль направления (dx, dy).</summary>
        public static OrientedBox Label(double cx, double cy, double dx, double dy, double width, double height)
        {
            double length = Math.Sqrt(dx * dx + dy * dy);
            if (length < 1e-9) { dx = 1; dy = 0; length = 1; }
            return new OrientedBox { Cx = cx, Cy = cy, Ux = dx / length, Uy = dy / length, Hu = width / 2, Hv = height / 2 };
        }

        public ViewBox Aabb()
        {
            var c = Corners();
            return new ViewBox { Left = c.Min(p => p.X), Right = c.Max(p => p.X), Bottom = c.Min(p => p.Y), Top = c.Max(p => p.Y) };
        }

        public bool Overlaps(OrientedBox o)
        {
            var axes = new[] { (Ux, Uy), (-Uy, Ux), (o.Ux, o.Uy), (-o.Uy, o.Ux) };
            foreach (var (ax, ay) in axes)
            {
                double d = Math.Abs((o.Cx - Cx) * ax + (o.Cy - Cy) * ay);
                double ra = Hu * Math.Abs(Ux * ax + Uy * ay) + Hv * Math.Abs(-Uy * ax + Ux * ay);
                double rb = o.Hu * Math.Abs(o.Ux * ax + o.Uy * ay) + o.Hv * Math.Abs(-o.Uy * ax + o.Ux * ay);
                if (d >= ra + rb) return false;
            }
            return true;
        }

        /// <summary>Параллельна ли ось (в пределах 5°) направлению (dx, dy).</summary>
        public bool IsParallelTo(double dx, double dy)
        {
            double length = Math.Sqrt(dx * dx + dy * dy);
            return length > 1e-9 && Math.Abs(Ux * dy - Uy * dx) / length <= AnnotationGeometry.ParallelLimit;
        }

        /// <summary>
        /// Конфликт: полосы линий — только параллельные (в пределах 5°) и перекрывающиеся; тексты — любое наложение.
        /// Линия против текста и пересечение линий под углом конфликтом не считаются.
        /// </summary>
        public bool ConflictsWith(OrientedBox o)
        {
            if (IsStrip != o.IsStrip || !Overlaps(o)) return false;
            return !IsStrip || Math.Abs(Ux * o.Uy - Uy * o.Ux) < AnnotationGeometry.ParallelLimit;
        }

        /// <summary>Площадь пересечения (отсечение выпуклых многоугольников).</summary>
        public double OverlapArea(OrientedBox o)
        {
            var polygon = Corners();
            foreach (var (a, b) in o.Edges())
            {
                var input = polygon;
                polygon = new List<(double X, double Y)>();
                for (int k = 0; k < input.Count; k++)
                {
                    var cur = input[k];
                    var prev = input[(k + input.Count - 1) % input.Count];
                    bool curIn = Side(a, b, cur) >= 0, prevIn = Side(a, b, prev) >= 0;
                    if (curIn != prevIn)
                    {
                        double t = Side(a, b, prev) / (Side(a, b, prev) - Side(a, b, cur));
                        polygon.Add((prev.X + (cur.X - prev.X) * t, prev.Y + (cur.Y - prev.Y) * t));
                    }
                    if (curIn) polygon.Add(cur);
                }
                if (polygon.Count == 0) return 0;
            }
            double area = 0;
            for (int k = 0; k < polygon.Count; k++)
            {
                var p = polygon[k]; var q = polygon[(k + 1) % polygon.Count];
                area += p.X * q.Y - q.X * p.Y;
            }
            return Math.Abs(area) / 2;
        }

        private static double Side((double X, double Y) a, (double X, double Y) b, (double X, double Y) p) =>
            (b.X - a.X) * (p.Y - a.Y) - (b.Y - a.Y) * (p.X - a.X);

        public List<(double X, double Y)> Corners()
        {
            double vx = -Uy, vy = Ux;
            return new List<(double X, double Y)>
            {
                (Cx - Ux * Hu - vx * Hv, Cy - Uy * Hu - vy * Hv), (Cx + Ux * Hu - vx * Hv, Cy + Uy * Hu - vy * Hv),
                (Cx + Ux * Hu + vx * Hv, Cy + Uy * Hu + vy * Hv), (Cx - Ux * Hu + vx * Hv, Cy - Uy * Hu + vy * Hv),
            };
        }

        private IEnumerable<((double X, double Y), (double X, double Y))> Edges()
        {
            var c = Corners();
            for (int k = 0; k < 4; k++) yield return (c[k], c[(k + 1) % 4]);
        }
    }

    internal static class AnnotationGeometry
    {
        /// <summary>Синус 5°: линии размеров в пределах этого угла считаются параллельными.</summary>
        public static readonly double ParallelLimit = Math.Sin(5 * Math.PI / 180);

        /// <summary>Пересекает ли отрезок (x0,y0)-(x1,y1) прямоугольник (Лианга-Барски).</summary>
        public static bool SegmentHitsBox(double x0, double y0, double x1, double y1, ViewBox box)
        {
            double dx = x1 - x0, dy = y1 - y0, t0 = 0, t1 = 1;
            return Clip(-dx, x0 - box.Left, ref t0, ref t1) && Clip(dx, box.Right - x0, ref t0, ref t1) &&
                   Clip(-dy, y0 - box.Bottom, ref t0, ref t1) && Clip(dy, box.Top - y0, ref t0, ref t1) && t0 < t1;
        }

        /// <summary>Выноска (отрезок голова → конец) пересекает любой из прямоугольников.</summary>
        public static bool LeaderCrosses(double headX, double headY, IEnumerable<(double X, double Y)> ends, IEnumerable<ViewBox> boxes)
        {
            var list = boxes as IList<ViewBox> ?? boxes.ToList();
            foreach (var end in ends)
                foreach (ViewBox box in list)
                    if (SegmentHitsBox(headX, headY, end.X, end.Y, box)) return true;
            return false;
        }

        private static bool Clip(double p, double q, ref double t0, ref double t1)
        {
            if (Math.Abs(p) < 1e-12) return q >= 0;
            double r = q / p;
            if (p < 0) { if (r > t1) return false; if (r > t0) t0 = r; }
            else { if (r < t0) return false; if (r < t1) t1 = r; }
            return true;
        }
    }
}
