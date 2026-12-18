using System;
using System.Collections.Generic;
using System.Linq;
using ARBM.CableJournalExporter.Models;
using Autodesk.Revit.DB;
using PluginForRevit2022.Core;

namespace ARBM.CableJournalExporter.Services
{
    /// <summary>
    /// Путь между устройствами разных этажей по нарисованным линиям: от устройства по стыкам линий до перехода,
    /// через парные переходы на другой этаж и снова по линиям. К переходу может подходить сколько угодно линий
    /// (отдельные кабели, концы кольца): берётся самый короткий путь из дошедших, подводы между собой не сопоставляются.
    /// </summary>
    internal sealed class ShaftRouteFinder
    {
        internal sealed class Route
        {
            public long Id;
            public long Level;
            public XYZ A;
            public XYZ B;
            public string Comment;
            public CableInstallation Installation;
        }

        private sealed class Line
        {
            public Route Route;
            public RouteLengthCalculator.Graph.Node A;
            public RouteLengthCalculator.Graph.Node B;
            public readonly List<(double T, RouteLengthCalculator.Graph.Node Node)> Stops =
                new List<(double, RouteLengthCalculator.Graph.Node)>();
        }

        private const double Foot = 304.8;
        private const double MarkerReach = 300 / Foot;
        private const double SamePoint = 1e-6;

        private readonly double _joint;
        private readonly double _deviceReach;
        private readonly Dictionary<long, List<Line>> _lines;
        private readonly HashSet<RouteLengthCalculator.Graph.Node> _markers = new HashSet<RouteLengthCalculator.Graph.Node>();

        internal RouteLengthCalculator.Graph Graph { get; } = new RouteLengthCalculator.Graph();

        /// <param name="jointMm">Наибольший зазор, при котором линии считаются соединёнными.</param>
        /// <param name="deviceReachMm">Устройство подключается ко всем линиям в этом радиусе и всегда к ближайшей.</param>
        /// <param name="joinCrossings">Соединять линии, пересекающиеся серединами.</param>
        internal ShaftRouteFinder(IEnumerable<Route> routes, IEnumerable<(CableWalk.ShaftPort Lower, CableWalk.ShaftPort Upper)> shafts,
            double jointMm, double deviceReachMm, bool joinCrossings)
        {
            _joint = jointMm / Foot;
            _deviceReach = deviceReachMm / Foot;
            _lines = routes.GroupBy(route => route.Level).ToDictionary(group => group.Key, group => group.Select(route =>
            {
                var line = new Line { Route = route, A = Graph.AddNode(route.A), B = Graph.AddNode(route.B) };
                line.Stops.Add((0, line.A));
                line.Stops.Add((1, line.B));
                return line;
            }).ToList());

            foreach (var lines in _lines.Values)
                for (int i = 0; i < lines.Count; i++)
                    for (int j = i + 1; j < lines.Count; j++)
                    {
                        if (!SameComment(lines[i].Route.Comment, lines[j].Route.Comment)) continue;
                        JoinEnds(lines[i], lines[j]);
                        JoinEnds(lines[j], lines[i]);
                        if (joinCrossings) JoinCrossing(lines[i], lines[j]);
                    }

            ConnectMarkers(shafts);

            foreach (var line in _lines.Values.SelectMany(lines => lines))
            {
                line.Stops.Sort((first, second) => first.T.CompareTo(second.T));
                for (int i = 1; i < line.Stops.Count; i++)
                    Graph.AddEdge(line.Stops[i - 1].Node, line.Stops[i].Node, line.Route.Installation, line.Route.Id);
            }
        }

        /// <summary>Длина в футах или бесконечность. Следующий расчёт не видит устройств предыдущего.</summary>
        internal double Find(XYZ from, long fromLevel, XYZ to, long toLevel, out bool fromReachesShaft, out bool toReachesShaft)
        {
            var temporary = new List<RouteLengthCalculator.Graph.Edge>();
            try
            {
                var start = Attach(from, fromLevel, temporary);
                var end = Attach(to, toLevel, temporary);
                double length = Graph.FindShortestPath(start, end);
                fromReachesShaft = ReachesShaft(start);
                toReachesShaft = ReachesShaft(end);
                return length;
            }
            finally
            {
                foreach (var edge in temporary) Graph.RemoveEdge(edge);
            }
        }

        /// <summary>Путь по точным стыкам — обход: через зазоры и пересечения он минимум в полтора раза и на 10 м короче.</summary>
        internal static bool IsDetour(double exactFeet, double looseFeet) =>
            exactFeet > looseFeet * 1.5 && exactFeet - looseFeet > 10000 / Foot;

        /// <summary>
        /// Путь вдвое и минимум на 30 м длиннее, чем через ближайший переход вдоль осей: длину нужно проверить.
        /// Если подходящих переходов нет, сравнивать не с чем — false.
        /// </summary>
        internal static bool IsTooLong(double feet, XYZ from, long fromLevel, XYZ to, long toLevel,
            IEnumerable<(CableWalk.ShaftPort Lower, CableWalk.ShaftPort Upper)> shafts)
        {
            double Along(XYZ a, XYZ b) => Math.Abs(a.X - b.X) + Math.Abs(a.Y - b.Y);
            var markers = shafts.SelectMany(shaft => new[] { shaft.Lower, shaft.Upper }).Distinct().ToList();
            double expected = double.PositiveInfinity;
            foreach (var entry in markers.Where(marker => marker.Level == fromLevel))
                foreach (var exit in markers.Where(marker => marker.Level == toLevel))
                    expected = Math.Min(expected, Along(from, entry.Point) + Along(entry.Point, exit.Point) +
                        Math.Abs(entry.Point.Z - exit.Point.Z) + Along(exit.Point, to));
            return feet > expected * 2 && feet - expected > 30000 / Foot;
        }

