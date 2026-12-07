namespace TopologyPrototype;

/// <summary>
/// Flow relaxation on a mesh of routes. Pads, junction points and the plant sites are nodes,
/// routes between neighbouring nodes are edges. Each edge is a resistor, the pads inject
/// their peak rates and the sites are sinks at zero potential. Node potentials come from one
/// linear system, assembled like the stiffness matrix of a bar structure. After each solution
/// the resistance of an edge is recomputed from its flow: loaded edges conduct better, idle
/// ones die out. A doubled flow costs less than double, so flows merge and trees remain; with
/// several sites the same process also divides the pads between the plants.
/// The outcome depends on the smoothing schedule; it is a starting network, not a proven optimum.
/// </summary>
public sealed class FlowRelaxation
{
    readonly Scenario scenario;
    readonly GroupTable groups;
    readonly int nodes;
    readonly double[] demand;

    /// <summary>Allowance for a real path being longer than the direct route when a pad's head is spread along it.</summary>
    public double Detour { get; init; } = 1.2;
    /// <summary>Share of the newly solved flow taken at each step.</summary>
    public double Damping { get; init; } = 0.5;
    /// <summary>Factor by which the smoothing flow shrinks between stages.</summary>
    public double Cooling { get; init; } = 0.9;
    public int StepsPerStage { get; init; } = 3;
    public int SettlingSteps { get; init; } = 30;
    /// <summary>Number of relaxations per set of sites; all but the first run on randomly disturbed edge prices.</summary>
    public int Runs { get; init; } = 8;
    /// <summary>Edge prices of a disturbed run are multiplied by a factor between e^−Jitter and e^Jitter.</summary>
    public double Jitter { get; init; } = 0.3;

    public FlowRelaxation(Scenario scenario, GroupTable groups)
    {
        this.scenario = scenario; this.groups = groups;
        nodes = scenario.SiteStart;
        demand = new double[nodes];
        for (int pad = 0; pad < scenario.Pads; pad++) demand[pad] = scenario.Pad[pad].Liquid.Max();
    }

    public double DesignGradient(int site) => DesignGradient([site]);

    /// <summary>
    /// Friction gradient the pipes are sized for, Pa/m: the head the tightest pad can spend
    /// divided by the length of its route to the nearest site.
    /// </summary>
    public double DesignGradient(int[] sites)
    {
        double lowest = double.PositiveInfinity;
        for (int pad = 0; pad < scenario.Pads; pad++)
        {
            int site = sites.MinBy(s => scenario.Pairs.Metres(pad, scenario.SiteStart + s));
            double head = groups.PadHeadCap[pad] - groups.SiteHead[site];
            lowest = Math.Min(lowest, head / (Detour * scenario.Pairs.Metres(pad, scenario.SiteStart + site)));
        }
        return Math.Max(lowest, 1);
    }

    /// <summary>Runs all relaxations for the site and returns the tree that is cheapest after exact sizing.</summary>
    public GatherTree Best(int site, TreeEvaluator evaluator) => Best([site], tree => evaluator.Evaluate(tree, site).Cost);

    /// <summary>Runs all relaxations for the sites and returns the network with the lowest price.</summary>
    public GatherTree Best(int[] sites, Func<GatherTree, double> price)
    {
        var trees = Trees(sites);
        var costs = new double[trees.Length];
        Parallel.For(0, trees.Length, run => costs[run] = price(trees[run]));
        int best = 0;
        for (int run = 1; run < trees.Length; run++) if (costs[run] < costs[best]) best = run;
        return trees[best];
    }

    /// <summary>Networks of all relaxations for the sites. Run 0 uses the true edge prices, other runs disturbed ones.</summary>
    public GatherTree[] Trees(int[] sites)
    {
        var mesh = new Mesh(this, sites);
        var trees = new GatherTree[Runs];
        Parallel.For(0, Runs, run => trees[run] = mesh.Relax(run));
        return trees;
    }

