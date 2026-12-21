using System.Globalization;
using System.Text.Json;
using Tman;

namespace Tman.Replay;

/// <summary>
/// Replays machines' run histories through <see cref="History.Predict"/>: each run is predicted, at the moment it started, from
/// the runs that had ended by then, and its prediction set against what it used. A developer's tool, run as
/// <c>tman-replay predict &lt;name&gt;:&lt;cpus&gt;:&lt;history dir&gt;:&lt;runs dir&gt;[:&lt;repos.tsv&gt;] ... [--since T]</c>.
/// <list type="bullet">
///   <item>the history dir is a copy of a machine's <c>~/.tman/history</c>; its entries are the runs replayed;</item>
///   <item>the runs dir is a copy of its <c>~/.tman/runs/done</c> (records and <c>index.jsonl</c>): an entry joined to its record
///     (same key, ended within 2 s) gets the command, arguments and scope a run had, which the history did not keep before this rule;</item>
///   <item>repos.tsv maps a scope dir to its repository as <see cref="WorkIdentity.RepoOf"/> reads it on that machine.</item>
/// </list>
/// Each variant (<see cref="Variants"/>) is the prediction with some of its rules switched; "old" is the prediction as it was
/// before the run was passed in (<see cref="History.Predict"/> without one). Ratios are use over prediction: memory peak / memory,
/// wall / wall; under 1 is booked and not used.
/// </summary>
static class PredictReplay
{
    sealed record Run(History.Entry Entry, RunRecord? Record, IReadOnlyDictionary<string, string>? Labels, string? Group, DateTime StartUtc);

    /// <param name="FactorOnCores">History.FactorOnCores while this variant predicts; <paramref name="FactorOnTime"/> likewise. Focus: History.FocusRule;
    /// Stem: History.StemRule.</param>
    sealed record Variant(string Name, bool PassRun, bool FactorOnCores = false, bool FactorOnTime = false, bool Focus = false, bool Stem = false);

    /// <summary>
    /// "old": before the run was passed in, the change factor on cores and duration; "fac": the run passed in, the factor on both (the
    /// rule before 0.28); "time": the factor on duration only; "new": the factor on neither; "focus": that, and a run that filters its
    /// tests predicted from runs that did; "stem": that, and a new command predicted from its program and first word before the pool.
    /// </summary>
    static readonly Variant[] Variants =
        [new("old", false, true, true), new("fac", true, true, true), new("time", true, FactorOnTime: true), new("new", true), new("focus", true, Focus: true),
         new("stem", true, Focus: true, Stem: true)];

    sealed record Outcome(string Host, Run Run, Dictionary<string, History.Prediction?> By);

