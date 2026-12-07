using System.Diagnostics;
using System.Numerics;

namespace TopologyPrototype;

/// <param name="MaxPlants">Largest number of plants tried.</param>
/// <param name="Plants">When positive, only this number of plants is tried.</param>
/// <param name="Screen">Sets of sites, per number of plants, that get their starting networks sized exactly.</param>
/// <param name="Improve">Sets of sites, per number of plants and kind of starting network, that go through the local search.</param>
/// <param name="TablePads">Largest part of the network, in pads, rebuilt with the topology table; 0 switches the tables off.</param>
/// <param name="TableJunctions">Junction points offered to the table of one part.</param>
/// <param name="NearSites">Neighbouring sites a plant may move to during the local search.</param>
/// <param name="SweepSites">Other sites tried for each plant, with a new search, when the answer is finished; 0 switches this off.</param>
/// <param name="FinishTolerance">Numbers of plants whose best answer is within this share of the overall best are finished too.</param>
public sealed record FieldOptions(int MaxPlants = 3, int Plants = 0, int Screen = 16, int Improve = 4, int TablePads = 10,
    int TableJunctions = 20, int Levels = 16, int NearSites = 6, int SweepSites = 5, double FinishTolerance = 0.03, long TrialLimit = 300_000);

/// <summary>A complete answer: plants with their pads and outlets, and the sized gathering network.</summary>
public sealed record FieldSolution(int[] Sites, GatherTree Tree, Evaluation Evaluation, PlantOutcome[] Plants)
{
    public double Fixed => Plants.Sum(p => p.Cost);
    public double Total => Fixed + Evaluation.Cost;
}

/// <param name="BeforeFinish">Best answer of the local searches, before plants were tried at other sites and parts were rebuilt with the table.</param>
/// <param name="SpanningOnly">Best answer of the searches started from spanning forests alone.</param>
/// <param name="FlowOnly">Best answer of the searches started from flow relaxations alone.</param>
/// <param name="ByPlants">Best answer for every number of plants.</param>
public sealed record FieldResult(FieldSolution? Best, FieldSolution? BeforeFinish, FieldSolution? SpanningOnly, FieldSolution? FlowOnly,
    SortedDictionary<int, FieldSolution> ByPlants, int SetsRanked, int Searches, TimeSpan ScreenTime, TimeSpan SearchTime, TimeSpan FinishTime,
    int SweepWins, int Windows, int WindowWins);

/// <summary>An answer whose branching points were let go: the field with the points added, its solver and the network.</summary>
/// <param name="Rounds">Rounds that made the network cheaper.</param>
public sealed record FreedField(Scenario Scenario, FieldSolver Solver, FieldSolution Solution, int Rounds);

/// <summary>
/// Fields too large for one topology table: several plants, any number of pads up to 30.
/// Sets of sites are ranked by quick estimates, the best get starting networks from a spanning
/// forest and from the flow relaxation, the local search improves them (moving lines between
/// plants and plants between neighbouring sites), and finally parts of the network of up to
/// <see cref="FieldOptions.TablePads"/> pads are rebuilt with the topology table.
/// Every price is confirmed by the exact evaluator; there is no lower bound here.
/// </summary>
public sealed class FieldSolver
{
    readonly Scenario scenario;
    readonly FieldOptions options;
    readonly FlowRelaxation relaxation;
    int sweepWins, windows, windowWins;

    public GroupTable Groups { get; }
    public TreeEvaluator Evaluator { get; }
    public PlantEconomics Economics { get; }

    public FieldSolver(Scenario scenario, FieldOptions? options = null)
    {
        this.scenario = scenario;
        this.options = options ?? new();
        Groups = new GroupTable(scenario);
        Evaluator = new TreeEvaluator(scenario, Groups) { TrialLimit = this.options.TrialLimit };
        Economics = new PlantEconomics(scenario, Groups);
        relaxation = new FlowRelaxation(scenario, Groups);
    }

    LocalSearch Search(bool moveSites) => new(scenario, Evaluator) { NearNodes = 10, NearSites = moveSites ? options.NearSites : 0 };

