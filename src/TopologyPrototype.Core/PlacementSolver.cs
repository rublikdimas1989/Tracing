using System.Diagnostics;

namespace TopologyPrototype;

/// <summary>Oil line from a site to one tie-in. <see cref="Pipe"/> is −1 when the tie-in cannot be used.</summary>
public sealed record OutletOption(int Tie, int Pipe, double Length, double Cost, string? Refusal)
{
    public bool Usable => Pipe >= 0;
}

public sealed record SiteOutcome(int Site)
{
    public PlantType? Plant { get; init; }
    public OutletOption[] Outlets { get; init; } = [];
    public OutletOption? Outlet { get; init; }
    /// <summary>Plant, site preparation and oil outlet; exact.</summary>
    public double Fixed { get; init; } = double.PositiveInfinity;
    /// <summary>Fixed part plus the table estimate of the gathering network.</summary>
    public double Estimate { get; init; } = double.PositiveInfinity;
    /// <summary>Fixed part plus the lower bound of the gathering network.</summary>
    public double LowerBound { get; init; } = double.PositiveInfinity;
    /// <summary>Best of the searches started from different trees.</summary>
    public SearchResult? Search { get; init; }
    /// <summary>Exact price of the gathering tree taken from the estimate table as is, before any improvement.</summary>
    public double TableTreeCost { get; init; } = double.PositiveInfinity;
    /// <summary>Exactly verified total; infinite until the site is verified.</summary>
    public double Total => Search is { Evaluation.Feasible: true } ? Fixed + Search.Evaluation.Cost : double.PositiveInfinity;
    public bool Verified => Search != null;
}

public sealed record PlacementResult(SiteOutcome[] Sites, int Best, double LowerBound,
    TimeSpan GroupsTime, TimeSpan EstimateTableTime, TimeSpan BoundTableTime, TimeSpan VerifyTime,
    int Sized, GroupTable Groups, TopologyTable EstimateTable, TopologyTable BoundTable, SolverOptions Options)
{
    public bool Found => Best >= 0;
    public SiteOutcome? BestSite => Best >= 0 ? Sites[Best] : null;
    /// <summary>Distance to the lower bound as a share of the whole price.</summary>
    public double Gap => Found ? Math.Max(0, (BestSite!.Total - LowerBound) / BestSite.Total) : double.NaN;
    /// <summary>The same distance as a share of the pipelines alone; the plant price is equal for all sites.</summary>
    public double NetworkGap => Found ? Math.Max(0, (BestSite!.Total - LowerBound) / (BestSite.Total - BestSite.Plant!.Price)) : double.NaN;
    public int VerifiedCount => Sites.Count(s => s.Verified);

    /// <summary>Trees a search can start from, most informed first.</summary>
    public (StartKind Kind, GatherTree Tree)[] StartTrees(int site, TreeEvaluator evaluator)
    {
        var scenario = Groups.Scenario;
        var list = new List<(StartKind, GatherTree)>();
        if (EstimateTable.Trace(site) is { } estimated) list.Add((StartKind.EstimateTable, estimated));
        if (BoundTable.Trace(site) is { } bounded) list.Add((StartKind.BoundTable, bounded));
        if (Options.FlowStart) list.Add((StartKind.Flow, new FlowRelaxation(scenario, Groups).Best(site, evaluator)));
        list.Add((StartKind.SpanningTree, GatherTree.Prim(scenario, Groups, site)));
        list.Add((StartKind.Star, GatherTree.Star(scenario)));
        return list.ToArray();
    }
}

public enum StartKind { EstimateTable, BoundTable, Flow, SpanningTree, Star }

/// <param name="VerifyAll">Verify every site instead of stopping at the lower bound; for checks and comparisons.</param>
/// <param name="FlowStart">Add the tree of the flow relaxation to the starting trees of the search.</param>
public sealed record SolverOptions(int Levels = 16, int BoundLevels = 32, bool FlatTable = false, int Beam = 16, bool VerifyAll = false,
    bool FlowStart = true);

/// <summary>Choice made without the topology tables. <see cref="Site"/> is −1 when nothing feasible was found.</summary>
public sealed record TablelessResult(int Site, double Total, SearchResult? Search, int Sized, TimeSpan Time);

