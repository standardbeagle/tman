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
    /// this, a stream of small runs that always fit would starve one large one forever. Settable so
    /// a test can prove the bound without waiting minutes; production never changes it.
    /// </summary>
    internal static TimeSpan StarvationBound = TimeSpan.FromMinutes(5);

    /// <summary>Admission attempts made by this process, so a test can prove waiters do not spin.</summary>
    internal static long AttemptsForTest;

    internal static void ResetAttemptsForTest() => Interlocked.Exchange(ref AttemptsForTest, 0);

    /// <summary>The cost a run is admitted with: cores and memory it is expected to bear.</summary>
    public readonly record struct AdmissionCost(double Cores, long MemMb);

    /// <summary>
    /// One of the bucket's <paramref name="maxParallel"/> slots, or null when the run ended while
    /// queued — its record is then final and says why, and it has no child.
    /// </summary>
    public static async Task<FileStream?> ClaimBucketSlot(
        RunRecord record, int maxParallel, TimeSpan timeout, CancellationToken ct)
    {
        var group = record.Group!;
        // holding the slot file, rather than counting live runs, is what admits this run: every
        // racer would read the same count, but only one can create the same file
        var slot = Store.TryAcquireSlot(group, maxParallel);
        if (slot is not null) return slot;

        var said = false;
        var since = Stopwatch.GetTimestamp();
        slot = await Wait(record, timeout, ct, $"a '{group}' slot (all {maxParallel} busy)",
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
    /// The cost a run is expected to bear, in cores and memory:
    /// <list type="number">
    /// <item>a high percentile of the run's bucket's recent records, once there are any;</item>
    /// <item>the alias's declared `cores`/`mem`, or the project's in `defaults`;</item>
    /// <item>the queue's own defaults.</item>
    /// </list>
    /// The high percentile, not the mean, because admission is a ceiling: a run that once took 5 GB
    /// must be sized at 5 GB, and one good sample must not halve a suite's claim. Cores are each
    /// record's average over its life (<see cref="AverageCores"/>), memory its peak.
    /// </summary>
    public static AdmissionCost ExpectedCost(RunRecord record, NamedQueue queue, double? aliasCores, long? aliasMemMb)
    {
        var history = Store.LoadAll()
            .Where(r => r.Group == record.Group && r.Id != record.Id && r.IsFinished)
            .OrderByDescending(r => r.StartedUtc)
            .Take(HistoryDepth)
            .ToList();
        var cores = Percentile(history.Select(AverageCores).Where(v => v > 0).ToList());
        var memMb = Percentile(history.Select(r => (double)r.PeakMemMb).Where(v => v > 0).ToList());
        return new AdmissionCost(
            cores > 0 ? cores : aliasCores ?? queue.DefaultCores,
            memMb > 0 ? (long)Math.Ceiling(memMb) : aliasMemMb ?? queue.DefaultMemMb);
    }

    /// <summary>
    /// The average cores a finished run kept busy: its tree CPU seconds over the wall time it ran.
    /// Admission sizes a run on this, not on <see cref="RunRecord.PeakCores"/> — the peak is a
    /// one-tick spike that made almost every suite look bigger than the whole budget, so a suite
    /// that kept two cores busy for a minute was sized as if it needed every core at once. Memory
    /// stays on peaks: a run that once held 5 GB must still be sized at 5 GB.
    /// </summary>
    static double AverageCores(RunRecord r)
    {
        var seconds = (r.HeartbeatUtc - r.StartedUtc).TotalSeconds;
        return seconds > 0 && r.CpuSeconds > 0 ? r.CpuSeconds / seconds : 0;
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
        foreach (var a in admitted)
        {
            cores += a.Cores;
            memMb += a.MemMb;
        }
        // a lone run is admitted even when it alone exceeds the budget, or a suite larger than the
        // declared budget could never start; the budget is a bound on what runs *beside* it
        if (cores == 0 && memMb == 0) return true;
        return cores + cost.Cores <= queue.Cores && memMb + cost.MemMb <= queue.MemMb;
    }

    /// <summary>
    /// True when <paramref name="cost"/> may start beside the admitted <paramref name="runs"/> and
    /// <paramref name="holds"/>. Holds are declared reservations, not runs, so a run that fits
    /// nowhere beside runs still starts alone when no run is admitted: a suite larger than the whole
    /// budget must be able to start, and a hold beside it does not veto that. Beside a run, a hold's
    /// reservation still counts — it is work the machine is already carrying.
    /// </summary>
    static bool FitsBeside(
        AdmissionCost cost, IReadOnlyList<AdmissionCost> runs, IReadOnlyList<AdmissionCost> holds, NamedQueue queue)
    {
        if (runs.Count == 0) return true;
        return Fits(cost, runs.Concat(holds), queue);
    }

    static AdmissionCost CostOf(RunRecord r) => new(r.AdmittedCores ?? 0, r.AdmittedMemMb ?? 0);

    /// <summary>
    /// True for a `tman hold` record: a declared reservation for work tman did not start. A real
    /// run's command is the executable path tman resolved, so the literal `hold` tells them apart.
    /// </summary>
    static bool IsHold(RunRecord r) => r.Command == "hold";

    /// <summary>
    /// True when <paramref name="hold"/>'s reservation already covers <paramref name="run"/>: the run
    /// is work the hold's own process tree started, so the parent's booking is already counted and
    /// charging the hold against the run would count it twice. Matched by agent session, by the run's
    /// parent chain reaching the hold or the pid the hold watches, or by that pid being an ancestor
    /// of the run's own runner process.
    /// </summary>
    static bool HoldCovers(RunRecord hold, RunRecord run, IEnumerable<RunRecord> all)
    {
        if (hold.AgentSession is { } hs && run.AgentSession is { } rs && hs == rs) return true;
        var heldPid = HeldPid(hold);
        var byId = all.ToDictionary(r => r.Id);
        for (var parentId = run.ParentId; parentId is not null && byId.TryGetValue(parentId, out var parent); parentId = parent.ParentId)
            if (parent.Id == hold.Id || (heldPid is { } p && parent.Pid == p)) return true;
        return heldPid is { } held && ProcUtil.IsAncestor(held, run.RunnerPid);
    }

    /// <summary>The pid a hold watches, parsed from its recorded `--pid=P` arg; null without one.</summary>
    static int? HeldPid(RunRecord hold)
    {
        foreach (var a in hold.Args)
            if (a.StartsWith("--pid=", StringComparison.Ordinal)
                && int.TryParse(a.AsSpan("--pid=".Length), out var p) && p > 0)
                return p;
        return null;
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
    /// exclusive run waits for admitted work to finish and then holds new admissions until it exits;
    /// a non-exclusive run never starts while an exclusive one is admitted. Arrival order is kept,
    /// but a small run may start ahead of a larger waiting one when it fits, and a run waiting past
    /// the starvation bound is admitted next whatever its size.
    /// </summary>
    public static async Task<bool> ClaimAdmission(
        RunRecord record, NamedQueue queue, AdmissionCost cost, bool exclusive,
        double? aliasCores, long? aliasMemMb, CancellationToken ct)
    {
        record.Queue = queue.Name;
        record.QueuedUtc = DateTime.UtcNow;
        record.AdmittedCores = cost.Cores;
        record.AdmittedMemMb = cost.MemMb;
        record.Exclusive = exclusive;

        var gate = QueueKey(queue.Name);
        var said = false;
        long lastReport = Stopwatch.GetTimestamp();

        record.State = RunState.Queued;
        record.StartedUtc = record.HeartbeatUtc = DateTime.UtcNow;
        Store.Save(record);

        // the watcher is armed once, before the first attempt, and kept for the whole wait. A
        // release that lands between an attempt and parking is therefore not lost: the event file
        // already carries it, and the wait returns at once rather than sleeping the backstop.
        using var wake = Store.WatchQueue(gate);
        var since = Stopwatch.GetTimestamp();
        while (true)
        {
            if ((Store.ReadKillRequest(record.Id) ?? (ct.IsCancellationRequested ? CancelledReason : null)) is { } stop)
            { EndQueued(record, stop); return false; }
            var attempt = TryAdmit(record, queue, cost, exclusive, aliasCores, aliasMemMb, gate);
            if (attempt == AdmitOutcome.Admitted) return true;

            var elapsed = Stopwatch.GetElapsedTime(since);
            if (elapsed >= queue.Timeout)
            { EndQueued(record, $"queue timeout waiting for queue '{queue.Name}'"); return false; }

            if (!said)
            {
                Console.Error.WriteLine(
                    $"tman: queued for '{queue.Name}' (needs {cost.Cores:0.#} cores, {Canon.Mem(cost.MemMb)}; " +
                    $"budget {queue.Cores:0.#} cores, {Canon.Mem(queue.MemMb)}, queue-timeout {Canon.Duration(queue.Timeout)})");
                said = true;
                lastReport = Stopwatch.GetTimestamp();
            }
            else if (Stopwatch.GetElapsedTime(lastReport) >= QueueReportInterval)
            {
                Console.Error.WriteLine(
                    $"tman: still queued for '{queue.Name}': position {Position(record, Store.LoadAll())}, waited {Canon.Duration(elapsed)}");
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
                // the gate is held across Reaper.ReapOrphans and Store.LoadAll — two reads of the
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
        RunRecord record, NamedQueue queue, AdmissionCost cost, bool exclusive,
        double? aliasCores, long? aliasMemMb, string gate)
    {
        Interlocked.Increment(ref AttemptsForTest);
        using var held = ClaimGate(gate);
        if (held is null) return AdmitOutcome.GateBusy;
        Reaper.ReapOrphans(quiet: true);

        var all = Store.LoadAll();
        var admitted = AdmittedRuns(queue.Name, all);
        // a hold is a declared reservation for work tman did not start. A run the hold's own process
        // tree started is that reservation's work — the parent's turn already booked it — so the
        // hold must not be charged against it a second time, and it must not keep it from starting
        // (the deadlock: an agent turn's own hold kept the queue non-empty, so a suite larger than
        // the budget waited forever for an empty queue its own parent guaranteed never came). Every
        // other admitted record competes, holds included.
        var competing = admitted.Where(a => !(IsHold(a) && HoldCovers(a, record, all))).ToList();
        var runs = competing.Where(a => !IsHold(a)).Select(CostOf).ToList();
        var holds = competing.Where(IsHold).Select(CostOf).ToList();

        if (exclusive)
        {
            // an exclusive run starts alone: it waits for admitted work to finish, and no run
            // starts while it holds the queue
            if (competing.Count > 0) return AdmitOutcome.NoRoom;
        }
        else
        {
            // a run may not start while an exclusive one is admitted, whatever its cost
            if (ExclusiveHeld(queue.Name, all)) return AdmitOutcome.NoRoom;

            // arrival order, unless a small run can slip into a gap a larger earlier waiter cannot
            // take: the earlier waiter's own cost is what the gap is judged against, so an equal or
            // larger newcomer always queues behind it
            var position = Position(record, all);
            if (position is > 1)
            {
                var earlier = EarlierWaiters(record, all);
                if (earlier.Count > 0)
                {
                    var starving = earlier.Any(o => o.QueuedUtc is { } at && DateTime.UtcNow - at >= StarvationBound);
                    if (starving) return AdmitOutcome.NoRoom;
                    var first = earlier.OrderBy(o => o.QueuedUtc).ThenBy(o => o.Id, StringComparer.Ordinal).First();
                    var firstCost = CostOf(first);
                    if (FitsBeside(firstCost, runs, holds, queue) || !FitsBeside(cost, runs, holds, queue)) return AdmitOutcome.NoRoom;
                }
            }
        }

        if (!FitsBeside(cost, runs, holds, queue)) return AdmitOutcome.NoRoom;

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
        return AdmitOutcome.Admitted;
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
        RunRecord record, TimeSpan timeout, CancellationToken ct, string waitingFor,
        Func<FileStream?> tryClaim, Action<TimeSpan> waiting)
    {
        record.State = RunState.Queued;
        record.StartedUtc = record.HeartbeatUtc = DateTime.UtcNow;
        Store.Save(record);
        var since = Stopwatch.GetTimestamp();
        while (true)
        {
            // before every claim: a run told to stop must not be admitted on the way out
            if ((Store.ReadKillRequest(record.Id) ?? (ct.IsCancellationRequested ? CancelledReason : null)) is { } stop)
                return EndQueued(record, stop);
            if (tryClaim() is { } slot) return slot;
            var elapsed = Stopwatch.GetElapsedTime(since);
            if (elapsed >= timeout)
                return EndQueued(record, $"queue timeout waiting for {waitingFor}");
            waiting(elapsed);

            try { await Task.Delay(PollInterval, ct); }
            catch (OperationCanceledException) { continue; }
            record.HeartbeatUtc = DateTime.UtcNow;
            Store.Save(record);
        }
    }

    static FileStream? EndQueued(RunRecord record, string reason)
    {
        Console.Error.WriteLine($"tman: {reason}");
        record.State = RunState.Killed;
        record.KillReason = reason;
        record.HeartbeatUtc = DateTime.UtcNow;
        // the save is a finished record, so Store.Save touches the queue event: a waiter leaving
        // the line frees a place for whoever was behind it
        Store.Save(record);
        return null;
    }
}
