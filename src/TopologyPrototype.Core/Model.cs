namespace TopologyPrototype;

public enum TerminalKind { Pad, Junction, Site, Tie }

/// <summary>A named point of the network. Terminals are ordered: pads, junctions, sites, ties.</summary>
public sealed record Terminal(int Index, TerminalKind Kind, string Name, double X, double Y, double Z, int Vertex);

/// <summary>Monthly liquid and oil rates in m³/day and the highest admissible pressure at the pad, Pa.</summary>
public sealed record PadData(double[] Liquid, double[] Oil, double SupplyPa);

public sealed record SiteData(double PrepCost);

/// <summary>Receiving pressure at the tie-in, Pa, and an optional limit on oil intake, m³/day.</summary>
public sealed record TieData(double PressurePa, double? OilLimit);

public sealed record PipeType(string Name, double InnerDiameterM, double PricePerM);

public sealed record PlantType(string Name, double LiquidCapacity, double Price);

public sealed record Settings
{
    public double Density { get; init; } = 850;
    public double Viscosity { get; init; } = 1e-5;
    public double RoughnessM { get; init; } = 1e-4;
    public double MaxVelocity { get; init; } = 2.5;
    /// <summary>Pressure at the plant inlet, Pa.</summary>
    public double InletPa { get; init; } = 0.5e6;
    /// <summary>Lowest admissible pressure at any point of a pipe profile, Pa.</summary>
    public double MinProfilePa { get; init; } = 0.15e6;
    /// <summary>Highest pressure the plant can give to the oil outlet, Pa.</summary>
    public double PumpMaxPa { get; init; } = 6.3e6;
    public double JunctionFee { get; init; } = 1.5e6;
    /// <summary>Earthworks and laying per metre on ordinary ground; multiplied by the terrain factor.</summary>
    public double WorksPerM { get; init; } = 5500;
    /// <summary>Pipe rate used only to choose routes between terminals.</summary>
    public double ReferenceRate { get; init; } = 5000;

    public double HeadPerMetre => Density * 9.81;
}

/// <summary>Sampled route between two terminals: distance from the start and ground height.</summary>
public sealed record Profile(double[] Distance, double[] Height, int[] Vertices)
{
    public double Length => Distance[^1];
}

public sealed class Scenario
{
    public required Settings Settings { get; init; }
    public required Terminal[] Terminals { get; init; }
    public required int Pads { get; init; }
    public required int Junctions { get; init; }
    public required int Sites { get; init; }
    public required int Ties { get; init; }
    public required int Months { get; init; }
    public required PadData[] Pad { get; init; }
    public required SiteData[] Site { get; init; }
    public required TieData[] Tie { get; init; }
    /// <summary>Catalogue in ascending price order.</summary>
    public required PipeType[] Pipes { get; init; }
    public required PlantType[] Plants { get; init; }
    /// <summary>Absent when the pair matrix was given directly.</summary>
    public Terrain? Terrain { get; init; }
    public required PairMatrix Pairs { get; init; }

    public int JunctionStart => Pads;
    public int SiteStart => Pads + Junctions;
    public int TieStart => Pads + Junctions + Sites;
    /// <summary>Terminals that take part in the gathering network: pads, junctions and sites.</summary>
    public int GatheringTerminals => Pads + Junctions + Sites;
    public int FullMask => (1 << Pads) - 1;

    /// <summary>
    /// A part of the field as a scenario of its own: the given pads, some junction points and the
    /// receiving points, which may be any terminals. <paramref name="map"/> gives the original
    /// terminal of every terminal of the part.
    /// </summary>
    public Scenario Restrict(int[] pads, int[] junctions, int[] roots, out int[] map)
    {
        var kept = map = [.. pads, .. junctions, .. roots];
        int siteStart = pads.Length + junctions.Length;
        var terminals = kept.Select((t, i) => Terminals[t] with
        {
            Index = i,
            Kind = i < pads.Length ? TerminalKind.Pad : i < siteStart ? TerminalKind.Junction : TerminalKind.Site
        }).ToArray();
        return new Scenario
        {
            Settings = Settings, Terminals = terminals, Pads = pads.Length, Junctions = junctions.Length, Sites = roots.Length, Ties = 0,
            Months = Months, Pad = pads.Select(p => Pad[p]).ToArray(), Site = roots.Select(_ => new SiteData(0)).ToArray(), Tie = [],
            Pipes = Pipes, Plants = Plants, Terrain = Terrain, Pairs = Pairs.Select(kept)
        };
    }

    /// <summary>
    /// The same field with more junction candidates and more candidate sites at the given
    /// points; each point moves to the nearest grid vertex outside the river. New sites get the
    /// median preparation cost. Routes are found anew for all terminals.
    /// </summary>
    public Scenario Extend((double X, double Y, string Name)[] junctions, (double X, double Y, string Name)[] sites)
    {
        var terrain = Terrain ?? throw new InvalidOperationException("Сценарий без рельефа нельзя дополнить точками.");
        Terminal Snap((double X, double Y, string Name) point, TerminalKind kind)
        {
            int best = -1;
            double nearest = double.PositiveInfinity;
            for (int v = 0; v < terrain.Factor.Length; v++)
            {
                if (terrain.Factor[v] > 2.5) continue;
                var (x, y) = terrain.Point(v);
                double distance = (x - point.X) * (x - point.X) + (y - point.Y) * (y - point.Y);
                if (distance < nearest) { nearest = distance; best = v; }
            }
            var at = terrain.Point(best);
            return new(0, kind, point.Name, at.X, at.Y, terrain.Elevation[best], best);
        }
        var list = Terminals.Take(SiteStart).Concat(junctions.Select(j => Snap(j, TerminalKind.Junction)))
            .Concat(Terminals.Skip(SiteStart).Take(Sites)).Concat(sites.Select(s => Snap(s, TerminalKind.Site)))
            .Concat(Terminals.Skip(TieStart)).Select((t, i) => t with { Index = i }).ToArray();
        double prep = Site.Select(s => s.PrepCost).Order().ElementAt(Site.Length / 2);
        return new Scenario
        {
            Settings = Settings, Terminals = list, Pads = Pads, Junctions = Junctions + junctions.Length, Sites = Sites + sites.Length,
            Ties = Ties, Months = Months, Pad = Pad, Site = [.. Site, .. sites.Select(_ => new SiteData(prep))], Tie = Tie,
            Pipes = Pipes, Plants = Plants, Terrain = terrain, Pairs = PairMatrix.FromTerrain(terrain, list, Settings)
        };
    }

    public Terminal SiteTerminal(int site) => Terminals[SiteStart + site];
    public Terminal TieTerminal(int tie) => Terminals[TieStart + tie];
}
