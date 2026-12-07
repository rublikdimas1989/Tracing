using System.Numerics;

namespace TopologyPrototype;

/// <summary>
/// Cheapest gathering tree for every group of pads delivered to every terminal at every
/// head level. One table prices all candidate plant sites. Rows are all 2^pads − 1 groups,
/// so within its rate model the result is exact, not a heuristic.
/// </summary>
public sealed class TopologyTable
{
    readonly Scenario scenario;
    readonly IRateModel model;
    readonly int pads, n, k, sourceEnd;
    readonly double fee;
    readonly double[][] cost;
    readonly short[][] join;
    readonly sbyte[][] fromLevel, pipe;
    readonly int[][] split;

    public TimeSpan Elapsed { get; }

    public TopologyTable(Scenario scenario, IRateModel model)
    {
        this.scenario = scenario; this.model = model;
        pads = scenario.Pads; n = scenario.GatheringTerminals; k = model.Levels; sourceEnd = scenario.SiteStart;
        fee = scenario.Settings.JunctionFee;
        int masks = 1 << pads;
        cost = new double[masks][]; join = new short[masks][]; fromLevel = new sbyte[masks][];
        pipe = new sbyte[masks][]; split = new int[masks][];
        var clock = System.Diagnostics.Stopwatch.StartNew();
        foreach (var size in Enumerable.Range(1, masks - 1).GroupBy(mask => BitOperations.PopCount((uint)mask)).OrderBy(g => g.Key))
            Parallel.ForEach(size, Solve);
        Elapsed = clock.Elapsed;
    }

    public int Levels => k;
    public double Cost(int mask, int level, int terminal) => cost[mask][level * n + terminal];
    /// <summary>Price of gathering all pads at the site.</summary>
    public double SiteCost(int site) => Cost(scenario.FullMask, model.RootLevel(site), scenario.SiteStart + site);

    void Solve(int mask)
    {
        int total = k * n;
        bool leaf = BitOperations.IsPow2(mask);
        var merge = new double[total];
        var left = new int[total];
        Array.Fill(merge, double.PositiveInfinity);
        if (leaf)
        {
            int pad = BitOperations.TrailingZeroCount(mask);
            for (int l = 0; l < k; l++) if (model.LeafAllowed(pad, l)) merge[l * n + pad] = 0;
        }
        else
        {
            int low = mask & -mask;
            for (int sub = (mask - 1) & mask; sub > 0; sub = (sub - 1) & mask)
            {
                if ((sub & low) == 0) continue;
                double[] first = cost[sub], second = cost[mask ^ sub];
                for (int i = 0; i < total; i++)
                {
                    double sum = first[i] + second[i];
                    if (sum < merge[i]) { merge[i] = sum; left[i] = sub; }
                }
            }
            // Two lines can only join at a pad that belongs to the group itself.
            for (int pad = 0; pad < pads; pad++)
                if ((mask & 1 << pad) == 0)
                    for (int l = 0; l < k; l++) merge[l * n + pad] = double.PositiveInfinity;
        }

        var best = new double[total];
        var from = new short[total];
        var level = new sbyte[total];
        var tube = new sbyte[total];
        var offers = Enumerable.Range(0, k).Select(drop => drop >= model.MinLevelDrop ? model.Offers(mask, drop) : []).ToArray();
        var works = new double[n];
        var metres = new double[n];
        for (int po = k - 1; po >= 0; po--)
        {
            int row = po * n;
            for (int v = 0; v < n; v++)
            {
                best[row + v] = merge[row + v]; from[row + v] = (short)v; level[row + v] = (sbyte)po; tube[row + v] = -1;
                if (po + 1 < k && best[row + n + v] < best[row + v])
                {
                    best[row + v] = best[row + n + v]; from[row + v] = from[row + n + v];
                    level[row + v] = level[row + n + v]; tube[row + v] = tube[row + n + v];
                }
            }
            for (int pi = po + model.MinLevelDrop; pi < k; pi++)
            {
                var range = offers[pi - po];
                if (range.Length == 0) continue;
                double floor = range[0].Price, reach = range[^1].MaxLength;
                for (int u = 0; u < sourceEnd; u++)
                {
                    double start = merge[pi * n + u];
                    if (double.IsPositiveInfinity(start)) continue;
                    if (!leaf) start += fee;
                    for (int w = 0; w < n; w++) { works[w] = scenario.Pairs.Works(u, w); metres[w] = scenario.Pairs.Metres(u, w); }
                    for (int w = 0; w < n; w++)
                    {
                        // A line never returns to a pad of its own group.
                        if (w == u || w < pads && (mask & 1 << w) != 0) continue;
                        double length = metres[w];
                        if (length > reach || start + works[w] + floor * length >= best[row + w]) continue;
                        int t = 0;
                        while (range[t].MaxLength < length) t++;
                        double value = start + works[w] + range[t].Price * length;
                        if (value >= best[row + w]) continue;
                        best[row + w] = value; from[row + w] = (short)u; level[row + w] = (sbyte)pi; tube[row + w] = (sbyte)range[t].Pipe;
                    }
                }
            }
        }
        cost[mask] = best; join[mask] = from; fromLevel[mask] = level; pipe[mask] = tube; split[mask] = left;
    }

    /// <summary>Rebuilds the tree behind <see cref="SiteCost"/>, with the pipes the table chose.</summary>
    public GatherTree? Trace(int site)
    {
        int root = scenario.SiteStart + site, rootLevel = model.RootLevel(site);
        if (!double.IsFinite(Cost(scenario.FullMask, rootLevel, root))) return null;
        var terminals = new List<int>();
        var parents = new List<int>();
        var pipes = new List<int>();

        void Arrive(int mask, int l, int at, int node)
        {
            int i = l * n + at, u = join[mask][i], lv = fromLevel[mask][i], d = pipe[mask][i];
            if (d < 0) { Expand(mask, lv, at, node); return; }
            int made = terminals.Count;
            terminals.Add(u); parents.Add(node); pipes.Add(d);
            Expand(mask, lv, u, made);
        }
        void Expand(int mask, int l, int at, int node)
        {
            int sub = split[mask][l * n + at];
            if (sub == 0) return;
            Arrive(sub, l, at, node);
            Arrive(mask ^ sub, l, at, node);
        }
        Arrive(scenario.FullMask, rootLevel, root, -1);
        return new GatherTree(terminals.ToArray(), parents.ToArray(), pipes.ToArray());
    }
}
