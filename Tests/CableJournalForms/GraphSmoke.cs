using System;
using System.Collections.Generic;
using System.Linq;
using PluginForRevit2022.Core;
using ARBM.CableJournalExporter.Models;
using ARBM.CableJournalExporter.Services;

// Числовая геометрия для проверки алгоритма вне процесса Revit.
// Сам Graph извлекается runner-ом из производственного исходника без изменений.
public sealed class XYZ
{
    public double X, Y, Z;
    public XYZ(double x, double y, double z) { X=x; Y=y; Z=z; }
    public double DistanceTo(XYZ p) { return Math.Sqrt((X-p.X)*(X-p.X)+(Y-p.Y)*(Y-p.Y)+(Z-p.Z)*(Z-p.Z)); }
    public static XYZ operator -(XYZ a, XYZ b) { return new XYZ(a.X-b.X, a.Y-b.Y, a.Z-b.Z); }
}
// Только свойства параметров, используемые штатным ApsAddressBlock при расчёте адреса.
namespace Autodesk.Revit.DB
{
    internal enum StorageType { Integer, String }
    internal class Parameter
    {
        public StorageType StorageType;
        public bool HasValue;
        public int Value;
        public string Text;
        public int AsInteger() => Value;
        public string AsString() => Text;
    }
    internal class Element
    {
        public int Id;
        public Parameter Parameter;
        public Parameter Mark;
    }
    internal class FamilyInstance : Element
    {
        public Element Symbol;
    }
}
namespace PluginForRevit2022.Core
{
    internal static class PluginParameterCheck { public const string AddressCountName = "ARBM_SP_AddressCount"; }
    internal static class RevitText
    {
        public static Autodesk.Revit.DB.Parameter FindParameter(Autodesk.Revit.DB.Element element, string name) =>
            name == PluginParameterCheck.AddressCountName ? element?.Parameter :
                name == ApsAddressBlock.MarkParameterName ? element?.Mark : null;
    }
}

class GraphSmoke
{
    static void Check(bool value, string label) { if (!value) throw new Exception(label); }
    static void Route(RouteLengthCalculator.Graph g, RouteLengthCalculator.Graph.Node a, RouteLengthCalculator.Graph.Node b, double concealed, double tray)
    {
        double length=g.FindShortestPath(a,b);
        Check(Math.Abs(length-concealed-tray)<1e-9, "Shortest distance changed");
        Check(Math.Abs(g.LastPathInstallation.Concealed-concealed)<1e-9, "Concealed path length");
        Check(Math.Abs(g.LastPathInstallation.Tray-tray)<1e-9, "Tray path length");
    }
    static void TunnelRoutes()
    {
        CableWalk.ShaftPort Marker(long id, int floor, double elevationMm) => new CableWalk.ShaftPort
        {
            Id = id, Level = floor, Point = new XYZ(5985 / 304.8, 15495 / 304.8, elevationMm / 304.8),
        };

        var spans = new List<CableWalk.RouteSpan>();
        CableWalk.ShaftPort Physical(CableWalk.ShaftPort marker, double offsetMm)
        {
            var port = new CableWalk.ShaftPort
            {
                Id = marker.Id, Level = marker.Level, Point = marker.Point, Span = spans.Count,
                Projection = new XYZ(marker.Point.X + offsetMm / 304.8, marker.Point.Y, marker.Point.Z),
            };
            spans.Add(new CableWalk.RouteSpan
            {
                ElementId = 1000 + spans.Count, Level = marker.Level, A = port.Projection,
                B = new XYZ(port.Projection.X + 1, port.Projection.Y, port.Projection.Z), Comment = "test",
            });
            return port;
        }

        var low = Marker(3603001, 1, 0);
        var middle = Marker(3612392, 2, 6000);
        var high = Marker(3615352, 3, 11400);
        var pairs = new[] { (low, middle), (middle, high) };
        var lowA = Physical(low, 0);
        var highA = Physical(high, 0);
        var middleB = Physical(middle, 65);
        var lanes = new Dictionary<CableWalk.ShaftPort,List<CableWalk.ShaftPort>>
        {
            [low] = new List<CableWalk.ShaftPort> { lowA },
            [middle] = new List<CableWalk.ShaftPort>(),
            [high] = new List<CableWalk.ShaftPort> { highA },
        };
        CableWalk.TunnelPlan Plan(IReadOnlyList<(CableWalk.ShaftPort Lower, CableWalk.ShaftPort Upper)> markers)
        {
            var result = new CableWalk.TunnelPlan();
            CableWalk.ConnectShaftLanes(markers, lanes, spans, result);
            return result;
        }

        var transit = Plan(pairs);
        Check(transit.Links.Count == 2 && transit.Links[0].Upper == transit.Links[1].Lower &&
            transit.Links[0].Upper.Id == 3612392 && transit.Links[0].Upper.Span < 0, "Confirmed floor 2 carries a through lane");
        Check(Math.Abs(transit.Links.Sum(edge => edge.Lower.Point.DistanceTo(edge.Upper.Point)) * 0.3048 - 11.4) < 1e-9,
            "Actual 6 m + 5.4 m length");

        lanes[middle].Add(middleB);
        transit = Plan(pairs);
        Check(transit.Links.Count == 2 && transit.Links[0].Upper.Span < 0 &&
            transit.Links.All(edge => edge.Lower != middleB && edge.Upper != middleB), "Other floor 2 cable does not take over transit");

        var lowB = Physical(low, 70);
        var highB = Physical(high, 70);
        lanes[low].Add(lowB);
        lanes[high].Add(highB);
        transit = Plan(pairs);
        Check(transit.Links.Count == 4, "Two independent cable lanes can use one shaft");
        var graph = new RouteLengthCalculator.Graph();
        var nodes = transit.Links.SelectMany(edge => new[] { edge.Lower, edge.Upper }).Distinct()
            .ToDictionary(port => port, port => graph.AddNode(port.Point));
        foreach (var edge in transit.Links)
            graph.AddEdge(nodes[edge.Lower], nodes[edge.Upper]);
        Check(double.IsPositiveInfinity(graph.FindShortestPath(nodes[lowA], nodes[highB])), "Transit cannot cross into a parallel lane");
        Check(Math.Abs(graph.FindShortestPath(nodes[highA], nodes[lowA]) * 0.3048 - 11.4) < 1e-9, "Reverse transit follows both vertical edges");

        lanes[low].Remove(lowB);
        lanes[high].Remove(highB);
        Check(Plan(new[] { (low, middle) }).Links.Count == 1, "Only confirmed neighbor used when the next marker is missing");
        Check(Plan(Array.Empty<(CableWalk.ShaftPort, CableWalk.ShaftPort)>()).Links.Count == 0, "No bypass of an absent or ambiguous marker");
        lanes[middle] = new List<CableWalk.ShaftPort> { Physical(middle, 0), Physical(middle, 15) };
        Check(Plan(pairs).Links.Count == 0, "Ambiguous horizontal attachment cannot be replaced by an invented route");

        var second = Marker(3612370, 2, 5700);
        var third = Marker(3612380, 3, 8900);
        var fourth = Marker(3612390, 4, 11400);
        lanes[second] = new List<CableWalk.ShaftPort>();
        lanes[third] = new List<CableWalk.ShaftPort>();
        lanes[fourth] = new List<CableWalk.ShaftPort> { Physical(fourth, 0) };
        transit = Plan(new[] { (low, second), (second, third), (third, fourth) });
        Check(transit.Links.Count == 3 && transit.Links[0].Upper.Id == second.Id && transit.Links[1].Upper.Id == third.Id,
            "Any number of consecutive intermediate floors");
        Console.WriteLine("PASS: shaft transit 11.4 m, other tap, parallel lanes, ambiguity, multi-level");
    }

