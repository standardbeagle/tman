using System.Globalization;
using System.Text.Json;
using Tman;
using Tman.Replay;

// tman-replay predict ...: the history's predictions replayed against what each run used (PredictReplay).
if (args is ["predict", ..]) return PredictReplay.Replay(args[1..]);
// tman-replay sim ...: every runner's work together, under many settings (FleetSim).
if (args is ["sim", ..]) return FleetSim.Run(args[1..]);
// tman-replay queue-now <store> <queue.json>: one live moment of a queue, replayed with this tree's predictions (QueueNow).
if (args is ["queue-now", ..]) return QueueNow.Run(args[1..]);
// tman-replay moment <store-copy> --from T --to T: one machine's queue from a recorded moment on, with its measured samples (Moment).
if (args is ["moment", ..]) return Moment.Run(args[1..], Read);

// tman-replay <name>:<cores>:<mem>:<store>/runs ... [--from T] [--to T] [--cap-mem label=value:MB]... [--measured <margin>]
// --measured replays measured admission beside the bookings (Simulator.Run), to see what waits it would have shortened.
// Each argument is one machine: the budget its queue had, and its store's runs directory (the archive's index,
// done/index.jsonl, and the live records beside it). Prints recorded and replayed waits side by side.
const double Tolerance = 0.15;
const int JudgedFrom = 100;

var lines = new List<Line>();
DateTime from = DateTime.MinValue, to = DateTime.MaxValue;
var caps = new List<(string Key, string Value, long MemMb)>();
double? measured = null;
// which of the rules of 2026-12-20 the replay has: factor (a prediction's memory without the change factor), headroom (its p90 peak x 1.25, not x 1.1), beside (a run that fits beside the
// head may pass it), jobs (a CI job's hold at what that job has used), level (a hold level for an hour grows no more), cores (a prediction's cores without the change
// factor, 0.28), time (its duration without it, 0.28), fewest (with --cap: a passer leaves a waiter's start at its fewest cores where it is). Default: none.
HashSet<string> rules = new(StringComparer.Ordinal);
for (var i = 0; i < args.Length; i++)
{
    DateTime Time(string s) => DateTime.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);
    switch (args[i])
    {
        case "--from": from = Time(args[++i]); break;
        case "--to": to = Time(args[++i]); break;
        case "--measured": measured = double.Parse(args[++i], CultureInfo.InvariantCulture); break;
        // CPU-capped admission (Admission.CoreCapped) at a floor of <cores>:<share>, e.g. 1:0 (one core), 0:0.25, 0:0.5, 1:0.5; off when not given
        case "--cap":
            var floor = args[++i].Split(':');
            Simulator.CpuCapped = true;
            (Admission.CapFloorCores, Admission.CapFloorShare) = (double.Parse(floor[0], CultureInfo.InvariantCulture), double.Parse(floor[1], CultureInfo.InvariantCulture));
            break;
        case "--short-first": Simulator.ShortFirst = TimeSpan.FromMinutes(double.Parse(args[++i], CultureInfo.InvariantCulture)); break;
        case "--rules": rules = args[++i].Split(',', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal); break;
        case "--cap-mem":
            var cap = args[++i].Split('=', ':');
            caps.Add((cap[0], cap[1], long.Parse(cap[2], CultureInfo.InvariantCulture)));
            break;
        default:
            var p = args[i].Split(':', 4);
            if (p.Length != 4) { Console.Error.WriteLine("usage: tman-replay <name>:<cores>:<mem MB>:<store>/runs... [--from T] [--to T] [--cap-mem label=value:MB]..."); return 2; }
            lines.Add(new Line(p[0], double.Parse(p[1], CultureInfo.InvariantCulture), long.Parse(p[2], CultureInfo.InvariantCulture), Read(p[3])));
            break;
    }
}

