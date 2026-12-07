using Xunit;
using Xunit.Abstractions;

namespace TopologyPrototype.Tests;

public class BoundTests(ITestOutputHelper output)
{
    /// <summary>
    /// On a field small enough to enumerate, the true optimum of every site must lie between
    /// the lower bound table and what the search returns.
    /// </summary>
    [Theory]
    [InlineData(1, 2.0, 4.0), InlineData(2, 2.0, 4.0), InlineData(3, 2.0, 4.0)]
    [InlineData(4, 0.9, 1.6), InlineData(5, 0.9, 1.6), InlineData(6, 0.9, 1.6), InlineData(7, 0.7, 1.2), InlineData(8, 0.7, 1.2)]
    public void TrueOptimumLiesBetweenBoundAndSearch(int seed, double low, double high)
    {
        var scenario = SyntheticScenario.Create(seed, new ScenarioSize(Pads: 4, Junctions: 2, Sites: 4, Ties: 2, SupplyLowMPa: low, SupplyHighMPa: high));
        var result = new PlacementSolver(scenario, new SolverOptions(VerifyAll: true)).Solve();
        var evaluator = new TreeEvaluator(scenario, result.Groups);
        var trees = Enumeration.AllTrees(scenario.Pads, Enumerable.Range(scenario.JunctionStart, scenario.Junctions).ToArray());
        int exact = 0, feasible = 0;
        for (int site = 0; site < scenario.Sites; site++)
        {
            double optimum = trees.Min(tree => evaluator.Evaluate(tree, site).Cost);
            double bound = result.BoundTable.SiteCost(site);
            Assert.True(bound <= optimum + 1e-3, $"site {site}: bound {bound} above optimum {optimum}");
            var outcome = result.Sites[site];
            if (!double.IsFinite(outcome.Fixed)) continue;
            double searched = outcome.Search?.Evaluation.Cost ?? double.PositiveInfinity;
            Assert.True(searched >= optimum - 1e-3, $"site {site}: search {searched} below optimum {optimum}");
            if (!double.IsFinite(optimum)) continue;
            feasible++;
            if (searched <= optimum + 1e-3) exact++;
            output.WriteLine($"site {site}: bound {bound / 1e6:0.00}, optimum {optimum / 1e6:0.00}, search {searched / 1e6:0.00}");
        }
        output.WriteLine($"search reached the optimum on {exact} of {feasible} sites");
        Assert.True(exact >= feasible - 1, $"search missed the optimum on {feasible - exact} of {feasible} sites");
    }

    [Theory]
    [InlineData(1, 2.0, 4.0), InlineData(2, 2.0, 4.0), InlineData(3, 0.9, 1.6), InlineData(4, 0.9, 1.6)]
    public void BoundNeverExceedsAVerifiedSite(int seed, double low, double high)
    {
        var scenario = SyntheticScenario.Create(seed, new ScenarioSize(SupplyLowMPa: low, SupplyHighMPa: high));
        var all = new PlacementSolver(scenario, new SolverOptions(VerifyAll: true)).Solve();
        foreach (var site in all.Sites.Where(s => s.Verified))
            Assert.True(site.LowerBound <= site.Total + 1e-3, $"site {site.Site}: bound {site.LowerBound} above verified {site.Total}");

        var lazy = new PlacementSolver(scenario).Solve();
        Assert.True(lazy.Found);
        Assert.True(lazy.VerifiedCount <= all.VerifiedCount);
        Assert.Equal(all.BestSite!.Total, lazy.BestSite!.Total, 3);
        Assert.True(lazy.LowerBound <= lazy.BestSite.Total + 1e-3);
    }
}