    /// <summary>Exact price of a network as it is, plants included; infinite when it fails the check.</summary>
    public double Price(GatherTree tree, int[] sites)
    {
        var value = Evaluator.Evaluate(tree, sites);
        return value.Feasible ? value.Cost + Economics.Cost(sites, tree.PlantMasks(value.Masks, sites.Length)) : double.PositiveInfinity;
    }

    /// <summary>Sizes the network and describes the plants; plants left without pads are dropped.</summary>
    public FieldSolution? Pack(GatherTree tree, int[] sites)
    {
        var value = Evaluator.Evaluate(tree, sites);
        if (!value.Feasible) return null;
        var masks = tree.PlantMasks(value.Masks, sites.Length);
        var parent = tree.Parent;
        if (masks.Contains(0))
        {
            var renumber = new int[sites.Length];
            for (int k = 0, next = 0; k < sites.Length; k++) renumber[k] = masks[k] == 0 ? -1 : next++;
            parent = parent.Select(p => p < 0 ? -1 - renumber[-1 - p] : p).ToArray();
            sites = sites.Where((_, k) => masks[k] != 0).ToArray();
            masks = masks.Where(m => m != 0).ToArray();
        }
        var plants = Economics.Describe(sites, masks);
        return plants.Any(p => double.IsInfinity(p.Cost)) ? null : new(sites, new GatherTree(tree.Terminal, parent, value.Pipes), value, plants);
    }

    /// <summary>Every pad straight to the nearest of the given plants.</summary>
    public FieldSolution? Star(int[] sites) => Pack(GatherTree.Star(scenario, sites), sites);

    /// <summary>The full improvement for plants that stay at the given sites.</summary>
    public FieldSolution? Optimise(int[] sites)
    {
        var search = Search(false);
        FieldSolution? best = null;
        foreach (var start in new[] { GatherTree.Prim(scenario, Groups, sites), relaxation.Best(sites, tree => Price(tree, sites)) })
        {
            var found = search.Improve(start, sites, Economics);
            if (double.IsFinite(found.Total) && (best == null || found.Total < best.Total)) best = Pack(found.Tree, found.Sites) ?? best;
        }
        return best == null ? null : Finish(best, false);
    }

    /// <summary>Improves a given network by the local search and the finishing steps; the plants stay where they are.</summary>
    public FieldSolution? Polish(GatherTree start, int[] sites)
    {
        var found = Search(false).Improve(start, sites, Economics);
        return double.IsFinite(found.Total) && Pack(found.Tree, found.Sites) is { } packed ? Finish(packed, false) : null;
    }

    /// <summary>
    /// Turns an answer into a Kirchhoff–Steiner network. The branching points are let go to where
    /// the pulls of their lines cancel out (<see cref="WeightedSteiner.Free"/>), the points are
    /// added to the field as junction candidates, and the local search with the finishing steps
    /// runs again, from the moved network and from the given one. Repeated while the exact price
    /// falls. The plants stay at their sites.
    /// </summary>
    public FreedField FreePoints(FieldSolution solution, int rounds = 6)
    {
        var state = new FreedField(scenario, this, solution, 0);
        while (state.Rounds < rounds)
        {
            var current = state.Solution;
            var (wider, moved, points) = new WeightedSteiner(state.Scenario, state.Solver.Groups).Free(current.Tree, current.Sites);
            if (points == 0) break;
            var next = new FieldSolver(wider, options);
            var better = new[] { next.Polish(moved, current.Sites), next.Polish(current.Tree, current.Sites) }.Where(s => s != null).MinBy(s => s!.Total);
            if (better == null || better.Total > current.Total - 1) break;
            state = new(wider, next, better, state.Rounds + 1);
        }
        return state;
    }

    /// <summary>
    /// Sites nearest to the centres of mass of the pads, weighted by peak rates. For several
    /// plants the pads are first divided into groups by the k-means method.
    /// </summary>
    public int[] CentroidSites(int count)
    {
        int pads = scenario.Pads;
        var weight = scenario.Pad.Select(p => p.Liquid.Max()).ToArray();
        var at = scenario.Terminals.Take(pads).Select(t => (t.X, t.Y)).ToArray();
        (double X, double Y) Centre(IEnumerable<int> members)
        {
            var list = members.ToArray();
            double sum = list.Sum(i => weight[i]);
            return (list.Sum(i => at[i].X * weight[i]) / sum, list.Sum(i => at[i].Y * weight[i]) / sum);
        }
        double Distance((double X, double Y) a, (double X, double Y) b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));

