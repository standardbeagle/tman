using System.Globalization;
using System.Text.Json;
using Tman;

namespace Tman.Replay;

/// <summary>
/// Replays machines' run histories through <see cref="History.Predict"/>: each run is predicted, at the moment it started, from
/// the runs that had ended by then, and its prediction set against what it used. A developer's tool, run as
/// <c>tman-replay predict &lt;name&gt;:&lt;cpus&gt;:&lt;history dir&gt;:&lt;runs dir&gt;[:&lt;repos.tsv&gt;] ... [--since T] [--until T] [--train-until T]</c>.
/// <c>--train-until T</c> is a held-out check: the history stops at the runs ended by T, and only runs started after it are evaluated.
/// <list type="bullet">
///   <item>the history dir is a copy of a machine's <c>~/.tman/history</c>; its entries are the runs replayed;</item>
///   <item>the runs dir is a copy of its <c>~/.tman/runs/done</c> (records and <c>index.jsonl</c>): an entry joined to its record
///     (same key, ended within 2 s) gets the command, arguments and scope a run had, which the history did not keep before this rule;</item>
///   <item>a record the history no longer holds (it keeps 32 lines a key) is replayed as the entry it would have been;</item>
///   <item>repos.tsv maps a scope dir to its repository as <see cref="WorkIdentity.RepoOf"/> reads it on that machine.</item>
/// </list>
/// Each variant (<see cref="Variants"/>) is the prediction with some of its rules switched; "old" is the prediction as it was
/// before the run was passed in (<see cref="History.Predict"/> without one). Ratios are use over prediction: memory peak / memory,
/// wall / wall; under 1 is booked and not used.
/// </summary>
static class PredictReplay
{
    sealed record Run(History.Entry Entry, RunRecord? Record, IReadOnlyDictionary<string, string>? Labels, string? Group, DateTime StartUtc);

    /// <param name="Features">The features <see cref="HistorySplit"/> may split by; none, no split.</param>
    sealed record Variant(string Name, bool PassRun, string[] Features, string[]? Dims = null);

    static readonly string[] Chosen = HistorySplit.Features;

    static Variant[] Variants =
    [
        new("old", false, []), new("work", true, []), new("split", true, Chosen),
        .. HistorySplit.Known.Select(f => new Variant("s:" + f, true, [f])),
        new("m:args", true, ["args"], Dims: ["memory"]), new("d:args", true, ["args"], Dims: ["duration"]),
    ];

    sealed record Outcome(string Host, Run Run, Dictionary<string, History.Prediction?> By);

