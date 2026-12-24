using System.Globalization;
using System.Text.Json;

namespace Tman.Replay;

/// <summary>
/// tman-replay moment &lt;store-copy&gt; --from T --to T [--queue default]: one machine's queue from the state it was in at a recorded moment.
/// Runs admitted before then keep their admission and end when they ended; the waiters stay in line with their recorded places; later
/// arrivals join when they joined. The real rules (Admission.Admits and CoreCapped, by the bookings and by the measured room) then decide who
/// starts, without and with what a start past the booked cores has to fit (A9: the busiest of the last 75 seconds, at most a quarter past for a starving run). The measured room is the recorded sample nearest in time, corrected by what
/// the runs admitted in the replay need against what the runs really admitted then needed; while the samples say it was closed nothing starts
/// by it, and with --gate-holds (a machine whose pressure gate is enforced) nothing but holds of work already running starts at all. Printed beside the record: who starts when. The first check is that the rule of the day reproduces the record.
/// The baseline lines say how far the unchanged rules, replayed, are from what happened: a difference between two rules smaller than that is no
/// difference. Taken from each moment's sample: the core budget, the room, the user's reserve, "closed". Held as recorded: the memory budget, holds of
/// running work, a run's length, when a run was cancelled or moved away. Not modelled: the rules of the version that ran then, the room between two
/// samples a minute apart, priorities changed by hand, classes, a second queue's slot, the pressure watcher's refusal by size, moves by fleet-run.
/// How far each of them moves: docs/design/scheduling.md §18.1.
/// </summary>
static class Moment
{
    static string Span(List<double> x) => x.Min() == x.Max() ? $"{x[0]:0.#}" : $"{x.Min():0.#} to {x.Max():0.#}";

