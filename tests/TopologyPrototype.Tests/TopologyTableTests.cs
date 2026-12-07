using System.Numerics;
using Xunit;

namespace TopologyPrototype.Tests;

public class TopologyTableTests
{
    /// <summary>No hydraulics at all: the price per metre depends only on how many pads the pipe serves.</summary>
    sealed class CountModel : IRateModel
    {
        public int Levels => 1;
        public int MinLevelDrop => 0;
        public bool LeafAllowed(int pad, int level) => true;
        public Offer[] Offers(int mask, int drop) => [new(double.PositiveInfinity, Rate(mask), 0)];
        public int RootLevel(int site) => 0;
        public static double Rate(int mask) => 3000 * Math.Sqrt(BitOperations.PopCount((uint)mask));
    }

    static Scenario Plain(int seed, int pads, int junctions)
    {
        var random = new Random(seed);
        int n = pads + junctions + 1;
        var points = Enumerable.Range(0, n).Select(_ => (X: random.NextDouble() * 5000, Y: random.NextDouble() * 5000)).ToArray();
        var metres = new double[n][];
        var works = new double[n][];
        for (int a = 0; a < n; a++) { metres[a] = new double[n]; works[a] = new double[n]; }
        for (int a = 0; a < n; a++)
        for (int b = a + 1; b < n; b++)
        {
            double length = Math.Sqrt(Math.Pow(points[a].X - points[b].X, 2) + Math.Pow(points[a].Y - points[b].Y, 2));
            metres[a][b] = metres[b][a] = length;
            works[a][b] = works[b][a] = length * (2000 + 6000 * random.NextDouble());
        }
        var terminals = Enumerable.Range(0, n).Select(i => new Terminal(i,
            i < pads ? TerminalKind.Pad : i < pads + junctions ? TerminalKind.Junction : TerminalKind.Site,
            $"T{i}", points[i].X, points[i].Y, 0, 0)).ToArray();
        return new Scenario
        {
            Settings = new(), Terminals = terminals, Pads = pads, Junctions = junctions, Sites = 1, Ties = 0, Months = 1,
            Pad = Enumerable.Range(0, pads).Select(_ => new PadData([500], [300], 3e6)).ToArray(),
            Site = [new(0)], Tie = [], Pipes = [new("only", 0.2, 0)], Plants = [],
            Pairs = PairMatrix.FromArrays(works, metres, new double[n])
        };
    }

    static double PlainCost(Scenario scenario, GatherTree tree)
    {
        var masks = TreeEvaluator.Masks(tree, scenario.Pads);
        var children = tree.Children(out _);
        double sum = 0;
        for (int i = 0; i < tree.Count; i++)
        {
            int to = tree.Parent[i] < 0 ? scenario.SiteStart : tree.Terminal[tree.Parent[i]];
            sum += scenario.Pairs.Works(tree.Terminal[i], to) + CountModel.Rate(masks[i]) * scenario.Pairs.Metres(tree.Terminal[i], to);
            if (children[i].Count > 0) sum += scenario.Settings.JunctionFee;
        }
        return sum;
    }

    [Theory]
    [InlineData(1), InlineData(2), InlineData(3), InlineData(4), InlineData(5), InlineData(6), InlineData(7), InlineData(8)]
    public void TableFindsTheCheapestOfAllTrees(int seed)
    {
        var scenario = Plain(seed, pads: 4, junctions: 2);
        var table = new TopologyTable(scenario, new CountModel());
        double cheapest = Enumeration.AllTrees(4, [4, 5]).Min(tree => PlainCost(scenario, tree));

        Assert.Equal(cheapest, table.SiteCost(0), 3);
        var traced = table.Trace(0);
        Assert.NotNull(traced);
        Assert.Equal(cheapest, PlainCost(scenario, traced), 3);
    }

    [Theory]
    [InlineData(1, 2.0, 4.0), InlineData(2, 2.0, 4.0), InlineData(3, 0.9, 1.6), InlineData(4, 0.9, 1.6)]
    public void EstimateTableTreeIsFeasibleAndPricedAsPromised(int seed, double low, double high)
    {
        var scenario = SyntheticScenario.Create(seed, new ScenarioSize(Pads: 8, Junctions: 20, Sites: 10, SupplyLowMPa: low, SupplyHighMPa: high));
        var groups = new GroupTable(scenario);
        var table = new TopologyTable(scenario, new StrictHeadModel(groups, 16));
        var evaluator = new TreeEvaluator(scenario, groups) { CheckProfile = false };
        int priced = 0;
        for (int site = 0; site < scenario.Sites; site++)
        {
            var tree = table.Trace(site);
            if (tree == null) continue;
            priced++;
            var asTable = evaluator.Evaluate(tree, site, fixedPipes: true);
            Assert.True(asTable.Feasible, $"site {site}: the pipes chosen by the table violate a limit");
            Assert.Equal(table.SiteCost(site), asTable.Cost, 2);
            var resized = evaluator.Evaluate(tree, site);
            Assert.True(resized.Cost <= table.SiteCost(site) + 1e-3);
        }
        Assert.True(priced > 0);
    }
}
