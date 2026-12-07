namespace TopologyPrototype;

/// <summary>
/// Gathering network of one plant. A node stands at a terminal (pad or junction);
/// <see cref="Parent"/> is the node that receives its flow, −1 for the plant itself.
/// <see cref="Pipe"/> optionally names the catalogue pipe of the edge to the parent.
/// </summary>
public sealed class GatherTree
{
    public int[] Terminal { get; }
    public int[] Parent { get; }
    public int[]? Pipe { get; }

    public GatherTree(int[] terminal, int[] parent, int[]? pipe = null)
    {
        Terminal = terminal; Parent = parent; Pipe = pipe;
    }

    public int Count => Terminal.Length;

    public List<int>[] Children(out List<int> roots)
    {
        var children = Enumerable.Range(0, Count).Select(_ => new List<int>()).ToArray();
        roots = [];
        for (int i = 0; i < Count; i++)
            if (Parent[i] < 0) roots.Add(i); else children[Parent[i]].Add(i);
        return children;
    }

    /// <summary>Removes junction nodes that join fewer than two lines; their line goes on directly.</summary>
    public GatherTree Normalize(int pads)
    {
        var parent = (int[])Parent.Clone();
        var alive = Enumerable.Repeat(true, Count).ToArray();
        for (bool changed = true; changed;)
        {
            changed = false;
            var degree = new int[Count];
            for (int i = 0; i < Count; i++) if (alive[i] && parent[i] >= 0) degree[parent[i]]++;
            for (int i = 0; i < Count; i++)
            {
                if (!alive[i] || Terminal[i] < pads || degree[i] >= 2) continue;
                alive[i] = false; changed = true;
                for (int c = 0; c < Count; c++) if (alive[c] && parent[c] == i) parent[c] = parent[i];
                break;
            }
        }
        if (alive.All(a => a)) return this;
        var index = new int[Count];
        int next = 0;
        for (int i = 0; i < Count; i++) index[i] = alive[i] ? next++ : -1;
        var terminals = new int[next];
        var parents = new int[next];
        for (int i = 0; i < Count; i++)
        {
            if (!alive[i]) continue;
            terminals[index[i]] = Terminal[i];
            parents[index[i]] = parent[i] < 0 ? -1 : index[parent[i]];
        }
        return new GatherTree(terminals, parents);
    }

    /// <summary>Text that is equal for trees that differ only in node numbering.</summary>
    public string Key()
    {
        var children = Children(out var roots);
        string Write(int node) =>
            Terminal[node] + (children[node].Count == 0 ? "" : "(" + string.Join(",", children[node].Select(Write).Order(StringComparer.Ordinal)) + ")");
        return string.Join(",", roots.Select(Write).Order(StringComparer.Ordinal));
    }

    public static GatherTree Star(Scenario scenario) =>
        new(Enumerable.Range(0, scenario.Pads).ToArray(), Enumerable.Repeat(-1, scenario.Pads).ToArray());

    /// <summary>
    /// Minimum spanning tree over the pads and the site, the common quick start:
    /// edge weight is the civil works plus the pipe a single pad would need.
    /// </summary>
    public static GatherTree Prim(Scenario scenario, GroupTable groups, int site)
    {
        int pads = scenario.Pads, root = scenario.SiteStart + site;
        var parent = new int[pads];
        var done = new bool[pads];
        var best = new double[pads];
        double Weight(int pad, int to)
        {
            double length = scenario.Pairs.Metres(pad, to);
            double rate = groups.OptimisticRate(1 << pad, length);
            if (double.IsInfinity(rate)) rate = scenario.Pipes[^1].PricePerM;
            return scenario.Pairs.Works(pad, to) + rate * length;
        }
        for (int i = 0; i < pads; i++) { parent[i] = -1; best[i] = Weight(i, root); }
        for (int round = 0; round < pads; round++)
        {
            int pick = -1;
            for (int i = 0; i < pads; i++) if (!done[i] && (pick < 0 || best[i] < best[pick])) pick = i;
            done[pick] = true;
            for (int i = 0; i < pads; i++)
            {
                if (done[i]) continue;
                double weight = Weight(i, pick);
                if (weight < best[i]) { best[i] = weight; parent[i] = pick; }
            }
        }
        return new GatherTree(Enumerable.Range(0, pads).ToArray(), parent);
    }
}