    public static int Run(string[] args, Func<string, List<RunRecord>> read)
    {
        string? Opt(string n) => Array.IndexOf(args, n) is >= 0 and var i && i + 1 < args.Length ? args[i + 1] : null;
        if (args.Length == 0 || Opt("--from") is not { } f || Opt("--to") is not { } t)
        {
            Console.Error.WriteLine("usage: tman-replay moment <store-copy> --from <utc> --to <utc> [--queue default] [--head-start 10m] [--no-cap] [--gate-holds] [--bookings-only] [--compare passes,drain,starve,project] [--peer-fits] [--trace]");
            return 2;
        }
        DateTime Utc(string s) => DateTime.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);
        var (from, to, queueName) = (Utc(f), Utc(t), Opt("--queue") ?? "default");
        var home = Path.GetFullPath(args[0]);
        Environment.SetEnvironmentVariable("TMAN_HOME", home);
        var samples = new List<MomentPlay.Sample>();
        foreach (var line in File.ReadLines(Path.Combine(home, "measured.jsonl")))
        {
            try
            {
                using var d = JsonDocument.Parse(line);
                var e = d.RootElement;
                if (e.GetProperty("event").GetString() != "sample" || e.GetProperty("queue").GetString() != queueName) continue;
                samples.Add(new(Utc(e.GetProperty("at").GetString()!), e.GetProperty("freeCores").GetDouble(), e.GetProperty("freeMemMb").GetInt64(),
                    e.TryGetProperty("closed", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null,
                    e.TryGetProperty("budgetCores", out var b) && b.ValueKind == JsonValueKind.Number ? b.GetDouble() : null,
                    e.TryGetProperty("busyCores", out var u) && u.ValueKind == JsonValueKind.Number ? u.GetDouble() : null));
            }
            catch (Exception x) when (x is JsonException or KeyNotFoundException or InvalidOperationException) { }
        }
        if (samples.Count == 0) { Console.Error.WriteLine($"no samples of '{queueName}' in {home}/measured.jsonl"); return 2; }

        var ended = new Dictionary<string, DateTime>();
        List<RunRecord> Records() => read(Path.Combine(home, "runs")).Where(r => r.Queue == queueName && r.QueuedUtc is { } q && q < to && End(r) > from).ToList();
        // a run that had not ended when the store was copied ran on: a hold's heartbeat is not written while it is held
        DateTime End(RunRecord r) => ended.TryGetValue(r.Id, out var e) ? e : r.IsFinished ? r.HeartbeatUtc : DateTime.MaxValue;
        var recorded = Records().ToDictionary(r => r.Id);
        foreach (var r in recorded.Values) ended[r.Id] = End(r);
        var budget = recorded.Values.OrderByDescending(r => r.QueuedUtc).Select(r => r.Waiting).FirstOrDefault(w => w?.BudgetCores is not null);
        if (budget is null) { Console.Error.WriteLine("no record carries the budget it was judged by"); return 2; }
        var queue = new NamedQueue(queueName, budget.BudgetCores!.Value, budget.BudgetMemMb!.Value, TimeSpan.FromDays(1), 1, 1024);
        Console.WriteLine($"queue '{queueName}' {from:HH:mm:ss}-{to:HH:mm:ss}: budget {Span(samples.Where(s => s.At >= from && s.At < to).Select(s => s.BudgetCores ?? queue.Cores).DefaultIfEmpty(queue.Cores).ToList())} cores, {queue.MemMb} MB; {recorded.Count} records, {samples.Count(s => s.At >= from && s.At < to)} samples");

        // the budget past a drainer's projected start (slip-budget), and the first form of the rule, which stamped every drainer at once
        var slip = Opt("--slip") is { } sl ? TimeSpan.FromMinutes(double.Parse(sl.TrimEnd('m'), CultureInfo.InvariantCulture)) : Admission.DefaultSlipBudget;
        queue = queue with { SlipBudget = slip };
        Admission.StampsEveryDrainer = args.Contains("--every");
        using var priority = Admission.UsePassPriority(new QueuePriority("ci", TimeSpan.FromMinutes(Opt("--head-start") is { } h ? double.Parse(h.TrimEnd('m'), CultureInfo.InvariantCulture) : 10)));
        // who was at some moment the first waiter past backfill-until, under either rule
        var heads = new HashSet<string>();
        var play = new MomentPlay(queue, recorded, ended, samples, from, to) { Trace = args.Contains("--trace"), CapsCpu = !args.Contains("--no-cap"), GateHolds = args.Contains("--gate-holds"),
            Compare = Opt("--compare")?.Split(',').ToHashSet(StringComparer.Ordinal), PeerFits = args.Contains("--peer-fits") };
        // comparing the parts of the pass limit, --bookings-only says how the machine admits, for both plays
        play.BookingsOnly = play.Compare is not null && args.Contains("--bookings-only");
        var before = play.Starts(rule: false, Records(), heads);
        var after = play.Starts(rule: true, Records(), heads);
        string At(DateTime? d) => d is { } x ? x < from ? "before" : x.ToString("HH:mm:ss", CultureInfo.InvariantCulture) : "-";
        Console.WriteLine($"{"id",-10} {"queued",-9} {"cores",5} {"MB",6} {"p90 s",6}  {"recorded",-9} {"old rule",-9} {"new rule",-9} name");
        foreach (var r in recorded.Values.OrderBy(Admission.LineTime).ThenBy(r => r.Id, StringComparer.Ordinal))
        {
            if (r.HeldRunning || r.AdmittedUtc < from) continue;
            DateTime? Got(Dictionary<string, DateTime> d) => d.TryGetValue(r.Id, out var x) ? x : null;
            var name = r.Labels is not null && r.Labels.TryGetValue("agent", out var a) ? a : r.Name ?? r.Command;
            Console.WriteLine($"{r.Id[..Math.Min(8, r.Id.Length)],-10} {At(r.QueuedUtc) switch { "before" => r.QueuedUtc!.Value.ToString("HH:mm:ss", CultureInfo.InvariantCulture), var s => s },-9} {r.CappedFromCores ?? r.AdmittedCores,5:0.#} {r.AdmittedMemMb,6} {r.Prediction?.WallSeconds,6:0}  {At(r.AdmittedUtc),-9} {At(Got(before)),-9} {At(Got(after)),-9} {(r.Hold ? "hold " : "")}{name}{(r.AdmittedUtc is null ? $" (left {At(ended[r.Id] == DateTime.MaxValue ? null : ended[r.Id])})" : "")}");
        }
        var waits = new MomentWaits(recorded.Values, ended, from, to);
        foreach (var first in new[] { true, false })
        {
            var c = waits.Compare(before, after, r => heads.Contains(r.Id) == first);
            if (c.Runs == 0) continue;
            var ds = c.Shifts;
            Console.WriteLine($"{(first ? "first waiters" : "the others")}: {c.Runs} runs, {ds.Count} started under both rules"
                + (ds.Count == 0 ? "" : $"; start under the new rule minus the old: sum {ds.Sum():0.0} min, median {ds[ds.Count / 2]:0.0}, latest +{Math.Max(0, ds[^1]):0.0}, earliest {Math.Min(0, ds[0]):0.0}; later {ds.Count(x => x > 0.2)}, sooner {ds.Count(x => x < -0.2)}")
                + $"; started only under the old {c.OnlyOld}, only under the new {c.OnlyNew}, under neither {c.Neither}, their waits together {c.OthersMinutes:+0.0;-0.0;0.0} min");
        }
        Console.WriteLine($"longest wait: old rule {waits.Longest(before):0.0} min, new rule {waits.Longest(after):0.0} min");
        Dictionary<string, DateTime>? booked = null;
        if (play.Compare is not null)
        {
            // how long after its projected start each drainer really started: what the slip budget has to cover (design §13 E4)
            var late = play.Cutoffs.Where(c => after.ContainsKey(c.Key) && recorded[c.Key].QueuedUtc is not null)
                .Select(c => (after[c.Key] - recorded[c.Key].QueuedUtc!.Value).TotalMinutes - (c.Value - slip.TotalSeconds) / 60).Order().ToList();
            string Q(double q) => late.Count == 0 ? "-" : late[(int)Math.Min(late.Count - 1, q * late.Count)].ToString("0.0", CultureInfo.InvariantCulture);
            Console.WriteLine($"cutoffs stamped under the new rule: {play.Cutoffs.Count}; started after the projected start by median {Q(0.5)}, p75 {Q(0.75)}, p90 {Q(0.9)} min");
        }
        play.BookingsOnly = args.Contains("--bookings-only");
        if (play.BookingsOnly && play.Compare is null) booked = play.Starts(rule: true, Records(), []);
        var record = waits.Recorded();
        Console.WriteLine($"minutes waited in the window, all waiters: recorded {waits.Total(record):0}, old rule {waits.Total(before):0}, new rule {waits.Total(after):0}" + (booked is null ? "" : $", new rule by the bookings alone {waits.Total(booked):0}, longest {waits.Longest(booked):0.0}"));
        // how well the play of the unchanged rule gives what really happened: a difference between two rules smaller than this says nothing
        foreach (var (who, first) in new[] { ("all runs", false), ("first waiters", true) })
        {
            var c = waits.Compare(record, before, r => !first || heads.Contains(r.Id));
            var off = c.Shifts.Select(Math.Abs).Order().ToList();
            Console.WriteLine($"baseline, {who}: {c.Runs} runs, {off.Count} started in the window in both"
                + (off.Count == 0 ? "" : $"; the old rule's start minus the recorded: median {c.Shifts[off.Count / 2]:+0.0;-0.0;0.0} min, earliest {c.Shifts[0]:+0.0;-0.0;0.0}, latest {c.Shifts[^1]:+0.0;-0.0;0.0}; off by median {off[off.Count / 2]:0.0}, p90 {off[(int)Math.Ceiling(0.9 * off.Count) - 1]:0.0}")
                + $"; started only in the record {c.OnlyOld}, only in the replay {c.OnlyNew}, in neither {c.Neither}");
        }
        return 0;
    }
}
