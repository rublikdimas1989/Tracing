namespace Tracing.Server;

internal sealed partial class GatheringMst
{
    // Set BUOS_FEM_ESTIMATE_START=0 to search from the radial start and the pad collector only, as before.
    internal static bool FemEstimateStarts => Environment.GetEnvironmentVariable("BUOS_FEM_ESTIMATE_START") != "0";

    // Screening price of a whole gathering tree: the quotes the move proposals use, with the
    // tariff of every reach taken for all the pads upstream of it.
    double FemEstimate(Dictionary<int,int> tree)
    {
        double sum = tree.Values.Distinct().Count(i => i != root) * fee;
        foreach (var (from, to) in tree)
        {
            var load = bands.Group(Sources(tree, from));
            if (!load.Compatible) return double.PositiveInfinity;
            sum += map.FemMetric(terminals[from], terminals[to], bands.Rate(load, Straight(from, to), ct));
        }
        return sum;
    }

    // Follows the move proposals by their screening price alone, taking the largest drop at
    // every step, until none lowers it. No pipes are fitted here, so the walk can pass through
    // trees that a fitted comparison would not accept one move at a time. The result is one
    // more starting tree; the monthly fit and the bill decide whether it is kept.
    Dictionary<int,int> EstimateDescent(Dictionary<int,int> start)
    {
        var tree = new Dictionary<int,int>(start);
        double price = FemEstimate(tree);
        if (!double.IsFinite(price)) return tree;
        for (int step = 0; step < 4 * terminals.Count; step++)
        {
            ct.ThrowIfCancellationRequested();
            Dictionary<int,int>? next = null;
            double best = price - .01;
            foreach (var move in FemContacts(tree).Concat(PadSideInlets(tree)))
            {
                var moved = new Dictionary<int,int>(move.Parent);
                foreach (int joint in moved.Keys.Where(n => n > root).ToArray()) ContractEmptyJoint(moved, joint);
                if (!AdmissibleCollector(moved)) continue;
                double value = FemEstimate(moved);
                if (value < best) { best = value; next = moved; }
            }
            if (next == null) break;
            tree = next;
            price = best;
        }
        return tree;
    }
}
