namespace TopologyPrototype;

/// <summary>
/// A network drawn on the plane: where the plant stands, where the lines join and what flows
/// into what. <see cref="Parent"/> covers the pads first and then the junctions; −1 is the plant.
/// </summary>
public sealed record SteinerLayout((double X, double Y) Plant, (double X, double Y)[] Junctions, int[] Parent, int Tie);

/// <summary>
/// Steiner network with weighted arms, built as a structure in balance. Every line pulls its
/// ends together with a force equal to its price per metre, and that price depends on the rate
/// of the pads behind it. A junction of three lines and the plant itself settle where the pulls
/// cancel out (the weighted Fermat point). Rates add up at junctions as currents do.
/// Works on straight distances; terrain, real profiles and the calendar are not seen here.
/// </summary>
public sealed class WeightedSteiner
{
    const double Core = 40, Close = 150;

    readonly Scenario scenario;
    readonly GroupTable groups;
    readonly double design;
    readonly (double X, double Y)[] pads;

    public WeightedSteiner(Scenario scenario, GroupTable groups)
    {
        this.scenario = scenario; this.groups = groups;
        pads = scenario.Terminals.Take(scenario.Pads).Select(t => (t.X, t.Y)).ToArray();
        var weight = scenario.Pad.Select(p => p.Liquid.Max()).ToArray();
        var centre = (X: Enumerable.Range(0, pads.Length).Sum(i => pads[i].X * weight[i]) / weight.Sum(),
            Y: Enumerable.Range(0, pads.Length).Sum(i => pads[i].Y * weight[i]) / weight.Sum());
        // The friction gradient the tightest pad can afford on its way to the middle of the field.
        design = Math.Max(1, Enumerable.Range(0, pads.Length)
            .Min(i => (scenario.Pad[i].SupplyPa - scenario.Settings.InletPa) / (1.2 * Math.Max(100, Distance(pads[i], centre)))));
    }

