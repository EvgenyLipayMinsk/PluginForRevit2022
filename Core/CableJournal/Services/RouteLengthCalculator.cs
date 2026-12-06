using PluginForRevit2022.Core;
using TaskDialog = PluginForRevit2022.Core.CableJournal.JournalDialog;
using ARBM.CableJournalExporter.Models;
using ARBM.CableJournalExporter.Systems.Security.Models;
using ARBM.CableJournalExporter.Systems.Souye.Models;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using System;
using System.Collections.Generic;
using System.Linq;
using static ARBM.CableJournalExporter.Services.RouteLengthCalculator.Graph;

namespace ARBM.CableJournalExporter.Services
{
   
    public partial class RouteLengthCalculator
    {
        private readonly string _floorParameter = PluginForRevit2022.Core.MarkingSettings.CurrentFloorParameter();
        // ============================================================
        // Константы
        // ============================================================
        /// <summary>
        /// The Revit family name used to identify inter‑floor transition elements
        /// ("ARBM_Межэтажный переход") when building routing graphs.
        /// 
        /// This constant is used to:
        /// <para>
        /// • detect transition families during graph construction,  
        /// • exclude them from regular mechanical equipment processing,  
        /// • add them as dedicated transition nodes between levels.  
        /// </para>
        /// 
        /// <para><b>RU:</b></para>
        /// Имя семейства Revit, используемое для идентификации межэтажных переходов
        /// («ARBM_Межэтажный переход») при построении графов трасс.
        /// 
        /// Константа применяется для:
        /// <para>
        /// • определения семейств переходов при построении графа,  
        /// • исключения их из обычной обработки оборудования,  
        /// • добавления специальных узлов переходов между уровнями.  
        /// </para>
        /// </summary>
        private const string TRANSITION_FAMILY_NAME = CableWalk.TransitionFamily;
        // ============================================================
        // Граф
        // ============================================================
        /// <summary>
/// Represents a graph structure used to model cable routing paths on each Revit level.
/// The graph consists of nodes (points in 3D space) and edges (segments connecting nodes).
/// Provides methods for adding nodes, connecting them with edges, removing edges,
/// and computing shortest paths using Dijkstra's algorithm.
/// </summary>
        public class Graph
        {
            /// <summary>
            /// Represents a graph node corresponding to a point in 3D space.
            /// Each node stores its geometric position and a list of connected edges.
            /// </summary>
            public class Node
            {
                /// <summary>
                /// Gets or sets the 3D coordinate of this node.
                /// Z‑coordinate is typically aligned with the level elevation.
                /// </summary>
                public XYZ Point;
                public bool IsShaftNode;
                internal bool IsCommonTunnelProjection;
                internal Edge PrimaryCableAttachment;
                internal long AttachedRouteId;
                /// <summary>Расстояние в плане от устройства до трассы, к которой оно привязано, футы (0 — не привязано к кабельной трассе).</summary>
                internal double CableAttachDistance;

                /// <summary>
                /// Gets the list of edges connected to this node.
                /// </summary>
                public List<Edge> Edges = new List<Edge>();
            }

            /// <summary>
            /// Represents a graph edge connecting two nodes.
            /// Stores references to both endpoints and the precomputed length of the segment.
            /// </summary>
            public class Edge
            {
                /// <summary>
                /// Gets or sets the first endpoint of the edge.
                /// </summary>
                public Node A;

                /// <summary>
                /// Gets or sets the second endpoint of the edge.
                /// </summary>
                public Node B;

                /// <summary>
                /// Gets or sets the geometric length of the edge.
                /// </summary>
                public double Length;

                public CableInstallation Installation;
                public long RouteElementId;
                internal Edge AttachmentSource;
                internal long Sequence;
                internal bool IsShaftTransit;
            }

            private readonly List<Node> _nodes = new List<Node>();
            private readonly List<Edge> _edges = new List<Edge>();
            private long _edgeSequence;

            /// <summary>
            /// Gets the collection of all nodes in the graph.
            /// </summary>
            public IEnumerable<Node> Nodes => _nodes;
            /// <summary>
            /// Gets the collection of all edges in the graph.
            /// </summary>
            public IEnumerable<Edge> Edges => _edges;

            /// <summary>
            /// Creates a new graph node at the specified 3D point and adds it to the graph.
            /// </summary>
            /// <param name="p">The XYZ coordinate of the new node.</param>
            /// <returns>The created <see cref="Node"/> instance.</returns>
            public Node AddNode(XYZ p)
            {
                var n = new Node { Point = p };
                _nodes.Add(n);
                return n;
            }

            /// <summary>
            /// Creates an edge between two nodes and adds it to the graph.
            /// The edge length is computed automatically based on the distance between nodes.
            /// </summary>
            /// <param name="a">The first endpoint node.</param>
            /// <param name="b">The second endpoint node.</param>
            public Edge AddEdge(Node a, Node b, CableInstallation installation = CableInstallation.Concealed, long routeElementId = 0)
            {
                double len = a.Point.DistanceTo(b.Point);
                var e = new Edge { A = a, B = b, Length = len, Installation = installation, RouteElementId = routeElementId };
                e.Sequence = _edgeSequence++;
                a.Edges.Add(e);
                b.Edges.Add(e);
                _edges.Add(e);
                return e;
            }
            /// <summary>
            /// Removes the specified edge from the graph, detaching it from both endpoint nodes.
            /// </summary>
            /// <param name="e">The edge to remove.</param>
            public Node SplitEdge(Edge edge, XYZ projection, double tolerance)
            {
                double fromDistance = edge.A.Point.DistanceTo(projection);
                double toDistance = edge.B.Point.DistanceTo(projection);
                if (fromDistance <= tolerance) return edge.A;
                if (toDistance <= tolerance) return edge.B;

                var node = AddNode(projection);
                var source = edge.AttachmentSource ?? edge;
                RemoveEdge(edge);
                var first = AddEdge(edge.A, node, edge.Installation, edge.RouteElementId);
                var second = AddEdge(node, edge.B, edge.Installation, edge.RouteElementId);
                first.AttachmentSource = second.AttachmentSource = source;
                first.Length = edge.Length * (fromDistance / (fromDistance + toDistance));
                second.Length = edge.Length - first.Length;
                return node;
            }

            public void RemoveEdge(Edge e)
            {
                e.A.Edges.Remove(e);
                e.B.Edges.Remove(e);
                _edges.Remove(e);
            }

            /// <summary>
            /// Finds the shortest path distance between two nodes in the graph using
            /// Dijkstra’s algorithm, where edge weights are given by <c>e.Length</c>.
            /// 
            /// The method:
            /// <para>
            /// • initializes all node distances to <c>PositiveInfinity</c>, except the start node (0),  
            /// • uses a priority queue (SortedSet) ordered by current distance,  
            /// • iteratively extracts the node with the smallest distance,  
            /// • relaxes all outgoing edges and updates neighbor distances,  
            /// • stops early when the target node is reached, returning the shortest distance.  
            /// </para>
            /// If the target node is unreachable, the method returns <c>double.PositiveInfinity</c>.
            /// 
            /// <para><b>RU:</b></para>
            /// Находит длину кратчайшего пути между двумя узлами графа с помощью
            /// алгоритма Дейкстры, где весами рёбер являются значения <c>e.Length</c>.
            /// 
            /// Метод:
            /// <para>
            /// • инициализирует расстояния до всех узлов значением <c>PositiveInfinity</c>,
            ///   кроме стартового узла (0),  
            /// • использует очередь с приоритетом (SortedSet), упорядоченную по текущему расстоянию,  
            /// • итеративно извлекает узел с минимальным расстоянием,  
            /// • выполняет релаксацию всех исходящих рёбер и обновляет расстояния до соседей,  
            /// • останавливается, как только достигнут целевой узел, возвращая длину кратчайшего пути.  
            /// </para>
            /// Если целевой узел недостижим, метод возвращает <c>double.PositiveInfinity</c>.
            /// </summary>
            /// <param name="start">
            /// Start node of the route.
            /// <para>RU: Стартовый узел маршрута.</para>
            /// </param>
            /// <param name="end">
            /// Target node of the route.
            /// <para>RU: Конечный узел маршрута.</para>
            /// </param>
            /// <returns>
            /// The shortest path length between <paramref name="start"/> and <paramref name="end"/>,
            /// or <c>double.PositiveInfinity</c> if no path exists.
            /// <para>RU: Длина кратчайшего пути между <paramref name="start"/> и <paramref name="end"/>,
            /// либо <c>double.PositiveInfinity</c>, если путь отсутствует.</para>
            /// </returns>
            public CableInstallationLengths LastPathInstallation { get; private set; }
            public List<RouteTraceSegment> LastPathTrace { get; private set; } = new List<RouteTraceSegment>();

            public double FindShortestPath(Node start, Node end) => FindShortestPath(start, end, null);

            internal double FindShortestPath(Node start, Node end, Func<Edge, bool> allowed)
            {
                LastPathInstallation = null;
                LastPathTrace = new List<RouteTraceSegment>();
                var previous = new Dictionary<Node, (Node node, Edge edge)>();
                var installations = new Dictionary<Node, CableInstallationLengths>();
                installations[start] = new CableInstallationLengths(0, 0);
                // Создаём словарь расстояний от стартового узла до всех остальных.
                // EN: Distance map from start node to all other nodes.
                var dist = new Dictionary<Node, double>();

                // Приоритетная очередь (минимальная дистанция — первый элемент).
                // EN: Priority queue implemented via SortedSet.
                var pq = new SortedSet<(double, Node)>(
                    Comparer<(double, Node)>.Create((x, y) =>
                    {
                        // Сравниваем по расстоянию.
                        // EN: Compare by distance.
                        int cmp = x.Item1.CompareTo(y.Item1);

                        // Если расстояния разные — возвращаем результат сравнения.
                        // EN: If distances differ — return comparison.
                        if (cmp != 0)
                            return cmp;

                        // Если расстояния равны — сравниваем хэши узлов,
                        // чтобы SortedSet мог различать элементы.
                        // EN: Tie‑breaker: compare node hash codes.
                        return x.Item2.GetHashCode().CompareTo(y.Item2.GetHashCode());
                    }));

                // Инициализируем расстояния до всех узлов как бесконечность.
                // EN: Initialize all distances to infinity.
                foreach (var n in _nodes)
                    dist[n] = double.PositiveInfinity;

                // Стартовый узел имеет расстояние 0.
                // EN: Start node distance = 0.
                dist[start] = 0;

                // Добавляем стартовый узел в очередь.
                // EN: Push start node into priority queue.
                pq.Add((0, start));

                // Основной цикл алгоритма Дейкстры.
                // EN: Main Dijkstra loop.
                while (pq.Count > 0)
                {
                    // Берём элемент с минимальной дистанцией.
                    // EN: Extract node with minimal distance.
                    var (d, node) = pq.Min;

                    // Удаляем его из очереди.
                    // EN: Remove it from priority queue.
                    pq.Remove(pq.Min);

                    // Если достигли конечного узла — возвращаем длину пути.
                    // EN: If target reached — return shortest distance.
                    if (node == end)
                    {
                        LastPathInstallation = installations[node];
                        var current = end;
                        while (current != start)
                        {
                            var step = previous[current];
                            LastPathTrace.Add(new RouteTraceSegment
                            {
                                RouteElementId = step.edge.RouteElementId, LengthM = step.edge.Length * 0.3048,
                                Installation = step.edge.Installation.ToString(),
                                FromMm = new[] { step.node.Point.X * 304.8, step.node.Point.Y * 304.8, step.node.Point.Z * 304.8 },
                                ToMm = new[] { current.Point.X * 304.8, current.Point.Y * 304.8, current.Point.Z * 304.8 },
                            });
                            current = step.node;
                        }
                        LastPathTrace.Reverse();
                        return d;
                    }

                    // Перебираем все рёбра текущего узла.
                    // EN: Iterate through all edges of current node.
                    foreach (var e in node.Edges)
                    {
                        if (allowed != null && !allowed(e)) continue;
                        // Определяем соседний узел по ребру.
                        // EN: Determine neighbor node.
                        var next = e.A == node ? e.B : e.A;

                        // FIX: Если узел ещё не в словаре — добавляем.
                        // EN: Ensure neighbor exists in distance map.
                        if (!dist.ContainsKey(next))
                            dist[next] = double.PositiveInfinity;

                        // Вычисляем потенциальную новую дистанцию.
                        // EN: Compute new tentative distance.
                        double nd = d + e.Length;

                        // Если нашли более короткий путь — обновляем.
                        // EN: Relax edge if new distance is shorter.
                        if (nd < dist[next])
                        {
                            // Удаляем старую запись из очереди (если была).
                            // EN: Remove outdated entry from priority queue.
                            pq.Remove((dist[next], next));

                            // Обновляем расстояние.
                            // EN: Update distance.
                            dist[next] = nd;
                            previous[next] = (node, e);
                            var parts = installations[node];
                            installations[next] = new CableInstallationLengths(
                                parts.Concealed + (e.Installation == CableInstallation.Concealed ? e.Length : 0),
                                parts.Tray + (e.Installation == CableInstallation.Tray ? e.Length : 0));

                            // Добавляем новую запись в очередь.
                            // EN: Push updated distance into queue.
                            pq.Add((nd, next));
                        }
                    }
                }

                // Если очередь опустела и целевой узел не найден —
                // пути не существует.
                // EN: If queue is empty and end not reached — no path exists.
                return double.PositiveInfinity;
            }

            /// <summary>
            /// Finds the boundary node of the connected component that contains <paramref name="start"/>,
            /// i.e., the node closest to <paramref name="end"/> when <paramref name="end"/> is unreachable.
            /// <para>RU: Находит граничный узел компоненты связности, содержащей <paramref name="start"/>,
            /// то есть узел, ближайший к <paramref name="end"/>, если <paramref name="end"/> недостижим.</para>
            /// </summary>
            /// <param name="start">
            /// Start node of the route.
            /// <para>RU: Стартовый узел маршрута.</para>
            /// </param>
            /// <param name="end">
            /// Target node of the route.
            /// <para>RU: Конечный узел маршрута.</para>
            /// </param>
            /// <param name="visited">
            /// Output set of nodes reachable from <paramref name="start"/>.
            /// <para>RU: Множество узлов, достижимых от <paramref name="start"/>.</para>
            /// </param>
            /// <returns>
            /// If <paramref name="end"/> is reachable — returns <c>null</c>.
            /// Otherwise returns the node in the start‑component that is geometrically closest to <paramref name="end"/>.
            /// <para>RU: Если <paramref name="end"/> достижим — возвращает <c>null</c>.
            /// Иначе возвращает узел из компоненты старта, который геометрически ближе всего к <paramref name="end"/>.</para>
            /// </returns>
            public Node FindBreakNode(Node start, Node end, out HashSet<Node> visited)
            {
                visited = new HashSet<Node>();
                var queue = new Queue<Node>();

                // Add start node to BFS queue.
                // RU: Добавляем стартовый узел в очередь BFS.
                queue.Enqueue(start);
                visited.Add(start);

                // BFS traversal from start.
                // RU: Обход BFS от стартового узла.
                while (queue.Count > 0)
                {
                    var node = queue.Dequeue();

                    // If end is reached — no break exists.
                    // RU: Если достигли end — разрыва нет.
                    if (node == end)
                        return null;

                    foreach (var e in node.Edges)
                    {
                        var next = e.A == node ? e.B : e.A;

                        if (!visited.Contains(next))
                        {
                            visited.Add(next);
                            queue.Enqueue(next);
                        }
                    }
                }

                // If we are here — end is unreachable.
                // RU: Если мы здесь — end недостижим.

                Node best = null;
                double bestDist = double.MaxValue;

                // Find the visited node closest to end.
                // RU: Ищем узел из visited, который ближе всего к end.
                foreach (var n in visited)
                {
                    double d = n.Point.DistanceTo(end.Point);
                    if (d < bestDist)
                    {
                        bestDist = d;
                        best = n;
                    }
                }

                return best;
            }
            /// <summary>
            /// Finds the node in the connected component of <paramref name="end"/> that is
            /// geometrically closest to <paramref name="breakNode"/>.
            /// <para>RU: Находит узел из компоненты связности <paramref name="end"/>,
            /// который геометрически ближе всего к <paramref name="breakNode"/>.</para>
            /// </summary>
            /// <param name="breakNode">
            /// Boundary node of the start‑component.
            /// <para>RU: Граничный узел компоненты старта.</para>
            /// </param>
            /// <param name="end">
            /// Target node of the route.
            /// <para>RU: Конечный узел маршрута.</para>
            /// </param>
            /// <returns>
            /// Node in the end‑component closest to <paramref name="breakNode"/>.
            /// <para>RU: Узел из компоненты end, ближайший к <paramref name="breakNode"/>.</para>
            /// </returns>
            public Node FindNearestToBreakOnEndSide(Node breakNode, Node end)
            {
                var visited = new HashSet<Node>();
                var queue = new Queue<Node>();

                // BFS from end to get its connected component.
                // RU: BFS от end для получения его компоненты связности.
                queue.Enqueue(end);
                visited.Add(end);

                while (queue.Count > 0)
                {
                    var node = queue.Dequeue();

                    foreach (var e in node.Edges)
                    {
                        var next = e.A == node ? e.B : e.A;

                        if (!visited.Contains(next))
                        {
                            visited.Add(next);
                            queue.Enqueue(next);
                        }
                    }
                }

                // Now visited = end‑component.
                // RU: visited = компонента end.

                Node best = null;
                double bestDist = double.MaxValue;

                // Find node closest to breakNode.
                // RU: Ищем узел, ближайший к breakNode.
                foreach (var n in visited)
                {
                    double d = n.Point.DistanceTo(breakNode.Point);
                    if (d < bestDist)
                    {
                        bestDist = d;
                        best = n;
                    }
                }

                return best;
            }
            /// <summary>
            /// Creates a new edge between two nodes, effectively connecting two previously
            /// disconnected components.
            /// <para>RU: Создаёт новое ребро между двумя узлами, соединяя две ранее
            /// несвязанные компоненты графа.</para>
            /// </summary>
            /// <param name="a">
            /// First endpoint node.
            /// <para>RU: Первый узел.</para>
            /// </param>
            /// <param name="b">
            /// Second endpoint node.
            /// <para>RU: Второй узел.</para>
            /// </param>
            /// <returns>
            /// The created edge.
            /// <para>RU: Созданное ребро.</para>
            /// </returns>
            public Edge ConnectComponents(Node a, Node b)
            {
                // Simply reuse AddEdge.
                // RU: Используем стандартный AddEdge.
                return AddEdge(a, b);
            }


        }

        // ============================================================
        // Поля
        // ============================================================
        /// <summary>
        /// Stores routing graphs grouped by Revit level ID.
        /// Each level has its own independent <see cref="Graph"/> instance
        /// representing all mechanical routing segments located on that level.
        /// </summary>
        public Dictionary<long, Graph> _graphsByLevel = new Dictionary<long, Graph>();

        /// <summary>
        /// Internal cache of all <see cref="Level"/> elements in the document,
        /// indexed by their numeric ID for fast lookup during device‑to‑level resolution.
        /// </summary>
        private Dictionary<long, Level> _levelsById = new Dictionary<long, Level>();

        /// <summary>
        /// Stores graph nodes representing devices, controllers, and expanders.
        /// The key is a unique string identifier (typically the Revit ElementId of the device).
        /// This dictionary allows quick access to the graph node corresponding to a device.
        /// </summary>
        public Dictionary<string, Graph.Node> _deviceNodes = new Dictionary<string, Graph.Node>();

        /// <summary>
        /// Stores transition nodes for each level.
        /// Transition nodes represent vertical connection points between levels
        /// (e.g., virtual risers used to connect graphs of different floors).
        /// </summary>

        /// <summary>
        /// Provides read‑only access to the cached Revit levels.
        /// Used by routing logic to determine device elevation and level relationships.
        /// </summary>
        public Dictionary<long, Level> LevelsById => _levelsById;


        // ============================================================
        // Уровни
        // ============================================================
        /// <summary>
        /// Collects all <see cref="Level"/> elements in the document and caches them
        /// in a dictionary for fast lookup by their numeric ID.
        /// 
        /// The ID extraction differs between Revit 2021/2022 and Revit 2024,
        /// so conditional compilation is used.
        /// </summary>
        /// <param name="doc">The active Revit document.</param>
        private void CacheLevels(Document doc)
        {
            CableWalk.ResetLevels();
            _levelsById = new FilteredElementCollector(doc)
                .OfClass(typeof(Level))
                .Cast<Level>()
                .ToDictionary(l => RevitIds.IdOf(l.Id), l => l);
        }


        /// <summary>
        /// Attempts to determine the level ID of the given element by inspecting its host.
        /// 
        /// Works for family instances hosted on levels or other elements.
        /// If no valid level is found, returns -1.
        /// </summary>
        /// <param name="el">The element whose host level should be determined.</param>
        /// <returns>
        /// The numeric level ID, or -1 if the level cannot be resolved.
        /// </returns>
        /// <summary>
        /// Уровень по параметру этажа из настроек (только цифра): «3» → уровень с номером 3 в имени («Этаж 03»).
        /// Номер, которого нет в именах уровней (техпространство, этаж 6), — уровень по высоте элемента
        /// (ближайший не выше точки, +50 мм). Пусто или не число — −1, дальше прежние правила.
        /// Так трасса под перекрытием и устройства её этажа попадают в один граф, без «мостов».
        /// </summary>
        private long GetLevelIdFromHost(Element el) => ElementLevels.GraphLevel(el, _floorParameter, false);

