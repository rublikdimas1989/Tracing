namespace TopologyPrototype;

/// <summary>A pipe that may carry a group over at most <see cref="MaxLength"/> metres.</summary>
public readonly record struct Offer(double MaxLength, double Price, int Pipe);

/// <summary>
/// What the table needs to know about hydraulics. A level is an upper limit of hydraulic
/// head at a terminal; an edge spends the difference between two levels on friction.
/// </summary>
public interface IRateModel
{
    int Levels { get; }
    /// <summary>Smallest admissible level difference along an edge: 1 for a strict model, 0 for a relaxation.</summary>
    int MinLevelDrop { get; }
    bool LeafAllowed(int pad, int level);
    /// <summary>Offers for a group crossing <paramref name="drop"/> levels, in ascending length and price.</summary>
    Offer[] Offers(int mask, int drop);
    /// <summary>Level at which the complete network must arrive at the site.</summary>
    int RootLevel(int site);
}

/// <summary>
/// Conservative model: every network it accepts satisfies the pad pressure limits in all
/// months. It sizes each edge for the group's worst month, so its price is an estimate
/// from above for the same topology. With <c>useElevation = false</c> it ignores terrain
/// heights, like a table calculated for a horizontal pipe.
/// </summary>
public sealed class StrictHeadModel : IRateModel
{
    readonly GroupTable groups;
    readonly double[] caps, siteHeads;
    readonly double bottom, step;

    public StrictHeadModel(GroupTable groups, int levels, bool useElevation = true)
    {
        this.groups = groups;
        var scenario = groups.Scenario;
        Levels = levels;
        caps = useElevation ? groups.PadHeadCap : scenario.Pad.Select(p => p.SupplyPa).ToArray();
        siteHeads = useElevation ? groups.SiteHead : Enumerable.Repeat(scenario.Settings.InletPa, scenario.Sites).ToArray();
        bottom = siteHeads.Min();
        step = (Math.Max(caps.Max(), siteHeads.Max()) - bottom) / (levels - 1);
    }

    public int Levels { get; }
    public int MinLevelDrop => 1;
    double Head(int level) => bottom + level * step;
    public bool LeafAllowed(int pad, int level) => Head(level) <= caps[pad] + 1e-6;
    public int RootLevel(int site) => Math.Min(Levels - 1, (int)Math.Ceiling((siteHeads[site] - bottom) / step - 1e-9));

    public Offer[] Offers(int mask, int drop)
    {
        var pipes = groups.Scenario.Pipes;
        var offers = new List<Offer>(pipes.Length);
        for (int d = 0; d < pipes.Length; d++)
        {
            if (!groups.VelocityOk(mask, d)) continue;
            double reach = drop * step / groups.GradPeak(mask, d);
            if (offers.Count == 0 || reach > offers[^1].MaxLength) offers.Add(new(reach, pipes[d].PricePerM, d));
        }
        return offers.ToArray();
    }
}

/// <summary>
/// Relaxation that yields a lower bound. It keeps only necessary conditions: velocity in all
/// months, the whole-head limit of a single edge, and the head balance of the peak month
/// with one extra level of slack per edge (which covers the rounding of true heads to levels).
/// </summary>
public sealed class RelaxedHeadModel : IRateModel
{
    readonly GroupTable groups;
    readonly double bottom, step;

    public RelaxedHeadModel(GroupTable groups, int levels)
    {
        this.groups = groups;
        Levels = levels;
        bottom = groups.MinSiteHead;
        step = (Math.Max(groups.PadHeadCap.Max(), groups.SiteHead.Max()) - bottom) / (levels - 1);
    }

    public int Levels { get; }
    public int MinLevelDrop => 0;
    double Head(int level) => bottom + level * step;

    public bool LeafAllowed(int pad, int level) =>
        groups.Scenario.Pad[pad].Liquid[groups.StarMonth] <= 0 || Head(level) <= groups.PadHeadCap[pad] + 1e-6;

    public int RootLevel(int site) => Math.Max(0, (int)Math.Floor((groups.SiteHead[site] - bottom) / step + 1e-9));

    public Offer[] Offers(int mask, int drop)
    {
        var pipes = groups.Scenario.Pipes;
        var offers = new List<Offer>(pipes.Length);
        for (int d = 0; d < pipes.Length; d++)
        {
            if (!groups.VelocityOk(mask, d)) continue;
            double gradient = groups.GradStar(mask, d);
            double reach = gradient > 0 ? (drop + 1) * step / gradient : double.PositiveInfinity;
            reach = Math.Min(reach, groups.BudgetLength(mask, d));
            if (offers.Count == 0 || reach > offers[^1].MaxLength) offers.Add(new(reach, pipes[d].PricePerM, d));
        }
        return offers.ToArray();
    }
}