    static void SeparateCablesAtShaft()
    {
        XYZ Mm(double x, double y, double z) => new XYZ(x / 304.8, y / 304.8, z / 304.8);
        CableWalk.ShaftPort Marker(long id, long level, double z, double x = 0) =>
            new CableWalk.ShaftPort { Id = id, Level = level, Point = Mm(x, 0, z), Comment = "АПС" };
        ShaftRouteFinder.Route Cable(long id, long level, double z, double x1, double y1, double x2, double y2) =>
            new ShaftRouteFinder.Route { Id = id, Level = level, A = Mm(x1, y1, z), B = Mm(x2, y2, z), Comment = "апс" };
        var shafts = new[] { (Marker(1, 1, 0), Marker(2, 2, 3000, 80)) };
        ShaftRouteFinder Exact(IEnumerable<ShaftRouteFinder.Route> cables) => new ShaftRouteFinder(cables, shafts, 3, 300, joinCrossings: false);
        double Walk(ShaftRouteFinder finder, XYZ from, XYZ to, out bool a, out bool b)
        {
            double length = finder.Find(from, 1, to, 2, out a, out b);
            return double.IsPositiveInfinity(length) ? length : length * 304.8;
        }

        // Конец кольца состоит из двух линий со стыком 2 мм; рядом в ту же шахту входят ещё три кабеля.
        var routes = new List<ShaftRouteFinder.Route>
        {
            Cable(11, 1, 0, 0, 0, 5000, 0), Cable(12, 1, 0, -30, 0, -30, 400), Cable(13, 1, 0, 0, 20, 0, -900),
            Cable(21, 2, 3000, 80, 0, 80, 1000), Cable(22, 2, 3000, 80, 1002, 4080, 1002),
            Cable(23, 2, 3000, 60, 0, -700, 0),
        };
        double vertical = Math.Sqrt(3000d * 3000 + 80 * 80);
        var finder = Exact(routes);
        XYZ device = Mm(5000, 0, 0), target = Mm(4080, 1002, 3000);
        double measured = Walk(finder, device, target, out bool fromOk, out bool toOk);
        Check(fromOk && toOk && Math.Abs(measured - (5000 + vertical + 1000 + 2 + 4000)) < 1e-6, "Several cables at a shaft: follow the one that reaches the device");
        Check(finder.Graph.LastPathTrace.Where(step => step.RouteElementId != 0).Select(step => step.RouteElementId)
            .SequenceEqual(new long[] { 11, 21, 22 }), "Only the walked cables are in the trace");
        Check(Math.Abs(Walk(finder, device, target, out _, out _) - measured) < 1e-9, "Device links do not leak into the next query");

        // До устройства можно дойти с двух сторон кольца: берётся короткая.
        routes.Add(Cable(24, 2, 3000, 80, 0, 4080, 1002));
        Check(Math.Abs(Walk(Exact(routes), device, target, out _, out _) -
            (5000 + vertical + Math.Sqrt(4000d * 4000 + 1002 * 1002))) < 1e-6, "Shortest of two ring directions");
        routes.RemoveAt(routes.Count - 1);

        // Зазор 275 мм: точный поиск не проходит, запасной проходит и включает зазор в длину.
        routes[4] = Cable(22, 2, 3000, 80, 1275, 4080, 1275);
        XYZ shifted = Mm(4080, 1275, 3000);
        Check(double.IsPositiveInfinity(Walk(Exact(routes), device, shifted, out fromOk, out toOk)) && fromOk && !toOk,
            "A 275 mm gap is not an exact joint and the broken side is named");
        Check(Math.Abs(Walk(new ShaftRouteFinder(routes, shafts, 500, 700, joinCrossings: true), device, shifted, out _, out _) -
            (5000 + vertical + 1000 + 275 + 4000)) < 1e-6, "Fallback joint keeps the gap in the length");

        // Линии, пересекающиеся серединами, для точного поиска не соединены.
        var crossing = new List<ShaftRouteFinder.Route>
        {
            Cable(11, 1, 0, 0, 0, 5000, 0), Cable(21, 2, 3000, 80, 0, 80, 5000), Cable(22, 2, 3000, -2000, 2500, 4000, 2500),
        };
        XYZ across = Mm(4000, 2500, 3000);
        Check(double.IsPositiveInfinity(Walk(Exact(crossing), device, across, out _, out _)), "Crossing cables are not joined");
        Check(!double.IsPositiveInfinity(Walk(new ShaftRouteFinder(crossing, shafts, 500, 700, joinCrossings: true), device, across, out _, out _)),
            "Fallback joins crossings as the floor graph does");

        crossing[1].Comment = "СОУЭ";
        Check(double.IsPositiveInfinity(Walk(Exact(crossing), device, Mm(80, 5000, 3000), out _, out toOk)) && !toOk,
            "A cable of another system does not enter this shaft");

        // Линия кончается в 250 мм от перехода — подключена; в 350 мм — нет.
        double FromEdge(double gap) => Walk(Exact(new[]
            { Cable(11, 1, 0, gap, 0, 5000, 0), Cable(21, 2, 3000, 80, 0, 80, 1000) }), device, Mm(80, 1000, 3000), out _, out _);
        Check(Math.Abs(FromEdge(250) - (5000 + vertical + 1000)) < 1e-6 && double.IsPositiveInfinity(FromEdge(350)),
            "A cable reaches the shaft marker within 300 mm");

        // Обход кольца против короткого пути через зазор 280 мм; небольшая разница обходом не считается.
        double Feet(double metres) => metres * 1000 / 304.8;
        Check(ShaftRouteFinder.IsDetour(Feet(239.6), Feet(56)) && !ShaftRouteFinder.IsDetour(Feet(14), Feet(6)) &&
            !ShaftRouteFinder.IsDetour(Feet(120), Feet(100)) && !ShaftRouteFinder.IsDetour(Feet(50), double.PositiveInfinity),
            "Only a much longer exact path is a detour");
        XYZ far = Mm(10000, 10000, 0), near = Mm(80, 5000, 3000);
        bool TooLong(double metres) => ShaftRouteFinder.IsTooLong(Feet(metres), far, 1, near, 2, shafts);
        Check(TooLong(200) && !TooLong(30) && !TooLong(55), "A path far longer than the way through the shaft is flagged");
        Check(!ShaftRouteFinder.IsTooLong(Feet(200), far, 1, near, 3, shafts), "Without a shaft on the floor there is nothing to compare with");
        Console.WriteLine("PASS: separate cables at a shaft, 3 mm joints, ring directions, gap fallback, crossings, comments, detours");
    }