        /// <summary>
        /// Determines the level ID for a device (family instance).
        /// 
        /// The method attempts several strategies:
        /// 1. If the configured floor parameter is present, its value is matched to a level name.
        /// 2. If the device has a host, the host's level is used.
        /// 3. If the device has a <see cref="LocationPoint"/>, the nearest level by elevation is selected.
        /// 
        /// Returns -1 if no level can be resolved.
        /// </summary>
        /// <param name="doc">The active Revit document.</param>
        /// <param name="fi">The device instance.</param>
        /// <returns>The numeric level ID, or -1 if unresolved.</returns>
        public long GetLevelIdForDevice(Document doc, FamilyInstance fi) =>
            fi == null ? -1 : ElementLevels.GraphLevel(fi, _floorParameter, true);

        private CableWalk.TunnelPlan _tunnelPlan;
        private IReadOnlyList<CableWalk.RouteSpan> _tunnelSpans;
        private IReadOnlyList<CableWalk.RouteSpan> _diagnosticModelSpans;
        private Document _diagnosticDocument;
        private bool _isSouyeGraph;
        private readonly Dictionary<(long From, long To), TunnelFailure> _tunnelFailures =
            new Dictionary<(long From, long To), TunnelFailure>();
        private SouyeTopology _activeSouyeTopology;
        internal IReadOnlyList<TunnelFailure> TunnelFailures => _tunnelFailures.Values
            .OrderBy(failure => failure.FromDeviceId).ThenBy(failure => failure.ToDeviceId).ToArray();
        internal TunnelFailure LastFailure { get; private set; }
        internal TunnelFailure LastRouteFailure { get; private set; }
        internal bool ContinueOnTunnelFailure { get; set; }

        private void ResetTunnelDiagnostics()
        {
            BuildError = null;
            TunnelError = null;
            LastFailure = null;
            LastRouteFailure = null;
            _tunnelPlan = null;
            _tunnelSpans = null;
            _isSouyeGraph = false;
            _shaftLanes = null;
            _tunnelFailures.Clear();
            _activeSouyeTopology = null;
        }
        private List<List<ShaftFloor>> _shaftLanes;
        private readonly Dictionary<(Graph.Node From, Graph.Node To), List<Graph.Node>> _souyeFollowers =
            new Dictionary<(Graph.Node From, Graph.Node To), List<Graph.Node>>();
        private readonly Dictionary<long, (XYZ First, XYZ Last)> _modeledCableEnds =
            new Dictionary<long, (XYZ First, XYZ Last)>();
        internal bool AllowCommonTunnel { get; set; } = true;

        internal sealed class ShaftFloor
        {
            public long MarkerId;
            public XYZ Marker;
            public List<(long Level, Graph.Node Node, bool HasContinuation)> Lanes;
            public Dictionary<Graph.Node, long[]> RouteIds;
            public Dictionary<Graph.Node, (CableWalk.ShaftPort Port, long RouteId)[]> DiagnosticPorts;
        }

        internal sealed class TunnelPath
        {
            public Graph.Node Start;
            public Graph.Node End;
            public IReadOnlyList<XYZ> Markers;
            public long FromRouteId;
            public long ToRouteId;
            public HashSet<Graph.Edge> ProvenEdges;
        }

        internal sealed class TunnelProbe
        {
            public int EligiblePairs;
            public int AlreadyContinuedPairs;
            public int? ForwardProvenPairs;
            public readonly List<object> Pairs = new List<object>();
        }

        private void AddTunnels(Document doc, string comment)
        {
            var spans = new List<CableWalk.RouteSpan>();
            var graphEdges = new List<Graph.Edge>();
            var comments = new Dictionary<long, string>();
            foreach (var pair in _graphsByLevel)
            {
                foreach (Graph.Edge edge in pair.Value.Edges)
                {
                    if (edge.RouteElementId == 0) continue;
                    if (!comments.TryGetValue(edge.RouteElementId, out string routeComment))
                    {
                        Element route = doc.GetElement(RevitIds.ToElementId(edge.RouteElementId));
                        if (route == null) continue;
                        comments.Add(edge.RouteElementId, routeComment = DeviceMarkingOperations.CommentOf(route));
                    }
                    spans.Add(new CableWalk.RouteSpan
                    {
                        A = edge.A.Point, B = edge.B.Point, Level = pair.Key,
                        ElementId = edge.RouteElementId, Comment = routeComment,
                    });
                    graphEdges.Add(edge);
                }
            }

            var tunnels = CableWalk.PlanTunnels(doc, spans, comment);
            _tunnelPlan = tunnels;
            if (_isSouyeGraph && tunnels.MarkersWithoutCable.Count > 0) _tunnelSpans = spans;
            var shaftNodes = new Dictionary<CableWalk.ShaftPort, Graph.Node>();
            var ports = tunnels.Links.SelectMany(pair => new[] { pair.Lower, pair.Upper })
                .Concat(AllowCommonTunnel
                    ? tunnels.ShaftLanes.SelectMany(shaft => shaft).SelectMany(floor => floor.Lanes)
                    : Enumerable.Empty<CableWalk.ShaftPort>())
                .Distinct().ToList();
            var confirmedPorts = new HashSet<CableWalk.ShaftPort>(tunnels.Links.SelectMany(pair => new[] { pair.Lower, pair.Upper }));
            var shaftsOnSpan = ports.Where(port => port.Span >= 0).GroupBy(port => port.Span);
            foreach (var group in shaftsOnSpan)
            {
                Graph.Edge edge = graphEdges[group.Key];
                CableWalk.RouteSpan span = spans[group.Key];
                Graph graph = _graphsByLevel[span.Level];
                Graph.Node previous = edge.A;
                graph.RemoveEdge(edge);
                foreach (var port in group.OrderBy(port => span.A.DistanceTo(port.Projection)))
                {
                    Graph.Node routeNode = port.Projection.DistanceTo(previous.Point) < 1e-6 ? previous :
                        port.Projection.DistanceTo(edge.B.Point) < 1e-6 ? edge.B : graph.AddNode(port.Projection);
                    if (routeNode != previous && routeNode != edge.B && !confirmedPorts.Contains(port))
                        routeNode.IsCommonTunnelProjection = true;
                    if (routeNode != previous) graph.AddEdge(previous, routeNode, edge.Installation, edge.RouteElementId);
                    previous = routeNode;
                    var point = new XYZ(port.Point.X, port.Point.Y, routeNode.Point.Z);
                    Graph.Node shaftNode = point.DistanceTo(routeNode.Point) < 1e-6 ? routeNode : graph.AddNode(point);
                    if (shaftNode != routeNode)
                    {
                        shaftNode.IsShaftNode = true;
                        graph.AddEdge(routeNode, shaftNode, edge.Installation);
                    }
                    shaftNodes.Add(port, shaftNode);
                }
                if (previous != edge.B) graph.AddEdge(previous, edge.B, edge.Installation, edge.RouteElementId);
            }
            foreach (var port in ports.Where(port => port.Span < 0))
            {
                if (!_graphsByLevel.TryGetValue(port.Level, out var graph))
                    _graphsByLevel.Add(port.Level, graph = new Graph());
                Graph.Node node = graph.AddNode(port.Point);
                node.IsShaftNode = true;
                shaftNodes.Add(port, node);
            }
            _shaftLanes = !AllowCommonTunnel ? null : tunnels.ShaftLanes.Select(shaft => shaft.Select(floor =>
            {
                var groups = floor.Lanes.GroupBy(port => shaftNodes[port]).ToList();
                return new ShaftFloor
                {
                    MarkerId = floor.MarkerId,
                    Marker = floor.Marker,
                    Lanes = groups.Select(group =>
                        (Level: group.First().Level, Node: group.Key, HasContinuation: group.Any(confirmedPorts.Contains))).ToList(),
                    RouteIds = groups.ToDictionary(group => group.Key, group => group.Select(port => spans[port.Span].ElementId).Distinct().ToArray()),
                    DiagnosticPorts = groups.ToDictionary(group => group.Key, group => group
                        .Select(port => (Port: port, RouteId: spans[port.Span].ElementId)).ToArray()),
                };
            }).ToList()).ToList();

            foreach (var (lower, upper) in tunnels.Links)
            {
                var edge = _graphsByLevel[lower.Level].AddEdge(shaftNodes[lower], shaftNodes[upper]);
                edge.Length = lower.Point.DistanceTo(upper.Point);
                edge.IsShaftTransit = true;
            }
        }

        internal static HashSet<Graph.Node> Reachable(Graph.Node start, bool floorOnly = false)
        {
            var visited = new HashSet<Graph.Node> { start };
            var queue = new Queue<Graph.Node>();
            queue.Enqueue(start);
            while (queue.Count != 0)
            {
                Graph.Node current = queue.Dequeue();
                foreach (Graph.Edge edge in current.Edges)
                {
                    if (floorOnly && edge.IsShaftTransit) continue;
                    Graph.Node next = edge.A == current ? edge.B : edge.A;
                    if (visited.Add(next)) queue.Enqueue(next);
                }
            }
            return visited;
        }

        internal static TunnelPath FindCommonTunnel(List<List<ShaftFloor>> shafts, long fromLevel, long toLevel,
            HashSet<Graph.Node> fromNodes, HashSet<Graph.Node> toNodes, TunnelProbe probe = null, Func<TunnelPath, bool> forwardProof = null)
        {
            if (shafts == null) return null;
            TunnelPath result = null;
            var alternatives = forwardProof == null ? null : new List<TunnelPath>();
            foreach (var floors in shafts)
            {
                for (int i = 0; i < floors.Count; i++)
                foreach (var entry in floors[i].Lanes.Where(lane => lane.Level == fromLevel && fromNodes.Contains(lane.Node)))
                for (int j = 0; j < floors.Count; j++)
                foreach (var exit in floors[j].Lanes.Where(lane => lane.Level == toLevel && toNodes.Contains(lane.Node)))
                {
                    bool alreadyContinued = entry.HasContinuation && exit.HasContinuation;
                    if (probe != null)
                    {
                        if (alreadyContinued) probe.AlreadyContinuedPairs++;
                        else probe.EligiblePairs++;
                        if (probe.Pairs.Count < 50)
                            probe.Pairs.Add(new Dictionary<string, object>
                            {
                                ["from"] = ShaftPortInfo(floors[i], entry),
                                ["to"] = ShaftPortInfo(floors[j], exit),
                                ["status"] = alreadyContinued ? "already_continued" : "eligible",
                            });
                    }
                    if (alreadyContinued) continue;
                    if (result != null && alternatives == null)
                    {
                        if (probe == null) return null;
                        continue;
                    }
                    var markers = floors.Skip(Math.Min(i, j)).Take(Math.Abs(i - j) + 1).Select(floor => floor.Marker);
                    var candidate = new TunnelPath
                    {
                        Start = entry.Node, End = exit.Node,
                        Markers = (i < j ? markers : markers.Reverse()).ToList(),
                        FromRouteId = OnlyRouteId(floors[i], entry.Node),
                        ToRouteId = OnlyRouteId(floors[j], exit.Node),
                    };
                    if (result == null) result = candidate;
                    alternatives?.Add(candidate);
                }
            }
            if (alternatives != null && alternatives.Count > 1)
            {
                var proven = alternatives.Where(forwardProof).Take(2).ToList();
                if (probe != null) probe.ForwardProvenPairs = proven.Count;
                return proven.Count == 1 ? proven[0] : null;
            }
            return probe != null && probe.EligiblePairs > 1 ? null : result;
        }

        private static long OnlyRouteId(ShaftFloor floor, Graph.Node node) =>
            floor.RouteIds != null && floor.RouteIds.TryGetValue(node, out var ids) && ids.Length == 1 ? ids[0] : 0;

        internal static bool ProveForwardTunnel(TunnelPath candidate, Graph.Node start, Graph.Node target,
            IReadOnlyList<Graph.Node> followers, Func<long, XYZ, bool> isModeledEnd)
        {
            if (followers.Count == 0) return false;
            Graph.Node Other(Graph.Edge edge, Graph.Node node) => edge.A == node ? edge.B : edge.A;
            (Graph.Node Node, long Route) DeviceAnchor(Graph.Node device) =>
                (device.PrimaryCableAttachment == null ? null : Other(device.PrimaryCableAttachment, device), device.AttachedRouteId);
            (Graph.Node Node, long Route) PortAnchor(Graph.Node port, long route, ISet<Graph.Edge> stubs)
            {
                if (route == 0) return (null, 0);
                bool HasRoute(Graph.Node node) => node.Edges.Any(edge => edge.RouteElementId == route);
                if (HasRoute(port)) return (port, route);
                var attachments = port.Edges.Where(edge => !edge.IsShaftTransit && edge.RouteElementId == 0 &&
                    HasRoute(Other(edge, port))).Take(2).ToList();
                if (attachments.Count != 1) return (null, route);
                stubs.Add(attachments[0]);
                return (Other(attachments[0], port), route);
            }

            List<Graph.Edge> Walk((Graph.Node Node, long Route) from, (Graph.Node Node, long Route) to, Graph.Node blocked = null)
            {
                if (from.Node == null || to.Node == null || from.Node == blocked || to.Node == blocked) return null;
                var queue = new SortedSet<(double Distance, int Sequence, Graph.Node Node, long Route)>(
                    Comparer<(double Distance, int Sequence, Graph.Node Node, long Route)>.Create((left, right) =>
                        left.Distance != right.Distance ? left.Distance.CompareTo(right.Distance) : left.Sequence.CompareTo(right.Sequence)));
                var distances = new Dictionary<(Graph.Node Node, long Route), double> { [from] = 0 };
                var previous = new Dictionary<(Graph.Node Node, long Route), ((Graph.Node Node, long Route) Key, Graph.Edge Edge)>();
                int sequence = 0;
                queue.Add((0, sequence++, from.Node, from.Route));
                while (queue.Count > 0)
                {
                    var current = queue.Min;
                    queue.Remove(current);
                    var key = (current.Node, current.Route);
                    if (current.Distance > distances[key]) continue;
                    if (key.Node == to.Node && (key.Route == to.Route ||
                        (isModeledEnd(key.Route, key.Node.Point) && isModeledEnd(to.Route, key.Node.Point))))
                    {
                        var result = new List<Graph.Edge>();
                        while (key != from)
                        {
                            var step = previous[key];
                            result.Add(step.Edge);
                            key = step.Key;
                        }
                        return result;
                    }

                    void Enqueue(Graph.Node next, long route, Graph.Edge edge)
                    {
                        var nextKey = (next, route);
                        double distance = current.Distance + edge.Length;
                        if (distances.TryGetValue(nextKey, out double known) && distance >= known) return;
                        distances[nextKey] = distance;
                        previous[nextKey] = (key, edge);
                        queue.Add((distance, sequence++, next, route));
                    }

                    foreach (var edge in current.Node.Edges)
                    {
                        var next = Other(edge, current.Node);
                        if (edge.IsShaftTransit || next == blocked) continue;
                        long route = edge.RouteElementId;
                        if (route != 0)
                        {
                            if (route == current.Route || (isModeledEnd(current.Route, current.Node.Point) &&
                                isModeledEnd(route, current.Node.Point))) Enqueue(next, route, edge);
                        }
                        else if (edge.Length <= 1.0 / 304.8 && isModeledEnd(current.Route, current.Node.Point))
                        {
                            // Точное примыкание двух исходных концов; автосшивку пересечений и соседних ветвей обход не использует.
                            foreach (long nextRoute in next.Edges.Select(item => item.RouteElementId).Where(id => id != 0).Distinct())
                                if (isModeledEnd(nextRoute, next.Point)) Enqueue(next, nextRoute, edge);
                        }
                    }
                }
                return null;
            }

            var used = new HashSet<Graph.Edge>();
            var source = DeviceAnchor(start);
            var destination = DeviceAnchor(target);
            var ingress = PortAnchor(candidate.Start, candidate.FromRouteId, used);
            var egress = PortAnchor(candidate.End, candidate.ToRouteId, used);
            var approach = Walk(source, ingress);
            var arrival = Walk(egress, destination);
            if (approach == null || arrival == null) return false;

            var previousAnchor = egress;
            var currentAnchor = destination;
            foreach (var follower in followers)
            {
                var next = DeviceAnchor(follower);
                if (next.Node == null || previousAnchor.Node == currentAnchor.Node || currentAnchor.Node == next.Node ||
                    Walk(currentAnchor, next) == null || Walk(previousAnchor, next, currentAnchor.Node) != null) return false;
                previousAnchor = currentAnchor;
                currentAnchor = next;
            }

            used.UnionWith(approach);
            used.UnionWith(arrival);
            used.Add(start.PrimaryCableAttachment);
            used.Add(target.PrimaryCableAttachment);
            candidate.ProvenEdges = used;
            return true;
        }

        private static Dictionary<string, object> ShaftPortInfo(ShaftFloor floor, (long Level, Graph.Node Node, bool HasContinuation) port)
        {
            var routeIds = floor.RouteIds != null && floor.RouteIds.TryGetValue(port.Node, out var ids) ? ids : Array.Empty<long>();
            return new Dictionary<string, object>
            {
                ["markerId"] = floor.MarkerId,
                ["levelId"] = port.Level,
                ["markerPointMm"] = new[] { floor.Marker.X * 304.8, floor.Marker.Y * 304.8, floor.Marker.Z * 304.8 },
                ["routeElementIds"] = routeIds,
                ["hasContinuation"] = port.HasContinuation,
            };
        }

        internal static Dictionary<string, object> DescribeCommonTunnel(List<List<ShaftFloor>> shafts, long fromLevel, long toLevel,
            Graph.Node from, Graph.Node to, bool graphBuilt, Func<TunnelPath, bool> forwardProof = null, ISet<long> reachableMarkerIds = null)
        {
            var fromNodes = from == null ? new HashSet<Graph.Node>() : Reachable(from, floorOnly: true);
            var toNodes = to == null ? new HashSet<Graph.Node>() : Reachable(to, floorOnly: true);
            var floors = shafts?.SelectMany(shaft => shaft).ToList() ?? new List<ShaftFloor>();
            List<Dictionary<string, object>> Ports(long level, HashSet<Graph.Node> reachable) => floors
                .SelectMany(floor => floor.Lanes.Where(port => port.Level == level && reachable.Contains(port.Node))
                    .Select(port => ShaftPortInfo(floor, port))).ToList();
            var fromPorts = Ports(fromLevel, fromNodes);
            var toPorts = Ports(toLevel, toNodes);
            if (reachableMarkerIds != null)
                foreach (var floor in floors)
                    if (floor.Lanes.Any(port => port.Level == fromLevel && fromNodes.Contains(port.Node) ||
                        port.Level == toLevel && toNodes.Contains(port.Node)))
                        reachableMarkerIds.Add(floor.MarkerId);
            var probe = new TunnelProbe();
            FindCommonTunnel(shafts, fromLevel, toLevel, fromNodes, toNodes, probe, forwardProof);

            string reason;
            if (!graphBuilt) reason = "route_graph_unavailable";
            else if (from == null || to == null) reason = "endpoint_not_attached";
            else if (fromPorts.Count == 0 && toPorts.Count == 0) reason = "neither_endpoint_reaches_shaft_port";
            else if (fromPorts.Count == 0) reason = "from_has_no_reachable_shaft_port";
            else if (toPorts.Count == 0) reason = "to_has_no_reachable_shaft_port";
            else if (probe.EligiblePairs > 1) reason = "ambiguous_shaft_port_pairs";
            else if (probe.EligiblePairs == 1) reason = "eligible_pair_did_not_connect";
            else if (probe.AlreadyContinuedPairs > 0) reason = "both_ports_already_have_continuations";
            else reason = "no_common_confirmed_shaft";
            return new Dictionary<string, object>
            {
                ["reason"] = reason,
                ["scope"] = "confirmed_shaft_chains_with_floor_graph_reachability",
                ["fromLevelId"] = fromLevel, ["toLevelId"] = toLevel,
                ["fromDeviceNodePresent"] = from != null, ["toDeviceNodePresent"] = to != null,
                ["fromReachablePortCount"] = fromPorts.Count, ["toReachablePortCount"] = toPorts.Count,
                ["fromReachablePorts"] = fromPorts.Take(50).ToList(), ["toReachablePorts"] = toPorts.Take(50).ToList(),
                ["eligiblePairCount"] = probe.EligiblePairs, ["alreadyContinuedPairCount"] = probe.AlreadyContinuedPairs,
                ["pairs"] = probe.Pairs,
                ["forwardProvenPairCountCappedAtTwo"] = probe.ForwardProvenPairs,
            };
        }

