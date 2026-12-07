namespace TopologyPrototype;

/// <param name="Sites">Site of every plant of the network.</param>
/// <param name="Fixed">Plants, site preparation and oil outlets; zero when the search was run for the network alone.</param>
public sealed record SearchResult(GatherTree Tree, Evaluation Evaluation, double StartCost, int Steps, int Sized)
{
    public int[] Sites { get; init; } = [];
    public double Fixed { get; init; }
    public double Total => Fixed + Evaluation.Cost;
}

/// <summary>
/// Improves a network by single changes: hang a branch on another node or another plant, turn a
/// line round so that it leaves through another of its nodes, put a
/// junction under two neighbouring lines, move a junction to another point, move a plant to a
/// neighbouring site. Every accepted change is confirmed by the exact evaluator; the search
/// stops when no neighbour can be cheaper.
/// </summary>
public sealed class LocalSearch(Scenario scenario, TreeEvaluator evaluator)
{
    public int Beam { get; init; } = 16;
    /// <summary>How many junction points nearest to each of the two lines are tried when a new junction is put in.</summary>
    public int NearJunctions { get; init; } = 8;
    /// <summary>A new junction is tried only between a node and this many nodes nearest to it.</summary>
    public int NearNodes { get; init; } = int.MaxValue;
    /// <summary>How many neighbouring sites a plant may move to in one step; 0 keeps the plants in place.</summary>
    public int NearSites { get; init; }

    int[][]? near;

    IEnumerable<int> Near(int first, int second)
    {
        near ??= Enumerable.Range(0, scenario.SiteStart).Select(t => Enumerable
            .Range(scenario.JunctionStart, scenario.Junctions).Where(j => j != t)
            .OrderBy(j => scenario.Pairs.Metres(t, j)).Take(NearJunctions).ToArray()).ToArray();
        return near[first].Union(near[second]);
    }

    public SearchResult Improve(GatherTree start, int site) => Improve(start, [site], null);

    /// <param name="economics">When given, the plants and their outlets are part of the price being reduced.</param>
    public SearchResult Improve(GatherTree start, int[] sites, PlantEconomics? economics)
    {
        int sizedBefore = evaluator.Sized, pads = scenario.Pads;
        double Fixed(GatherTree t, int[] at, int[] masks) => economics?.Cost(at, t.PlantMasks(masks, at.Length)) ?? 0;

        var tree = start.Normalize(pads);
        var current = evaluator.Evaluate(tree, sites);
        double currentFixed = Fixed(tree, sites, current.Masks), startCost = current.Cost;
        int steps = 0;
        while (true)
        {
            double currentTotal = current.Cost + currentFixed;
            var candidates = Neighbours(tree, sites).ToArray();
            var keys = new string[candidates.Length];
            var estimates = new double[candidates.Length];
            var fixedParts = new double[candidates.Length];
            Parallel.For(0, candidates.Length, i =>
            {
                var (candidate, at) = candidates[i];
                keys[i] = (ReferenceEquals(at, sites) ? "" : string.Join(' ', at) + "|") + candidate.Key();
                double estimate = evaluator.LowerEstimate(candidate, at, out var masks);
                fixedParts[i] = estimate < currentTotal ? Fixed(candidate, at, masks) : 0;
                estimates[i] = estimate + fixedParts[i];
            });
            var seen = new HashSet<string> { tree.Key() };
            var ranked = new List<int>();
            for (int i = 0; i < candidates.Length; i++)
                if (seen.Add(keys[i]) && estimates[i] < currentTotal) ranked.Add(i);
            ranked.Sort((a, b) => estimates[a] != estimates[b] ? estimates[a].CompareTo(estimates[b]) : a.CompareTo(b));

            // The most promising few are sized together; beyond them one at a time until something is cheaper.
            int head = Math.Min(Beam, ranked.Count);
            var values = new Evaluation[head];
            Parallel.For(0, head, i => values[i] = evaluator.Evaluate(candidates[ranked[i]].Tree, candidates[ranked[i]].Sites));
            int better = -1;
            Evaluation? betterValue = null;
            double limit = currentTotal;
            for (int i = 0; i < ranked.Count; i++)
            {
                int c = ranked[i];
                if (estimates[c] >= limit) break;
                if (i >= Beam && betterValue != null) break;
                var value = i < head ? values[i] : evaluator.Evaluate(candidates[c].Tree, candidates[c].Sites);
                if (value.Cost + fixedParts[c] < limit - 1e-6) { better = c; betterValue = value; limit = value.Cost + fixedParts[c]; }
            }
            if (better < 0) break;
            (tree, sites) = candidates[better];
            current = betterValue!; currentFixed = fixedParts[better]; steps++;
        }
        return new(tree, current, startCost, steps, evaluator.Sized - sizedBefore) { Sites = sites, Fixed = currentFixed };
    }