    static void NearestOpenJoint()
    {
        var graph = new RouteLengthCalculator.Graph();
        var device = graph.AddNode(new XYZ(0, 0, 0));
        var from = graph.AddNode(new XYZ(1, 0, 0));
        var end = graph.AddNode(new XYZ(4, 0, 0));
        graph.AddEdge(device, from);
        graph.AddEdge(from, end, CableInstallation.Concealed, 3329260);
        var reachable = RouteLengthCalculator.Reachable(device, floorOnly: true);
        var near = graph.AddNode(new XYZ(4.25, 0, 0));
        var far = graph.AddNode(new XYZ(5, 0, 0));
        graph.AddEdge(near, far, CableInstallation.Concealed, 3335422);
        var unrelated = graph.AddNode(new XYZ(1.05, 0, 0));
        var unrelatedEnd = graph.AddNode(new XYZ(2, 0, 0));
        graph.AddEdge(unrelated, unrelatedEnd, CableInstallation.Concealed, 3335423);
        Check(RouteLengthCalculator.FindNearestOpenJoint(graph, reachable, Array.Empty<RouteLengthCalculator.Graph.Node>()).Count == 0,
            "No shaft component: no suggested joint");

        far.IsShaftNode = true;
        var joints = RouteLengthCalculator.FindNearestOpenJoint(graph, reachable, Array.Empty<RouteLengthCalculator.Graph.Node>());
        Check(joints.Count == 1 && joints[0].First == 3329260 && joints[0].Second == 3335422 &&
            Math.Abs(joints[0].DistanceMm - 76.2) < 1e-9, "Closest shaft joint even from the far device-side end, unrelated route excluded");
        far.IsShaftNode = false;
        Check(RouteLengthCalculator.FindNearestOpenJoint(graph, reachable, new[] { far }).Count == 1,
            "A shaft port directly on the cable is also eligible");

        var ranked = RouteLengthCalculator.RankOpenJointPairs(new[] { (1L, 0d, 0d, 0d), (1L, 0d, 0d, 10d) },
            new[] { (5L, 2d, 0d, 0d), (9L, 1d, 0d, 0d), (4L, 1d, 0d, 0d), (2L, 4d, 0d, 0d), (1L, 0d, 0d, 0d) });
        Check(ranked.Select(pair => pair.Second).SequenceEqual(new long[] { 4, 9, 5 }),
            "The best three distinct route pairs are ordered by gap and ID");
        Console.WriteLine("PASS: nearest open joint considers only shaft components and ranks three distinct route pairs");

        var plan = new CableWalk.TunnelPlan();
        plan.MarkerIds.AddRange(new long[] { 1, 2 });
        for (int i = 0; i < 9; i++)
            plan.Issues.Add(new TunnelHint(TunnelHintKind.NoPairOnAdjacentFloor, "Расширенная подсказка.", Array.Empty<long>()));
        plan.Issues.Add(new TunnelHint(TunnelHintKind.InvalidMarker, "Старый текст.", new long[] { 1 }));
        plan.Issues.Add(new TunnelHint(TunnelHintKind.LaneOffsetExceeded, "Детальное смещение.", new long[] { 1, 2 },
            legacyMessage: "Старое сообщение о шахте."));
        plan.Issues.Add(new TunnelHint(TunnelHintKind.LaneOffsetExceeded, "Дополнительное смещение.", new long[] { 1, 2 }));
        Check(plan.Details == "Старый текст. Старое сообщение о шахте. ID переходов: 1, 2.",
            "Legacy tunnel details retain order, grouped messages and filter before truncation");
    }

