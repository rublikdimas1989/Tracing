using System.Globalization;
using System.Text;

namespace TopologyPrototype;

/// <summary>Map of the field with the chosen network, as a standalone SVG file.</summary>
public static class SvgReport
{
    public static string Render(Scenario scenario, SiteOutcome outcome) => Render(scenario,
        outcome.Search is { Evaluation.Feasible: true } search ? search.Tree : null, outcome.Search?.Evaluation.Pipes,
        [outcome.Site], [outcome.Outlet]);

    public static string Render(Scenario scenario, FieldSolution solution) => Render(scenario,
        solution.Tree, solution.Evaluation.Pipes, solution.Sites, solution.Plants.Select(p => p.Outlet).ToArray());

    static string Render(Scenario scenario, GatherTree? tree, int[]? pipes, int[] sites, OutletOption?[] outlets)
    {
        var terrain = scenario.Terrain ?? throw new InvalidOperationException("Сценарий без рельефа нельзя нарисовать.");
        const double scale = 8;
        var text = new StringBuilder();
        string N(double value) => value.ToString("0.#", CultureInfo.InvariantCulture);
        double side = (terrain.Width - 1) * scale, tall = (terrain.Height - 1) * scale;
        text.AppendLine($"<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"-20 -20 {N(side + 40)} {N(tall + 110)}\" font-family=\"sans-serif\" font-size=\"13\">");
        text.AppendLine("<style>.map text{paint-order:stroke;stroke:#ffffff;stroke-width:3px;stroke-linejoin:round}</style>");
        text.AppendLine($"<rect x=\"-20\" y=\"-20\" width=\"{N(side + 40)}\" height=\"{N(tall + 110)}\" fill=\"#ffffff\"/>");
        text.AppendLine($"<rect x=\"0\" y=\"0\" width=\"{N(side)}\" height=\"{N(tall)}\" fill=\"#f4f1e8\" stroke=\"#b8b2a0\"/>");

        double low = terrain.Elevation.Min(), high = terrain.Elevation.Max();
        const int block = 4;
        for (int y = 0; y + 1 < terrain.Height; y += block)
        for (int x = 0; x + 1 < terrain.Width; x += block)
        {
            double share = (terrain.Elevation[terrain.Vertex(x, y)] - low) / Math.Max(1, high - low);
            text.AppendLine($"<rect x=\"{N(x * scale)}\" y=\"{N(y * scale)}\" width=\"{N(Math.Min(block, terrain.Width - 1 - x) * scale)}\" height=\"{N(Math.Min(block, terrain.Height - 1 - y) * scale)}\" fill=\"#7a5a2a\" fill-opacity=\"{(share * 0.28).ToString("0.###", CultureInfo.InvariantCulture)}\"/>");
        }
        for (int y = 0; y < terrain.Height; y++)
        for (int x = 0; x < terrain.Width;)
        {
            double factor = terrain.Factor[terrain.Vertex(x, y)];
            int end = x;
            while (end < terrain.Width && terrain.Factor[terrain.Vertex(end, y)] == factor) end++;
            if (factor > 1)
                text.AppendLine($"<rect x=\"{N((x - 0.5) * scale)}\" y=\"{N((y - 0.5) * scale)}\" width=\"{N((end - x) * scale)}\" height=\"{N(scale)}\" fill=\"{(factor > 2.5 ? "#4f8fd6" : "#9cc7a0")}\" fill-opacity=\"0.75\"/>");
            x = end;
        }

        string Path(int from, int to)
        {
            var profile = scenario.Pairs.Profile(from, to);
            return string.Join(" ", profile.Vertices.Select((v, i) =>
            {
                var (x, y) = terrain.Cellof(v);
                return $"{(i == 0 ? "M" : "L")}{N(x * scale)} {N(y * scale)}";
            }));
        }

        text.AppendLine("<g class=\"map\">");
        var roots = sites.Select(site => scenario.SiteStart + site).ToArray();
        if (tree != null && pipes != null)
        {
            for (int i = 0; i < tree.Count; i++)
            {
                int to = tree.Parent[i] < 0 ? roots[-1 - tree.Parent[i]] : tree.Terminal[tree.Parent[i]];
                double diameter = scenario.Pipes[pipes[i]].InnerDiameterM;
                text.AppendLine($"<path d=\"{Path(tree.Terminal[i], to)}\" fill=\"none\" stroke=\"#c0392b\" stroke-width=\"{N(1.2 + diameter * 18)}\" stroke-linejoin=\"round\" stroke-linecap=\"round\"/>");
            }
        }
        for (int k = 0; k < roots.Length; k++)
            if (outlets[k] is { } outlet)
                text.AppendLine($"<path d=\"{Path(roots[k], scenario.TieStart + outlet.Tie)}\" fill=\"none\" stroke=\"#1f3a93\" stroke-width=\"{N(1.2 + scenario.Pipes[outlet.Pipe].InnerDiameterM * 18)}\" stroke-dasharray=\"9 5\"/>");

        var used = tree?.Terminal.ToHashSet() ?? [];
        foreach (var t in scenario.Terminals)
        {
            double x = t.X / terrain.Cell * scale, y = t.Y / terrain.Cell * scale;
            switch (t.Kind)
            {
                case TerminalKind.Junction:
                    text.AppendLine(used.Contains(t.Index)
                        ? $"<circle cx=\"{N(x)}\" cy=\"{N(y)}\" r=\"4.5\" fill=\"#ffffff\" stroke=\"#c0392b\" stroke-width=\"2\"/><text x=\"{N(x + 7)}\" y=\"{N(y - 6)}\" fill=\"#7b241c\">{t.Name}</text>"
                        : $"<circle cx=\"{N(x)}\" cy=\"{N(y)}\" r=\"2.2\" fill=\"#8a8a8a\"/>");
                    break;
                case TerminalKind.Pad:
                    text.AppendLine($"<circle cx=\"{N(x)}\" cy=\"{N(y)}\" r=\"6\" fill=\"#1b1b1b\"/><text x=\"{N(x + 9)}\" y=\"{N(y + 5)}\" font-weight=\"bold\">{t.Name}</text>");
                    break;
                case TerminalKind.Site:
                    bool chosen = roots.Contains(t.Index);
                    text.AppendLine($"<rect x=\"{N(x - (chosen ? 9 : 5))}\" y=\"{N(y - (chosen ? 9 : 5))}\" width=\"{(chosen ? 18 : 10)}\" height=\"{(chosen ? 18 : 10)}\" fill=\"{(chosen ? "#e67e22" : "#ffffff")}\" stroke=\"#a04000\" stroke-width=\"{(chosen ? 2.5 : 1.2)}\"/>");
                    if (chosen) text.AppendLine($"<text x=\"{N(x + 14)}\" y=\"{N(y - 12)}\" font-weight=\"bold\" fill=\"#a04000\">БУОС ({t.Name})</text>");
                    break;
                case TerminalKind.Tie:
                    bool taken = outlets.Any(o => o?.Tie == t.Index - scenario.TieStart);
                    text.AppendLine($"<path d=\"M{N(x)} {N(y - 9)} L{N(x + 8)} {N(y + 6)} L{N(x - 8)} {N(y + 6)} Z\" fill=\"{(taken ? "#1f3a93" : "#ffffff")}\" stroke=\"#1f3a93\" stroke-width=\"2\"/><text x=\"{N(Math.Min(x + 11, side - 40))}\" y=\"{N(y + 20)}\" fill=\"#1f3a93\">{t.Name}</text>");
                    break;
            }
        }

        text.AppendLine("</g>");
        double legend = tall + 46;
        text.AppendLine($"<g transform=\"translate(0 {N(legend)})\">");
        text.AppendLine("<circle cx=\"8\" cy=\"0\" r=\"6\" fill=\"#1b1b1b\"/><text x=\"20\" y=\"5\">КП</text>");
        text.AppendLine("<circle cx=\"70\" cy=\"0\" r=\"2.2\" fill=\"#8a8a8a\"/><text x=\"80\" y=\"5\">возможный узел</text>");
        text.AppendLine("<rect x=\"205\" y=\"-5\" width=\"10\" height=\"10\" fill=\"#ffffff\" stroke=\"#a04000\"/><text x=\"222\" y=\"5\">площадка-кандидат</text>");
        text.AppendLine("<path d=\"M380 -8 L388 6 L372 6 Z\" fill=\"#ffffff\" stroke=\"#1f3a93\" stroke-width=\"2\"/><text x=\"396\" y=\"5\">врезка</text>");
        text.AppendLine("<line x1=\"460\" y1=\"0\" x2=\"500\" y2=\"0\" stroke=\"#c0392b\" stroke-width=\"4\"/><text x=\"508\" y=\"5\">сбор</text>");
        text.AppendLine("<line x1=\"560\" y1=\"0\" x2=\"600\" y2=\"0\" stroke=\"#1f3a93\" stroke-width=\"3\" stroke-dasharray=\"9 5\"/><text x=\"608\" y=\"5\">нефть до врезки</text>");
        text.AppendLine("<rect x=\"740\" y=\"-6\" width=\"16\" height=\"12\" fill=\"#4f8fd6\"/><text x=\"762\" y=\"5\">река</text>");
        text.AppendLine("<rect x=\"815\" y=\"-6\" width=\"16\" height=\"12\" fill=\"#9cc7a0\"/><text x=\"837\" y=\"5\">болото</text>");
        text.AppendLine("</g>");
        text.AppendLine("</svg>");
        return text.ToString();
    }
}
