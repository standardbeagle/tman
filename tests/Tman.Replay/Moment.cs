using System.Globalization;
using System.Text.Json;

namespace Tman.Replay;

/// <summary>
/// tman-replay moment &lt;store-copy&gt; --from T --to T [--queue default]: one machine's queue from the state it was in at a recorded moment.
/// Runs admitted before then keep their admission and end when they ended; the waiters stay in line with their recorded places; later
/// arrivals join when they joined. The real rules (Admission.Admits and CoreCapped, by the bookings and by the measured room) then decide who
/// starts, without and with the rule that a passer also leaves a waiter's start at its fewest cores (<see cref="Admission.AtFewestCores"/>). The measured room is the recorded sample nearest in time, corrected by what
/// the runs admitted in the replay need against what the runs really admitted then needed; while the samples say it was closed only holds of
/// work already running start. Printed beside the record: who starts when. The first check is that the rule of the day reproduces the record.
/// Not modelled: classes, a second queue's slot, the pressure watcher's refusal by size, moves between machines by fleet-run.
/// </summary>
static class Moment
{
    sealed record Sample(DateTime At, double FreeCores, long FreeMemMb, string? Closed);

    public static int Run(string[] args, Func<string, List<RunRecord>> read)
    {
        string? Opt(string n) => Array.IndexOf(args, n) is >= 0 and var i && i + 1 < args.Length ? args[i + 1] : null;
        if (args.Length == 0 || Opt("--from") is not { } f || Opt("--to") is not { } t)
        {
            Console.Error.WriteLine("usage: tman-replay moment <store-copy> --from <utc> --to <utc> [--queue default] [--head-start 10m] [--trace]");
            return 2;
        }
        DateTime Utc(string s) => DateTime.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);
        var (from, to, queueName) = (Utc(f), Utc(t), Opt("--queue") ?? "default");
        var home = Path.GetFullPath(args[0]);
        Environment.SetEnvironmentVariable("TMAN_HOME", home);
        var samples = new List<Sample>();
        foreach (var line in File.ReadLines(Path.Combine(home, "measured.jsonl")))
        {
            try
            {
                using var d = JsonDocument.Parse(line);
                var e = d.RootElement;
                if (e.GetProperty("event").GetString() != "sample" || e.GetProperty("queue").GetString() != queueName) continue;
                samples.Add(new(Utc(e.GetProperty("at").GetString()!), e.GetProperty("freeCores").GetDouble(), e.GetProperty("freeMemMb").GetInt64(),
                    e.TryGetProperty("closed", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null));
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
        Console.WriteLine($"queue '{queueName}' {from:HH:mm:ss}-{to:HH:mm:ss}: budget {queue.Cores:0.#} cores, {queue.MemMb} MB; {recorded.Count} records, {samples.Count(s => s.At >= from && s.At < to)} samples");

        using var priority = Admission.UsePassPriority(new QueuePriority("ci", TimeSpan.FromMinutes(Opt("--head-start") is { } h ? double.Parse(h.TrimEnd('m'), CultureInfo.InvariantCulture) : 10)));
        // who was at some moment the first waiter past backfill-until, under either rule: the run whose start the passing rules must keep
        var heads = new HashSet<string>();
        Dictionary<string, DateTime> Sim(bool rule)
        {
            queue = queue with { CapsCpu = rule };
            var live = Records();
            var admittedAt = new Dictionary<string, DateTime>();
            var ends = new Dictionary<string, DateTime>();
            foreach (var r in live)
            {
                r.RunnerPid = Environment.ProcessId;
                r.State = RunState.Queued;
                r.ExitCode = null;
                if (r.CappedFromCores is { } asked) (r.AdmittedCores, r.CappedFromCores, r.CappedAtCores) = (asked, null, null);
                if (recorded[r.Id].AdmittedUtc is { } at && at < from) { admittedAt[r.Id] = at; ends[r.Id] = ended[r.Id]; }
                r.AdmittedUtc = null;
            }
            var source = Clock.Source;
            var now = from;
            Clock.Source = () => now;
            try
            {
                for (; now < to; now += TimeSpan.FromSeconds(5))
                {
                    // the record of this moment: here, waiting or running
                    var here = live.Where(r => r.QueuedUtc <= now
                        && (ends.TryGetValue(r.Id, out var e) ? e > now : admittedAt.ContainsKey(r.Id) || ended[r.Id] > now || recorded[r.Id].AdmittedUtc is not null)).ToList();
                    foreach (var r in here)
                        if (admittedAt.TryGetValue(r.Id, out var at) && r.AdmittedUtc is null) Start(r, at);
                    var admitted = here.Where(r => r.AdmittedUtc is not null).ToList();
                    var sample = samples.MinBy(s => Math.Abs((s.At - now).Ticks))!;
                    var (cores, mem) = (sample.FreeCores, sample.FreeMemMb);
                    foreach (var r in recorded.Values.Where(r => r.AdmittedUtc <= sample.At && ended[r.Id] > sample.At))
                    {
                        var (c, m) = Simulator.MeasuredCharge(r, r, sample.At);
                        (cores, mem) = (cores + c, mem + m);
                    }
                    foreach (var r in admitted)
                    {
                        var (c, m) = Simulator.MeasuredCharge(recorded[r.Id], r, now);
                        (cores, mem) = (cores - c, mem - m);
                    }
                    if (args.Contains("--trace") && now.Second < 5)
                        Console.WriteLine($"  {(rule ? "new" : "old")} {now:HH:mm:ss} booked {admitted.Sum(r => r.AdmittedCores ?? 0):0.#}/{admitted.Sum(r => r.AdmittedMemMb ?? 0)} by {admitted.Count}, sample {sample.At:HH:mm:ss} {sample.FreeCores:0.#}/{sample.FreeMemMb}, free here {cores:0.#}/{mem}; really {string.Join(' ', recorded.Values.Where(r => r.AdmittedUtc <= now && ended[r.Id] > now && !admitted.Any(a => a.Id == r.Id)).Select(r => r.Id[..8]))} | here {string.Join(' ', admitted.Where(a => !(recorded[a.Id].AdmittedUtc <= now && ended[a.Id] > now)).Select(r => r.Id[..8]))}");
                    var room = new Measured.Room { BudgetCores = queue.Cores, BudgetMemMb = queue.MemMb, FreeCores = cores, FreeMemMb = mem, Closed = sample.Closed };
                    var line = here.Where(r => r.AdmittedUtc is null).OrderBy(r => Admission.LineTime(r)).ThenBy(r => r.Id, StringComparer.Ordinal).ToList();
                    if (line.FirstOrDefault(w => Admission.PastBackfill(w, queue, now)) is { } head) heads.Add(head.Id);
                    foreach (var w in line)
                    {
                        if (room.Closed is not null && !w.HeldRunning) continue;
                        var cost = Admission.CostOf(w);
                        var real = Measured.CandidateCost(w, cost);
                        DateTime? StartOf(RunRecord head, RunRecord? beside) => Measured.StartEta(room, head, beside, admitted, queue, now);
                        if (!Admission.Admits(w, queue, cost, w.Exclusive, here, admitted, null, measuredStart: StartOf)
                            && !Admission.Admits(w, queue, cost, w.Exclusive, here, admitted, null, c => room.Fits(c == cost ? real : c), StartOf))
                        {
                            if (Admission.CoreCapped(w, queue, cost, here, admitted, null, room.FreeCores, (cand, c) => room.Fits(Measured.CandidateCost(cand, c)), StartOf) is not { } cap) continue;
                            (w.AdmittedCores, w.CappedAtCores, w.CappedFromCores) = (cap.Cost.Cores, cap.Cost.Cores, cost.Cores);
                            real = Measured.CandidateCost(cap.Candidate, cap.Cost);
                        }
                        room.Take(real);
                        admittedAt[w.Id] = now;
                        var was = recorded[w.Id];
                        ends[w.Id] = ended[w.Id] == DateTime.MaxValue && was.AdmittedUtc is not null ? DateTime.MaxValue : was.AdmittedUtc is { } a ? now + (ended[w.Id] - a) * Admission.Stretch(w)
                            : now + TimeSpan.FromSeconds(was.Prediction?.MedianWallSeconds ?? was.Prediction?.WallSeconds ?? 300);
                        Start(w, now);
                        admitted.Add(w);
                    }
                }
            }
            finally { Clock.Source = source; }
            return admittedAt;

            void Start(RunRecord r, DateTime at)
            {
                var was = recorded[r.Id];
                (r.AdmittedUtc, r.State) = (at, RunState.Running);
                var wall = was.AdmittedUtc is { } a ? ((was.HeartbeatUtc > a ? was.HeartbeatUtc : now) - a).TotalSeconds : 0;
                r.CurrentMemMb = r.MemNeedNowMb = was.MemNeedMb ?? was.PeakMemMb;
                r.CurrentCores = wall > 1 ? Math.Min(was.CpuSeconds / wall, queue.Cores) : null;
            }
        }

        var before = Sim(rule: false);
        var after = Sim(rule: true);
        string At(DateTime? d) => d is { } x ? x < from ? "before" : x.ToString("HH:mm:ss", CultureInfo.InvariantCulture) : "-";
        Console.WriteLine($"{"id",-10} {"queued",-9} {"cores",5} {"MB",6} {"p90 s",6}  {"recorded",-9} {"old rule",-9} {"new rule",-9} name");
        foreach (var r in recorded.Values.OrderBy(Admission.LineTime).ThenBy(r => r.Id, StringComparer.Ordinal))
        {
            if (r.HeldRunning || r.AdmittedUtc < from) continue;
            DateTime? Got(Dictionary<string, DateTime> d) => d.TryGetValue(r.Id, out var x) ? x : null;
            var name = r.Labels is not null && r.Labels.TryGetValue("agent", out var a) ? a : r.Name ?? r.Command;
            Console.WriteLine($"{r.Id[..Math.Min(8, r.Id.Length)],-10} {At(r.QueuedUtc) switch { "before" => r.QueuedUtc!.Value.ToString("HH:mm:ss", CultureInfo.InvariantCulture), var s => s },-9} {r.CappedFromCores ?? r.AdmittedCores,5:0.#} {r.AdmittedMemMb,6} {r.Prediction?.WallSeconds,6:0}  {At(r.AdmittedUtc),-9} {At(Got(before)),-9} {At(Got(after)),-9} {(r.Hold ? "hold " : "")}{name}{(r.AdmittedUtc is null ? $" (left {At(ended[r.Id] == DateTime.MaxValue ? null : ended[r.Id])})" : "")}");
        }
        double Waited(Dictionary<string, DateTime> d) => recorded.Values.Where(r => !r.HeldRunning && !(r.AdmittedUtc < from))
            .Sum(r => ((d.TryGetValue(r.Id, out var x) ? x : r.AdmittedUtc is null && ended[r.Id] < to ? ended[r.Id] : to) - (r.QueuedUtc > from ? r.QueuedUtc!.Value : from)).TotalMinutes);
        foreach (var first in new[] { true, false })
        {
            var ds = recorded.Values.Where(r => !r.HeldRunning && !(r.AdmittedUtc < from) && heads.Contains(r.Id) == first)
                .Select(r => ((after.TryGetValue(r.Id, out var x) ? x : to) - (before.TryGetValue(r.Id, out var y) ? y : to)).TotalMinutes).Order().ToList();
            if (ds.Count > 0)
                Console.WriteLine($"{(first ? "first waiters" : "the others")}: {ds.Count} runs, start under the new rule minus the old: sum {ds.Sum():0.0} min, median {ds[ds.Count / 2]:0.0}, latest +{Math.Max(0, ds[^1]):0.0}, earliest {Math.Min(0, ds[0]):0.0}; later {ds.Count(x => x > 0.2)}, sooner {ds.Count(x => x < -0.2)}");
        }
        double Longest(Dictionary<string, DateTime> d) => recorded.Values.Where(r => !r.HeldRunning && !(r.AdmittedUtc < from)).Select(r => ((d.TryGetValue(r.Id, out var x) ? x : to) - r.QueuedUtc!.Value).TotalMinutes).DefaultIfEmpty(0).Max();
        Console.WriteLine($"longest wait: old rule {Longest(before):0.0} min, new rule {Longest(after):0.0} min");
        Console.WriteLine($"minutes waited in the window, all waiters: recorded {Waited(recorded.Values.Where(r => r.AdmittedUtc is not null).ToDictionary(r => r.Id, r => r.AdmittedUtc!.Value)):0}, old rule {Waited(before):0}, new rule {Waited(after):0}");
        return 0;
    }
}
