namespace TopologyPrototype;

public sealed record SearchResult(GatherTree Tree, Evaluation Evaluation, double StartCost, int Steps, int Sized);

/// <summary>
/// Improves a tree by single changes: hang a branch on another node, put a junction under two
/// neighbouring lines, move a junction to another point. Every accepted change is confirmed
/// by the exact evaluator; the search stops when no neighbour can be cheaper.
/// </summary>
public sealed class LocalSearch(Scenario scenario, TreeEvaluator evaluator)
{
    public int Beam { get; init; } = 16;
    /// <summary>How many junction points nearest to each of the two lines are tried when a new junction is put in.</summary>
    public int NearJunctions { get; init; } = 8;

    int[][]? near;

    IEnumerable<int> Near(int first, int second)
    {
        near ??= Enumerable.Range(0, scenario.SiteStart).Select(t => Enumerable
            .Range(scenario.JunctionStart, scenario.Junctions).Where(j => j != t)
            .OrderBy(j => scenario.Pairs.Metres(t, j)).Take(NearJunctions).ToArray()).ToArray();
        return near[first].Union(near[second]);
    }

    public SearchResult Improve(GatherTree start, int site)
    {
        int sizedBefore = evaluator.Sized;
        var tree = start.Normalize(scenario.Pads);
        var current = evaluator.Evaluate(tree, site);
        double startCost = current.Cost;
        int steps = 0;
        while (true)
        {
            var seen = new HashSet<string> { tree.Key() };
            var ranked = new List<(double Estimate, GatherTree Tree)>();
            foreach (var candidate in Neighbours(tree))
            {
                if (!seen.Add(candidate.Key())) continue;
                double estimate = evaluator.LowerEstimate(candidate, site);
                if (estimate < current.Cost) ranked.Add((estimate, candidate));
            }
            ranked.Sort((a, b) => a.Estimate.CompareTo(b.Estimate));
            GatherTree? better = null;
            Evaluation? betterValue = null;
            for (int i = 0; i < ranked.Count; i++)
            {
                double limit = betterValue?.Cost ?? current.Cost;
                if (ranked[i].Estimate >= limit) break;
                if (i >= Beam && betterValue != null) break;
                var value = evaluator.Evaluate(ranked[i].Tree, site);
                if (value.Cost < limit - 1e-6) { better = ranked[i].Tree; betterValue = value; }
            }
            if (better == null) break;
            tree = better; current = betterValue!; steps++;
        }
        return new(tree, current, startCost, steps, evaluator.Sized - sizedBefore);
    }

    IEnumerable<GatherTree> Neighbours(GatherTree tree)
    {
        int n = tree.Count, pads = scenario.Pads;
        var children = tree.Children(out _);
        var inside = new bool[n][];
        for (int x = 0; x < n; x++)
        {
            inside[x] = new bool[n];
            var stack = new Stack<int>();
            stack.Push(x);
            while (stack.Count > 0)
            {
                int v = stack.Pop();
                inside[x][v] = true;
                foreach (int c in children[v]) stack.Push(c);
            }
        }

        for (int x = 0; x < n; x++)
        for (int y = -1; y < n; y++)
        {
            if (y == tree.Parent[x] || y >= 0 && inside[x][y]) continue;
            var parent = (int[])tree.Parent.Clone();
            parent[x] = y;
            yield return new GatherTree(tree.Terminal, parent).Normalize(pads);
        }

        for (int a = 0; a < n; a++)
        for (int b = a + 1; b < n; b++)
        {
            if (tree.Parent[a] != tree.Parent[b]) continue;
            foreach (int j in Near(tree.Terminal[a], tree.Terminal[b]))
            {
                var terminal = tree.Terminal.Append(j).ToArray();
                var parent = tree.Parent.Append(tree.Parent[a]).ToArray();
                parent[a] = parent[b] = n;
                yield return new GatherTree(terminal, parent);
            }
        }

        // A branch joins the line of another node at a new junction placed on that line.
        for (int x = 0; x < n; x++)
        for (int y = 0; y < n; y++)
        {
            if (inside[x][y] || tree.Parent[x] == tree.Parent[y]) continue;
            foreach (int j in Near(tree.Terminal[x], tree.Terminal[y]))
            {
                var terminal = tree.Terminal.Append(j).ToArray();
                var parent = tree.Parent.Append(tree.Parent[y]).ToArray();
                parent[x] = parent[y] = n;
                yield return new GatherTree(terminal, parent).Normalize(pads);
            }
        }

        for (int x = 0; x < n; x++)
        {
            if (tree.Terminal[x] < pads) continue;
            for (int j = scenario.JunctionStart; j < scenario.SiteStart; j++)
            {
                if (j == tree.Terminal[x]) continue;
                var terminal = (int[])tree.Terminal.Clone();
                terminal[x] = j;
                yield return new GatherTree(terminal, tree.Parent);
            }
        }
    }
}
