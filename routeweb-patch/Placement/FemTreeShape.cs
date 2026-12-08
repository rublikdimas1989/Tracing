using System.Numerics;

namespace Tracing.Server;

// Shape of a screening tree for one group of pads at one site. No hydraulics here:
// the caller supplies the prices and prices the result.
internal static class FemTreeShape
{
    internal const int MaxPads = 63;

    // Grows a tree from the site over the pads, cheapest link first (Prim). toSite[i] is the
    // price of a line from pad i straight to the site, between[i,k] of a line from pad i to
    // pad k. Returns for every pad the pad that receives its line, or pads.Length for the
    // site; null when a pad cannot be reached at a finite price.
    internal static int[]? Grow(double[] toSite, double[,] between)
    {
        int n = toSite.Length;
        var cost = (double[])toSite.Clone();
        var receiver = Enumerable.Repeat(n, n).ToArray();
        var added = new bool[n];
        for (int count = 0; count < n; count++)
        {
            int next = -1;
            for (int i = 0; i < n; i++)
                if (!added[i] && double.IsFinite(cost[i]) && (next < 0 || cost[i] < cost[next])) next = i;
            if (next < 0) return null;
            added[next] = true;
            for (int i = 0; i < n; i++)
                if (!added[i] && between[i, next] < cost[i]) { cost[i] = between[i, next]; receiver[i] = next; }
        }
        return receiver;
    }

    // For every pad, the set of pads whose production leaves through its line, as a bit mask
    // (the pad itself included). The tree must lead every pad to the site.
    internal static ulong[] Upstream(int[] receiver)
    {
        int n = receiver.Length;
        if (n > MaxPads) throw new ArgumentException("Слишком много КП для одной группы.", nameof(receiver));
        var mask = new ulong[n];
        for (int i = 0; i < n; i++)
        {
            int at = i, steps = 0;
            while (at < n)
            {
                if (++steps > n) throw new ArgumentException("Дерево не приводит КП к площадке.", nameof(receiver));
                mask[at] |= 1UL << i;
                at = receiver[at];
            }
        }
        return mask;
    }

    // Pads that receive the line of another pad: each of them is a junction.
    internal static int Junctions(int[] receiver)
    {
        ulong hosts = 0;
        foreach (int to in receiver)
            if (to < receiver.Length) hosts |= 1UL << to;
        return BitOperations.PopCount(hosts);
    }
}
