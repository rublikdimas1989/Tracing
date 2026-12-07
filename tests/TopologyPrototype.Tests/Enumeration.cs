namespace TopologyPrototype.Tests;

/// <summary>Every gathering tree of a tiny field, for comparison with the searches.</summary>
public static class Enumeration
{
    /// <summary>
    /// All trees in which each pad stands once and junction points may be used several times,
    /// every junction joining at least two lines. Feasible only for a handful of pads.
    /// </summary>
    public static List<GatherTree> AllTrees(int pads, int[] junctionTerminals)
    {
        var found = new Dictionary<string, GatherTree>();
        var chosen = new List<int>();
        void Choose(int from)
        {
            Build(chosen);
            if (chosen.Count == pads - 1) return;
            for (int j = from; j < junctionTerminals.Length; j++)
            {
                chosen.Add(junctionTerminals[j]);
                Choose(j);
                chosen.RemoveAt(chosen.Count - 1);
            }
        }
        void Build(List<int> junctions)
        {
            int n = pads + junctions.Count;
            var terminal = Enumerable.Range(0, pads).Concat(junctions).ToArray();
            var parent = new int[n];
            Array.Fill(parent, -1);
            while (true)
            {
                if (Valid(parent, pads))
                {
                    var tree = new GatherTree(terminal, (int[])parent.Clone());
                    found.TryAdd(tree.Key(), tree);
                }
                int i = 0;
                while (i < n && ++parent[i] == n) parent[i++] = -1;
                if (i == n) break;
            }
        }
        Choose(0);
        return found.Values.ToList();
    }

    static bool Valid(int[] parent, int pads)
    {
        int n = parent.Length;
        var degree = new int[n];
        for (int i = 0; i < n; i++)
        {
            if (parent[i] == i) return false;
            if (parent[i] >= 0) degree[parent[i]]++;
        }
        for (int i = pads; i < n; i++) if (degree[i] < 2) return false;
        for (int i = 0; i < n; i++)
        {
            int at = i, hops = 0;
            while (at >= 0 && hops <= n) { at = parent[at]; hops++; }
            if (at >= 0) return false;
        }
        return true;
    }
}
