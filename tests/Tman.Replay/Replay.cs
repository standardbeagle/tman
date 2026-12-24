using Tman;

namespace Tman.Replay;

/// <summary>One machine's recorded line: its queue's budget, and the runs and holds that joined it.</summary>
public sealed record Line(string Name, double Cores, long MemMb, IReadOnlyList<RunRecord> Runs);

/// <summary>What one run waited, as recorded and as replayed.</summary>
public sealed record Wait(RunRecord Run, TimeSpan Recorded, TimeSpan Replayed, DateTime StartedUtc);

/// <summary>
/// Replays a recorded line through the admission rules tman runs (<see cref="Admission.Admits"/>, the reservation,
/// the starvation bound, backfill) on a fake clock, so a change of bookings or rules can be judged on recorded work
/// before it is tried on a machine.
/// <para>
/// What it keeps from the record: who joined, when, what each booked, how long each ran, and what its history
/// predicted. What it decides itself: every admission. A pass runs on every arrival and end, when a waiter reaches the
/// starvation bound, and every <see cref="PassEvery"/> while anyone waits, as the arbiter's backstop does.
/// </para>
/// <para>
/// One agent's jobs follow one another. When a job was submitted after another of the same chain had ended, it is
/// replayed the same gap after that one's replayed end; otherwise a replay that starts jobs sooner or later would
/// pile up work nobody would have submitted.
/// </para>
/// <para>
/// What it does not know: load tman did not start, what the other side of a shared machine was doing, and how much
/// slower a job runs beside more work. Durations are the recorded ones.
/// </para>
/// </summary>
public static class Simulator
{
    public static readonly TimeSpan PassEvery = TimeSpan.FromSeconds(30);
    /// <summary>How long past the last recorded moment a replay goes on; what still waits then is left out of the waits.</summary>
    public static readonly TimeSpan Horizon = TimeSpan.FromHours(12);

    /// <summary>The label that says whose job it is, most specific first: an agent's session, a workflow's task.</summary>
    static readonly string[] ChainLabels = ["session", "btproc", "task"];

    enum Kind { End, Arrive, Pass }

    sealed class Item
    {
        public required RunRecord Recorded { get; init; }
        public required RunRecord Live { get; init; }
        public required TimeSpan Ran { get; init; }
        /// <summary>Admitted before the replay's window: running when it opens.</summary>
        public required bool Before { get; init; }
        /// <summary>Booked as work already under way: it took no place in line.</summary>
        public required bool AtOnce { get; init; }
        public List<(Item Next, TimeSpan Gap)> Followers { get; } = [];
    }