    public GatherTree Solve(int site, int run = 0) => new Mesh(this, [site]).Relax(run);
    public GatherTree Solve(int[] sites, int run = 0) => new Mesh(this, sites).Relax(run);

    /// <summary>The routes kept for one set of sites and the layout of the linear system on them.</summary>
    sealed class Mesh
    {
        readonly FlowRelaxation owner;
        readonly Scenario scenario;
        readonly int[] sites, from, to, place, first, rowStart;
        readonly int nodes, edges;
        readonly double[] metres, price;
        readonly RateCurve curve;

        int Terminal(int node) => node < nodes ? node : scenario.SiteStart + sites[node - nodes];

        public Mesh(FlowRelaxation owner, int[] sites)
        {
            this.owner = owner; this.sites = sites;
            scenario = owner.scenario; nodes = owner.nodes;
            curve = new RateCurve(scenario, owner.DesignGradient(sites));
            int all = nodes + sites.Length;

            // The mesh keeps a route only if no third node lies "between" its ends (Gabriel graph in
            // route prices). It contains the minimum spanning tree, so it is connected, and it has no
            // long direct edges: flows of neighbouring pads have to share edges on the way to a sink.
            var weight = new double[all, all];
            for (int a = 0; a < all; a++)
            for (int b = 0; b < all; b++)
                weight[a, b] = scenario.Pairs.Works(Terminal(a), Terminal(b)) + scenario.Settings.ReferenceRate * scenario.Pairs.Metres(Terminal(a), Terminal(b));
            var fromList = new List<int>();
            var toList = new List<int>();
            for (int a = 0; a < nodes; a++)
            for (int b = a + 1; b < all; b++)
            {
                double direct = weight[a, b];
                bool keep = true;
                for (int c = 0; c < all && keep; c++)
                {
                    if (c == a || c == b) continue;
                    double one = weight[a, c], other = weight[c, b];
                    keep = one * one + other * other >= direct * direct;
                }
                if (keep) { fromList.Add(a); toList.Add(b); }
            }
            from = fromList.ToArray(); to = toList.ToArray(); edges = from.Length;
            metres = new double[edges]; price = new double[edges];
            for (int e = 0; e < edges; e++)
            {
                metres[e] = scenario.Pairs.Metres(Terminal(from[e]), Terminal(to[e]));
                price[e] = scenario.Pairs.Works(Terminal(from[e]), Terminal(to[e]));
            }

            // Unknowns are numbered so that neighbours get close numbers (reverse Cuthill–McKee);
            // each row of the matrix is then stored from its first non-zero to the diagonal.
            var adjacent = Enumerable.Range(0, nodes).Select(_ => new List<int>()).ToArray();
            for (int e = 0; e < edges; e++)
                if (to[e] < nodes) { adjacent[from[e]].Add(to[e]); adjacent[to[e]].Add(from[e]); }
            var sequence = new List<int>(nodes);
            var visited = new bool[nodes];
            foreach (int start in Enumerable.Range(0, nodes).OrderBy(v => adjacent[v].Count))
            {
                if (visited[start]) continue;
                visited[start] = true;
                var queue = new Queue<int>();
                queue.Enqueue(start);
                while (queue.Count > 0)
                {
                    int v = queue.Dequeue();
                    sequence.Add(v);
                    foreach (int w in adjacent[v].OrderBy(w => adjacent[w].Count))
                        if (!visited[w]) { visited[w] = true; queue.Enqueue(w); }
                }
            }
            sequence.Reverse();
            place = new int[nodes];
            for (int i = 0; i < nodes; i++) place[sequence[i]] = i;
            first = Enumerable.Range(0, nodes).ToArray();
            for (int e = 0; e < edges; e++)
            {
                if (to[e] >= nodes) continue;
                int low = Math.Min(place[from[e]], place[to[e]]), high = Math.Max(place[from[e]], place[to[e]]);
                first[high] = Math.Min(first[high], low);
            }
            rowStart = new int[nodes + 1];
            for (int i = 0; i < nodes; i++) rowStart[i + 1] = rowStart[i] + i - first[i] + 1;
        }