/// <summary>
/// One plant for the whole field: chooses the site, the tie-in and the gathering tree.
/// All sites are priced from two tables, then verified exactly in order of the estimate
/// until no remaining site can beat the best verified one.
/// </summary>
public sealed class PlacementSolver(Scenario scenario, SolverOptions? options = null)
{
    readonly SolverOptions options = options ?? new();

    public PlacementResult Solve()
    {
        var clock = Stopwatch.StartNew();
        var groups = new GroupTable(scenario);
        var groupsTime = clock.Elapsed;
        var estimate = new TopologyTable(scenario, new StrictHeadModel(groups, options.Levels, !options.FlatTable));
        var bound = new TopologyTable(scenario, new RelaxedHeadModel(groups, options.BoundLevels));

        var sites = new SiteOutcome[scenario.Sites];
        for (int site = 0; site < scenario.Sites; site++)
        {
            var outcome = Fixed(scenario, groups, site);
            sites[site] = outcome with
            {
                Estimate = outcome.Fixed + estimate.SiteCost(site),
                LowerBound = outcome.Fixed + bound.SiteCost(site)
            };
        }
        double lowerBound = sites.Min(s => s.LowerBound);

        clock.Restart();
        var evaluator = new TreeEvaluator(scenario, groups);
        var search = new LocalSearch(scenario, evaluator) { Beam = options.Beam };
        var result = new PlacementResult(sites, -1, lowerBound, groupsTime, estimate.Elapsed, bound.Elapsed, TimeSpan.Zero,
            0, groups, estimate, bound, options);
        int best = -1;
        double incumbent = double.PositiveInfinity;
        foreach (var candidate in sites.OrderBy(s => s.Estimate).ThenBy(s => s.LowerBound).ToArray())
        {
            if (!double.IsFinite(candidate.LowerBound) || candidate.LowerBound >= incumbent && !options.VerifyAll) continue;
            int site = candidate.Site;
            SearchResult? found = null;
            double tableTree = double.PositiveInfinity;
            int sizedBefore = evaluator.Sized;
            foreach (var (kind, tree) in result.StartTrees(site, evaluator))
            {
                var attempt = search.Improve(tree, site);
                if (kind == StartKind.EstimateTable) tableTree = attempt.StartCost;
                if (found == null || attempt.Evaluation.Cost < found.Evaluation.Cost) found = attempt;
            }
            sites[site] = candidate with { Search = found! with { Sized = evaluator.Sized - sizedBefore }, TableTreeCost = tableTree };
            if (sites[site].Total < incumbent) { incumbent = sites[site].Total; best = site; }
        }
        return result with { Best = best, VerifyTime = clock.Elapsed, Sized = evaluator.Sized };
    }

    /// <summary>
    /// The same choice without the topology tables: every site gets one starting tree (from the
    /// flow relaxation or the spanning tree), the trees are sized exactly, and the few cheapest
    /// sites go through the local search. This path has no lower bound, so it cannot say how
    /// good its answer is.
    /// </summary>
    public static TablelessResult SolveWithoutTables(Scenario scenario, GroupTable groups, StartKind start, int improved = 3)
    {
        var clock = Stopwatch.StartNew();
        var evaluator = new TreeEvaluator(scenario, groups);
        var search = new LocalSearch(scenario, evaluator);
        var relaxation = new FlowRelaxation(scenario, groups);
        var ranked = new List<(double Total, double Fixed, int Site, GatherTree Tree)>();
        for (int site = 0; site < scenario.Sites; site++)
        {
            double fixedPart = Fixed(scenario, groups, site).Fixed;
            if (!double.IsFinite(fixedPart)) continue;
            var tree = start switch
            {
                StartKind.Flow => relaxation.Best(site, evaluator),
                StartKind.SpanningTree => GatherTree.Prim(scenario, groups, site),
                _ => throw new ArgumentException("Only the flow relaxation and the spanning tree work without tables.", nameof(start))
            };
            double asIs = evaluator.Evaluate(tree, site).Cost;
            // A tree that fails the exact check is still ranked, by a price it cannot beat.
            ranked.Add((fixedPart + (double.IsFinite(asIs) ? asIs : 1e12 + evaluator.LowerEstimate(tree, site)), fixedPart, site, tree));
        }
        int best = -1;
        double total = double.PositiveInfinity;
        SearchResult? kept = null;
        foreach (var (_, fixedPart, site, tree) in ranked.OrderBy(r => r.Total).Take(improved))
        {
            var found = search.Improve(tree, site);
            if (fixedPart + found.Evaluation.Cost >= total) continue;
            total = fixedPart + found.Evaluation.Cost; best = site; kept = found;
        }
        return new(best, total, kept, evaluator.Sized, clock.Elapsed);
    }

