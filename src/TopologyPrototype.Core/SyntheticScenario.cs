namespace TopologyPrototype;

/// <summary>Size of the test field. Pad pressure limits are drawn between the two supply values, MPa.</summary>
/// <param name="AreaKm">Side of the square field, km.</param>
/// <param name="CentroidSite">
/// Adds one more candidate site, named ЦМ, at the centre of mass of the pads weighted by their peak rates.
/// </param>
public sealed record ScenarioSize(int Pads = 10, int Junctions = 30, int Sites = 20, int Ties = 5, int Months = 36,
    double SupplyLowMPa = 2.0, double SupplyHighMPa = 4.0, double AreaKm = 12, bool CentroidSite = false);

/// <summary>Reproducible test field: terrain with a river and swamps, pads with declining production, candidate nodes, plant sites and tie-ins.</summary>
public static class SyntheticScenario
{
    public static Scenario Create(int seed, ScenarioSize? size = null, Settings? settings = null)
    {
        size ??= new();
        settings ??= new();
        if (size.Pads is < 2 or > 30) throw new ArgumentException("Число КП должно быть от 2 до 30.");
        var random = new Random(seed);
        double Range(double low, double high) => low + (high - low) * random.NextDouble();

        const double cell = 100;
        int width = (int)Math.Round(size.AreaKm * 1000 / cell) + 1, height = width;
        double scale = (width - 1) / 120.0;
        var factor = new double[width * height];
        var elevation = new double[width * height];
        Array.Fill(factor, 1.0);

        var hills = Enumerable.Range(0, (int)Math.Round(6 * scale * scale)).Select(_ => (X: Range(0, width), Y: Range(0, height),
            Sigma: Range(15, 40), Amplitude: Range(-22, 22))).ToArray();
        var swamps = Enumerable.Range(0, (int)Math.Round(4 * scale * scale)).Select(_ => (X: Range(10, width - 10), Y: Range(10, height - 10),
            A: Range(6, 16), B: Range(4, 10), Turn: Range(0, Math.PI))).ToArray();
        double riverX = Range(width * 40 / 121.0, width * 80 / 121.0), riverSwing = Range(6, 14), riverPhase = Range(0, Math.PI * 2), riverTilt = Range(-0.15, 0.15);
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            int v = y * width + x;
            elevation[v] = 60 + hills.Sum(h => h.Amplitude * Math.Exp(-((x - h.X) * (x - h.X) + (y - h.Y) * (y - h.Y)) / (2 * h.Sigma * h.Sigma)));
            foreach (var s in swamps)
            {
                double dx = x - s.X, dy = y - s.Y;
                double u = dx * Math.Cos(s.Turn) + dy * Math.Sin(s.Turn), w = -dx * Math.Sin(s.Turn) + dy * Math.Cos(s.Turn);
                if (u * u / (s.A * s.A) + w * w / (s.B * s.B) <= 1) factor[v] = 2.2;
            }
            double centre = riverX + riverSwing * Math.Sin(y / 18.0 + riverPhase) + riverTilt * (y - height / 2);
            if (Math.Abs(x - centre) <= 1.2) factor[v] = 7;
        }
        var terrain = new Terrain(width, height, cell, factor, elevation);

        var taken = new List<(int X, int Y)>();
        (int X, int Y) Place(int margin, double spacing, Func<int, int, bool>? accept = null)
        {
            for (int attempt = 0; attempt < 100000; attempt++)
            {
                int x = random.Next(margin, width - margin), y = random.Next(margin, height - margin);
                if (factor[y * width + x] > 2.5) continue;
                if (accept != null && !accept(x, y)) continue;
                double limit = attempt < 50000 ? spacing : spacing / 2;
                if (taken.Any(t => Math.Sqrt((t.X - x) * (t.X - x) + (t.Y - y) * (t.Y - y)) < limit)) continue;
                taken.Add((x, y));
                return (x, y);
            }
            throw new InvalidOperationException("Не удалось разместить точки на участке.");
        }

        var padPlaces = Enumerable.Range(0, size.Pads).Select(_ => Place(12, 12)).ToList();
        var junctionPlaces = Enumerable.Range(0, size.Junctions).Select(_ => Place(8, 5)).ToList();
        var sitePlaces = Enumerable.Range(0, size.Sites).Select(_ => Place(10, 6)).ToList();
        var tiePlaces = Enumerable.Range(0, size.Ties)
            .Select(_ => Place(1, 14, (x, y) => Math.Min(Math.Min(x, y), Math.Min(width - 1 - x, height - 1 - y)) <= 6)).ToList();

