using System.Numerics;
using Xunit;

namespace TopologyPrototype.Tests;

public class FieldSolverTests
{
    [Theory]
    [InlineData(1), InlineData(2), InlineData(3)]
    public void PlantOfTheWholeFieldCostsWhatTheSinglePlantSolverSays(int seed)
    {
        var scenario = SyntheticScenario.Create(seed, new ScenarioSize(Pads: 6));
        var groups = new GroupTable(scenario);
        var economics = new PlantEconomics(scenario, groups);
        for (int site = 0; site < scenario.Sites; site++)
            Assert.Equal(PlacementSolver.Fixed(scenario, groups, site).Fixed, economics.Cost([site], [scenario.FullMask]), 3);
    }

    [Fact]
    public void PlantWithoutPadsCostsNothing()
    {
        var scenario = SyntheticScenario.Create(1, new ScenarioSize(Pads: 6));
        var economics = new PlantEconomics(scenario, new GroupTable(scenario));
        Assert.Equal(economics.Cost([3], [scenario.FullMask]), economics.Cost([3, 7], [scenario.FullMask, 0]), 3);
    }

    [Fact]
    public void TwoPlantsSharingATieInRespectItsIntakeLimit()
    {
        var scenario = SyntheticScenario.Create(2, new ScenarioSize(Pads: 8));
        var groups = new GroupTable(scenario);
        var economics = new PlantEconomics(scenario, groups);
        int[] sites = [0, 1], masks = [0b00001111, 0b11110000];
        var plants = economics.Describe(sites, masks);
        Assert.All(plants, p => Assert.NotNull(p.Outlet));
        foreach (var shared in plants.GroupBy(p => p.Outlet!.Tie))
        {
            if (scenario.Tie[shared.Key].OilLimit is not { } limit) continue;
            for (int m = 0; m < scenario.Months; m++)
                Assert.True(shared.Sum(p => groups.Months(p.Mask).Oil[m]) <= limit);
        }
        Assert.Equal(plants.Sum(p => p.Cost), economics.Cost(sites, masks), 3);
    }

    [Fact]
    public void NetworkOfTwoPlantsIsSizedAsTwoSeparateNetworks()
    {
        var scenario = SyntheticScenario.Create(4, new ScenarioSize(Pads: 8));
        var groups = new GroupTable(scenario);
        var evaluator = new TreeEvaluator(scenario, groups);
        int[] sites = [2, 11];
        var forest = GatherTree.Prim(scenario, groups, sites);
        var whole = evaluator.Evaluate(forest, sites);
        Assert.True(whole.Feasible);

        double sum = 0;
        for (int k = 0; k < sites.Length; k++)
        {
            // The part of plant k as a network of its own.
            var keep = Enumerable.Range(0, forest.Count).Where(i =>
            {
                int top = i;
                while (forest.Parent[top] >= 0) top = forest.Parent[top];
                return forest.Parent[top] == -1 - k;
            }).ToArray();
            var index = keep.Select((node, i) => (node, i)).ToDictionary(p => p.node, p => p.i);
            var part = new GatherTree(keep.Select(i => forest.Terminal[i]).ToArray(),
                keep.Select(i => forest.Parent[i] < 0 ? -1 : index[forest.Parent[i]]).ToArray());
            sum += new TreeEvaluator(scenario, groups).Evaluate(part, sites[k]).Cost;
        }
        Assert.Equal(sum, whole.Cost, 3);

        // The chosen pipes pass the check on their own and cost the same.
        var again = evaluator.Evaluate(new GatherTree(forest.Terminal, forest.Parent, whole.Pipes), sites, fixedPipes: true);
        Assert.True(again.Feasible);
        Assert.Equal(whole.Cost, again.Cost, 3);
    }

    [Theory]
    [InlineData(1, 2.0, 4.0), InlineData(5, 0.9, 1.6)]
    public void OnePlantAnswerLiesBetweenTheBoundAndTheFullTableAnswer(int seed, double low, double high)
    {
        var scenario = SyntheticScenario.Create(seed, new ScenarioSize(Pads: 8, SupplyLowMPa: low, SupplyHighMPa: high));
        var reference = new PlacementSolver(scenario).Solve();
        var result = new FieldSolver(scenario, new FieldOptions(Plants: 1, TablePads: 4)).Solve();
        Assert.NotNull(result.Best);
        Assert.True(result.Best!.Total >= reference.LowerBound - 1);
        Assert.True(result.Best.Total <= reference.BestSite!.Total * 1.02);
    }

    [Fact]
    public void LargeFieldAnswerGathersEveryPadOnceAndPassesTheExactCheck()
    {
        var size = new ScenarioSize(Pads: 16, Junctions: 40, Sites: 12, AreaKm: 15, CentroidSite: true);
        var scenario = SyntheticScenario.Create(3, size);
        Assert.Equal("ЦМ", scenario.SiteTerminal(scenario.Sites - 1).Name);
        var solver = new FieldSolver(scenario, new FieldOptions(MaxPlants: 2, Screen: 6, Improve: 2));
        var best = solver.Solve().Best;
        Assert.NotNull(best);

        Assert.Equal(scenario.Pads, best!.Tree.Terminal.Count(t => t < scenario.Pads));
        Assert.Equal(scenario.Pads, best.Tree.Terminal.Where(t => t < scenario.Pads).Distinct().Count());
        Assert.Equal(scenario.FullMask, best.Plants.Aggregate(0, (mask, p) => mask | p.Mask));
        Assert.Equal(scenario.Pads, best.Plants.Sum(p => BitOperations.PopCount((uint)p.Mask)));

        var check = new TreeEvaluator(scenario, solver.Groups).Evaluate(best.Tree, best.Sites, fixedPipes: true);
        Assert.True(check.Feasible);
        Assert.Equal(best.Evaluation.Cost, check.Cost, 3);
        Assert.Equal(best.Fixed, solver.Economics.Cost(best.Sites, best.Plants.Select(p => p.Mask).ToArray()), 3);

        // Bringing every pad to the centre of mass by its own pipe is a valid answer too, so it cannot be cheaper.
        var star = solver.Star(solver.CentroidSites(1));
        Assert.True(star == null || star.Total >= best.Total);
    }
}