    /// <param name="size">What to book a run instead of what was recorded; null keeps the record's.</param>
    /// <param name="from">
    /// Replay what joined from then on. What was already admitted stays admitted until it ended, as recorded:
    /// a week-old service's hold is not in the window, and the window is not like it was without it.
    /// </param>
    /// <param name="measured">
    /// Replay measured admission (<see cref="Measured"/>) with this margin besides the bookings; null replays bookings alone. What the
    /// host had in use is not in the record, so it is rebuilt from what each admitted run was recorded to need (<see cref="MeasuredCharge"/>)
    /// plus <see cref="MeasuredBaselineMb"/> for work tman did not start.
    /// </param>
    public static List<Wait> Run(Line line, Func<RunRecord, (double Cores, long MemMb)>? size = null, DateTime from = default, double? measured = null)
    {
        var queue = new NamedQueue("q", line.Cores, line.MemMb, TimeSpan.FromDays(1), 1, 1024) { CapsCpu = CpuCapped && KeepsFewestStart };
        var items = line.Runs.Where(r => Replayable(r) && EndOf(r) > from).OrderBy(r => r.QueuedUtc).ThenBy(r => r.Id, StringComparer.Ordinal)
            .Select(r => ItemOf(r, size, from)).ToList();
        var first = Chain(items);

        var events = new PriorityQueue<(Kind Kind, Item? Item), (DateTime At, int Order, int Seq)>();
        var seq = 0;
        void At(DateTime at, Kind kind, Item? item) => events.Enqueue((kind, item), (at, (int)kind, seq++));
        // a hold may wait for room that never comes, beside services that never end
        var horizon = items.Count == 0 ? default
            : items.Max(i => i.Recorded.IsFinished ? i.Recorded.HeartbeatUtc : i.Recorded.AdmittedUtc!.Value) + Horizon;
        foreach (var i in first) At(i.Before ? i.Recorded.AdmittedUtc!.Value : i.Recorded.QueuedUtc!.Value, Kind.Arrive, i);

        var live = new List<RunRecord>();
        var byId = items.ToDictionary(i => i.Live.Id);
        var waits = new List<Wait>();
        Fullness = default;
        HeadWaits = [];
        (Capped, CappedExtraHours) = (0, 0);
        (string? Id, DateTime Since) front = (null, default);
        var source = Clock.Source;
        DateTime now = default, passDue = DateTime.MinValue;
        Clock.Source = () => now;
        try
        {
            while (events.TryDequeue(out var e, out var key) && key.At <= horizon)
            {
                if (now != default && key.At > now && now >= from)
                {
                    var held = MeasuredBaselineMb + live.Where(r => r.AdmittedUtc is not null).Sum(r => byId[r.Id].Recorded is var x ? x.MemNeedMb ?? x.PeakMemMb : 0);
                    var hours = (key.At - now).TotalHours;
                    if (held > line.MemMb) Fullness.OverBudget += hours;
                    if (held > HostMemMb) Fullness.OverHost += hours;
                    Fullness.WorstMb = Math.Max(Fullness.WorstMb, held);
                }
                now = key.At;
                switch (e.Kind)
                {
                    case Kind.End:
                        live.Remove(e.Item!.Live);
                        foreach (var (next, gap) in e.Item.Followers) At(now + gap, Kind.Arrive, next);
                        break;
                    case Kind.Arrive:
                        e.Item!.Live.QueuedUtc = e.Item.Live.StartedUtc = now;
                        live.Add(e.Item.Live);
                        if (e.Item.Before)
                        {
                            e.Item.Live.AdmittedUtc = now;
                            e.Item.Live.State = RunState.Running;
                            At(now + e.Item.Ran, Kind.End, e.Item);
                        }
                        if (!e.Item.AtOnce) At(now + Admission.StarvationBound, Kind.Pass, null);
                        break;
                }
                // everything that happens at one moment is seen by one pass
                if (events.TryPeek(out _, out var upcoming) && upcoming.At == now) continue;

                foreach (var r in Pass(queue, live, now, measured, byId))
                {
                    var item = byId[r.Id];
                    At(now + item.Ran * Slowdown(item.Recorded, r), Kind.End, item);
                    if (!item.AtOnce && item.Recorded.QueuedUtc >= from)
                        waits.Add(new Wait(item.Recorded, item.Recorded.AdmittedUtc!.Value - item.Recorded.QueuedUtc!.Value,
                            now - r.QueuedUtc!.Value, now));
                }
                var firstNow = live.Where(r => r.AdmittedUtc is null && !r.Hold).OrderBy(r => r.QueuedUtc).ThenBy(r => r.Id, StringComparer.Ordinal).FirstOrDefault()?.Id;
                if (firstNow != front.Id)
                {
                    if (front.Id is not null && now >= from) HeadWaits.Add((now - front.Since).TotalHours);
                    front = (firstNow, now);
                }
                if (passDue <= now && live.Any(r => r.AdmittedUtc is null))
                {
                    passDue = now + PassEvery;
                    At(passDue, Kind.Pass, null);
                }
            }
        }
        finally { Clock.Source = source; }
        return waits;
    }

