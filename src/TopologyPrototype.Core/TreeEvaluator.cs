using System.Collections.Concurrent;

namespace TopologyPrototype;

/// <summary>Result of sizing one network. <see cref="Pipes"/> and <see cref="Masks"/> are indexed by tree node.</summary>
public sealed record Evaluation(bool Feasible, double Cost, int[] Pipes, int[] Masks, bool Complete);

/// <summary>
/// Exact check of a given network: picks the cheapest catalogue pipe for every edge so that
/// in every month the pads stay within their pressure limit, velocities stay within the
/// limit and pressure along the real ground profile never falls below the minimum.
/// Lines that enter a plant separately do not affect each other, so each is sized on its own
/// and remembered. Safe for parallel use.
/// </summary>
public sealed class TreeEvaluator
{
    const int CacheLimit = 400_000;

    readonly Scenario scenario;
    readonly GroupTable groups;
    readonly Settings settings;
    readonly ConcurrentDictionary<(int From, int To), (double Reach, double Lift)[]> crests = new();
    readonly ConcurrentDictionary<(int Site, string Key), Branch> cache = new();
    int sized, incomplete;

    sealed record Branch(double Cost, int[] Pipes, bool Complete);

    public bool CheckProfile { get; init; } = true;
    public long TrialLimit { get; init; } = 3_000_000;
    /// <summary>Number of lines sized from scratch (repeats are answered from memory).</summary>
    public int Sized => sized;
    /// <summary>Number of sizings stopped by <see cref="TrialLimit"/>; their result may be not the cheapest.</summary>
    public int Incomplete => incomplete;

    public TreeEvaluator(Scenario scenario, GroupTable groups)
    {
        this.scenario = scenario; this.groups = groups; settings = scenario.Settings;
    }

    public static int[] Masks(GatherTree tree, int pads)
    {
        var masks = new int[tree.Count];
        var children = tree.Children(out var roots);
        int Fill(int node)
        {
            int mask = tree.Terminal[node] < pads ? 1 << tree.Terminal[node] : 0;
            foreach (int c in children[node]) mask |= Fill(c);
            return masks[node] = mask;
        }
        foreach (int r in roots) Fill(r);
        return masks;
    }

    int Target(GatherTree tree, int[] sites, int node) =>
        tree.Parent[node] < 0 ? scenario.SiteStart + sites[-1 - tree.Parent[node]] : tree.Terminal[tree.Parent[node]];

    public double LowerEstimate(GatherTree tree, int site) => LowerEstimate(tree, [site], out _);

    /// <summary>
    /// Price that no pipe choice can beat for this network: civil works, junction fees and, per edge,
    /// the cheapest pipe that passes the conditions every single edge must satisfy on its own.
    /// </summary>
    public double LowerEstimate(GatherTree tree, int[] sites, out int[] masks)
    {
        masks = Masks(tree, scenario.Pads);
        var hasChild = new bool[tree.Count];
        for (int i = 0; i < tree.Count; i++) if (tree.Parent[i] >= 0) hasChild[tree.Parent[i]] = true;
        double sum = 0;
        for (int i = 0; i < tree.Count; i++)
        {
            int to = Target(tree, sites, i);
            double length = scenario.Pairs.Metres(tree.Terminal[i], to);
            sum += scenario.Pairs.Works(tree.Terminal[i], to) + groups.OptimisticRate(masks[i], length) * length;
            if (hasChild[i]) sum += settings.JunctionFee;
        }
        return sum;
    }

    /// <summary>Largest monthly head at every node of a sized network, Pa.</summary>
    public double[] PeakHeads(GatherTree tree, int[] sites, Evaluation evaluation)
    {
        var children = tree.Children(out var roots);
        var peak = new double[tree.Count];
        void Visit(int node, double[] below)
        {
            var gradient = groups.Months(evaluation.Masks[node]).Gradient[evaluation.Pipes[node]];
            double length = scenario.Pairs.Metres(tree.Terminal[node], Target(tree, sites, node));
            var here = new double[below.Length];
            for (int m = 0; m < here.Length; m++) here[m] = below[m] + gradient[m] * length;
            peak[node] = here.Max();
            foreach (int c in children[node]) Visit(c, here);
        }
        foreach (int r in roots) Visit(r, Enumerable.Repeat(groups.SiteHead[sites[-1 - tree.Parent[r]]], scenario.Months).ToArray());
        return peak;
    }