        internal static Dictionary<string, object> DescribeJointGraph(IReadOnlyDictionary<long, Graph> graphs,
            List<List<ShaftFloor>> shafts, Graph.Node device, long firstRoute, long secondRoute, long? markerId)
        {
            var first = new HashSet<Graph.Node>();
            var second = new HashSet<Graph.Node>();
            var firstLevels = new HashSet<long>();
            var secondLevels = new HashSet<long>();
            int firstEdges = 0, secondEdges = 0;
            foreach (var level in graphs)
            foreach (Graph.Edge edge in level.Value.Edges)
            {
                if (edge.RouteElementId == firstRoute)
                {
                    first.Add(edge.A);
                    first.Add(edge.B);
                    firstLevels.Add(level.Key);
                    firstEdges++;
                }
                if (edge.RouteElementId == secondRoute)
                {
                    second.Add(edge.A);
                    second.Add(edge.B);
                    secondLevels.Add(level.Key);
                    secondEdges++;
                }
            }

            HashSet<Graph.Node> Component(IEnumerable<Graph.Node> nodes, bool floorOnly)
            {
                var component = new HashSet<Graph.Node>();
                foreach (var node in nodes)
                    if (!component.Contains(node)) component.UnionWith(Reachable(node, floorOnly));
                return component;
            }

            var firstFloorComponent = Component(first, floorOnly: true);
            var secondFloorComponent = Component(second, floorOnly: true);
            var deviceComponent = device == null ? new HashSet<Graph.Node>() : Reachable(device, floorOnly: true);
            var markerPorts = new List<Dictionary<string, object>>();
            int markerReachesFirstOnly = 0, markerReachesSecondOnly = 0, markerReachesBoth = 0;
            foreach (var floor in shafts?.SelectMany(shaft => shaft) ?? Enumerable.Empty<ShaftFloor>())
            {
                if (markerId.HasValue && floor.MarkerId != markerId.Value) continue;
                foreach (var port in floor.Lanes)
                {
                    bool firstReach = firstFloorComponent.Contains(port.Node), secondReach = secondFloorComponent.Contains(port.Node);
                    bool deviceReach = deviceComponent.Contains(port.Node);
                    if (!markerId.HasValue && !firstReach && !secondReach && !deviceReach) continue;
                    if (firstReach && secondReach) markerReachesBoth++;
                    else if (firstReach) markerReachesFirstOnly++;
                    else if (secondReach) markerReachesSecondOnly++;
                    var row = ShaftPortInfo(floor, port);
                    row["reachesFirstRoute"] = firstReach;
                    row["reachesSecondRoute"] = secondReach;
                    row["reachableFromDevice"] = deviceReach;
                    markerPorts.Add(row);
                }
            }

            bool deviceFirst = deviceComponent.Overlaps(first), deviceSecond = deviceComponent.Overlaps(second);
            bool sameFloorComponent = firstFloorComponent.Overlaps(second);
            bool sameComponent = sameFloorComponent || Component(first, floorOnly: false).Overlaps(second);
            var shared = first.Intersect(second).ToList();
            var directSyntheticEdges = graphs.Values.SelectMany(graph => graph.Edges).Where(edge =>
                edge.RouteElementId == 0 && !edge.IsShaftTransit &&
                (first.Contains(edge.A) && second.Contains(edge.B) || first.Contains(edge.B) && second.Contains(edge.A))).ToList();
            bool oriented = firstLevels.Overlaps(secondLevels) && !sameFloorComponent && markerReachesBoth == 0 &&
                (deviceFirst && !deviceSecond && markerReachesSecondOnly > 0 && markerReachesFirstOnly == 0 ||
                 deviceSecond && !deviceFirst && markerReachesFirstOnly > 0 && markerReachesSecondOnly == 0);

            return new Dictionary<string, object>
            {
                ["firstRouteFound"] = firstEdges > 0, ["secondRouteFound"] = secondEdges > 0,
                ["firstRouteEdgeCount"] = firstEdges, ["secondRouteEdgeCount"] = secondEdges,
                ["firstRouteLevelIds"] = firstLevels.OrderBy(id => id).ToList(),
                ["secondRouteLevelIds"] = secondLevels.OrderBy(id => id).ToList(),
                ["sameFloorComponent"] = sameFloorComponent, ["sameGraphComponent"] = sameComponent,
                ["sharedGraphNodeCount"] = shared.Count,
                ["directSyntheticEdgeCount"] = directSyntheticEdges.Count,
                ["directSyntheticEdgeLengthsMm"] = directSyntheticEdges.Take(50).Select(edge => edge.Length * 304.8).ToList(),
                ["sharedGraphNodesMm"] = shared.Take(50).Select(node =>
                    new[] { node.Point.X * 304.8, node.Point.Y * 304.8, node.Point.Z * 304.8 }).ToList(),
                ["deviceNodePresent"] = device != null,
                ["devicePrimaryRouteElementId"] = device == null || device.AttachedRouteId == 0 ? null : (object)device.AttachedRouteId,
                ["deviceReachesFirstRoute"] = deviceFirst, ["deviceReachesSecondRoute"] = deviceSecond,
                ["markerPortScope"] = "ports_in_confirmed_shaft_chains",
                ["markerPortCount"] = markerPorts.Count, ["markerPorts"] = markerPorts.Take(100).ToList(),
                ["disconnectedBoundaryFromDeviceToMarker"] = oriented,
                ["deviceSideRouteElementId"] = !oriented ? null : (object)(deviceFirst ? firstRoute : secondRoute),
                ["markerSideRouteElementId"] = !oriented ? null : (object)(deviceFirst ? secondRoute : firstRoute),
            };
        }

        // A shared shaft link belongs to this calculation only. It must not shorten another line.
        internal static double MeasureCommonTunnel(Graph graph, Graph.Node start, Graph.Node end, TunnelPath tunnel)
        {
            var edges = new List<Graph.Edge>();
            try
            {
                Graph.Node previous = tunnel.Start;
                for (int i = 1; i < tunnel.Markers.Count; i++)
                {
                    Graph.Node next = i == tunnel.Markers.Count - 1 ? tunnel.End :
                        new Graph.Node { Point = tunnel.Markers[i], IsShaftNode = true };
                    var edge = graph.AddEdge(previous, next);
                    edge.Length = tunnel.Markers[i - 1].DistanceTo(tunnel.Markers[i]);
                    edges.Add(edge);
                    previous = next;
                }
                if (tunnel.ProvenEdges == null) return graph.FindShortestPath(start, end);
                return graph.FindShortestPath(start, end, edge => tunnel.ProvenEdges.Contains(edge) || edges.Contains(edge));
            }
            finally
            {
                foreach (var edge in edges) graph.RemoveEdge(edge);
            }
        }

        internal Dictionary<string, object> DiagnoseRouteJoint(FamilyInstance device, long firstRoute, long secondRoute, long? markerId)
        {
            _deviceNodes.TryGetValue(device.Id.ToString(), out var node);
            var result = DescribeJointGraph(_graphsByLevel, _shaftLanes, node, firstRoute, secondRoute, markerId);
            result["deviceGraphLevelId"] = GetLevelIdForDevice(device.Document, device);
            return result;
        }

        private Func<TunnelPath, bool> ForwardProof(Document doc, Graph.Node start, Graph.Node end)
        {
            if (!_souyeFollowers.TryGetValue((start, end), out var followers)) return null;
            bool IsModeledEnd(long routeId, XYZ point)
            {
                if (!_modeledCableEnds.TryGetValue(routeId, out var ends))
                {
                    if (doc.GetElement(RevitIds.ToElementId(routeId))?.Location is LocationCurve location && location.Curve.IsBound)
                        ends = (location.Curve.GetEndPoint(0), location.Curve.GetEndPoint(1));
                    _modeledCableEnds.Add(routeId, ends);
                }

                bool Same(XYZ endPoint)
                {
                    if (endPoint == null) return false;
                    double dx = point.X - endPoint.X, dy = point.Y - endPoint.Y;
                    double tolerance = 1.0 / 304.8;
                    return dx * dx + dy * dy <= tolerance * tolerance;
                }
                return Same(ends.First) || Same(ends.Last);
            }
            return tunnel => ProveForwardTunnel(tunnel, start, end, followers, IsModeledEnd);
        }

        private bool CheckTunnel(long fromLevel, long toLevel, FamilyInstance from, FamilyInstance to)
        {
            if (fromLevel == toLevel) return true;
            if (_deviceNodes.TryGetValue(from.Id.ToString(), out var start) &&
                _deviceNodes.TryGetValue(to.Id.ToString(), out var end))
            {
                var fromNodes = Reachable(start);
                if (fromNodes.Contains(end)) return true;
                if (FindCommonTunnel(_shaftLanes, fromLevel, toLevel, Reachable(start, floorOnly: true), Reachable(end, floorOnly: true),
                    forwardProof: ForwardProof(from.Document, start, end)) != null) return true;
            }

            if (_isSouyeGraph)
            {
                var failure = RecordTunnelFailure(fromLevel, toLevel, from, to);
                if (ContinueOnTunnelFailure) return true;
                BuildError = TunnelError = failure.Message;
            }
            else
                BuildError = TunnelError = $"Нет подтверждённого межэтажного хода между устройствами ID {from.Id} и {to.Id} " +
                    $"(«{LevelName(fromLevel)}» → «{LevelName(toLevel)}»). {_tunnelPlan?.Details}";
            return false;
        }

        private static bool NeedsReachableLanes(string reason) =>
            reason == "both_ports_already_have_continuations" || reason == "ambiguous_shaft_port_pairs";

        private IReadOnlyList<TunnelReachableLane> DescribeReachableLanes(long fromLevel, long toLevel,
            Graph.Node start, Graph.Node end, List<string> gaps)
        {
            var result = new List<TunnelReachableLane>();
            if (_tunnelPlan == null || _shaftLanes == null || start == null || end == null) return result;
            var fromNodes = Reachable(start, floorOnly: true);
            var toNodes = Reachable(end, floorOnly: true);
            var upper = _tunnelPlan.Links.ToLookup(link => link.Lower, link => link.Upper);
            var lower = _tunnelPlan.Links.ToLookup(link => link.Upper, link => link.Lower);
            for (int index = 0; index < _shaftLanes.Count; index++)
            {
                var shaft = _tunnelPlan.ShaftLanes[index];
                var shaftIds = Array.AsReadOnly(shaft.Select(floor => floor.MarkerId).ToArray());
                var ports = new List<(CableWalk.ShaftPort Port, TunnelReachableLane Lane)>();
                foreach (var floor in _shaftLanes[index])
                foreach (var lane in floor.Lanes)
                {
                    bool isFrom = lane.Level == fromLevel && fromNodes.Contains(lane.Node);
                    bool isTo = lane.Level == toLevel && toNodes.Contains(lane.Node);
                    if (!isFrom && !isTo) continue;
                    foreach (var source in floor.DiagnosticPorts[lane.Node])
                    {
                        var below = Follow(source.Port, lower);
                        var above = Follow(source.Port, upper);
                        var chain = below.AsEnumerable().Reverse().Concat(new[] { source.Port }).Concat(above).ToList();
                        var info = new TunnelReachableLane
                        {
                            Side = isFrom ? TunnelFailureSide.From : TunnelFailureSide.To,
                            MarkerId = floor.MarkerId, LevelId = lane.Level, LevelName = LevelName(lane.Level),
                            RouteId = source.RouteId, OffsetMm = CableWalk.LaneOffsetMm(source.Port),
                            ShaftMarkerIds = shaftIds,
                            ContinuationMarkerIds = chain.Select(port => port.Id).ToArray(),
                            ContinuationLevelIds = chain.Select(port => port.Level).ToArray(),
                            ContinuationLevelNames = chain.Select(port => LevelName(port.Level)).ToArray(),
                            ContinuesDown = below.Count > 0, ContinuesUp = above.Count > 0,
                        };
                        ports.Add((source.Port, info));
                        result.Add(info);
                    }
                }

                var from = ports.Where(item => item.Lane.Side == TunnelFailureSide.From).ToList();
                var to = ports.Where(item => item.Lane.Side == TunnelFailureSide.To).ToList();
                if (from.Count == 0 || to.Count == 0) continue;
                int first = shaft.FindIndex(floor => floor.LevelId == fromLevel);
                int last = shaft.FindIndex(floor => floor.LevelId == toLevel);
                if (first < 0 || last < 0) continue;
                for (int i = Math.Min(first, last) + 1; i < Math.Max(first, last); i++)
                {
                    var floor = shaft[i];
                    var missingFrom = from.Where(item => !item.Lane.ContinuationMarkerIds.Contains(floor.MarkerId)).ToList();
                    var missingTo = to.Where(item => !item.Lane.ContinuationMarkerIds.Contains(floor.MarkerId)).ToList();
                    if (missingFrom.Count == 0 || missingTo.Count == 0) continue;
                    double? nearest = missingFrom.Concat(missingTo).SelectMany(item => floor.Lanes.Select(candidate =>
                        (double?)CableWalk.LaneDifferenceMm(item.Port, candidate))).Min();
                    string distance = nearest.HasValue ? $"ближайшее смещение {nearest.Value:0.##} мм" : "подводов для сравнения нет";
                    gaps.Add($"На промежуточном уровне «{LevelName(floor.LevelId)}», переход ID {floor.MarkerId}, " +
                        $"полоса не подтверждена: {distance}, допуск {CableWalk.LaneAlignmentMm:0.##} мм.");
                }
            }
            return result.OrderBy(lane => lane.Side).ThenBy(lane => lane.MarkerId)
                .ThenBy(lane => lane.RouteId).ThenBy(lane => lane.OffsetMm).ToList();

            List<CableWalk.ShaftPort> Follow(CableWalk.ShaftPort port, ILookup<CableWalk.ShaftPort, CableWalk.ShaftPort> links)
            {
                var chain = new List<CableWalk.ShaftPort>();
                while ((port = links[port].SingleOrDefault()) != null) chain.Add(port);
                return chain;
            }
        }

        private TunnelLaneDivergence DescribeLaneDivergence(long fromLevel, long toLevel, Graph.Node start, Graph.Node end)
        {
            if (_tunnelPlan == null || _shaftLanes == null || start == null || end == null) return null;
            var fromNodes = Reachable(start, floorOnly: true);
            var toNodes = Reachable(end, floorOnly: true);
            var up = _tunnelPlan.Links.ToLookup(link => link.Lower, link => link.Upper);
            var down = _tunnelPlan.Links.ToLookup(link => link.Upper, link => link.Lower);
            TunnelLaneDivergence result = null;
            int firstStep = int.MaxValue;
            foreach (int index in Enumerable.Range(0, _shaftLanes.Count)
                .OrderBy(item => _tunnelPlan.ShaftLanes[item][0].MarkerId))
            {
                var shaft = _tunnelPlan.ShaftLanes[index];
                int first = shaft.FindIndex(floor => floor.LevelId == fromLevel);
                int last = shaft.FindIndex(floor => floor.LevelId == toLevel);
                if (first < 0 || last < 0 || first == last) continue;
                var floors = _shaftLanes[index];
                int direction = Math.Sign(last - first);
                var markers = shaft.Select(floor => floor.MarkerId).ToArray();
                var taps = floors.SelectMany(floor => floor.DiagnosticPorts.SelectMany(pair => pair.Value.Select(source =>
                    (source.Port, source.RouteId, Node: pair.Key))))
                    .ToDictionary(tap => tap.Port);
                foreach (var source in taps.Values.Where(tap => tap.Port.Level == fromLevel && fromNodes.Contains(tap.Node))
                    .OrderBy(tap => tap.RouteId).ThenBy(tap => CableWalk.LaneOffsetMm(tap.Port)))
                {
                    var sourceChain = Chain(source.Port);
                    foreach (var target in taps.Values.Where(tap => tap.Port.Level == toLevel && toNodes.Contains(tap.Node))
                        .OrderBy(tap => tap.RouteId).ThenBy(tap => CableWalk.LaneOffsetMm(tap.Port)))
                    {
                        var targetChain = Chain(target.Port);
                        int at = TunnelLaneDivergence.FindFirst(markers, first, last, sourceChain, targetChain);
                        if (at < 0 || Math.Abs(at - first) >= firstStep) continue;
                        sourceChain.TryGetValue(markers[at], out var fromPort);
                        targetChain.TryGetValue(markers[at], out var toPort);
                        long level = shaft[at].LevelId;
                        var divergence = new TunnelLaneDivergence
                        {
                            LevelId = level, LevelName = LevelName(level),
                            From = DescribePort(fromPort), To = DescribePort(toPort),
                        };

                        if (fromPort != null && taps.TryGetValue(fromPort, out var fromTap) &&
                            (level == toLevel || taps.ContainsKey(toPort)) && _graphsByLevel.TryGetValue(level, out Graph graph))
                        {
                            var destination = level == toLevel ? end : taps[toPort].Node;
                            var reachable = Reachable(fromTap.Node, floorOnly: true);
                            divergence.SameComponent = reachable.Contains(destination);
                            if (divergence.SameComponent == false)
                                divergence.OpenJoints = RankGraphOpenJointPairs(graph, reachable, Reachable(destination, floorOnly: true));
                        }
                        else if (fromPort != null && fromPort.Span < 0 && toPort.Span >= 0)
                        {
                            var anchor = source.Port;
                            for (int step = first; step != at; step += direction)
                                if (sourceChain.TryGetValue(markers[step], out var nearer) && nearer.Span >= 0) anchor = nearer;
                            divergence.From.OffsetMm = CableWalk.LaneOffsetMm(anchor);
                            divergence.OffsetDifferenceMm = CableWalk.LaneDifferenceMm(anchor, toPort);
                            divergence.ToleranceMm = CableWalk.LaneAlignmentMm;
                            divergence.MatchEvidence = $"Смещение транзита взято от подводящей трассы ID {taps[anchor].RouteId}. " +
                                MatchEvidence(anchor, toPort, direction, divergence.OffsetDifferenceMm.Value);
                        }
                        result = divergence;
                        firstStep = Math.Abs(at - first);
                    }
                }

                TunnelLaneDivergence.Port DescribePort(CableWalk.ShaftPort port)
                {
                    if (port == null) return null;
                    return new TunnelLaneDivergence.Port
                    {
                        MarkerId = port.Id, IsTransit = port.Span < 0,
                        RouteId = taps.TryGetValue(port, out var tap) ? (long?)tap.RouteId : null,
                        OffsetMm = port.Span < 0 ? (double?)null : CableWalk.LaneOffsetMm(port),
                        ContinuesUp = up.Contains(port), ContinuesDown = down.Contains(port),
                    };
                }

                string MatchEvidence(CableWalk.ShaftPort source, CableWalk.ShaftPort target, int dir, double difference)
                {
                    if (difference > CableWalk.LaneAlignmentMm) return "Этот подвод вне допуска сопоставления.";
                    return ChoiceReason(source, target, dir, "от источника") ??
                        ChoiceReason(target, source, -dir, "от назначения") ??
                        "Причина отклонения этой пары не определена по данным сопоставления.";
                }

                string ChoiceReason(CableWalk.ShaftPort from, CableWalk.ShaftPort to, int dir, string side)
                {
                    if (!_tunnelPlan.LaneChoices.TryGetValue((from, dir), out var choice))
                        return $"При проверке {side} подходящая полоса не выбрана.";
                    string Route(CableWalk.ShaftPort port) => taps.TryGetValue(port, out var tap)
                        ? $"трасса ID {tap.RouteId} (переход ID {port.Id})" : $"переход ID {port.Id}";
                    if (choice.Ambiguous)
                        return $"При проверке {side} конкурируют {Route(choice.First)} и {Route(choice.Second)}.";
                    if (choice.First != to)
                        return $"Нет взаимного соответствия: при проверке {side} выбрана {Route(choice.First)}.";
                    return null;
                }
            }
            return result;

            Dictionary<long, CableWalk.ShaftPort> Chain(CableWalk.ShaftPort port)
            {
                var chain = new Dictionary<long, CableWalk.ShaftPort> { [port.Id] = port };
                for (var point = up[port].SingleOrDefault(); point != null; point = up[point].SingleOrDefault())
                    chain[point.Id] = point;
                for (var point = down[port].SingleOrDefault(); point != null; point = down[point].SingleOrDefault())
                    chain[point.Id] = point;
                return chain;
            }
        }

