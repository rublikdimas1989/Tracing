using System.Diagnostics;
using System.Globalization;
using TopologyPrototype;

CultureInfo.DefaultThreadCurrentCulture = CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("ru-RU");
Console.OutputEncoding = System.Text.Encoding.UTF8;

if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
{
    Console.WriteLine("""
        Прототип выбора площадок БУОС, врезок и схемы сбора на синтетическом месторождении.

          run   [--seed 1] [--svg файл.svg]   один сценарий с подробным отчётом
          bench [--seeds 20]                  серия сценариев, сводная таблица

        Общие параметры:
          --pads 10 --junctions 30 --sites 20 --ties 5 --months 36   размер задачи (КП не больше 30)
          --supply 2:4        пределы давления на КП, МПа (чем ниже, тем жёстче гидравлика)
          --levels 16         число уровней напора в таблице оценки

        До 12 КП — один БУОС, полная таблица топологий и нижняя граница:
          --bound-levels 32   число уровней напора в таблице нижней границы
          --flat-table        оценка без учёта высот, как по таблице для горизонтальной трубы
          --no-flow           не добавлять к стартам поиска дерево потоковой релаксации

        Больше 12 КП (или --field) — несколько БУОС, таблица топологий на частях сети.
        По умолчанию узлов 3 на КП, площадок 30, сторона поля растёт как корень из числа КП;
        к площадкам добавляется площадка ЦМ в центре масс КП.
          --area 17           сторона поля, км
          --max-plants 3      наибольшее число БУОС
          --plants K          ровно столько БУОС
          --table-pads 10     наибольшая часть сети, которую перестраивает таблица, КП (0 — без таблиц)
          --table-junctions 20   узлов-кандидатов в таблице одной части
          --screen 16         наборов площадок на каждое число БУОС, для которых стартовые сети считаются точно
          --improve 4         наборов площадок на каждое число БУОС и вид старта, которые проходят локальный поиск
          --sweep 5           других площадок, на которые при доводке переносится каждый БУОС (0 — без переноса)
          --no-centroid       не добавлять площадку ЦМ
        """);
    return 0;
}

var values = new Dictionary<string, string>();
for (int i = 1; i < args.Length; i++)
{
    if (!args[i].StartsWith("--")) { Console.Error.WriteLine($"Непонятный параметр: {args[i]}"); return 2; }
    bool hasValue = i + 1 < args.Length && !args[i + 1].StartsWith("--");
    values[args[i][2..]] = hasValue ? args[++i] : "true";
}
int Number(string name, int fallback) => values.TryGetValue(name, out var v) ? int.Parse(v, CultureInfo.InvariantCulture) : fallback;

var supply = values.GetValueOrDefault("supply", "2:4").Split(':').Select(v => double.Parse(v, CultureInfo.InvariantCulture)).ToArray();
if (supply.Length != 2 || supply[0] > supply[1]) { Console.Error.WriteLine("Параметр --supply задаётся как нижний:верхний, МПа."); return 2; }
int padCount = Number("pads", 10);
bool field = padCount > 12 || values.ContainsKey("field");
bool large = padCount > 12;
var size = new ScenarioSize(padCount, Number("junctions", large ? 3 * padCount : 30), Number("sites", large ? 30 : 20), Number("ties", 5),
    Number("months", 36), supply[0], supply[1],
    values.TryGetValue("area", out var area) ? double.Parse(area, CultureInfo.InvariantCulture) : large ? Math.Round(12 * Math.Sqrt(padCount / 10.0)) : 12,
    field && !values.ContainsKey("no-centroid"));
var fieldOptions = new FieldOptions(Number("max-plants", 3), Number("plants", 0), Number("screen", 16), Number("improve", 4),
    Number("table-pads", 10), Number("table-junctions", 20), Number("levels", 16), SweepSites: Number("sweep", 5));
var options = new SolverOptions(Number("levels", 16), Number("bound-levels", 32), values.ContainsKey("flat-table"),
    FlowStart: !values.ContainsKey("no-flow"));

switch (args[0])
{
    case "run" when field: FieldReport.Run(Number("seed", 1), size, fieldOptions, values.GetValueOrDefault("svg")); return 0;
    case "bench" when field: FieldReport.Bench(Number("seeds", 10), size, fieldOptions); return 0;
    case "run": Run(Number("seed", 1), values.GetValueOrDefault("svg")); return 0;
    case "bench": Bench(Number("seeds", 20)); return 0;
    default: Console.Error.WriteLine($"Неизвестная команда: {args[0]}"); return 2;
}