    /// <summary>
    /// Points of the route that can limit pressure, seen from the receiving end: the distance to
    /// that end and the height above it. Only successive record heights matter.
    /// </summary>
    (double Reach, double Lift)[] Crests(int from, int to) => crests.GetOrAdd((from, to), pair =>
    {
        var profile = scenario.Pairs.Profile(pair.From, pair.To);
        var list = new List<(double, double)>();
        double length = profile.Length, top = double.NegativeInfinity;
        for (int i = profile.Distance.Length - 1; i >= 0; i--)
        {
            if (profile.Height[i] <= top) continue;
            top = profile.Height[i];
            list.Add((length - profile.Distance[i], settings.HeadPerMetre * top));
        }
        return list.ToArray();
    });

    public Evaluation Evaluate(GatherTree tree, int site, bool fixedPipes = false) => Evaluate(tree, [site], fixedPipes);

    public Evaluation Evaluate(GatherTree tree, int[] sites, bool fixedPipes = false)
    {
        var children = tree.Children(out var roots);
        var masks = Masks(tree, scenario.Pads);
        var keys = new string[tree.Count];
        string Write(int node)
        {
            var list = children[node];
            if (list.Count == 0) return keys[node] = tree.Terminal[node].ToString();
            foreach (int c in list) Write(c);
            list.Sort((a, b) => string.CompareOrdinal(keys[a], keys[b]));
            return keys[node] = tree.Terminal[node] + "(" + string.Join(",", list.Select(c => keys[c])) + ")";
        }
        var pipes = new int[tree.Count];
        var order = new List<int>(tree.Count);
        void Visit(int node)
        {
            order.Add(node);
            foreach (int c in children[node]) Visit(c);
        }
        double cost = 0;
        bool complete = true;
        foreach (int root in roots)
        {
            int site = sites[-1 - tree.Parent[root]];
            string key = Write(root);
            order.Clear();
            Visit(root);
            if (fixedPipes || !cache.TryGetValue((site, key), out var branch))
            {
                branch = new Sizing(this, tree, children, masks, order, site, fixedPipes).Run();
                Interlocked.Increment(ref sized);
                if (!branch.Complete) Interlocked.Increment(ref incomplete);
                if (!fixedPipes)
                {
                    if (cache.Count > CacheLimit) cache.Clear();
                    cache[(site, key)] = branch;
                }
            }
            complete &= branch.Complete;
            if (double.IsInfinity(branch.Cost)) return new(false, double.PositiveInfinity, [], masks, complete);
            cost += branch.Cost;
            for (int i = 0; i < order.Count; i++) pipes[order[i]] = branch.Pipes[i];
        }
        return new(true, cost, pipes, masks, complete);
    }

    /// <summary>Sizing of one line into a plant. Nodes are numbered in depth-first order.</summary>
    sealed class Sizing
    {
        readonly TreeEvaluator owner;
        readonly bool fixedPipes;
        readonly int months, pipeCount, count;
        readonly int[] size, given;
        readonly int[][] kids;
        readonly double[] length, works, fee, floor, rest;
        readonly double[][] head, headLimit;
        readonly GroupMonths[] data;
        readonly GroupFacts[] facts;
        readonly (double Reach, double Lift)[]?[] crests;
        readonly int[] choice;
        readonly int[][] saved;
        readonly double[] siteHead;
        long trials;

