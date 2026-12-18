using System;
using System.Collections.Generic;
using System.Linq;

namespace PluginForRevit2022.Core.Piping
{
    internal enum BranchNodeKind { Pipe, Main, Fitting, Cap, Sprinkler, Other }

    internal sealed class BranchNode
    {
        public BranchNode(long id, BranchNodeKind kind, bool horizontal, double lengthMm, bool junction, params long[] neighbors)
        {
            Id = id;
            Kind = kind;
            Horizontal = horizontal;
            LengthMm = lengthMm;
            Junction = junction;
            Neighbors = neighbors ?? Array.Empty<long>();
        }

        public long Id { get; }
        public BranchNodeKind Kind { get; }
        public bool Horizontal { get; }
        public double LengthMm { get; }
        public bool Junction { get; }
        public IReadOnlyList<long> Neighbors { get; }
    }

    internal sealed class BranchWalkResult
    {
        public HashSet<long> PipeIds { get; } = new HashSet<long>();
        public HashSet<long> NetworkPipeIds { get; } = new HashSet<long>();
        public HashSet<long> FittingIds { get; } = new HashSet<long>();
        public HashSet<long> DropIds { get; } = new HashSet<long>();
        public HashSet<long> SprinklerIds { get; } = new HashSet<long>();
        public HashSet<long> MainIds { get; } = new HashSet<long>();
        public List<(long MainId, long BranchId)> MainConnections { get; } = new List<(long, long)>();
        public double LengthMm { get; internal set; }
        public string FailureReason { get; internal set; }
        public bool IsDefined => FailureReason == null;
        public bool Truncated => FailureReason == "traversal_limit";
    }

    /// <summary>Границы ветки по физической связности, без объектов Revit.</summary>
    internal static class BranchTopology
    {
        private const int MaxNodes = 2000;

        internal static BranchWalkResult Walk(long start, Func<long, BranchNode> readNode,
            Func<bool> stop = null, bool keepStartPipe = false, ISet<long> plannedHeads = null)
        {
            var result = new BranchWalkResult();
            var nodes = new Dictionary<long, BranchNode>();
            var visited = new HashSet<long> { start };
            var queue = new Queue<long>();
            queue.Enqueue(start);
            BranchWalkResult Limit()
            {
                result.FailureReason = "traversal_limit";
                return result;
            }
            while (queue.Count != 0)
            {
                if (nodes.Count >= MaxNodes || stop?.Invoke() == true)
                    return Limit();

                BranchNode node = readNode(queue.Dequeue());
                if (node == null) continue;
                nodes.Add(node.Id, node);
                if (node.Kind == BranchNodeKind.Pipe) result.NetworkPipeIds.Add(node.Id);
                if (node.Kind == BranchNodeKind.Sprinkler) result.SprinklerIds.Add(node.Id);
                if (node.Kind == BranchNodeKind.Main) result.MainIds.Add(node.Id);
                if (node.Kind == BranchNodeKind.Main || node.Kind == BranchNodeKind.Sprinkler) continue;
                foreach (long neighbor in node.Neighbors)
                    if (visited.Add(neighbor)) queue.Enqueue(neighbor);
            }

            // Считаем кольцо до отсечения опусков. Ствол магистрали и оросители не входят в этот граф.
            // Обе стороны одного тройника на разрезанной магистрали образуют одну точку подключения.
            var network = nodes.Values.Where(x => x.Kind != BranchNodeKind.Main && x.Kind != BranchNodeKind.Sprinkler).ToList();
            var networkIds = new HashSet<long>(network.Select(x => x.Id));
            bool cycle = network.Count != 0 && network.Sum(node => node.Neighbors.Count(networkIds.Contains)) >= 2 * network.Count;
            foreach (BranchNode node in network)
            {
                if (stop?.Invoke() == true) return Limit();
                var mains = node.Neighbors.Where(result.MainIds.Contains).OrderBy(id => id).ToList();
                if (mains.Count > 1 && node.Kind == BranchNodeKind.Fitting && node.Junction)
                    mains.RemoveRange(1, mains.Count - 1);
                foreach (long main in mains) result.MainConnections.Add((main, node.Id));
            }

            long? protectedPipe = keepStartPipe && nodes.TryGetValue(start, out BranchNode seed) && seed.Horizontal ? (long?)start : null;
            foreach (long id in result.SprinklerIds)
            {
                if (stop?.Invoke() == true) return Limit();
                MarkSprinklerDrop(nodes, nodes[id], protectedPipe, result.DropIds);
            }
            foreach (BranchNode cap in network.Where(x => x.Kind == BranchNodeKind.Cap))
            {
                if (stop?.Invoke() == true) return Limit();
                MarkVerticalStub(nodes, cap, protectedPipe, result.DropIds);
            }
            // Опуск с открытым концом, куда план подключит ороситель: путь размечается как от оросителя.
            if (plannedHeads != null)
                foreach (long id in plannedHeads.OrderBy(x => x))
                {
                    if (stop?.Invoke() == true) return Limit();
                    if (nodes.TryGetValue(id, out BranchNode head) && head.Kind == BranchNodeKind.Pipe &&
                        !head.Horizontal && head.Id != protectedPipe)
                        MarkSprinklerDrop(nodes, head, protectedPipe, result.DropIds, includeStart: true);
                }
            // Вертикальная труба с единственным соседом — патрубок с открытым концом, как с заглушкой.
            foreach (BranchNode pipe in network.Where(x => x.Kind == BranchNodeKind.Pipe && !x.Horizontal && x.Neighbors.Count == 1))
            {
                if (stop?.Invoke() == true) return Limit();
                MarkVerticalStub(nodes, pipe, protectedPipe, result.DropIds);
            }

            foreach (BranchNode node in network.Where(x => !result.DropIds.Contains(x.Id)))
            {
                if (stop?.Invoke() == true) return Limit();
                if (node.Kind == BranchNodeKind.Pipe)
                {
                    result.PipeIds.Add(node.Id);
                    result.LengthMm += node.LengthMm;
                }
                else if (node.Kind == BranchNodeKind.Fitting || node.Kind == BranchNodeKind.Cap)
                    result.FittingIds.Add(node.Id);
            }

            result.FailureReason = cycle ? "branch_cycle" :
                result.MainConnections.Count > 1 ? "multiple_main_connections" :
                result.MainConnections.Count == 0 ? "no_main" :
                !network.Any(x => x.Kind == BranchNodeKind.Pipe && x.Horizontal && result.PipeIds.Contains(x.Id)) ? "no_branch" :
                null;
            return result;
        }