    public static int Replay(string[] args)
    {
        var since = DateTime.MinValue;
        string? shape = null;
        var hosts = new List<(string Name, string Cpus, string History, string Runs, string? Repos)>();
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--shape") { shape = args[++i]; continue; }
            if (args[i] == "--since") { since = DateTime.Parse(args[++i], CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal); continue; }
            var p = args[i].Split(':');
            if (p.Length < 4) { Console.Error.WriteLine("usage: tman-replay predict <name>:<cpus>:<history dir>:<runs dir>[:<repos.tsv>]... [--since T] [--shape S]"); return 2; }
            hosts.Add((p[0], p[1], p[2], p[3], p.Length > 4 ? p[4] : null));
        }
        var all = new List<Outcome>();
        foreach (var h in hosts)
        {
            var outcomes = ReplayHost(h.Name, h.Cpus, h.History, h.Runs, h.Repos);
            all.AddRange(outcomes.Where(o => o.Run.Entry.EndedUtc >= since));
        }
        Console.WriteLine($"runs evaluated: {all.Count} (joined to a record: {all.Count(o => o.Run.Record is not null)})");
        Header();
        foreach (var g in all.GroupBy(o => o.Host)) Report(g.Key, g.ToList());
        if (hosts.Count > 1) Report("all", all);
        if (shape is not null)
        {
            // one shape across run names and hosts (--shape tman_gate): what such runs are booked, and how far off their duration was
            Console.WriteLine();
            Console.WriteLine($"runs whose key's shape is {shape}:");
            Header();
            Report("shape " + shape, all.Where(o => o.Run.Entry.Key.Split('|') is { Length: >= 4 } k && string.Join('|', k[2..^1]) == shape).ToList());
            Report("  with a factor", all.Where(o => o.Run.Entry.Key.Split('|') is { Length: >= 4 } k && string.Join('|', k[2..^1]) == shape
                                                     && o.By["fac"] is { Factor: not 1 }).ToList());
        }
        Console.WriteLine();
        Console.WriteLine("by source of the new prediction:");
        Header();
        foreach (var g in all.GroupBy(o => o.By["new"]?.Source ?? "none").OrderBy(g => g.Key)) Report("src " + g.Key, g.ToList());
        Console.WriteLine();
        Console.WriteLine("by focus (a run that filters its tests, or runs them all; unknown without its record):");
        Header();
        foreach (var g in all.GroupBy(o => History.FocusOf(o.Run.Labels, o.Run.Record) switch { true => "filtered", false => "full", null => "unknown" }).OrderBy(g => g.Key))
            Report("focus " + g.Key, g.ToList());
        Console.WriteLine();
        Console.WriteLine("filtered runs booked at least twice their peak and over 2 GB above it (the 674 MB run booked 5.2 GB):");
        var filteredRuns = all.Where(o => History.FocusOf(o.Run.Labels, o.Run.Record) == true).ToList();
        foreach (var v in Variants)
        {
            var over = filteredRuns.Where(o => o.By[v.Name] is { } p && p.MemMb >= 2 * o.Run.Entry.PeakMemMb && p.MemMb - o.Run.Entry.PeakMemMb > 2048).ToList();
            var gbh = over.Sum(o => (o.By[v.Name]!.MemMb - o.Run.Entry.PeakMemMb) * o.Run.Entry.WallSeconds) / 1024 / 3600;
            var none = filteredRuns.Count(o => o.By[v.Name] is null);
            Console.WriteLine($"  {v.Name,-5} {over.Count,4} of {filteredRuns.Count} runs, {gbh:0.0} GB-hours booked and not used; {none} with no prediction (flag or default)");
        }
        Console.WriteLine();
        Console.WriteLine("runs the stem rule predicts from the repository's runs of the same program and first word (focus: what they had before):");
        Header();
        Report("stem", all.Where(o => o.By["stem"]?.Source == "stem").ToList());
        Console.WriteLine();
        Console.WriteLine("runs the old prediction left to the queue default (1 core, 1G):");
        Header();
        Report("gained", all.Where(o => o.By["old"] is null).ToList());
        Console.WriteLine();
        Console.WriteLine("runs whose prediction carried a change factor other than 1:");
        Header();
        Report("factored", all.Where(o => o.By["fac"] is { Factor: not 1 }).ToList());
        Console.WriteLine();
        Console.WriteLine("every run, one without a prediction booked at the queue default (1 core, 1G, no duration):");
        Header();
        var filled = all.Select(o => o with { By = o.By.ToDictionary(kv => kv.Key, kv => kv.Value ?? Default) }).ToList();
        foreach (var g in filled.GroupBy(o => o.Host)) Report(g.Key, g.ToList());
        if (hosts.Count > 1) Report("all", filled);
        return 0;
    }

    static readonly History.Prediction Default = new() { Source = "default", MemMb = 1024, Cores = 1 };

    static void Header() =>
        Console.WriteLine($"{"set",-22} {"var",-6} {"runs",6} {"pred",6}  {"mem p50",7} {"mem p90",7} {"under",6}  {"wall p50",8} {"wall p90",8} {"wall err",8}  {"cores p50",9} {"cores p90",9} {"booked c",8}  {"memGBh pred/used",16}");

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
            // how far off the duration was either way: the median of |ln(used / predicted)|, 0 for exact
            var wallErr = Pct(wall.Where(w => w > 0).Select(w => Math.Abs(Math.Log(w))).ToList(), .5);
            // the cores these predictions book: their median
            var booked = Pct(got.Where(x => x.P.Cores > 0).Select(x => x.P.Cores).ToList(), .5);
            Console.WriteLine($"{name,-22} {v.Name,-6} {outcomes.Count,6} {got.Count,6}  {Pct(mem, .5),7:0.000} {Pct(mem, .9),7:0.000} {under,6:0.000}  {Pct(wall, .5),8:0.000} {Pct(wall, .9),8:0.000} {wallErr,8:0.000}  {Pct(cores, .5),9:0.000} {Pct(cores, .9),9:0.000} {booked,8:0.0}  {predGbh,8:0}/{usedGbh,-7:0}");
        }
    }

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
                while (next < byEnd.Count && byEnd[next].Entry.EndedUtc <= run.StartUtc) Append(byEnd[next++]);
                var by = new Dictionary<string, History.Prediction?>(StringComparer.Ordinal);
                foreach (var v in Variants)
                {
                    (History.FactorOnCores, History.FactorOnTime, History.FocusRule, History.StemRule) = (v.FactorOnCores, v.FactorOnTime, v.Focus, v.Stem);
                    by[v.Name] = History.Predict(run.Labels, run.Group, v.PassRun ? run.Record : null);
                }
                (History.FactorOnCores, History.FactorOnTime, History.FocusRule, History.StemRule) = (false, false, true, true);
                outcomes.Add(new Outcome(name, run, by));
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("TMAN_HOME", prevHome);
            History.HostClassOverride = null;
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
            copy.Repo = e.Key.StartsWith("bucket|", StringComparison.Ordinal) ? WorkIdentity.RepoOf(scope) : null;
            copy.Focused ??= History.FocusOf(r.Labels, r);
        }
        History.Append(copy);
    }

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