    public static int Replay(string[] args)
    {
        var (since, until) = (DateTime.MinValue, DateTime.MaxValue);
        TrainUntil = DateTime.MaxValue;
        static DateTime Time(string s) => DateTime.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);
        var hosts = new List<(string Name, string Cpus, string History, string Runs, string? Repos)>();
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--variants") { var keep = args[++i].Split(','); Variants = Variants.Where(v => keep.Contains(v.Name)).ToArray(); continue; }
            if (args[i] == "--since") { since = Time(args[++i]); continue; }
            if (args[i] == "--until") { until = Time(args[++i]); continue; }
            if (args[i] == "--train-until") { TrainUntil = Time(args[++i]); continue; }
            var p = args[i].Split(':');
            if (p.Length < 4) { Console.Error.WriteLine("usage: tman-replay predict <name>:<cpus>:<history dir>:<runs dir>[:<repos.tsv>]... [--since T]"); return 2; }
            hosts.Add((p[0], p[1], p[2], p[3], p.Length > 4 ? p[4] : null));
        }
        var all = new List<Outcome>();
        foreach (var h in hosts)
        {
            var outcomes = ReplayHost(h.Name, h.Cpus, h.History, h.Runs, h.Repos);
            all.AddRange(outcomes.Where(o => o.Run.Entry.EndedUtc >= since && o.Run.Entry.EndedUtc < until && (TrainUntil == DateTime.MaxValue || o.Run.StartUtc >= TrainUntil)));
        }
        Console.WriteLine($"runs evaluated: {all.Count} (joined to a record: {all.Count(o => o.Run.Record is not null)})");
        Header();
        foreach (var g in all.GroupBy(o => o.Host)) Report(g.Key, g.ToList());
        if (hosts.Count > 1) Report("all", all);
        Console.WriteLine();
        Console.WriteLine("by source of the new prediction:");
        Header();
        foreach (var g in all.GroupBy(o => o.By[Lead]?.Source ?? "none").OrderBy(g => g.Key)) Report("src " + g.Key, g.ToList());
        Console.WriteLine();
        Console.WriteLine("runs the old prediction left to the queue default (1 core, 1G):");
        Header();
        Report("gained", all.Where(o => o.By.TryGetValue("old", out var old) && old is null).ToList());
        Console.WriteLine();
        Console.WriteLine($"runs {Lead} split (HistorySplit), and the rest:");
        Header();
        var splitRuns = all.Where(o => o.By[Lead]?.Split is not null).ToList();
        Report("split", splitRuns);
        Console.WriteLine($"split runs: {splitRuns.Count}, over {splitRuns.Select(o => (o.Host, o.By[Lead]!.Key)).Distinct().Count()} keys on {splitRuns.Select(o => o.Host).Distinct().Count()} hosts; outgrew their memory: "
            + string.Join(", ", Variants.Select(v => $"{v.Name} {splitRuns.Count(o => o.By[v.Name] is { } p && o.Run.Entry.PeakMemMb > p.MemMb)}")));
        foreach (var g in splitRuns.GroupBy(o => (o.Host, o.By[Lead]!.Key, Split: o.By[Lead]!.Split!.Split(' ')[0])).OrderByDescending(g => g.Count()))
            Console.WriteLine($"  {g.Count(),3} {g.Key.Split,-8} {g.Key.Host} {g.Key.Key}");
        Report("not split", all.Where(o => o.By[Lead] is { Split: null }).ToList());
        foreach (var g in all.Where(o => o.By[Lead]?.Split is not null).GroupBy(o => o.By[Lead]!.Split!.Split(' ')[0] + " " + o.By[Lead]!.Split!.Split(' ')[1].Split('=')[0]))
            Report(g.Key, g.ToList());
        Console.WriteLine();
        Console.WriteLine("every run, one without a prediction booked at the queue default (1 core, 1G, no duration):");
        Header();
        var filled = all.Select(o => o with { By = o.By.ToDictionary(kv => kv.Key, kv => kv.Value ?? Default) }).ToList();
        foreach (var g in filled.GroupBy(o => o.Host)) Report(g.Key, g.ToList());
        if (hosts.Count > 1) Report("all", filled);
        return 0;
    }

    static DateTime TrainUntil = DateTime.MaxValue;

    static readonly History.Prediction Default = new() { Source = "default", MemMb = 1024, Cores = 1 };

    static string Lead => Variants.Any(v => v.Name == "split") ? "split" : Variants[^1].Name;

    static void Header() =>
        Console.WriteLine($"{"set",-14} {"var",-14} {"runs",5} {"pred",5}  {"mem p50",7} {"mem p90",7} {"under",6} {"|ln|",5}  {"wall p50",8} {"wall p90",8} {"|ln|",5}  {"cores p50",9} {"cores p90",9}  {"memGBh pred/used",16}");

    static void Report(string name, List<Outcome> outcomes)
    {
        foreach (var v in Variants)
        {
            var got = outcomes.Where(o => o.By[v.Name] is not null).Select(o => (o.Run.Entry, P: o.By[v.Name]!)).ToList();
            var mem = got.Select(x => (double)x.Entry.PeakMemMb / x.P.MemMb).ToList();
            var wall = got.Where(x => x.P.WallSeconds > 0).Select(x => x.Entry.WallSeconds / x.P.WallSeconds).ToList();
            var cores = got.Where(x => x.P.Cores > 0).Select(x => x.Entry.MeanCores / x.P.Cores).ToList();
            var predGbh = got.Sum(x => x.P.MemMb * x.Entry.WallSeconds) / 1024 / 3600;
            var usedGbh = got.Sum(x => x.Entry.PeakMemMb * x.Entry.WallSeconds) / 1024 / 3600;
            var under = mem.Count == 0 ? 0 : mem.Count(m => m > 1) / (double)mem.Count;
            Console.WriteLine($"{name,-14} {v.Name,-14} {outcomes.Count,5} {got.Count,5}  {Pct(mem, .5),7:0.000} {Pct(mem, .9),7:0.000} {under,6:0.000} {AbsLn(mem),5:0.00}  {Pct(wall, .5),8:0.000} {Pct(wall, .9),8:0.000} {AbsLn(wall),5:0.00}  {Pct(cores, .5),9:0.000} {Pct(cores, .9),9:0.000}  {predGbh,8:0}/{usedGbh,-7:0}");
        }
    }

    /// <summary>The mean distance of a ratio from 1 on a log scale: 0.69 is off by 2x on average, either way.</summary>
    static double AbsLn(List<double> v) => v.Count == 0 ? double.NaN : v.Average(x => Math.Abs(Math.Log(Math.Max(x, 1e-3))));

    static double Pct(List<double> v, double p)
    {
        if (v.Count == 0) return double.NaN;
        var o = v.OrderBy(x => x).ToList();
        return o[Math.Clamp((int)Math.Ceiling(p * o.Count) - 1, 0, o.Count - 1)];
    }

    static List<Outcome> ReplayHost(string name, string cpus, string historyDir, string runsDir, string? reposFile)
    {
        var hostClass = cpus + "c";
        var entries = new List<History.Entry>();
        foreach (var f in Directory.EnumerateFiles(historyDir, "*.jsonl"))
            foreach (var l in File.ReadLines(f))
            {
                if (l.Length == 0) continue;
                try { if (JsonSerializer.Deserialize(l, HistoryJson.Default.Entry) is { } e) entries.Add(e); }
                catch (JsonException) { }
            }
        var records = ReadRecords(runsDir)
            .Where(r => r.ParentId is null && !r.Hold && r.State is RunState.Exited or RunState.Culled)
            .GroupBy(r => KeyOf(r.Labels, r.Group, hostClass))
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        var repos = new Dictionary<string, string>(StringComparer.Ordinal);
        if (reposFile is not null)
            foreach (var l in File.ReadLines(reposFile))
                if (l.Split('\t') is [var dir, var id, ..] && id.Length > 0) repos[dir] = id;

        var held = entries.GroupBy(e => e.Key).ToDictionary(g => g.Key, g => g.Select(e => e.EndedUtc).ToList(), StringComparer.Ordinal);
        foreach (var (key, list) in records)
            foreach (var r in list)
                if (r.WallSeconds is > 0 and var wall && r.PeakMemMb > 0
                    && !(held.TryGetValue(key, out var ends) && ends.Any(t => Math.Abs((t - r.HeartbeatUtc).TotalSeconds) <= 2)))
                    entries.Add(new History.Entry
                    {
                        Key = key, EndedUtc = r.HeartbeatUtc, PeakMemMb = r.PeakMemMb, PeakCores = r.PeakCores,
                        MeanCores = Math.Round(r.CpuSeconds > 0 ? r.CpuSeconds / wall : r.PeakCores, 2),
                        CpuSeconds = Math.Round(r.CpuSeconds, 1), WallSeconds = Math.Round(wall, 1),
                        Held = r.State == RunState.Culled, ExitCode = r.ExitCode,
                        Tests = IntLabel(r.Labels, History.ChangeTests),
                        Docs = r.Labels is not null && r.Labels.TryGetValue(History.ChangeDocs, out var docs) && docs == "1",
                    });

        var runs = entries.Select(e =>
        {
            RunRecord? rec = null;
            if (records.TryGetValue(e.Key, out var list))
                rec = list.Where(r => Math.Abs((r.HeartbeatUtc - e.EndedUtc).TotalSeconds) <= 2)
                    .OrderBy(r => Math.Abs((r.HeartbeatUtc - e.EndedUtc).TotalSeconds)).FirstOrDefault();
            var (labels, group) = rec is not null ? ((IReadOnlyDictionary<string, string>?)rec.Labels, rec.Group) : LabelsOf(e);
            if (rec is null && labels is not null)
            {
                var l = new Dictionary<string, string>(labels);
                if (e.Tests is { } t) l[History.ChangeTests] = t.ToString(CultureInfo.InvariantCulture);
                if (e.Docs) l[History.ChangeDocs] = "1";
                labels = l;
            }
            return new Run(e, rec, labels, group, e.EndedUtc - TimeSpan.FromSeconds(e.WallSeconds));
        }).ToList();

        var home = Path.Combine(Path.GetTempPath(), "tman-predict-replay-" + Environment.ProcessId + "-" + name);
        if (Directory.Exists(home)) Directory.Delete(home, true);
        Directory.CreateDirectory(home);
        var prevHome = Environment.GetEnvironmentVariable("TMAN_HOME");
        Environment.SetEnvironmentVariable("TMAN_HOME", home);
        History.HostClassOverride = hostClass;
        WorkIdentity.RepoOverride = dir => repos.TryGetValue(dir, out var id) ? id : null;
        var outcomes = new List<Outcome>();
        try
        {
            var byEnd = runs.OrderBy(r => r.Entry.EndedUtc).ToList();
            var next = 0;
            foreach (var run in runs.OrderBy(r => r.StartUtc))
            {
                while (next < byEnd.Count && byEnd[next].Entry.EndedUtc <= run.StartUtc && byEnd[next].Entry.EndedUtc <= TrainUntil) Append(byEnd[next++]);
                var by = new Dictionary<string, History.Prediction?>(StringComparer.Ordinal);
                foreach (var v in Variants)
                {
                    HistorySplit.Features = v.Features;
                    HistorySplit.Dimensions = v.Dims ?? ["memory", "duration"];
                    by[v.Name] = History.Predict(run.Labels, run.Group, v.PassRun ? run.Record : null);
                }
                outcomes.Add(new Outcome(name, run, by));
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("TMAN_HOME", prevHome);
            History.HostClassOverride = null;
            HistorySplit.Features = Chosen;
            HistorySplit.Dimensions = ["memory", "duration"];
            WorkIdentity.RepoOverride = null;
            try { Directory.Delete(home, true); } catch (IOException) { }
        }
        return outcomes;
    }

    /// <summary>Files a replayed run as this tman would have: with its argument shape and, for a bucket key, its repository.</summary>
    static void Append(Run run)
    {
        var e = run.Entry;
        var copy = JsonSerializer.Deserialize(JsonSerializer.Serialize(e, HistoryJson.Default.Entry), HistoryJson.Default.Entry)!;
        if (run.Record is { } r)
        {
            var scope = WorkIdentity.ScopeOf(r);
            copy.ArgShape = WorkIdentity.FiledShape(WorkIdentity.ArgShape(r.Command, r.Args, scope));
            copy.ArgDetail = WorkIdentity.FiledDetail(r.Command, r.Args, scope);
            copy.Files = IntLabel(r.Labels, History.ChangeFiles);
            copy.Lines = IntLabel(r.Labels, History.ChangeLines);
            copy.Repo = e.Key.StartsWith("bucket|", StringComparison.Ordinal) ? WorkIdentity.RepoOf(scope) : null;
        }
        History.Append(copy);
    }

    static int? IntLabel(IReadOnlyDictionary<string, string>? labels, string key) =>
        labels is not null && labels.TryGetValue(key, out var v) && int.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : null;

    static string KeyOf(IReadOnlyDictionary<string, string>? labels, string? group, string hostClass)
    {
        if (labels is not null && labels.TryGetValue(History.ShapeLabel, out var shape) && shape.Length > 0)
        {
            labels.TryGetValue(History.RepoLabel, out var repo);
            labels.TryGetValue(History.FamilyLabel, out var family);
            return $"{repo ?? "-"}|{family ?? "-"}|{shape}|{hostClass}";
        }
        return $"bucket|{group ?? "-"}|{hostClass}";
    }

    /// <summary>The labels and bucket a key was made from, for an entry no record is left of.</summary>
    static (IReadOnlyDictionary<string, string>? Labels, string? Group) LabelsOf(History.Entry e)
    {
        var p = e.Key.Split('|');
        if (p[0] == "bucket") return (null, string.Join('|', p[1..^1]));
        return (new Dictionary<string, string>
        {
            [History.RepoLabel] = p[0], [History.FamilyLabel] = p[1], [History.ShapeLabel] = string.Join('|', p[2..^1]),
        }, null);
    }

    static List<RunRecord> ReadRecords(string dir)
    {
        var runs = new Dictionary<string, RunRecord>(StringComparer.Ordinal);
        if (!Directory.Exists(dir)) return [];
        foreach (var f in Directory.EnumerateFiles(dir, "*.json"))
            try { if (JsonSerializer.Deserialize<RunRecord>(File.ReadAllText(f)) is { } r) runs[r.Id] = r; }
            catch (JsonException) { }
        var index = File.Exists(Path.Combine(dir, "index.jsonl")) ? Path.Combine(dir, "index.jsonl") : Path.Combine(dir, "done", "index.jsonl");
        if (File.Exists(index))
            foreach (var l in File.ReadLines(index))
            {
                if (l.Length == 0) continue;
                try
                {
                    if (JsonSerializer.Deserialize<RunSummary>(l) is not { } s || runs.ContainsKey(s.Id)) continue;
                    var r = s.ToRecord();
                    // a summary keeps the arguments as one line of text
                    if (r.Args is [var line] && line.Contains(' ')) r.Args = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    runs[s.Id] = r;
                }
                catch (JsonException) { }
            }
        return runs.Values.ToList();
    }
}
