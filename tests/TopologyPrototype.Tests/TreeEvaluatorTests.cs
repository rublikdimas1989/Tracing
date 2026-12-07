using Xunit;

namespace TopologyPrototype.Tests;

public class TreeEvaluatorTests
{
    static Scenario Line(double length, double supplyPa, double padHeight = 0, double[]? liquid = null)
    {
        double[][] metres = [[0, length], [length, 0]];
        double[][] works = [[0, length * 5000], [length * 5000, 0]];
        liquid ??= [800, 1200, 600];
        return new Scenario
        {
            Settings = new(),
            Terminals = [new(0, TerminalKind.Pad, "КП", 0, 0, padHeight, 0), new(1, TerminalKind.Site, "П", length, 0, 0, 0)],
            Pads = 1, Junctions = 0, Sites = 1, Ties = 0, Months = liquid.Length,
            Pad = [new(liquid, liquid.Select(q => q * 0.6).ToArray(), supplyPa)],
            Site = [new(0)], Tie = [], Plants = [],
            Pipes = [new("89×6", 0.077, 2200), new("114×6", 0.102, 2900), new("159×6", 0.147, 4300), new("219×7", 0.205, 6500)],
            Pairs = PairMatrix.FromArrays(works, metres, [padHeight, 0])
        };
    }

    static int Expected(Scenario scenario)
    {
        var s = scenario.Settings;
        double length = scenario.Pairs.Metres(0, 1), rise = scenario.Terminals[0].Z;
        for (int d = 0; d < scenario.Pipes.Length; d++)
        {
            double diameter = scenario.Pipes[d].InnerDiameterM;
            bool ok = scenario.Pad[0].Liquid.All(q => q <= 0 ||
                Hydraulics.Velocity(q, diameter) <= s.MaxVelocity &&
                s.InletPa + Hydraulics.Gradient(q, diameter, s) * length - s.HeadPerMetre * rise <= scenario.Pad[0].SupplyPa &&
                s.InletPa + Hydraulics.Gradient(q, diameter, s) * length - s.HeadPerMetre * rise >= s.MinProfilePa);
            if (ok) return d;
        }
        return -1;
    }

    [Theory]
    [InlineData(1500, 3.0e6, 0)]
    [InlineData(4000, 1.5e6, 0)]
    [InlineData(4000, 1.0e6, 0)]
    [InlineData(9000, 0.9e6, 0)]
    [InlineData(4000, 1.0e6, 15)]
    [InlineData(4000, 1.0e6, -15)]
    public void SinglePipeIsTheCheapestThatKeepsTheLimits(double length, double supply, double padHeight)
    {
        var scenario = Line(length, supply, padHeight);
        var value = new TreeEvaluator(scenario, new GroupTable(scenario)).Evaluate(GatherTree.Star(scenario), 0);
        int expected = Expected(scenario);
        Assert.Equal(expected >= 0, value.Feasible);
        if (expected < 0) return;
        Assert.Equal(expected, value.Pipes[0]);
        Assert.Equal(length * (5000 + scenario.Pipes[expected].PricePerM), value.Cost, 3);
    }

    [Fact]
    public void PadTooHighAboveThePlantIsRefused()
    {
        // Low rates: friction is too small to hold the pressure at the top of the 60 m rise.
        var scenario = Line(2000, 3.0e6, padHeight: 60, liquid: [100, 150, 120]);
        var value = new TreeEvaluator(scenario, new GroupTable(scenario)).Evaluate(GatherTree.Star(scenario), 0);
        Assert.False(value.Feasible);
        Assert.True(new TreeEvaluator(scenario, new GroupTable(scenario)) { CheckProfile = false }.Evaluate(GatherTree.Star(scenario), 0).Feasible);
    }

    [Fact]
    public void JunctionWithOneLineIsRemoved()
    {
        var tree = new GatherTree([0, 1, 5, 6], [2, 3, 3, -1]).Normalize(pads: 2);
        Assert.Equal("6(0,1)", tree.Key());
    }

    [Fact]
    public void GradientGrowsWithFlowAndFallsWithDiameter()
    {
        var s = new Settings();
        Assert.True(Hydraulics.Gradient(2000, 0.147, s) > Hydraulics.Gradient(1000, 0.147, s));
        Assert.True(Hydraulics.Gradient(1000, 0.102, s) > Hydraulics.Gradient(1000, 0.147, s));
        Assert.Equal(0, Hydraulics.Gradient(0, 0.147, s));
        Assert.Equal(1000.0 / 86400 / (Math.PI * 0.1 * 0.1 / 4), Hydraulics.Velocity(1000, 0.1), 9);
    }
}