    static void CommonFeedRoutes()
    {
        XYZ Point(double x, double y, double z) => new XYZ(x / 304.8, y / 304.8, z / 304.8);
        var graph = new RouteLengthCalculator.Graph();
        var high = graph.AddNode(Point(5985, 15495, 11400));
        var low = graph.AddNode(Point(5985, 15495, 0));
        var unrelatedMiddle = graph.AddNode(Point(5985, 15495, 6000));
        var upperFeed = graph.AddNode(Point(6065, 15495, 11400));
        var lowerBranch = graph.AddNode(Point(5927.6, 15495, 0));
        upperFeed.IsCommonTunnelProjection = lowerBranch.IsCommonTunnelProjection = true;
        var from = graph.AddNode(Point(6065, 16495, 11400));
        var to = graph.AddNode(Point(5927.6, 16745, 0));
        graph.AddEdge(from, upperFeed, CableInstallation.Concealed, 3615865);
        graph.AddEdge(upperFeed, high);
        graph.AddEdge(to, lowerBranch, CableInstallation.Tray, 3607015);
        graph.AddEdge(lowerBranch, low);

        var anotherExit = graph.AddNode(Point(5985, 15495, 0));
        var anotherBranch = graph.AddNode(Point(6000, 16100, 0));
        graph.AddEdge(anotherBranch, anotherExit, CableInstallation.Concealed, 400001);
        var sharedShaft = new List<RouteLengthCalculator.ShaftFloor>
        {
            new RouteLengthCalculator.ShaftFloor
            {
                MarkerId = 3603001, Marker = low.Point,
                Lanes = new List<(long, RouteLengthCalculator.Graph.Node, bool)> { (1, low, false), (1, anotherExit, false) },
                RouteIds = new Dictionary<RouteLengthCalculator.Graph.Node, long[]>
                    { [low] = new long[] { 3607015 }, [anotherExit] = new long[] { 400001 } },
            },
            new RouteLengthCalculator.ShaftFloor
            {
                MarkerId = 3612392, Marker = unrelatedMiddle.Point,
                Lanes = new List<(long, RouteLengthCalculator.Graph.Node, bool)> { (2, unrelatedMiddle, false) },
            },
            new RouteLengthCalculator.ShaftFloor
            {
                MarkerId = 3615352, Marker = high.Point,
                Lanes = new List<(long, RouteLengthCalculator.Graph.Node, bool)> { (3, high, false) },
                RouteIds = new Dictionary<RouteLengthCalculator.Graph.Node, long[]> { [high] = new long[] { 3615865 } },
            },
        };
        var shafts = new List<List<RouteLengthCalculator.ShaftFloor>> { sharedShaft };
        RouteLengthCalculator.TunnelPath Connect(RouteLengthCalculator.Graph.Node start, long startLevel,
            RouteLengthCalculator.Graph.Node end, long endLevel) =>
            RouteLengthCalculator.FindCommonTunnel(shafts, startLevel, endLevel,
                RouteLengthCalculator.Reachable(start, floorOnly: true), RouteLengthCalculator.Reachable(end, floorOnly: true));

        Check(double.IsPositiveInfinity(graph.FindShortestPath(from, to)), "No normal lane joins the two offsets");
        var tunnel = Connect(from, 3, to, 1);
        Check(tunnel != null && tunnel.Markers.Count == 3 && tunnel.Markers[1] == unrelatedMiddle.Point,
            "A unique common feed follows each confirmed marker despite a separate input on floor 2");
        int before = graph.Edges.Count();
        double length = RouteLengthCalculator.MeasureCommonTunnel(graph, from, to, tunnel);
        Check(Math.Abs(length * 0.3048 - 13.7874) < 1e-9, "Both physical tails and both measured legs (5.4 m + 6.0 m)");
        Check(graph.LastPathTrace.Where(segment => segment.RouteElementId != 0).Select(segment => segment.RouteElementId)
            .SequenceEqual(new long[] { 3615865, 3607015 }), "Trace keeps the two selected cable IDs");
        Check(graph.Edges.Count() == before && !RouteLengthCalculator.Reachable(from).Contains(to) &&
            !RouteLengthCalculator.Reachable(from).Contains(unrelatedMiddle), "Temporary links and unrelated floor exits stay isolated");

        var reverse = Connect(to, 1, from, 3);
        Check(reverse != null && Math.Abs(RouteLengthCalculator.MeasureCommonTunnel(graph, to, from, reverse) - length) < 1e-9,
            "The same confirmed route works in reverse");
        var branch = Connect(from, 3, anotherBranch, 1);
        Check(branch != null && !double.IsPositiveInfinity(RouteLengthCalculator.MeasureCommonTunnel(graph, from, anotherBranch, branch)) &&
            !RouteLengthCalculator.Reachable(to).Contains(anotherBranch), "One feed can serve distinct branch queries without connecting the branches");

        sharedShaft[0].Lanes[0] = (1, low, true);
        sharedShaft[2].Lanes[0] = (3, high, true);
        Check(Connect(from, 3, to, 1) == null, "Two already matched lanes cannot be replaced by a common-feed shortcut");
        var continued = RouteLengthCalculator.DescribeCommonTunnel(shafts, 3, 1, from, to, graphBuilt: true);
        Check((string)continued["reason"] == "both_ports_already_have_continuations" &&
            (int)continued["eligiblePairCount"] == 0 && (int)continued["alreadyContinuedPairCount"] == 1 &&
            (string)((List<object>)continued["pairs"]).Cast<Dictionary<string, object>>().Single()["status"] == "already_continued",
            "Diagnosis identifies why the already continued pair is rejected");
        sharedShaft[0].Lanes[0] = (1, low, false);
        sharedShaft[2].Lanes[0] = (3, high, false);

        var knownTransit = graph.AddEdge(high, unrelatedMiddle);
        knownTransit.IsShaftTransit = true;
        Check(RouteLengthCalculator.Reachable(from).Contains(unrelatedMiddle) &&
            !RouteLengthCalculator.Reachable(from, floorOnly: true).Contains(unrelatedMiddle),
            "Candidate search cannot use an existing shaft to reach another cable component");
        graph.RemoveEdge(knownTransit);

        var ambiguity = graph.AddEdge(lowerBranch, anotherExit);
        Check(Connect(from, 3, to, 1) == null, "Two reachable exits make the attachment ambiguous");
        var detail = RouteLengthCalculator.DescribeCommonTunnel(shafts, 3, 1, from, to, graphBuilt: true);
        var fromPorts = (List<Dictionary<string, object>>)detail["fromReachablePorts"];
        var toPorts = (List<Dictionary<string, object>>)detail["toReachablePorts"];
        Check((string)detail["reason"] == "ambiguous_shaft_port_pairs" && (int)detail["eligiblePairCount"] == 2 &&
            ((List<object>)detail["pairs"]).Count == 2 && fromPorts.Count == 1 && toPorts.Count == 2,
            "Diagnosis explains both ambiguous pairs and includes each side's ports");
        Check((long)fromPorts.Single()["markerId"] == 3615352 && ((long[])fromPorts.Single()["routeElementIds"]).Single() == 3615865 &&
            toPorts.SelectMany(port => (long[])port["routeElementIds"]).OrderBy(id => id).SequenceEqual(new long[] { 400001, 3607015 }),
            "Diagnosis exposes real shaft marker and cable IDs");
        graph.RemoveEdge(ambiguity);

        var unavailable = graph.AddNode(Point(6200, 22000, 11400));
        var missing = RouteLengthCalculator.DescribeCommonTunnel(shafts, 3, 1, unavailable, to, graphBuilt: true);
        Check((string)missing["reason"] == "from_has_no_reachable_shaft_port" && (int)missing["fromReachablePortCount"] == 0 &&
            (int)missing["toReachablePortCount"] == 1, "No reachable source port is distinguished from an ambiguous combination");

        var independentLower = graph.AddNode(Point(6200, 15495, 0));
        var otherShaft = new List<RouteLengthCalculator.ShaftFloor>
        {
            new RouteLengthCalculator.ShaftFloor
            {
                Marker = independentLower.Point, Lanes = new List<(long, RouteLengthCalculator.Graph.Node, bool)> { (1, independentLower, false) },
            },
        };
        var independentUpper = graph.AddNode(Point(6200, 15495, 11400));
        otherShaft.Add(new RouteLengthCalculator.ShaftFloor
        {
            Marker = independentUpper.Point, Lanes = new List<(long, RouteLengthCalculator.Graph.Node, bool)> { (3, independentUpper, false) },
        });
        var secondIngress = graph.AddEdge(upperFeed, independentUpper);
        graph.AddEdge(lowerBranch, independentLower);
        shafts.Add(otherShaft);
        Check(Connect(from, 3, to, 1) == null, "Two reachable shafts make the route ambiguous");
        graph.RemoveEdge(secondIngress);

        shafts.Clear();
        shafts.Add(new List<RouteLengthCalculator.ShaftFloor> { otherShaft[0] });
        shafts.Add(new List<RouteLengthCalculator.ShaftFloor> { sharedShaft[2] });
        Check(Connect(from, 3, to, 1) == null, "Nearby markers in separate shafts cannot be joined");
        var separated = RouteLengthCalculator.DescribeCommonTunnel(shafts, 3, 1, from, to, graphBuilt: true);
        Check((string)separated["reason"] == "no_common_confirmed_shaft" && (int)separated["fromReachablePortCount"] == 1 &&
            (int)separated["toReachablePortCount"] == 1, "Separate shaft chains are not diagnosed as missing individual ports");
        Console.WriteLine("PASS: shaft rejection diagnosis, port IDs, ambiguity, existing continuations, and missing ports");
        Console.WriteLine("PASS: common feed 13.7874 m, trace IDs, single-query lifecycle, fanout, distinct and ambiguous lanes");
    }

