using System.Diagnostics;
using System.Numerics;
using TopologyPrototype;

/// <summary>Console reports for fields with several plants.</summary>
static class FieldReport
{
    sealed record Variant(string Key, string Name, FieldSolution? Solution, double Seconds);

    sealed record Outcome(FieldSolver Solver, FieldResult Result, double Seconds, List<Variant> Variants, FreedField? Freed)
    {
        public Variant? Of(string key) => Variants.FirstOrDefault(v => v.Key == key);
    }

    static string Money(double value) => double.IsFinite(value) ? $"{value / 1e6:0.0}" : "—";
    static string Signed(double share) => double.IsFinite(share) ? share.ToString("+0.0%;−0.0%;0.0%") : "не проходит";

    static double Median(IEnumerable<double> source)
    {
        var sorted = source.Order().ToArray();
        return sorted.Length % 2 == 1 ? sorted[sorted.Length / 2] : (sorted[sorted.Length / 2 - 1] + sorted[sorted.Length / 2]) / 2;
    }

    static Outcome Compute(Scenario scenario, FieldOptions options)
    {
        var clock = Stopwatch.StartNew();
        var solver = new FieldSolver(scenario, options);
        var result = solver.Solve();
        double seconds = clock.Elapsed.TotalSeconds;
        var list = new List<Variant>
        {
            new("full", "полный алгоритм", result.Best, seconds),
            new("before", "он же без доводки (другие площадки, таблица на частях)", result.BeforeFinish, (result.ScreenTime + result.SearchTime).TotalSeconds),
            new("span", "старт только от остовного леса", result.SpanningOnly, double.NaN),
            new("flow", "старт только от потоковой релаксации", result.FlowOnly, double.NaN)
        };
        foreach (var (count, solution) in result.ByPlants)
            list.Add(new("k" + count, $"лучшее с {count} БУОС", solution, double.NaN));

        void Timed(string key, string name, Func<FieldSolution?> make)
        {
            clock.Restart();
            var solution = make();
            list.Add(new(key, name, solution, clock.Elapsed.TotalSeconds));
        }
        var centre = solver.CentroidSites(1);
        Timed("cm-star", "БУОС в центре масс, от каждой КП своя труба", () => solver.Star(centre));
        Timed("cm-opt", "БУОС в центре масс, сеть оптимизирована", () => solver.Optimise(centre));
        int plants = result.Best?.Sites.Length ?? 1;
        if (plants > 1)
        {
            var centres = solver.CentroidSites(plants);
            Timed("km-star", $"{plants} БУОС в центрах масс групп КП, свои трубы", () => solver.Star(centres));
            Timed("km-opt", $"{plants} БУОС в центрах масс групп КП, сеть оптимизирована", () => solver.Optimise(centres));
        }
        Timed("best-star", "лучшая из площадок, от каждой КП своя труба", () => Enumerable.Range(0, scenario.Sites)
            .Select(site => solver.Star([site])).Where(s => s != null).MinBy(s => s!.Total));

        // The weighted Steiner network: the plant and the junctions stand where the pulls of the
        // lines, proportional to their price per metre, are in balance. Its points are added to
        // the field as one more site (ТР) and as junction candidates (Ш-…).
        if (new WeightedSteiner(scenario, solver.Groups) is var steiner && steiner.Build() is { } layout)
        {
            var (extended, drawn, point) = steiner.Place(layout);
            var wide = new FieldSolver(extended, options);
            Timed("st-star", "БУОС в точке равновесия, от каждой КП своя труба", () => wide.Star([point]));
            Timed("st-asis", "БУОС в точке равновесия, сеть Штейнера с весами как есть", () => wide.Pack(drawn, [point]));
            Timed("st-polish", "то же после локального поиска и доводки", () => wide.Polish(drawn, [point]));
            Timed("st-opt", "БУОС в точке равновесия, сеть оптимизирована с нуля", () => wide.Optimise([point]));
            Timed("st-full", "полный алгоритм, точки Штейнера добавлены: площадка и узлы", () => wide.Solve().Best);
            Timed("st-junc", "полный алгоритм, точки Штейнера добавлены: только узлы", () => new FieldSolver(steiner.WithJunctions(layout), options).Solve().Best);
        }

        FreedField? freed = null;
        // The answer of the full algorithm turned into a Kirchhoff–Steiner network: its branching
        // points are let go to their balance and offered to the search as junction candidates.
        if (result.Best is { } found)
        {
            var (wider, moved, points) = new WeightedSteiner(scenario, solver.Groups).Free(found.Tree, found.Sites);
            var open = new FieldSolver(wider, options);
            Timed("ks-asis", $"лучшая сеть, точки ветвления в равновесии ({points} точек), как есть", () => open.Pack(moved, found.Sites));
            Timed("ks-polish", "она же и исходная после локального поиска и доводки", () =>
                new[] { open.Polish(moved, found.Sites), open.Polish(found.Tree, found.Sites) }.Where(s => s != null).MinBy(s => s!.Total));
            Timed("ks-loop", "то же, повторяя, пока сеть дешевеет", () => (freed = solver.FreePoints(found)).Solution);
        }
        return new(solver, result, seconds, list, freed);
    }

