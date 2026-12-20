using System.Globalization;
using System.Text.Json;
using Tman;
using Tman.Replay;

// tman-replay predict ...: the history's predictions replayed against what each run used (PredictReplay).
if (args is ["predict", ..]) return PredictReplay.Replay(args[1..]);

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
for (var i = 0; i < args.Length; i++)
{
    DateTime Time(string s) => DateTime.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);
    switch (args[i])
    {
        case "--from": from = Time(args[++i]); break;
        case "--to": to = Time(args[++i]); break;
        case "--measured": measured = double.Parse(args[++i], CultureInfo.InvariantCulture); break;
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
foreach (var line in lines)
{
    var runs = line.Runs.Where(r => r.QueuedUtc < to).ToList();
    var waits = Simulator.Run(line with { Runs = runs }, caps.Count == 0 ? null : Sized, from, measured);
    everyone.AddRange(waits);
    ok &= Report(line.Name, waits, judged: waits.Count >= JudgedFrom);
}
if (lines.Count > 1) ok &= Report("all", everyone, judged: true);
Console.WriteLine(ok ? $"reproduced within {Tolerance:P0}" : $"NOT reproduced within {Tolerance:P0}");
return ok ? 0 : 1;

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