    static void OrderedSouyeShaft()
    {
        const long supply = 3615865, ingress = 3618598, forward = 3335422, crossing = 3619999;
        var graph = new RouteLengthCalculator.Graph();
        RouteLengthCalculator.Graph.Node Node(double x, double y, double z) => graph.AddNode(new XYZ(x, y, z));
        var upperPort = Node(0, 0, 6);
        var upperAnchor = Node(-1, 0, 6);
        var left = Node(0, 0, 0);
        var cross = Node(2, 0, 0);
        var targetAnchor = Node(4, 0, 0);
        var nextAnchor = Node(6, 0, 0);
        var lastAnchor = Node(7, 0, 0);
        var right = Node(8, 0, 0);
        var unrelated = Node(2, 2, 0);
        graph.AddEdge(upperAnchor, upperPort, CableInstallation.Concealed, supply);
        graph.AddEdge(left, cross, CableInstallation.Concealed, ingress);
        graph.AddEdge(cross, targetAnchor, CableInstallation.Concealed, ingress);
        graph.AddEdge(targetAnchor, nextAnchor, CableInstallation.Tray, forward);
        graph.AddEdge(nextAnchor, lastAnchor, CableInstallation.Tray, forward);
        graph.AddEdge(lastAnchor, right, CableInstallation.Tray, forward);
        graph.AddEdge(unrelated, cross, CableInstallation.Concealed, crossing);
        graph.AddEdge(left, targetAnchor).Length = 0.1; // Старая синтетическая склейка короче кабеля.

        RouteLengthCalculator.Graph.Node Device(RouteLengthCalculator.Graph.Node anchor, long route)
        {
            var device = graph.AddNode(anchor.Point);
            device.PrimaryCableAttachment = graph.AddEdge(device, anchor);
            device.AttachedRouteId = route;
            return device;
        }

        var start = Device(upperAnchor, supply);
        var target = Device(targetAnchor, ingress);
        var next = Device(nextAnchor, forward);
        var last = Device(lastAnchor, forward);
        var floors = new List<RouteLengthCalculator.ShaftFloor>
        {
            new RouteLengthCalculator.ShaftFloor
            {
                MarkerId = 3612392, Marker = left.Point,
                Lanes = new List<(long, RouteLengthCalculator.Graph.Node, bool)>
                    { (2, left, false), (2, right, false), (2, unrelated, false) },
                RouteIds = new Dictionary<RouteLengthCalculator.Graph.Node, long[]>
                    { [left] = new[] { ingress }, [right] = new[] { forward }, [unrelated] = new[] { crossing } },
            },
            new RouteLengthCalculator.ShaftFloor
            {
                MarkerId = 3615352, Marker = upperPort.Point,
                Lanes = new List<(long, RouteLengthCalculator.Graph.Node, bool)> { (3, upperPort, false) },
                RouteIds = new Dictionary<RouteLengthCalculator.Graph.Node, long[]> { [upperPort] = new[] { supply } },
            },
        };
        var shafts = new List<List<RouteLengthCalculator.ShaftFloor>> { floors };
        var endpoints = new Dictionary<long, XYZ[]>
        {
            [supply] = new[] { upperAnchor.Point, upperPort.Point },
            [ingress] = new[] { left.Point, targetAnchor.Point },
            [forward] = new[] { targetAnchor.Point, right.Point },
            [crossing] = new[] { unrelated.Point, cross.Point },
        };
        bool IsEnd(long wire, XYZ point) => endpoints.TryGetValue(wire, out var ends) && ends.Any(end => end.DistanceTo(point) < 1e-9);
        RouteLengthCalculator.TunnelPath Select(IReadOnlyList<RouteLengthCalculator.Graph.Node> following, RouteLengthCalculator.TunnelProbe probe) =>
            RouteLengthCalculator.FindCommonTunnel(shafts, 3, 2, RouteLengthCalculator.Reachable(start, floorOnly: true),
                RouteLengthCalculator.Reachable(target, floorOnly: true), probe,
                candidate => RouteLengthCalculator.ProveForwardTunnel(candidate, start, target, following, IsEnd));

        var evidence = new RouteLengthCalculator.TunnelProbe();
        var path = Select(new[] { next, last }, evidence);
        Check(path != null && path.ToRouteId == ingress && evidence.EligiblePairs == 3 && evidence.ForwardProvenPairs == 1,
            "Only the forward entrance survives; reversing and crossing a different cable in the middle are rejected");
        Check(Math.Abs(RouteLengthCalculator.MeasureCommonTunnel(graph, start, target, path) - 11) < 1e-9 &&
            graph.LastPathTrace.Where(edge => edge.RouteElementId != 0).All(edge => edge.RouteElementId == ingress || edge.RouteElementId == supply),
            "The measured path follows the proven wire instead of the shorter artificial splice");
        Check(Select(Array.Empty<RouteLengthCalculator.Graph.Node>(), new RouteLengthCalculator.TunnelProbe()) == null,
            "No following marked device leaves the choice ambiguous");

        const long secondValid = 3620000;
        var alternate = Node(-1, 1, 0);
        graph.AddEdge(alternate, left, CableInstallation.Concealed, secondValid);
        endpoints[secondValid] = new[] { alternate.Point, left.Point };
        floors[0].Lanes.Add((2, alternate, false));
        floors[0].RouteIds.Add(alternate, new[] { secondValid });
        var ambiguity = new RouteLengthCalculator.TunnelProbe();
        Check(Select(new[] { next, last }, ambiguity) == null && ambiguity.ForwardProvenPairs == 2,
            "Two independently proved entrances stay ambiguous");
        Console.WriteLine("PASS: ordered SOUYE continuation rejects reverse paths, cable cross-splices and unresolved ties");
    }