    public static void Run(int seed, ScenarioSize size, FieldOptions options, string? svg)
    {
        var clock = Stopwatch.StartNew();
        var scenario = SyntheticScenario.Create(seed, size);
        double pairsTime = clock.Elapsed.TotalSeconds;
        var outcome = Compute(scenario, options);
        var (solver, result) = (outcome.Solver, outcome.Result);
        var groups = solver.Groups;

        Console.WriteLine($"Сценарий {seed}: {scenario.Pads} КП, {scenario.Junctions} возможных узлов, {scenario.Sites} площадок" +
            (size.CentroidSite ? " (последняя, ЦМ, — в центре масс КП)" : "") + $", {scenario.Ties} врезок, {scenario.Months} мес.; поле {size.AreaKm:0.#}×{size.AreaKm:0.#} км");
        Console.WriteLine($"Пик жидкости {groups.Flow(scenario.FullMask).Max():0} м³/сут, " +
            $"пик нефти {Enumerable.Range(0, scenario.Months).Max(m => scenario.Pad.Sum(p => p.Oil[m])):0} м³/сут");
        Console.WriteLine();
        Console.WriteLine("Время");
        Console.WriteLine($"  рельеф и матрица пар трасс                         {pairsTime,7:0.00} с");
        Console.WriteLine($"  отбор наборов площадок ({result.SetsRanked} наборов) и стартовые сети  {result.ScreenTime.TotalSeconds,7:0.00} с");
        Console.WriteLine($"  локальный поиск ({result.Searches} запусков)                       {result.SearchTime.TotalSeconds,7:0.00} с");
        Console.WriteLine($"  доводка: перенос БУОС принят {result.SweepWins} раз, таблиц {result.Windows}, принято {result.WindowWins}   {result.FinishTime.TotalSeconds,7:0.00} с");
        Console.WriteLine($"  линий рассчитано точно: {solver.Evaluator.Sized}, из них оборвано по пределу перебора: {solver.Evaluator.Incomplete}");
        Console.WriteLine();
        if (result.Best is not { } best)
        {
            Console.WriteLine("Допустимого решения нет.");
            return;
        }
        Console.WriteLine($"Лучшее решение: {Money(best.Total)} млн ₽ — {best.Sites.Length} БУОС; установки и площадки " +
            $"{Money(best.Plants.Sum(p => p.Cost - p.Outlet!.Cost))}, нефтепроводы {Money(best.Plants.Sum(p => p.Outlet!.Cost))}, сбор {Money(best.Evaluation.Cost)}");
        Console.WriteLine("Нижней границы для полей больше 12 КП нет: это лучшее из найденного, а не доказанный оптимум.");
        Console.WriteLine();

        Console.WriteLine("БУОС");
        Console.WriteLine("  площадка  установка    КП  пик жидк., м³/сут  подготовка  врезка  нефтепровод, м   труба  стоимость, млн ₽");
        foreach (var plant in best.Plants)
            Console.WriteLine($"  {scenario.SiteTerminal(plant.Site).Name,-8}  {plant.Plant!.Name,-10}  {BitOperations.PopCount((uint)plant.Mask),3}  {groups.Flow(plant.Mask).Max(),17:0}  " +
                $"{Money(scenario.Site[plant.Site].PrepCost),10}  {scenario.TieTerminal(plant.Outlet!.Tie).Name,-6}  {plant.Outlet.Length,14:0}  {scenario.Pipes[plant.Outlet.Pipe].Name,6}  {Money(plant.Cost),16}");
        Console.WriteLine();

        void Network(Scenario field, GroupTable table, FieldSolution answer)
        {
            var tree = answer.Tree;
            var value = answer.Evaluation;
            var children = tree.Children(out var roots);
            Console.WriteLine("  откуда → куда              длина, м   труба   пик, м³/сут  стоимость, млн ₽  КП на участке");
            void Print(int node, int depth)
            {
                int to = tree.Parent[node] < 0 ? field.SiteStart + answer.Sites[-1 - tree.Parent[node]] : tree.Terminal[tree.Parent[node]];
                double length = field.Pairs.Metres(tree.Terminal[node], to);
                double cost = field.Pairs.Works(tree.Terminal[node], to) + field.Pipes[value.Pipes[node]].PricePerM * length;
                string label = new string(' ', depth * 2) + $"{field.Terminals[tree.Terminal[node]].Name} → {field.Terminals[to].Name}";
                var members = Enumerable.Range(0, field.Pads).Where(p => (value.Masks[node] & 1 << p) != 0).Select(p => (p + 1).ToString());
                Console.WriteLine($"  {label,-26} {length,8:0}  {field.Pipes[value.Pipes[node]].Name,6}  {table.Flow(value.Masks[node]).Max(),11:0}  {Money(cost),16}  {string.Join(",", members)}");
                foreach (int c in children[node]) Print(c, depth + 1);
            }
            for (int k = 0; k < answer.Sites.Length; k++)
                foreach (int r in roots.Where(r => tree.Parent[r] == -1 - k)) Print(r, 0);
            Console.WriteLine();
        }
        Console.WriteLine("Сеть сбора");
        Network(scenario, groups, best);

        Console.WriteLine("Сравнение вариантов, млн ₽");
        Console.WriteLine("  вариант                                                          БУОС  установки   нефть    сбор     итог   к полному  время, с");
        foreach (var variant in outcome.Variants)
        {
            string line = $"  {variant.Name,-62}";
            if (variant.Solution is { } s)
                line += $"  {s.Sites.Length,4}  {Money(s.Plants.Sum(p => p.Cost - p.Outlet!.Cost)),9}  {Money(s.Plants.Sum(p => p.Outlet!.Cost)),6}  {Money(s.Evaluation.Cost),6}  {Money(s.Total),7}  {Signed(s.Total / best.Total - 1),10}";
            else
                line += "  гидравлика не проходит ни с одной трубой каталога         ";
            Console.WriteLine(line + (double.IsNaN(variant.Seconds) ? "" : $"  {variant.Seconds,8:0.0}"));
        }

        var drawn = (Scenario: scenario, Solution: best);
        if (outcome.Freed is { Rounds: > 0 } freed)
        {
            drawn = (freed.Scenario, freed.Solution);
            int added = freed.Solution.Tree.Terminal.Count(t => freed.Scenario.Terminals[t].Name.StartsWith("Ш-"));
            Console.WriteLine();
            Console.WriteLine($"Сеть после освобождения точек ветвления: {Money(freed.Solution.Total)} млн ₽ ({Signed(freed.Solution.Total / best.Total - 1)}), " +
                $"сбор {Money(freed.Solution.Evaluation.Cost)}; кругов {freed.Rounds}, новых точек (Ш) в сети {added}. Площадки БУОС и врезки те же.");
            Network(freed.Scenario, freed.Solver.Groups, freed.Solution);
        }

        if (svg != null)
        {
            File.WriteAllText(svg, SvgReport.Render(drawn.Scenario, drawn.Solution));
            if (drawn.Scenario == scenario) Console.WriteLine();
            Console.WriteLine($"Схема сохранена: {svg}");
        }
    }