        private TunnelFailure RecordTunnelFailure(long fromLevel, long toLevel, Element from, Element to,
            Graph.Node start = null, Graph.Node end = null)
        {
            long fromId = RevitIds.IdOf(from.Id), toId = RevitIds.IdOf(to.Id);
            var key = (fromId, toId);
            if (_tunnelFailures.TryGetValue(key, out TunnelFailure saved)) return LastFailure = saved;
            if (_activeSouyeTopology != null && _activeSouyeTopology.TunnelFailures.TryGetValue(key, out saved) &&
                saved.FromLevelId == fromLevel && saved.ToLevelId == toLevel)
            {
                _tunnelFailures.Add(key, saved);
                return LastFailure = saved;
            }

            if (start == null) _deviceNodes.TryGetValue(from.Id.ToString(), out start);
            if (end == null) _deviceNodes.TryGetValue(to.Id.ToString(), out end);
            var markers = new HashSet<long>();
            var description = DescribeCommonTunnel(_shaftLanes, fromLevel, toLevel, start, end, _graphsByLevel.Count > 0,
                start == null || end == null ? null : ForwardProof(from.Document, start, end), markers);
            string reason = (string)description["reason"];
            bool missingFrom = (int)description["fromReachablePortCount"] == 0;
            bool missingTo = (int)description["toReachablePortCount"] == 0;
            var side = missingFrom ? (missingTo ? TunnelFailureSide.Both : TunnelFailureSide.From) :
                (missingTo ? TunnelFailureSide.To : TunnelFailureSide.None);
            var hints = new List<TunnelHint>();
            if (missingFrom) hints.AddRange(DescribeNearestOpenJoint(fromLevel, fromId, start));
            if (missingTo) hints.AddRange(DescribeNearestOpenJoint(toLevel, toId, end));
            if (_tunnelPlan != null)
            {
                hints.AddRange(_tunnelPlan.Issues.Where(hint => hint.MarkerIds.Any(markers.Contains)));
                // Без подвода достижимым может быть другой конец той же подтверждённой шахты.
                var sameShaft = new HashSet<long>(_tunnelPlan.ShaftLanes
                    .Where(shaft => shaft.Any(floor => markers.Contains(floor.MarkerId)))
                    .SelectMany(shaft => shaft).Select(floor => floor.MarkerId));
                foreach (var marker in _tunnelPlan.MarkersWithoutCable
                    .Where(port => (port.Level == fromLevel || port.Level == toLevel) && sameShaft.Contains(port.Id))
                    .OrderBy(port => port.Level).ThenBy(port => port.Id))
                {
                    if (_diagnosticModelSpans == null || _diagnosticDocument != from.Document)
                    {
                        _diagnosticModelSpans = CableWalk.ReadModelSpans(from.Document, _floorParameter);
                        _diagnosticDocument = from.Document;
                    }
                    hints.AddRange(CableWalk.DescribeMissingCable(marker, _tunnelSpans, _diagnosticModelSpans, LevelName));
                }
            }

            string MissingPort(long id, long level, Graph.Node node) => node == null
                ? $"Устройство ID {id} на уровне «{LevelName(level)}» не привязано к узлу трассы."
                : $"От устройства ID {id} граф не достиг ни одного подвода подтверждённой цепочки шахты на уровне «{LevelName(level)}».";

            var details = new List<string>();
            if (missingFrom) details.Add(MissingPort(fromId, fromLevel, start));
            if (missingTo) details.Add(MissingPort(toId, toLevel, end));
            if (side == TunnelFailureSide.None)
            {
                switch (reason)
                {
                    case "ambiguous_shaft_port_pairs":
                        details.Add($"Не удалось однозначно выбрать пару подводов шахты из {description["eligiblePairCount"]} вариантов.");
                        break;
                    case "eligible_pair_did_not_connect":
                        details.Add("Найденная пара подводов не дала связного хода.");
                        break;
                    case "both_ports_already_have_continuations":
                        details.Add("Достижимые подводы уже принадлежат разным подтверждённым продолжениям.");
                        break;
                    default:
                        details.Add("Достижимые подводы не соединены общей подтверждённой шахтой.");
                        break;
                }
            }
            IReadOnlyList<TunnelReachableLane> reachableLanes = Array.Empty<TunnelReachableLane>();
            string laneDetails = null;
            TunnelLaneDivergence divergence = null;
            if (NeedsReachableLanes(reason))
            {
                var gaps = new List<string>();
                reachableLanes = DescribeReachableLanes(fromLevel, toLevel, start, end, gaps);
                if (reachableLanes.Count > 0)
                {
                    var laneMessages = new List<string>
                    {
                        TunnelReachableLane.FormatSide(reachableLanes, TunnelFailureSide.From),
                        TunnelReachableLane.FormatSide(reachableLanes, TunnelFailureSide.To),
                    };
                    if (reason == "both_ports_already_have_continuations")
                    {
                        laneMessages.Add($"Общей подтверждённой полосы между уровнями «{LevelName(fromLevel)}» и «{LevelName(toLevel)}» нет.");
                        divergence = DescribeLaneDivergence(fromLevel, toLevel, start, end);
                        if (divergence != null) laneMessages.Add(TunnelLaneDivergence.Format(divergence));
                    }
                    laneMessages.AddRange(gaps);
                    laneDetails = string.Join(" ", laneMessages);
                    details.Add(laneDetails);
                }
            }
            details.AddRange(hints.Take(8).Select(hint => hint.Message));
            var failure = new TunnelFailure
            {
                FromDeviceId = fromId, ToDeviceId = toId, FromLevelId = fromLevel, ToLevelId = toLevel,
                Reason = reason, Side = side, RelevantHints = hints.AsReadOnly(), ReachableLanes = reachableLanes,
                ReachableLaneDetails = laneDetails, LaneDivergence = divergence,
                Message = $"Нет подтверждённого межэтажного хода между устройствами ID {fromId} и {toId} " +
                    $"(«{LevelName(fromLevel)}» → «{LevelName(toLevel)}»). {string.Join(" ", details)}",
            };
            _tunnelFailures.Add(key, failure);
            if (_activeSouyeTopology != null) _activeSouyeTopology.TunnelFailures[key] = failure;
            return LastFailure = failure;
        }

        private string LevelName(long id) => _levelsById.TryGetValue(id, out Level level) ? level.Name : id.ToString();

        private IEnumerable<TunnelHint> DescribeNearestOpenJoint(long level, long deviceId, Graph.Node device)
        {
            if (device != null && _graphsByLevel.TryGetValue(level, out Graph graph))
            {
                var reachable = Reachable(device, floorOnly: true);
                // Порт на оси трассы использует существующий узел без флага IsShaftNode.
                var ports = _shaftLanes?.SelectMany(shaft => shaft).SelectMany(floor => floor.Lanes)
                    .Where(port => port.Level == level).Select(port => port.Node) ?? Enumerable.Empty<Graph.Node>();
                var joints = FindNearestOpenJoint(graph, reachable, ports);
                if (joints.Count > 0)
                {
                    foreach (var (first, second, distance) in joints)
                        yield return new TunnelHint(TunnelHintKind.NearestOpenJoint,
                            $"От устройства ID {deviceId}: возможный стык свободных концов трасс ID {first} и {second}, " +
                            $"зазор {distance:0.#} мм. Вторая трасса входит в компоненту с подводом к шахте.",
                            Array.Empty<long>(), new[] { first, second }, level, distance);
                    yield break;
                }
            }
            yield return new TunnelHint(TunnelHintKind.NearestOpenJoint,
                $"Для устройства ID {deviceId} ближайший стык свободных концов с компонентой, имеющей подвод к шахте, не определён.",
                Array.Empty<long>(), levelId: level);
        }

        internal static IReadOnlyList<(long First, long Second, double DistanceMm)> FindNearestOpenJoint(Graph graph,
            HashSet<Graph.Node> reachable, IEnumerable<Graph.Node> shaftPorts)
        {
            var shaftSide = new HashSet<Graph.Node>();
            foreach (var port in graph.Nodes.Where(node => node.IsShaftNode).Concat(shaftPorts))
                if (!reachable.Contains(port) && !shaftSide.Contains(port))
                    shaftSide.UnionWith(Reachable(port, floorOnly: true));
            if (shaftSide.Count == 0) return Array.Empty<(long, long, double)>();
            return RankGraphOpenJointPairs(graph, reachable, shaftSide);
        }

        private static IReadOnlyList<(long First, long Second, double DistanceMm)> RankGraphOpenJointPairs(Graph graph,
            HashSet<Graph.Node> reachable, HashSet<Graph.Node> shaftSide)
        {
            var ends = graph.Nodes.Where(node => !node.IsShaftNode && !node.IsCommonTunnelProjection)
                .Select(node => (Node: node, Edges: node.Edges.Where(edge => edge.RouteElementId > 0 && !edge.IsShaftTransit).Take(2).ToArray()))
                .Where(item => item.Edges.Length == 1).ToList();
            (long Route, double X, double Y, double Z) Endpoint(Graph.Node node, long route) =>
                (route, node.Point.X, node.Point.Y, node.Point.Z);

            return RankOpenJointPairs(
                ends.Where(item => reachable.Contains(item.Node)).Select(item => Endpoint(item.Node, item.Edges[0].RouteElementId)),
                ends.Where(item => shaftSide.Contains(item.Node)).Select(item => Endpoint(item.Node, item.Edges[0].RouteElementId)));
        }

        internal static IReadOnlyList<(long First, long Second, double DistanceMm)> RankOpenJointPairs(
            IEnumerable<(long Route, double X, double Y, double Z)> from, IEnumerable<(long Route, double X, double Y, double Z)> to)
        {
            var targets = to.ToList();
            var best = new Dictionary<(long First, long Second), double>();
            foreach (var a in from)
            foreach (var b in targets)
            {
                if (a.Route == b.Route) continue;
                double x = a.X - b.X, y = a.Y - b.Y, z = a.Z - b.Z;
                double squared = x * x + y * y + z * z;
                var key = (a.Route, b.Route);
                if (!best.TryGetValue(key, out double previous) || squared < previous) best[key] = squared;
            }
            return best.OrderBy(pair => pair.Value).ThenBy(pair => pair.Key.First).ThenBy(pair => pair.Key.Second).Take(3)
                .Select(pair => (pair.Key.First, pair.Key.Second, Math.Sqrt(pair.Value) * 304.8)).ToArray();
        }

        // ============================================================
        // Строим графы по уровням
        // ============================================================

        /// <summary>
        /// Построить графы трасс по уровням и привязать все устройства.
        /// Параметр filterParam позволяет фильтровать трассы по значению параметра "Comments".
        /// </summary>
        /// <summary>
        /// Builds routing graphs per Revit level and attaches all controllers, expanders,
        /// and devices to these graphs.
        ///
        /// The method performs several stages:
        /// <para>
        /// 1) Collects all mechanical equipment (OST_MechanicalEquipment) elements,
        ///    optionally filtered by the system parameter "Comments", and creates
        ///    level-based routing graphs from their curves (excluding inter-floor
        ///    transition families).
        /// </para>
        /// <para>
        /// 2) Adds all "ARBM_Межэтажный переход" (inter-floor transition) families
        ///    as dedicated transition nodes into the corresponding level graphs,
        ///    with duplicate detection by ID and coordinates.
        /// </para>
        /// <para>
        /// 3) Automatically connects and splits edges within each level graph
        ///    to ensure proper topology for routing.
        /// </para>
        /// <para>
        /// 4) Attaches controllers, expanders, and all devices in their loops
        ///    to the appropriate level graphs, and connects different levels
        ///    using transition nodes according to the actual device sequence
        ///    in each loop, with validation of transition availability between levels.
        /// </para>
        ///
        /// <para><b>RU:</b></para>
        /// <para>
        /// Метод строит графы трасс для каждого уровня Revit и привязывает к ним
        /// контроллеры, расширители и устройства.
        /// </para>
        /// <para>
        /// Этапы работы:
        /// </para>
        /// <para>
        /// 1) Собирает все элементы категории OST_MechanicalEquipment, при необходимости
        ///    фильтруя их по параметру "Комментарии", и формирует графы трасс по уровням
        ///    на основе их геометрии (кроме семейств межэтажных переходов).
        /// </para>
        /// <para>
        /// 2) Добавляет все семейства "ARBM_Межэтажный переход" как специальные узлы
        ///    переходов между уровнями, с проверкой дублирования по ID и координатам.
        /// </para>
        /// <para>
        /// 3) Выполняет автосшивку и разрезание рёбер внутри каждого графа,
        ///    обеспечивая корректную топологию для поиска маршрутов.
        /// </para>
        /// <para>
        /// 4) Привязывает контроллеры, расширители и устройства в их петлях
        ///    к соответствующим графам уровней и соединяет уровни между собой
        ///    через узлы переходов в соответствии с фактической последовательностью
        ///    устройств, включая проверку наличия переходов между уровнями.
        /// </para>
        /// </summary>
        /// <param name="doc">
        /// The active Revit document.
        /// <para>RU: Текущий документ Revit.</para>
        /// </param>
        /// <param name="controllers">
        /// The collection of controllers with their associated loops and devices
        /// that should be attached to the routing graphs.
        /// <para>RU: Коллекция контроллеров с их петлями и устройствами,
        /// которые должны быть привязаны к графам.</para>
        /// </param>
        /// <param name="filterParam">
        /// Optional filter value for the system parameter "Comments".
        /// If empty or <c>null</c>, all mechanical equipment elements are used;
        /// otherwise, only elements whose "Comments" value equals this string
        /// (case-insensitive) are included in the routing graphs.
        /// <para>
        /// RU: Необязательный фильтр по параметру «Комментарии».  
        /// Если пустой или <c>null</c> — используются все элементы.  
        /// Если задан — используются только элементы, у которых значение параметра
        /// «Комментарии» совпадает с указанным (без учёта регистра).
        /// </para>
        /// </param>

        public void BuildGraphsByLevel(Document doc, List<ControllerWithLoops> controllers, string filterParam = "", Func<Element, bool> routeFilter = null)
        {
            ResetTunnelDiagnostics();
            // Кэшируем уровни Revit в локальную структуру.
            // EN: Cache all Revit levels into internal dictionary.
            CacheLevels(doc);

            // Очищаем все графы уровней — начинаем построение заново.
            // EN: Reset all level graphs.
            _graphsByLevel.Clear();

            // Очищаем словарь узлов устройств.
            // EN: Reset device node registry.
            _deviceNodes.Clear();

            // Очищаем словарь переходных узлов.
            // EN: Reset transition node registry.

            // Собираем все экземпляры MechanicalEquipment.
            // EN: Collect all mechanical equipment instances.
            var collector = new FilteredElementCollector(doc)
                .OfCategory(BuiltInCategory.OST_MechanicalEquipment)
                .WhereElementIsNotElementType();

            // По умолчанию — без фильтра.
            // EN: Default: no filtering.
            IEnumerable<Element> filteredElements = collector;

            // Маркировка AerBIM передаёт свой отбор трасс (по ADSK_Группирование); журнал его не задаёт.
            if (routeFilter != null)
            {
                filteredElements = collector.Where(routeFilter);
            }
            // Если задан фильтр по параметру "Комментарии" — применяем его.
            // EN: Apply comment-based filter if provided.
            else if (!string.IsNullOrEmpty(filterParam))
            {
                filteredElements = collector.Where(el =>
                {
                    // Получаем значение параметра "Комментарии".
                    // EN: Read "Comments" parameter.
                    string comments = el.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.AsString();

                    // Сравниваем с фильтром без учёта регистра.
                    // EN: Case-insensitive comparison.
                    return PluginForRevit2022.Core.CommentsKey.Same(comments, filterParam);
                });
            }

            // --- Шаг 1: Собрать все трассы (кроме переходов)
            var allRoutes = new List<Element>();
            foreach (var el in filteredElements)
            {
                // Пробуем привести элемент к FamilyInstance.
                // EN: Try cast to FamilyInstance.
                var fi = el as FamilyInstance;

                // Если это переход — пропускаем (обработаем позже).
                // EN: Skip transition families.
                if (fi != null && fi.Symbol.FamilyName == TRANSITION_FAMILY_NAME)
                    continue;
                allRoutes.Add(el);
                // Если элемент имеет геометрию в виде линии — это трасса.
                // EN: If element has curve geometry — treat as routing segment.
                if (el.Location is LocationCurve lc)
                {
                    // Получаем кривую.
                    // EN: Extract curve.
                    var c = lc.Curve;

                    // Получаем точки начала и конца.
                    // EN: Curve endpoints.
                    var p1 = c.GetEndPoint(0);
                    var p2 = c.GetEndPoint(1);

                    // Определяем уровень по хосту.
                    // EN: Determine level ID from host.
                    long levelId = GetLevelIdFromHost(el);

                    // Создаём граф уровня, если его ещё нет.
                    // EN: Ensure graph exists.
                    if (!_graphsByLevel.ContainsKey(levelId))
                        _graphsByLevel[levelId] = new Graph();

                    // Получаем граф уровня.
                    // EN: Retrieve graph.
                    var graph = _graphsByLevel[levelId];

                    // Z берём строго по уровню, иначе — по геометрии.
                    // EN: Use level elevation for Z.
                    double z = _levelsById.ContainsKey(levelId)
                        ? _levelsById[levelId].Elevation
                        : p1.Z;

                    // Добавляем узлы трассы.
                    // EN: Add segment endpoints as nodes.
                    var n1 = graph.AddNode(new XYZ(p1.X, p1.Y, z));
                    var n2 = graph.AddNode(new XYZ(p2.X, p2.Y, z));

                    // Добавляем ребро между узлами.
                    // EN: Add edge between nodes.
                    graph.AddEdge(n1, n2, ReadInstallation(el), PluginForRevit2022.Core.RevitIds.IdOf(el.Id));
                }
            }
            // ✅ ВАЛИДАЦИЯ: трассы
            if (!SecurityDataValidator.ValidateRoutes(allRoutes))
            {
                BuildError = "трассы не прошли проверку";
                return;
            }
            // --- Шаг 1.5: Добавить семейства переходов
            // EN: Add transition families as nodes.

            // --- Шаг 2: Автосшивка и разрезание рёбер
            // Радиус поиска для автосшивки (в футах).
            // EN: Autoconnect search radius.
            double radiusFeet = 500.0 / 304.8;

            // Обрабатываем каждый граф уровня.
            // EN: Process each level graph.
            foreach (var graph in _graphsByLevel.Values)
            {
                // Автоматически соединяем близкие узлы.
                // EN: Autoconnect nearby nodes.
                AutoConnectMechanicalEquipment(graph, radiusFeet);

                // Разрезаем рёбра в местах пересечений.
                // EN: Split edges at intersections.
                SplitEdgesByNodes(graph);
            }

            AddTunnels(doc, filterParam);

            // --- Шаг 3: Привязка всех устройств всех контроллеров
            foreach (var ctrl in controllers)
            {
                // Получаем точку вставки контроллера.
                // EN: Get controller location point.
                var lpCtrl = ctrl.Controller.Location as LocationPoint;
                if (lpCtrl == null) continue;

                // Определяем уровень контроллера.
                // EN: Determine controller level.
                long ctrlLevel = GetLevelIdForDevice(doc, ctrl.Controller);

                // Создаём граф уровня при необходимости.
                // EN: Ensure graph exists.
                if (!_graphsByLevel.ContainsKey(ctrlLevel))
                    _graphsByLevel[ctrlLevel] = new Graph();

                // Получаем граф уровня контроллера.
                // EN: Retrieve graph.
                var graphCtrl = _graphsByLevel[ctrlLevel];

                // Добавляем контроллер как узел графа.
                // EN: Attach controller node.
                AttachDeviceToGraphFixed(
                    graphCtrl, ctrl.Controller.Id.ToString(), lpCtrl.Point, doc, ctrlLevel);

                // --- Обработка расширителей контроллера
                foreach (var exp in ctrl.Expanders)
                {
                    // Расширитель находится на том же уровне, что и контроллер.
                    // EN: Expander inherits controller level.
                    XYZ expPoint = lpCtrl.Point;
                    long expLevel = ctrlLevel;
                    var graphExp = graphCtrl;

                    // Добавляем расширитель в граф.
                    // EN: Attach expander node.
                    AttachDeviceToGraphFixed(graphExp, exp.ExpanderId.ToString(), expPoint, doc, expLevel);

                    // Получаем FamilyInstance контроллера (для переходов).
                    // EN: Retrieve controller FI.
                    var expFi = ctrl.Controller;

                    if (expFi == null)
                        continue;

                    // --- Обработка петель расширителя
                    foreach (var loop in exp.Loops)
                    {
                        // 2) Фактическое построение переходов
                        // Начинаем с расширителя.
                        // EN: Start from expander.
                        FamilyInstance prevDev = expFi;
                        long prevLevel = expLevel;

                        foreach (var dev in loop.Devices)
                        {
                            // Получаем точку вставки устройства.
                            // EN: Get device location.
                            var lpDev = dev.Location as LocationPoint;
                            if (lpDev == null) continue;

                            // Определяем уровень устройства.
                            // EN: Determine device level.
                            long devLevel = GetLevelIdForDevice(doc, dev);

                            // Создаём граф уровня при необходимости.
                            // EN: Ensure graph exists.
                            if (!_graphsByLevel.ContainsKey(devLevel))
                                _graphsByLevel[devLevel] = new Graph();

                            // Получаем граф уровня устройства.
                            // EN: Retrieve graph.
                            var graphDev = _graphsByLevel[devLevel];

                            // Добавляем устройство в граф.
                            // EN: Attach device node.
                            AttachDeviceToGraphFixed(graphDev, dev.Id.ToString(), lpDev.Point, doc, devLevel);

                            // Если устройство на другом уровне — создаём вертикальную связь.
                            // EN: Connect levels if changed.

                            // Обновляем предыдущие значения.
                            // EN: Update previous device and level.
                            if (!CheckTunnel(prevLevel, devLevel, prevDev, dev)) return;
                            prevDev = dev;
                            prevLevel = devLevel;
                        }
                    }
                }

                // --- Обработка петель контроллера (аналогично расширителю)
                foreach (var loop in ctrl.Loops)
                {
                    // Определяем уровни устройств в петле.
                    // EN: Determine levels in chain.


                    // 2) Построение графа по фактической последовательности устройств
                    // Начинаем с контроллера.
                    // EN: Start from controller.
                    FamilyInstance prevDev = ctrl.Controller;
                    long prevLevel = ctrlLevel;

                    foreach (var dev in loop.Devices)
                    {
                        // Получаем точку вставки устройства.
                        // EN: Get device location.
                        var lpDev = dev.Location as LocationPoint;
                        if (lpDev == null) continue;

                        // Определяем уровень устройства.
                        // EN: Determine device level.
                        long devLevel = GetLevelIdForDevice(doc, dev);

                        // Создаём граф уровня при необходимости.
                        // EN: Ensure graph exists.
                        if (!_graphsByLevel.ContainsKey(devLevel))
                            _graphsByLevel[devLevel] = new Graph();

                        // Получаем граф уровня устройства.
                        // EN: Retrieve graph.
                        var graphDev = _graphsByLevel[devLevel];

                        // Добавляем устройство в граф.
                        // EN: Attach device node.
                        AttachDeviceToGraphFixed(graphDev, dev.Id.ToString(), lpDev.Point, doc, devLevel);

                        // Если уровень изменился — создаём вертикальную связь.
                        // EN: Connect levels if changed.

                        // Обновляем предыдущие значения.
                        // EN: Update previous device and level.
                        if (!CheckTunnel(prevLevel, devLevel, prevDev, dev)) return;
                        prevDev = dev;
                        prevLevel = devLevel;
                    }
                }
            }
        }

