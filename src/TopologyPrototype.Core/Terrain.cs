namespace TopologyPrototype;

/// <summary>Regular grid with a cost factor and a ground height at each vertex.</summary>
public sealed class Terrain(int width, int height, double cell, double[] factor, double[] elevation)
{
    public int Width { get; } = width;
    public int Height { get; } = height;
    public double Cell { get; } = cell;
    public double[] Factor { get; } = factor;
    public double[] Elevation { get; } = elevation;

    public int Vertex(int x, int y) => y * Width + x;
    public (int X, int Y) Cellof(int vertex) => (vertex % Width, vertex / Width);
    public (double X, double Y) Point(int vertex) => (vertex % Width * Cell, vertex / Width * Cell);
}

/// <summary>
/// Cheapest routes between all terminals, as in a precomputed route matrix:
/// civil works in roubles, length in metres and the ground profile of the route.
/// </summary>
public sealed class PairMatrix
{
    readonly double[][] works, metres;
    readonly Profile?[][] profiles;
    readonly Func<int, int, Profile> build;

    public int Count => works.Length;
    public double Works(int from, int to) => works[from][to];
    public double Metres(int from, int to) => metres[from][to];

    PairMatrix(double[][] works, double[][] metres, Func<int, int, Profile> build)
    {
        this.works = works; this.metres = metres; this.build = build;
        profiles = works.Select(row => new Profile?[row.Length]).ToArray();
    }

    /// <summary>Profile along the route, measured from <paramref name="from"/>.</summary>
    public Profile Profile(int from, int to)
    {
        var cached = Volatile.Read(ref profiles[from][to]);
        if (cached is not null) return cached;
        Profile made;
        if (from <= to) made = build(from, to);
        else
        {
            var forward = Profile(to, from);
            double length = forward.Length;
            made = new(forward.Distance.Reverse().Select(d => length - d).ToArray(),
                forward.Height.Reverse().ToArray(), forward.Vertices.Reverse().ToArray());
        }
        Volatile.Write(ref profiles[from][to], made);
        return made;
    }

    /// <summary>The same routes for a subset of terminals, renumbered in the given order.</summary>
    public PairMatrix Select(int[] terminals) => new(
        terminals.Select(a => terminals.Select(b => works[a][b]).ToArray()).ToArray(),
        terminals.Select(a => terminals.Select(b => metres[a][b]).ToArray()).ToArray(),
        (a, b) => Profile(terminals[a], terminals[b]));

    /// <summary>Straight two-point profiles; used where no terrain grid exists.</summary>
    public static PairMatrix FromArrays(double[][] works, double[][] metres, double[] heights) =>
        new(works, metres, (a, b) => new([0, metres[a][b]], [heights[a], heights[b]], []));

    public static PairMatrix FromTerrain(Terrain terrain, IReadOnlyList<Terminal> terminals, Settings settings)
    {
        int n = terminals.Count, vertices = terrain.Width * terrain.Height;
        var works = new double[n][];
        var metres = new double[n][];
        var previous = new int[n][];
        Parallel.For(0, n, source =>
        {
            var cost = new double[vertices];
            var civil = new double[vertices];
            var length = new double[vertices];
            var parent = new int[vertices];
            Array.Fill(cost, double.PositiveInfinity);
            Array.Fill(parent, -1);
            var queue = new PriorityQueue<int, double>();
            int start = terminals[source].Vertex;
            cost[start] = 0;
            queue.Enqueue(start, 0);
            while (queue.TryDequeue(out int v, out double priority))
            {
                if (priority > cost[v]) continue;
                var (x, y) = terrain.Cellof(v);
                for (int dy = -1; dy <= 1; dy++)
                for (int dx = -1; dx <= 1; dx++)
                {
                    if (dx == 0 && dy == 0) continue;
                    int nx = x + dx, ny = y + dy;
                    if (nx < 0 || ny < 0 || nx >= terrain.Width || ny >= terrain.Height) continue;
                    int w = terrain.Vertex(nx, ny);
                    double step = terrain.Cell * (dx != 0 && dy != 0 ? Math.Sqrt(2) : 1);
                    double work = step * settings.WorksPerM * (terrain.Factor[v] + terrain.Factor[w]) / 2;
                    double next = priority + work + step * settings.ReferenceRate;
                    if (next >= cost[w]) continue;
                    cost[w] = next; civil[w] = civil[v] + work; length[w] = length[v] + step; parent[w] = v;
                    queue.Enqueue(w, next);
                }
            }
            works[source] = terminals.Select(t => civil[t.Vertex]).ToArray();
            metres[source] = terminals.Select(t => length[t.Vertex]).ToArray();
            previous[source] = parent;
        });
        // One route per unordered pair, so that both directions share geometry and price.
        for (int a = 0; a < n; a++)
        for (int b = 0; b < a; b++) { works[a][b] = works[b][a]; metres[a][b] = metres[b][a]; }

        Profile Build(int from, int to)
        {
            var chain = new List<int>();
            for (int v = terminals[to].Vertex; v >= 0; v = previous[from][v]) chain.Add(v);
            chain.Reverse();
            var distance = new double[chain.Count];
            for (int i = 1; i < chain.Count; i++)
            {
                var (ax, ay) = terrain.Point(chain[i - 1]);
                var (bx, by) = terrain.Point(chain[i]);
                distance[i] = distance[i - 1] + Math.Sqrt((ax - bx) * (ax - bx) + (ay - by) * (ay - by));
            }
            return new(distance, chain.Select(v => terrain.Elevation[v]).ToArray(), chain.ToArray());
        }
        return new(works, metres, Build);
    }
}