    static double Distance((double X, double Y) a, (double X, double Y) b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));

    /// <summary>Price of a metre of line for a group of pads, ₽: earthworks and the pipe its peak rate needs.</summary>
    public double Rate(int mask)
    {
        var pipes = scenario.Pipes;
        for (int d = 0; d < pipes.Length; d++)
            if (groups.VelocityOk(mask, d) && groups.GradPeak(mask, d) <= design) return scenario.Settings.WorksPerM + pipes[d].PricePerM;
        return scenario.Settings.WorksPerM + pipes[^1].PricePerM;
    }

    /// <summary>The point where the pulls of the arms cancel out: the least sum of rate × length.</summary>
    public static (double X, double Y) Equilibrium((double X, double Y) start, IReadOnlyList<((double X, double Y) End, double Rate)> arms)
    {
        var point = start;
        for (int iteration = 0; iteration < 300; iteration++)
        {
            double x = 0, y = 0, sum = 0;
            foreach (var (end, rate) in arms)
            {
                double pull = rate / Math.Sqrt((point.X - end.X) * (point.X - end.X) + (point.Y - end.Y) * (point.Y - end.Y) + Core * Core);
                x += pull * end.X; y += pull * end.Y; sum += pull;
            }
            var next = (X: x / sum, Y: y / sum);
            double moved = Distance(point, next);
            point = next;
            if (moved < 0.05) break;
        }
        return point;
    }

    /// <summary>Oil line to a tie-in as an arm of the plant: the smallest pipe that carries the peak oil rate.</summary>
    ((double X, double Y) End, double Rate)? OutletArm(int tie)
    {
        double peak = Enumerable.Range(0, scenario.Months).Max(m => scenario.Pad.Sum(p => p.Oil[m]));
        if (scenario.Tie[tie].OilLimit is { } limit && peak > limit) return null;
        var pipe = scenario.Pipes.FirstOrDefault(p => Hydraulics.Velocity(peak, p.InnerDiameterM) <= scenario.Settings.MaxVelocity) ?? scenario.Pipes[^1];
        var at = scenario.TieTerminal(tie);
        return ((at.X, at.Y), scenario.Settings.WorksPerM + pipe.PricePerM);
    }

    /// <summary>The cheapest layout over the tie-ins by its own price on straight lines.</summary>
    public SteinerLayout? Build()
    {
        SteinerLayout? best = null;
        double price = double.PositiveInfinity;
        for (int tie = 0; tie < scenario.Ties; tie++)
        {
            if (OutletArm(tie) is not { } outlet) continue;
            var (layout, work) = Build(tie, outlet);
            if (work < price) { best = layout; price = work; }
        }
        return best;
    }

    (SteinerLayout Layout, double Work) Build(int tie, ((double X, double Y) End, double Rate) outlet)
    {
        int count = pads.Length;
        double fee = scenario.Settings.JunctionFee;
        // First the plant settles as if every pad had its own line, then twice the network is
        // grown for the plant's place and the whole structure is let go to find its balance.
        var arms = Enumerable.Range(0, count).Select(i => (pads[i], Rate(1 << i))).Append(outlet).ToList();
        var plant = Equilibrium((pads.Average(p => p.X), pads.Average(p => p.Y)), arms);

        var position = new List<(double X, double Y)>();
        var mask = new List<int>();
        var parent = new List<int>();
        double work = 0;
        for (int pass = 0; pass < 2; pass++)
        {
            position = pads.ToList();
            mask = Enumerable.Range(0, count).Select(i => 1 << i).ToList();
            parent = Enumerable.Repeat(-1, count).ToList();
            (double X, double Y) At(int node) => node < 0 ? plant : position[node];
            double Line(int from, int to) => Rate(mask[from]) * Distance(position[from], At(to));

            // Two lines that enter the same point are joined where a three-arm junction is in
            // balance, as long as that saves money; the best saving goes first.
            while (true)
            {
                (double Saving, int A, int B, (double X, double Y) At, int Kind) pick = (1, -1, -1, default, 0);
                for (int a = 0; a < position.Count; a++)
                for (int b = a + 1; b < position.Count; b++)
                {
                    if (parent[a] != parent[b]) continue;
                    var to = At(parent[a]);
                    double separate = Line(a, parent[a]) + Line(b, parent[b]), joint = Rate(mask[a] | mask[b]);
                    var centre = Equilibrium(to, [(position[a], Rate(mask[a])), (position[b], Rate(mask[b])), (to, joint)]);
                    if (Distance(centre, to) < Close) continue;
                    // A junction that settles at one of the two ends means that line takes the other one in.
                    int kind = Distance(centre, position[a]) < Close ? 1 : Distance(centre, position[b]) < Close ? 2 : 0;
                    if (kind == 1) centre = position[a];
                    if (kind == 2) centre = position[b];
                    bool hadFee = kind == 1 && parent.Contains(a) || kind == 2 && parent.Contains(b);
                    double joined = Rate(mask[a]) * Distance(position[a], centre) + Rate(mask[b]) * Distance(position[b], centre)
                        + joint * Distance(centre, to) + (hadFee ? 0 : fee);
                    if (separate - joined > pick.Saving) pick = (separate - joined, a, b, centre, kind);
                }
                if (pick.A < 0) break;
                if (pick.Kind == 0)
                {
                    position.Add(pick.At); mask.Add(mask[pick.A] | mask[pick.B]); parent.Add(parent[pick.A]);
                    parent[pick.A] = parent[pick.B] = position.Count - 1;
                }
                else
                {
                    int host = pick.Kind == 1 ? pick.A : pick.B, guest = pick.Kind == 1 ? pick.B : pick.A;
                    parent[guest] = host;
                    mask[host] |= mask[guest];
                }
            }

            for (int round = 0; round < 60; round++)
            {
                for (int j = count; j < position.Count; j++)
                {
                    var local = Enumerable.Range(0, position.Count).Where(c => parent[c] == j)
                        .Select(c => (position[c], Rate(mask[c]))).Append((At(parent[j]), Rate(mask[j]))).ToList();
                    position[j] = Equilibrium(position[j], local);
                }
                plant = Equilibrium(plant, Enumerable.Range(0, position.Count).Where(c => parent[c] == -1)
                    .Select(c => (position[c], Rate(mask[c]))).Append(outlet).ToList());
            }
            work = Enumerable.Range(0, position.Count).Sum(i => Line(i, parent[i])) + outlet.Rate * Distance(plant, outlet.End)
                + fee * parent.Where(p => p >= 0).Distinct().Count();
        }
        return (new(plant, position.Skip(count).ToArray(), parent.ToArray(), tie), work);
    }

    /// <summary>
    /// The scenario with the plant's point added as one more site and the junction points as
    /// junction candidates, and the layout as a network of that scenario.
    /// </summary>
    public (Scenario Scenario, GatherTree Tree, int Site) Place(SteinerLayout layout)
    {
        var extended = scenario.Extend(Named(layout.Junctions), [(layout.Plant.X, layout.Plant.Y, "ТР")]);
        int first = scenario.SiteStart;
        var terminal = Enumerable.Range(0, layout.Parent.Length).Select(i => i < scenario.Pads ? i : first + i - scenario.Pads).ToArray();
        return (extended, new GatherTree(terminal, layout.Parent).Normalize(scenario.Pads), scenario.Sites);
    }

    /// <summary>The scenario with the junction points of the layout added as junction candidates; the sites stay as given.</summary>
    public Scenario WithJunctions(SteinerLayout layout) => scenario.Extend(Named(layout.Junctions), []);

    (double X, double Y, string Name)[] Named(IEnumerable<(double X, double Y)> points)
    {
        int taken = scenario.Terminals.Count(t => t.Name.StartsWith("Ш-"));
        return points.Select((p, i) => (p.X, p.Y, $"Ш-{taken + i + 1}")).ToArray();
    }

    /// <summary>
    /// A given network with its branching points let go. Every junction, and every pad that takes
    /// other lines in, gets a free point that settles where the pulls of its lines cancel out;
    /// the pads and the plants stay. Points that settle at an end of one of their lines are
    /// dissolved. The points are added to the scenario as junction candidates; the given
    /// network is a network of the returned scenario as well.
    /// </summary>
    public (Scenario Scenario, GatherTree Tree, int Points) Free(GatherTree tree, int[] sites)
    {
        int count = scenario.Pads;
        var own = TreeEvaluator.Masks(tree, count);
        var position = tree.Terminal.Select(t => (scenario.Terminals[t].X, scenario.Terminals[t].Y)).ToList();
        var mask = own.ToList();
        var parent = tree.Parent.ToList();
        var free = tree.Terminal.Select(t => t >= count).ToList();
        var alive = Enumerable.Repeat(true, tree.Count).ToList();
        for (int p = 0; p < tree.Count; p++)
        {
            if (tree.Terminal[p] >= count || !tree.Parent.Contains(p)) continue;
            int point = position.Count;
            position.Add(position[p]); mask.Add(own[p]); parent.Add(parent[p]); free.Add(true); alive.Add(true);
            for (int c = 0; c < point; c++) if (parent[c] == p) parent[c] = point;
            parent[p] = point; mask[p] = 1 << tree.Terminal[p];
        }
        (double X, double Y) At(int node) => node < 0 ? Site(sites[-1 - node]) : position[node];
        IEnumerable<int> Kids(int node) => Enumerable.Range(0, position.Count).Where(c => alive[c] && parent[c] == node);

        for (int pass = 0; pass < 6; pass++)
        {
            for (int round = 0; round < 60; round++)
                for (int j = 0; j < position.Count; j++)
                {
                    if (!alive[j] || !free[j]) continue;
                    position[j] = Equilibrium(position[j], Kids(j).Select(c => (position[c], Rate(mask[c]))).Append((At(parent[j]), Rate(mask[j]))).ToList());
                }
            bool changed = false;
            for (int j = 0; j < position.Count; j++)
            {
                if (!alive[j] || !free[j]) continue;
                var kids = Kids(j).ToArray();
                int host = kids.Length < 2 || Distance(position[j], At(parent[j])) < Close ? parent[j]
                    : kids.Where(c => Distance(position[j], position[c]) < Close).DefaultIfEmpty(int.MinValue).First();
                if (host == int.MinValue) continue;
                // The point has settled at an end of one of its lines: that end takes the other lines in.
                if (host != parent[j]) { parent[host] = parent[j]; mask[host] = mask[j]; }
                foreach (int c in kids) if (c != host) parent[c] = host;
                alive[j] = false; changed = true;
            }
            if (!changed) break;
        }

        var points = Enumerable.Range(0, position.Count).Where(j => alive[j] && free[j]).ToArray();
        var extended = scenario.Extend(Named(points.Select(j => position[j])), []);
        var index = new int[position.Count];
        var terminal = new List<int>();
        for (int i = 0; i < position.Count; i++)
        {
            index[i] = alive[i] ? terminal.Count : -1;
            if (alive[i]) terminal.Add(free[i] ? scenario.SiteStart + Array.IndexOf(points, i) : tree.Terminal[i]);
        }
        var parents = Enumerable.Range(0, position.Count).Where(i => alive[i]).Select(i => parent[i] < 0 ? parent[i] : index[parent[i]]).ToArray();
        return (extended, new GatherTree(terminal.ToArray(), parents).Normalize(count), points.Length);
    }

    (double X, double Y) Site(int site)
    {
        var at = scenario.SiteTerminal(site);
        return (at.X, at.Y);
    }
}