        /// <summary>
        /// Builds routing graphs per Revit level and attaches all APS controllers
        /// and APS devices to these graphs.
        /// 
        /// The method performs several stages:
        /// <para>
        /// 1) Collects all mechanical equipment (OST_MechanicalEquipment) elements,
        ///    optionally filtered by the system parameter "Comments", and creates
        ///    level-based routing graphs from their curves (excluding inter-floor
        ///    transition families).
        /// </para>
        /// <para>
        /// 2) Adds all "ARBM_Межэтажный переход" (inter-floor transition) families
        ///    as dedicated transition nodes into the corresponding level graphs,
        ///    with duplicate detection by ID and coordinates.
        /// </para>
        /// <para>
        /// 3) Automatically connects and splits edges within each level graph
        ///    to ensure proper topology for routing.
        /// </para>
        /// <para>
        /// 4) Attaches APS controllers and all APS devices in their loops
        ///    to the appropriate level graphs, and connects different levels
        ///    using transition nodes according to the actual device sequence
        ///    in each loop, with validation of transition availability between levels.
        /// </para>
        ///
        /// <para><b>RU:</b></para>
        /// <para>
        /// Метод строит графы трасс для каждого уровня Revit и привязывает к ним
        /// контроллеры АПС и устройства АПС.
        /// </para>
        /// <para>
        /// Этапы работы:
        /// </para>
        /// <para>
        /// 1) Собирает все элементы категории OST_MechanicalEquipment, при необходимости
        ///    фильтруя их по параметру "Комментарии", и формирует графы трасс по уровням
        ///    на основе их геометрии (кроме семейств межэтажных переходов).
        /// </para>
        /// <para>
        /// 2) Добавляет все семейства "ARBM_Межэтажный переход" как специальные узлы
        ///    переходов между уровнями, с проверкой дублирования по ID и координатам.
        /// </para>
        /// <para>
        /// 3) Выполняет автосшивку и разрезание рёбер внутри каждого графа,
        ///    обеспечивая корректную топологию для поиска маршрутов.
        /// </para>
        /// <para>
        /// 4) Привязывает контроллеры АПС и устройства в их петлях
        ///    к соответствующим графам уровней и соединяет уровни между собой
        ///    через узлы переходов в соответствии с фактической последовательностью
        ///    устройств, включая проверку наличия переходов между уровнями.
        /// </para>
        /// </summary>
        /// <param name="doc">
        /// The active Revit document.
        /// <para>RU: Текущий документ Revit.</para>
        /// </param>
        /// <param name="controllers">
        /// The collection of APS controllers with their associated loops and devices
        /// that should be attached to the routing graphs.
        /// <para>RU: Коллекция контроллеров АПС с их петлями и устройствами,
        /// которые должны быть привязаны к графам.</para>
        /// </param>
        /// <param name="filterParam">
        /// Optional filter value for the system parameter "Comments".
        /// If empty or <c>null</c>, all mechanical equipment elements are used;
        /// otherwise, only elements whose "Comments" value equals this string
        /// (case-insensitive) are included in the routing graphs.
        /// <para>
        /// RU: Необязательный фильтр по параметру «Комментарии».  
        /// Если пустой или <c>null</c> — используются все элементы.  
        /// Если задан — используются только элементы, у которых значение параметра
        /// «Комментарии» совпадает с указанным (без учёта регистра).
        /// </para>
        /// </param>
        public void BuildGraphsByLevel(Document doc, List<ApsControllerWithLoops> controllers, string filterParam = "")
        {
            ResetTunnelDiagnostics();
            // ============================================================
            // 0. Cache levels and reset internal structures
            // ============================================================

            CacheLevels(doc);
            _graphsByLevel.Clear();
            _deviceNodes.Clear();

            // ============================================================
            // 1. Collect mechanical equipment (routing segments)
            // ============================================================

            var collector = new FilteredElementCollector(doc)
                .OfCategory(BuiltInCategory.OST_MechanicalEquipment)
                .WhereElementIsNotElementType();

            IEnumerable<Element> filteredElements = collector;

            if (!string.IsNullOrEmpty(filterParam))
            {
                filteredElements = collector.Where(el =>
                {
                    string comments = el.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.AsString();
                    return PluginForRevit2022.Core.CommentsKey.Same(comments, filterParam);
                });
            }


            var allRoutes = new List<Element>();

            foreach (var el in filteredElements)
            {
                var fi = el as FamilyInstance;

                if (fi != null && fi.Symbol.FamilyName == TRANSITION_FAMILY_NAME)
                    continue;

                allRoutes.Add(el);

                if (el.Location is LocationCurve lc)
                {
                    var c = lc.Curve;
                    var p1 = c.GetEndPoint(0);
                    var p2 = c.GetEndPoint(1);

                    long levelId = GetLevelIdFromHost(el);

                    if (!_graphsByLevel.ContainsKey(levelId))
                        _graphsByLevel[levelId] = new Graph();

                    var graph = _graphsByLevel[levelId];

                    double z = _levelsById.ContainsKey(levelId)
                        ? _levelsById[levelId].Elevation
                        : p1.Z;

                    var n1 = graph.AddNode(new XYZ(p1.X, p1.Y, z));
                    var n2 = graph.AddNode(new XYZ(p2.X, p2.Y, z));

                    graph.AddEdge(n1, n2, ReadInstallation(el), PluginForRevit2022.Core.RevitIds.IdOf(el.Id));
                }
            }

            if (!SecurityDataValidator.ValidateRoutes(allRoutes))
            {
                BuildError = "трассы не прошли проверку";
                return;
            }

            // ============================================================
            // 2. Add transition families
            // ============================================================


            // ============================================================
            // 3. Autoconnect and split edges
            // ============================================================

            double radiusFeet = 500.0 / 304.8;

            foreach (var graph in _graphsByLevel.Values)
            {
                AutoConnectMechanicalEquipment(graph, radiusFeet);
                SplitEdgesByNodes(graph);
            }

            AddTunnels(doc, filterParam);

            // ============================================================
            // 4. Attach APS controllers and APS devices
            // ============================================================

            foreach (var ctrl in controllers)
            {
                var ctrlFi = ctrl.Controller.Element;
                var lpCtrl = ctrlFi.Location as LocationPoint;
                if (lpCtrl == null)
                    continue;

                long ctrlLevel = GetLevelIdForDevice(doc, ctrlFi);

                if (!_graphsByLevel.ContainsKey(ctrlLevel))
                    _graphsByLevel[ctrlLevel] = new Graph();

                var graphCtrl = _graphsByLevel[ctrlLevel];

                AttachDeviceToGraphFixed(
                    graphCtrl,
                    ctrl.Controller.Element.Id.ToString(),
                    lpCtrl.Point,
                    doc,
                    ctrlLevel);

                // ============================================================
                // Process APS loops (no expanders in APS)
                // ============================================================

                foreach (var loop in ctrl.Loops)
                {
                    FamilyInstance prevDev = ctrlFi;
                    long prevLevel = ctrlLevel;

                    foreach (var devInfo in loop.Devices)
                    {
                        var dev = devInfo.BaseInfo.Element;
                        var lpDev = dev.Location as LocationPoint;
                        if (lpDev == null)
                            continue;

                        long devLevel = GetLevelIdForDevice(doc, dev as FamilyInstance);

                        if (!_graphsByLevel.ContainsKey(devLevel))
                            _graphsByLevel[devLevel] = new Graph();

                        var graphDev = _graphsByLevel[devLevel];

                        AttachDeviceToGraphFixed(
                            graphDev,
                            dev.Id.ToString(),
                            lpDev.Point,
                            doc,
                            devLevel);


                        if (!CheckTunnel(prevLevel, devLevel, prevDev, dev as FamilyInstance)) return;
                        prevDev = dev as FamilyInstance;
                        prevLevel = devLevel;
                    }
                }
            }
        }

        /// <summary>
        /// Builds routing graphs per Revit level and attaches Souye controller
        /// and Souye devices to these graphs.
        /// 
        /// The method performs the same stages as BuildGraphsByLevel for APS:
        /// <para>
        /// 1) Collects all mechanical equipment (OST_MechanicalEquipment) elements,
        ///    optionally filtered by the system parameter "Comments", and creates
        ///    level-based routing graphs from their curves (excluding inter-floor
        ///    transition families).
        /// </para>
        /// <para>
        /// 2) Adds all "ARBM_Межэтажный переход" (inter-floor transition) families
        ///    as dedicated transition nodes into the corresponding level graphs.
        /// </para>
        /// <para>
        /// 3) Automatically connects and splits edges within each level graph
        ///    to ensure proper topology for routing.
        /// </para>
        /// <para>
        /// 4) Attaches Souye controller and all Souye devices in their loop groups
        ///    to the appropriate level graphs, and connects different levels
        ///    using transition nodes.
        /// </para>
        /// </summary>
        /// <param name="doc">
        /// The active Revit document.
        /// <para>RU: Текущий документ Revit.</para>
        /// </param>
        /// <param name="data">
        /// The Souye controller with loop groups and devices
        /// that should be attached to the routing graphs.
        /// <para>RU: Контроллер СОУЭ с группами петель и устройствами,
        /// которые должны быть привязаны к графам.</para>
        /// </param>
        /// <param name="filterParam">
        /// Optional filter value for the system parameter "Comments".
        /// If empty or <c>null</c>, all mechanical equipment elements are used;
        /// otherwise, only elements whose "Comments" value equals this string
        /// (case-insensitive) are included in the routing graphs.
        /// </param>
        private sealed class SouyeTopology
        {
            public Dictionary<long, Graph> Graphs;
            public Dictionary<string, Graph.Node> DeviceNodes;
            public CableWalk.TunnelPlan TunnelPlan;
            public IReadOnlyList<CableWalk.RouteSpan> TunnelSpans;
            public readonly Dictionary<(long From, long To), TunnelFailure> TunnelFailures =
                new Dictionary<(long From, long To), TunnelFailure>();
            public List<List<ShaftFloor>> ShaftLanes;

            public SouyeTopology Copy()
            {
                var nodes = new Dictionary<Graph.Node, Graph.Node>();
                var graphs = new Dictionary<long, Graph>();
                foreach (var pair in Graphs)
                {
                    var graph = new Graph();
                    graphs.Add(pair.Key, graph);
                    foreach (var node in pair.Value.Nodes)
                    {
                        Graph.Node copy = graph.AddNode(node.Point);
                        copy.IsShaftNode = node.IsShaftNode;
                        copy.IsCommonTunnelProjection = node.IsCommonTunnelProjection;
                        nodes.Add(node, copy);
                    }
                }
                foreach (var pair in Graphs)
                    foreach (var edge in pair.Value.Edges)
                    {
                        var copy = graphs[pair.Key].AddEdge(nodes[edge.A], nodes[edge.B], edge.Installation, edge.RouteElementId);
                        copy.Length = edge.Length;
                        copy.IsShaftTransit = edge.IsShaftTransit;
                    }
                return new SouyeTopology
                {
                    Graphs = graphs,
                    DeviceNodes = DeviceNodes.ToDictionary(pair => pair.Key, pair => nodes[pair.Value]),
                    TunnelPlan = TunnelPlan,
                    TunnelSpans = TunnelSpans,
                    ShaftLanes = ShaftLanes?.Select(shaft => shaft.Select(floor => new ShaftFloor
                    {
                        MarkerId = floor.MarkerId,
                        Marker = floor.Marker,
                        Lanes = floor.Lanes.Select(lane => (Level: lane.Level, Node: nodes[lane.Node], HasContinuation: lane.HasContinuation)).ToList(),
                        RouteIds = floor.RouteIds.ToDictionary(pair => nodes[pair.Key], pair => pair.Value),
                        DiagnosticPorts = floor.DiagnosticPorts.ToDictionary(pair => nodes[pair.Key], pair => pair.Value),
                    }).ToList()).ToList(),
                };
            }
        }

        private readonly Dictionary<Func<Element, bool>, SouyeTopology> _souyeTopology =
            new Dictionary<Func<Element, bool>, SouyeTopology>();

        internal void ReuseSouyeTopologyFor(IEnumerable<Func<Element, bool>> filters)
        {
            _diagnosticModelSpans = null;
            _diagnosticDocument = null;
            _souyeTopology.Clear();
            foreach (var filter in filters) _souyeTopology.Add(filter, null);
        }

        public void BuildGraphsByLevel(Document doc, SouyeControllerWithLoops data, string filterParam = "", Func<Element, bool> routeFilter = null) =>
            BuildSouyeGraphs(doc, data, filterParam, routeFilter, validateConnections: true);

        internal void BuildSouyeDiagnosticGraph(Document doc, SouyeControllerWithLoops data, string filterParam, Func<Element, bool> routeFilter) =>
            BuildSouyeGraphs(doc, data, filterParam, routeFilter, validateConnections: false);

        internal bool ValidateSouyeDiagnosticPair(Document doc, FamilyInstance from, FamilyInstance to) =>
            CheckTunnel(GetLevelIdForDevice(doc, from), GetLevelIdForDevice(doc, to), from, to);

        internal Dictionary<string, object> DescribeSouyeTunnelFailure(Document doc, FamilyInstance from, FamilyInstance to, bool graphBuilt)
        {
            _deviceNodes.TryGetValue(from.Id.ToString(), out var start);
            _deviceNodes.TryGetValue(to.Id.ToString(), out var end);
            long fromLevel = GetLevelIdForDevice(doc, from), toLevel = GetLevelIdForDevice(doc, to);
            var result = DescribeCommonTunnel(_shaftLanes, fromLevel, toLevel, start, end, graphBuilt,
                start == null || end == null ? null : ForwardProof(doc, start, end));
            if (NeedsReachableLanes((string)result["reason"]))
            {
                var gaps = new List<string>();
                result["reachableLanes"] = DescribeReachableLanes(fromLevel, toLevel, start, end, gaps);
                result["laneGaps"] = gaps;
                if ((string)result["reason"] == "both_ports_already_have_continuations")
                    result["laneDivergence"] = DescribeLaneDivergence(fromLevel, toLevel, start, end);
            }
            return result;
        }

        private void BuildSouyeGraphs(Document doc, SouyeControllerWithLoops data, string filterParam,
            Func<Element, bool> routeFilter, bool validateConnections)
        {
            _souyeFollowers.Clear();
            _modeledCableEnds.Clear();
            ResetTunnelDiagnostics();
            _isSouyeGraph = true;
            if (!validateConnections)
            {
                _diagnosticModelSpans = null;
                _diagnosticDocument = null;
            }
            // ============================================================
            // 0. Cache levels and reset internal structures
            // ============================================================

            CacheLevels(doc);
            _graphsByLevel.Clear();
            _deviceNodes.Clear();

            SouyeTopology saved = null;
            bool reusable = routeFilter != null && _souyeTopology.TryGetValue(routeFilter, out saved);
            if (saved != null)
            {
                var topology = saved.Copy();
                foreach (var pair in topology.Graphs) _graphsByLevel.Add(pair.Key, pair.Value);
                foreach (var pair in topology.DeviceNodes) _deviceNodes.Add(pair.Key, pair.Value);
                _tunnelPlan = topology.TunnelPlan;
                _tunnelSpans = topology.TunnelSpans;
                _shaftLanes = topology.ShaftLanes;
                _activeSouyeTopology = saved;
            }
            else if (!BuildSouyeTopology(doc, filterParam, routeFilter)) return;
            else if (reusable)
                _activeSouyeTopology = _souyeTopology[routeFilter] = new SouyeTopology
                {
                    Graphs = _graphsByLevel, DeviceNodes = _deviceNodes, TunnelPlan = _tunnelPlan,
                    TunnelSpans = _tunnelSpans, ShaftLanes = _shaftLanes,
                }.Copy();

            AttachSouyeDevices(doc, data, routeFilter != null, validateConnections);
        }

        private bool BuildSouyeTopology(Document doc, string filterParam, Func<Element, bool> routeFilter)
        {
            var collector = new FilteredElementCollector(doc)
                .OfCategory(BuiltInCategory.OST_MechanicalEquipment)
                .WhereElementIsNotElementType();

            IEnumerable<Element> filteredElements = collector;

            if (routeFilter != null)
                filteredElements = filteredElements.Where(routeFilter);
            else if (!string.IsNullOrEmpty(filterParam))
            {
                filteredElements = collector.Where(el =>
                {
                    string comments = el.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.AsString();
                    return PluginForRevit2022.Core.CommentsKey.Same(comments, filterParam);
                });
            }

            foreach (var el in filteredElements)
            {
                var fi = el as FamilyInstance;

                if (fi != null && fi.Symbol.FamilyName == TRANSITION_FAMILY_NAME)
                    continue;

                if (el.Location is LocationCurve lc)
                {
                    var c = lc.Curve;
                    var p1 = c.GetEndPoint(0);
                    var p2 = c.GetEndPoint(1);

                    long levelId = GetLevelIdFromHost(el);

                    if (!_graphsByLevel.ContainsKey(levelId))
                        _graphsByLevel[levelId] = new Graph();

                    var graph = _graphsByLevel[levelId];

                    double z = _levelsById.ContainsKey(levelId)
                        ? _levelsById[levelId].Elevation
                        : p1.Z;

                    var n1 = graph.AddNode(new XYZ(p1.X, p1.Y, z));
                    var n2 = graph.AddNode(new XYZ(p2.X, p2.Y, z));

                    graph.AddEdge(n1, n2, ReadInstallation(el), PluginForRevit2022.Core.RevitIds.IdOf(el.Id));
                }
            }


            // ============================================================
            // 2. Add transition families
            // ============================================================

            if (routeFilter != null && _graphsByLevel.Count == 0)
            {
                BuildError = "Не найдена геометрия трасс для расчёта КЖ СОУЭ. Проверьте корпус и «Комментарии» трасс.";
                return false;
            }

            // ============================================================
            // 3. Autoconnect and split edges
            // ============================================================

            double radiusFeet = 500.0 / 304.8;

            foreach (var graph in _graphsByLevel.Values)
            {
                AutoConnectMechanicalEquipment(graph, radiusFeet);
                SplitEdgesByNodes(graph);
            }

            AddTunnels(doc, filterParam);

            return true;
        }

        private void AttachSouyeDevices(Document doc, SouyeControllerWithLoops data, bool preferWallSpeakerCenter, bool validateConnections)
        {
            if (data == null || data.Controller == null)
                return;

            var ctrlFi = data.Controller.Element;
            var lpCtrl = ctrlFi.Location as LocationPoint;
            if (lpCtrl == null)
                return;

            long ctrlLevel = GetLevelIdForDevice(doc, ctrlFi as FamilyInstance);

            if (!_graphsByLevel.ContainsKey(ctrlLevel))
                _graphsByLevel[ctrlLevel] = new Graph();

            var graphCtrl = _graphsByLevel[ctrlLevel];

            var controllerNode = AttachDeviceToGraphFixed(
                graphCtrl,
                ctrlFi.Id.ToString(),
                lpCtrl.Point,
                doc,
                ctrlLevel);

            // ============================================================
            // Process Souye loop groups
            // ============================================================

            foreach (var loopGroup in data.LoopGroups)
            {
                if (loopGroup.Devices == null || loopGroup.Devices.Count == 0)
                    continue;

                var attached = new List<(FamilyInstance Device, long Level, Graph.Node Node)>
                {
                    ((FamilyInstance)ctrlFi, ctrlLevel, controllerNode),
                };
                int lastMark = 0;
                bool ordered = true;
                foreach (var deviceInfo in loopGroup.Devices)
                {
                    var device = (FamilyInstance)deviceInfo.Element;
                    ordered &= deviceInfo.ElementMarkParsed > lastMark;
                    lastMark = deviceInfo.ElementMarkParsed;
                    if (!(device.Location is LocationPoint point))
                    {
                        ordered = false;
                        continue;
                    }

                    long level = GetLevelIdForDevice(doc, device);
                    if (!_graphsByLevel.TryGetValue(level, out var graph))
                        _graphsByLevel[level] = graph = new Graph();
                    var node = AttachDeviceToGraphFixed(graph, device.Id.ToString(), point.Point, doc, level,
                        preferWallSpeakerCenter ? PluginForRevit2022.Core.CableWalk.WallSpeakerCenter(device) : null,
                        singleCableAttachment: true);
                    attached.Add((device, level, node));
                }

                if (ordered)
                {
                    for (int i = 1; i + 1 < attached.Count; i++)
                    {
                        if (attached[i - 1].Level == attached[i].Level) continue;
                        var followers = attached.Skip(i + 1).TakeWhile(item => item.Level == attached[i].Level)
                            .Select(item => item.Node).ToList();
                        if (followers.Count > 0) _souyeFollowers[(attached[i - 1].Node, attached[i].Node)] = followers;
                    }
                }

                if (!validateConnections) continue;
                for (int i = 1; i < attached.Count; i++)
                {
                    var from = attached[i - 1];
                    var to = attached[i];
                    if (!CheckTunnel(from.Level, to.Level, from.Device, to.Device)) return;
                }
            }
        }
        /// <summary>
        /// Visualizes a gap between two graph nodes by drawing a red DirectShape line
        /// in the active Revit view.  
        /// The method performs several validation steps before creating the geometry:
        /// <para>
        /// • Ensures the gap length exceeds the minimum threshold (50 mm).  
        /// • Ensures both nodes are endpoints (not intermediate nodes).  
        /// • Ensures the nodes are collinear with the routing geometry.  
        /// </para>
        /// If all conditions are met, a red line is created between the two points
        /// using a temporary DirectShape element.
        /// 
        /// <para><b>RU:</b></para>
        /// Визуализирует разрыв между двумя узлами графа, создавая красную линию
        /// DirectShape в активном виде Revit.  
        /// Метод выполняет несколько проверок перед созданием геометрии:
        /// <para>
        /// • Проверяет, что длина разрыва превышает минимальный порог (50 мм).  
        /// • Проверяет, что оба узла являются конечными точками (endpoints).  
        /// • Проверяет, что точки коллинеарны с трассой.  
        /// </para>
        /// Если все условия выполнены, создаётся красная линия между двумя точками
        /// с помощью временного элемента DirectShape.
        /// </summary>
        /// <param name="doc">
        /// The active Revit document.  
        /// <para>RU: Текущий документ Revit.</para>
        /// </param>
        /// <param name="a">
        /// The first graph node representing one endpoint of the gap.  
        /// <para>RU: Первый узел графа — одна из точек разрыва.</para>
        /// </param>
        /// <param name="b">
        /// The second graph node representing the opposite endpoint of the gap.  
        /// <para>RU: Второй узел графа — противоположная точка разрыва.</para>
        /// </param>
        public void VisualizeGap(Document doc, Graph.Node a, Graph.Node b)
        {
            double minLengthFeet = 50.0 / 304.8;
            double dist = a.Point.DistanceTo(b.Point);

            if (dist < minLengthFeet)
                return;

            if (!IsEndpoint(a) || !IsEndpoint(b))
                return;

            if (!AreCollinear(a, b))
                return;

            using (Transaction t = new Transaction(doc, "Visualize Gap"))
            {
                t.Start();

                Category cat = Category.GetCategory(doc, BuiltInCategory.OST_Lines);

                var ds = DirectShape.CreateElement(doc, cat.Id);

                OverrideGraphicSettings ogs = new OverrideGraphicSettings();
                ogs.SetProjectionLineColor(new Color(255, 0, 0));

                Line gapLine = Line.CreateBound(a.Point, b.Point);

                ds.SetShape(new List<GeometryObject> { gapLine });

                doc.ActiveView.SetElementOverrides(ds.Id, ogs);

                t.Commit();
            }
        }