        private static void MarkSprinklerDrop(Dictionary<long, BranchNode> nodes, BranchNode sprinkler,
            long? protectedPipe, HashSet<long> drops, bool includeStart = false)
        {
            var path = new List<BranchNode>();
            if (includeStart) path.Add(sprinkler);
            foreach (BranchNode node in FollowSinglePath(nodes, sprinkler))
            {
                if (node.Kind == BranchNodeKind.Main)
                {
                    // Прямое подключение одного оросителя. Первая горизонталь уже является веткой.
                    var beforeHorizontal = path.TakeWhile(x => !IsHorizontalPipe(x)).ToList();
                    if (beforeHorizontal.Count < path.Count && beforeHorizontal.LastOrDefault()?.Kind == BranchNodeKind.Fitting)
                        beforeHorizontal.RemoveAt(beforeHorizontal.Count - 1);
                    foreach (BranchNode drop in beforeHorizontal) drops.Add(drop.Id);
                    return;
                }
                if (node.Id == protectedPipe || IsBranchJunction(node, nodes))
                {
                    foreach (BranchNode drop in path) drops.Add(drop.Id);
                    return;
                }
                path.Add(node);
            }
        }

        private static void MarkVerticalStub(Dictionary<long, BranchNode> nodes, BranchNode cap,
            long? protectedPipe, HashSet<long> drops)
        {
            var path = new List<BranchNode> { cap };
            foreach (BranchNode node in FollowSinglePath(nodes, cap))
            {
                if (node.Kind == BranchNodeKind.Main || node.Id == protectedPipe ||
                    IsHorizontalPipe(node) || IsBranchJunction(node, nodes))
                {
                    if (path.Any(x => x.Kind == BranchNodeKind.Pipe))
                        foreach (BranchNode stub in path) drops.Add(stub.Id);
                    return;
                }
                path.Add(node);
            }
        }

        // Врезка или тройник на самой магистрали завершает путь к магистрали.
        private static bool IsBranchJunction(BranchNode node, Dictionary<long, BranchNode> nodes) =>
            (node.Neighbors.Count > 2 || node.Junction) && !node.Neighbors.Any(id => IsMain(nodes, id));

        private static bool IsMain(Dictionary<long, BranchNode> nodes, long id) =>
            nodes.TryGetValue(id, out BranchNode node) && node.Kind == BranchNodeKind.Main;

        private static bool IsHorizontalPipe(BranchNode node) => node.Kind == BranchNodeKind.Pipe && node.Horizontal;

        private static IEnumerable<BranchNode> FollowSinglePath(Dictionary<long, BranchNode> nodes, BranchNode start)
        {
            long previous = start.Id;
            if (start.Neighbors.Count != 1) yield break;
            long current = start.Neighbors[0];
            var visited = new HashSet<long> { start.Id };
            while (nodes.TryGetValue(current, out BranchNode node) && visited.Add(current))
            {
                yield return node;
                var next = node.Neighbors.Where(id => id != previous).ToList();
                if (next.Count == 0 || next.Count > 1 && !next.All(id => IsMain(nodes, id))) yield break;
                previous = current;
                current = next[0];
            }
        }
    }
}