static string Money(double value) => double.IsFinite(value) ? $"{value / 1e6:0.0}" : "—";

void Run(int seed, string? svg)
{
    var clock = Stopwatch.StartNew();
    var scenario = SyntheticScenario.Create(seed, size);
    var pairsTime = clock.Elapsed;
    var result = new PlacementSolver(scenario, options).Solve();
    var groups = result.Groups;
    string Name(int terminal) => scenario.Terminals[terminal].Name;

    Console.WriteLine($"Сценарий {seed}: {scenario.Pads} КП, {scenario.Junctions} возможных узлов, {scenario.Sites} площадок, {scenario.Ties} врезок, {scenario.Months} мес.");
    Console.WriteLine($"Пик жидкости {groups.Flow(scenario.FullMask).Max():0} м³/сут (месяц {groups.StarMonth + 1}), " +
        $"пик нефти {Enumerable.Range(0, scenario.Months).Max(m => scenario.Pad.Sum(p => p.Oil[m])):0} м³/сут");
    Console.WriteLine();
    Console.WriteLine("Время");
    Console.WriteLine($"  рельеф и матрица пар трасс            {pairsTime.TotalSeconds,7:0.00} с");
    Console.WriteLine($"  таблица групп КП                      {result.GroupsTime.TotalSeconds,7:0.00} с");
    Console.WriteLine($"  таблица топологий, оценка ({options.Levels} ур.)    {result.EstimateTableTime.TotalSeconds,7:0.00} с");
    Console.WriteLine($"  таблица топологий, граница ({options.BoundLevels} ур.)   {result.BoundTableTime.TotalSeconds,7:0.00} с");
    Console.WriteLine($"  точная проверка и улучшение           {result.VerifyTime.TotalSeconds,7:0.00} с");
    Console.WriteLine();

    Console.WriteLine("Площадки, млн ₽ (по возрастанию оценки)");
    Console.WriteLine("  площадка  врезка   пост.часть   оценка  нижн.гр.  схема из таблицы    итог  расчётов");
    foreach (var s in result.Sites.OrderBy(s => s.Estimate).ThenBy(s => s.LowerBound))
    {
        string tie = s.Outlet == null ? "—" : scenario.TieTerminal(s.Outlet.Tie).Name;
        string line = $"  {scenario.SiteTerminal(s.Site).Name,-8}  {tie,-6}  {Money(s.Fixed),10}  {Money(s.Estimate),7}  {Money(s.LowerBound),8}";
        if (s.Search is { } search)
            line += $"  {Money(s.Fixed + s.TableTreeCost),16}  {Money(s.Total),6}  {search.Sized,8}" + (s.Site == result.Best ? "  ← лучшая" : "");
        else
            line += double.IsFinite(s.LowerBound) ? "  отсечена: нижняя граница не лучше найденного" : "  недопустима";
        Console.WriteLine(line);
    }
    Console.WriteLine();
    if (result.BestSite is not { } best)
    {
        Console.WriteLine("Допустимого решения нет.");
        return;
    }
    Console.WriteLine($"Проверено площадок: {result.VerifiedCount} из {scenario.Sites}; деревьев рассчитано точно: {result.Sized}");
    Console.WriteLine($"Лучшее решение:  {Money(best.Total)} млн ₽");
    Console.WriteLine($"Нижняя граница:  {Money(result.LowerBound)} млн ₽ (ни одна площадка и схема в этой модели не дешевле)");
    Console.WriteLine($"Разрыв:          {result.Gap:P1} от полной стоимости, {result.NetworkGap:P1} от стоимости трубопроводов");
    Console.WriteLine();

    var tree = best.Search!.Tree;
    var value = best.Search.Evaluation;
    Console.WriteLine($"БУОС на площадке {scenario.SiteTerminal(best.Site).Name}: {best.Plant!.Name} {Money(best.Plant.Price)}, " +
        $"подготовка {Money(scenario.Site[best.Site].PrepCost)}, нефтепровод {Money(best.Outlet!.Cost)}, сбор {Money(value.Cost)} млн ₽");
    Console.WriteLine();
    Console.WriteLine("Сеть сбора");
    Console.WriteLine("  откуда → куда          длина, м   труба   пик, м³/сут  стоимость, млн ₽  КП на участке");
    var children = tree.Children(out var roots);
    void Print(int node, int depth)
    {
        int to = tree.Parent[node] < 0 ? scenario.SiteStart + best.Site : tree.Terminal[tree.Parent[node]];
        double length = scenario.Pairs.Metres(tree.Terminal[node], to);
        double cost = scenario.Pairs.Works(tree.Terminal[node], to) + scenario.Pipes[value.Pipes[node]].PricePerM * length;
        string label = new string(' ', depth * 2) + $"{Name(tree.Terminal[node])} → {Name(to)}";
        var members = Enumerable.Range(0, scenario.Pads).Where(p => (value.Masks[node] & 1 << p) != 0).Select(p => (p + 1).ToString());
        Console.WriteLine($"  {label,-22} {length,8:0}  {scenario.Pipes[value.Pipes[node]].Name,6}  {groups.Flow(value.Masks[node]).Max(),11:0}  {Money(cost),16}  {string.Join(",", members)}");
        foreach (int c in children[node]) Print(c, depth + 1);
    }
    foreach (int r in roots) Print(r, 0);
    Console.WriteLine();

    Console.WriteLine($"Врезки для площадки {scenario.SiteTerminal(best.Site).Name}");
    Console.WriteLine("  врезка  длина, м   труба  стоимость, млн ₽");
    foreach (var o in best.Outlets)
        Console.WriteLine($"  {scenario.TieTerminal(o.Tie).Name,-6} {o.Length,9:0}  " +
            (o.Usable ? $"{scenario.Pipes[o.Pipe].Name,6}  {Money(o.Cost),16}" + (o == best.Outlet ? "  ← выбрана" : "") : $"     —  {o.Refusal}"));
    Console.WriteLine();

    Console.WriteLine($"Что даёт стартовая схема (площадка {scenario.SiteTerminal(best.Site).Name}, сбор, млн ₽)");
    Console.WriteLine("  старт                  до улучшения  после улучшения  шагов  расчётов");
    foreach (var (kind, start) in result.StartTrees(best.Site, new TreeEvaluator(scenario, groups)))
    {
        var found = new LocalSearch(scenario, new TreeEvaluator(scenario, groups)).Improve(start, best.Site);
        Console.WriteLine($"  {StartName(kind),-22} {Money(found.StartCost),12}  {Money(found.Evaluation.Cost),15}  {found.Steps,5}  {found.Sized,8}");
    }
    Console.WriteLine($"  {"лучший из стартов",-22} {"",12}  {Money(value.Cost),15}");

    Console.WriteLine();
    Console.WriteLine("Без таблиц топологий и без нижней границы: одно стартовое дерево на площадку, улучшение на трёх лучших");
    foreach (var kind in new[] { StartKind.Flow, StartKind.SpanningTree })
    {
        var alone = PlacementSolver.SolveWithoutTables(scenario, groups, kind);
        Console.WriteLine($"  {StartName(kind),-22} " + (alone.Site < 0
            ? "допустимой схемы не найдено"
            : $"площадка {scenario.SiteTerminal(alone.Site).Name}, итог {Money(alone.Total)} млн ₽ ({Signed(alone.Total / best.Total - 1)} к основному расчёту), " +
              $"{alone.Time.TotalSeconds:0.00} с, деревьев рассчитано точно: {alone.Sized}"));
    }

    if (svg != null)
    {
        File.WriteAllText(svg, SvgReport.Render(scenario, best));
        Console.WriteLine();
        Console.WriteLine($"Схема сохранена: {svg}");
    }
}