        /// <summary>
        /// Determines whether the specified graph node is an endpoint,
        /// meaning it has exactly one connected edge.
        /// 
        /// <para><b>RU:</b></para>
        /// Определяет, является ли указанный узел конечной точкой графа,
        /// то есть имеет ли он ровно одно подключённое ребро.
        /// </summary>
        /// <param name="n">
        /// The graph node to evaluate.
        /// <para>RU: Узел графа, который необходимо проверить.</para>
        /// </param>
        /// <returns>
        /// <c>true</c> if the node has exactly one edge; otherwise <c>false</c>.  
        /// <para>RU: <c>true</c>, если у узла ровно одно ребро; иначе <c>false</c>.</para>
        /// </returns>
        private bool IsEndpoint(Graph.Node n)
        {
            return n.Edges.Count == 1;
        }


        /// <summary>
        /// Determines whether two graph nodes are collinear with their adjacent routing
        /// directions.  
        /// 
        /// The method checks the angle between:
        /// <para>
        /// • the vector from node A to node B,  
        /// • the direction of the first edge connected to node A,  
        /// • the direction of the first edge connected to node B.  
        /// </para>
        /// If both angles are less than 10 degrees, the nodes are considered collinear.
        /// 
        /// <para><b>RU:</b></para>
        /// Определяет, являются ли два узла графа коллинеарными относительно направлений
        /// их подключённых рёбер.  
        /// 
        /// Метод вычисляет угол между:
        /// <para>
        /// • вектором от узла A к узлу B,  
        /// • направлением первого ребра, подключённого к узлу A,  
        /// • направлением первого ребра, подключённого к узлу B.  
        /// </para>
        /// Если оба угла меньше 10 градусов, узлы считаются коллинеарными.
        /// </summary>
        /// <param name="a">
        /// The first graph node.  
        /// <para>RU: Первый узел графа.</para>
        /// </param>
        /// <param name="b">
        /// The second graph node.  
        /// <para>RU: Второй узел графа.</para>
        /// </param>
        /// <returns>
        /// <c>true</c> if both nodes lie on the same straight routing line; otherwise <c>false</c>.  
        /// <para>RU: <c>true</c>, если оба узла лежат на одной линии трассы; иначе <c>false</c>.</para>
        /// </returns>
        private bool AreCollinear(Graph.Node a, Graph.Node b)
        {
            XYZ ab = (b.Point - a.Point).Normalize();

            var eA = a.Edges.FirstOrDefault();
            if (eA == null) return false;
            XYZ aDir = ((eA.A == a ? eA.B.Point : eA.A.Point) - a.Point).Normalize();

            var eB = b.Edges.FirstOrDefault();
            if (eB == null) return false;
            XYZ bDir = ((eB.A == b ? eB.B.Point : eB.A.Point) - b.Point).Normalize();

            double angleA = ab.AngleTo(aDir);
            double angleB = ab.AngleTo(bDir);

            return angleA < (10 * Math.PI / 180.0) && angleB < (10 * Math.PI / 180.0);
        }

        // ============================================================
        // Привязка устройства
        // ============================================================
        /// <summary>
        /// Attaches a device to the routing graph by creating a graph node at the device
        /// location and connecting it to the nearest routing segment.
        /// 
        /// The method performs several steps:
        /// <para>
        /// 1) Ensures the device is not already registered in <c>_deviceNodes</c>.  
        /// 2) Creates a new graph node at the device's XY position with Z taken from the level elevation.  
        /// 3) Searches all graph edges and finds the closest projection point on any segment.  
        /// 4) If the device lies directly on a segment (within tolerance), it connects to the nearest node.  
        /// 5) Otherwise, inserts a projection node into the segment and connects the device to it.  
        /// 6) Additionally connects the device to all nearby nodes within a radius (700 mm).  
        /// </para>
        /// 
        /// <para><b>RU:</b></para>
        /// Привязывает устройство к графу трасс, создавая узел графа в точке устройства
        /// и соединяя его с ближайшим сегментом трассы.
        /// 
        /// Метод выполняет несколько этапов:
        /// <para>
        /// 1) Проверяет, не было ли устройство уже добавлено в <c>_deviceNodes</c>.  
        /// 2) Создаёт новый узел графа в координатах устройства, используя Z уровня.  
        /// 3) Ищет ближайшую проекцию точки устройства на любое ребро графа.  
        /// 4) Если устройство лежит на ребре (в пределах допуска), соединяет его с ближайшим узлом.  
        /// 5) Иначе вставляет промежуточный узел в точке проекции и соединяет устройство через него.  
        /// 6) Дополнительно соединяет устройство со всеми узлами в радиусе 700 мм.  
        /// </para>
        /// </summary>
        /// <param name="graph">
        /// The graph representing the routing network on the current level.
        /// <para>RU: Граф трасс текущего уровня.</para>
        /// </param>
        /// <param name="key">
        /// Unique identifier for the device (typically <c>ElementId.ToString()</c>).
        /// <para>RU: Уникальный ключ устройства (обычно <c>ElementId.ToString()</c>).</para>
        /// </param>
        /// <param name="devicePoint">
        /// The original XYZ insertion point of the device.
        /// <para>RU: Исходная точка вставки устройства.</para>
        /// </param>
        /// <param name="doc">
        /// The active Revit document.
        /// <para>RU: Текущий документ Revit.</para>
        /// </param>
        /// <param name="levelId">
        /// The level ID to which the device belongs.
        /// <para>RU: Идентификатор уровня, к которому относится устройство.</para>
        /// </param>
        /// <returns>
        /// The created or previously registered <see cref="Graph.Node"/> representing the device.
        /// <para>RU: Созданный или ранее зарегистрированный узел графа, соответствующий устройству.</para>
        /// </returns>
        public Graph.Node AttachDeviceToGraphFixed(Graph graph, string key, XYZ devicePoint, Document doc, long levelId, XYZ preferredPoint = null) =>
            AttachDeviceToGraphFixed(graph, key, devicePoint, doc, levelId, preferredPoint, singleCableAttachment: false);

        private Graph.Node AttachDeviceToGraphFixed(Graph graph, string key, XYZ devicePoint, Document doc, long levelId,
            XYZ preferredPoint, bool singleCableAttachment)
        {
            if (_deviceNodes.TryGetValue(key, out var existingNode)) return existingNode;
            double z = _levelsById.TryGetValue(levelId, out var level) ? level.Elevation : devicePoint.Z;
            var deviceNode = graph.AddNode(new XYZ(devicePoint.X, devicePoint.Y, z));
            _deviceNodes[key] = deviceNode;

            double tolerance = doc.Application.ShortCurveTolerance;
            XYZ preferred = preferredPoint == null ? null : new XYZ(preferredPoint.X, preferredPoint.Y, z);
            Graph.Edge best = null;
            XYZ projection = null;
            double bestDistance = double.PositiveInfinity;
            double bestRank = double.PositiveInfinity;
            int bestPriority = int.MaxValue;

            XYZ Project(XYZ point, Graph.Edge edge)
            {
                XYZ direction = edge.B.Point - edge.A.Point;
                double lengthSquared = direction.DotProduct(direction);
                if (lengthSquared <= 1e-12) return edge.A.Point;
                double t = (point - edge.A.Point).DotProduct(direction) / lengthSquared;
                return edge.A.Point + Math.Max(0, Math.Min(1, t)) * direction;
            }

            foreach (Graph.Edge edge in graph.Edges)
            {
                bool cable = edge.RouteElementId != 0;
                if ((singleCableAttachment && !cable) || edge.A.IsShaftNode || edge.B.IsShaftNode ||
                    Math.Abs(edge.A.Point.Z - edge.B.Point.Z) > 1e-6 || edge.A.Point.DistanceTo(edge.B.Point) <= tolerance)
                    continue;

                // Для СОУЭ последующие привязки ранжируются по исходной трассе, а не по отрезкам после предыдущих привязок.
                var source = singleCableAttachment ? edge.AttachmentSource ?? edge : edge;
                XYZ candidate = Project(deviceNode.Point, source);
                if (source != edge && candidate.DistanceTo(Project(candidate, edge)) > 1e-6) continue;
                double distance = candidate.DistanceTo(deviceNode.Point);
                int priority = 0;
                double rank = distance;
                if (preferred != null)
                {
                    priority = !cable || distance > 600.0 / 304.8 ? 2 : distance > 300.0 / 304.8 ? 1 : 0;
                    if (priority == 1) rank = Project(preferred, source).DistanceTo(preferred);
                }
                if (priority > bestPriority) continue;
                if (priority == bestPriority)
                {
                    if (!singleCableAttachment && rank >= bestRank) continue;
                    if (singleCableAttachment && (rank > bestRank + 1e-9 ||
                        (Math.Abs(rank - bestRank) <= 1e-9 && source.Sequence >= (best.AttachmentSource ?? best).Sequence))) continue;
                }
                best = edge;
                projection = candidate;
                bestDistance = distance;
                bestRank = rank;
                bestPriority = priority;
            }

            if (best != null)
            {
                deviceNode.CableAttachDistance = bestDistance;
                if (best.RouteElementId != 0)
                {
                    Graph.Node attachment = graph.SplitEdge(best, projection, tolerance);
                    deviceNode.PrimaryCableAttachment = graph.AddEdge(deviceNode, attachment);
                    deviceNode.AttachedRouteId = best.RouteElementId;
                }
                else if (bestDistance < tolerance)
                {
                    graph.AddEdge(deviceNode, best.A);
                }
                else
                {
                    var attachment = graph.AddNode(projection);
                    graph.AddEdge(deviceNode, attachment);
                    graph.AddEdge(attachment, best.A, best.Installation);
                    graph.AddEdge(attachment, best.B, best.Installation);
                }
            }

            // У оповещателя есть один подвод. Автосшивка с соседними трассами через его узел искажает маршрут.
            if (singleCableAttachment) return deviceNode;

            double radius = 700.0 / 304.8;
            foreach (var node in graph.Nodes)
            {
                if (node == deviceNode || node.IsShaftNode || node.IsCommonTunnelProjection || node.Point.DistanceTo(deviceNode.Point) >= radius) continue;
                if (!deviceNode.Edges.Any(edge => edge.A == node || edge.B == node))
                    graph.AddEdge(deviceNode, node);
            }
            return deviceNode;
        }

        // ============================================================
        // ВИЗУАЛИЗАЦИЯ
        // ============================================================
        /// <summary>
        /// Visualizes the entire routing graph in the active Revit view by drawing:
        /// <para>
        /// • a DirectShape line for every graph edge,  
        /// • a cross-shaped marker for every graph node.  
        /// </para>
        /// 
        /// The method performs several safety checks:
        /// <para>
        /// • validates all XYZ points to avoid invalid geometry,  
        /// • skips degenerate edges shorter than the document tolerance,  
        /// • wraps each DirectShape creation in a try/catch to prevent transaction failure.  
        /// </para>
        /// 
        /// <para><b>RU:</b></para>
        /// Визуализирует весь граф трасс в активном виде Revit, создавая:
        /// <para>
        /// • линию DirectShape для каждого ребра графа,  
        /// • крест‑маркер для каждого узла графа.  
        /// </para>
        /// 
        /// Метод выполняет несколько проверок:
        /// <para>
        /// • проверяет корректность всех XYZ‑точек,  
        /// • пропускает вырожденные рёбра короче допуска документа,  
        /// • оборачивает создание DirectShape в try/catch, чтобы избежать ошибок транзакции.  
        /// </para>
        /// </summary>
        /// <param name="doc">
        /// The active Revit document.  
        /// <para>RU: Текущий документ Revit.</para>
        /// </param>
        /// <param name="graph">
        /// The routing graph to visualize.  
        /// <para>RU: Граф трасс, который требуется визуализировать.</para>
        /// </param>
        public void VisualizeGraph(Document doc, Graph graph)
        {
            using (Transaction t = new Transaction(doc, "Visualize Graph"))
            {
                t.Start();

                Category cat = Category.GetCategory(doc, BuiltInCategory.OST_Lines);

                double arm = 100.0 / 304.8;
                double tol = doc.Application.ShortCurveTolerance;

                bool ValidPoint(XYZ p)
                {
                    if (p == null) return false;
                    if (double.IsNaN(p.X) || double.IsNaN(p.Y) || double.IsNaN(p.Z)) return false;
                    if (double.IsInfinity(p.X) || double.IsInfinity(p.Y) || double.IsInfinity(p.Z)) return false;
                    return true;
                }

                foreach (var node in graph.Nodes)
                {
                    foreach (var edge in node.Edges)
                    {
                        XYZ p1 = edge.A.Point;
                        XYZ p2 = edge.B.Point;

                        if (!ValidPoint(p1) || !ValidPoint(p2))
                            continue;

                        if (p1.DistanceTo(p2) < tol)
                            continue;

                        try
                        {
                            var dsEdge = DirectShape.CreateElement(doc, cat.Id);
                            var line = Line.CreateBound(p1, p2);
                            dsEdge.SetShape(new List<GeometryObject> { line });
                        }
                        catch
                        {
                        }
                    }
                }

                foreach (var node in graph.Nodes)
                {
                    XYZ c = node.Point;

                    if (!ValidPoint(c))
                        continue;

                    XYZ h1 = new XYZ(c.X - arm, c.Y, c.Z);
                    XYZ h2 = new XYZ(c.X + arm, c.Y, c.Z);

                    XYZ v1 = new XYZ(c.X, c.Y - arm, c.Z);
                    XYZ v2 = new XYZ(c.X, c.Y + arm, c.Z);

                    try
                    {
                        var dsNode = DirectShape.CreateElement(doc, cat.Id);
                        dsNode.SetShape(new List<GeometryObject>
                        {
                            Line.CreateBound(h1, h2),
                            Line.CreateBound(v1, v2)
                        });
                    }
                    catch
                    {
                    }
                }

                t.Commit();
            }
        }
                /// <summary>
                /// Iteratively splits graph edges at intermediate nodes that lie exactly on
                /// the geometric segment between two edge endpoints.
                /// 
                /// The method performs repeated passes until no more edges can be split:
                /// <para>
                /// • For each edge, checks every node in the graph.  
                /// • Projects the node onto the edge segment.  
                /// • If the projection lies on the segment (within tolerance) and is not
                ///   coincident with either endpoint, the edge is removed and replaced with
                ///   two new edges passing through the node.  
                /// </para>
                /// This ensures that all routing intersections and device attachments
                /// correctly subdivide the graph topology.
                /// 
                /// <para><b>RU:</b></para>
                /// Итеративно разрезает рёбра графа в тех местах, где промежуточные узлы
                /// лежат точно на геометрическом отрезке между двумя концами ребра.
                /// 
                /// Метод выполняет несколько проходов, пока разрезания возможны:
                /// <para>
                /// • Для каждого ребра проверяет каждый узел графа.  
                /// • Проецирует узел на отрезок ребра.  
                /// • Если проекция лежит на отрезке (в пределах допуска) и не совпадает
                ///   с концами ребра, исходное ребро удаляется и заменяется двумя новыми,
                ///   проходящими через этот узел.  
                /// </para>
                /// Это гарантирует корректную топологию графа, когда устройства или
                /// пересечения трасс должны разрезать существующие сегменты.
                /// </summary>
                /// <param name="graph">
                /// The routing graph whose edges should be split.
                /// <para>RU: Граф трасс, рёбра которого необходимо разрезать.</para>
                /// </param>
                /// <param name="tol">
                /// Numerical tolerance for projection comparison.
                /// <para>RU: Числовой допуск для сравнения проекций.</para>
                /// </param>
                //ПОЯСНЯЮЩИЙ РИСУНОК
                // B(3, 5)
               //    /
               //   /          ← ребро AB
              //   /
              // A(1, 2)

             // Bbox:
//┌─────────────┐  maxY = 5 + tol
//│             │
//│      B      │
//│     /       │
//│    /        │
//│   A         │
//│             │
//└─────────────┘  minY = 2 - tol
//minX = 1 - tol   maxX=3+tol
                public void SplitEdgesByNodes(Graph graph, double tol = 1e-6)
                {
                    // Защита на случай пустого графа
                    if (graph == null) return;

                    // Локальная функция: проверяет существование ребра между двумя узлами
                    bool EdgeExists(Graph.Node a, Graph.Node b)
                    {
                        return a.Edges.Any(e => e.A == b || e.B == b);
                    }

                    int maxIterations = 50; // защитный предел
                    int iter = 0;
                    bool changed;

                    do
                    {
                        changed = false;
                        iter++;
                        // Берём снепшот рёбер на входе итерации
                        var edgesSnapshot = graph.Edges.ToList();

                        // Кешируем список узлов для быстрого перебора и обновляем при каждой итерации
                        var allNodes = graph.Nodes.ToList();

                        foreach (var edge in edgesSnapshot)
                        {
                            // Снова убедимся, что ребро все ещё в графе (могло быть удалено в предыдущих итерациях)
                            if (!graph.Edges.Contains(edge))
                                continue;

                            XYZ A = edge.A.Point;
                            XYZ B = edge.B.Point;

                            // Быстрая проверка вырожденного ребра
                            if (A.IsAlmostEqualTo(B) || A.DistanceTo(B) < tol)
                                continue;

                    // bounding box по XY с запасом tol — фильтр кандидатов
                    // Берём минимальную и максимальную координату из двух точек — это и есть границы прямоугольника.
                    // tol добавляется как зазор, чтобы не потерять точки, которые лежат ровно на границе из-за погрешности float.
                    // Пример с числами: A(1, 2), B(3, 5), tol = 0.001
                    //  minX = Min(1, 3) - 0.001 = 0.999
                    //  maxX = Max(1, 3) + 0.001 = 3.001
                    //  minY = Min(2, 5) - 0.001 = 1.999
                    //  maxY = Max(2, 5) + 0.001 = 5.001
                            double minX = Math.Min(A.X, B.X) - tol;
                            double maxX = Math.Max(A.X, B.X) + tol;
                            double minY = Math.Min(A.Y, B.Y) - tol;
                            double maxY = Math.Max(A.Y, B.Y) + tol;

                            var candidates = new List<(double t, Graph.Node node)>();

                            // Предварительный отбор узлов по bbox и исключение концов ребра
                            foreach (var node in allNodes)
                            {
                                if (node == edge.A || node == edge.B) continue;

                                var p = node.Point;
                        // Это 4 простых сравнения чисел.Если узел за пределами прямоугольника — он точно не лежит на отрезке,
                        // дальше не считаем ничего.
                                if (p.X < minX || p.X > maxX || p.Y < minY || p.Y > maxY) continue;

                                // Проекция и параметр t (без вызова отдельной функции — экономим вызовы)
                                XYZ ab = B - A; // стрелка от A к B (направление и длина ребра)
                                XYZ ap = p - A;  // стрелка от A к узлу P
    //                    A •────────────────────• B
                           //\
                           // \  (ap)
                           //  \
                           //   • P

                        
                           //  abLen2 — это длина отрезка в квадрате
                                double abLen2 = ab.DotProduct(ab);
                                if (abLen2 < 1e-9) continue;

                        // DotProduct вектора самого на себя даёт квадрат его длины
                        // (теорема Пифагора без квадратного корня — корень считать дольше).
                        // Если длина почти нулевая — отрезок вырожденный (A и B совпадают), такое пропускаем.
                        // t — это "сколько процентов пути от A до B"
                        // Это самое важное число. t показывает, куда проецируется точка P, если идти по линии от A к B:
  //                      t = -0.3      t = 0(A)    t = 0.5    t = 1(B)    t = 1.5
                           // ✗           •──────────•──────────•          ✗
                    //        вне                  внутри                 вне
                                double t = ap.DotProduct(ab) / abLen2;
                                if (t <= 0.0 + 1e-12 || t >= 1.0 - 1e-12) continue; // строго внутри
                           // Если t меньше 0 или больше 1 — проекция падает за пределы отрезка,
                           // узел точно не лежит на ребре. Сразу continue, не считаем ничего дальше — это и есть экономия.
                           // Зная t, легко найти точку: "встань в A и пройди t процентов пути в направлении B"
                           // То есть каждая координата ab вектора домножается на t отдельно.
                           // t * ab = (t * ab.X, t * ab.Y, t * ab.Z)
                                XYZ proj = A + t * ab;
                                if (proj.DistanceTo(p) < tol)
                                    candidates.Add((t, node));
                            }

                            if (candidates.Count == 0)
                                continue;

                            // Сортируем по параметру t вдоль ребра и удаляем возможные дубликаты (один узел — один раз)
                            var ordered = candidates
                                .OrderBy(x => x.t)
                                .Select(x => x.node)
                                .Distinct()
                                .ToList();

                            // Если ни одного валидного внутреннего узла — пропускаем
                            if (ordered.Count == 0)
                                continue;

                            // Удаляем исходное ребро и заменяем его цепочкой рёбер:
                            // A -> n1 -> n2 -> ... -> B
                            graph.RemoveEdge(edge);

                            var prev = edge.A;
                            foreach (var n in ordered)
                            {
                                if (!EdgeExists(prev, n))
                                    graph.AddEdge(prev, n, edge.Installation, edge.RouteElementId);
                                prev = n;
                            }

                            if (!EdgeExists(prev, edge.B))
                                graph.AddEdge(prev, edge.B, edge.Installation, edge.RouteElementId);

                            changed = true;
                        }

                        // Если итераций слишком много — прерываем чтобы избежать зависания
                        if (iter >= maxIterations)
                            break;

                    } while (changed);
                }