        public GatherTree Relax(int run)
        {
            int pads = scenario.Pads;
            var demand = owner.demand;
            double fee = scenario.Settings.JunctionFee;
            double total = demand.Sum(), smallest = demand.Where(d => d > 0).DefaultIfEmpty(1).Min();
            var length = new double[edges];
            var works = new double[edges];
            var flow = new double[edges];
            var conductance = new double[edges];
            var random = new Random(run);
            for (int e = 0; e < edges; e++)
            {
                double factor = run == 0 ? 1 : Math.Exp(owner.Jitter * (random.NextDouble() * 2 - 1));
                length[e] = factor * metres[e];
                works[e] = factor * price[e];
            }

            var matrix = new double[rowStart[nodes]];
            var right = new double[nodes];
            var potential = new double[nodes + sites.Length];

            // The price of an edge is a fixed part (works, the smallest pipe, the junction fee) that
            // appears as soon as any flow does, plus a part that grows with the flow. The fixed part is
            // smoothed to fixed·q²/(q²+s²). As a function of q² the smoothed price is concave, so its
            // tangent is a quadratic lying above it; the resistance below is the slope of that
            // tangent, and solving the resistor network minimises the tangent quadratic.
            void Step(double smoothing, double share)
            {
                Array.Clear(matrix);
                for (int e = 0; e < edges; e++)
                {
                    double q = Math.Abs(flow[e]), squared = q * q + smoothing * smoothing;
                    int tail = flow[e] >= 0 ? from[e] : to[e];
                    double fixedPart = works[e] + length[e] * curve.Rate(0) + (tail >= pads && tail < nodes ? fee : 0);
                    double resistance = fixedPart * smoothing * smoothing / (squared * squared)
                        + length[e] * curve.Slope(q) / (2 * Math.Sqrt(squared));
                    double g = conductance[e] = 1 / resistance;
                    int a = place[from[e]];
                    matrix[rowStart[a + 1] - 1] += g;
                    if (to[e] >= nodes) continue;
                    int b = place[to[e]];
                    matrix[rowStart[b + 1] - 1] += g;
                    int high = Math.Max(a, b), low = Math.Min(a, b);
                    matrix[rowStart[high] + low - first[high]] -= g;
                }
                for (int v = 0; v < nodes; v++) right[place[v]] = demand[v];
                Cholesky(matrix, right);
                for (int v = 0; v < nodes; v++) potential[v] = right[place[v]];
                for (int e = 0; e < edges; e++)
                    flow[e] = (1 - share) * flow[e] + share * conductance[e] * (potential[from[e]] - potential[to[e]]);
            }

            // With a large smoothing flow the price is nearly quadratic and the flow spreads like
            // current. As the smoothing shrinks, first the trunks and then the branches settle.
            double floor = 1e-3 * smallest, smoothing = total;
            Step(smoothing, 1);
            while (true)
            {
                for (int i = 0; i < owner.StepsPerStage; i++) Step(smoothing, owner.Damping);
                if (smoothing <= floor) break;
                smoothing = Math.Max(floor, smoothing * owner.Cooling);
            }
            for (int i = 0; i < owner.SettlingSteps; i++) Step(floor, owner.Damping);

            // Each node sends everything along its strongest outgoing edge. Potentials fall along
            // such edges, so the choice cannot form a loop.
            var next = new int[nodes];
            var strongest = new double[nodes];
            for (int v = 0; v < nodes; v++)
                next[v] = nodes + Enumerable.Range(0, sites.Length).MinBy(k => scenario.Pairs.Metres(v, scenario.SiteStart + sites[k]));
            for (int e = 0; e < edges; e++)
            {
                double q = conductance[e] * (potential[from[e]] - potential[to[e]]);
                int a = q >= 0 ? from[e] : to[e], b = q >= 0 ? to[e] : from[e];
                if (a >= nodes || Math.Abs(q) <= strongest[a]) continue;
                strongest[a] = Math.Abs(q); next[a] = b;
            }

            var index = new int[nodes];
            Array.Fill(index, -1);
            var terminals = new List<int>();
            for (int pad = 0; pad < pads; pad++) { index[pad] = pad; terminals.Add(pad); }
            for (int pad = 0; pad < pads; pad++)
                for (int at = next[pad]; at < nodes && index[at] < 0; at = next[at]) { index[at] = terminals.Count; terminals.Add(at); }
            var parents = terminals.Select(t => next[t] >= nodes ? nodes - 1 - next[t] : index[next[t]]).ToArray();
            // Junction points passed by a single line drop out; the line then takes the direct route.
            return new GatherTree(terminals.ToArray(), parents).Normalize(pads);
        }

