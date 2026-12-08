using BuosPlacement;
using Tracing.Server.Hydraulics;

namespace Tracing.Server;

internal sealed partial class PlacementSearch
{
    // Set BUOS_FEM_TREE_ESTIMATE=0 to rank groups and sites by a separate line from every pad, as before.
    internal static bool FemTreeEstimates => Environment.GetEnvironmentVariable("BUOS_FEM_TREE_ESTIMATE") != "0";

    // Screening price of gathering for a group of pads at a site, with shared collectors.
    // A tree is grown from the site on the pair matrix with every pad's own tariff; then
    // each reach is priced for the production that actually passes through it, and every
    // pad that takes another line in pays for a junction. The answer is the cheaper of that
    // tree and of separate lines from every pad. Flat tariffs by kilometre, as in the other
    // screening prices; the fitted network still decides.
    sealed class FemTreeQuotes(PlacementInput input, PreliminaryPairs matrix, MstBands bands, double fee, double reference,
        CancellationToken token)
    {
        sealed record Members(int[] At, string[] Names, MstBands.Load[] Single, double[,] Between,
            Dictionary<ulong, MstBands.Load?> Loads);
        readonly Dictionary<string, Members?> groups = new(StringComparer.Ordinal);

        double Link(int from, int to, MstBands.Load load)
        {
            var m = matrix.Metric(from, to);
            if (!double.IsFinite(m.Cost) || !double.IsFinite(m.Metres)) return double.PositiveInfinity;
            return Math.Max(0, m.Cost - reference * m.Metres) + bands.Rate(load, m.Metres, token) * m.Metres;
        }

        Members? Prepare(int[] pads)
        {
            int n = pads.Length;
            if (n > FemTreeShape.MaxPads) return null;
            var names = pads.Select(p => input.Origins[p].Name).ToArray();
            if (names.Any(name => !matrix.PadIndex.ContainsKey(name))) return null;
            var at = names.Select(name => matrix.PadIndex[name]).ToArray();
            var single = names.Select(name => bands.Group([name])).ToArray();
            var between = new double[n, n];
            for (int i = 0; i < n; i++)
            for (int k = 0; k < n; k++)
            {
                token.ThrowIfCancellationRequested();
                bool joins = i != k && bands.Group(new[] { names[i], names[k] }.Order(StringComparer.Ordinal).ToArray()).Compatible;
                between[i, k] = joins ? Link(at[i], at[k], single[i]) : double.PositiveInfinity;
            }
            return new(at, names, single, between, new());
        }

        MstBands.Load? Load(Members group, ulong mask)
        {
            if (group.Loads.TryGetValue(mask, out var known)) return known;
            var names = group.Names.Where((_, i) => (mask & 1UL << i) != 0).Order(StringComparer.Ordinal).ToArray();
            var load = bands.Group(names);
            return group.Loads[mask] = load.Compatible ? load : null;
        }

        // Infinite when the pair matrix has no route for this group and site.
        internal double Gather(string key, int[] pads, int site)
        {
            if (!groups.TryGetValue(key, out var group)) groups[key] = group = Prepare(pads);
            if (group == null) return double.PositiveInfinity;
            int n = group.At.Length;
            int plant = matrix.Origins.Length + matrix.SiteIndex[input.Sites[site].Id];
            var toSite = new double[n];
            for (int i = 0; i < n; i++) toSite[i] = Link(group.At[i], plant, group.Single[i]);
            double separate = toSite.Sum();
            if (n == 1 || FemTreeShape.Grow(toSite, group.Between) is not { } receiver) return separate;
            var upstream = FemTreeShape.Upstream(receiver);
            double shared = fee * FemTreeShape.Junctions(receiver);
            for (int i = 0; i < n; i++)
            {
                if (Load(group, upstream[i]) is not { } load) return separate;
                shared += Link(group.At[i], receiver[i] < n ? group.At[receiver[i]] : plant, load);
            }
            return Math.Min(separate, shared);
        }
    }
}
