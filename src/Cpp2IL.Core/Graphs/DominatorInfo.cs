using System.Collections.Generic;

namespace Cpp2IL.Core.Graphs;

public class DominatorInfo
{
    public Dictionary<Block, List<Block>> DominanceTree = new();
    public Dictionary<Block, HashSet<Block>> DominanceFrontier = new();
    public Dictionary<Block, Block?> ImmediateDominators = new();
    public Dictionary<Block, Block?> ImmediatePostDominators = new();
    public Dictionary<Block, HashSet<Block>> PostDominators = new();
    public Dictionary<Block, HashSet<Block>> Dominators = new();

    private readonly Dictionary<Block, int> _domIn = new();
    private readonly Dictionary<Block, int> _domOut = new();

    public DominatorInfo(ISILControlFlowGraph graph)
    {
        ImmediateDominators = ComputeImmediateDominators(graph, graph.EntryBlock, b => b.Successors, b => b.Predecessors);
        ImmediatePostDominators = ComputeImmediateDominators(graph, graph.ExitBlock, b => b.Predecessors, b => b.Successors);
        CalculateDominanceFrontiers(graph);
        BuildDominanceTree();
        ComputeDominanceIntervals(graph.EntryBlock);
    }

    public bool Dominates(Block a, Block b)
    {
        if (a == b)
            return true;

        return _domIn.TryGetValue(a, out var aIn)
               && _domIn.TryGetValue(b, out var bIn)
               && _domOut.TryGetValue(a, out var aOut)
               && bIn >= aIn && bIn <= aOut;
    }

    private void BuildDominanceTree()
    {
        foreach (var (block, immediateDominator) in ImmediateDominators)
        {
            if (immediateDominator == null) continue;

            if (!DominanceTree.TryGetValue(immediateDominator, out var children))
            {
                children = [];
                DominanceTree[immediateDominator] = children;
            }

            children.Add(block);
        }
    }

    private void ComputeDominanceIntervals(Block root)
    {
        var timer = 0;
        var stack = new Stack<(Block Node, bool Exiting)>();
        stack.Push((root, false));

        while (stack.Count > 0)
        {
            var (node, exiting) = stack.Pop();
            if (exiting)
            {
                _domOut[node] = timer++;
                continue;
            }

            _domIn[node] = timer++;
            stack.Push((node, true));

            if (DominanceTree.TryGetValue(node, out var children))
            {
                for (var i = children.Count - 1; i >= 0; i--)
                    stack.Push((children[i], false));
            }
        }
    }

    /// <summary>
    /// Computes immediate dominators using Cooper-Harvey-Kennedy iterative algorithm over RPO,
    /// avoiding O(N^2) HashSet intersections on large graphs.
    /// </summary>
    private static Dictionary<Block, Block?> ComputeImmediateDominators(
        ISILControlFlowGraph graph,
        Block root,
        System.Func<Block, List<Block>> getOutEdges,
        System.Func<Block, List<Block>> getInEdges)
    {
        var result = new Dictionary<Block, Block?>(graph.Blocks.Count);
        foreach (var block in graph.Blocks)
            result[block] = null;

        // Iterative post-order DFS to produce reverse post-order without recursion.
        var postOrder = new List<Block>();
        var visited = new HashSet<Block> { root };
        var dfs = new Stack<(Block Node, int ChildIdx)>();
        dfs.Push((root, 0));

        while (dfs.Count > 0)
        {
            var (node, childIdx) = dfs.Pop();
            var children = getOutEdges(node);
            if (childIdx < children.Count)
            {
                dfs.Push((node, childIdx + 1));
                var next = children[childIdx];
                if (visited.Add(next))
                    dfs.Push((next, 0));
            }
            else
            {
                postOrder.Add(node);
            }
        }

        var n = postOrder.Count;
        var rpoBlocks = new Block[n];
        var rpoIndex = new Dictionary<Block, int>(n);
        for (var i = 0; i < n; i++)
        {
            var block = postOrder[n - 1 - i];
            rpoBlocks[i] = block;
            rpoIndex[block] = i;
        }

        var idoms = new int[n];
        System.Array.Fill(idoms, -1);
        idoms[0] = 0;

        int Intersect(int b1, int b2)
        {
            var f1 = b1;
            var f2 = b2;
            while (f1 != f2)
            {
                while (f1 > f2)
                    f1 = idoms[f1];
                while (f2 > f1)
                    f2 = idoms[f2];
            }
            return f1;
        }

        var changed = true;
        while (changed)
        {
            changed = false;
            for (var b = 1; b < n; b++)
            {
                var preds = getInEdges(rpoBlocks[b]);
                var newIdom = -1;

                for (var i = 0; i < preds.Count; i++)
                {
                    if (!rpoIndex.TryGetValue(preds[i], out var p) || idoms[p] == -1)
                        continue;

                    newIdom = newIdom == -1 ? p : Intersect(p, newIdom);
                }

                if (newIdom != -1 && idoms[b] != newIdom)
                {
                    idoms[b] = newIdom;
                    changed = true;
                }
            }
        }

        for (var b = 1; b < n; b++)
        {
            if (idoms[b] >= 0)
                result[rpoBlocks[b]] = rpoBlocks[idoms[b]];
        }

        return result;
    }

    private void CalculateDominanceFrontiers(ISILControlFlowGraph graph)
    {
        DominanceFrontier.Clear();

        foreach (var block in graph.Blocks)
            DominanceFrontier[block] = [];

        foreach (var block in graph.Blocks)
        {
            if (block.Predecessors.Count < 2) continue;

            ImmediateDominators.TryGetValue(block, out var idomBlock);

            foreach (var predecessor in block.Predecessors)
            {
                var runner = predecessor;

                while (runner != null && runner != idomBlock)
                {
                    if (DominanceFrontier.TryGetValue(runner, out var frontier))
                        frontier.Add(block);

                    if (!ImmediateDominators.TryGetValue(runner, out runner))
                        break;
                }
            }
        }
    }
}
