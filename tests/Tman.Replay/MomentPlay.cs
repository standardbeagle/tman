using Tman;

namespace Tman.Replay;

/// <summary>
/// One machine's queue played from a recorded moment (<see cref="Moment"/>): who starts when under the rules of this build. <c>last</c> is the
/// queue as the last record judged it; its core budget holds only where a sample carries none.
/// </summary>
sealed class MomentPlay(NamedQueue last, IReadOnlyDictionary<string, RunRecord> recorded, IReadOnlyDictionary<string, DateTime> ended,
    IReadOnlyList<MomentPlay.Sample> samples, DateTime from, DateTime to)
{
    public sealed record Sample(DateTime At, double FreeCores, long FreeMemMb, string? Closed, double? BudgetCores, double? BusyCores = null);

    public bool Trace { get; init; }

    /// <summary>Whether a run may start on fewer cores than it asked for, as the machine was set.</summary>
    public bool CapsCpu { get; init; }

    /// <summary>Whether the pressure gate held starts on that machine. Where it only records, a run the bookings allow, or a starving one, started all the same.</summary>
    public bool GateHolds { get; init; }

    /// <summary>The parts of the limit on passes (docs/design/scheduling.md §3: "passes" S2, "drain" S1, "starve" S3b, "project" S3) the old rule is
    /// played without. Null: the two plays differ by A9 alone, as before.</summary>
    public IReadOnlySet<string>? Compare { get; init; }

    /// <summary>What a CI hold for the other surface's machine is taken to find free there, which these samples do not say: room (true) or no reading.</summary>
    public bool PeerFits { get; init; }

    /// <summary>Starts by the bookings alone, as a machine with measured admission on <c>observe</c> makes them.</summary>
    public bool BookingsOnly { get; set; }

    /// <summary>The cutoffs the last play stamped, in seconds in line.</summary>
    public Dictionary<string, double> Cutoffs { get; private set; } = [];

    /// <param name="rule">With what docs/design/scheduling.md A9 asks of a start that takes the booked cores past the limit; false: the rules before it.</param>
    /// <summary>When each run of <c>live</c> (fresh copies of the records) starts. Into <c>heads</c> go the runs that were at some moment the first waiter
    /// past backfill-until: those whose start the passing rules must keep.</summary>
    public Dictionary<string, DateTime> Starts(bool rule, List<RunRecord> live, HashSet<string> heads)
    {
        var queue = last with { CapsCpu = CapsCpu };
        var admittedAt = new Dictionary<string, DateTime>();
        var cutoffs = Cutoffs = [];
        var ends = new Dictionary<string, DateTime>();
        foreach (var r in live)
        {
            r.RunnerPid = Environment.ProcessId;
            r.State = RunState.Queued;
            r.ExitCode = null;
            if (r.CappedFromCores is { } asked) (r.AdmittedCores, r.CappedFromCores, r.CappedAtCores) = (asked, null, null);
            if (recorded[r.Id].AdmittedUtc is { } at && at < from) { admittedAt[r.Id] = at; ends[r.Id] = ended[r.Id]; }
            r.AdmittedUtc = null;
            r.CutoffSeconds = null;
        }
        var source = Clock.Source;
        var now = from;
        Clock.Source = () => now;
        Admission.LimitsStarvation = rule || Compare is not null;
        bool With(string part) => rule || Compare is null || !Compare.Contains(part);
        (Admission.ActingLimits, Admission.JobHoldsStarve, Admission.ProjectsStarvation) =
            ((With("passes") ? Admission.PassLimits.Cutoff : 0) | (With("drain") ? Admission.PassLimits.Drain : 0), With("starve"), With("project"));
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
                // a machine shared with its other side has another budget from one moment to the next; the memory budget is not in the samples
                queue = queue with { Cores = sample.BudgetCores ?? last.Cores, Slowed = sample.Closed is not null };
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
                if (Trace && now.Second < 5)
                    Console.WriteLine($"  {(rule ? "new" : "old")} {now:HH:mm:ss} booked {admitted.Sum(r => r.AdmittedCores ?? 0):0.#}/{admitted.Sum(r => r.AdmittedMemMb ?? 0)} by {admitted.Count}, sample {sample.At:HH:mm:ss} {sample.FreeCores:0.#}/{sample.FreeMemMb}, free here {cores:0.#}/{mem}; really {string.Join(' ', recorded.Values.Where(r => r.AdmittedUtc <= now && ended[r.Id] > now && !admitted.Any(a => a.Id == r.Id)).Select(r => r.Id[..8]))} | here {string.Join(' ', admitted.Where(a => !(recorded[a.Id].AdmittedUtc <= now && ended[a.Id] > now)).Select(r => r.Id[..8]))}");
                var room = new Measured.Room { BudgetCores = queue.Cores, BudgetMemMb = queue.MemMb, FreeCores = cores, FreeMemMb = mem, Closed = BookingsOnly ? "observe" : sample.Closed };
                // the minute samples stand in for the watcher's readings of the last 75 seconds
                // (left out of both plays under --compare: its effect is not that of the parts compared)
                var lately = samples.Where(s => s.At <= sample.At && s.At > sample.At - PressureState.Recent).Max(s => s.BusyCores);
                room.LastingCores = rule && Compare is null ? cores - Math.Max(0, (lately ?? 0) - (sample.BusyCores ?? 0)) : cores;
                var line = here.Where(r => r.AdmittedUtc is null).OrderBy(r => Admission.LineTime(r)).ThenBy(r => r.Id, StringComparer.Ordinal).ToList();
                if (line.FirstOrDefault(w => Admission.PastBackfill(w, queue, now)) is { } head) heads.Add(head.Id);
                queue = queue with { HoldsInFreeMemory = h => Capacity.RunsOnPeer(h) ? PeerFits : sample.Closed is null && Admission.CostOf(h).MemMb <= room.FreeMemMb };
                var reserving = Admission.ReservationHolder(queue.Name, here, now)?.Id;
                foreach (var w in Admission.StampCutoffs(line, reserving, admitted, null, queue, now)) cutoffs[w.Id] = w.CutoffSeconds!.Value;
                foreach (var w in line)
                {
                    if (GateHolds && sample.Closed is not null && !w.HeldRunning) continue;
                    var cost = Admission.CostOf(w);
                    var real = Measured.CandidateCost(w, cost);
                    DateTime? StartOf(RunRecord head, RunRecord? beside) => Measured.StartEta(room, head, beside, admitted, queue, now);
                    if (!Admission.Admits(w, queue, cost, w.Exclusive, here, admitted, null, measuredStart: StartOf)
                        && !Admission.Admits(w, queue, cost, w.Exclusive, here, admitted, null, (c, past) => room.Fits(c == cost ? real : c, past), StartOf))
                    {
                        if (BookingsOnly || Admission.CoreCapped(w, queue, cost, here, admitted, null, room.LastingCores, (cand, c, past) => room.Fits(Measured.CandidateCost(cand, c), past), StartOf) is not { } cap) continue;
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
        finally
        {
            (Clock.Source, Admission.LimitsStarvation) = (source, true);
            (Admission.ActingLimits, Admission.JobHoldsStarve, Admission.ProjectsStarvation) = (Admission.PassLimits.None, true, false);
        }
        return admittedAt;

        void Start(RunRecord r, DateTime at)
        {
            var was = recorded[r.Id];
            (r.AdmittedUtc, r.State) = (at, RunState.Running);
            var wall = was.AdmittedUtc is { } a ? ((was.HeartbeatUtc > a ? was.HeartbeatUtc : now) - a).TotalSeconds : 0;
            r.CurrentMemMb = r.MemNeedNowMb = was.MemNeedMb ?? was.PeakMemMb;
            r.CurrentCores = wall > 1 ? Math.Min(was.CpuSeconds / wall, last.Cores) : null;
        }
    }
}
