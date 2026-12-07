using Xunit;

namespace TopologyPrototype.Tests;

public class FlowRelaxationTests
{
    /// <summary>Flat field without junction points: pads at the given places, one site, works proportional to distance.</summary>
    static Scenario Flat((double X, double Y)[] pads, (double X, double Y) site)
    {
        var points = pads.Append(site).ToArray();
        int n = points.Length;
        var metres = new double[n][];
        var works = new double[n][];
        for (int a = 0; a < n; a++)
        {
            metres[a] = new double[n]; works[a] = new double[n];
            for (int b = 0; b < n; b++)
            {
                metres[a][b] = Math.Sqrt(Math.Pow(points[a].X - points[b].X, 2) + Math.Pow(points[a].Y - points[b].Y, 2));
                works[a][b] = 5500 * metres[a][b];
            }
        }
        return new Scenario
        {
            Settings = new(),
            Terminals = points.Select((p, i) => new Terminal(i, i < pads.Length ? TerminalKind.Pad : TerminalKind.Site, $"T{i}", p.X, p.Y, 0, 0)).ToArray(),
            Pads = pads.Length, Junctions = 0, Sites = 1, Ties = 0, Months = 2,
            Pad = pads.Select(_ => new PadData([700, 900], [400, 500], 3e6)).ToArray(),
            Site = [new(0)], Tie = [], Plants = [],
            Pipes = [new("89×6", 0.077, 2200), new("114×6", 0.102, 2900), new("159×6", 0.147, 4300), new("219×7", 0.205, 6500)],
            Pairs = PairMatrix.FromArrays(works, metres, new double[n])
        };
    }

    [Fact]
    public void NeighbouringPadsFarFromTheSiteShareOneLine()
    {
        var scenario = Flat([(0, 0), (200, 300)], site: (5000, 0));
        var tree = new FlowRelaxation(scenario, new GroupTable(scenario)).Solve(0);
        Assert.Equal("1(0)", tree.Key());
    }

    [Fact]
    public void PadsOnOppositeSidesOfTheSiteKeepSeparateLines()
    {
        var scenario = Flat([(-3000, 0), (3000, 0)], site: (0, 0));
        var tree = new FlowRelaxation(scenario, new GroupTable(scenario)).Solve(0);
        Assert.Equal("0,1", tree.Key());
    }

    [Theory]
    [InlineData(1, 2.0, 4.0), InlineData(2, 2.0, 4.0), InlineData(3, 0.9, 1.6), InlineData(4, 0.9, 1.6)]
    public void EveryRunGivesATreeThatGathersAllPads(int seed, double low, double high)
    {
        var scenario = SyntheticScenario.Create(seed, new ScenarioSize(SupplyLowMPa: low, SupplyHighMPa: high));
        var relaxation = new FlowRelaxation(scenario, new GroupTable(scenario));
        for (int site = 0; site < scenario.Sites; site += 3)
        for (int run = 0; run < relaxation.Runs; run++)
        {
            var tree = relaxation.Solve(site, run);
            Assert.Equal(Enumerable.Range(0, scenario.Pads), tree.Terminal.Where(t => t < scenario.Pads).Order());
            Assert.All(tree.Terminal, t => Assert.True(t < scenario.SiteStart));
            var children = tree.Children(out var roots);
            Assert.NotEmpty(roots);
            for (int node = 0; node < tree.Count; node++)
            {
                if (tree.Terminal[node] >= scenario.Pads) Assert.True(children[node].Count >= 2, "a junction must join at least two lines");
                int at = node, hops = 0;
                while (at >= 0 && hops++ <= tree.Count) at = tree.Parent[at];
                Assert.True(at < 0, "every node must lead to the site");
            }
        }
    }

    [Theory]
    [InlineData(1, 2.0, 4.0), InlineData(5, 0.9, 1.6)]
    public void ChoiceWithoutTablesIsFeasibleAndNotBelowTheBound(int seed, double low, double high)
    {
        var scenario = SyntheticScenario.Create(seed, new ScenarioSize(SupplyLowMPa: low, SupplyHighMPa: high));
        var main = new PlacementSolver(scenario).Solve();
        foreach (var kind in new[] { StartKind.Flow, StartKind.SpanningTree })
        {
            var alone = PlacementSolver.SolveWithoutTables(scenario, main.Groups, kind);
            Assert.True(alone.Site >= 0);
            Assert.True(alone.Search!.Evaluation.Feasible);
            Assert.True(alone.Total >= main.LowerBound - 1e-3, $"{kind}: {alone.Total} is below the lower bound {main.LowerBound}");
        }
    }
}
