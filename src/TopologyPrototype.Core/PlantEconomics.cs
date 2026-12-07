using System.Collections.Concurrent;

namespace TopologyPrototype;

/// <summary>One plant of a solution: where it stands, which pads it serves, its type and its oil outlet.</summary>
public sealed record PlantOutcome(int Site, int Mask, PlantType? Plant, OutletOption? Outlet, double Cost);

/// <summary>
/// Everything a plant costs besides the gathering network: the plant type for the peak rate of
/// its pads, site preparation and the oil line to a tie-in. Tie-ins are chosen for all plants
/// together, because a tie-in with an intake limit may not have room for two plants.
/// A plant without pads is not built and costs nothing. Safe for parallel use.
/// </summary>
public sealed class PlantEconomics(Scenario scenario, GroupTable groups)
{
    const int CacheLimit = 300_000;

    sealed record Entry(PlantType? Plant, OutletOption[] Outlets, int[] Usable, double[] Oil, double Base);

    readonly ConcurrentDictionary<(int Site, int Mask), Entry> cache = new();

    Entry Get(int site, int mask)
    {
        if (cache.TryGetValue((site, mask), out var known)) return known;
        if (cache.Count > CacheLimit) cache.Clear();
        return cache.GetOrAdd((site, mask), key =>
        {
            double peak = groups.Facts(key.Mask).PeakFlow;
            var oil = groups.Months(key.Mask).Oil;
            var plant = scenario.Plants.Where(p => p.LiquidCapacity >= peak).MinBy(p => p.Price);
            var outlets = Enumerable.Range(0, scenario.Ties).Select(tie => PlacementSolver.Outlet(scenario, key.Site, tie, oil)).ToArray();
            var usable = outlets.Where(o => o.Usable).OrderBy(o => o.Cost).Select(o => o.Tie).ToArray();
            return new(plant, outlets, usable, oil, plant == null ? double.PositiveInfinity : plant.Price + scenario.Site[key.Site].PrepCost);
        });
    }

    /// <summary>Total for plants at the given sites serving the given groups of pads; infinite if impossible.</summary>
    public double Cost(int[] sites, int[] masks) => Assign(sites, masks, out _);

    public PlantOutcome[] Describe(int[] sites, int[] masks)
    {
        double total = Assign(sites, masks, out var ties);
        return sites.Select((site, k) =>
        {
            if (masks[k] == 0) return new PlantOutcome(site, 0, null, null, 0);
            var entry = Get(site, masks[k]);
            var outlet = double.IsFinite(total) ? entry.Outlets[ties[k]] : null;
            return new PlantOutcome(site, masks[k], entry.Plant, outlet, outlet == null ? double.PositiveInfinity : entry.Base + outlet.Cost);
        }).ToArray();
    }

    /// <summary>All outlets of one plant, usable or refused, for reports.</summary>
    public OutletOption[] Outlets(int site, int mask) => Get(site, mask).Outlets;

    double Assign(int[] sites, int[] masks, out int[] ties)
    {
        int count = sites.Length;
        var chosen = ties = new int[count];
        var entries = new Entry?[count];
        double fixedPart = 0;
        for (int k = 0; k < count; k++)
        {
            if (masks[k] == 0) { chosen[k] = -1; continue; }
            var entry = entries[k] = Get(sites[k], masks[k]);
            if (entry.Usable.Length == 0 || double.IsInfinity(entry.Base)) return double.PositiveInfinity;
            fixedPart += entry.Base;
            chosen[k] = entry.Usable[0];
        }

        bool Fits(int[] pick)
        {
            for (int k = 0; k < count; k++)
            {
                if (entries[k] == null || scenario.Tie[pick[k]].OilLimit is not { } limit) continue;
                bool shared = false;
                for (int other = 0; other < k; other++) shared |= entries[other] != null && pick[other] == pick[k];
                if (shared) continue;
                for (int m = 0; m < scenario.Months; m++)
                {
                    double sum = 0;
                    for (int other = k; other < count; other++)
                        if (entries[other] != null && pick[other] == pick[k]) sum += entries[other]!.Oil[m];
                    if (sum > limit) return false;
                }
            }
            return true;
        }

        double outlets = 0;
        for (int k = 0; k < count; k++) if (entries[k] != null) outlets += entries[k]!.Outlets[chosen[k]].Cost;
        if (Fits(chosen)) return fixedPart + outlets;

        // The cheapest tie-ins do not have room for everyone: try all combinations.
        double best = double.PositiveInfinity;
        var pick = new int[count];
        var kept = (int[])chosen.Clone();
        void Search(int k, double sum)
        {
            if (sum >= best) return;
            if (k == count)
            {
                if (!Fits(pick)) return;
                best = sum; Array.Copy(pick, kept, count);
                return;
            }
            if (entries[k] == null) { pick[k] = -1; Search(k + 1, sum); return; }
            foreach (int tie in entries[k]!.Usable)
            {
                pick[k] = tie;
                Search(k + 1, sum + entries[k]!.Outlets[tie].Cost);
            }
        }
        Search(0, 0);
        Array.Copy(kept, chosen, count);
        return fixedPart + best;
    }
}
