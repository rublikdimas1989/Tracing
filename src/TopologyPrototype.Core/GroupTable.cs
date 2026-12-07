using System.Numerics;

namespace TopologyPrototype;

/// <summary>
/// Hydraulic facts for every group of pads (bit mask): monthly flow, admissible pipes and
/// friction gradients. All searches share this table.
/// </summary>
public sealed class GroupTable
{
    public Scenario Scenario { get; }
    /// <summary>Month with the largest total liquid rate of the whole field.</summary>
    public int StarMonth { get; }
    /// <summary>Hydraulic head (pressure + ρ·g·z) limit at each pad.</summary>
    public double[] PadHeadCap { get; }
    /// <summary>Hydraulic head at the inlet of each candidate plant site.</summary>
    public double[] SiteHead { get; }
    public double MinSiteHead { get; }

    readonly double[][] flow, headCap;
    readonly bool[][] velocityOk;
    readonly double[][] gradPeak, gradStar, budgetLength;

    public GroupTable(Scenario scenario)
    {
        Scenario = scenario;
        var s = scenario.Settings;
        int pads = scenario.Pads, months = scenario.Months, pipes = scenario.Pipes.Length, masks = 1 << pads;
        StarMonth = Enumerable.Range(0, months).MaxBy(m => scenario.Pad.Sum(p => p.Liquid[m]));
        PadHeadCap = Enumerable.Range(0, pads).Select(i => scenario.Pad[i].SupplyPa + s.HeadPerMetre * scenario.Terminals[i].Z).ToArray();
        SiteHead = Enumerable.Range(0, scenario.Sites).Select(j => s.InletPa + s.HeadPerMetre * scenario.SiteTerminal(j).Z).ToArray();
        MinSiteHead = SiteHead.Min();

        flow = new double[masks][];
        velocityOk = new bool[masks][];
        gradPeak = new double[masks][];
        gradStar = new double[masks][];
        budgetLength = new double[masks][];
        var lowestCap = headCap = new double[masks][];
        flow[0] = new double[months];
        lowestCap[0] = Enumerable.Repeat(double.PositiveInfinity, months).ToArray();
        for (int mask = 1; mask < masks; mask++)
        {
            int pad = BitOperations.TrailingZeroCount(mask), rest = mask & (mask - 1);
            var q = flow[mask] = new double[months];
            var cap = lowestCap[mask] = new double[months];
            for (int m = 0; m < months; m++)
            {
                double own = scenario.Pad[pad].Liquid[m];
                q[m] = flow[rest][m] + own;
                cap[m] = own > 0 ? Math.Min(lowestCap[rest][m], PadHeadCap[pad]) : lowestCap[rest][m];
            }
            velocityOk[mask] = new bool[pipes];
            gradPeak[mask] = new double[pipes];
            gradStar[mask] = new double[pipes];
            budgetLength[mask] = new double[pipes];
            for (int d = 0; d < pipes; d++)
            {
                double diameter = scenario.Pipes[d].InnerDiameterM, peak = 0, reach = double.PositiveInfinity;
                bool ok = true;
                for (int m = 0; m < months; m++)
                {
                    if (q[m] <= 0) continue;
                    if (Hydraulics.Velocity(q[m], diameter) > s.MaxVelocity) ok = false;
                    double gradient = Hydraulics.Gradient(q[m], diameter, s);
                    peak = Math.Max(peak, gradient);
                    // Friction on one edge can never exceed the whole head available to the
                    // producing pads of the group in that month.
                    reach = Math.Min(reach, Math.Max(0, cap[m] - MinSiteHead) / gradient);
                }
                velocityOk[mask][d] = ok;
                gradPeak[mask][d] = peak;
                gradStar[mask][d] = Hydraulics.Gradient(q[StarMonth], diameter, s);
                budgetLength[mask][d] = reach;
            }
        }
    }

    public double[] Flow(int mask) => flow[mask];
    /// <summary>Per month: the lowest head limit among the pads of the group that produce in that month.</summary>
    public double[] HeadCap(int mask) => headCap[mask];
    public bool VelocityOk(int mask, int pipe) => velocityOk[mask][pipe];
    /// <summary>Largest monthly friction gradient of the group in the pipe, Pa/m.</summary>
    public double GradPeak(int mask, int pipe) => gradPeak[mask][pipe];
    /// <summary>Friction gradient in the month of the field's peak rate, Pa/m.</summary>
    public double GradStar(int mask, int pipe) => gradStar[mask][pipe];
    /// <summary>Longest single edge the pipe could ever serve for this group. A necessary condition only.</summary>
    public double BudgetLength(int mask, int pipe) => budgetLength[mask][pipe];

    /// <summary>Cheapest pipe that passes the necessary single-edge conditions; an optimistic rate, ₽/m.</summary>
    public double OptimisticRate(int mask, double length)
    {
        for (int d = 0; d < Scenario.Pipes.Length; d++)
            if (velocityOk[mask][d] && budgetLength[mask][d] >= length) return Scenario.Pipes[d].PricePerM;
        return double.PositiveInfinity;
    }
}