        /// <summary>
        /// Computes the shortest routing distance between two Revit devices using the
        /// pre‑built level‑based routing graphs.  
        /// The method resolves the graph nodes corresponding to the start and end devices,
        /// determines the correct level graph, and invokes Dijkstra‑based pathfinding.
        /// 
        /// <para><b>RU:</b></para>
        /// Вычисляет кратчайшее расстояние маршрута между двумя устройствами Revit,
        /// используя заранее построенные графы трасс по уровням.  
        /// Метод определяет узлы графа, соответствующие стартовому и конечному устройству,
        /// выбирает правильный граф уровня и запускает поиск пути (алгоритм Дейкстры).
        /// </summary>
        /// 
        /// <param name="start">
        /// The starting Revit element.
        /// <para><b>RU:</b> Стартовый элемент Revit.</para>
        /// </param>
        /// 
        /// <param name="end">
        /// The target Revit element.
        /// <para><b>RU:</b> Конечный элемент Revit.</para>
        /// </param>
        /// 
        /// <param name="ExpanderId">
        /// Optional override key for the start node (used when routing begins from an expander).
        /// <para><b>RU:</b> Необязательный ключ стартового узла (используется при расчёте от расширителя).</para>
        /// </param>
        /// 
        /// <returns>
        /// The shortest route length, or <c>double.PositiveInfinity</c> if the route cannot be found.
        /// <para><b>RU:</b> Длина кратчайшего маршрута или <c>double.PositiveInfinity</c>, если маршрут не найден.</para>
        /// </returns>

        /// <summary>
        /// Последний расчёт прошёл через «мост» — прямую вставку между несвязанными частями графа трасс.
        /// Такая длина не по трассе: журнал помечает её как длину по прямой (жёлтым).
        /// </summary>
        public CableInstallationLengths LastRouteInstallation { get; private set; }
        public List<RouteTraceSegment> LastRouteTrace { get; private set; }

        private static CableInstallation ReadInstallation(Element route)
        {
            var parameter = RevitText.FindParameter(route, "УГО Вид Засечки");
            if (parameter == null || !parameter.HasValue) return CableInstallation.Concealed;
            string name = parameter.StorageType == StorageType.ElementId
                ? route.Document.GetElement(parameter.AsElementId())?.Name
                : parameter.AsString();
            return CableInstallationLengths.FromTypeName(name);
        }


        public bool LastRouteBridged { get; private set; }

        /// <summary>Предельное расстояние в плане от устройства до трассы, футы (300 мм). Дальше длина считается приблизительной.</summary>
        public double DeviceAttachmentLimit { get; set; } = 300.0 / 304.8;

        /// <summary>Последний путь начинается или заканчивается у устройства, удалённого от трассы дальше предела: длина не по трассе.</summary>
        public bool LastRouteFarFromTrace { get; private set; }

        /// <summary>
        /// Граф не построен до конца (ошибка структуры уровней, переходов или трасс) — окно уже показано.
        /// Журнал по такому графу не строится: длины пошли бы по прямой без предупреждения.
        /// </summary>
        public string BuildError { get; private set; }
        internal string TunnelError { get; private set; }

        public double ComputeShortestRouteBetweenDevices(Element start, Element end, string ExpanderId = "")
        {
            LastRouteBridged = false;
            LastRouteFarFromTrace = false;
            LastRouteFailure = null;
            LastRouteInstallation = null;
            LastRouteTrace = null;
            try
            {
                // Проверяем, что стартовый элемент не null.
                // EN: Validate that start element is not null.
                if (start == null)
                    throw new ArgumentNullException(nameof(start), "Параметр start не может быть null");

                // Проверяем, что конечный элемент не null.
                // EN: Validate that end element is not null.
                if (end == null)
                    throw new ArgumentNullException(nameof(end), "Параметр end не может быть null");

                if (_isSouyeGraph && ContinueOnTunnelFailure && string.IsNullOrEmpty(ExpanderId))
                {
                    if (_tunnelFailures.TryGetValue((RevitIds.IdOf(start.Id), RevitIds.IdOf(end.Id)), out var knownFailure))
                    {
                        LastRouteFailure = knownFailure;
                        return double.PositiveInfinity;
                    }

                    if (!_deviceNodes.ContainsKey(start.Id.ToString()) || !_deviceNodes.ContainsKey(end.Id.ToString()))
                    {
                        long fromLevel = GetLevelIdForDevice(start.Document, start as FamilyInstance);
                        long toLevel = GetLevelIdForDevice(end.Document, end as FamilyInstance);
                        if (fromLevel != toLevel)
                        {
                            LastRouteFailure = RecordTunnelFailure(fromLevel, toLevel, start, end);
                            return double.PositiveInfinity;
                        }
                    }
                }

                // Узлы графа для старта и финиша.
                // EN: Graph nodes for start and end.
                Graph.Node startNode;
                Graph.Node endNode;

                // Ключ стартового узла (ID устройства или ExpanderId).
                // EN: Key used to locate the start node.
                string startKey = string.Empty;

                try
                {
                    // Если указан ExpanderId — используем его вместо ID устройства.
                    // EN: If ExpanderId is provided, use it as the start key.
                    if (!string.IsNullOrEmpty(ExpanderId))
                    {
                        startKey = ExpanderId;

                        // Пытаемся найти узел расширителя.
                        // EN: Try to retrieve expander node.
                        if (!_deviceNodes.TryGetValue(startKey, out startNode))
                        {
                            // Формируем диагностическое сообщение.
                            // EN: Build diagnostic message.
                            string message = $"❌ Ошибка: Узел расширителя не найден!\n\n" +
                                $"Ключ расширителя: '{startKey}'\n\n" +
                                $"Доступные ключи в словаре _deviceNodes ({_deviceNodes.Count} шт.):\n";

                            // Выводим первые 20 ключей для отладки.
                            // EN: Show first 20 keys for debugging.
                            foreach (var key in _deviceNodes.Keys.Take(20))
                                message += $"  • {key}\n";

                            // Показываем окно Revit.
                            // EN: Show diagnostic dialog.
                            TaskDialog.Show("Этап 1: Поиск стартового узла", message);

                            // Возвращаем бесконечность — маршрут невозможен.
                            // EN: Return infinity — cannot compute route.
                            return double.PositiveInfinity;
                        }
                    }
                    else
                    {
                        // Если ExpanderId не указан — используем ID стартового элемента.
                        // EN: Use start element ID as key.
                        startKey = start.Id.ToString();

                        // Пытаемся найти узел устройства.
                        // EN: Try to retrieve start device node.
                        if (!_deviceNodes.TryGetValue(startKey, out startNode))
                        {
                            // Формируем сообщение об ошибке.
                            // EN: Build error message.
                            string message = $"❌ Ошибка: Стартовый узел не найден!\n\n" +
                                $"Ключ устройства (ID): '{startKey}'\n" +
                                $"Название элемента: '{start.Name}'\n" +
                                $"Тип элемента: {start.GetType().Name}\n\n" +
                                $"Доступные ключи в словаре _deviceNodes ({_deviceNodes.Count} шт.):\n";

                            foreach (var key in _deviceNodes.Keys.Take(20))
                                message += $"  • {key}\n";

                            // Если словарь пуст — графы не построены.
                            // EN: If dictionary is empty — graphs were not built.
                            if (_deviceNodes.Count == 0)
                                message += "\n⚠️  Словарь пуст! BuildGraphsByLevel() не был вызван.";

                            TaskDialog.Show("Этап 1: Поиск стартового узла", message);
                            return double.PositiveInfinity;
                        }
                    }
                }
                catch (Exception ex)
                {
                    // Ловим исключения при поиске стартового узла.
                    // EN: Catch exceptions during start node lookup.
                    TaskDialog.Show("ОШИБКА на Этапе 1",
                        $"Исключение при поиске стартового узла:\n{ex.GetType().Name}: {ex.Message}");
                    return double.PositiveInfinity;
                }

                // Ключ конечного узла — всегда ID элемента.
                // EN: End node key is always element ID.
                string endKey = end.Id.ToString();

                try
                {
                    // Пытаемся найти конечный узел.
                    // EN: Try to retrieve end node.
                    if (!_deviceNodes.TryGetValue(endKey, out endNode))
                    {
                        string message = $"❌ Ошибка: Конечный узел не найден!\n\n" +
                            $"Ключ устройства (ID): '{endKey}'\n" +
                            $"Название элемента: '{end.Name}'\n" +
                            $"Тип элемента: {end.GetType().Name}\n\n" +
                            $"Доступные ключи в словаре _deviceNodes ({_deviceNodes.Count} шт.):\n";

                        foreach (var key in _deviceNodes.Keys.Take(20))
                            message += $"  • {key}\n";

                        TaskDialog.Show("Этап 2: Поиск конечного узла", message);
                        return double.PositiveInfinity;
                    }
                }
                catch (Exception ex)
                {
                    // Ловим исключения при поиске конечного узла.
                    // EN: Catch exceptions during end node lookup.
                    TaskDialog.Show("ОШИБКА на Этапе 2",
                        $"Исключение при поиске конечного узла:\n{ex.GetType().Name}: {ex.Message}");
                    return double.PositiveInfinity;
                }

                long levelId = -1;

                try
                {
                    // Определяем уровень стартового устройства.
                    // EN: Determine level ID for start device.
                    levelId = GetLevelIdForDevice(start.Document, start as FamilyInstance);

                    // Пытаемся получить граф уровня.
                    // EN: Try to retrieve level graph.
                    if (!_graphsByLevel.TryGetValue(levelId, out var graph))
                    {
                        string message = $"❌ Ошибка: Граф уровня не найден!\n\n" +
                            $"ID уровня: {levelId}\n" +
                            $"Стартовый элемент: {start.Name}\n\n" +
                            $"Доступные уровни в словаре _graphsByLevel ({_graphsByLevel.Count} шт.):\n";

                        foreach (var lvlId in _graphsByLevel.Keys)
                            message += $"  • {lvlId}\n";

                        if (_graphsByLevel.Count == 0)
                            message += "\n⚠️  Граф пуст! BuildGraphsByLevel() не был вызван.";

                        TaskDialog.Show("Этап 3: Поиск графа уровня", message);
                        return double.PositiveInfinity;
                    }

                    // Запускаем поиск кратчайшего пути.
                    // EN: Run Dijkstra shortest path.
                    double result = graph.FindShortestPath(startNode, endNode);
                    if (double.IsPositiveInfinity(result))
                    {
                        long endLevel = GetLevelIdForDevice(end.Document, end as FamilyInstance);
                        if (levelId != endLevel)
                        {
                            var tunnel = FindCommonTunnel(_shaftLanes, levelId, endLevel, Reachable(startNode, floorOnly: true), Reachable(endNode, floorOnly: true),
                                forwardProof: ForwardProof(start.Document, startNode, endNode));
                            if (tunnel != null) result = MeasureCommonTunnel(graph, startNode, endNode, tunnel);
                        }
                    }


                    // Если путь не найден — диагностируем и пытаемся исправить
                    // EN: If no route found — diagnose and attempt to fix.
                    // -----------------------------------------------------------------------------
                    // ROUTE FAILURE HANDLING LOGIC
                    // EN:
                    // At this point the shortest‑path search (Dijkstra) has completed.  
                    // If the result is PositiveInfinity, it means the algorithm exhausted all 
                    // reachable nodes starting from 'startNode' but never reached 'endNode'.  
                    // This indicates that the graph is NOT fully connected between these two nodes.  
                    //
                    // Typical reasons:
                    //   • The route graph is split into multiple disconnected components.
                    //   • There is a geometric break in the cable tray / conduit network.
                    //   • The device or expander is not attached to the route geometry.
                    //   • The device and expander belong to different level‑graphs.
                    //
                    // The new connectivity‑recovery logic works as follows:
                    //   1. We call FindBreakNode(start, end) to determine the last reachable node 
                    //      in the start‑component — the point where connectivity “breaks”.
                    //   2. If FindBreakNode returns null, it means end IS reachable, but Dijkstra 
                    //      still failed — this is an internal inconsistency (paradox).
                    //   3. If a break node exists, we find the best candidate on the end‑side 
                    //      using FindNearestToBreakOnEndSide(breakNode, end).
                    //   4. We create a “bridge” edge between the two components using ConnectComponents.
                    //   5. After restoring connectivity, we run Dijkstra again.
                    //
                    // RU:
                    // На этом этапе алгоритм поиска кратчайшего пути (Дейкстра) завершил работу.  
                    // Если результат равен PositiveInfinity, это означает, что алгоритм обошёл все 
                    // достижимые узлы, начиная от 'startNode', но так и не достиг 'endNode'.  
                    // Это признак того, что граф НЕ является связным между этими двумя узлами.
                    //
                    // Типичные причины:
                    //   • Граф маршрутов разбит на несколько несвязных компонент.
                    //   • В трассе (лотках/трубах) есть геометрический разрыв.
                    //   • Устройство или расширитель не привязаны к трассе.
                    //   • Устройство и расширитель находятся на разных уровнях.
                    //
                    // Новая логика восстановления связности работает так:
                    //   1. FindBreakNode(start, end) определяет последний достижимый узел — место,
                    //      где “обрывается” связность.
                    //   2. Если FindBreakNode вернул null, значит end достижим, но Дейкстра всё равно 
                    //      не нашла путь — это внутренняя ошибка (парадокс).
                    //   3. Если разрыв найден, FindNearestToBreakOnEndSide ищет лучший узел на стороне end.
                    //   4. ConnectComponents создаёт “мост” между компонентами графа.
                    //   5. После восстановления связности поиск пути выполняется повторно.
                    //
                    // Далее выполняется проверка:
                    // -----------------------------------------------------------------------------

                    if (double.IsPositiveInfinity(result))
                    {
                        long endLevel = GetLevelIdForDevice(end.Document, end as FamilyInstance);
                        if (Math.Abs(startNode.Point.Z - endNode.Point.Z) > 1e-6 ||
                            (_isSouyeGraph && ContinueOnTunnelFailure && levelId != endLevel))
                        {
                            if (_isSouyeGraph)
                            {
                                LastRouteFailure = RecordTunnelFailure(levelId, endLevel, start, end, startNode, endNode);
                                if (!ContinueOnTunnelFailure) BuildError = TunnelError = LastRouteFailure.Message;
                            }
                            else
                                BuildError = TunnelError = $"Нет подтверждённого межэтажного хода между устройствами ID {startKey} и {endKey}. {_tunnelPlan?.Details}";
                            return result;
                        }

                        // 1. Ищем узел, на котором оборвалась связность
                        var breakNode = graph.FindBreakNode(startNode, endNode, out var visitedStartSide);

                        // Если breakNode == null → граф связный, но Дейкстра не нашла путь (парадокс)
                        if (breakNode == null)
                        {
                            string message =
                                $"⚠️  ПАРАДОКС: Граф связный, но путь не найден!\n\n" +
                                $"От: {start.Name} (ID: {startKey})\n" +
                                $"До: {end.Name} (ID: {endKey})\n" +
                                $"Уровень: {levelId}\n\n" +
                                $"Узлов в графе: {graph.Nodes.Count()}\n" +
                                $"Рёбер в графе: {graph.Edges.Count()}\n\n" +
                                $"Это внутренняя ошибка алгоритма поиска пути.\n" +
                                $"Пожалуйста, проверьте корректность построения графа.";

                            TaskDialog.Show("Этап 4: Внутренняя ошибка", message);
                            return result;
                        }

                        // 2. Ищем лучший узел на стороне end
                        var endSideNode = graph.FindNearestToBreakOnEndSide(breakNode, endNode);

                        if (endSideNode == null || Math.Abs(breakNode.Point.Z - endSideNode.Point.Z) > 1e-6)
                        {
                            string message =
                                $"⚠️  Маршрут не найден!\n\n" +
                                $"От: {start.Name} (ID: {startKey})\n" +
                                $"До: {end.Name} (ID: {endKey})\n" +
                                $"Уровень: {levelId}\n\n" +
                                $"Разрыв найден на узле: {breakNode.Point}\n" +
                                $"Но не удалось определить узел на стороне end.\n\n" +
                                $"Требуется ручная проверка трасс.";

                            TaskDialog.Show("Этап 4: Ошибка маршрута", message);
                            return result;
                        }

                        // 3. Создаём мост между компонентами
                        var bridge = graph.ConnectComponents(breakNode, endSideNode);

                        // 4. Повторяем поиск пути после восстановления связности.
                        // Мост нужен только этому участку: он убирается, чтобы не менять длины следующих участков,
                        // а длина помечается как не по трассе.
                        result = graph.FindShortestPath(startNode, endNode);
                        graph.RemoveEdge(bridge);
                        LastRouteBridged = !double.IsPositiveInfinity(result);

                        if (double.IsPositiveInfinity(result))
                        {
                            string message =
                                $"⛔ КРИТИЧЕСКАЯ ОШИБКА: Маршрут не найден даже после восстановления связности!\n\n" +
                                $"От: {start.Name} (ID: {startKey})\n" +
                                $"До: {end.Name} (ID: {endKey})\n" +
                                $"Уровень: {levelId}\n\n" +
                                $"Созданный мост:\n" +
                                $"  {breakNode.Point} ↔ {endSideNode.Point}\n\n" +
                                $"Узлов в графе: {graph.Nodes.Count()}\n" +
                                $"Рёбер в графе: {graph.Edges.Count()}\n\n" +
                                $"Статус: Путь недостижим даже после восстановления.\n" +
                                $"Требуется ручная проверка геометрии трасс.";

                            TaskDialog.Show("Этап 4: Критическая ошибка маршрута", message);
                        }
                        else
                        {
                            // Успех — путь найден после восстановления
                            // Можно вывести лог или просто продолжить выполнение
                        }
                    }
                    // Возвращаем результат.
                    // EN: Return computed distance.
                    LastRouteInstallation = graph.LastPathInstallation;
                    LastRouteTrace = graph.LastPathTrace;
                    LastRouteFarFromTrace = !double.IsPositiveInfinity(result) &&
                        (startNode.CableAttachDistance > DeviceAttachmentLimit || endNode.CableAttachDistance > DeviceAttachmentLimit);
                    return result;
                }
                catch (Exception ex)
                {
                    // Ловим исключения при работе с графом.
                    // EN: Catch exceptions during graph operations.
                    TaskDialog.Show("ОШИБКА на Этапе 3-4",
                        $"Исключение при работе с графом:\n" +
                        $"{ex.GetType().Name}: {ex.Message}\n\n" +
                        $"LevelId: {levelId}");
                    return double.PositiveInfinity;
                }
            }
            catch (Exception ex)
            {
                // Ловим любыеunexpected исключения.
                // EN: Catch any unexpected exceptions.
                TaskDialog.Show("НЕОЖИДАННАЯ ОШИБКА",
                    $"Необработанное исключение:\n{ex.GetType().FullName}\n{ex.Message}\n\n{ex.StackTrace}");
                return double.PositiveInfinity;
            }
        }

     
 
      

       

