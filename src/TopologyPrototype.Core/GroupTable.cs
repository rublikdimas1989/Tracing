using System.Collections.Concurrent;
using System.Numerics;

namespace TopologyPrototype;

/// <summary>What a search needs to know about a group of pads without looking at single months.</summary>
public sealed class GroupFacts
{
    /// <summary>Largest monthly liquid rate of the group, m³/day.</summary>
    public double PeakFlow;
    public bool[] VelocityOk = [];
    /// <summary>Per pipe: largest monthly friction gradient, Pa/m.</summary>
    public double[] GradPeak = [];
    /// <summary>Per pipe: friction gradient in the month of the field's peak rate, Pa/m.</summary>
    public double[] GradStar = [];
    /// <summary>Per pipe: longest single edge the pipe could ever serve for this group. A necessary condition only.</summary>
    public double[] BudgetLength = [];
}

/// <summary>Monthly data of a group of pads, needed for exact sizing.</summary>
public sealed class GroupMonths
{
    public double[] Flow = [];
    public double[] Oil = [];
    /// <summary>Per month: the lowest head limit among the pads of the group that produce in that month.</summary>
    public double[] HeadCap = [];
    /// <summary>Friction gradient by pipe and month, Pa/m.</summary>
    public double[][] Gradient = [];
}

/// <summary>
/// Hydraulic facts for groups of pads (bit masks). Small fields get all groups at once; on
/// larger fields a group is worked out when it is first asked for. Safe for parallel reads.
/// </summary>
public sealed class GroupTable
{
    const int DensePads = 12, FactsLimit = 600_000, MonthsLimit = 60_000;

    public Scenario Scenario { get; }
    /// <summary>Month with the largest total liquid rate of the whole field.</summary>
    public int StarMonth { get; }
    /// <summary>Hydraulic head (pressure + ρ·g·z) limit at each pad.</summary>
    public double[] PadHeadCap { get; }
    /// <summary>Hydraulic head at the inlet of each candidate plant site.</summary>
    public double[] SiteHead { get; }
    public double MinSiteHead { get; }

    readonly GroupFacts[]? denseFacts;
    readonly GroupMonths[]? denseMonths;
    readonly ConcurrentDictionary<int, GroupFacts> facts = new();
    readonly ConcurrentDictionary<int, GroupMonths> months = new();

    /// <param name="siteHead">Heads at the receiving points when they are not plant inlets.</param>
    public GroupTable(Scenario scenario, double[]? siteHead = null)
    {
        Scenario = scenario;
        var s = scenario.Settings;
        int pads = scenario.Pads;
        StarMonth = Enumerable.Range(0, scenario.Months).MaxBy(m => scenario.Pad.Sum(p => p.Liquid[m]));
        PadHeadCap = Enumerable.Range(0, pads).Select(i => scenario.Pad[i].SupplyPa + s.HeadPerMetre * scenario.Terminals[i].Z).ToArray();
        SiteHead = siteHead ?? Enumerable.Range(0, scenario.Sites).Select(j => s.InletPa + s.HeadPerMetre * scenario.SiteTerminal(j).Z).ToArray();
        MinSiteHead = SiteHead.Min();
        if (pads > DensePads) return;
        var allFacts = new GroupFacts[1 << pads];
        var allMonths = new GroupMonths[1 << pads];
        Parallel.For(0, 1 << pads, mask =>
        {
            allMonths[mask] = BuildMonths(mask);
            allFacts[mask] = BuildFacts(allMonths[mask]);
        });
        denseFacts = allFacts; denseMonths = allMonths;
    }

    public GroupFacts Facts(int mask)
    {
        if (denseFacts != null) return denseFacts[mask];
        if (facts.TryGetValue(mask, out var known)) return known;
        if (facts.Count > FactsLimit) facts.Clear();
        return facts.GetOrAdd(mask, m => BuildFacts(months.TryGetValue(m, out var kept) ? kept : BuildMonths(m)));
    }