    /// <summary>Part of the price that depends on the site alone: plant type, preparation and the best oil outlet.</summary>
    public static SiteOutcome Fixed(Scenario scenario, GroupTable groups, int site)
    {
        double peakLiquid = groups.Flow(scenario.FullMask).Max();
        var plant = scenario.Plants.Where(p => p.LiquidCapacity >= peakLiquid).MinBy(p => p.Price);
        var outlets = Enumerable.Range(0, scenario.Ties).Select(tie => Outlet(scenario, site, tie)).ToArray();
        var outlet = outlets.Where(o => o.Usable).MinBy(o => o.Cost);
        return new SiteOutcome(site)
        {
            Plant = plant, Outlets = outlets, Outlet = outlet,
            Fixed = plant == null || outlet == null ? double.PositiveInfinity : plant.Price + scenario.Site[site].PrepCost + outlet.Cost
        };
    }

    /// <summary>
    /// Cheapest oil line to the tie-in that the plant pump can feed in every month.
    /// <paramref name="oil"/> is the monthly oil rate of the plant; the whole field when omitted.
    /// </summary>
    public static OutletOption Outlet(Scenario scenario, int site, int tie, double[]? oil = null)
    {
        var s = scenario.Settings;
        int from = scenario.SiteStart + site, to = scenario.TieStart + tie;
        var data = scenario.Tie[tie];
        double length = scenario.Pairs.Metres(from, to), works = scenario.Pairs.Works(from, to);
        oil ??= Enumerable.Range(0, scenario.Months).Select(m => scenario.Pad.Sum(p => p.Oil[m])).ToArray();
        double peak = oil.Max();
        if (data.OilLimit is { } limit && peak > limit)
            return new(tie, -1, length, double.PositiveInfinity, $"приём до {limit:0} м³/сут, пик нефти {peak:0}");
        var profile = scenario.Pairs.Profile(from, to);
        double tieHead = data.PressurePa + s.HeadPerMetre * scenario.Terminals[to].Z;
        // Only the points that are the highest so far, seen from the tie-in, can have the lowest pressure.
        var crests = new List<(double Reach, double Lift)>();
        double top = double.NegativeInfinity;
        for (int i = profile.Distance.Length - 1; i >= 0; i--)
        {
            if (profile.Height[i] <= top) continue;
            top = profile.Height[i];
            crests.Add((length - profile.Distance[i], s.HeadPerMetre * top));
        }
        double startLift = s.HeadPerMetre * profile.Height[0];
        string refusal = "нет трубы по скорости";
        for (int d = 0; d < scenario.Pipes.Length; d++)
        {
            double diameter = scenario.Pipes[d].InnerDiameterM;
            if (Hydraulics.Velocity(peak, diameter) > s.MaxVelocity) continue;
            bool ok = true;
            foreach (double q in oil)
            {
                if (q <= 0) continue;
                double gradient = Hydraulics.Gradient(q, diameter, s);
                if (tieHead + gradient * length - startLift > s.PumpMaxPa) { ok = false; refusal = "не хватает напора насосов"; break; }
                foreach (var (reach, lift) in crests)
                    if (tieHead + gradient * reach - lift < s.MinProfilePa) { ok = false; refusal = "давление по профилю ниже минимума"; break; }
                if (!ok) break;
            }
            if (ok) return new(tie, d, length, works + scenario.Pipes[d].PricePerM * length, null);
        }
        return new(tie, -1, length, double.PositiveInfinity, refusal);
    }
}