    static void SouyeJointDiagnosis()
    {
        const long firstId = 3329260, secondId = 3335422, markerId = 3612392;
        var graph = new RouteLengthCalculator.Graph();
        var a = graph.AddNode(new XYZ(0, 0, 0));
        var firstEnd = graph.AddNode(new XYZ(2, 0, 0));
        var secondStart = graph.AddNode(new XYZ(2.1, 0, 0));
        var marker = graph.AddNode(new XYZ(4, 0, 0));
        var speaker = graph.AddNode(new XYZ(0, 0.2, 0));
        graph.AddEdge(a, firstEnd, CableInstallation.Tray, firstId);
        graph.AddEdge(secondStart, marker, CableInstallation.Concealed, secondId);
        graph.AddEdge(speaker, a);
        speaker.AttachedRouteId = firstId;

        var graphs = new Dictionary<long, RouteLengthCalculator.Graph> { [2] = graph };
        var shafts = new List<List<RouteLengthCalculator.ShaftFloor>>
        {
            new List<RouteLengthCalculator.ShaftFloor>
            {
                new RouteLengthCalculator.ShaftFloor
                {
                    MarkerId = markerId, Marker = marker.Point,
                    Lanes = new List<(long, RouteLengthCalculator.Graph.Node, bool)> { (2, marker, false) },
                    RouteIds = new Dictionary<RouteLengthCalculator.Graph.Node, long[]> { [marker] = new[] { secondId } },
                },
            },
        };
        Dictionary<string, object> Read(long id = markerId) =>
            RouteLengthCalculator.DescribeJointGraph(graphs, shafts, speaker, firstId, secondId, id);
        var separate = Read();
        Check((bool)separate["firstRouteFound"] && (bool)separate["secondRouteFound"] &&
            !(bool)separate["sameFloorComponent"] && !(bool)separate["sameGraphComponent"],
            "Both input cables can be present and physically separate in the graph");
        Check((bool)separate["deviceReachesFirstRoute"] && !(bool)separate["deviceReachesSecondRoute"] &&
            (bool)separate["disconnectedBoundaryFromDeviceToMarker"] &&
            (long)separate["deviceSideRouteElementId"] == firstId && (long)separate["markerSideRouteElementId"] == secondId,
            "Independent device and marker evidence orients only the supported boundary");
        Check((int)Read(markerId + 1)["markerPortCount"] == 0, "A different shaft marker does not supply this endpoint");

        var synthetic = graph.AddEdge(firstEnd, secondStart);
        var indirect = Read();
        Check((bool)indirect["sameFloorComponent"] && (int)indirect["sharedGraphNodeCount"] == 0 &&
            (int)indirect["directSyntheticEdgeCount"] == 1 && !(bool)indirect["disconnectedBoundaryFromDeviceToMarker"],
            "A synthetic connector is reported explicitly, separately from a shared native route node");
        graph.RemoveEdge(synthetic);

        var joined = graph.AddEdge(firstEnd, secondStart, CableInstallation.Concealed, secondId);
        var actualJoint = Read();
        Check((int)actualJoint["sharedGraphNodeCount"] == 1 && (int)actualJoint["directSyntheticEdgeCount"] == 0,
            "Real graph incidence is separate from graph component membership");
        graph.RemoveEdge(joined);
        Console.WriteLine("PASS: SOUYE joint diagnosis distinguishes separate routes, common nodes, and synthetic links");
    }

    static void ApsAddresses()
    {
        CheckAddressCountDefaults();
        var assigned = ApsAddressBlock.Pack(1, new[] { 1, 3, 1 });
        Check(assigned.Select(block => block.Start).SequenceEqual(new[] { 1, 2, 5 }) &&
            assigned.Select(block => block.Display).SequenceEqual(new[] { "1", "2...4", "5" }),
            "Multi-address blocks are written with three ASCII dots");
        Check(ApsAddressBlock.TryRead("95", 4, out var legacy, out _) && legacy.Display == "95...98",
            "Legacy start is expanded using address count");
        Check(ApsAddressBlock.TryRead("95...98", 4, out var explicitBlock, out _) &&
            explicitBlock.Start == legacy.Start && explicitBlock.End == legacy.End,
            "Explicit and legacy marks resolve to the same address block");
        Check(ApsAddressBlock.TryRead("95", 1, out var single, out _) && single.Display == "95",
            "Single-address marks remain numeric");
        foreach (string invalid in new[] { "95..98", "95...97", "98...95", "0...3", "95...98...100" })
            Check(!ApsAddressBlock.TryRead(invalid, 4, out _, out _), "Invalid explicit mark accepted: " + invalid);
        var element = new Autodesk.Revit.DB.FamilyInstance
        {
            Id = 101,
            Parameter = new Autodesk.Revit.DB.Parameter { StorageType = Autodesk.Revit.DB.StorageType.Integer, HasValue = true, Value = 4 },
            Mark = new Autodesk.Revit.DB.Parameter { StorageType = Autodesk.Revit.DB.StorageType.String, HasValue = true, Text = "95...97" },
        };
        Check(!ApsAddressBlock.TryRead(element, out _, out var error) && error.Contains("101"),
            "A mismatch is reported with the device ID");
        var existing = new List<ApsAddressBlock> { new ApsAddressBlock(1, 2), new ApsAddressBlock(4, 3), new ApsAddressBlock(9, 1) };
        int conflict = ApsAddressBlock.FirstConflict(existing, 3, 4);
        var suffix = ApsAddressBlock.Pack(5, existing.Skip(conflict).Select(block => block.Width));
        Check(conflict == 1 && suffix[0].Display == "5...7" && suffix[1].Start == 8 && existing[0].Display == "1...2",
            "Insertion detects occupied slots inside a range and keeps the prefix when shifting the suffix");
        Check(ApsAddressBlock.FirstConflict(existing, 7, 8) == -1 && ApsAddressBlock.FirstFree(3, 2, existing) == 7,
            "Free contiguous blocks are reused without moving existing marks");
        var remaining = existing.Where(block => block.Start != 4).ToList();
        var afterRemoval = ApsAddressBlock.Summarize(remaining);
        Check(remaining[1].Start == 9 && afterRemoval.Used == 3 && afterRemoval.Missing == 6,
            "Excluding a whole address block by connection retains the remaining physical addresses");
        var removed = new[] { new ApsAddressBlock(95, 4) };
        var preceding = ApsAddressBlock.ShiftAfterRemoval(new ApsAddressBlock(93, 2), removed);
        var following = ApsAddressBlock.ShiftAfterRemoval(new ApsAddressBlock(99, 4), removed);
        Check(preceding.Display == "93...94" && following.Display == "95...98",
            "Sequential removal shifts later marks by the full width of the removed block");
        var overlap = ApsAddressBlock.Summarize(existing.Concat(new[] { new ApsAddressBlock(5, 1) }));
        Check(overlap.Repeated == 1, "Overlaps inside a wider device are visible even when starts differ");
        var overflow = ApsAddressBlock.Summarize(ApsAddressBlock.Pack(249, new[] { 3 }));
        Check(overflow.Used == 3 && overflow.Last == 251, "Overflow is representable and can be flagged by the dispatcher");
        Console.WriteLine("PASS: APS default counts, range parsing, insertion, removal modes, overlap, overflow");
    }