    public GroupMonths Months(int mask)
    {
        if (denseMonths != null) return denseMonths[mask];
        if (months.TryGetValue(mask, out var known)) return known;
        if (months.Count > MonthsLimit) months.Clear();
        return months.GetOrAdd(mask, BuildMonths);
    }

    GroupMonths BuildMonths(int mask)
    {
        var scenario = Scenario;
        int count = scenario.Months, pipes = scenario.Pipes.Length;
        var flow = new double[count];
        var oil = new double[count];
        var cap = new double[count];
        Array.Fill(cap, double.PositiveInfinity);
        for (int rest = mask; rest != 0; rest &= rest - 1)
        {
            int pad = BitOperations.TrailingZeroCount(rest);
            var data = scenario.Pad[pad];
            for (int m = 0; m < count; m++)
            {
                double own = data.Liquid[m];
                if (own <= 0) continue;
                flow[m] += own; oil[m] += data.Oil[m];
                if (PadHeadCap[pad] < cap[m]) cap[m] = PadHeadCap[pad];
            }
        }
        var gradient = new double[pipes][];
        for (int d = 0; d < pipes; d++)
        {
            double diameter = scenario.Pipes[d].InnerDiameterM;
            var row = gradient[d] = new double[count];
            for (int m = 0; m < count; m++) row[m] = Hydraulics.Gradient(flow[m], diameter, scenario.Settings);
        }
        return new GroupMonths { Flow = flow, Oil = oil, HeadCap = cap, Gradient = gradient };
    }

    GroupFacts BuildFacts(GroupMonths data)
    {
        var s = Scenario.Settings;
        int count = Scenario.Months, pipes = Scenario.Pipes.Length;
        var made = new GroupFacts
        {
            PeakFlow = data.Flow.Max(), VelocityOk = new bool[pipes], GradPeak = new double[pipes],
            GradStar = new double[pipes], BudgetLength = new double[pipes]
        };
        for (int d = 0; d < pipes; d++)
        {
            double peak = 0, reach = double.PositiveInfinity;
            var gradient = data.Gradient[d];
            for (int m = 0; m < count; m++)
            {
                if (data.Flow[m] <= 0) continue;
                peak = Math.Max(peak, gradient[m]);
                // Friction on one edge can never exceed the whole head available to the
                // producing pads of the group in that month.
                reach = Math.Min(reach, Math.Max(0, data.HeadCap[m] - MinSiteHead) / gradient[m]);
            }
            made.VelocityOk[d] = Hydraulics.Velocity(made.PeakFlow, Scenario.Pipes[d].InnerDiameterM) <= s.MaxVelocity;
            made.GradPeak[d] = peak;
            made.GradStar[d] = gradient[StarMonth];
            made.BudgetLength[d] = reach;
        }
        return made;
    }

    public double[] Flow(int mask) => Months(mask).Flow;
    public double[] HeadCap(int mask) => Months(mask).HeadCap;
    public bool VelocityOk(int mask, int pipe) => Facts(mask).VelocityOk[pipe];
    /// <summary>Largest monthly friction gradient of the group in the pipe, Pa/m.</summary>
    public double GradPeak(int mask, int pipe) => Facts(mask).GradPeak[pipe];
    /// <summary>Friction gradient in the month of the field's peak rate, Pa/m.</summary>
    public double GradStar(int mask, int pipe) => Facts(mask).GradStar[pipe];
    /// <summary>Longest single edge the pipe could ever serve for this group. A necessary condition only.</summary>
    public double BudgetLength(int mask, int pipe) => Facts(mask).BudgetLength[pipe];

    /// <summary>Cheapest pipe that passes the necessary single-edge conditions; an optimistic rate, ₽/m.</summary>
    public double OptimisticRate(int mask, double length)
    {
        var group = Facts(mask);
        for (int d = 0; d < Scenario.Pipes.Length; d++)
            if (group.VelocityOk[d] && group.BudgetLength[d] >= length) return Scenario.Pipes[d].PricePerM;
        return double.PositiveInfinity;
    }
}