        var centres = new List<(double X, double Y)> { Centre(Enumerable.Range(0, pads)) };
        if (count > 1)
        {
            // Start from pads far apart, then move the centres until the groups settle.
            centres = [at[Enumerable.Range(0, pads).MaxBy(i => Distance(at[i], centres[0]))]];
            while (centres.Count < count) centres.Add(at[Enumerable.Range(0, pads).MaxBy(i => centres.Min(c => Distance(at[i], c)))]);
            for (int round = 0; round < 100; round++)
            {
                var owner = Enumerable.Range(0, pads).Select(i => Enumerable.Range(0, count).MinBy(c => Distance(at[i], centres[c]))).ToArray();
                var moved = Enumerable.Range(0, count)
                    .Select(c => owner.Contains(c) ? Centre(Enumerable.Range(0, pads).Where(i => owner[i] == c)) : centres[c]).ToList();
                bool same = moved.SequenceEqual(centres);
                centres = moved;
                if (same) break;
            }
        }
        var sites = new List<int>();
        foreach (var centre in centres)
            sites.Add(Enumerable.Range(0, scenario.Sites).Where(s => !sites.Contains(s))
                .MinBy(s => Distance((scenario.SiteTerminal(s).X, scenario.SiteTerminal(s).Y), centre)));
        return sites.ToArray();
    }

    public FieldResult Solve()
    {
        var clock = Stopwatch.StartNew();
        sweepWins = windows = windowWins = 0;
        int low = options.Plants > 0 ? options.Plants : 1, high = Math.Min(options.Plants > 0 ? options.Plants : options.MaxPlants, scenario.Sites);

        // A network that fails the exact check is still ranked, behind all that pass.
        double Ranked(GatherTree tree, int[] sites)
        {
            double price = Price(tree, sites);
            return double.IsFinite(price) ? price : 1e13 + Evaluator.LowerEstimate(tree, sites, out _);
        }

        var starts = new List<(int[] Sites, GatherTree Spanning, double SpanningPrice, GatherTree Flow, double FlowPrice)>();
        int ranked = 0;
        for (int count = low; count <= high; count++)
        {
            var sets = new List<int[]>();
            void Extend(int[] chosen, int from, int left)
            {
                if (left == 0) { sets.Add(chosen); return; }
                for (int s = from; s <= scenario.Sites - left; s++) Extend([.. chosen, s], s + 1, left - 1);
            }
            Extend([], 0, count);
            ranked += sets.Count;

            // A quick price of each set: its spanning forest with the cheapest pipes that single
            // edges could have, plus the plants for the pads that forest gives them.
            var quick = new double[sets.Count];
            Parallel.For(0, sets.Count, i =>
            {
                var forest = GatherTree.Prim(scenario, Groups, sets[i]);
                double network = Evaluator.LowerEstimate(forest, sets[i], out var masks);
                quick[i] = network + Economics.Cost(sets[i], forest.PlantMasks(masks, sets[i].Length));
            });
            foreach (int i in Enumerable.Range(0, sets.Count).Where(i => double.IsFinite(quick[i])).OrderBy(i => quick[i]).Take(options.Screen))
            {
                var sites = sets[i];
                var spanning = GatherTree.Prim(scenario, Groups, sites);
                var flow = relaxation.Best(sites, tree => Ranked(tree, sites));
                starts.Add((sites, spanning, Ranked(spanning, sites), flow, Ranked(flow, sites)));
            }
        }
        var screenTime = clock.Elapsed;

        clock.Restart();
        var search = Search(true);
        int searches = 0;
        var byPlants = new SortedDictionary<int, FieldSolution>();
        // Sets are picked by the price of either starting network and searched from both; the
        // answers "from spanning forests alone" and "from flow alone" count only their own picks.
        FieldSolution? spanningOnly = null, flowOnly = null, before = null;
        foreach (var group in starts.GroupBy(s => s.Sites.Length))
        {
            var bySpanning = group.OrderBy(s => s.SpanningPrice).Take(options.Improve).ToArray();
            var byFlow = group.OrderBy(s => s.FlowPrice).Take(options.Improve).ToArray();
            foreach (var start in bySpanning.Union(byFlow))
                foreach (bool fromFlow in new[] { false, true })
                {
                    var found = search.Improve(fromFlow ? start.Flow : start.Spanning, start.Sites, Economics);
                    searches++;
                    if (!double.IsFinite(found.Total) || Pack(found.Tree, found.Sites) is not { } packed) continue;
                    if (before == null || packed.Total < before.Total) before = packed;
                    if (!byPlants.TryGetValue(packed.Sites.Length, out var known) || packed.Total < known.Total) byPlants[packed.Sites.Length] = packed;
                    if (!fromFlow && bySpanning.Contains(start) && (spanningOnly == null || packed.Total < spanningOnly.Total)) spanningOnly = packed;
                    if (fromFlow && byFlow.Contains(start) && (flowOnly == null || packed.Total < flowOnly.Total)) flowOnly = packed;
                }
        }
        var searchTime = clock.Elapsed;

        clock.Restart();
        if (before != null)
        {
            double limit = before.Total * (1 + options.FinishTolerance);
            foreach (var candidate in byPlants.Values.Where(s => s.Total <= limit).OrderBy(s => s.Total).ToArray())
            {
                var finished = Finish(candidate, true);
                if (!byPlants.TryGetValue(finished.Sites.Length, out var known) || finished.Total < known.Total) byPlants[finished.Sites.Length] = finished;
            }
        }
        var best = byPlants.Values.MinBy(s => s.Total);
        return new(best, before, spanningOnly, flowOnly, byPlants, ranked, searches, screenTime, searchTime, clock.Elapsed, sweepWins, windows, windowWins);
    }

    /// <summary>
    /// Finishing touches, repeated while they help: every plant is tried at other sites, and parts
    /// of the network are rebuilt with the topology table.
    /// </summary>
    public FieldSolution Finish(FieldSolution start, bool freeSites)
    {
        var current = start;
        while (true)
        {
            double before = current.Total;
            if (freeSites) current = Sweep(current);
            current = Refine(current, freeSites);
            if (!(current.Total < before - 1)) return current;
        }
    }

    /// <summary>
    /// Moves each plant in turn to the sites where the present network would cost least and lets
    /// the local search rearrange the network around the new place.
    /// </summary>
    FieldSolution Sweep(FieldSolution start)
    {
        if (options.SweepSites <= 0) return start;
        var current = start;
        var search = Search(true);
        for (bool improved = true; improved;)
        {
            improved = false;
            for (int k = 0; k < current.Sites.Length && !improved; k++)
            {
                var moves = Enumerable.Range(0, scenario.Sites).Where(s => !current.Sites.Contains(s)).Select(s =>
                {
                    var sites = (int[])current.Sites.Clone();
                    sites[k] = s;
                    return (Sites: sites, Price: Price(current.Tree, sites));
                }).Where(m => double.IsFinite(m.Price)).OrderBy(m => m.Price).Take(options.SweepSites);
                foreach (var move in moves)
                {
                    var found = search.Improve(current.Tree, move.Sites, Economics);
                    if (!(found.Total < current.Total - 1) || Pack(found.Tree, found.Sites) is not { } packed) continue;
                    current = packed; sweepWins++; improved = true;
                    break;
                }
            }
        }
        return current;
    }

    sealed record Window(int Hub, int HubTerminal, double Head, int[] Branches, int Mask);

    /// <summary>
    /// Large-neighbourhood step. Around every point where lines meet (a plant or a node) the
    /// neighbouring lines with at most <see cref="FieldOptions.TablePads"/> pads together are
    /// taken out and that part is built anew by the topology table, which looks through all
    /// trees of those pads at once. A plant with few enough pads gets a table that prices its
    /// whole network at every free site. A rebuilt part is kept only if the exact price of the
    /// whole answer drops.
    /// </summary>
    FieldSolution Refine(FieldSolution start, bool freeSites)
    {
        if (options.TablePads < 2) return start;
        var current = start;
        var tried = new HashSet<(int, int, long)>();
        var resited = new HashSet<string>();
        var search = Search(freeSites);

        bool Accept(GatherTree rebuilt, int[] sites)
        {
            if (!(Price(rebuilt, sites) < current.Total * 1.01)) return false;
            var found = search.Improve(rebuilt, sites, Economics);
            if (!(found.Total < current.Total - 1) || Pack(found.Tree, found.Sites) is not { } packed) return false;
            current = packed; windowWins++;
            return true;
        }

        for (bool improved = true; improved;)
        {
            improved = false;
            string key = current.Tree.Key();
            if (freeSites)
                for (int k = 0; k < current.Sites.Length && !improved; k++)
                {
                    int mask = current.Plants[k].Mask;
                    if (BitOperations.PopCount((uint)mask) > options.TablePads) continue;
                    if (!resited.Add(mask + ":" + string.Join(',', current.Sites.Where((_, i) => i != k).Order()))) continue;
                    windows++;
                    foreach (var (rebuilt, sites) in Resite(current, k))
                        if (improved = Accept(rebuilt, sites)) break;
                }
            if (improved) continue;
            foreach (var window in Windows(current))
            {
                if (!tried.Add((window.HubTerminal, window.Mask, (long)(window.Head / 1000)))) continue;
                windows++;
                var rebuilt = Rebuild(current, window);
                if (rebuilt == null || rebuilt.Key() == key || !Accept(rebuilt, current.Sites)) continue;
                improved = true;
                break;
            }
        }
        return current;
    }

    List<Window> Windows(FieldSolution solution)
    {
        var tree = solution.Tree;
        var children = tree.Children(out var roots);
        var masks = solution.Evaluation.Masks;
        var heads = Evaluator.PeakHeads(tree, solution.Sites, solution.Evaluation);
        var list = new List<Window>();

        void Around(int hub, int terminal, double head, List<int> lines)
        {
            var centre = scenario.Terminals[terminal];
            var ring = lines.OrderBy(c => Math.Atan2(scenario.Terminals[tree.Terminal[c]].Y - centre.Y, scenario.Terminals[tree.Terminal[c]].X - centre.X)).ToArray();
            var made = new List<Window>();
            for (int first = 0; first < ring.Length; first++)
            {
                int mask = 0, taken = 0;
                while (taken < ring.Length && BitOperations.PopCount((uint)(mask | masks[ring[(first + taken) % ring.Length]])) <= options.TablePads)
                    mask |= masks[ring[(first + taken++) % ring.Length]];
                if (BitOperations.PopCount((uint)mask) < 2) continue;
                made.Add(new(hub, terminal, head, Enumerable.Range(0, taken).Select(i => ring[(first + i) % ring.Length]).ToArray(), mask));
            }
            foreach (var window in made.OrderByDescending(w => BitOperations.PopCount((uint)w.Mask)))
                if (!list.Any(w => w.Hub == hub && (w.Mask & window.Mask) == window.Mask)) list.Add(window);
        }

        for (int k = 0; k < solution.Sites.Length; k++)
            Around(-1 - k, scenario.SiteStart + solution.Sites[k], Groups.SiteHead[solution.Sites[k]], roots.Where(r => tree.Parent[r] == -1 - k).ToList());
        for (int node = 0; node < tree.Count; node++)
            if (children[node].Count > 0) Around(node, tree.Terminal[node], heads[node], children[node]);
        return list.OrderByDescending(w => BitOperations.PopCount((uint)w.Mask)).ToList();
    }

    /// <summary>Junction points for a table: those the part uses now, then the nearest to its pads and receiving points.</summary>
    int[] TableJunctions(GatherTree tree, bool[] inside, int[] anchors, int[] excluded)
    {
        var junctions = Enumerable.Range(0, tree.Count)
            .Where(i => inside[i] && tree.Terminal[i] >= scenario.Pads && !excluded.Contains(tree.Terminal[i]))
            .Select(i => tree.Terminal[i]).Distinct().ToList();
        junctions.AddRange(Enumerable.Range(scenario.JunctionStart, scenario.Junctions)
            .Where(j => !excluded.Contains(j) && !junctions.Contains(j))
            .OrderBy(j => anchors.Min(a => scenario.Pairs.Metres(a, j)))
            .Take(Math.Max(0, options.TableJunctions - junctions.Count)).ToArray());
        return junctions.ToArray();
    }

    /// <summary>Puts a tree built by a table in place of the nodes marked <paramref name="inside"/>.</summary>
    GatherTree Splice(GatherTree tree, bool[] inside, GatherTree traced, int[] map, int hub)
    {
        var index = new int[tree.Count];
        var terminals = new List<int>();
        var parents = new List<int>();
        for (int i = 0; i < tree.Count; i++)
        {
            index[i] = inside[i] ? -1 : terminals.Count;
            if (!inside[i]) terminals.Add(tree.Terminal[i]);
        }
        for (int i = 0; i < tree.Count; i++)
            if (!inside[i]) parents.Add(tree.Parent[i] < 0 ? tree.Parent[i] : index[tree.Parent[i]]);
        int kept = terminals.Count, target = hub < 0 ? hub : index[hub];
        for (int i = 0; i < traced.Count; i++)
        {
            terminals.Add(map[traced.Terminal[i]]);
            parents.Add(traced.Parent[i] < 0 ? target : kept + traced.Parent[i]);
        }
        return new GatherTree(terminals.ToArray(), parents.ToArray()).Normalize(scenario.Pads);
    }

    static bool[] Below(GatherTree tree, IEnumerable<int> tops)
    {
        var children = tree.Children(out _);
        var inside = new bool[tree.Count];
        var stack = new Stack<int>(tops);
        while (stack.Count > 0)
        {
            int v = stack.Pop();
            inside[v] = true;
            foreach (int c in children[v]) stack.Push(c);
        }
        return inside;
    }

    GatherTree? Rebuild(FieldSolution solution, Window window)
    {
        var tree = solution.Tree;
        var inside = Below(tree, window.Branches);
        var pads = Enumerable.Range(0, scenario.Pads).Where(p => (window.Mask & 1 << p) != 0).ToArray();
        var junctions = TableJunctions(tree, inside, [.. pads, window.HubTerminal], [window.HubTerminal]);
        var part = scenario.Restrict(pads, junctions, [window.HubTerminal], out var map);
        var table = new TopologyTable(part, new StrictHeadModel(new GroupTable(part, [window.Head]), options.Levels));
        return table.Trace(0) is { } traced ? Splice(tree, inside, traced, map, window.Hub) : null;
    }

    /// <summary>
    /// One table for all pads of a plant and all free sites: the most promising sites, each
    /// with the network the table built for it.
    /// </summary>
    IEnumerable<(GatherTree Tree, int[] Sites)> Resite(FieldSolution solution, int plant)
    {
        var tree = solution.Tree;
        int mask = solution.Plants[plant].Mask;
        var inside = Below(tree, Enumerable.Range(0, tree.Count).Where(i => tree.Parent[i] == -1 - plant));
        var pads = Enumerable.Range(0, scenario.Pads).Where(p => (mask & 1 << p) != 0).ToArray();
        var free = Enumerable.Range(0, scenario.Sites).Where(s => s == solution.Sites[plant] || !solution.Sites.Contains(s)).ToArray();
        var roots = free.Select(s => scenario.SiteStart + s).ToArray();
        var junctions = TableJunctions(tree, inside, [.. pads, scenario.SiteStart + solution.Sites[plant]], []);
        var part = scenario.Restrict(pads, junctions, roots, out var map);
        var table = new TopologyTable(part, new StrictHeadModel(new GroupTable(part, free.Select(s => Groups.SiteHead[s]).ToArray()), options.Levels));
        var masks = solution.Plants.Select(p => p.Mask).ToArray();
        var offers = free.Select((site, i) =>
        {
            var sites = (int[])solution.Sites.Clone();
            sites[plant] = site;
            return (Index: i, Sites: sites, Estimate: table.SiteCost(i) + Economics.Cost(sites, masks));
        }).Where(o => double.IsFinite(o.Estimate)).OrderBy(o => o.Estimate).Take(Math.Max(1, options.SweepSites)).ToArray();
        foreach (var offer in offers)
            if (table.Trace(offer.Index) is { } traced) yield return (Splice(tree, inside, traced, map, -1 - plant), offer.Sites);
    }
}