        private void ConnectMarkers(IEnumerable<(CableWalk.ShaftPort Lower, CableWalk.ShaftPort Upper)> shafts)
        {
            var nodes = new Dictionary<CableWalk.ShaftPort, RouteLengthCalculator.Graph.Node>();
            RouteLengthCalculator.Graph.Node MarkerNode(CableWalk.ShaftPort marker)
            {
                if (nodes.TryGetValue(marker, out var node)) return node;
                nodes.Add(marker, node = Graph.AddNode(marker.Point));
                node.IsShaftNode = true;
                _markers.Add(node);
                if (!_lines.TryGetValue(marker.Level, out var lines)) return node;
                foreach (var line in lines.Where(line => SameComment(line.Route.Comment, marker.Comment)))
                {
                    double t = Project(marker.Point, line.Route, out XYZ projection, out double distance);
                    if (distance > MarkerReach) continue;
                    Graph.AddEdge(Stop(line, t, projection), node, line.Route.Installation).Length = distance;
                }
                return node;
            }

            foreach (var (lower, upper) in shafts)
                Graph.AddEdge(MarkerNode(lower), MarkerNode(upper)).IsShaftTransit = true;
        }

        private void JoinEnds(Line source, Line target)
        {
            foreach (var end in new[] { source.A, source.B })
            {
                double t = Project(end.Point, target.Route, out XYZ projection, out double distance);
                if (distance <= _joint) Graph.AddEdge(end, Stop(target, t, projection)).Length = distance;
            }
        }

        private void JoinCrossing(Line first, Line second)
        {
            XYZ a = first.Route.A, b = first.Route.B, c = second.Route.A, d = second.Route.B;
            double ux = b.X - a.X, uy = b.Y - a.Y, vx = d.X - c.X, vy = d.Y - c.Y;
            double cross = ux * vy - uy * vx;
            if (Math.Abs(cross) < 1e-9) return;
            double t = ((c.X - a.X) * vy - (c.Y - a.Y) * vx) / cross;
            double s = ((c.X - a.X) * uy - (c.Y - a.Y) * ux) / cross;
            if (t <= 0 || t >= 1 || s <= 0 || s >= 1) return;
            var point = new XYZ(a.X + t * ux, a.Y + t * uy, a.Z);
            Graph.AddEdge(Stop(first, t, point), Stop(second, s, point)).Length = 0;
        }

        private RouteLengthCalculator.Graph.Node Stop(Line line, double t, XYZ point)
        {
            if (t <= 0) return line.A;
            if (t >= 1) return line.B;
            var node = Graph.AddNode(point);
            line.Stops.Add((t, node));
            return node;
        }

        private RouteLengthCalculator.Graph.Node Attach(XYZ point, long level, List<RouteLengthCalculator.Graph.Edge> temporary)
        {
            var device = Graph.AddNode(point);
            if (!_lines.TryGetValue(level, out var lines)) return device;
            var options = lines.Select(line =>
            {
                double t = Project(point, line.Route, out XYZ projection, out double distance);
                return (Line: line, T: t, Projection: projection, Distance: distance);
            }).OrderBy(option => option.Distance).ToList();
            foreach (var option in options.TakeWhile((option, index) => index == 0 || option.Distance <= _deviceReach))
            {
                var stops = option.Line.Stops;
                int next = Math.Max(1, stops.FindIndex(stop => stop.T >= option.T));
                var projection = Graph.AddNode(option.Projection);
                var connector = Graph.AddEdge(device, projection);
                connector.Length = option.Distance;
                temporary.Add(connector);
                temporary.Add(Graph.AddEdge(projection, stops[next - 1].Node, option.Line.Route.Installation, option.Line.Route.Id));
                temporary.Add(Graph.AddEdge(projection, stops[next].Node, option.Line.Route.Installation, option.Line.Route.Id));
            }
            return device;
        }

        private bool ReachesShaft(RouteLengthCalculator.Graph.Node device) =>
            RouteLengthCalculator.Reachable(device, floorOnly: true).Overlaps(_markers);

        private static bool SameComment(string first, string second) =>
            string.Equals(first, second, StringComparison.OrdinalIgnoreCase);

        // Высоты внутри этажа не учитываются, как и в поэтажном графе журнала.
        private static double Project(XYZ point, Route route, out XYZ projection, out double distance)
        {
            double ux = route.B.X - route.A.X, uy = route.B.Y - route.A.Y;
            double squared = ux * ux + uy * uy;
            double t = squared < SamePoint * SamePoint ? 0 :
                Math.Max(0, Math.Min(1, ((point.X - route.A.X) * ux + (point.Y - route.A.Y) * uy) / squared));
            projection = new XYZ(route.A.X + t * ux, route.A.Y + t * uy, route.A.Z);
            double dx = point.X - projection.X, dy = point.Y - projection.Y;
            distance = Math.Sqrt(dx * dx + dy * dy);
            return t;
        }
    }
}