    /// <summary>One pass over the line, as <see cref="Arbiter"/> walks it: in order, each judged beside those before it.</summary>
    static List<RunRecord> Pass(NamedQueue queue, List<RunRecord> live, DateTime now, double? margin, Dictionary<string, Item> byId)
    {
        var started = new List<RunRecord>();
        var admitted = Admission.AdmittedRuns(queue.Name, live);
        if (Admission.ReservationHolder(queue.Name, live, now) is { ReservedUtc: null } holder) holder.ReservedUtc = now;
        double freeCores = 0;
        long freeMem = 0;
        if (margin is { } m)
        {
            freeMem = queue.MemMb - MeasuredBaselineMb - (long)(m * queue.MemMb);
            freeCores = queue.Cores;
            foreach (var a in admitted)
            {
                var (c, mem) = MeasuredCharge(byId[a.Id].Recorded, a, now);
                (freeCores, freeMem) = (freeCores - c, freeMem - mem);
            }
        }
        Admission.StampCutoffs(live.Where(r => r.AdmittedUtc is null).OrderBy(r => Admission.LineTime(r)).ThenBy(r => r.Id, StringComparer.Ordinal), null, admitted, null, queue, now);
        foreach (var w in live.Where(r => r.AdmittedUtc is null).OrderBy(r => r.QueuedUtc).ThenBy(r => r.Id, StringComparer.Ordinal).ToList())
        {
            var cost = Admission.CostOf(w);
            var real = Measured.CandidateCost(w, cost);
            // a run's cores are constant here, so the busiest of the last 75 seconds is what is busy now (A9)
            Func<Admission.AdmissionCost, bool, bool>? fits = margin is null ? null
                : (c, _) => (c == cost ? real : c) is var x && x.MemMb <= freeMem && x.Cores <= freeCores + 1e-9;
            Func<RunRecord, RunRecord?, DateTime?>? starts = margin is null ? null : (head, beside) =>
            {
                var need = Measured.CandidateCost(head, Admission.CostOf(head));
                var taken = beside is null ? default : Measured.CandidateCost(beside, Admission.CostOf(beside));
                var (c0, m0, at) = (freeCores - taken.Cores, freeMem - taken.MemMb, now);
                foreach (var (run, end) in admitted.Where(r => !Admission.Undrainable(r) && !Admission.PassedIt(r, head, queue, now)).Select(r => (r, Admission.PredictedEnd(r, now))).OrderBy(e => e.Item2 ?? DateTime.MaxValue))
                {
                    if (need.MemMb <= m0 && need.Cores <= c0 + 1e-9) return at;
                    if (end is not { } e) return null;
                    var (c, mem) = MeasuredCharge(byId[run.Id].Recorded, run, now);
                    (c0, m0, at) = (c0 + c, m0 + mem, e);
                }
                return need.MemMb <= m0 && need.Cores <= c0 + 1e-9 ? at : null;
            };
            if (!Admission.Admits(w, queue, cost, w.Exclusive, live, admitted, null, fits, starts))
            {
                // CPU-capped admission, as the arbiter makes it (Admission.CoreCapped)
                if (!CpuCapped || Admission.CoreCapped(w, queue, cost, live, admitted, null, margin is null ? null : freeCores,
                        margin is null ? null : (cand, c, _) => Measured.CandidateCost(cand, c) is var x && x.MemMb <= freeMem && x.Cores <= freeCores + 1e-9,
                        starts) is not { } cap) continue;
                (w.AdmittedCores, w.CappedFromCores) = (cap.Cost.Cores, cost.Cores);
                real = Measured.CandidateCost(w, cap.Cost);
                Capped++;
            }
            (freeCores, freeMem) = (freeCores - real.Cores, freeMem - real.MemMb);
            w.AdmittedUtc = now;
            w.State = RunState.Running;
            admitted.Add(w);
            started.Add(w);
        }
        return started;
    }

    /// <summary>Whether the replay makes CPU-capped admissions (<see cref="Admission.CoreCapped"/>); off replays the rule before it.</summary>
    public static bool CpuCapped;
    /// <summary>Whether a passer must also leave a waiter's start at its fewest cores where it is (<see cref="Admission.AtFewestCores"/>); off replays the rule before it.</summary>
    public static bool KeepsFewestStart;
    /// <summary>How many runs the last replay admitted capped, and the hours their stretch added to their runs.</summary>
    public static int Capped;
    public static double CappedExtraHours;

    /// <summary>
    /// How much longer a run took replayed than recorded: a capped run is slowed only as far as its recorded mean cores exceed its grant
    /// (a run whose work never used its prediction loses nothing to the cap), never sped up; an uncapped run as recorded. The duration the
    /// planning projects is the prediction stretched in full (Admission.Stretch); this is what the work would really have done.
    /// </summary>
    internal static double Slowdown(RunRecord recorded, RunRecord live)
    {
        if (live.CappedFromCores is null || live.AdmittedCores is not > 0 and var _) return 1;
        var wall = recorded.WallSeconds ?? (recorded.IsFinished ? (recorded.HeartbeatUtc - recorded.AdmittedUtc!.Value).TotalSeconds : 0);
        var mean = wall > 0 && recorded.CpuSeconds > 0 ? recorded.CpuSeconds / wall : live.CappedFromCores.Value;
        var slow = Math.Max(1, mean / live.AdmittedCores!.Value);
        if (recorded.IsFinished && recorded.AdmittedUtc is { } at) CappedExtraHours += (recorded.HeartbeatUtc - at).TotalHours * (slow - 1);
        return slow;
    }

    /// <summary>A hold that has been level for <see cref="HoldUsage.LevelAfter"/> is charged its peak alone (the live rule reads when it last rose; the record does not say).</summary>
    public static bool LevelHolds = true;

    /// <summary>
    /// How full the machine would have been: hours of the last replay in which the recorded peaks of everything admitted, plus the baseline,
    /// came over the queue's budget and over <see cref="HostMemMb"/>. Too high by as much as peaks do not fall together, alike in every replay.
    /// </summary>
    public static (double OverBudget, double OverHost, long WorstMb) Fullness;
    public static long HostMemMb = 29220;
    /// <summary>How long each run of the last replay stood first in line, in hours.</summary>
    public static List<double> HeadWaits = [];

    /// <summary>What work tman did not start is taken to hold, in a measured replay.</summary>
    public const long MeasuredBaselineMb = 2048;