        public Sizing(TreeEvaluator owner, GatherTree tree, List<int>[] children, int[] masks, List<int> order, int site, bool fixedPipes)
        {
            this.owner = owner; this.fixedPipes = fixedPipes;
            var scenario = owner.scenario;
            months = scenario.Months; pipeCount = scenario.Pipes.Length;
            int n = count = order.Count;
            var position = new Dictionary<int, int>(n);
            for (int i = 0; i < n; i++) position[order[i]] = i;
            size = new int[n]; given = new int[n]; kids = new int[n][];
            length = new double[n]; works = new double[n]; fee = new double[n]; floor = new double[n]; rest = new double[n];
            head = new double[n][]; headLimit = new double[n][];
            data = new GroupMonths[n]; facts = new GroupFacts[n];
            crests = new (double, double)[]?[n];
            choice = new int[n]; saved = new int[n][];
            siteHead = Enumerable.Repeat(owner.groups.SiteHead[site], months).ToArray();
            for (int p = n - 1; p >= 0; p--)
            {
                int node = order[p], terminal = tree.Terminal[node];
                int target = tree.Parent[node] < 0 ? scenario.SiteStart + site : tree.Terminal[tree.Parent[node]];
                kids[p] = children[node].Select(c => position[c]).ToArray();
                length[p] = scenario.Pairs.Metres(terminal, target);
                works[p] = scenario.Pairs.Works(terminal, target);
                fee[p] = kids[p].Length > 0 ? scenario.Settings.JunctionFee : 0;
                data[p] = owner.groups.Months(masks[node]);
                facts[p] = owner.groups.Facts(masks[node]);
                if (fixedPipes) given[p] = tree.Pipe![node];
                if (owner.CheckProfile) crests[p] = owner.Crests(terminal, target);
                head[p] = new double[months];
                size[p] = 1;
                foreach (int c in kids[p]) { rest[p] += floor[c]; size[p] += size[c]; }
                floor[p] = works[p] + fee[p] + owner.groups.OptimisticRate(masks[node], length[p]) * length[p] + rest[p];
                saved[p] = new int[size[p]];

                // The head here may not exceed what the pads above can still reach with the
                // largest pipes all the way.
                var limit = headLimit[p] = new double[months];
                bool pad = terminal < scenario.Pads;
                for (int m = 0; m < months; m++)
                    limit[m] = pad && scenario.Pad[terminal].Liquid[m] > 0 ? owner.groups.PadHeadCap[terminal] : double.PositiveInfinity;
                foreach (int c in kids[p])
                {
                    var least = data[c].Gradient[fixedPipes ? given[c] : pipeCount - 1];
                    for (int m = 0; m < months; m++) limit[m] = Math.Min(limit[m], headLimit[c][m] - least[m] * length[c]);
                }
            }
        }

        public Branch Run()
        {
            double total = Best(0, siteHead, double.PositiveInfinity);
            return new(total, double.IsFinite(total) ? choice : [], trials <= owner.TrialLimit);
        }

        /// <summary>Cheapest sizing of the part hanging on the node if it must cost less than <paramref name="limit"/>.</summary>
        double Best(int p, double[] below, double limit)
        {
            if (double.IsInfinity(floor[p])) return double.PositiveInfinity;
            var pipes = owner.scenario.Pipes;
            double best = double.PositiveInfinity, bound = limit;
            var flow = data[p].Flow;
            var cap = headLimit[p];
            var crest = crests[p];
            var here = head[p];
            double floorPressure = owner.settings.MinProfilePa, run = length[p];
            int first = fixedPipes ? given[p] : 0, last = fixedPipes ? first : pipeCount - 1;
            for (int d = first; d <= last; d++)
            {
                if (!facts[p].VelocityOk[d]) continue;
                double own = works[p] + fee[p] + pipes[d].PricePerM * run;
                if (own + rest[p] >= bound) break;
                if (++trials > owner.TrialLimit) break;
                var grad = data[p].Gradient[d];
                bool ok = true;
                for (int m = 0; m < months && ok; m++)
                {
                    here[m] = below[m] + grad[m] * run;
                    if (here[m] > cap[m] + 1) ok = false;
                    else if (crest != null && flow[m] > 0)
                        foreach (var (reach, lift) in crest)
                            if (below[m] + grad[m] * reach - lift < floorPressure - 1) { ok = false; break; }
                }
                if (!ok) continue;
                double total = own, pending = rest[p];
                foreach (int c in kids[p])
                {
                    pending -= floor[c];
                    total += Best(c, here, bound - total - pending);
                    if (double.IsPositiveInfinity(total)) break;
                }
                if (total >= bound) continue;
                best = bound = total;
                choice[p] = d;
                Array.Copy(choice, p, saved[p], 0, size[p]);
            }
            if (double.IsFinite(best)) Array.Copy(saved[p], 0, choice, p, size[p]);
            return best;
        }
    }
}
