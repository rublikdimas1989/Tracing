using Xunit;

namespace TopologyPrototype.Tests;

public class WeightedSteinerTests
{
    static double Angle((double X, double Y) centre, (double X, double Y) a, (double X, double Y) b)
    {
        double ax = a.X - centre.X, ay = a.Y - centre.Y, bx = b.X - centre.X, by = b.Y - centre.Y;
        return Math.Acos((ax * bx + ay * by) / (Math.Sqrt(ax * ax + ay * ay) * Math.Sqrt(bx * bx + by * by))) * 180 / Math.PI;
    }

    [Fact]
    public void ThreeEqualArmsMeetAtEqualAngles()
    {
        (double X, double Y) a = (0, 0), b = (8000, 0), c = (3000, 6000);
        var point = WeightedSteiner.Equilibrium((4000, 1000), [(a, 1), (b, 1), (c, 1)]);
        Assert.InRange(Angle(point, a, b), 119, 121);
        Assert.InRange(Angle(point, b, c), 119, 121);
        Assert.InRange(Angle(point, c, a), 119, 121);
    }

    [Fact]
    public void HeavierArmPullsTheJunctionTowardsItsEnd()
    {
        (double X, double Y) a = (0, 0), b = (8000, 0), c = (4000, 6000);
        var even = WeightedSteiner.Equilibrium((4000, 2000), [(a, 1), (b, 1), (c, 1)]);
        var heavy = WeightedSteiner.Equilibrium((4000, 2000), [(a, 1), (b, 1), (c, 1.6)]);
        Assert.True(heavy.Y > even.Y + 500);
        Assert.InRange(heavy.X, 3990, 4010);
    }

    [Fact]
    public void ArmHeavierThanAllOthersTogetherHoldsThePointAtItsEnd()
    {
        (double X, double Y) a = (0, 0), b = (8000, 0), c = (4000, 6000);
        var point = WeightedSteiner.Equilibrium((4000, 2000), [(a, 1), (b, 1), (c, 2.5)]);
        Assert.InRange(Math.Sqrt((point.X - c.X) * (point.X - c.X) + (point.Y - c.Y) * (point.Y - c.Y)), 0, 100);
    }

    [Theory]
    [InlineData(1), InlineData(2)]
    public void LayoutGathersEveryPadAndPassesAsANetworkOfTheField(int seed)
    {
        var scenario = SyntheticScenario.Create(seed, new ScenarioSize(Pads: 14, Junctions: 30, Sites: 10, AreaKm: 14));
        var groups = new GroupTable(scenario);
        var steiner = new WeightedSteiner(scenario, groups);
        Assert.True(steiner.Rate(scenario.FullMask) > steiner.Rate(1));

        var layout = steiner.Build();
        Assert.NotNull(layout);
        for (int pad = 0; pad < scenario.Pads; pad++)
        {
            int at = pad, steps = 0;
            while (at >= 0 && steps++ < 100) at = layout!.Parent[at];
            Assert.Equal(-1, at);
        }

        var (extended, tree, site) = steiner.Place(layout!);
        Assert.Equal(scenario.Junctions + layout!.Junctions.Length, extended.Junctions);
        Assert.Equal("ТР", extended.SiteTerminal(site).Name);
        Assert.Equal(scenario.Pads, tree.Terminal.Count(t => t < scenario.Pads));
        // Old terminals keep their routes in the extended field.
        Assert.Equal(scenario.Pairs.Metres(0, scenario.SiteStart), extended.Pairs.Metres(0, extended.SiteStart), 6);
        Assert.Equal(scenario.Pairs.Metres(1, scenario.TieStart), extended.Pairs.Metres(1, extended.TieStart), 6);
    }

    [Fact]
    public void NetworkWithoutBranchingHasNoPointsToLetGo()
    {
        var scenario = SyntheticScenario.Create(1, new ScenarioSize(Pads: 8));
        var star = GatherTree.Star(scenario);
        var (extended, tree, points) = new WeightedSteiner(scenario, new GroupTable(scenario)).Free(star, [0]);
        Assert.Equal(0, points);
        Assert.Equal(scenario.Junctions, extended.Junctions);
        Assert.Equal(star.Key(), tree.Key());
    }

    [Theory]
    [InlineData(1), InlineData(3)]
    public void NetworkWithFreedBranchingPointsStillGathersEveryPad(int seed)
    {
        var scenario = SyntheticScenario.Create(seed, new ScenarioSize(Pads: 14, Junctions: 30, Sites: 10, AreaKm: 14));
        var solver = new FieldSolver(scenario, new FieldOptions(MaxPlants: 1));
        var site = solver.CentroidSites(1);
        var found = solver.Optimise(site);
        Assert.NotNull(found);
        Assert.Contains(found!.Tree.Parent, p => p >= 0);

        var (extended, tree, points) = new WeightedSteiner(scenario, solver.Groups).Free(found.Tree, site);
        Assert.Equal(scenario.Junctions + points, extended.Junctions);
        Assert.Equal(Enumerable.Range(0, scenario.Pads), tree.Terminal.Where(t => t < scenario.Pads).Order());
        Assert.All(tree.Terminal.Where(t => t >= scenario.Pads), t => Assert.InRange(t, scenario.SiteStart, extended.SiteStart - 1));
        Assert.Equal(scenario.FullMask, TreeEvaluator.Masks(tree, scenario.Pads).Where((_, i) => tree.Parent[i] < 0).Aggregate(0, (a, b) => a | b));

        // The network found before is a network of the wider field too and costs the same there.
        var wide = new FieldSolver(extended, new FieldOptions(MaxPlants: 1));
        Assert.Equal(found.Total, wide.Pack(found.Tree, site)!.Total, 0);
    }
}