    IEnumerable<(GatherTree Tree, int[] Sites)> Neighbours(GatherTree tree, int[] sites)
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
        bool[][]? close = null;
        if (NearNodes < n - 1)
        {
            close = new bool[n][];
            for (int x = 0; x < n; x++)
            {
                close[x] = new bool[n];
                foreach (int y in Enumerable.Range(0, n).Where(y => y != x)
                             .OrderBy(y => scenario.Pairs.Metres(tree.Terminal[x], tree.Terminal[y])).Take(NearNodes))
                    close[x][y] = true;
            }
        }
        bool Close(int a, int b) => close == null || close[a][b] || close[b][a];

        for (int x = 0; x < n; x++)
        for (int y = -sites.Length; y < n; y++)
        {
            if (y == tree.Parent[x] || y >= 0 && inside[x][y]) continue;
            var parent = (int[])tree.Parent.Clone();
            parent[x] = y;
            yield return (new GatherTree(tree.Terminal, parent).Normalize(pads), sites);
        }

        for (int a = 0; a < n; a++)
        for (int b = a + 1; b < n; b++)
        {
            if (tree.Parent[a] != tree.Parent[b] || !Close(a, b)) continue;
            foreach (int j in Near(tree.Terminal[a], tree.Terminal[b]))
            {
                var terminal = tree.Terminal.Append(j).ToArray();
                var parent = tree.Parent.Append(tree.Parent[a]).ToArray();
                parent[a] = parent[b] = n;
                yield return (new GatherTree(terminal, parent), sites);
            }
        }

        // A branch joins the line of another node at a new junction placed on that line.
        for (int x = 0; x < n; x++)
        for (int y = 0; y < n; y++)
        {
            if (inside[x][y] || tree.Parent[x] == tree.Parent[y] || !Close(x, y)) continue;
            foreach (int j in Near(tree.Terminal[x], tree.Terminal[y]))
            {
                var terminal = tree.Terminal.Append(j).ToArray();
                var parent = tree.Parent.Append(tree.Parent[y]).ToArray();
                parent[x] = parent[y] = n;
                yield return (new GatherTree(terminal, parent).Normalize(pads), sites);
            }
        }

        // A line turns round: it leaves through one of its inner nodes instead of its present end.
        for (int x = 0; x < n; x++)
        {
            var parent = (int[])tree.Parent.Clone();
            int below = x;
            for (int top = tree.Parent[x]; top >= 0; top = tree.Parent[top])
            {
                parent[top] = below;
                parent[x] = tree.Parent[top];
                below = top;
                yield return (new GatherTree(tree.Terminal, (int[])parent.Clone()).Normalize(pads), sites);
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
                yield return (new GatherTree(terminal, tree.Parent), sites);
            }
        }

        if (NearSites <= 0) yield break;
        for (int k = 0; k < sites.Length; k++)
        {
            if (!tree.Parent.Contains(-1 - k)) continue;
            int from = scenario.SiteStart + sites[k];
            foreach (int site in Enumerable.Range(0, scenario.Sites).Where(s => !sites.Contains(s))
                         .OrderBy(s => scenario.Pairs.Metres(from, scenario.SiteStart + s)).Take(NearSites))
            {
                var moved = (int[])sites.Clone();
                moved[k] = site;
                yield return (tree, moved);
            }
        }
    }
}