    /// <summary>
    /// What a measured replay charges an admitted run: its booking for its first minute (a hold, its first ten); then what it was recorded
    /// to need at most, × 1.1 — its peak for the whole of its life, which the live rule (memory in use plus the rest of a curve) only ever
    /// improves on — or its booking when nothing was recorded. Cores: its booking, then its recorded mean.
    /// </summary>
    internal static (double Cores, long MemMb) MeasuredCharge(RunRecord recorded, RunRecord live, DateTime now)
    {
        var age = now - live.AdmittedUtc!.Value;
        var booked = (live.AdmittedCores ?? 0, live.AdmittedMemMb ?? 0);
        if (live.Hold && live.Prediction is { Source: "job" } job && age < Measured.HoldSettle)
            return (booked.Item1, Math.Min(booked.Item2, job.MemMb));
        if (live.Hold && LevelHolds && age >= Measured.HoldSettle + HoldUsage.LevelAfter && recorded.PeakMemMb > 0)
            return (Math.Min(booked.Item1, Math.Max(0.1, recorded.PeakCores)), Math.Min(booked.Item2, recorded.PeakMemMb));
        if (live.Hold)
            return age < Measured.HoldSettle || recorded.PeakMemMb <= 0 ? booked
                : (Math.Min(booked.Item1, Math.Max(0.1, recorded.PeakCores)), Math.Min(booked.Item2, (long)(recorded.PeakMemMb * 1.25) + 256));
        var need = recorded.MemNeedMb ?? (recorded.PeakMemMb > 0 ? recorded.PeakMemMb : null);
        if (age < Measured.Warmup || need is null) return booked;
        var wall = recorded.WallSeconds ?? 0;
        var cores = wall > 0 && recorded.CpuSeconds > 0 ? recorded.CpuSeconds / wall : booked.Item1;
        return (cores, (long)(need.Value * 1.1));
    }

    /// <summary>Joined a line and was admitted: what a replay needs to know of a run. A nested run books nothing.</summary>
    static bool Replayable(RunRecord r) =>
        r is { QueuedUtc: not null, AdmittedUtc: not null, ParentId: null } && EndOf(r) >= r.AdmittedUtc;

    /// <summary>When it ended; a run that had not ended when the records were read is taken to run on.</summary>
    static DateTime EndOf(RunRecord r) => r.IsFinished ? r.HeartbeatUtc : DateTime.MaxValue;

    static Item ItemOf(RunRecord r, Func<RunRecord, (double Cores, long MemMb)>? size, DateTime from)
    {
        var before = r.AdmittedUtc <= from;
        var (cores, mem) = size?.Invoke(r) ?? (r.AdmittedCores ?? 0, r.AdmittedMemMb ?? 0);
        // a summary does not say whether a hold was of work already running; one admitted in its first second was
        var running = r.Hold && (r.HeldRunning || (r.Detached && r.AdmittedUtc - r.QueuedUtc < TimeSpan.FromSeconds(1)));
        return new Item
        {
            Recorded = r,
            Before = before,
            AtOnce = running || before,
            Ran = r.IsFinished ? r.HeartbeatUtc - r.AdmittedUtc!.Value : TimeSpan.FromDays(365),
            Live = new RunRecord
            {
                Id = r.Id, Command = r.Command, Args = [], Queue = "q", State = RunState.Queued, Group = r.Group,
                Labels = r.Labels, Hold = r.Hold, HeldRunning = running, Service = r.Service, Exclusive = r.Exclusive,
                Reserve = r.Reserve, Prediction = r.Prediction, AdmittedCores = cores, AdmittedMemMb = mem,
                // alive to the rules that ask
                RunnerPid = Environment.ProcessId,
            },
        };
    }

    /// <summary>Links each job to the one of its chain it followed; returns those that followed none.</summary>
    static List<Item> Chain(List<Item> items)
    {
        var first = new List<Item>();
        var ended = new Dictionary<string, List<Item>>(StringComparer.Ordinal);
        foreach (var i in items)
        {
            var r = i.Recorded;
            var label = ChainLabels.FirstOrDefault(l => r.Labels is not null && r.Labels.ContainsKey(l));
            if (i.AtOnce || label is null) { first.Add(i); continue; }
            var chain = label + "=" + r.Labels![label];
            if (!ended.TryGetValue(chain, out var before)) ended[chain] = before = [];
            var previous = before.Where(b => EndOf(b.Recorded) <= r.QueuedUtc).MaxBy(b => b.Recorded.HeartbeatUtc);
            if (previous is null) first.Add(i);
            else previous.Followers.Add((i, r.QueuedUtc!.Value - previous.Recorded.HeartbeatUtc));
            before.Add(i);
        }
        return first;
    }

    /// <summary>Nearest-rank percentile of some waits, in seconds; 0 for none.</summary>
    public static double Percentile(IEnumerable<TimeSpan> waits, double p)
    {
        var s = waits.Select(w => w.TotalSeconds).Order().ToList();
        return s.Count == 0 ? 0 : s[Math.Clamp((int)Math.Ceiling(p * s.Count) - 1, 0, s.Count - 1)];
    }
}
