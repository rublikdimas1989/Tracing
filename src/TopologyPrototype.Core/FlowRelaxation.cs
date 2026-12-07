namespace TopologyPrototype;

/// <summary>
/// Flow relaxation on a mesh of routes. Pads, junction points and the plant site are nodes,
/// routes between neighbouring nodes are edges. Each edge is a resistor, the pads inject
/// their peak rates and the site is the sink. Node potentials come from one linear system,
/// assembled like the stiffness matrix of a bar structure. After each solution the resistance
/// of an edge is recomputed from its flow: loaded edges conduct better, idle ones die out.
/// A doubled flow costs less than double, so flows merge and a tree remains.
/// The outcome depends on the smoothing schedule; it is a starting tree, not a proven optimum.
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
    /// <summary>Number of relaxations per site; all but the first run on randomly disturbed edge prices.</summary>
    public int Runs { get; init; } = 8;
    /// <summary>Edge prices of a disturbed run are multiplied by a factor between e^−Jitter and e^Jitter.</summary>
    public double Jitter { get; init; } = 0.3;
    /// <summary>Linear systems solved so far.</summary>
    public int Solves { get; private set; }

    public FlowRelaxation(Scenario scenario, GroupTable groups)
    {
        this.scenario = scenario; this.groups = groups;
        nodes = scenario.SiteStart;
        demand = new double[nodes];
        for (int pad = 0; pad < scenario.Pads; pad++) demand[pad] = scenario.Pad[pad].Liquid.Max();
    }

    /// <summary>
    /// Friction gradient the pipes are sized for, Pa/m: the head the tightest pad can spend
    /// divided by the length of its route to the site.
    /// </summary>
    public double DesignGradient(int site)
    {
        int root = scenario.SiteStart + site;
        double lowest = double.PositiveInfinity;
        for (int pad = 0; pad < scenario.Pads; pad++)
        {
            double head = groups.PadHeadCap[pad] - groups.SiteHead[site];
            lowest = Math.Min(lowest, head / (Detour * scenario.Pairs.Metres(pad, root)));
        }
        return Math.Max(lowest, 1);
    }

    /// <summary>Runs all relaxations for the site and returns the tree that is cheapest after exact sizing.</summary>
    public GatherTree Best(int site, TreeEvaluator evaluator)
    {
        GatherTree? best = null;
        double cost = double.PositiveInfinity;
        for (int run = 0; run < Runs; run++)
        {
            var tree = Solve(site, run);
            double value = evaluator.Evaluate(tree, site).Cost;
            if (best == null || value < cost) { best = tree; cost = value; }
        }
        return best!;
    }

    /// <summary>One relaxation. Run 0 uses the true edge prices, other runs disturbed ones.</summary>
    public GatherTree Solve(int site, int run = 0)
    {
        int pads = scenario.Pads, sink = nodes, root = scenario.SiteStart + site;
        int Terminal(int node) => node == sink ? root : node;
        double fee = scenario.Settings.JunctionFee;
        double total = demand.Sum(), smallest = demand.Where(d => d > 0).DefaultIfEmpty(1).Min();
        var curve = new RateCurve(scenario, DesignGradient(site));

        // The mesh keeps a route only if no third node lies "between" its ends (Gabriel graph in
        // route prices). It contains the minimum spanning tree, so it is connected, and it has no
        // long direct edges: flows of neighbouring pads have to share edges on the way to the sink.
        double Weight(int a, int b) =>
            scenario.Pairs.Works(Terminal(a), Terminal(b)) + scenario.Settings.ReferenceRate * scenario.Pairs.Metres(Terminal(a), Terminal(b));
        var from = new List<int>();
        var to = new List<int>();
        for (int a = 0; a <= nodes; a++)
        for (int b = a + 1; b <= nodes; b++)
        {
            double direct = Weight(a, b);
            bool keep = true;
            for (int c = 0; c <= nodes && keep; c++)
            {
                if (c == a || c == b) continue;
                double first = Weight(a, c), second = Weight(c, b);
                keep = first * first + second * second >= direct * direct;
            }
            if (keep) { from.Add(a); to.Add(b); }
        }
        int edges = from.Count;
        var length = new double[edges];
        var works = new double[edges];
        var flow = new double[edges];
        var conductance = new double[edges];
        var random = new Random(run);
        for (int e = 0; e < edges; e++)
        {
            double factor = run == 0 ? 1 : Math.Exp(Jitter * (random.NextDouble() * 2 - 1));
            length[e] = factor * scenario.Pairs.Metres(Terminal(from[e]), Terminal(to[e]));
            works[e] = factor * scenario.Pairs.Works(Terminal(from[e]), Terminal(to[e]));
        }

        var matrix = new double[nodes, nodes];
        var potential = new double[nodes + 1];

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
                int a = from[e], b = to[e];
                matrix[a, a] += g;
                if (b == sink) continue;
                matrix[b, b] += g; matrix[a, b] -= g; matrix[b, a] -= g;
            }
            Array.Copy(demand, potential, nodes);
            Cholesky(matrix, potential, nodes);
            potential[sink] = 0;
            Solves++;
            for (int e = 0; e < edges; e++)
                flow[e] = (1 - share) * flow[e] + share * conductance[e] * (potential[from[e]] - potential[to[e]]);
        }

        // With a large smoothing flow the price is nearly quadratic and the flow spreads like
        // current. As the smoothing shrinks, first the trunks and then the branches settle.
        double floor = 1e-3 * smallest, smoothing = total;
        Step(smoothing, 1);
        while (true)
        {
            for (int i = 0; i < StepsPerStage; i++) Step(smoothing, Damping);
            if (smoothing <= floor) break;
            smoothing = Math.Max(floor, smoothing * Cooling);
        }
        for (int i = 0; i < SettlingSteps; i++) Step(floor, Damping);

        // Each node sends everything along its strongest outgoing edge. Potentials fall along
        // such edges, so the choice cannot form a loop.
        var next = new int[nodes];
        var strongest = new double[nodes];
        Array.Fill(next, sink);
        for (int e = 0; e < edges; e++)
        {
            double q = conductance[e] * (potential[from[e]] - potential[to[e]]);
            int a = q >= 0 ? from[e] : to[e], b = q >= 0 ? to[e] : from[e];
            if (a == sink || Math.Abs(q) <= strongest[a]) continue;
            strongest[a] = Math.Abs(q); next[a] = b;
        }

        var index = new int[nodes];
        Array.Fill(index, -1);
        var terminals = new List<int>();
        for (int pad = 0; pad < pads; pad++) { index[pad] = pad; terminals.Add(pad); }
        for (int pad = 0; pad < pads; pad++)
            for (int at = next[pad]; at != sink && index[at] < 0; at = next[at]) { index[at] = terminals.Count; terminals.Add(at); }
        var parents = terminals.Select(t => next[t] == sink ? -1 : index[next[t]]).ToArray();
        // Junction points passed by a single line drop out; the line then takes the direct route.
        return new GatherTree(terminals.ToArray(), parents).Normalize(pads);
    }

    /// <summary>Solves a symmetric positive definite system in place; the answer replaces <paramref name="b"/>.</summary>
    static void Cholesky(double[,] a, double[] b, int n)
    {
        for (int j = 0; j < n; j++)
        {
            double d = a[j, j];
            for (int k = 0; k < j; k++) d -= a[j, k] * a[j, k];
            d = Math.Sqrt(d);
            a[j, j] = d;
            for (int i = j + 1; i < n; i++)
            {
                double v = a[i, j];
                for (int k = 0; k < j; k++) v -= a[i, k] * a[j, k];
                a[i, j] = v / d;
            }
        }
        for (int i = 0; i < n; i++)
        {
            double v = b[i];
            for (int k = 0; k < i; k++) v -= a[i, k] * b[k];
            b[i] = v / a[i, i];
        }
        for (int i = n - 1; i >= 0; i--)
        {
            double v = b[i];
            for (int k = i + 1; k < n; k++) v -= a[k, i] * b[k];
            b[i] = v / a[i, i];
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
