using System.Diagnostics;

namespace Tman;

/// <summary>
/// Waiting for admission, as a state of the run rather than a pause before it. A run that cannot be
/// admitted at once saves itself as <see cref="RunState.Queued"/> under the id it will run with, so
/// `tman list` shows it, `tman kill` reaches it, and Ctrl+C ends it with an outcome — none of which
/// a waiter with no record could have. A queue waiter writes that record once, before its first
/// claim, so a run arriving after it sees the line; the write that admits it is the run's own
/// record, so a run that is admitted at once pays the queued save and the admitting one.
/// </summary>
public static class Admission
{
    /// <summary>How often a waiter refreshes its heartbeat and looks for a kill request.</summary>
    static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);

    public const string CancelledReason = "cancelled while queued";

    /// <summary>
    /// How long a run may wait before it is admitted next regardless of smaller arrivals: without
    /// this, a stream of small runs that always fit would starve one large one forever. A run past
    /// the bound reserves the budget and starts once no finite run is admitted, whatever holds and
    /// load outside the queue remain, since neither ends because the queue waits; an exclusive run
    /// past it stops waiting for finite runs as well, since one of them may never end, but never
    /// starts beside another admitted exclusive run. Settable so
    /// a test can prove the bound without waiting minutes; production never changes it.
    /// </summary>
    internal static TimeSpan StarvationBound = TimeSpan.FromMinutes(5);

    /// <summary>
    /// How long a run may hold its queue's reservation (`--reserve`) before it lapses. A reservation
    /// drains the queue at once rather than after <see cref="StarvationBound"/>, so the machine runs
    /// below its budget while it lasts; a reserver that never fits — mis-sized, or behind an admitted
    /// run that never ends — would hold it so for good. A lapsed reserver waits as a plain waiter
    /// that drains nothing: later runs that fit are admitted past it again, and the next reserver in
    /// line takes the reservation. Settable so a test can prove the lapse; production never changes it.
    /// </summary>
    internal static TimeSpan MaxReservationWait = TimeSpan.FromMinutes(30);

    /// <summary>
    /// Reads what the whole host is using. Settable so a test can fake the host's load; production
    /// never changes it.
    /// </summary>
    internal static Func<Host.Usage?> MeasureHost = () => Host.LoadMeasured ? Host.MeasureUsage() : null;

    /// <summary>Admission attempts made by this process, so a test can prove waiters do not spin.</summary>
    internal static long AttemptsForTest;

    internal static void ResetAttemptsForTest() => Interlocked.Exchange(ref AttemptsForTest, 0);

    /// <summary>
    /// The cost a run is admitted with: cores and memory it is expected to bear, and the slots it
    /// takes of a queue that counts them (0 in a queue that does not).
    /// </summary>
    public readonly record struct AdmissionCost(double Cores, long MemMb, int Slots = 0);

    /// <summary>The cost a record was admitted (or is waiting) with.</summary>
    internal static AdmissionCost CostOf(RunRecord r) => new(r.AdmittedCores ?? 0, r.AdmittedMemMb ?? 0, r.AdmittedSlots ?? 0);

    /// <summary>
    /// What an admitted run is charged for admission: the larger of its booking and what its tree uses now,
    /// cores and memory each. A run over its booking takes the room it really holds, and the overage is
    /// counted against it rather than as unattributed load, which the user's reserve absorbed first: on
    /// build3 (2026-12-06) one run booked 8G and held 12.9G, and 17 runs queued behind the room it hid.
    /// A run with no sample yet is charged its booking. Slots are never measured.
    /// </summary>
    internal static AdmissionCost ChargeOf(RunRecord r) => new(
        Math.Max(r.AdmittedCores ?? 0, r.CurrentCores ?? 0),
        Math.Max(r.AdmittedMemMb ?? 0, r.CurrentMemMb ?? 0),
        r.AdmittedSlots ?? 0);

    /// <summary>How far an admitted run is over its booking now; null when it is within it.</summary>
    internal static AdmissionCost? OverBooking(RunRecord r)
    {
        var charge = ChargeOf(r);
        var cores = charge.Cores - (r.AdmittedCores ?? 0);
        var mem = charge.MemMb - (r.AdmittedMemMb ?? 0);
        return cores >= 0.5 || mem >= 256 ? new AdmissionCost(Math.Round(cores, 1), mem) : null;
    }

    /// <summary>
    /// One of the bucket's <paramref name="maxParallel"/> slots, or null when the run ended while
    /// queued — its record is then final and says why, and it has no child.
    /// </summary>
    public static async Task<FileStream?> ClaimBucketSlot(
        RunRecord record, int maxParallel, TimeSpan timeout, CancellationToken ct, Func<string?>? callerGone = null)
    {
        var group = record.Group!;
        // holding the slot file, rather than counting live runs, is what admits this run: every
        // racer would read the same count, but only one can create the same file
        var slot = Store.TryAcquireSlot(group, maxParallel);
        if (slot is not null) return slot;

        var said = false;
        var since = Stopwatch.GetTimestamp();
        slot = await Wait(record, timeout, ct, $"a '{group}' slot (all {maxParallel} busy)", callerGone,
            tryClaim: () =>
            {
                // a slot may be held by a live child whose runner died; free it before waiting on it
                Reaper.ReapOrphans(quiet: true);
                return Store.TryAcquireSlot(group, maxParallel);
            },
            waiting: _ =>
            {
                // said once: a line per poll was 150 lines over a full queue, burying the child's
                // own output once it started
                if (said) return;
                said = true;
                Console.Error.WriteLine(
                    $"tman: all {maxParallel} '{group}' slots busy, waiting (queue-timeout {Canon.Duration(timeout)})...");
            });
        if (slot is not null)
            Console.Error.WriteLine($"tman: slot acquired after {Canon.Duration(Stopwatch.GetElapsedTime(since))}");
        return slot;
    }

    /// <summary>The cost estimator's key: the run's bucket and what it runs, so like work sizes like.</summary>
    public const int HistoryDepth = 20;

    /// <summary>
    /// The cost a run is expected to bear, in cores and memory: a high percentile of the run's
    /// bucket's recent records, else the queue's own defaults, and never less than the alias's
    /// declared `cores`/`mem` (or the project's, in `defaults`). The declaration is a floor, not a
    /// fallback, because history measures only the run's own tree: a build that hands its compile to
    /// a long-lived server outside it (reused MSBuild nodes, VBCSCompiler) averages a fraction of a
    /// core there while the host runs flat out, and only the project knows that.
    /// Memory books the peak: overrunning it kills a run, so a run that once took 5 GB is sized at
    /// 5 GB. Cores book the p90 of each run's mean (CPU-seconds over the run's wall time), because
    /// overrunning CPU only slows a run, and a build that fans out for a few seconds averages far
    /// less than it peaks; the queue's unattributed-load accounting corrects real oversubscription.
    /// A run with no CPU-seconds or no measurable wall time stands in with its peak cores.
    /// </summary>
    public static AdmissionCost ExpectedCost(RunRecord record, NamedQueue queue, double? aliasCores, long? aliasMemMb) =>
        WithinBudget(Uncapped(record, queue, aliasCores, aliasMemMb), queue);

    /// <summary>
    /// <paramref name="cost"/> cut to what <paramref name="queue"/> can ever hold: its configured cores and
    /// memory. A booking above the budget is admitted only alone (the lone-run rule in <see cref="Fits"/>),
    /// so the cut changes no admission. What it changes is everything that reads the booking as room: a
    /// head booked at 16G of a 12G queue showed "short of memory" for as long as anything ran, the scheduler
    /// in front of the queue placed by it, and backfill (<see cref="StartEta"/>) could never find the
    /// head a start. A budget the file does not bound (0) cuts nothing. Slots are a count, never cut.
    /// </summary>
    internal static AdmissionCost WithinBudget(AdmissionCost cost, NamedQueue queue) => cost with
    {
        Cores = queue.Cores > 0 ? Math.Min(cost.Cores, queue.Cores) : cost.Cores,
        MemMb = queue.MemMb > 0 ? Math.Min(cost.MemMb, queue.MemMb) : cost.MemMb,
    };

    static AdmissionCost Uncapped(RunRecord record, NamedQueue queue, double? aliasCores, long? aliasMemMb)
    {
        // the work's own history first (History.Predict): the declared cost is a floor under it
        if (History.Predict(record.Labels, record.Group) is { } predicted)
        {
            record.Prediction = predicted;
            var pc = Math.Max(predicted.Cores, aliasCores ?? 0);
            var pm = Math.Max(predicted.MemMb, aliasMemMb ?? 0);
            return new AdmissionCost(pc > 0 ? pc : queue.DefaultCores, pm > 0 ? pm : queue.DefaultMemMb);
        }
        // history, read once per run before it queues, from the archive's index and filtered as it is
        // read: never every archived record, and never the archive held in memory whole
        var history = Store.LoadHistory(r => r.Group == record.Group && r.Id != record.Id && r.IsFinished, newest: HistoryDepth * 4)
            .OrderByDescending(r => r.StartedUtc)
            .Take(HistoryDepth)
            .ToList();
        var cores = Math.Max(Percentile(history.Select(r => BookedCores(r, queue)).Where(v => v > 0).ToList()), aliasCores ?? 0);
        var memMb = Math.Max(Percentile(history.Select(r => (double)r.PeakMemMb).Where(v => v > 0).ToList()), aliasMemMb ?? 0);
        return new AdmissionCost(
            cores > 0 ? cores : queue.DefaultCores,
            memMb > 0 ? (long)Math.Ceiling(memMb) : queue.DefaultMemMb);
    }

    /// <summary>
    /// A finished run's mean cores; its peak when it has no CPU-seconds or no run time to divide by.
    /// The run time is <see cref="RunRecord.WallSeconds"/>, read off the runner's monotonic clock. Not
    /// a span of wall-clock stamps: WSL2 steps its wall clock, and on 2026-11-22 a 2 s lint whose
    /// start-to-heartbeat span read 0.185 s booked 15.8 cores of an 8-core queue. Nor
    /// <see cref="RunRecord.ChildStartUtc"/>, which Linux recomputes from boot time (a 61 s run on
    /// beagle-ab whose start read 59 s late booked 96.8). A record from before
    /// <see cref="RunRecord.WallSeconds"/> has only the wall-clock span. A mean above the queue's
    /// cores counts as no sample (0): booked, it fits beside nothing and waits at the head of the
    /// queue forever. Only a mean is judged so; a peak is a sampled reading. Not the host's cores:
    /// a record's real cost does not change with the machine judging it, and CI runs on 2-4 cores.
    /// </summary>
    static double BookedCores(RunRecord r, NamedQueue queue)
    {
        var runSeconds = r.WallSeconds ?? (r.HeartbeatUtc - r.StartedUtc).TotalSeconds;
        if (r.CpuSeconds <= 0 || runSeconds <= 0) return r.PeakCores;
        var mean = r.CpuSeconds / runSeconds;
        return mean > queue.Cores ? 0 : mean;
    }

    /// <summary>
    /// The 90th percentile of a small sample, nearest-rank. Empty for no samples, so "no history"
    /// and "history of runs too small to measure" are one answer: fall back to the declared default.
    /// </summary>
    static double Percentile(IReadOnlyList<double> values)
    {
        if (values.Count == 0) return 0;
        var sorted = values.OrderBy(v => v).ToList();
        var rank = (int)Math.Ceiling(0.9 * sorted.Count);
        return sorted[Math.Clamp(rank - 1, 0, sorted.Count - 1)];
    }

    /// <summary>True when a run costing <paramref name="cost"/> fits beside what is admitted.</summary>
    public static bool Fits(AdmissionCost cost, IEnumerable<AdmissionCost> admitted, NamedQueue queue)
    {
        double cores = 0;
        long memMb = 0;
        var slots = 0;
        foreach (var a in admitted)
        {
            cores += a.Cores;
            memMb += a.MemMb;
            slots += a.Slots;
        }
        // the slot budget is a count, checked first and on its own: a booking that costs no cores
        // still takes its slot, so the lone-run rule below must not wave it through
        if (!SlotsFit(cost, slots, queue)) return false;
        // a lone run is admitted even when it alone exceeds the budget, or a suite larger than the
        // declared budget could never start; the budget is a bound on what runs *beside* it
        if (cores == 0 && memMb == 0) return true;
        return cores + cost.Cores <= queue.Cores && memMb + cost.MemMb <= queue.MemMb;
    }

    /// <summary>
    /// True when <paramref name="cost"/>'s slots fit beside <paramref name="booked"/> slots: always in
    /// a queue that counts none, or for a booking that takes none. A lone booking is admitted even
    /// when it alone takes more slots than the budget, as a lone run is for cores.
    /// </summary>
    internal static bool SlotsFit(AdmissionCost cost, int booked, NamedQueue queue) =>
        queue.Slots is not { } budget || cost.Slots == 0 || booked == 0 || booked + cost.Slots <= budget;

    /// <summary>
    /// The host's load that no run in <paramref name="admitted"/> accounts for: what the host is
    /// using, less each run's measured tree cores (its booked cores until it has a sample) and the
    /// larger of its booked memory and what its tree holds, never below zero. Build servers reparented out of a run's tree, and work tman
    /// never started, show up here; what they are is not tman's to know. Null when the host's use
    /// cannot be measured.
    /// </summary>
    public static AdmissionCost? UnattributedLoad(IEnumerable<RunRecord> admitted)
    {
        if (MeasureHost() is not { } host) return null;
        var cores = host.Cores;
        var memMb = host.MemMb;
        foreach (var r in admitted)
        {
            // what each run is charged is counted against it, never as unattributed load: its measured
            // cores (an over-use is charged by ChargeOf), and the larger of its booking and what it holds
            cores -= r.CurrentCores ?? r.AdmittedCores ?? 0;
            memMb -= ChargeOf(r).MemMb;
        }
        return new AdmissionCost(Math.Max(0, cores), Math.Max(0, memMb));
    }

    /// <summary>
    /// The outside load admission books in a queue: host load no run in <paramref name="admitted"/>
    /// accounts for, beyond the user's reserve. Null where the host cannot be measured.
    /// </summary>
    internal static AdmissionCost? OutsideLoad(List<RunRecord> admitted, Capacity.Surface surface) =>
        Capacity.BeyondReserve(UnattributedLoad(admitted), surface);

    /// <summary>
    /// Outside load a lone run is not held back for: an idle host's background, which never reaches
    /// zero, would otherwise keep a run that costs the whole budget waiting out the starvation bound.
    /// </summary>
    internal static readonly AdmissionCost OutsideNoiseFloor = new(1, 1024);

    /// <summary>
    /// Whether a run costing <paramref name="cost"/> fits beside <paramref name="outside"/> load when no
    /// run is admitted. As for a lone run in <see cref="Fits"/>, a cost above the budget is judged as the
    /// whole budget, or it could never start; outside load under <see cref="OutsideNoiseFloor"/> is none.
    /// </summary>
    internal static bool FitsBesideOutside(AdmissionCost cost, AdmissionCost outside, NamedQueue queue)
    {
        if (!SlotsFit(cost, 0, queue)) return false;
        var cores = outside.Cores < OutsideNoiseFloor.Cores ? 0 : outside.Cores;
        var memMb = outside.MemMb < OutsideNoiseFloor.MemMb ? 0 : outside.MemMb;
        return cores + Math.Min(cost.Cores, queue.Cores) <= queue.Cores
            && memMb + Math.Min(cost.MemMb, queue.MemMb) <= queue.MemMb;
    }

    /// <summary>The live records holding an admission in <paramref name="queue"/>.</summary>
    public static List<RunRecord> AdmittedRuns(string queue, IEnumerable<RunRecord> all) =>
        all.Where(r => r.Queue == queue && r.AdmittedUtc is not null && !r.IsFinished).ToList();

    /// <summary>True when <paramref name="queue"/> has a live admitted exclusive run holding it.</summary>
    public static bool ExclusiveHeld(string queue, IEnumerable<RunRecord> all) =>
        AdmittedRuns(queue, all).Any(r => r.Exclusive && Reaper.RunnerAlive(r));

    /// <summary>
    /// Waits for admission to <paramref name="queue"/> by cost: saves the record as queued, then
    /// retries until the expected cost fits beside what is admitted, or the run is killed,
    /// interrupted, or out of the queue's timeout — which end it as killed and return null. An
    /// exclusive run waits for admitted finite runs to finish — not for holds or outside load — or,
    /// past the starvation bound, starts beside the ones still admitted and names them — never beside
    /// another admitted exclusive run, which it waits for however long; it then holds
    /// finite admissions until it exits: a finite run never starts while an exclusive one is
    /// admitted, and a hold still does. While an exclusive run only waits it holds back no hold, and a
    /// finite run that fits passes it until it starves. Arrival order is otherwise kept,
    /// but a small run may start ahead of a larger waiting one when it fits, and a run waiting past
    /// the starvation bound is admitted next whatever its size: it starts once no finite run is
    /// admitted, even beside holds and outside load.
    /// Every attempt judges against the machine config as it is, not as it was when the run joined:
    /// <paramref name="queue"/> is followed through <see cref="LiveQueue"/> (which says what follows
    /// the file and what does not — the queue-timeout does not), and an edit of the file wakes the
    /// waiter as a release does.
    /// </summary>
    /// <param name="waiting">
    /// Told, after every attempt that found no room, where the run stands and the budget that attempt
    /// judged by (the queue's, cut to what the surface may book).
    /// </param>
    public static async Task<bool> ClaimAdmission(
        RunRecord record, NamedQueue queue, AdmissionCost cost, bool exclusive,
        double? aliasCores, long? aliasMemMb, CancellationToken ct, Action<int?, NamedQueue>? waiting = null,
        bool reserve = false, Func<string?>? callerGone = null)
    {
        // read before the record is saved: a config that changed between the caller's read and here
        // is one the caller judged by, and the follower picks up only what changes after it
        var live = new LiveQueue(queue);
        record.Queue = queue.Name;
        record.QueuedUtc = DateTime.UtcNow;
        record.AdmittedCores = cost.Cores;
        record.AdmittedMemMb = cost.MemMb;
        record.AdmittedSlots = cost.Slots > 0 ? cost.Slots : null;
        record.Exclusive = exclusive;

        record.Reserve = reserve;
        var gate = QueueKey(queue.Name);
        var said = false;
        var saidOutside = false;
        var saidLapsed = false;
        string? saidReservation = null;
        long lastReport = Stopwatch.GetTimestamp();

        record.State = RunState.Queued;
        record.StartedUtc = record.HeartbeatUtc = DateTime.UtcNow;
        Store.Save(record);

        // the watcher is armed once, before the first attempt, and kept for the whole wait. A
        // release that lands between an attempt and parking is therefore not lost: the event file
        // already carries it, and the wait returns at once rather than sleeping the backstop. It
        // watches the machine config too: a raised budget is room as surely as a release is, and
        // nothing else would tell a waiter so before the backstop
        using var wake = Store.WatchQueue(gate, Config.MachineConfigPath);
        var since = Stopwatch.GetTimestamp();
        while (true)
        {
            if (Store.ReadKillRequest(record.Id) is { } requested)
            { EndQueued(record, requested, killRequested: true); return false; }
            if (ct.IsCancellationRequested)
            { EndQueued(record, CancelledReason); return false; }
            // a place held for a caller that is gone is held for nobody (see Caller): checked on every
            // wake, so at the latest one backstop after the caller went, and always before an admission
            if (callerGone?.Invoke() is { } gone)
            { EndQueued(record, $"{CancelledReason}: {gone}"); return false; }
            // the budget is re-read before every attempt, so an edit made while the run waited is
            // judged by the attempt that follows it; a bad edit is said once and waited through
            if (live.Refresh() is { } note) Console.Error.WriteLine(note);
            queue = live.Queue;
            var attempt = TryAdmit(record, queue, live.Surface, cost, exclusive, aliasCores, aliasMemMb, gate, out var judged,
                out var reservation);
            if (attempt == AdmitOutcome.Admitted)
            {
                // a fixed form a supervisor can parse to learn the run left the line, said only by a
                // run that said it queued: the child's own first output may be minutes later
                if (said)
                    Console.Error.WriteLine($"tman: admitted to '{queue.Name}' after {Canon.Duration(Stopwatch.GetElapsedTime(since))}");
                return true;
            }

            var elapsed = Stopwatch.GetElapsedTime(since);
            if (elapsed >= queue.Timeout)
            { EndQueued(record, $"queue timeout waiting for queue '{queue.Name}'", timedOutAfter: elapsed); return false; }
            // a caller that reports the line (`tman hold --wait --json`) is told where the run stands
            // after every attempt that did not admit it; it decides what is worth saying
            if (waiting is not null && attempt == AdmitOutcome.NoRoom) waiting(Position(record, Store.LoadLive()), judged!);

            if (!said)
            {
                var slotNeed = cost.Slots > 0 ? $", {cost.Slots} slot(s)" : "";
                Console.Error.WriteLine(
                    $"tman: queued for '{queue.Name}' (needs {cost.Cores:0.#} cores, {Canon.Mem(cost.MemMb)}{slotNeed}; " +
                    $"budget {DescribeBudget(queue)}, queue-timeout {Canon.Duration(queue.Timeout)})");
                if (record.Prediction is { } p)
                    Console.Error.WriteLine($"tman: predicted from history: {p.Why}");
                said = true;
                lastReport = Stopwatch.GetTimestamp();
            }
            // a reservation is said when it changes hands, and when this run's own lapses: a waiter that
            // stopped moving because the queue drains for another run must say whose, and for how long
            if (attempt == AdmitOutcome.NoRoom)
            {
                var key = reservation is null ? null : reservation.Holder.Id == record.Id ? "self" : reservation.Holder.Id;
                if (key != saidReservation && reservation is not null)
                    Console.Error.WriteLine("tman: " + DescribeReservation(reservation, record, queue.Name, DateTime.UtcNow));
                saidReservation = key;
            }
            if (record.Reserve && !saidLapsed && record.ReservedUtc is { } reservedAt && DateTime.UtcNow - reservedAt >= MaxReservationWait)
            {
                Console.Error.WriteLine(
                    $"tman: reservation in '{queue.Name}' lapsed after {Canon.Duration(MaxReservationWait)} without starting; " +
                    "waiting in normal order, so later runs that fit are admitted past it again");
                saidLapsed = true;
            }
            // said once when it starts: nothing tman admitted is in the way, the host is busy with
            // work tman did not start, and the run would otherwise look stuck behind an empty queue
            if (record.WaitingForOutside is { } outside && !saidOutside)
            {
                Console.Error.WriteLine(
                    $"tman: {DescribeOutside(outside)}; nothing is admitted to '{queue.Name}', and the run starts " +
                    $"beside it anyway once it has waited {Canon.Duration(StarvationBound)} in line");
                saidOutside = true;
            }
            else if (Stopwatch.GetElapsedTime(lastReport) >= QueueReportInterval)
            {
                Console.Error.WriteLine(
                    $"tman: still queued for '{queue.Name}': position {Position(record, Store.LoadLive())}, waited {Canon.Duration(elapsed)}" +
                    (reservation is not null ? $"; {DescribeReservation(reservation, record, queue.Name, DateTime.UtcNow)}" : "") +
                    (record.WaitingForOutside is { } still ? $"; {DescribeOutside(still)}" : ""));
                lastReport = Stopwatch.GetTimestamp();
                // the heartbeat rides the report, and a queued heartbeat is not an admission event,
                // so it wakes nobody: waiting costs nothing while the line does not move
                record.HeartbeatUtc = DateTime.UtcNow;
                Store.Save(record);
            }

            // never park past the remaining queue-timeout: a queue-timeout shorter than the
            // backstop would otherwise be honoured up to ten seconds late, and a timeout does not
            // touch the event file, so nothing else would wake the waiter to notice it. The park is
            // taken from the `elapsed` just checked, not a fresh clock read: the report branch above
            // can run for tens of milliseconds, and a negative timeout would throw and abort the run.
            var remaining = queue.Timeout - elapsed;
            if (attempt == AdmitOutcome.GateBusy)
            {
                // the gate is held across Reaper.ReapOrphans and Store.LoadLive — two reads of the
                // whole run store, tens of milliseconds with thousands of records — so a waiter
                // woken by one release can lose the gate to another that was woken by the same
                // event. It must retry the gate, paced, rather than park the backstop: no further
                // event follows when nobody was admitted, so a park here would stall the line for
                // ten seconds. The pace keeps the retry from becoming a spin when the host is full,
                // and the timeout check above still ends it at its queue-timeout if the gate stays
                // held (a suspended or I/O-hung holder).
                try { await Task.Delay(remaining < GateRetryPace ? remaining : GateRetryPace, ct); }
                catch (OperationCanceledException) { }
            }
            else
                await wake.Wait(remaining < IdleBackstop ? remaining : IdleBackstop, ct);
        }
    }

    /// <summary>The waiting line's words for outside load holding a run back.</summary>
    internal static string DescribeOutside(AdmissionCost outside) =>
        $"waiting for outside load: {outside.Cores:0.#} cores, {Canon.Mem(outside.MemMb)} not tman's";

    /// <summary>A queue's budget as the waiting lines say it: cores, memory and, when it counts them, slots.</summary>
    internal static string DescribeBudget(NamedQueue queue) =>
        $"{queue.Cores:0.#} cores, {Canon.Mem(queue.MemMb)}" + (queue.Slots is { } slots ? $", {slots} slots" : "");

    /// <summary>The verdict of one admission attempt under the queue's gate.</summary>
    enum AdmitOutcome
    {
        /// <summary>The run's cost fit and it is now recorded as admitted.</summary>
        Admitted,
        /// <summary>The gate was held by another attempt; the caller should retry it.</summary>
        GateBusy,
        /// <summary>The gate was taken, but the run does not fit — wait for a real event.</summary>
        NoRoom,
    }

    /// <summary>
    /// How long a waiter waits between retries of a gate lock another attempt holds. Short enough
    /// that a waiter that lost the gate to the winner of one release gains it promptly, long enough
    /// that a full host does not turn the retry into a spin (or into a <see cref="Store"/> read per
    /// free CPU cycle).
    /// </summary>
    static readonly TimeSpan GateRetryPace = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// How long a waiter parks on the store before re-checking anyway. Only a guard against a missed
    /// file event — long enough that it is not a poll, short enough to notice a starvation bound.
    /// </summary>
    static readonly TimeSpan IdleBackstop = TimeSpan.FromSeconds(10);

    /// <summary>
    /// One admission attempt under the queue's gate lock, so two runners cannot both read the same
    /// admitted set and both conclude they fit. Admission is ordering: only the run the line says is
    /// next may go ahead of a larger waiter, unless it is small enough to fit beside admitted work.
    /// The gate is not held for microseconds: the attempt reaps orphans and reads the whole run
    /// store under it, tens of milliseconds with thousands of records, so when one release wakes
    /// several waiters each must retry the gate rather than conclude its turn is over — the one the
    /// line admits would otherwise sleep to the backstop while the others did nothing. A
    /// <see cref="AdmitOutcome.GateBusy"/> says exactly that: retry, do not park.
    /// </summary>
    static AdmitOutcome TryAdmit(
        RunRecord record, NamedQueue queue, Func<Capacity.Surface> readSurface, AdmissionCost cost, bool exclusive,
        double? aliasCores, long? aliasMemMb, string gate, out NamedQueue? judged, out ReservationInfo? reservation)
    {
        Interlocked.Increment(ref AttemptsForTest);
        judged = null;
        reservation = null;
        using var held = ClaimGate(gate);
        if (held is null) return AdmitOutcome.GateBusy;
        Reaper.ReapOrphans(quiet: true);

        // live records only: this runs on every wake of every waiter, and finished runs are in the
        // archive (Store.ArchiveDir) where it never looks
        var all = Store.LoadLive();
        var admitted = AdmittedRuns(queue.Name, all);
        // the budget admission judges by is the queue's cut to what this surface may book now: the
        // user's reserve and the peer surface's bookings come off the machine (see Capacity). The
        // reserve and physical host are the ones read with the queue (LiveQueue), so a bad edit of
        // the file is waited through here too rather than thrown out of the attempt
        var surface = readSurface();
        // a surface that shares its machine says what its host is doing, for the peer that cannot see it
        if (surface.Physical is not null) HostLoad.Publish(all, DateTime.UtcNow);
        var effective = judged = Capacity.Effective(queue, surface);
        // load outside the admitted runs is booked beside them, and with nothing admitted it is what
        // the head must fit beside: a head that started whatever the host was doing starved the
        // host's own work (CI jobs, a build in a terminal) of the cores tman then filled. The
        // starvation bound still admits it in the end, or outside load could hold the queue forever.
        // The user's own load eats their reserve before it is charged here
        var outside = OutsideLoad(admitted, surface);
        // the holder stamps when its reservation began, under the gate, so the lapse is measured from
        // the moment it started draining the queue, not from a wait spent behind an earlier reserver
        var now = DateTime.UtcNow;
        if (record.Reserve && record.ReservedUtc is null && ReservationHolder(queue.Name, all, now)?.Id == record.Id)
        {
            record.ReservedUtc = now;
            record.HeartbeatUtc = now;
            Store.Save(record);
            foreach (var r in all.Where(r => r.Id == record.Id)) r.ReservedUtc = now;
        }
        if (!Admits(record, effective, cost, exclusive, all, admitted, outside))
        {
            reservation = ReservationOf(effective, all, admitted, outside, now);
            // said only when outside load is the whole reason: the same run would start on a quiet host
            var blocked = admitted.Count == 0 && outside is not null && Admits(record, effective, cost, exclusive, all, admitted, null)
                ? outside : null;
            if (blocked != record.WaitingForOutside)
            {
                record.WaitingForOutside = blocked;
                record.HeartbeatUtc = DateTime.UtcNow;
                Store.Save(record);
            }
            return AdmitOutcome.NoRoom;
        }
        record.WaitingForOutside = null;

        record.State = RunState.Queued;
        record.AdmittedUtc = DateTime.UtcNow;
        // the wait is stamped in the same save that admits the run, so every door that claims an
        // admission — a run, a hold — records it in the write that books the cost
        if (record.QueuedUtc is { } joined)
            record.QueuedSeconds = (record.AdmittedUtc.Value - joined).TotalSeconds;
        record.HeartbeatUtc = DateTime.UtcNow;
        Store.Save(record);
        // an admission changes the admitted set, which can free a gap or a turn for another waiter
        Store.TouchQueue(gate);
        if (exclusive && admitted.Where(r => !Undrainable(r)).ToList() is { Count: > 0 } beside)
            Console.Error.WriteLine(
                $"tman: exclusive run waited past the starvation bound ({Canon.Duration(StarvationBound)}) in queue " +
                $"'{queue.Name}'; starting beside {beside.Count} admitted run(s) that did not end: " +
                string.Join(", ", beside.Select(r => $"{r.Name ?? Path.GetFileName(r.Command)} ({r.Id})")));
        return AdmitOutcome.Admitted;
    }

    /// <summary>
    /// The admission rule: whether <paramref name="candidate"/>, costing <paramref name="cost"/>, is
    /// admitted now beside <paramref name="admitted"/> and the <paramref name="outside"/> load no
    /// admitted run accounts for (null while nothing is admitted, or where it cannot be measured).
    /// It reads and books nothing: <see cref="TryAdmit"/> applies it under the queue's gate and
    /// records the admission, and `tman queue` asks it about a run that has not arrived, so the
    /// verdict a scheduler reads is this rule and not a copy of it.
    /// </summary>
    internal static bool Admits(
        RunRecord candidate, NamedQueue queue, AdmissionCost cost, bool exclusive,
        List<RunRecord> all, List<RunRecord> admitted, AdmissionCost? outside)
    {
        var costs = admitted.Select(ChargeOf).ToList();
        // a hold of work already running books load that is there whether it is admitted or not
        // (see RunRecord.HeldRunning): it takes no place in line and no room, only a slot
        if (candidate.Hold && candidate.HeldRunning)
            return SlotsFit(cost, costs.Sum(c => c.Slots), queue);
        if (outside is { } load) costs.Add(load);
        // with nothing admitted the budget is shared with outside load alone: a run fits beside it
        // by FitsBesideOutside, which keeps the lone-run rule for a run larger than the budget
        bool FitsNow(AdmissionCost c) =>
            admitted.Count == 0 && outside is { } o ? FitsBesideOutside(c, o, queue) : Fits(c, costs, queue);

        // holds end with their owners' work, which runs as finite tman runs queued behind whoever
        // waits, services never end, and outside load ends on its own clock: waiting for any of
        // them to make room would hold a run that reserves the queue, and everyone behind it, forever
        var onlyUndrainable = admitted.All(Undrainable);
        var starving = Starving(candidate);
        var now = DateTime.UtcNow;
        var holder = ReservationHolder(queue.Name, all, now);
        // a waiter that drains the queue: the reservation's holder, from the moment it joins, or a run
        // past the starvation bound — except a reserver whose reservation lapsed, which drains nothing
        bool Drains(RunRecord o) => o.Id == holder?.Id || (Starving(o) && !LapsedReserver(o, now));
        if (exclusive)
        {
            // an exclusive run starts once no finite run is admitted, whatever holds and outside
            // load remain, and no finite run starts while it holds the queue. Past the starvation
            // bound it stops waiting for finite runs too: a run admitted as finite may never end
            // (a dev server), and the exclusive run reserves the queue for everyone behind it.
            // Another exclusive run is finite and holds the queue on purpose, so it is waited for
            // starving or not: one exclusive run at a time
            if (ExclusiveHeld(queue.Name, all)) return false;
            // nor ahead of an earlier run that holds the queue's reservation: it would hold the queue
            // the reservation drains, and the reserver would wait for it on top of everything else
            if (holder is not null && holder.Id != candidate.Id && candidate.QueuedUtc is not null && JoinedBefore(holder, candidate))
                return false;
            if (!onlyUndrainable && !starving) return false;
        }
        else
        {
            // a finite run may not start while an exclusive one is admitted, whatever its cost; a
            // hold may, since the work it books runs as finite tman runs, which wait
            var exclusiveHeld = ExclusiveHeld(queue.Name, all);
            if (exclusiveHeld && !candidate.Hold) return false;

            // arrival order, unless a small run can slip into a gap a larger earlier waiter cannot
            // take: the earlier waiter's own cost is what the gap is judged against, so an equal or
            // larger newcomer always queues behind it
            var position = Position(candidate, all);
            if (position is > 1)
            {
                // a run keeps its place only ahead of waiters it could delay. An exclusive waiter
                // waits for finite runs to drain, not for room, so judging a newcomer against its
                // cost — which always fits — refused everyone behind it for as long as it waited.
                // A hold delays no waiter that starts beside holds whatever they book (an exclusive
                // or a starving one); a finite run passes an exclusive waiter until it starves, and
                // from then on waits, so the host drains for it
                // in a queue that counts slots, a waiter that needs a slot is delayed by any booking
                // that takes one, a hold included, so it keeps its place ahead of slot-costing holds
                // even while it would otherwise start beside them
                var earlier = EarlierWaiters(candidate, all)
                    .Where(o => candidate.Hold
                        ? !StartsBesideHolds(o) || CompetesForSlots(o, cost, queue)
                        : !o.Exclusive || Drains(o))
                    .ToList();
                // while an exclusive run holds the queue only a hold can start, so a finite waiter
                // keeps no place ahead of one
                if (exclusiveHeld) earlier = earlier.Where(o => o.Hold).ToList();
                if (earlier.Count > 0)
                {
                    var first = earlier.OrderBy(o => o.QueuedUtc).ThenBy(o => o.Id, StringComparer.Ordinal).First();
                    var firstCost = CostOf(first);
                    if (FitsNow(firstCost) || !FitsNow(cost)) return false;
                    // a run that fits a gap an earlier, larger waiter cannot take may take it only if
                    // its history says it ends before that waiter could start anyway (BackfillEndsFirst).
                    // A waiter that drains the queue — a reservation, a starving run — is passed only so:
                    // with no history to say so, nothing passes it. A plain waiter is passed as before
                    // unless both histories say the newcomer would still be running when it could start
                    var drainers = earlier.Where(Drains).ToList();
                    if (drainers.Count > 0)
                    {
                        foreach (var d in drainers)
                            if (BackfillEndsFirst(candidate, d, admitted, outside, queue, now) is not true) return false;
                    }
                    else if (BackfillEndsFirst(candidate, first, admitted, outside, queue, now, onlyWhenItFits: true) is false)
                        return false;
                }
            }
        }

        // an exclusive run that got here starts whatever the cores and memory budget, and a starving
        // one once no finite run is admitted (see above); the lone-run rule in Fits is the same
        // guarantee for an empty queue. The slot budget binds both: it counts holds and services,
        // which neither waits for, and a slot cap that starvation could pass is no cap
        if (exclusive || (starving && onlyUndrainable))
            return SlotsFit(cost, costs.Sum(c => c.Slots), queue);
        return FitsNow(cost);
    }

    /// <summary>
    /// Claims the queue gate, retrying briefly while another runner holds it. The holder's work is a
    /// reap and one store read — tens of milliseconds, not microseconds — so a bounded spin rarely
    /// wins it against a waiter already inside; a loss is reported as <see cref="AdmitOutcome.GateBusy"/>
    /// and the caller retries at its own pace rather than parking, because no event follows a lost
    /// gate when nobody was admitted.
    /// </summary>
    static FileStream? ClaimGate(string gate)
    {
        var deadline = Stopwatch.GetTimestamp() + (long)(Stopwatch.Frequency * 0.5);
        for (;;)
        {
            var held = Store.TryClaimLock(Store.GatePathFor(gate));
            if (held is not null) return held;
            if (Stopwatch.GetTimestamp() >= deadline) return null;
            Thread.Sleep(2);
        }
    }

    /// <summary>
    /// True when the queue cannot wait for <paramref name="run"/> to end: a hold, whose owner's work
    /// may be queued behind it, or a service, which never ends.
    /// </summary>
    static bool Undrainable(RunRecord run) => run.Hold || run.Service;

    /// <summary>
    /// True when <paramref name="waiter"/> and a booking costing <paramref name="cost"/> both take
    /// slots of a queue that counts them, so admitting the booking can take the waiter's slot.
    /// </summary>
    static bool CompetesForSlots(RunRecord waiter, AdmissionCost cost, NamedQueue queue) =>
        queue.Slots is not null && cost.Slots > 0 && (waiter.AdmittedSlots ?? 0) > 0;

    /// <summary>True when <paramref name="run"/> has waited in line past <see cref="StarvationBound"/>.</summary>
    static bool Starving(RunRecord run) =>
        run.QueuedUtc is { } at && DateTime.UtcNow - at >= StarvationBound;

    /// <summary>
    /// True when waiting <paramref name="waiter"/> starts once no finite run is admitted, beside any
    /// holds, whatever they book — so no hold can delay it.
    /// </summary>
    static bool StartsBesideHolds(RunRecord waiter) => waiter.Exclusive || Starving(waiter);

    /// <summary>
    /// The run holding <paramref name="queue"/>'s reservation: the earliest live waiter that asked to
    /// reserve (`--reserve`) and whose reservation has not lapsed, in line order. One per queue: a
    /// later reserver waits in arrival order behind it, and takes the reservation when it is admitted,
    /// ends, its runner (or a hold's owner) dies, or it lapses. Derived from the records every time,
    /// so a reservation needs no release of its own — whatever ends the waiter ends it.
    /// </summary>
    public static RunRecord? ReservationHolder(string queue, IEnumerable<RunRecord> all, DateTime? now = null)
    {
        var at = now ?? DateTime.UtcNow;
        return all
            .Where(o => o is { State: RunState.Queued, AdmittedUtc: null, Reserve: true, QueuedUtc: not null }
                        && o.Queue == queue && !LapsedReserver(o, at) && Reaper.RunnerAlive(o))
            .OrderBy(o => o.QueuedUtc).ThenBy(o => o.Id, StringComparer.Ordinal)
            .FirstOrDefault();
    }

    /// <summary>True when <paramref name="run"/> held a reservation for <see cref="MaxReservationWait"/>.</summary>
    internal static bool LapsedReserver(RunRecord run, DateTime now) =>
        run.Reserve && run.ReservedUtc is { } at && now - at >= MaxReservationWait;

    /// <summary>True when <paramref name="a"/> joined the line before <paramref name="b"/>, as <see cref="Position"/> orders it.</summary>
    static bool JoinedBefore(RunRecord a, RunRecord b) =>
        a.QueuedUtc < b.QueuedUtc || (a.QueuedUtc == b.QueuedUtc && string.CompareOrdinal(a.Id, b.Id) < 0);

    /// <summary>
    /// Whether <paramref name="candidate"/>, started now, is predicted to end before <paramref name="blocker"/>
    /// could start anyway: true or false when both are predictable, null when either is not. Conservative
    /// on both sides: the candidate's long end (its p90 duration) against the admitted runs' typical end
    /// (each one's median duration from its admission), so the projection errs toward the blocker.
    /// With <paramref name="onlyWhenItFits"/>, a blocker the projection never sees fit (it waits on holds
    /// or outside load after every finite run ends) gives null: the newcomer is no delay to it then.
    /// </summary>
    internal static bool? BackfillEndsFirst(RunRecord candidate, RunRecord blocker, List<RunRecord> admitted,
        AdmissionCost? outside, NamedQueue queue, DateTime now, bool onlyWhenItFits = false)
    {
        if (candidate.Prediction is not { WallSeconds: > 0 } p) return null;
        if (StartEta(CostOf(blocker), admitted, outside, queue, now, out _, out var fits) is not { } eta) return null;
        if (onlyWhenItFits && !fits) return null;
        return now + TimeSpan.FromSeconds(p.WallSeconds) <= eta;
    }

    /// <summary>When an admitted run is predicted to end: its admission plus its median duration; null when unknown.</summary>
    internal static DateTime? PredictedEnd(RunRecord r) =>
        r.AdmittedUtc is { } at && r.Prediction is { MedianWallSeconds: > 0 } p ? at + TimeSpan.FromSeconds(p.MedianWallSeconds) : null;

    /// <summary>
    /// When a waiter costing <paramref name="need"/> could start: now if it fits, else the predicted end of
    /// the admitted finite run after which it fits, ending them in predicted order. Holds, services and
    /// outside load are projected never to end. Null when a run it must wait for has no prediction, or
    /// when no finite run is in its way and it still does not fit.
    /// <paramref name="waitingOn"/> is the finite runs it waits for (all of them when the end is unknown);
    /// <paramref name="fits"/> says whether the projection saw it fit, rather than only run out of finite
    /// runs to end — in which case the ETA is the last of their ends, a floor under the real start.
    /// </summary>
    internal static DateTime? StartEta(AdmissionCost need, List<RunRecord> admitted, AdmissionCost? outside, NamedQueue queue,
        DateTime now, out List<RunRecord> waitingOn, out bool fits)
    {
        var remaining = admitted.ToList();
        bool FitsBeside()
        {
            if (remaining.Count == 0)
                return outside is { } o ? FitsBesideOutside(need, o, queue) : SlotsFit(need, 0, queue);
            var costs = remaining.Select(ChargeOf).ToList();
            if (outside is { } load) costs.Add(load);
            return Fits(need, costs, queue);
        }
        waitingOn = [];
        fits = FitsBeside();
        if (fits) return now;
        var finite = admitted.Where(r => !Undrainable(r))
            .Select(r => (Run: r, End: PredictedEnd(r)))
            .OrderBy(e => e.End ?? DateTime.MaxValue).ThenBy(e => e.Run.Id, StringComparer.Ordinal)
            .ToList();
        var last = now;
        foreach (var (run, end) in finite)
        {
            if (end is not { } e)
            {
                waitingOn = finite.Select(f => f.Run).ToList();
                return null;
            }
            waitingOn.Add(run);
            remaining.Remove(run);
            if (e > last) last = e;
            if (FitsBeside()) { fits = true; return last; }
        }
        return finite.Count == 0 ? null : last;
    }

    /// <summary>A queue's reservation as the reports say it: who holds it, the runs it waits on, and when it could start.</summary>
    public sealed record ReservationInfo(RunRecord Holder, List<RunRecord> WaitingOn, DateTime? Eta);

    /// <summary>
    /// The reservation in <paramref name="queue"/> (the budget as admission judges it), or null when no
    /// run holds one. <paramref name="admitted"/> is the queue's admitted runs; null reads them from <paramref name="all"/>.
    /// </summary>
    internal static ReservationInfo? ReservationOf(NamedQueue queue, List<RunRecord> all, List<RunRecord>? admitted,
        AdmissionCost? outside, DateTime now)
    {
        if (ReservationHolder(queue.Name, all, now) is not { } holder) return null;
        var eta = StartEta(CostOf(holder), admitted ?? AdmittedRuns(queue.Name, all), outside, queue, now, out var on, out _);
        return new ReservationInfo(holder, on, eta);
    }

    /// <summary>A run as the reservation lines name it: its name (or command) and id, and the agent its labels name.</summary>
    internal static string Who(RunRecord r) =>
        $"{r.Name ?? Path.GetFileName(r.Command)}" +
        (r.Labels is not null && r.Labels.TryGetValue("agent", out var agent) ? $" [{agent}]" : "") + $" ({r.Id})";

    /// <summary>"~12 min", "any moment", or "start not predictable": a reservation's ETA as the waiting lines say it.</summary>
    internal static string DescribeEta(DateTime? eta, DateTime now) =>
        eta is not { } e ? "start not predictable"
        : e <= now + TimeSpan.FromSeconds(30) ? "any moment"
        : $"~{Math.Ceiling((e - now).TotalMinutes):0} min";

    /// <summary>
    /// The waiting line's words for a reservation, from <paramref name="self"/>'s side: the holder says
    /// what it drains for and waits on; anyone else says whose reservation it is queued behind.
    /// </summary>
    internal static string DescribeReservation(ReservationInfo info, RunRecord self, string queue, DateTime now)
    {
        if (info.Holder.Id != self.Id)
            return $"queued behind reservation by {Who(info.Holder)} (draining, {DescribeEta(info.Eta, now)})";
        var on = info.WaitingOn.Count == 0 ? "waiting for room beside holds and outside load"
            : $"waiting on {info.WaitingOn.Count} admitted run(s): " +
              string.Join(", ", info.WaitingOn.Take(4).Select(Who)) + (info.WaitingOn.Count > 4 ? ", ..." : "");
        return $"holding the reservation in '{queue}': draining, no later run starts ahead unless it ends first; " +
               $"{on}; {DescribeEta(info.Eta, now)} (lapses after {Canon.Duration(MaxReservationWait)})";
    }

    static List<RunRecord> EarlierWaiters(RunRecord run, IEnumerable<RunRecord> all)
    {
        var joined = run.QueuedUtc!.Value;
        return all.Where(o =>
            o is { State: RunState.Queued, AdmittedUtc: null, QueuedUtc: { } at }
            && o.Queue == run.Queue
            && (at < joined || (at == joined && string.CompareOrdinal(o.Id, run.Id) < 0))
            && Reaper.RunnerAlive(o)).ToList();
    }

    /// <summary>The slot key a named queue's gate is claimed under, machine-wide.</summary>
    internal static string QueueKey(string queue) => "queue:" + queue;

    /// <summary>How often a named queue's waiter says where it stands.</summary>
    static readonly TimeSpan QueueReportInterval = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Where <paramref name="run"/> stands in its named queue's line: 1 + the live waiters that
    /// joined before it, by join time and then id, so every reader agrees on the order. Null for a
    /// run not waiting in a named queue. A waiter whose tman died holds no place.
    /// </summary>
    public static int? Position(RunRecord run, IEnumerable<RunRecord> all)
    {
        if (run is not { State: RunState.Queued, AdmittedUtc: null, Queue: { } queue, QueuedUtc: { } joined }) return null;
        return 1 + all.Count(o =>
            o is { State: RunState.Queued, AdmittedUtc: null, QueuedUtc: { } at }
            && o.Queue == queue
            && (at < joined || (at == joined && string.CompareOrdinal(o.Id, run.Id) < 0))
            && Reaper.RunnerAlive(o));
    }

    /// <summary>
    /// Saves <paramref name="record"/> as queued and retries <paramref name="tryClaim"/> until it
    /// returns a slot, or the run is killed, interrupted, or out of <paramref name="timeout"/> —
    /// which end it as killed with the reason, and return null. <paramref name="waiting"/> is told
    /// how long the run has waited after every claim that failed.
    /// </summary>
    static async Task<FileStream?> Wait(
        RunRecord record, TimeSpan timeout, CancellationToken ct, string waitingFor, Func<string?>? callerGone,
        Func<FileStream?> tryClaim, Action<TimeSpan> waiting)
    {
        record.State = RunState.Queued;
        record.StartedUtc = record.HeartbeatUtc = DateTime.UtcNow;
        Store.Save(record);
        var since = Stopwatch.GetTimestamp();
        while (true)
        {
            // before every claim: a run told to stop must not be admitted on the way out
            if (Store.ReadKillRequest(record.Id) is { } requested)
                return EndQueued(record, requested, killRequested: true);
            if (ct.IsCancellationRequested)
                return EndQueued(record, CancelledReason);
            if (callerGone?.Invoke() is { } gone)
                return EndQueued(record, $"{CancelledReason}: {gone}");
            if (tryClaim() is { } slot) return slot;
            var elapsed = Stopwatch.GetElapsedTime(since);
            if (elapsed >= timeout)
                return EndQueued(record, $"queue timeout waiting for {waitingFor}", timedOutAfter: elapsed);
            waiting(elapsed);

            try { await Task.Delay(PollInterval, ct); }
            catch (OperationCanceledException) { continue; }
            record.HeartbeatUtc = DateTime.UtcNow;
            Store.Save(record);
        }
    }

    static FileStream? EndQueued(RunRecord record, string reason, bool killRequested = false, TimeSpan? timedOutAfter = null)
    {
        Console.Error.WriteLine($"tman: {reason}");
        if (killRequested) record.EndOnKillRequest(reason);
        else if (timedOutAfter is { } waited) record.EndOnQueueTimeout(reason, waited);
        else
        {
            record.State = RunState.Killed;
            record.KillReason = reason;
        }
        record.HeartbeatUtc = DateTime.UtcNow;
        // the save is a finished record, so Store.Save touches the queue event: a waiter leaving
        // the line frees a place for whoever was behind it
        Store.Save(record);
        return null;
    }
}
