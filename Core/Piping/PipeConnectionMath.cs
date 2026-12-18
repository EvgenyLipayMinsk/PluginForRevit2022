using System;
using System.Collections.Generic;

namespace PluginForRevit2022.Core.Piping
{
    internal static class PipeConnectionMath
    {
        internal static string ChooseComments(string preferred, IEnumerable<string> alternatives, out bool conflict)
        {
            string chosen = string.IsNullOrWhiteSpace(preferred) ? null : preferred;
            conflict = false;
            foreach (string value in alternatives ?? Array.Empty<string>())
            {
                if (string.IsNullOrWhiteSpace(value)) continue;
                if (chosen == null) chosen = value;
                else if (!string.Equals(chosen, value, StringComparison.Ordinal)) conflict = true;
            }
            return chosen;
        }

        /// <summary>
        /// Система по значению параметра: true — значения у обоих непустые и равны (латиница и кириллица, регистр не различаются),
        /// false — оба непустые и разные, null — значение пусто хотя бы у одной стороны, решает тип системы.
        /// </summary>
        internal static bool? SameByValue(string a, string b)
        {
            string x = SprinklerTargetRules.Normalize(a), y = SprinklerTargetRules.Normalize(b);
            if (x == null || y == null) return null;
            return string.Equals(x, y, StringComparison.Ordinal);
        }

        // Для отвода от фиксированной точки вертикальный отрезок только удлиняется.
        internal static bool BlocksFarther(double anchor, double checkedHeight, double candidateHeight) =>
            checkedHeight > anchor && candidateHeight >= checkedHeight ||
            checkedHeight < anchor && candidateHeight <= checkedHeight;

        internal static double SegmentDistanceSquared(double ax, double ay, double az, double bx, double by, double bz,
            double cx, double cy, double cz, double dx, double dy, double dz)
        {
            var a = new Point(ax, ay, az);
            var b = new Point(bx, by, bz);
            var c = new Point(cx, cy, cz);
            var d = new Point(dx, dy, dz);
            Point u = b - a, v = d - c, w = a - c;
            double distance = Math.Min(Math.Min(PointDistanceSquared(a, c, v), PointDistanceSquared(b, c, v)),
                Math.Min(PointDistanceSquared(c, a, u), PointDistanceSquared(d, a, u)));
            Point normal = Cross(u, v);
            double determinant = Dot(normal, normal);
            if (determinant > 0)
            {
                double t = Dot(Cross(v, w), normal) / determinant;
                double s = Dot(Cross(u, w), normal) / determinant;
                if (t >= 0 && t <= 1 && s >= 0 && s <= 1)
                {
                    Point delta = w + u * t - v * s;
                    distance = Math.Min(distance, Dot(delta, delta));
                }
            }
            return distance;
        }

        private static double PointDistanceSquared(Point point, Point start, Point direction)
        {
            Point diff = point - start;
            double lengthSquared = Dot(direction, direction);
            if (lengthSquared > 0)
            {
                double t = Math.Max(0, Math.Min(1, Dot(diff, direction) / lengthSquared));
                diff = diff - direction * t;
            }
            return Dot(diff, diff);
        }

        private static double Dot(Point a, Point b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;
        private static Point Cross(Point a, Point b) => new Point(
            a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X);

        private readonly struct Point
        {
            public readonly double X, Y, Z;
            public Point(double x, double y, double z) { X = x; Y = y; Z = z; }
            public static Point operator +(Point a, Point b) => new Point(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
            public static Point operator -(Point a, Point b) => new Point(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
            public static Point operator *(Point a, double s) => new Point(a.X * s, a.Y * s, a.Z * s);
        }
    }
}