    static void CheckAddressCountDefaults()
    {
        var item = new Autodesk.Revit.DB.FamilyInstance { Id = 101 };
        Check(ApsAddressBlock.Count(item) == 1, "Missing AddressCount reserves one address");
        item.Parameter = new Autodesk.Revit.DB.Parameter { StorageType = Autodesk.Revit.DB.StorageType.Integer };
        Check(ApsAddressBlock.Count(item) == 1, "Blank AddressCount reserves one address");
        item.Parameter.HasValue = true;
        Check(!ApsAddressBlock.TryCount(item, out _), "Explicit zero is invalid");
        item.Parameter.Value = -1;
        Check(!ApsAddressBlock.TryCount(item, out _), "A negative count is invalid");
        item.Parameter.StorageType = Autodesk.Revit.DB.StorageType.String;
        Check(!ApsAddressBlock.TryCount(item, out _), "A non-integer parameter is invalid");
        item.Symbol = new Autodesk.Revit.DB.Element
        {
            Parameter = new Autodesk.Revit.DB.Parameter
            {
                StorageType = Autodesk.Revit.DB.StorageType.Integer, HasValue = true, Value = 3,
            },
        };
        item.Parameter = null;
        Check(!ApsAddressBlock.TryCount(item, out _), "A type-only address count does not silently mark the instance");
        try { ApsAddressBlock.Count(item); throw new Exception("Type binding accepted"); }
        catch (InvalidOperationException ex) { Check(ex.Message.Contains("параметр экземпляра"), "Type binding has a precise diagnostic"); }
    }

    static void ReachableLaneText()
    {
        var lanes = Enumerable.Range(1, 7).Reverse().Select(index => new TunnelReachableLane
        {
            Side = TunnelFailureSide.From,
            MarkerId = 12, RouteId = 100 + index, LevelId = 3, LevelName = "Этаж 03", OffsetMm = 40,
            ShaftMarkerIds = new long[] { 12, 14 }, ContinuationLevelNames = new[] { "Этаж 03", "Этаж 04" },
            ContinuesUp = true,
        }).ToList();
        lanes.Add(new TunnelReachableLane
        {
            Side = TunnelFailureSide.To, MarkerId = 14, RouteId = 200, LevelId = 4, LevelName = "Этаж 04",
            ShaftMarkerIds = new long[] { 12, 14 }, ContinuationLevelNames = new[] { "Этаж 04" },
        });
        string from = TunnelReachableLane.FormatSide(lanes, TunnelFailureSide.From);
        string to = TunnelReachableLane.FormatSide(lanes, TunnelFailureSide.To);
        Check(from.Contains("Сторона «от»: переход ID 12") && from.IndexOf("трасса ID 101", StringComparison.Ordinal) <
            from.IndexOf("трасса ID 106", StringComparison.Ordinal) && !from.Contains("трасса ID 107"), "lane sorting and side limit");
        Check(from.Contains("и ещё 1") && from.Contains("вверх: да") && !from.Contains("трасса ID 200"), "lane overflow, direction and side");
        Check(to.Contains("Сторона «до»: переход ID 14") && to.Contains("трасса ID 200") &&
            to.Contains("шахта ID 12 → 14"), "destination lane and shaft identity");
        Console.WriteLine("PASS: reachable shaft lane text separates sides, identifies continuations and limits sorted ports");
    }

    static void LaneDivergence()
    {
        var markers = new long[] { 10, 11, 12, 13 };
        var shared = new object();
        var transit = new object();
        var tap = new object();
        var from = new Dictionary<long, object> { [11] = shared, [12] = transit };
        var to = new Dictionary<long, object> { [11] = shared, [12] = tap };
        Check(TunnelLaneDivergence.FindFirst(markers, 0, 3, from, to) == 2, "first unequal tap after agreed floor");
        Check(TunnelLaneDivergence.FindFirst(markers, 3, 0, to, from) == 2, "first unequal tap descending");
        Check(TunnelLaneDivergence.FindFirst(markers, 0, 3, from, from) == -1, "same continuation retained");
        var divergence = new TunnelLaneDivergence
        {
            LevelName = "Этаж 04",
            From = new TunnelLaneDivergence.Port { MarkerId = 12, IsTransit = true, ContinuesUp = true, OffsetMm = 40 },
            To = new TunnelLaneDivergence.Port { MarkerId = 12, RouteId = 221, ContinuesDown = true },
            OffsetDifferenceMm = 120, ToleranceMm = 100, MatchEvidence = "Этот подвод вне допуска сопоставления.",
        };
        string transitText = TunnelLaneDivergence.Format(divergence);
        Check(transitText.Contains("Этаж 04") && transitText.Contains("транзит без трассы") &&
            transitText.Contains("трасса ID 221") && transitText.Contains("120 мм, допуск 100 мм"), "virtual lane rejection details");
        divergence.From.IsTransit = false;
        divergence.From.RouteId = 220;
        divergence.SameComponent = false;
        divergence.OffsetDifferenceMm = null;
        divergence.MatchEvidence = null;
        divergence.OpenJoints = new[] { (First: 220L, Second: 221L, DistanceMm: 76d) };
        Check(TunnelLaneDivergence.Format(divergence).Contains("ID 220 → ID 221, 76 мм"), "physical gap details");
        divergence.SameComponent = true;
        Check(TunnelLaneDivergence.Format(divergence).Contains("соединены в поэтажном графе"), "same floor component details");
        Console.WriteLine("PASS: shaft divergence identifies first floor and formats transit offsets or physical gaps");
    }