Console.WriteLine($"{"machine",-14} {"waits",6}  {"p50 rec",8} {"p50 sim",8} {"",6}  {"p90 rec",8} {"p90 sim",8} {"",6}  {"hours rec",9} {"hours sim",9}");
var everyone = new List<Wait>();
var ok = true;
Admission.PassBeside = rules.Contains("beside");
Simulator.LevelHolds = rules.Contains("level");
Simulator.KeepsFewestStart = rules.Contains("fewest");
foreach (var line in lines)
{
    if (rules.Contains("factor") || rules.Contains("headroom"))
        foreach (var r in line.Runs) Rebook(r, withoutFactor: rules.Contains("factor"), headroom: rules.Contains("headroom") ? 1.25 / 1.1 : 1);
    if (rules.Contains("cores") || rules.Contains("time"))
    {
        var (rebooked, before, after) = RebookCores(line.Runs, rules.Contains("cores"), rules.Contains("time"));
        Console.WriteLine($"  {line.Name}: {rebooked} bookings without the change factor on cores: {before:0} -> {after:0} core-hours booked");
    }
    if (rules.Contains("jobs")) Jobs(line.Runs);
    var runs = line.Runs.Where(r => r.QueuedUtc < to).ToList();
    var waits = Simulator.Run(line with { Runs = runs }, caps.Count == 0 ? null : Sized, from, measured);
    everyone.AddRange(waits);
    ok &= Report(line.Name, waits, judged: waits.Count >= JudgedFrom);
    var over5 = waits.Count(w => w.Replayed.TotalMinutes >= 5);
    Console.WriteLine($"  waited 5 minutes or more: {over5}; longest {waits.Max(w => w.Replayed).TotalMinutes:0} min; full by peaks: {Simulator.Fullness.OverBudget:0.0} h over the budget, {Simulator.Fullness.OverHost:0.0} h over the host, worst {Simulator.Fullness.WorstMb} MB");
    Console.WriteLine($"  first in line: {Simulator.HeadWaits.Count} runs waited there, {Simulator.HeadWaits.Sum():0.0} h in all, longest {(Simulator.HeadWaits.Count == 0 ? 0 : Simulator.HeadWaits.Max() * 60):0} min; waited in all by booked size: "
        + string.Join(", ", new (string, long, long)[] { ("under 2G", 0, 2048), ("2-5G", 2048, 5120), ("5G and more", 5120, long.MaxValue) }.Select(b =>
            $"{b.Item1} {waits.Where(w => (w.Run.AdmittedMemMb ?? 0) >= b.Item2 && (w.Run.AdmittedMemMb ?? 0) < b.Item3).Sum(w => w.Replayed.TotalHours):0.0} h")));
    // small jobs, big jobs and CI, as the scheduler's promises name them: a CI job's hold; a run booked 4 cores or 5G and more; the rest
    foreach (var (cls, pick) in new (string, Func<Wait, bool>)[]
             {
                 ("small", w => !IsCi(w.Run) && !IsBig(w.Run)), ("big", w => !IsCi(w.Run) && IsBig(w.Run)), ("ci", w => IsCi(w.Run)),
                 // short: not CI, predicted to run 3 minutes or less (median), booked 2G or less: such a run should start within about a minute
                 ("short", w => !IsCi(w.Run) && w.Run.Prediction is { MedianWallSeconds: > 0 and <= 180 } && (w.Run.AdmittedMemMb ?? 0) <= 2048),
                 // by what they really took, whatever was predicted
                 ("ran<3m", w => !IsCi(w.Run) && Took(w.Run) < 180), ("3-10m", w => !IsCi(w.Run) && Took(w.Run) is >= 180 and < 600), ("10m+", w => !IsCi(w.Run) && Took(w.Run) >= 600),
             })
    {
        var some = waits.Where(pick).ToList();
        Console.WriteLine($"  {cls,-6} {some.Count,5} waits: p50 {Simulator.Percentile(some.Select(w => w.Replayed), 0.5),6:0}s, p90 {Simulator.Percentile(some.Select(w => w.Replayed), 0.9),6:0}s, " +
                          $"{some.Sum(w => w.Replayed.TotalHours),6:0.0} h in all, {(some.Count == 0 ? 0 : some.Count(w => w.Replayed.TotalSeconds <= 60) / (double)some.Count),4:P0} within 60s " +
                          $"(recorded {(some.Count == 0 ? 0 : some.Count(w => w.Recorded.TotalSeconds <= 60) / (double)some.Count):P0}; p50 {Simulator.Percentile(some.Select(w => w.Recorded), 0.5):0}s, p90 {Simulator.Percentile(some.Select(w => w.Recorded), 0.9):0}s)");
    }
    if (Simulator.CpuCapped)
        Console.WriteLine($"  capped admissions: {Simulator.Capped}; their runs took {Simulator.CappedExtraHours:0.0} h longer in all");
}

static bool IsCi(RunRecord r) => r.Hold && r.Labels is { } l && l.TryGetValue("kind", out var k) && k == "ci";
static double Took(RunRecord r) => r.IsFinished && r.AdmittedUtc is { } at ? (r.HeartbeatUtc - at).TotalSeconds : 0;
static bool IsBig(RunRecord r) => (r.AdmittedCores ?? 0) >= 4 || (r.AdmittedMemMb ?? 0) >= 5120;
if (lines.Count > 1) ok &= Report("all", everyone, judged: true);
Console.WriteLine(ok ? $"reproduced within {Tolerance:P0}" : $"NOT reproduced within {Tolerance:P0}");
return ok ? 0 : 1;