static string StartName(StartKind kind) => kind switch
{
    StartKind.EstimateTable => "таблица оценки",
    StartKind.BoundTable => "таблица границы",
    StartKind.Flow => "потоковая релаксация",
    StartKind.SpanningTree => "остовное дерево",
    _ => "звезда"
};

void Bench(int seeds)
{
    Console.WriteLine($"{size.Pads} КП, {size.Junctions} узлов, {size.Sites} площадок, {size.Ties} врезок; давление на КП {size.SupplyLowMPa:0.0#}–{size.SupplyHighMPa:0.0#} МПа; уровней: оценка {options.Levels}, граница {options.BoundLevels}");
    Console.WriteLine();
    Console.WriteLine("Стоимость сбора на лучшей площадке — относительно итоговой; «только поток» и «только остов» — полная стоимость без таблиц топологий относительно итоговой.");
    Console.WriteLine();
    Console.WriteLine("  сцен.  таблицы, с  проверка, с  площадок  итог, млн ₽  по трубам  табл. как есть  табл.+ул.  поток как есть  поток+ул.  остов+ул.  звезда+ул.  только поток     с  только остов     с");
    var kinds = new[] { StartKind.EstimateTable, StartKind.BoundTable, StartKind.Flow, StartKind.SpanningTree, StartKind.Star };
    var rows = new List<(double Tables, double Verify, int Sites, double Gap, double NetworkGap,
        Dictionary<StartKind, (double Raw, double Improved)> Starts, Dictionary<StartKind, (double Excess, bool SameSite, double Time)> Alone)>();
    for (int seed = 1; seed <= seeds; seed++)
    {
        var scenario = SyntheticScenario.Create(seed, size);
        var result = new PlacementSolver(scenario, options).Solve();
        if (result.BestSite is not { } best)
        {
            Console.WriteLine($"  {seed,5}  допустимого решения нет");
            continue;
        }
        double tables = (result.GroupsTime + result.EstimateTableTime + result.BoundTableTime).TotalSeconds;
        double gathering = best.Search!.Evaluation.Cost;
        var starts = new Dictionary<StartKind, (double Raw, double Improved)>();
        foreach (var (kind, tree) in (result with { Options = options with { FlowStart = true } }).StartTrees(best.Site, new TreeEvaluator(scenario, result.Groups)))
        {
            var found = new LocalSearch(scenario, new TreeEvaluator(scenario, result.Groups)).Improve(tree, best.Site);
            starts[kind] = (found.StartCost / gathering - 1, found.Evaluation.Cost / gathering - 1);
        }
        (double Raw, double Improved) Of(StartKind kind) => starts.GetValueOrDefault(kind, (double.PositiveInfinity, double.PositiveInfinity));
        var alone = new[] { StartKind.Flow, StartKind.SpanningTree }.ToDictionary(kind => kind, kind =>
        {
            var found = PlacementSolver.SolveWithoutTables(scenario, result.Groups, kind);
            return (Excess: found.Total / best.Total - 1, SameSite: found.Site == best.Site, Time: found.Time.TotalSeconds);
        });
        rows.Add((tables, result.VerifyTime.TotalSeconds, result.VerifiedCount, result.Gap, result.NetworkGap, starts, alone));
        Console.WriteLine($"  {seed,5}  {tables,10:0.00}  {result.VerifyTime.TotalSeconds,11:0.00}  {result.VerifiedCount,8}  {Money(best.Total),11}  {result.NetworkGap,9:P1}" +
            $"  {Signed(Of(StartKind.EstimateTable).Raw),14}  {Signed(Of(StartKind.EstimateTable).Improved),9}  {Signed(Of(StartKind.Flow).Raw),14}  {Signed(Of(StartKind.Flow).Improved),9}" +
            $"  {Signed(Of(StartKind.SpanningTree).Improved),9}  {Signed(Of(StartKind.Star).Improved),10}  {Signed(alone[StartKind.Flow].Excess),12}  {alone[StartKind.Flow].Time,4:0.00}  {Signed(alone[StartKind.SpanningTree].Excess),12}  {alone[StartKind.SpanningTree].Time,4:0.00}");
    }
    if (rows.Count == 0) return;
    Console.WriteLine();
    Console.WriteLine($"Сценариев с решением: {rows.Count} из {seeds}");
    Console.WriteLine($"Таблицы, с:            медиана {Median(rows.Select(r => r.Tables)):0.00}, максимум {rows.Max(r => r.Tables):0.00}");
    Console.WriteLine($"Проверка, с:           медиана {Median(rows.Select(r => r.Verify)):0.00}, максимум {rows.Max(r => r.Verify):0.00}");
    Console.WriteLine($"Проверено площадок:    медиана {Median(rows.Select(r => (double)r.Sites)):0}, максимум {rows.Max(r => r.Sites)} из {size.Sites}");
    Console.WriteLine($"Разрыв до границы:     медиана {Median(rows.Select(r => r.Gap)):P1}, максимум {rows.Max(r => r.Gap):P1} от полной стоимости");
    Console.WriteLine($"                       медиана {Median(rows.Select(r => r.NetworkGap)):P1}, максимум {rows.Max(r => r.NetworkGap):P1} от стоимости трубопроводов");
    Console.WriteLine("Стоимость сбора на лучшей площадке относительно итоговой (итог — лучший из стартов расчёта):");
    Line("схема из таблицы оценки как есть", r => r.Starts.GetValueOrDefault(StartKind.EstimateTable, (double.PositiveInfinity, 0)).Raw);
    Line("схема потоковой релаксации как есть", r => r.Starts[StartKind.Flow].Raw);
    Line("остовное дерево как есть", r => r.Starts[StartKind.SpanningTree].Raw);
    foreach (var kind in kinds)
        Line(StartName(kind) + " + улучшение", r => r.Starts.GetValueOrDefault(kind, (0, double.PositiveInfinity)).Improved);

    // Where the flow tree led the search to a cheaper network than every other start did.
    var gains = rows.Select(r => r.Starts.Where(s => s.Key != StartKind.Flow).Min(s => s.Value.Improved) - r.Starts[StartKind.Flow].Improved).ToArray();
    Console.WriteLine($"Потоковый старт дал схему дешевле всех остальных стартов: в {gains.Count(g => g > 1e-9)} из {rows.Count}" +
        (gains.Any(g => g > 1e-9) ? $", выигрыш до {gains.Max():P1} стоимости сбора" : ""));
    var losses = rows.Select(r => r.Starts[StartKind.Flow].Improved - r.Starts.Where(s => s.Key != StartKind.Flow).Min(s => s.Value.Improved)).ToArray();
    Console.WriteLine($"Потоковый старт дал схему дороже лучшего из остальных:    в {losses.Count(g => g > 1e-9)} из {rows.Count}" +
        (losses.Any(g => g > 1e-9) ? $", проигрыш до {losses.Max():P1} стоимости сбора" : ""));
    Console.WriteLine("Без таблиц топологий: одно стартовое дерево на площадку, улучшение на трёх лучших (полная стоимость относительно итоговой):");
    foreach (var kind in new[] { StartKind.Flow, StartKind.SpanningTree })
    {
        var excess = rows.Select(r => r.Alone[kind].Excess).ToArray();
        Console.WriteLine($"  {StartName(kind) + ":",-22} " + (excess.All(double.IsFinite)
            ? $"медиана {Signed(Median(excess))}, максимум {Signed(excess.Max())}, хуже итога в {excess.Count(v => v > 1e-9)} из {excess.Length}, лучше в {excess.Count(v => v < -1e-9)}; " +
              $"та же площадка в {rows.Count(r => r.Alone[kind].SameSite)} из {rows.Count}; время, с: медиана {Median(rows.Select(r => r.Alone[kind].Time)):0.00}, максимум {rows.Max(r => r.Alone[kind].Time):0.00}"
            : $"решения нет в {excess.Count(v => !double.IsFinite(v))} из {excess.Length}"));
    }

    void Line(string name, Func<(double Tables, double Verify, int Sites, double Gap, double NetworkGap,
        Dictionary<StartKind, (double Raw, double Improved)> Starts, Dictionary<StartKind, (double Excess, bool SameSite, double Time)> Alone), double> pick)
    {
        var all = rows.Select(pick).ToArray();
        var list = all.Where(double.IsFinite).ToArray();
        string missing = list.Length < all.Length ? $"; схемы нет в {all.Length - list.Length} из {all.Length}" : "";
        Console.WriteLine(list.Length == 0
            ? $"  {name + ":",-38} схемы нет ни в одном сценарии"
            : $"  {name + ":",-38} медиана {Signed(Median(list))}, максимум {Signed(list.Max())}, хуже итога в {list.Count(v => v > 1e-9)} из {list.Length}, лучше в {list.Count(v => v < -1e-9)}{missing}");
    }
}

static string Signed(double share) => double.IsFinite(share) ? share.ToString("+0.0%;−0.0%;0.0%") : "недопустима";

static double Median(IEnumerable<double> source)
{
    var sorted = source.Order().ToArray();
    return sorted.Length % 2 == 1 ? sorted[sorted.Length / 2] : (sorted[sorted.Length / 2 - 1] + sorted[sorted.Length / 2]) / 2;
}
