// PROTOTYPE - throwaway code for silverback-backlog#350, not production code
using System.Collections.Concurrent;
using ExecutionModelPrototype;

ThreadPool.SetMinThreads(64, 64);
int runs = args.Length > 1 && int.TryParse(args[1], out int parsed) ? parsed : 2000;

switch (args.FirstOrDefault())
{
    case "explore": Explore(runs); break;
    case "bugs": Bugs(runs, args.Length > 2 ? [.. args.Skip(2).Select(Enum.Parse<Bug>)] : [.. Enum.GetValues<Bug>().Where(bug => bug != Bug.None)]); break;
    case "clocks": ClockCases.Print(); break;
    case "replay": Replay(args[1], Enum.Parse<ClockRule>(args[2]), int.Parse(args[3]), args.Length > 4 ? Enum.Parse<Bug>(args[4]) : Bug.None); break;
    default:
        Console.WriteLine("explore [runs] | bugs [runs] | clocks | replay <scenario> <clock> <seed> [bug]");
        break;
}

static (string? Error, Sim Sim) RunOne(string scenario, ClockRule rule, int seed, Bug bug, bool trace = false)
{
    Sim sim = new(seed, trace);
    string? error = sim.Run(() => Scenarios.All[scenario](sim, rule, bug));
    return (error, sim);
}

static (int Failures, Dictionary<string, (int Count, int Seed)> Errors, Dictionary<string, long> Coverage, long Steps, HashSet<int> Seeds) RunMany(string scenario, ClockRule rule, Bug bug, int runs, HashSet<int>? known = null)
{
    ConcurrentBag<(int Seed, string? Error, Dictionary<string, int> Coverage, int Steps)> results = [];
    Parallel.For(0, runs, new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount }, seed =>
    {
        (string? error, Sim sim) = RunOne(scenario, rule, seed, bug);
        results.Add((seed, error, sim.Coverage, sim.Steps));
    });

    Dictionary<string, (int, int)> errors = results.Where(result => result.Error != null && known?.Contains(result.Seed) != true)
        .GroupBy(result => Normalize(result.Error!))
        .ToDictionary(group => group.Key, group => (group.Count(), group.Min(result => result.Seed)));

    Dictionary<string, long> coverage = results.SelectMany(result => result.Coverage).GroupBy(pair => pair.Key)
        .ToDictionary(group => group.Key, group => group.Sum(pair => (long)pair.Value));

    HashSet<int> seeds = [.. results.Where(result => result.Error != null).Select(result => result.Seed)];
    return (seeds.Count(seed => known?.Contains(seed) != true), errors, coverage, results.Sum(result => (long)result.Steps), seeds);
}

static string Normalize(string error)
{
    string firstLine = error.Split('\n')[0].Trim();
    firstLine = System.Text.RegularExpressions.Regex.Replace(firstLine, @"\d+", "#");
    return firstLine.Length > 130 ? firstLine[..130] : firstLine;
}

static void Explore(int runs)
{
    Dictionary<string, long> coverage = [];

    foreach (string scenario in Scenarios.All.Keys)
    {
        foreach (ClockRule rule in scenario.Contains("user-pause") ? [ClockRule.SingleClock] : scenario.Contains("literal") ? [ClockRule.AsDecided] : scenario.StartsWith("mqtt") ? new[] { ClockRule.AsDecided, ClockRule.OneClock, ClockRule.SingleClock } : [ClockRule.AsDecided, ClockRule.OneClock, ClockRule.SingleClock])
        {
            System.Diagnostics.Stopwatch watch = System.Diagnostics.Stopwatch.StartNew();
            var result = RunMany(scenario, rule, Bug.None, runs);
            Console.WriteLine($"{scenario,-34} {rule,-20} {runs} runs, {result.Steps / runs,5} steps/run, {result.Failures,5} failed ({watch.Elapsed.TotalSeconds:0}s)");

            foreach ((string error, (int count, int seed)) in result.Errors.OrderByDescending(pair => pair.Value.Count).Take(6))
            {
                Console.WriteLine($"      {count,5} x {error}  (seed {seed})");
            }

            foreach ((string point, long count) in result.Coverage)
            {
                coverage[point] = coverage.GetValueOrDefault(point) + count;
            }
        }
    }

    Console.WriteLine("\nInterleavings reached:");

    foreach ((string point, long count) in coverage.OrderBy(pair => pair.Key))
    {
        Console.WriteLine($"  {count,9} {point}");
    }
}

static void Bugs(int runs, Bug[] bugs)
{
    Dictionary<(string, ClockRule), HashSet<int>> baselines = [];

    foreach (Bug bug in bugs)
    {
        List<string> found = [];

        foreach ((string scenario, ClockRule rule) in Scenarios.All.Keys.Where(name => !name.Contains("literal") && name != "mqtt-tight-window" && !name.Contains("user-pause"))
            .SelectMany(name => new[] { (name, ClockRule.AsDecided), (name, ClockRule.SingleClock) }))
        {
            // Only the seeds that pass without the bug count
            if (!baselines.TryGetValue((scenario, rule), out HashSet<int>? known))
                baselines[(scenario, rule)] = known = RunMany(scenario, rule, Bug.None, runs).Seeds;

            var result = RunMany(scenario, rule, bug, runs, known);

            if (result.Failures > 0)
            {
                (string error, (int count, int seed)) = result.Errors.MaxBy(pair => pair.Value.Count);
                found.Add($"{scenario} {rule}: {result.Failures}/{runs}, e.g. {error} (seed {seed})");
            }
        }

        Console.WriteLine($"{(found.Count > 0 ? "FOUND " : "MISSED")} {bug}");
        found.Take(2).ToList().ForEach(line => Console.WriteLine($"         {line}"));
    }
}

static void Replay(string scenario, ClockRule rule, int seed, Bug bug)
{
    (string? error, Sim sim) = RunOne(scenario, rule, seed, bug, true);

    foreach (string line in sim.TraceLines)
    {
        Console.WriteLine(line);
    }

    Console.WriteLine($"=> {error ?? "ok"}");
}