// a prediction's cores, its duration or both without the change factor (History.FactorOnCores/FactorOnTime off): a booking that was
// the prediction's cores, as tman booked it or as fleet-run rounded it up, moves with it; one a floor or the caller set higher stays at
// the higher of the two. Core-hours over the runs' walls.
static (int Rebooked, double Before, double After) RebookCores(IReadOnlyList<RunRecord> runs, bool cores0, bool time)
{
    var (n, before, after) = (0, 0.0, 0.0);
    foreach (var r in runs)
    {
        if (r.Hold || r.Prediction is not { Cores: > 0, Factor: > 0 and not 1 } p) continue;
        var cores = cores0 ? Math.Round(p.Cores / p.Factor, 1) : p.Cores;
        var wall = r.IsFinished && r.AdmittedUtc is { } admitted ? (r.HeartbeatUtc - admitted).TotalHours : 0;
        before += (r.AdmittedCores ?? 0) * wall;
        if (r.AdmittedCores == p.Cores) r.AdmittedCores = cores;
        else if (r.AdmittedCores == Math.Ceiling(p.Cores)) r.AdmittedCores = Math.Ceiling(cores);
        else if (r.AdmittedCores is { } booked) r.AdmittedCores = Math.Max(booked, cores);
        after += (r.AdmittedCores ?? 0) * wall;
        p.Cores = cores;
        if (time)
            (p.WallSeconds, p.MedianWallSeconds, p.CpuSeconds) =
                (Math.Round(p.WallSeconds / p.Factor), Math.Round(p.MedianWallSeconds / p.Factor), Math.Round(p.CpuSeconds / p.Factor));
        n++;
    }
    return (n, before, after);
}

// a booking that was the prediction shrinks with it; one the caller or a floor set higher stays
static void Rebook(RunRecord r, bool withoutFactor, double headroom)
{
    if (r.Hold || r.Prediction is not { MemMb: > 0, Source: not "few" } p) return;
    var mem = (long)Math.Ceiling(p.MemMb / (withoutFactor ? Math.Max(1, p.Factor) : 1) * headroom / 256.0) * 256;
    if (r.AdmittedMemMb == p.MemMb) r.AdmittedMemMb = mem;
    else if (r.AdmittedMemMb is { } booked) r.AdmittedMemMb = Math.Max(booked, mem);
    p.MemMb = mem;
}

// History.PredictJob, from the records: each job's hold is predicted from that job's holds that had ended by then
static void Jobs(IReadOnlyList<RunRecord> runs)
{
    var past = new Dictionary<string, List<(DateTime Ended, long Peak)>>(StringComparer.Ordinal);
    foreach (var r in runs.Where(r => r.Hold && r.QueuedUtc is not null && r.Labels is not null && r.Labels.TryGetValue("kind", out var k) && k == "ci").OrderBy(r => r.QueuedUtc))
    {
        if (!r.Labels!.TryGetValue("agent", out var agent) || agent.Split(':', 3) is not ["ci", _, var job]) continue;
        if (!past.TryGetValue(job, out var all)) past[job] = all = [];
        var known = all.Where(x => x.Ended <= r.QueuedUtc).Select(x => (double)x.Peak).TakeLast(History.Depth).Order().ToList();
        if (known.Count >= History.MinRuns)
            r.Prediction = new History.Prediction
            {
                Source = "job", Runs = known.Count,
                MemMb = Math.Max((long)Math.Ceiling(known[(int)Math.Ceiling(0.9 * known.Count) - 1] * 1.25), (r.AdmittedMemMb ?? 0) / 4),
            };
        if (r.IsFinished && r.PeakMemMb > 0) all.Add((r.HeartbeatUtc, r.PeakMemMb));
    }
}

(double, long) Sized(RunRecord r)
{
    var mem = r.AdmittedMemMb ?? 0;
    foreach (var (key, value, cap) in caps)
        if (key == "alias" ? r.Alias == value : r.Labels is not null && r.Labels.TryGetValue(key, out var v) && v == value)
            mem = Math.Min(mem, cap);
    return (r.AdmittedCores ?? 0, mem);
}

bool Report(string name, List<Wait> waits, bool judged)
{
    var good = true;
    string Pair(double p)
    {
        var rec = Simulator.Percentile(waits.Select(w => w.Recorded), p);
        var sim = Simulator.Percentile(waits.Select(w => w.Replayed), p);
        // a few seconds apart is the same wait, whatever the ratio
        var off = Math.Abs(sim - rec) <= 5 ? 0 : (sim - rec) / Math.Max(rec, 1);
        if (judged && Math.Abs(off) > Tolerance) good = false;
        return $"{rec,7:0}s {sim,7:0}s {off,6:+0%;-0%;0%}";
    }
    Console.WriteLine($"{name,-14} {waits.Count,6}  {Pair(0.5)}  {Pair(0.9)}  {waits.Sum(w => w.Recorded.TotalHours),9:0.0} {waits.Sum(w => w.Replayed.TotalHours),9:0.0}{(judged ? "" : "  (too few to judge)")}");
    return good;
}

static List<RunRecord> Read(string dir)
{
    var runs = new Dictionary<string, RunRecord>(StringComparer.Ordinal);
    foreach (var f in Directory.EnumerateFiles(dir, "*.json"))
        try { if (JsonSerializer.Deserialize<RunRecord>(File.ReadAllText(f)) is { } r) runs[r.Id] = r; }
        catch (JsonException) { }
    foreach (var l in File.ReadLines(Path.Combine(dir, "done", "index.jsonl")))
    {
        if (l.Length == 0) continue;
        // a line cut short by a full disk is one run less, not the end of the file
        try { if (JsonSerializer.Deserialize<RunSummary>(l) is { } s) runs[s.Id] = s.ToRecord(); }
        catch (JsonException) { }
    }
    return runs.Values.ToList();
}
