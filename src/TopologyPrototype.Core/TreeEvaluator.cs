namespace TopologyPrototype;

/// <summary>Result of sizing one tree. <see cref="Pipes"/> and <see cref="Masks"/> are indexed by tree node.</summary>
public sealed record Evaluation(bool Feasible, double Cost, int[] Pipes, int[] Masks, bool Complete);

/// <summary>
/// Exact check of a given tree: picks the cheapest catalogue pipe for every edge so that
/// in every month the pads stay within their pressure limit, velocities stay within the
/// limit and pressure along the real ground profile never falls below the minimum.
/// </summary>
public sealed class TreeEvaluator
{
    readonly Scenario scenario;
    readonly GroupTable groups;
    readonly Settings settings;
    readonly double[][][] gradient;
    readonly Dictionary<(int From, int To), (double Reach, double Lift)[]> crests = [];
    readonly Dictionary<(int Site, string Key), Evaluation> cache = [];

    public bool CheckProfile { get; init; } = true;
    public long TrialLimit { get; init; } = 3_000_000;
    /// <summary>Number of trees sized from scratch (repeats are answered from memory).</summary>
    public int Sized { get; private set; }

    public TreeEvaluator(Scenario scenario, GroupTable groups)
    {
        this.scenario = scenario; this.groups = groups; settings = scenario.Settings;
        int masks = 1 << scenario.Pads;
        gradient = new double[masks][][];
        Parallel.For(1, masks, mask =>
        {
            var flow = groups.Flow(mask);
            gradient[mask] = scenario.Pipes
                .Select(p => flow.Select(q => Hydraulics.Gradient(q, p.InnerDiameterM, settings)).ToArray()).ToArray();
        });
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

    /// <summary>
    /// Price that no pipe choice can beat for this tree: civil works, junction fees and, per edge,
    /// the cheapest pipe that passes the conditions every single edge must satisfy on its own.
    /// </summary>
    public double LowerEstimate(GatherTree tree, int site)
    {
        var masks = Masks(tree, scenario.Pads);
        var hasChild = new bool[tree.Count];
        for (int i = 0; i < tree.Count; i++) if (tree.Parent[i] >= 0) hasChild[tree.Parent[i]] = true;
        double sum = 0;
        for (int i = 0; i < tree.Count; i++)
        {
            int to = tree.Parent[i] < 0 ? scenario.SiteStart + site : tree.Terminal[tree.Parent[i]];
            double length = scenario.Pairs.Metres(tree.Terminal[i], to);
            sum += scenario.Pairs.Works(tree.Terminal[i], to) + groups.OptimisticRate(masks[i], length) * length;
            if (hasChild[i]) sum += settings.JunctionFee;
        }
        return sum;
    }

    /// <summary>
    /// Points of the route that can limit pressure, seen from the receiving end: the distance to
    /// that end and the height above it. Only successive record heights matter.
    /// </summary>
    (double Reach, double Lift)[] Crests(int from, int to)
    {
        if (crests.TryGetValue((from, to), out var made)) return made;
        var profile = scenario.Pairs.Profile(from, to);
        var list = new List<(double, double)>();
        double length = profile.Length, top = double.NegativeInfinity;
        for (int i = profile.Distance.Length - 1; i >= 0; i--)
        {
            if (profile.Height[i] <= top) continue;
            top = profile.Height[i];
            list.Add((length - profile.Distance[i], settings.HeadPerMetre * top));
        }
        return crests[(from, to)] = list.ToArray();
    }

    public Evaluation Evaluate(GatherTree tree, int site, bool fixedPipes = false)
    {
        string? key = fixedPipes ? null : tree.Key();
        if (key != null && cache.TryGetValue((site, key), out var known)) return known;
        var result = new Sizing(this, tree, site, fixedPipes).Run();
        Sized++;
        if (key != null) cache[(site, key)] = result;
        return result;
    }

    sealed class Sizing
    {
        readonly TreeEvaluator owner;
        readonly GatherTree tree;
        readonly bool fixedPipes;
        readonly int months, pipeCount;
        readonly int[] order, position, size, masks, target;
        readonly List<int>[] children;
        readonly List<int> roots;
        readonly double[] length, works, floor, fee;
        readonly double[][] head;
        readonly int[] choice;
        readonly int[][] saved;
        readonly double[] siteHead;
        long trials;

        public Sizing(TreeEvaluator owner, GatherTree tree, int site, bool fixedPipes)
        {
            this.owner = owner; this.tree = tree; this.fixedPipes = fixedPipes;
            var scenario = owner.scenario;
            months = scenario.Months; pipeCount = scenario.Pipes.Length;
            int n = tree.Count;
            children = tree.Children(out roots);
            masks = Masks(tree, scenario.Pads);
            order = new int[n]; position = new int[n]; size = new int[n]; target = new int[n];
            length = new double[n]; works = new double[n]; floor = new double[n]; fee = new double[n];
            head = Enumerable.Range(0, n).Select(_ => new double[months]).ToArray();
            choice = new int[n];
            saved = new int[n][];
            siteHead = Enumerable.Repeat(owner.groups.SiteHead[site], months).ToArray();
            int next = 0;
            void Visit(int node)
            {
                position[node] = next; order[next++] = node;
                target[node] = tree.Parent[node] < 0 ? scenario.SiteStart + site : tree.Terminal[tree.Parent[node]];
                length[node] = scenario.Pairs.Metres(tree.Terminal[node], target[node]);
                works[node] = scenario.Pairs.Works(tree.Terminal[node], target[node]);
                fee[node] = children[node].Count > 0 ? scenario.Settings.JunctionFee : 0;
                floor[node] = works[node] + fee[node] + owner.groups.OptimisticRate(masks[node], length[node]) * length[node];
                foreach (int c in children[node]) { Visit(c); floor[node] += floor[c]; }
                size[node] = next - position[node];
                saved[node] = new int[size[node]];
            }
            foreach (int r in roots) Visit(r);
        }

        public Evaluation Run()
        {
            double total = 0;
            foreach (int r in roots)
            {
                total += Best(r, siteHead, double.PositiveInfinity);
                if (double.IsPositiveInfinity(total)) break;
            }
            var pipes = new int[tree.Count];
            for (int i = 0; i < tree.Count; i++) pipes[i] = choice[position[i]];
            bool feasible = double.IsFinite(total);
            return new(feasible, total, feasible ? pipes : [], masks, trials <= owner.TrialLimit);
        }

        /// <summary>Cheapest sizing of the subtree hanging on <paramref name="node"/> if it must cost less than <paramref name="limit"/>.</summary>
        double Best(int node, double[] below, double limit)
        {
            var scenario = owner.scenario;
            int mask = masks[node];
            double best = double.PositiveInfinity, bound = limit;
            double restFloor = floor[node] - works[node] - fee[node]
                - owner.groups.OptimisticRate(mask, length[node]) * length[node];
            var flow = owner.groups.Flow(mask);
            var cap = owner.groups.HeadCap(mask);
            var crests = owner.CheckProfile ? owner.Crests(tree.Terminal[node], target[node]) : null;
            var here = head[node];
            double floorPressure = owner.settings.MinProfilePa;
            int first = fixedPipes ? tree.Pipe![node] : 0, last = fixedPipes ? first : pipeCount - 1;
            for (int d = first; d <= last; d++)
            {
                if (!owner.groups.VelocityOk(mask, d)) continue;
                double own = works[node] + fee[node] + scenario.Pipes[d].PricePerM * length[node];
                if (own + restFloor >= bound) break;
                if (++trials > owner.TrialLimit) break;
                var grad = owner.gradient[mask][d];
                bool ok = true;
                for (int m = 0; m < months && ok; m++)
                {
                    here[m] = below[m] + grad[m] * length[node];
                    if (here[m] > cap[m] + 1) ok = false;
                    else if (crests != null && flow[m] > 0)
                        foreach (var (reach, lift) in crests)
                            if (below[m] + grad[m] * reach - lift < floorPressure - 1) { ok = false; break; }
                }
                if (!ok) continue;
                double total = own, pending = restFloor;
                foreach (int c in children[node])
                {
                    pending -= floor[c];
                    total += Best(c, here, bound - total - pending);
                    if (double.IsPositiveInfinity(total)) break;
                }
                if (total >= bound) continue;
                best = bound = total;
                choice[position[node]] = d;
                Array.Copy(choice, position[node], saved[node], 0, size[node]);
            }
            if (double.IsFinite(best)) Array.Copy(saved[node], 0, choice, position[node], size[node]);
            return best;
        }
    }
}