        // ============================================================
        // АВТОМАТИЧЕСКОЕ СОЕДИНЕНИЕ ТРАСС
        // ============================================================
        /// <summary>
        /// Automatically connects mechanical routing segments inside a level graph by:
        /// <para>
        /// • linking nearby collinear nodes within a given radius,  
        /// • inserting projection nodes when a segment passes close to another segment,  
        /// • detecting geometric intersections between segments and splitting them,  
        /// • ensuring that all routing lines form a continuous, topologically correct graph.  
        /// </para>
        /// 
        /// This method significantly improves graph connectivity before device attachment
        /// and shortest‑path calculations.
        /// 
        /// <para><b>RU:</b></para>
        /// Автоматически сшивает элементы трассировки внутри графа уровня, выполняя:
        /// <para>
        /// • соединение близко расположенных коллинеарных узлов в пределах заданного радиуса,  
        /// • вставку узлов‑проекций, если один сегмент проходит рядом с другим,  
        /// • поиск геометрических пересечений между сегментами и разрезание их,  
        /// • формирование непрерывного и корректного с топологической точки зрения графа трасс.  
        /// </para>
        /// 
        /// Метод существенно повышает связность графа перед привязкой устройств
        /// и вычислением кратчайших маршрутов.
        /// </summary>
        /// <param name="graph">
        /// The routing graph for the current level.
        /// <para>RU: Граф трасс текущего уровня.</para>
        /// </param>
        /// <param name="radiusFeet">
        /// Maximum distance (in feet) for auto‑connecting nearby collinear nodes.
        /// <para>RU: Максимальная дистанция (в футах) для автосоединения близких коллинеарных узлов.</para>
        /// </param>
        public void AutoConnectMechanicalEquipment(Graph graph, double radiusFeet)
        {
            // Делаем копию списка узлов, чтобы безопасно итерироваться,
            // даже если граф будет модифицироваться.
            // EN: Copy node list to allow safe iteration during graph modifications.
            var nodes = graph.Nodes.ToList();

            // То же самое — копия списка рёбер.
            // EN: Copy edge list for safe iteration.
            var edges = graph.Edges.ToList();

            // --- 1) Соединяем близкие коллинеарные узлы ---
            // EN: Step 1 — connect nearby collinear nodes.

            for (int i = 0; i < nodes.Count; i++)
            {
                for (int j = i + 1; j < nodes.Count; j++)
                {
                    // Берём пару узлов.
                    // EN: Take node pair.
                    var a = nodes[i];
                    var b = nodes[j];

                    // Вычисляем расстояние между ними.
                    // EN: Compute distance between nodes.
                    double dist = a.Point.DistanceTo(b.Point);

                    // Если расстояние больше радиуса — пропускаем.
                    // EN: Skip if distance exceeds autoconnect radius.
                    if (dist > radiusFeet)
                        continue;

                    // Если между узлами уже есть ребро — пропускаем.
                    // EN: Skip if edge already exists.
                    if (a.Edges.Any(e => e.A == b || e.B == b))
                        continue;

                    // Проверяем, что узлы коллинеарны (лежат на одной линии).
                    // EN: Check if nodes are collinear.
                    if (!AreCollinear(a, b))
                        continue;

                    // Добавляем ребро между узлами.
                    // EN: Add edge between collinear nodes.
                    graph.AddEdge(a, b);
                }
            }

            // --- 2) Вставляем узлы-проекции, если один сегмент проходит близко к другому ---
            // EN: Step 2 — insert projection nodes when a segment passes near another.

            foreach (var edge in edges)
            {
                // Берём точку B текущего ребра.
                // EN: Take endpoint B of current edge.
                var P = edge.B.Point;

                foreach (var other in edges)
                {
                    // Не сравниваем ребро само с собой.
                    // EN: Skip comparing edge with itself.
                    if (other == edge)
                        continue;

                    // Проецируем точку P на другое ребро.
                    // EN: Project point P onto the other segment.
                    XYZ proj = ProjectPointToSegment(P, other.A.Point, other.B.Point);

                    // Расстояние от точки до проекции.
                    // EN: Distance from P to projection.
                    double dist = proj.DistanceTo(P);

                    // Если проекция достаточно близко — создаём узел.
                    // EN: If projection is within radius — create projection node.
                    if (dist < radiusFeet)
                    {
                        // Создаём узел в точке проекции.
                        // EN: Add projection node.
                        var projNode = graph.AddNode(proj);

                        // Разрезаем другое ребро на два.
                        // EN: Split the other edge into two.
                        graph.RemoveEdge(other);
                        graph.AddEdge(other.A, projNode, other.Installation, other.RouteElementId);
                        graph.AddEdge(projNode, other.B, other.Installation, other.RouteElementId);

                        // Соединяем исходную точку с проекцией.
                        // EN: Connect original endpoint to projection node.
                        graph.AddEdge(edge.B, projNode);
                    }
                }
            }

            // --- 3) Разрезаем рёбра в точках пересечения ---
            // EN: Step 3 — split edges at geometric intersections.

            for (int i = 0; i < edges.Count; i++)
            {
                for (int j = i + 1; j < edges.Count; j++)
                {
                    var e1 = edges[i];
                    var e2 = edges[j];

                    // Проверяем пересечение двух отрезков.
                    // EN: Check if segments intersect.
                    if (TryIntersectSegments(e1.A.Point, e1.B.Point, e2.A.Point, e2.B.Point, out XYZ X))
                    {
                        // Создаём узел в точке пересечения.
                        // EN: Add intersection node.
                        var xNode = graph.AddNode(X);

                        // Удаляем оба исходных ребра.
                        // EN: Remove original edges.
                        graph.RemoveEdge(e1);
                        graph.RemoveEdge(e2);

                        // Разрезаем первое ребро на два.
                        // EN: Split first edge.
                        graph.AddEdge(e1.A, xNode, e1.Installation, e1.RouteElementId);
                        graph.AddEdge(xNode, e1.B, e1.Installation, e1.RouteElementId);

                        // Разрезаем второе ребро на два.
                        // EN: Split second edge.
                        graph.AddEdge(e2.A, xNode, e2.Installation, e2.RouteElementId);
                        graph.AddEdge(xNode, e2.B, e2.Installation, e2.RouteElementId);
                    }
                }
            }
        }

        /// <summary>
        /// Computes the intersection point of two 2D line segments (in the XY plane)
        /// and determines whether the intersection lies within both segments.
        /// 
        /// The method:
        /// <para>
        /// • solves the analytical intersection of two infinite lines,  
        /// • checks whether the intersection point lies on both finite segments,  
        /// • returns the intersection point with averaged Z‑coordinate,  
        /// • returns <c>false</c> if the segments are parallel or do not intersect.  
        /// </para>
        /// 
        /// <para><b>RU:</b></para>
        /// Вычисляет точку пересечения двух отрезков в плоскости XY и проверяет,
        /// принадлежит ли точка обоим отрезкам.
        /// 
        /// Метод:
        /// <para>
        /// • решает аналитическое пересечение двух прямых,  
        /// • проверяет, лежит ли точка на обоих конечных отрезках,  
        /// • возвращает точку пересечения с усреднённой координатой Z,  
        /// • возвращает <c>false</c>, если отрезки параллельны или не пересекаются.  
        /// </para>
        /// </summary>
        /// <param name="p1">
        /// First endpoint of segment 1.  
        /// <para>RU: Первая точка первого отрезка.</para>
        /// </param>
        /// <param name="p2">
        /// Second endpoint of segment 1.  
        /// <para>RU: Вторая точка первого отрезка.</para>
        /// </param>
        /// <param name="p3">
        /// First endpoint of segment 2.  
        /// <para>RU: Первая точка второго отрезка.</para>
        /// </param>
        /// <param name="p4">
        /// Second endpoint of segment 2.  
        /// <para>RU: Вторая точка второго отрезка.</para>
        /// </param>
        /// <param name="intersection">
        /// Output intersection point if segments intersect; otherwise <c>null</c>.  
        /// <para>RU: Выходная точка пересечения, либо <c>null</c>, если пересечения нет.</para>
        /// </param>
        /// <returns>
        /// <c>true</c> if the segments intersect; otherwise <c>false</c>.  
        /// <para>RU: <c>true</c>, если отрезки пересекаются; иначе <c>false</c>.</para>
        /// </returns>
        private bool TryIntersectSegments(XYZ p1, XYZ p2, XYZ p3, XYZ p4, out XYZ intersection)
        {
            // Инициализируем выходной параметр как null.
            // EN: Initialize output intersection point as null.
            intersection = null;

            // Извлекаем координаты X и Y для удобства и скорости.
            // EN: Extract X/Y coordinates for faster calculations.
            double x1 = p1.X, y1 = p1.Y;
            double x2 = p2.X, y2 = p2.Y;
            double x3 = p3.X, y3 = p3.Y;
            double x4 = p4.X, y4 = p4.Y;

            // Вычисляем знаменатель формулы пересечения прямых.
            // Если denom = 0 → прямые параллельны или совпадают.
            // EN: Compute denominator; if zero, lines are parallel or collinear.
            double denom = (x1 - x2) * (y3 - y4) - (y1 - y2) * (x3 - x4);

            // Проверяем на параллельность (или почти параллельность).
            // EN: If denominator is near zero, no unique intersection exists.
            if (Math.Abs(denom) < 1e-9)
                return false;

            // Формула пересечения прямых в 2D (классическая аналитическая геометрия).
            // px, py — координаты точки пересечения бесконечных прямых.
            // EN: Compute intersection point of infinite lines.
            double px = ((x1 * y2 - y1 * x2) * (x3 - x4) -
                         (x1 - x2) * (x3 * y4 - y3 * x4)) / denom;

            double py = ((x1 * y2 - y1 * x2) * (y3 - y4) -
                         (y1 - y2) * (x3 * y4 - y3 * x4)) / denom;

            // Проверяем, лежит ли точка пересечения на первом отрезке.
            // EN: Check if intersection lies on segment p1–p2.
            if (!PointOnSegment(px, py, x1, y1, x2, y2))
                return false;

            // Проверяем, лежит ли точка пересечения на втором отрезке.
            // EN: Check if intersection lies on segment p3–p4.
            if (!PointOnSegment(px, py, x3, y3, x4, y4))
                return false;

            // Вычисляем Z как среднее четырёх Z-координат.
            // Это корректно, т.к. пересечение происходит в XY-плоскости.
            // EN: Compute Z as average of all four Z values (projection onto XY plane).
            double z = (p1.Z + p2.Z + p3.Z + p4.Z) / 4.0;

            // Создаём точку пересечения.
            // EN: Create intersection point.
            intersection = new XYZ(px, py, z);

            // Пересечение найдено.
            // EN: Intersection exists.
            return true;
        }

        /// <summary>
        /// Determines whether a 2D point (px, py) lies within the bounding box
        /// of a line segment defined by (x1, y1) → (x2, y2), using a small tolerance.
        /// 
        /// This method does not check collinearity — it only verifies that the point
        /// falls inside the axis-aligned bounding rectangle of the segment.
        /// 
        /// <para><b>RU:</b></para>
        /// Определяет, принадлежит ли точка (px, py) ограничивающему прямоугольнику
        /// отрезка, заданного точками (x1, y1) → (x2, y2), с использованием небольшого допуска.
        /// 
        /// Метод не проверяет коллинеарность — он лишь определяет, находится ли точка
        /// внутри ограничивающего прямоугольника отрезка.
        /// </summary>
        /// <param name="px">
        /// X‑coordinate of the point to test.
        /// <para>RU: Координата X проверяемой точки.</para>
        /// </param>
        /// <param name="py">
        /// Y‑coordinate of the point to test.
        /// <para>RU: Координата Y проверяемой точки.</para>
        /// </param>
        /// <param name="x1">
        /// X‑coordinate of the first segment endpoint.
        /// <para>RU: Координата X первой точки отрезка.</para>
        /// </param>
        /// <param name="y1">
        /// Y‑coordinate of the first segment endpoint.
        /// <para>RU: Координата Y первой точки отрезка.</para>
        /// </param>
        /// <param name="x2">
        /// X‑coordinate of the second segment endpoint.
        /// <para>RU: Координата X второй точки отрезка.</para>
        /// </param>
        /// <param name="y2">
        /// Y‑coordinate of the second segment endpoint.
        /// <para>RU: Координата Y второй точки отрезка.</para>
        /// </param>
        /// <returns>
        /// <c>true</c> if the point lies within the segment’s bounding box; otherwise <c>false</c>.  
        /// <para>RU: <c>true</c>, если точка находится внутри ограничивающего прямоугольника отрезка; иначе <c>false</c>.</para>
        /// </returns>
        private bool PointOnSegment(double px, double py, double x1, double y1, double x2, double y2)
        {
            // Вычисляем минимальное значение X для отрезка, с небольшим допуском.
            // EN: Compute minimum X of the segment with a small tolerance.
            double minX = Math.Min(x1, x2) - 1e-6;

            // Вычисляем максимальное значение X для отрезка, с небольшим допуском.
            // EN: Compute maximum X of the segment with a small tolerance.
            double maxX = Math.Max(x1, x2) + 1e-6;

            // Вычисляем минимальное значение Y для отрезка, с небольшим допуском.
            // EN: Compute minimum Y of the segment with a small tolerance.
            double minY = Math.Min(y1, y2) - 1e-6;

            // Вычисляем максимальное значение Y для отрезка, с небольшим допуском.
            // EN: Compute maximum Y of the segment with a small tolerance.
            double maxY = Math.Max(y1, y2) + 1e-6;

            // Проверяем, что точка (px, py) лежит внутри ограничивающего прямоугольника отрезка.
            // Если выходит за пределы — точка точно не принадлежит отрезку.
            // EN: Check if (px, py) lies inside the bounding box of the segment.
            // If outside — the point is not on the segment.
            if (px < minX || px > maxX || py < minY || py > maxY)
                return false;

            // Если точка внутри bounding box — считаем, что она принадлежит отрезку.
            // (Коллинеарность проверяется отдельно в TryIntersectSegments.)
            // EN: If inside bounding box — treat as on the segment.
            // (Collinearity is checked separately in TryIntersectSegments.)
            return true;
        }

        /// <summary>
        /// Projects a point <paramref name="p"/> onto a line segment defined by
        /// <paramref name="a"/> → <paramref name="b"/> and returns the closest point
        /// on that segment.
        /// 
        /// The method:
        /// <para>
        /// • handles degenerate segments (when A ≈ B),  
        /// • computes the projection parameter <c>t</c> using dot products,  
        /// • clamps <c>t</c> to the [0, 1] range to ensure the result lies on the segment,  
        /// • returns the projected point in 3D space.  
        /// </para>
        /// 
        /// <para><b>RU:</b></para>
        /// Проецирует точку <paramref name="p"/> на отрезок, заданный точками
        /// <paramref name="a"/> → <paramref name="b"/>, и возвращает ближайшую точку
        /// на этом отрезке.
        /// 
        /// Метод:
        /// <para>
        /// • корректно обрабатывает вырожденные отрезки (когда A ≈ B),  
        /// • вычисляет параметр проекции <c>t</c> через скалярные произведения,  
        /// • ограничивает <c>t</c> диапазоном [0, 1], чтобы точка лежала на отрезке,  
        /// • возвращает проекцию в трёхмерном пространстве.  
        /// </para>
        /// </summary>
        /// <param name="p">
        /// The point to project.  
        /// <para>RU: Точка, которую нужно спроецировать.</para>
        /// </param>
        /// <param name="a">
        /// First endpoint of the segment.  
        /// <para>RU: Первая точка отрезка.</para>
        /// </param>
        /// <param name="b">
        /// Second endpoint of the segment.  
        /// <para>RU: Вторая точка отрезка.</para>
        /// </param>
        /// <returns>
        /// The closest point on the segment to <paramref name="p"/>.  
        /// <para>RU: Ближайшая точка на отрезке к точке <paramref name="p"/>.</para>
        /// </returns>
        private XYZ ProjectPointToSegment(XYZ p, XYZ a, XYZ b)
        {
            // Если точки A и B практически совпадают — отрезок вырожденный.
            // В этом случае проекция любой точки на такой отрезок — это сама точка A.
            // EN: If A and B are almost identical, the segment is degenerate.
            // The projection of any point onto such a segment is simply A.
            if (a.IsAlmostEqualTo(b))
                return a;

            // Вектор AB = B - A.
            // EN: Vector AB from A to B.
            XYZ ab = b - a;

            // Вектор AP = P - A.
            // EN: Vector AP from A to the point P.
            XYZ ap = p - a;

            // Квадрат длины AB (быстрее, чем длина, и не требует корня).
            // EN: Squared length of AB (avoids expensive sqrt).
            double abLen2 = ab.DotProduct(ab);

            // Если длина AB почти нулевая — отрезок вырожденный.
            // EN: If AB is extremely small, treat as degenerate.
            if (abLen2 < 1e-9)
                return a;

            // Параметр t — скаляр проекции AP на AB:
            // t = (AP · AB) / |AB|²
            // EN: Projection parameter t = dot(AP, AB) / |AB|².
            double t = ap.DotProduct(ab) / abLen2;

            // Ограничиваем t диапазоном [0,1], чтобы проекция лежала на отрезке.
            // EN: Clamp t to [0,1] so projection stays within the segment.
            t = Math.Max(0.0, Math.Min(1.0, t));

            // Возвращаем точку A + t * AB — это и есть проекция P на отрезок AB.
            // EN: Return A + t·AB — the projection point on the segment.
            return a + t * ab;
        }

        /// <summary>
        /// Visualizes all level‑based routing graphs previously constructed in
        /// <c>_graphsByLevel</c> by rendering each graph using
        /// <see cref="VisualizeGraphWithCircles"/>.
        /// 
        /// This method is intended for debugging and inspection of the full
        /// multi‑level routing structure.
        /// 
        /// <para><b>RU:</b></para>
        /// Визуализирует все графы трасс по уровням, ранее сохранённые
        /// в <c>_graphsByLevel</c>, вызывая метод
        /// <see cref="VisualizeGraphWithCircles"/> для каждого уровня.
        /// 
        /// Метод предназначен для отладки и анализа полной структуры
        /// межуровневых трасс.
        /// </summary>
        /// <param name="doc">
        /// The active Revit document.  
        /// <para>RU: Текущий документ Revit.</para>
        /// </param>
        /// <param name="controllers">
        /// The list of controllers used to build the graphs (not used directly here).  
        /// <para>RU: Список контроллеров, использованный при построении графов
        /// (в данном методе не используется напрямую).</para>
        /// </param>
        public void TestVisualizeFullGraph(Document doc, List<ControllerWithLoops> controllers)
        {
            foreach (var graph in _graphsByLevel.Values)
                VisualizeGraphWithCircles(doc, graph);
        }

        /// <summary>
        /// Visualizes a routing graph on the current plan view by drawing:
        /// <para>
        /// • DirectShape line segments for all edges lying on the active view’s level,  
        /// • circular markers for all nodes on that level (approximated by polyline arcs).  
        /// </para>
        /// 
        /// The method:
        /// <para>
        /// • validates that the active view is a level plan,  
        /// • filters edges and nodes by matching Z‑elevation,  
        /// • draws each edge as a single DirectShape line,  
        /// • draws each node as a circle composed of multiple line segments.  
        /// </para>
        /// 
        /// <para><b>RU:</b></para>
        /// Визуализирует граф трасс на текущем плане уровня, создавая:
        /// <para>
        /// • линии DirectShape для всех рёбер, лежащих на уровне активного вида,  
        /// • круговые маркеры для всех узлов на этом уровне (аппроксимация окружности отрезками).  
        /// </para>
        /// 
        /// Метод:
        /// <para>
        /// • проверяет, что активный вид является планом уровня,  
        /// • фильтрует рёбра и узлы по совпадению координаты Z с уровнем вида,  
        /// • рисует каждое ребро одной линией DirectShape,  
        /// • рисует каждый узел окружностью, составленной из нескольких сегментов.  
        /// </para>
        /// </summary>
        /// <param name="doc">
        /// The active Revit document.  
        /// <para>RU: Текущий документ Revit.</para>
        /// </param>
        /// <param name="graph">
        /// The routing graph to visualize.  
        /// <para>RU: Граф трасс, который требуется визуализировать.</para>
        /// </param>
        public void VisualizeGraphWithCircles(Document doc, Graph graph)
        {
            using (Transaction t = new Transaction(doc, "Visualize Full Graph"))
            {
                t.Start();

                View view = doc.ActiveView;
                Level viewLevel = view.GenLevel;

                if (viewLevel == null)
                {
                    TaskDialog.Show("Ошибка", "Текущий вид не является планом уровня.");
                    t.RollBack();
                    return;
                }

                double levelZ = viewLevel.Elevation;
                double tol = doc.Application.ShortCurveTolerance;

                Category cat = Category.GetCategory(doc, BuiltInCategory.OST_Lines);

                double radius = 100.0 / 304.8;
                int segments = 24;

                foreach (var edge in graph.Edges)
                {
                    if (Math.Abs(edge.A.Point.Z - levelZ) > tol) continue;
                    if (Math.Abs(edge.B.Point.Z - levelZ) > tol) continue;

                    XYZ p1 = edge.A.Point;
                    XYZ p2 = edge.B.Point;

                    if (p1.DistanceTo(p2) < tol)
                        continue;

                    try
                    {
                        var ds = DirectShape.CreateElement(doc, cat.Id);
                        ds.SetShape(new List<GeometryObject>
                        {
                            Line.CreateBound(p1, p2)
                        });
                    }
                    catch { }
                }

                foreach (var node in graph.Nodes)
                {
                    if (Math.Abs(node.Point.Z - levelZ) > tol)
                        continue;

                    XYZ c = node.Point;
                    var segs = new List<GeometryObject>();

                    for (int i = 0; i < segments; i++)
                    {
                        double a1 = 2 * Math.PI * i / segments;
                        double a2 = 2 * Math.PI * (i + 1) / segments;

                        XYZ p1 = c + new XYZ(
                            radius * Math.Cos(a1),
                            radius * Math.Sin(a1),
                            0);

                        XYZ p2 = c + new XYZ(
                            radius * Math.Cos(a2),
                            radius * Math.Sin(a2),
                            0);

                        segs.Add(Line.CreateBound(p1, p2));
                    }

                    try
                    {
                        var ds = DirectShape.CreateElement(doc, cat.Id);
                        ds.SetShape(segs);
                    }
                    catch { }
                }

                t.Commit();
            }
        }
    }
}