        var pads = new PadData[size.Pads];
        for (int i = 0; i < size.Pads; i++)
        {
            int start = random.Next(0, 11);
            double peak = Range(300, 1400), decline = Range(0.01, 0.04), cut = Range(0.1, 0.5);
            var liquid = new double[size.Months];
            var oil = new double[size.Months];
            for (int m = start; m < size.Months; m++)
            {
                int age = m - start;
                double ramp = age == 0 ? 0.5 : age == 1 ? 0.8 : 1;
                liquid[m] = Math.Round(peak * ramp * Math.Exp(-decline * age), 1);
                double water = cut + (0.9 - cut) * (1 - Math.Exp(-0.03 * age));
                oil[m] = Math.Round(liquid[m] * (1 - water), 1);
            }
            pads[i] = new(liquid, oil, Math.Round(Range(size.SupplyLowMPa, size.SupplyHighMPa), 2) * 1e6);
        }

        var sites = Enumerable.Range(0, size.Sites).Select(_ => new SiteData(Math.Round(Range(5, 40), 1) * 1e6)).ToList();
        double peakOil = Enumerable.Range(0, size.Months).Max(m => pads.Sum(p => p.Oil[m]));
        var ties = Enumerable.Range(0, size.Ties).Select(i => new TieData(Math.Round(Range(2.0, 3.5), 2) * 1e6,
            i % 2 == 1 ? Math.Round(peakOil * Range(0.5, 1.2)) : null)).ToArray();

        if (size.CentroidSite)
        {
            double weight = pads.Sum(p => p.Liquid.Max());
            double cx = Enumerable.Range(0, size.Pads).Sum(i => padPlaces[i].X * pads[i].Liquid.Max()) / weight;
            double cy = Enumerable.Range(0, size.Pads).Sum(i => padPlaces[i].Y * pads[i].Liquid.Max()) / weight;
            // The nearest free vertex that is not in the river.
            var at = Enumerable.Range(0, width * height).Select(v => (X: v % width, Y: v / width))
                .Where(p => factor[p.Y * width + p.X] <= 2.5 && !taken.Contains(p))
                .MinBy(p => (p.X - cx) * (p.X - cx) + (p.Y - cy) * (p.Y - cy));
            sitePlaces.Add(at);
            sites.Add(new SiteData(sites.Select(s => s.PrepCost).Order().ElementAt(sites.Count / 2)));
        }

        var terminals = new List<Terminal>();
        void Add(TerminalKind kind, string name, (int X, int Y) at)
        {
            int v = terrain.Vertex(at.X, at.Y);
            terminals.Add(new(terminals.Count, kind, name, at.X * cell, at.Y * cell, elevation[v], v));
        }
        for (int i = 0; i < size.Pads; i++) Add(TerminalKind.Pad, $"КП-{i + 1}", padPlaces[i]);
        for (int i = 0; i < size.Junctions; i++) Add(TerminalKind.Junction, $"У-{i + 1}", junctionPlaces[i]);
        for (int i = 0; i < sitePlaces.Count; i++) Add(TerminalKind.Site, i < size.Sites ? $"П-{i + 1}" : "ЦМ", sitePlaces[i]);
        for (int i = 0; i < size.Ties; i++) Add(TerminalKind.Tie, $"ВР-{i + 1}", tiePlaces[i]);

        PipeType[] pipes =
        [
            new("89×6", 0.077, 2200), new("114×6", 0.102, 2900), new("159×6", 0.147, 4300), new("219×7", 0.205, 6500),
            new("273×7", 0.259, 8600), new("325×8", 0.309, 10800), new("426×9", 0.408, 15500)
        ];
        PlantType[] plants =
        [
            new("БУОС-4000", 4000, 350e6), new("БУОС-8000", 8000, 520e6), new("БУОС-12000", 12000, 700e6), new("БУОС-20000", 20000, 950e6),
            new("БУОС-30000", 30000, 1250e6)
        ];

        return new Scenario
        {
            Settings = settings, Terminals = terminals.ToArray(), Pads = size.Pads, Junctions = size.Junctions,
            Sites = sitePlaces.Count, Ties = size.Ties, Months = size.Months, Pad = pads, Site = sites.ToArray(), Tie = ties,
            Pipes = pipes, Plants = plants, Terrain = terrain,
            Pairs = PairMatrix.FromTerrain(terrain, terminals, settings)
        };
    }
}