    public static void Bench(int seeds, ScenarioSize size, FieldOptions options)
    {
        Console.WriteLine($"{size.Pads} КП, {size.Junctions} узлов, {size.Sites} площадок + ЦМ, {size.Ties} врезок; поле {size.AreaKm:0.#}×{size.AreaKm:0.#} км; " +
            $"давление на КП {size.SupplyLowMPa:0.0#}–{size.SupplyHighMPa:0.0#} МПа; БУОС не больше {(options.Plants > 0 ? options.Plants : options.MaxPlants)}; таблица на частях до {options.TablePads} КП");
        Console.WriteLine();
        Console.WriteLine("Все столбцы после времени — полная стоимость варианта относительно полного алгоритма.");
        Console.WriteLine();
        string[] keys = ["before", "span", "flow", "k1", "cm-star", "cm-opt", "km-star", "km-opt", "best-star", "st-star", "st-asis", "st-polish", "st-opt", "st-full", "st-junc", "ks-asis", "ks-polish", "ks-loop"];
        Console.WriteLine("  сцен.  БУОС  итог, млн ₽  время, с  перенос/табл.  без доводки  только остов  только поток  один БУОС   ЦМ+звезда    ЦМ+сеть  K ЦМ+звезда  K ЦМ+сеть  лучш. звезда  ТР+звезда  Штейнер как есть  Штейнер+поиск    ТР+сеть  полный+точки Ш  полный+узлы Ш  КШ как есть  КШ+поиск  КШ повторы");
        var rows = new List<Outcome>();
        for (int seed = 1; seed <= seeds; seed++)
        {
            var outcome = Compute(SyntheticScenario.Create(seed, size), options);
            if (outcome.Result.Best is not { } best)
            {
                Console.WriteLine($"  {seed,5}  допустимого решения нет");
                continue;
            }
            rows.Add(outcome);
            string Cell(string key, int width) =>
                (outcome.Of(key) is { } v ? v.Solution is { } s ? Signed(s.Total / best.Total - 1) : "не проходит" : "—").PadLeft(width);
            Console.WriteLine($"  {seed,5}  {best.Sites.Length,4}  {Money(best.Total),11}  {outcome.Seconds,8:0.0}  {outcome.Result.SweepWins + "/" + outcome.Result.WindowWins + " из " + outcome.Result.Windows,13}" +
                $"  {Cell("before", 11)}  {Cell("span", 12)}  {Cell("flow", 12)}  {Cell("k1", 9)}  {Cell("cm-star", 10)}  {Cell("cm-opt", 9)}  {Cell("km-star", 11)}  {Cell("km-opt", 9)}  {Cell("best-star", 12)}  {Cell("st-star", 9)}  {Cell("st-asis", 16)}  {Cell("st-polish", 13)}  {Cell("st-opt", 9)}  {Cell("st-full", 14)}  {Cell("st-junc", 13)}  {Cell("ks-asis", 11)}  {Cell("ks-polish", 8)}  {Cell("ks-loop", 10)}");
        }
        if (rows.Count == 0) return;
        Console.WriteLine();
        Console.WriteLine($"Сценариев с решением: {rows.Count} из {seeds}");
        Console.WriteLine($"Число БУОС в лучшем решении: " + string.Join(", ", rows.GroupBy(r => r.Result.Best!.Sites.Length).OrderBy(g => g.Key)
            .Select(g => $"{g.Key} — в {g.Count()}")));
        Console.WriteLine($"Время полного алгоритма, с: медиана {Median(rows.Select(r => r.Seconds)):0.0}, максимум {rows.Max(r => r.Seconds):0.0}");
        Console.WriteLine($"Доводка улучшила ответ: переносом БУОС в {rows.Count(r => r.Result.SweepWins > 0)} из {rows.Count}, таблицей на части сети в {rows.Count(r => r.Result.WindowWins > 0)} из {rows.Count}");
        Console.WriteLine($"Линий рассчитано точно: медиана {Median(rows.Select(r => (double)r.Solver.Evaluator.Sized)):0}; оборвано по пределу перебора: всего {rows.Sum(r => r.Solver.Evaluator.Incomplete)}");
        Console.WriteLine("Полная стоимость варианта относительно полного алгоритма:");
        var names = new Dictionary<string, string>
        {
            ["before"] = "без доводки", ["span"] = "старт только от остовного леса", ["flow"] = "старт только от потоковой релаксации",
            ["k1"] = "лучшее с одним БУОС", ["cm-star"] = "БУОС в центре масс, свои трубы", ["cm-opt"] = "БУОС в центре масс, сеть оптимизирована",
            ["km-star"] = "K БУОС в центрах масс групп, свои трубы", ["km-opt"] = "K БУОС в центрах масс групп, сеть оптимизирована",
            ["best-star"] = "лучшая из площадок, свои трубы",
            ["st-star"] = "БУОС в точке равновесия, свои трубы", ["st-asis"] = "БУОС в точке равновесия, сеть Штейнера как есть",
            ["st-polish"] = "сеть Штейнера после поиска и доводки", ["st-opt"] = "БУОС в точке равновесия, сеть с нуля",
            ["st-full"] = "полный алгоритм + площадка и узлы Штейнера", ["st-junc"] = "полный алгоритм + только узлы Штейнера",
            ["ks-asis"] = "лучшая сеть с точками в равновесии, как есть", ["ks-polish"] = "она же после поиска и доводки",
            ["ks-loop"] = "то же с повторами, пока дешевеет"
        };
        foreach (string key in keys)
        {
            var present = rows.Where(r => r.Of(key) != null).ToArray();
            if (present.Length == 0) continue;
            var shares = present.Where(r => r.Of(key)!.Solution != null).Select(r => r.Of(key)!.Solution!.Total / r.Result.Best!.Total - 1).ToArray();
            string text = shares.Length == 0 ? "не проходит ни в одном сценарии"
                : $"медиана {Signed(Median(shares))}, от {Signed(shares.Min())} до {Signed(shares.Max())}, дороже в {shares.Count(v => v > 1e-9)} из {shares.Length}, дешевле в {shares.Count(v => v < -1e-9)}";
            if (shares.Length < present.Length) text += $"; не проходит по гидравлике в {present.Length - shares.Length} из {present.Length}";
            if (present.Length < rows.Count) text += $" (сценариев с несколькими БУОС: {present.Length})";
            var times = present.Select(r => r.Of(key)!.Seconds).Where(t => !double.IsNaN(t)).ToArray();
            if (times.Length > 0) text += $"; время, с: медиана {Median(times):0.0}";
            Console.WriteLine($"  {names[key] + ":",-52} {text}");
        }
    }
}