        /// <summary>Solves the symmetric positive definite system in place; the answer replaces <paramref name="b"/>.</summary>
        void Cholesky(double[] a, double[] b)
        {
            int n = nodes;
            for (int i = 0; i < n; i++)
            {
                int row = rowStart[i] - first[i];
                double diagonal = a[row + i];
                for (int j = first[i]; j < i; j++)
                {
                    int other = rowStart[j] - first[j];
                    double v = a[row + j];
                    for (int k = Math.Max(first[i], first[j]); k < j; k++) v -= a[row + k] * a[other + k];
                    v /= a[other + j];
                    a[row + j] = v;
                    diagonal -= v * v;
                }
                a[row + i] = Math.Sqrt(diagonal);
            }
            for (int i = 0; i < n; i++)
            {
                int row = rowStart[i] - first[i];
                double v = b[i];
                for (int k = first[i]; k < i; k++) v -= a[row + k] * b[k];
                b[i] = v / a[row + i];
            }
            for (int i = n - 1; i >= 0; i--)
            {
                int row = rowStart[i] - first[i];
                double v = b[i] /= a[row + i];
                for (int k = first[i]; k < i; k++) b[k] -= a[row + k] * v;
            }
        }
    }

    /// <summary>
    /// Pipe price per metre as a continuous function of the flow: each catalogue pipe is placed
    /// at the largest flow it carries within the velocity limit and the design gradient, and the
    /// price is interpolated between neighbours.
    /// </summary>
    sealed class RateCurve
    {
        readonly List<double> limit = [], price = [];

        public RateCurve(Scenario scenario, double gradient)
        {
            var s = scenario.Settings;
            foreach (var pipe in scenario.Pipes)
            {
                double d = pipe.InnerDiameterM;
                double capacity = s.MaxVelocity * Math.PI * d * d / 4 * 86400;
                if (Hydraulics.Gradient(capacity, d, s) > gradient)
                {
                    double low = 0;
                    for (int i = 0; i < 50; i++)
                    {
                        double middle = (low + capacity) / 2;
                        if (Hydraulics.Gradient(middle, d, s) > gradient) capacity = middle; else low = middle;
                    }
                }
                if (limit.Count > 0 && capacity <= limit[^1]) continue;
                limit.Add(capacity); price.Add(pipe.PricePerM);
            }
        }

        int Segment(double flow)
        {
            int k = 1;
            while (k < limit.Count - 1 && flow > limit[k]) k++;
            return k;
        }

        /// <summary>Price per metre; flows beyond the largest pipe continue the last segment.</summary>
        public double Rate(double flow)
        {
            if (flow <= limit[0]) return price[0];
            if (limit.Count == 1) return price[0] * flow / limit[0];
            int k = Segment(flow);
            return price[k - 1] + (price[k] - price[k - 1]) * (flow - limit[k - 1]) / (limit[k] - limit[k - 1]);
        }

        /// <summary>
        /// Growth of the price with the flow. Below the capacity of the smallest pipe the price
        /// does not grow; the slope is faded in there so that the resistance stays positive.
        /// </summary>
        public double Slope(double flow)
        {
            if (limit.Count == 1) return price[0] / limit[0];
            int k = Segment(flow);
            double slope = (price[k] - price[k - 1]) / (limit[k] - limit[k - 1]);
            return flow <= limit[0] ? slope * flow / limit[0] : slope;
        }
    }
}