    static void CableRounding()
    {
        Check(Rounding.CableLengthM(50 * 1.1) == 55, "Cable length, 10% reserve");
        Check(Rounding.CableLengthM(50 * 1.3) == 65, "Cable length, 30% reserve");
        Check(Rounding.CableLengthM(55.0001) == 56, "A real increment must round up");
        Check(Rounding.CableLengthM(0) == 0, "Zero cable length");
        Check(BitConverter.DoubleToInt64Bits(Rounding.CableLengthM(-0.0)) == 0, "Positive zero cable length");
        foreach (double bad in new[] { double.NaN, double.PositiveInfinity, -1.0 })
        {
            bool invalid = false;
            try { Rounding.CableLengthM(bad); }
            catch (ArgumentOutOfRangeException) { invalid = true; }
            Check(invalid, "Invalid cable length");
        }

        Check(Rounding.CrossSectionUp(1.1) == 1.1, "Exact cross-section");
        Check(Rounding.CrossSectionUp(0.076) == 0.08, "Cross-section rounds up");
        Check(Rounding.CrossSectionUp(0.005) == 0.01, "Half-hundredth cross-section");
        Check(Rounding.CrossSectionUp(0.0700000001) == 0.07, "Tolerate floating-point noise in cross-section");
        Console.WriteLine("PASS: common upward cable length and cross-section rounding");
    }

    static void NaturalMarks()
    {
        var order = NaturalOrder.Instance;
        Check(order.Compare("ТД8.1.1.2", "ТД8.1.1.10") < 0, "Natural multi-part device mark");
        Check(order.Compare("АР-2", "АР-10") < 0, "Natural sheet number");
        Check(order.Compare("АР-01", "АР-1") < 0, "Ordinal tie for leading zeros");
        Check(order.Compare("X" + new string('9', 29), "X1" + new string('0', 29)) < 0, "No integer overflow");
        string[] input = { null, "", "АР-10", "ар-2", "АР-2", "ТД8.1.1.10", "ТД8.1.1.2", "АР-1", "АР-01" };
        var sorted = input.OrderBy(item => item, order).ToArray();
        Check(sorted.Skip(2).Take(3).SequenceEqual(new[] { "АР-2", "ар-2", "АР-10" }), "Case variants stay adjacent");
        Check(sorted.Skip(sorted.Length - 2).All(string.IsNullOrEmpty), "Empty labels last");
        var previous = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("tr-TR");
            Check(sorted.SequenceEqual(input.Reverse().OrderBy(item => item, order)), "Culture-independent order");
        }
        finally { System.Globalization.CultureInfo.CurrentCulture = previous; }
        Console.WriteLine("PASS: natural mark order, ordinal ties, long numbers and culture independence");
    }

    static int Main()
    {
        try
        {
            var g=new RouteLengthCalculator.Graph();
            var a=g.AddNode(new XYZ(0,0,0));
            var b=g.AddNode(new XYZ(3,0,0));
            var c=g.AddNode(new XYZ(3,4,0));
            g.AddEdge(a,b,CableInstallation.Concealed,101);
            var tray=g.AddEdge(b,c,CableInstallation.Tray,202);
            Route(g,a,c,3,4);
            Check(g.LastPathTrace.Count==2 && g.LastPathTrace[0].RouteElementId==101 && g.LastPathTrace[1].RouteElementId==202,"Trace source IDs/order");
            Check(Math.Abs(g.LastPathTrace[1].LengthM-4*0.3048)<1e-9,"Trace metres");
            Route(g,c,a,3,4);
            Check(g.LastPathTrace[0].RouteElementId==202 && g.LastPathTrace[0].FromMm[1]==4*304.8,"Reverse trace direction");
            Route(g,b,c,0,4);
            Route(g,a,a,0,0);
            // Два оповещателя стоят внутри одного кабеля. Маршрут идёт между их проекциями, без возврата к его концам.
            Check(g.SplitEdge(tray, new XYZ(3,0.001,0), 0.01)==b, "Projection reuses actual endpoint");
            var firstProjection=g.SplitEdge(tray, new XYZ(3,1,0), 0.01);
            var continuation=firstProjection.Edges.Find(edge=>edge.B==c);
            var secondProjection=g.SplitEdge(continuation, new XYZ(3,2,0), 0.01);
            Check(continuation.AttachmentSource==tray &&
                secondProjection.Edges.TrueForAll(edge=>edge.AttachmentSource==tray), "Projection preserves original candidate");
            Check(!b.Edges.Contains(tray) && !c.Edges.Contains(tray), "Original edge was removed");
            var firstSpeaker=g.AddNode(new XYZ(3,1,0));
            var secondSpeaker=g.AddNode(new XYZ(3.1,2,0));
            g.AddEdge(firstSpeaker,firstProjection);
            g.AddEdge(secondSpeaker,secondProjection);
            Check(firstSpeaker.Edges.Count==1 && secondSpeaker.Edges.Count==1, "Each speaker has one connection");
            Route(g,firstSpeaker,secondSpeaker,0.1,1);
            Check(g.LastPathTrace.Count==3 && g.LastPathTrace[1].RouteElementId==202, "Wire between projections kept its route ID");
            Route(g,a,c,3,4);
            // Более короткий альтернативный путь должен заменить и длину, и её состав.
            var direct=g.AddEdge(a,c,CableInstallation.Tray);
            Route(g,a,c,0,5);
            g.RemoveEdge(direct);
            var disconnected=g.AddNode(new XYZ(20,0,0));
            Check(double.IsPositiveInfinity(g.FindShortestPath(a,disconnected)), "Disconnected route");
            Check(g.LastPathInstallation==null, "Stale installation after unreachable route");
            Check(g.LastPathTrace.Count==0,"Stale path trace");
            var bridge=g.ConnectComponents(c,disconnected);
            Check(!double.IsInfinity(g.FindShortestPath(a,disconnected)), "Bridge route");
            Check(Math.Abs(g.LastPathInstallation.Concealed+g.LastPathInstallation.Tray-g.FindShortestPath(a,disconnected))<1e-9, "Bridge sum");
            g.RemoveEdge(bridge);
            Route(g,a,c,3,4);
            Console.WriteLine("PASS: shortest path installation lengths, reverse, split, alternate path, disconnected, bridge");
            TunnelRoutes();
            SeparateCablesAtShaft();
            ApsAddresses();
            CableRounding();
            NaturalMarks();
            CommonFeedRoutes();
            NearestOpenJoint();
            OrderedSouyeShaft();
            SouyeJointDiagnosis();
            ReachableLaneText();
            LaneDivergence();
            return 0;
        }
        catch(Exception e) { Console.Error.WriteLine(e); return 1; }
    }
}
