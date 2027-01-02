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
    /// takes of a queue that counts them (0 in a queue that does not). <paramref name="OnPeer"/>: the work runs on the other
    /// surface of this machine (<see cref="Capacity.RunsOnPeer"/>), so in WSL it takes the machine's memory and none of the VM's.
    /// <paramref name="Unbooked"/>: measured load nothing here booked, which the machine's account has already as memory in use.
    /// </summary>
    public readonly record struct AdmissionCost(double Cores, long MemMb, int Slots = 0, bool OnPeer = false, bool Unbooked = false);

    /// <summary>
    /// What a set of bookings adds up to: together, and the part of it that runs on the other surface. The two are kept apart because
    /// they draw on different memory: the VM's, and the machine's (<see cref="HostAccount"/>).
    /// </summary>
    internal readonly record struct Booked(double Cores, long MemMb, int Slots, double PeerCores, long PeerMemMb, long UnbookedMemMb = 0)
    {
        public static Booked Of(IEnumerable<AdmissionCost> costs)
        {
            var (cores, mem, slots, peerCores, peerMem, unbooked) = (0d, 0L, 0, 0d, 0L, 0L);
            foreach (var c in costs)
            {
                (cores, mem, slots) = (cores + c.Cores, mem + c.MemMb, slots + c.Slots);
                if (c.OnPeer) (peerCores, peerMem) = (peerCores + c.Cores, peerMem + c.MemMb);
                if (c.Unbooked) unbooked += c.MemMb;
            }
            return new Booked(cores, mem, slots, peerCores, peerMem, unbooked);
        }
    }

    /// <summary>The cost a record was admitted (or is waiting) with.</summary>
    internal static AdmissionCost CostOf(RunRecord r) => new(r.AdmittedCores ?? 0, r.AdmittedMemMb ?? 0, r.AdmittedSlots ?? 0, Capacity.RunsOnPeer(r));

    /// <summary>
    /// What an admitted run is charged for admission: the larger of its booking and what its tree uses now,
    /// cores and memory each. A run over its booking takes the room it really holds, and the overage is
    /// counted against it rather than as unattributed load, which the user's reserve absorbed first: on
    /// build3 (2026-12-06) one run booked 8G and held 12.9G, and 17 runs queued behind the room it hid.
    /// A run with no sample yet is charged its booking. Slots are never measured. A run, or a hold's work, that has used no CPU for two
    /// hours is charged what it uses now, not its cores booked (<see cref="HoldUsage.IdleSince"/>); its memory and slots stay.
    /// </summary>
    internal static AdmissionCost ChargeOf(RunRecord r) => new(
        r.AdmittedCores > 0 && HoldUsage.IdleSince(r, Clock.UtcNow) is not null ? r.CurrentCores ?? 0 : Math.Max(r.AdmittedCores ?? 0, r.CurrentCores ?? 0),
        Math.Max(r.AdmittedMemMb ?? 0, r.CurrentMemMb ?? 0),
        r.AdmittedSlots ?? 0,
        Capacity.RunsOnPeer(r));

    /// <summary>
    /// What <paramref name="r"/> is charged when <paramref name="waiter"/> is judged. An idle run's cores go only to work that ends: a hold or a
    /// service is judged beside the run's booking. Otherwise, once the run works again, the queue would be over its budget with nothing in it
    /// that a waiter could wait for, and it admits nobody until a hold's owner ends (<see cref="Admits"/>, the over-budget rule).
    /// A run that yields takes no cores from one that does not (<see cref="Yielding.To"/>).
    /// </summary>
    internal static AdmissionCost ChargeFor(RunRecord? waiter, RunRecord r)
    {
        var charge = ChargeOf(r);
        if (waiter is not null && Yielding.To(waiter, r)) return charge with { Cores = 0 };
        return waiter is not null && Undrainable(waiter) && !r.Hold ? charge with { Cores = Math.Max(charge.Cores, r.AdmittedCores ?? 0) } : charge;
    }

    /// <summary>How far an admitted run is over its booking now; null when it is within it.</summary>
    internal static AdmissionCost? OverBooking(RunRecord r)
    {
        var charge = ChargeOf(r);
        var cores = Math.Max(0, charge.Cores - (r.AdmittedCores ?? 0));   // an idle run is charged less than it booked: not over it
        var mem = charge.MemMb - (r.AdmittedMemMb ?? 0);
        return cores >= 0.5 || mem >= 256 ? new AdmissionCost(Math.Round(cores, 1), mem) : null;
    }

    /// <summary>
    /// One of the bucket's <paramref name="maxParallel"/> slots, or null when the run ended while
    /// queued — its record is then final and says why, and it has no child.
    /// </summary>
    public static async Task<FileStream?> ClaimBucketSlot(
        RunRecord record, int maxParallel, TimeSpan timeout, CancellationToken ct, Func<string?>? callerGone = null, Action? waits = null)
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
                waits?.Invoke();
                Console.Error.WriteLine(
                    $"tman: all {maxParallel} '{group}' slots busy, waiting (queue-timeout {Canon.Duration(timeout)})...");
            });
        if (slot is not null)
            Console.Error.WriteLine($"tman: slot acquired after {Canon.Duration(Stopwatch.GetElapsedTime(since))}");
        return slot;
    }

    /// <summary>For a run that was stopped to give its room back: it waits for its next start however long that takes.</summary>
    internal static readonly TimeSpan NoTimeout = TimeSpan.MaxValue;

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
        WithinBudget(Uncapped(record, queue, aliasCores, aliasMemMb) with { OnPeer = Capacity.RunsOnPeer(record) }, queue);

    /// <summary>
    /// <paramref name="cost"/> cut to what <paramref name="queue"/> can ever hold: its configured cores and
    /// memory. A booking above the budget is admitted only alone (the lone-run rule in <see cref="Fits"/>),
    /// so the cut changes no admission. What it changes is everything that reads the booking as room: a
    /// head booked at 16G of a 12G queue showed "short of memory" for as long as anything ran, the scheduler
    /// in front of the queue placed by it, and backfill (<see cref="StartEta"/>) could never find the
    /// head a start. A budget the file does not bound (0) cuts nothing. Slots are a count, never cut.
    /// </summary>
    internal static AdmissionCost WithinBudget(AdmissionCost cost, NamedQueue queue)
    {
        // work on the machine, not in the VM, is cut to what the machine could ever give it: no lone-run rule starts it above that.
        // Booked in WSL it takes no share of the VM, so the queue's budget does not cut it
        if (MachineMemory.Most(cost.OnPeer) is { } most)
        {
            cost = cost with { Cores = Math.Min(cost.Cores, most.Cores), MemMb = Math.Min(cost.MemMb, most.MemMb) };
            if (cost.OnPeer) return cost;
        }
        return cost with
        {
            Cores = queue.Cores > 0 ? Math.Min(cost.Cores, queue.Cores) : cost.Cores,
            MemMb = queue.MemMb > 0 ? Math.Min(cost.MemMb, queue.MemMb) : cost.MemMb,
        };
    }

    static AdmissionCost Uncapped(RunRecord record, NamedQueue queue, double? aliasCores, long? aliasMemMb)
    {
        // the work's own history first (History.Predict): the declared cost is a floor under it
        var predicted = History.Predict(record.Labels, record.Group, record);
        record.Prediction = predicted ?? record.Prediction;
        // its caller learned its size (size.learned=1): the booking as given, never raised by history. A prediction with no cores
        // used to fall through to the group's history below, which could book it above what its caller said
        if (History.SizeLearned(record))
            return new AdmissionCost(aliasCores is > 0 ? aliasCores.Value : queue.DefaultCores, aliasMemMb is > 0 ? aliasMemMb.Value : queue.DefaultMemMb);
        if (predicted is { Cores: > 0 })
        {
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
        // two runs of the work book its memory, and no cores (History.FromFew)
        var memMb = Math.Max(Math.Max(Percentile(history.Select(r => (double)r.PeakMemMb).Where(v => v > 0).ToList()), predicted?.MemMb ?? 0), aliasMemMb ?? 0);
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
        var booked = Booked.Of(admitted);
        // the slot budget is a count, checked first and on its own: a booking that costs no cores
        // still takes its slot, so the lone-run rule below must not wave it through
        if (!SlotsFit(cost, booked.Slots, queue)) return false;
        // a lone run is admitted even when it alone exceeds the budget, or a suite larger than the
        // declared budget could never start; the budget is a bound on what runs *beside* it. Lone means
        // on the machine: while the other surface has work booked the run must fit (Capacity.PeerBusy).
        // Never past the machine's memory: a lone run there is not alone, the user's programs are beside it (HostAccount)
        // Work there that never ends is no reason to wait, but what it holds of the memory is gone (NamedQueue.PeerStays)
        if (booked.Cores == 0 && booked.MemMb == 0 && !queue.PeerBusy) return MemFitsBesideStaying(cost, booked, queue);
        return CoresFit(cost, booked, queue) && MemFits(cost, booked, queue);
    }

    /// <summary>
    /// Whether <paramref name="cost"/>'s cores fit beside <paramref name="booked"/>. The machine's cores are one sum over both surfaces,
    /// whatever each surface could see alone: the VM's processors bound only what runs in the VM.
    /// </summary>
    internal static bool CoresFit(AdmissionCost cost, Booked booked, NamedQueue queue) => queue.Machine is not { } machine
        ? booked.Cores + cost.Cores <= queue.Cores
        : booked.Cores + cost.Cores <= machine.Cores && (cost.OnPeer || booked.Cores - booked.PeerCores + cost.Cores <= queue.Cores);

    /// <summary>How far past the core limit the starvation rule may start a run before backfill-until: a quarter of it (A9).</summary>
    const double StarvingShare = 1.25;

    /// <summary>False only in the replay (tests/Tman.Replay), to compare with the rule before A9.</summary>
    internal static bool LimitsStarvation = true;

    /// <summary>
    /// Whether <paramref name="cost"/> leaves the booked cores at most a quarter past the limit. A run that alone books more than that is
    /// measured against its own booking: it starts once nothing else is booked.
    /// </summary>
    internal static bool WithinAQuarter(AdmissionCost cost, Booked booked, NamedQueue queue) => CoresFit(cost, booked, queue with
    {
        Cores = Math.Max(StarvingShare * queue.Cores, cost.Cores) + 1e-9,
        Machine = queue.Machine is { } m ? m with { Cores = Math.Max(StarvingShare * m.Cores, cost.Cores) + 1e-9 } : null,
    });

    /// <summary>
    /// Why the starvation rule does not start <paramref name="w"/> past the core limit beside <paramref name="charges"/> yet; null when it
    /// may. Not while the machine is slowed, and never more than a quarter past the limit, until the run has waited past backfill-until:
    /// from then on it starts as the rule always did, so neither holds it for ever (docs/design/scheduling.md, A9).
    /// </summary>
    internal static string? StarvesPastTheCores(RunRecord w, IEnumerable<AdmissionCost> charges, NamedQueue queue, DateTime now)
    {
        var (cost, booked) = (CostOf(w), Booked.Of(charges));
        if (!LimitsStarvation || CoresFit(cost, booked, queue) || PastBackfill(w, queue, now)) return null;
        var until = $"it starts once it has waited {Canon.Duration(BackfillUntil(queue))}";
        if (queue.Slowed) return $"the pressure gate calls this machine slowed, so nothing starts past its cores; {until}";
        return WithinAQuarter(cost, booked, queue) ? null : $"it would take the booked cores more than a quarter past the limit; {until}";
    }

    /// <summary>
    /// Whether <paramref name="cost"/>'s memory fits beside <paramref name="booked"/>: in the queue's budget, or where the machine keeps
    /// its own account (<see cref="HostAccount"/>), work in the VM in the VM's and work on the other surface in the machine's.
    /// </summary>
    internal static bool MemFits(AdmissionCost cost, Booked booked, NamedQueue queue) => queue.Machine is null
        ? booked.MemMb + cost.MemMb <= queue.MemMb
        : (cost.OnPeer || booked.MemMb - booked.PeerMemMb + cost.MemMb <= queue.MemMb) && MachineMemFits(cost, booked, queue);

    /// <summary>
    /// The memory a start past the budget still has to fit: the machine's, and what work of the other surface that never ends leaves
    /// (<see cref="NamedQueue.PeerStays"/>). Not the queue's own budget, which such a start passes as it does with that surface idle.
    /// </summary>
    static bool MemFitsBesideStaying(AdmissionCost cost, Booked booked, NamedQueue queue) =>
        MachineMemFits(cost, booked, queue) && StayingLeaves(cost, booked, queue);

    /// <summary>The second half of <see cref="MemFitsBesideStaying"/>: true where no such work is booked.</summary>
    static bool StayingLeaves(AdmissionCost cost, Booked booked, NamedQueue queue) => queue.PeerStays is not { } left
        || (queue.Machine is null ? booked.MemMb + cost.MemMb <= left.NowMb : cost.OnPeer || booked.MemMb - booked.PeerMemMb + cost.MemMb <= left.NowMb);

    /// <summary>
    /// Whether the machine's physical memory holds <paramref name="cost"/> beside <paramref name="booked"/> (docs/design/scheduling.md §7,
    /// A7). No other rule passes it: not the lone-run rule, starvation, an exclusive run, the measured room or a start-now, because memory
    /// a machine does not have is not a wait but a machine that swaps under the user. True where the machine keeps no account.
    /// </summary>
    internal static bool MachineMemFits(AdmissionCost cost, Booked booked, NamedQueue queue)
    {
        if (queue.Machine is not { } machine || cost.MemMb <= 0) return true;
        // the machine's memory is not known: work that lives in it waits. Work in the VM is still bounded by the VM
        if (machine.Unreadable is not null) return !cost.OnPeer && !machine.OwnWorkIsThere;
        if (machine.CountsAll) return booked.MemMb - booked.UnbookedMemMb + cost.MemMb <= machine.MemMb;
        return !cost.OnPeer || booked.PeerMemMb + cost.MemMb <= machine.MemMb;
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
    public static AdmissionCost? UnattributedLoad(IEnumerable<RunRecord> admitted) => UnattributedLoad(admitted, MeasureHost());

    internal static AdmissionCost? UnattributedLoad(IEnumerable<RunRecord> admitted, Host.Usage? reading)
    {
        if (reading is not { } host) return null;
        var cores = host.Cores;
        var memMb = host.MemMb;
        foreach (var r in admitted)
        {
            // work booked here that runs on the peer host is not in this host's figures (Capacity.RunsOnPeer)
            if (Capacity.RunsOnPeer(r)) continue;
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
        Capacity.BeyondReserve(ExceptPeerWorkHere(UnattributedLoad(admitted), surface), surface);

    /// <summary>As <see cref="OutsideLoad(List{RunRecord}, Capacity.Surface)"/>, from a host reading the caller already took.</summary>
    internal static AdmissionCost? OutsideLoad(List<RunRecord> admitted, Capacity.Surface surface, Host.Usage? host) =>
        Capacity.BeyondReserve(ExceptPeerWorkHere(UnattributedLoad(admitted, host), surface), surface);

    /// <summary>
    /// The part of the host's unattributed load the user's reserve covers: the user's own work, which the queue's budget already left
    /// out (<see cref="Capacity.Effective"/>), so measured admission must not charge it again. Null where the host cannot be measured.
    /// </summary>
    internal static AdmissionCost? ReserveLoad(List<RunRecord> admitted, Capacity.Surface surface, Host.Usage? host) =>
        ReserveLoad(ExceptPeerWorkHere(UnattributedLoad(admitted, host), surface), surface);

    internal static AdmissionCost? ReserveLoad(AdmissionCost? unattributed, Capacity.Surface surface, long? hostMb = null) =>
        unattributed is { } u && Capacity.BeyondReserve(u, surface, hostMb) is { } beyond
            ? new AdmissionCost(Math.Max(0, u.Cores - beyond.Cores), Math.Max(0, u.MemMb - beyond.MemMb))
            : null;

    /// <summary>
    /// Unattributed load less the work the peer booked to run here (<see cref="Capacity.PeerReading.Here"/>):
    /// the surface's budget already has that booking off, so its load must not be charged a second time.
    /// </summary>
    internal static AdmissionCost? ExceptPeerWorkHere(AdmissionCost? unattributed, Capacity.Surface surface) =>
        unattributed is { } u && surface.Peer is { Reachable: true, Here: { } h } && (h.Cores > 0 || h.MemMb > 0)
            ? new AdmissionCost(Math.Max(0, u.Cores - h.Cores), Math.Max(0, u.MemMb - h.MemMb))
            : unattributed;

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
        // the whole cost, not the part below: what never ends on the other surface holds its memory whatever the run is judged as
        if (!StayingLeaves(cost, new Booked(cores, memMb, 0, 0, 0, memMb), queue)) return false;
        if (queue.Machine is { } machine)
        {
            // the load is this surface's: it takes the VM's memory and the machine's cores
            var load = new Booked(cores, memMb, 0, 0, 0, memMb);
            var limit = cost.OnPeer ? machine.Cores : Math.Min(queue.Cores, machine.Cores);
            var asked = queue.PeerBusy ? cost : cost with { Cores = Math.Min(cost.Cores, limit), MemMb = cost.OnPeer ? cost.MemMb : Math.Min(cost.MemMb, queue.MemMb) };
            return CoresFit(asked, load, queue) && MemFits(asked, load, queue);
        }
        // judged as the whole budget only when the machine is idle on both sides (Fits)
        if (queue.PeerBusy) return cores + cost.Cores <= queue.Cores && memMb + cost.MemMb <= queue.MemMb;
        return cores + Math.Min(cost.Cores, queue.Cores) <= queue.Cores
            && memMb + Math.Min(cost.MemMb, queue.MemMb) <= queue.MemMb;
    }

    /// <summary>The live records holding an admission in <paramref name="queue"/>.</summary>
    public static List<RunRecord> AdmittedRuns(string queue, IEnumerable<RunRecord> all)
    {
        var records = all as IReadOnlyCollection<RunRecord> ?? all.ToList();
        var admitted = records.Where(r => r.Queue == queue && r.AdmittedUtc is not null && !r.IsFinished).ToList();
        // a run of another queue that also books a slot here is admitted here too, for its slots alone: shown as a record of this queue
        // that costs no cores or memory, so every rule that counts what is admitted counts it, and no rule has to know it is a copy
        foreach (var r in records)
            if (r.Queue != queue && r.AdmittedUtc is not null && !r.IsFinished && r.AlsoQueues?.FirstOrDefault(a => a.Name == queue) is { } a)
                admitted.Add(ShadowIn(r, a, queue));
        return admitted;
    }

    /// <summary>
    /// <paramref name="r"/> as it counts in <paramref name="queue"/>, a queue it books besides its own: the same run, its slots there and
    /// nothing else (never saved: it is a reading of the record, not a record).
    /// </summary>
    internal static RunRecord ShadowIn(RunRecord r, AlsoQueue booked, string queue)
    {
        var copy = System.Text.Json.JsonSerializer.Deserialize(
            System.Text.Json.JsonSerializer.Serialize(r, RunRecordJsonContext.Default.RunRecord), RunRecordJsonContext.Default.RunRecord)!;
        copy.Queue = queue;
        copy.AlsoQueues = null;
        copy.AdmittedCores = 0;
        copy.AdmittedMemMb = 0;
        copy.AdmittedSlots = booked.Slots;
        copy.CurrentCores = null;
        copy.CurrentMemMb = null;
        copy.PeakMemMb = 0;
        copy.PeakCores = 0;
        copy.Exclusive = false;
        copy.Reserve = false;
        // asked of the run itself: the copy books no cores, so nothing would sample it, and it would pass for work that may end soon
        copy.IdleJudged = (HoldUsage.IdleSince(r, Clock.UtcNow), true);
        return copy;
    }

    /// <summary>
    /// The also-queue of <paramref name="run"/> that would not admit it now, or null when every one would (or it books none). Judged by the queue's
    /// own rule (<see cref="Admits"/>), not by a copy of it: slots, an exclusive run that holds it, a run that reserves it, and the line of
    /// its own waiters. A queue the machine no longer declares admits nothing.
    /// </summary>
    public static string? AlsoBlocker(RunRecord run, IEnumerable<RunRecord> all)
    {
        if (run.AlsoQueues is not { Count: > 0 } also) return null;
        var records = all as List<RunRecord> ?? all.ToList();
        var queues = Config.MachineQueues();
        foreach (var a in also)
        {
            var queue = queues.FirstOrDefault(q => q.Name == a.Name);
            if (queue is null) return a.Name;
            // the run as a waiter of that queue: the same place in line, the slots it would take and no cores or memory
            var here = new RunRecord
            {
                Id = run.Id, Command = "", Args = [], State = RunState.Queued, Queue = a.Name, QueuedUtc = run.QueuedUtc, Labels = run.Labels,
                AdmittedSlots = a.Slots, Hold = run.Hold, Service = run.Service, HeldRunning = run.HeldRunning, WithinRun = run.WithinRun,
                TurnBackSeconds = run.TurnBackSeconds,
            };
            var admittedHere = AdmittedRuns(a.Name, records).Where(r => r.Id != run.Id).ToList();
            if (!Admits(here, queue, new AdmissionCost(0, 0, a.Slots), false, records, admittedHere, null)) return a.Name;
        }
        return null;
    }

    /// <summary>
    /// The queued runs that wait for another queue's slot though their own queue may have room: not at the head of their line, so
    /// they hold back no one behind them (a run that waits only for a slot owns no cores or memory and reserves none).
    /// </summary>
    public static HashSet<string> BlockedByAlsoQueue(IEnumerable<RunRecord> all)
    {
        var records = all as IReadOnlyCollection<RunRecord> ?? all.ToList();
        return records.Where(r => r is { State: RunState.Queued, AdmittedUtc: null, AlsoQueues.Count: > 0 } && AlsoBlocker(r, records) is not null)
                      .Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>The labels that name one execution of one step of one task, as a supervisor files its hold and its
    /// children: all three, each non-empty, name the same work.</summary>
    static readonly string[] WorkLabels = ["task", "step", "run"];

    /// <summary>
    /// The live admitted hold in <paramref name="queue"/> that this work's own booking is, or null: a hold whose
    /// <c>task</c>, <c>step</c> and <c>run</c> labels all equal <paramref name="labels"/>'s, each non-empty. A supervisor
    /// that books a step with a hold and then runs the step's command, which starts its own `tman run` without the
    /// hold's run id (so that it queues, for instance, behind a lock the hold cannot wait on), would otherwise book the
    /// same work twice, the second behind memory its own hold took. A hold that has ended, or is only queued, is not
    /// that booking: the run books for itself.
    /// </summary>
    public static RunRecord? HoldOfSameWork(string queue, IReadOnlyDictionary<string, string>? labels, IEnumerable<RunRecord> all)
    {
        if (labels is null || WorkLabels.Any(k => !labels.TryGetValue(k, out var v) || v.Length == 0)) return null;
        return AdmittedRuns(queue, all).FirstOrDefault(h => h.Hold && h.Labels is { } held
            && WorkLabels.All(k => held.TryGetValue(k, out var v) && v == labels[k]));
    }

    /// <summary>True when <paramref name="queue"/> has a live admitted exclusive run holding it.</summary>
    public static bool ExclusiveHeld(string queue, IEnumerable<RunRecord> all) =>
        AdmittedRuns(queue, all).Any(r => r.Exclusive && Look.Alive(r));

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
    /// Every pass judges against the machine config as it is, not as it was when the run joined
    /// (<see cref="LiveQueue"/> says what follows the file and what does not — the queue-timeout does
    /// not), and an edit of the file wakes the waiter as a release does.
    /// <para>
    /// The run does not decide its own admission: <see cref="Arbiter"/> does, for the whole line at
    /// once, and writes it into this record. The run makes the first pass itself as it joins; after
    /// that it reads only its own record on each wake, so a run that waits an hour costs the host a
    /// parked process, not a store read per event.
    /// </para>
    /// </summary>
    /// <param name="waiting">
    /// Told, after every wake that did not admit the run, where it stands and the budget the last pass
    /// judged by (the queue's, cut to what the surface may book).
    /// </param>
    /// <param name="again">
    /// The run was stopped to give its room back (<see cref="StopOrder"/>): it takes its old place in line, and no queue-timeout ends it,
    /// or it would lose its place for having made room.
    /// </param>
    /// <param name="lineSince">`--line-since`: when it began to wait, on another machine (<see cref="PlaceSince"/>); null when that is now, or when an earlier try gave up here (<see cref="KeptPlace"/>).</param>
    public static async Task<bool> ClaimAdmission(
        RunRecord record, NamedQueue queue, AdmissionCost cost, bool exclusive,
        double? aliasCores, long? aliasMemMb, CancellationToken ct, Action<int?, NamedQueue>? waiting = null,
        bool reserve = false, Func<string?>? callerGone = null, IReadOnlyList<AlsoQueue>? alsoQueues = null, bool again = false,
        DateTime? lineSince = null)
    {
        // read before the record is saved: a config that changed between the caller's read and here
        // is one the caller judged by, and the follower picks up only what changes after it. The
        // waiter follows the file only to say what changed and to keep its own queue-timeout: the
        // arbiter (see Arbiter) judges every pass by the file as it is
        var live = new LiveQueue(queue);
        // the caller of a run that was stopped read the queue before its first start, hours ago perhaps. A follower takes what it is given for
        // the file as it is, so it would pass the whole line by the old budget until the next edit
        if (again && LiveQueue.ForArbiter(queue.Name) is { } fresh)
        {
            (live, queue) = (fresh, fresh.Queue);
            cost = WithinBudget(cost, queue);
        }
        record.Queue = queue.Name;
        record.Exclusive = exclusive;
        record.TellsItYields = true;    // Runner.Supervise, in this process
        if (!again || record.QueuedUtc is null)
        {
            lineSince ??= KeptPlace.Take(record, Clock.UtcNow);
            record.QueuedUtc = Clock.UtcNow;
            // before the place it brings along, which is behind a promised start in the line's own order
            record.TurnBackSeconds = PlaceInLine(record) is { Ticks: not 0 } back ? back.TotalSeconds : null;
            if (lineSince is { } waitsSince)
            {
                var line = Store.LoadLive();
                Yielding.Mark([.. line, record], Measured.Settings().Mode, null);
                record.QueuedUtc = PlaceSince(record, waitsSince, queue, line, MachineGate.KeptLines(live.Physical, record.QueuedUtc.Value), record.QueuedUtc.Value);
            }
        }
        record.AdmittedCores = cost.Cores;
        record.AdmittedMemMb = cost.MemMb;
        record.AdmittedSlots = cost.Slots > 0 ? cost.Slots : null;
        record.Arbitrated = true;
        record.Waiting = null;
        record.WaitReason = null;
        // the queue's limit, not the one for a place in the project's bucket; a run back in its old place has none
        record.Caps = record.Caps with { QueueTimeout = again ? null : queue.Timeout };

        record.ReservedBySize = !reserve && alsoQueues is not { Count: > 0 } && ReservesBySize(record, cost, queue);
        record.Reserve = reserve || record.ReservedBySize;
        // Waiting in more than one queue: the other queues are saved with the record, which is saved as a newer schema until it is
        // admitted in all of them, so an older tman never admits it on this queue alone (RunRecord.JointWaitingSchema).
        var also = alsoQueues is { Count: > 0 } ? alsoQueues.Select(a => a.Name).ToList() : null;
        record.AlsoQueues = alsoQueues is { Count: > 0 } ? [.. alsoQueues] : null;
        var gate = QueueKey(queue.Name);
        var said = false;
        var saidOutside = false;
        var saidLapsed = false;
        string? saidReservation = null;
        string? saidGate = null;
        long lastReport = Stopwatch.GetTimestamp();
        long allocatedAtTrim = 0;

        record.State = RunState.Queued;
        record.StartedUtc = record.HeartbeatUtc = Clock.UtcNow;
        Store.Save(record);

        // the watcher is armed once, before the first pass, and kept for the whole wait. A release
        // that lands between a pass and parking is therefore not lost: the event file already carries
        // it, and the wait returns at once rather than sleeping the backstop. It watches the machine
        // config too: a raised budget is room as surely as a release is, and nothing else would tell
        // a waiter so before the backstop
        using var wake = Store.WatchQueue(gate, Config.MachineConfigPath, also?.Select(QueueKey));
        var since = Stopwatch.GetTimestamp();
        var joined = false;
        while (true)
        {
            if (Store.ReadKillRequest(record.Id) is { } requested)
            { LeaveQueue(record, requested, killRequested: true); return false; }
            if (ct.IsCancellationRequested)
            { LeaveQueue(record, Interrupt.Reason(CancelledReason)); return false; }
            // a place held for a caller that is gone is held for nobody (see Caller): checked on every
            // wake, so at the latest one backstop after the caller went, and always before an admission
            if (callerGone?.Invoke() is { } gone)
            { LeaveQueue(record, $"{CancelledReason}: {gone}"); return false; }
            // the file is re-read on every wake, so an edit made while the run waited is said by the
            // wake that follows it; a bad edit is said once and waited through
            if (live.Refresh() is { } note) Console.Error.WriteLine(note);
            queue = live.Queue;
            // what the machine could never give is not waited for: asked on every wake, since the VM's size or an edit of the file may say
            // so only later. A run is booked at the most there is, as one that joins now is (WithinBudget); nothing cuts what a hold asks
            if (!record.HeldRunning && record.AdmittedMemMb > 0 && MachineMemory.Ceiling(cost.OnPeer) is { } most && record.AdmittedMemMb > most.MemMb)
            {
                if (record.Hold)
                    return LeaveQueue(record, TooLarge(cost.MemMb, most.MemMb), tooLargeAfter: Stopwatch.GetElapsedTime(since));
                Arbiter.SaveOwn(record, own => { if (own.AdmittedUtc is null) own.AdmittedMemMb = most.MemMb; }, mustLand: false);
                cost = cost with { MemMb = most.MemMb };
            }

            // the joining run passes for the line itself, in this process: it has read the store for
            // its cost already, and a run that fits at once starts without another process. From then
            // on it only waits, and a pass it needs is run by whichever waiter the wake elects
            if (!joined) joined = Arbiter.Pass(queue.Name, live, JoinGateWait, also) != Arbiter.Outcome.GateBusy;
            else await Arbiter.Request(queue.Name, ct, also: also);
            Arbiter.Adopt(record);
            if (record.AdmittedUtc is not null)
            {
                // a fixed form a supervisor can parse to learn the run left the line, said only by a
                // run that said it queued: the child's own first output may be minutes later
                if (said)
                    Console.Error.WriteLine($"tman: admitted to '{queue.Name}' after {Canon.Duration(Stopwatch.GetElapsedTime(since))}");
                if (record.Waiting?.Admitted is { } startingBeside) Console.Error.WriteLine(startingBeside);
                return true;
            }

            var elapsed = Stopwatch.GetElapsedTime(since);
            var timeout = again ? NoTimeout : queue.Timeout;
            if (elapsed >= timeout && joined)
            {
                // a last pass before giving up, whether or not one is owed: what admits a run at the end
                // of its wait is often time alone (the starvation bound passing), which no event announces
                await Arbiter.Request(queue.Name, ct, force: true, also: also);
                Arbiter.Adopt(record);
                if (record.AdmittedUtc is not null) continue;
            }
            if (elapsed >= timeout)
            {
                // a pass may have admitted it as the timeout ran out; LeaveQueue says so rather than
                // ending a run the queue has just booked
                if (LeaveQueue(record, $"queue timeout waiting for queue '{queue.Name}'", timedOutAfter: elapsed)) return true;
                KeptPlace.Keep(record, Clock.UtcNow);
                return false;
            }
            var remaining = timeout - elapsed;
            if (!joined)
            {
                // the gate stayed held across this run's own first pass. It must retry, paced, rather
                // than park the backstop: its record is saved but no event announces it, so nothing
                // else would pass for it before then
                try { await Task.Delay(remaining < GateRetryPace ? remaining : GateRetryPace, ct); }
                catch (OperationCanceledException) { }
                continue;
            }

            var judged = record.Waiting?.Judged(queue) ?? queue;
            // a caller that reports the line (`tman hold --wait --json`) is told where the run stands
            // after every wake that did not admit it; it decides what is worth saying
            waiting?.Invoke(record.Waiting?.Position, judged);

            if (!said)
            {
                var slotNeed = cost.Slots > 0 ? $", {cost.Slots} slot(s)" : "";
                Console.Error.WriteLine(
                    $"tman: queued for '{queue.Name}' (needs {cost.Cores:0.#} cores, {Canon.Mem(cost.MemMb)}{slotNeed}; " +
                    $"budget {DescribeBudget(queue)}, {(again ? "in its old place" : $"queue-timeout {Canon.Duration(queue.Timeout)}")})");
                if (record.Prediction is { } p)
                    Console.Error.WriteLine($"tman: predicted from history: {p.Why}");
                // said at once, not after WaitReason.SaidAfter: whoever booked it can book less or go elsewhere
                if (WaitReason.MoreThanThereAre(cost, judged) is { } more)
                    Console.Error.WriteLine($"tman: needs {cost.Cores:0.#} cores; {more}");
                said = true;
                lastReport = Stopwatch.GetTimestamp();
            }
            // a reservation is said when it changes hands, and when this run's own lapses: a waiter that
            // stopped moving because the queue drains for another run must say whose, and for how long.
            // The words are the last pass's, written for this waiter (Arbiter.WaitNote)
            var holder = record.Waiting?.ReservationHolder;
            var key = holder is null ? null : holder == record.Id ? "self" : holder;
            if (key != saidReservation && record.Waiting?.Reservation is { } reservation)
                Console.Error.WriteLine("tman: " + reservation);
            saidReservation = key;
            if (record.Reserve && !saidLapsed && record.ReservedUtc is { } reservedAt && Clock.UtcNow - reservedAt >= MaxReservationWait)
            {
                Console.Error.WriteLine(
                    $"tman: reservation in '{queue.Name}' lapsed after {Canon.Duration(MaxReservationWait)} without starting; " +
                    "waiting in normal order: past backfill-until it drains as any waiter of its age does");
                saidLapsed = true;
            }
            // said when it starts and when it ends: an idle queue that admits nobody looks broken
            if (record.Waiting?.Gate != saidGate)
            {
                saidGate = record.Waiting?.Gate;
                Console.Error.WriteLine("tman: " + (saidGate ?? $"'{queue.Name}' admits as usual again"));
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
                var why = elapsed >= WaitReason.SaidAfter ? WaitReason.Now(record, queue) : null;
                Console.Error.WriteLine(
                    $"tman: still queued for '{queue.Name}': position {record.Waiting?.Position}, waited {Canon.Duration(elapsed)}" +
                    (record.Waiting?.Reservation is { } r ? $"; {r}" : "") +
                    (record.WaitingForOutside is { } still ? $"; {DescribeOutside(still)}" : "") +
                    (why is null ? "" : $"; {why}"));
                lastReport = Stopwatch.GetTimestamp();
                // the heartbeat rides the report, and a queued heartbeat is not an admission event,
                // so it wakes nobody: waiting costs nothing while the line does not move
                Arbiter.SaveOwn(record, own =>
                {
                    own.HeartbeatUtc = Clock.UtcNow;
                    if (own.AdmittedUtc is null) own.WaitReason = why;
                }, mustLand: false);
            }

            // the first trim gives back what joining read; later ones what the waits allocate
            Arbiter.Trim(ref allocatedAtTrim, force: allocatedAtTrim == 0);
            // never park past the remaining queue-timeout: a queue-timeout shorter than the backstop
            // would otherwise be honoured up to ten seconds late, and a timeout does not touch the
            // event file, so nothing else would wake the waiter to notice it. The park is taken from
            // the `elapsed` checked above, not a fresh clock read: the report can take a moment, and
            // a negative timeout would throw and abort the run.
            await wake.Wait(remaining < IdleBackstop ? remaining : IdleBackstop, ct);
        }
    }

    /// <summary>
    /// Ends a run that leaves its queue's line before it starts, written under the gate after reading
    /// what the arbiter last wrote (<see cref="Arbiter.SaveOwn"/>). True only for a queue-timeout or a too-large refusal that
    /// lost the race to an admission: that run starts, as it would have had its last attempt won.
    /// Every other end — a kill, Ctrl+C, a caller gone — ends the run even when a pass admitted it
    /// meanwhile; the finished record gives the admission back.
    /// </summary>
    static bool LeaveQueue(RunRecord record, string reason, bool killRequested = false, TimeSpan? timedOutAfter = null, TimeSpan? tooLargeAfter = null)
    {
        var admitted = false;
        Arbiter.SaveOwn(record, own =>
        {
            if ((timedOutAfter ?? tooLargeAfter) is not null && own.AdmittedUtc is not null) { admitted = true; return; }
            Console.Error.WriteLine($"tman: {reason}");
            if (killRequested) own.EndOnKillRequest(reason);
            else if (timedOutAfter is { } waited) own.EndOnQueueTimeout(reason, waited);
            else if (tooLargeAfter is { } until) own.EndTooLarge(reason, until);
            else own.EndCancelled(reason);
            own.HeartbeatUtc = Clock.UtcNow;
        }, mustLand: true);
        return admitted;
    }

    /// <summary>What a hold refused for its size is told: what it asks, the most there is and what takes the rest, and what to do.</summary>
    static string TooLarge(long needMb, long mostMb) =>
        $"too large for this machine: needs {Canon.Mem(needMb)}, and it can give at most {Canon.Mem(mostMb)} even when idle " +
        $"({MachineMemory.CeilingLess}); book less, or use a larger machine";

    /// <summary>
    /// How long a joining run waits for the gate for its own first pass before it retries at
    /// <see cref="GateRetryPace"/>. A holder holds it for one reap and one store read.
    /// </summary>
    static readonly TimeSpan JoinGateWait = TimeSpan.FromMilliseconds(500);

    /// <summary>The waiting line's words for outside load holding a run back.</summary>
    internal static string DescribeOutside(AdmissionCost outside) =>
        $"waiting for outside load: {outside.Cores:0.#} cores, {Canon.Mem(outside.MemMb)} not tman's";

    /// <summary>A queue's budget as the waiting lines say it: cores, memory and, when it counts them, slots.</summary>
    internal static string DescribeBudget(NamedQueue queue) =>
        $"{queue.Cores:0.#} cores, {Canon.Mem(queue.MemMb)}" + (queue.Slots is { } slots ? $", {slots} slots" : "");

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
    /// The admission rule: whether <paramref name="candidate"/>, costing <paramref name="cost"/>, is
    /// admitted now beside <paramref name="admitted"/> and the <paramref name="outside"/> load no
    /// admitted run accounts for (null while nothing is admitted, or where it cannot be measured).
    /// It reads and books nothing: <see cref="Arbiter.Pass"/> applies it under the queue's gate and
    /// records the admission, and `tman queue` asks it about a run that has not arrived, so the
    /// verdict a scheduler reads is this rule and not a copy of it.
    /// </summary>
    /// <param name="measured">Whether the room really measured fits a run at a cost: asked of the candidate and of waiters ahead of it, each by the room there is for THAT run.</param>
    internal static bool Admits(
        RunRecord candidate, NamedQueue queue, AdmissionCost cost, bool exclusive,
        List<RunRecord> all, List<RunRecord> admitted, AdmissionCost? outside, Func<RunRecord, AdmissionCost, bool, bool>? measured = null,
        Func<RunRecord, RunRecord?, DateTime?>? measuredStart = null)
    {
        (t_passNote, t_passWhy) = (null, null);
        var now = Clock.UtcNow;
        // one list per kind of waiter: an idle run's cores are free for work that ends only (ChargeFor)
        List<AdmissionCost> ChargesFor(RunRecord w) => admitted.Select(r => ChargeFor(w, r)).ToList();
        var costs = ChargesFor(candidate);
        // a hold of work already running books load that is there whether it is admitted or not
        // (see RunRecord.HeldRunning): it takes no place in line and is never refused room, only a
        // slot. Its booking is still charged in full beside everything admitted after it (ChargeOf),
        // and while it holds the queue over budget nothing else is (OverBudget below)
        if (candidate.Hold && candidate.HeldRunning)
        {
            t_passWhy = "work already running";
            return SlotsFit(cost, costs.Sum(c => c.Slots), queue);
        }
        if (SlotOwedTo(candidate, queue, cost, all, admitted, now) is not null) return false;
        // what the admitted runs book, outside load aside: past the budget only through the lone-run
        // rule, one starvation pass beside undrainable work, or a running hold, and while it is past
        // it no admission adds to it — however long a waiter has waited
        var booked = Booked.Of(costs);
        if (outside is { } load) costs.Add(load with { Unbooked = true });
        // with nothing admitted the budget is shared with outside load alone: a run fits beside it
        // by FitsBesideOutside, which keeps the lone-run rule for a run larger than the budget
        // or, where measured admission is on, it fits the room the machine really has (Measured): a booking is what a run might
        // use, and the order, reservation and backfill rules below hold for a run that fits by either. A start that takes the booked cores
        // past the limit is judged by the cores that last, not by the ones free this moment (A9)
        bool FitsNow(RunRecord w, AdmissionCost c)
        {
            var (beside, bookings) = (costs, booked);
            if (Undrainable(w) != Undrainable(candidate) || Yielding.Is(w) != Yielding.Is(candidate))
            {
                beside = ChargesFor(w);
                bookings = Booked.Of(beside);
                if (outside is { } l) beside.Add(l with { Unbooked = true });
            }
            return (admitted.Count == 0 && outside is { } o ? FitsBesideOutside(c, o, queue) : Fits(c, beside, queue))
                || (SlotsFit(c, costs.Sum(x => x.Slots), queue) && MachineMemFits(c, Booked.Of(costs), queue) && measured?.Invoke(w, c, !CoresFit(c, bookings, queue)) == true);
        }

        // holds end with their owners' work, which runs as finite tman runs queued behind whoever
        // waits, services never end, and outside load ends on its own clock: waiting for any of
        // them to make room would hold a run that reserves the queue, and everyone behind it, forever
        var onlyUndrainable = admitted.All(Undrainable);
        var starving = Starving(candidate);
        // the starvation rule (applied to the candidate at the end): a run past the bound starts beside undrainable work whatever it
        // books, once no finite run is admitted and the peer surface is idle; never a hold beside other bookings, and never into a
        // queue already over its budget. One copy, because whether a hold keeps its place behind a waiter is judged by what this rule
        // (or the exclusive rule, the same past the budget) needs of the queue (StartsBesideHolds below)
        bool StarvesPastHolds(RunRecord w) => Starving(w) && (!w.Hold || admitted.Count == 0);
        // the one hold that starts past the booked cores beside others: a CI job's, beside work that says of itself that it never ends (S3b)
        bool JobHoldStarts(RunRecord w) => Starving(w) && admitted.Count > 0 && (JobHoldStartsBeside(w, admitted, queue)
                && StarvesPastTheCores(w, ChargesFor(w), queue, now) is null
            || JobHoldStartsPastOutsideLoad(w, admitted, outside, queue, now));
        // an idle run is nothing to wait for either: a server started without --service never ends, and nobody knows which run is one. So a
        // starving run that ends starts beside it too. Not one that stays: it is charged the idle run's booking (ChargeFor). The hub,
        // 2026-12-22: an idle web server's core lent, ten agent sessions booked 1.0 of the 2 cores and a status display 0.05, and four
        // one-core runs would have gone on waiting for the server to end. Its memory and slots are not lent: a run that does not fit beside them waits
        bool NothingEnds(RunRecord w) => onlyUndrainable
            || (!Undrainable(w) && admitted.All(r => Undrainable(r) || IdleRun(r, Clock.UtcNow)) && StartsBesideIdle(w, admitted, queue));
        // While the peer surface is busy, or the bookings are past the budget, the rule does not start it either, and no projection says when it
        // will: it then has no projected start, and nothing passes it on one, as in a queue of holds alone
        bool StarvationStarts(RunRecord w) => StarvesPastHolds(w) && !queue.PeerBusy && NothingEnds(w)
            && MemFitsBesideStaying(CostOf(w), Booked.Of(ChargesFor(w)), queue) && StarvesPastTheCores(w, ChargesFor(w), queue, now) is null;
        bool OverBudget(RunRecord w) => Admission.OverBudget(w, admitted, queue);
        bool PastBudgetAllowed(RunRecord w, AdmissionCost c) => (admitted.Count == 0 || !OverBudget(w)) && SlotsFit(c, costs.Sum(x => x.Slots), queue)
            && MachineMemFits(c, Booked.Of(costs), queue);
        // a waiter the rule starts beside any holds, whatever they book, once the admitted finite runs end (and, for a starving run,
        // the peer is idle): an exclusive run, or a starving finite one. A hold behind it delays it only by what the rule needs of the
        // queue: the bookings within the budget, and its slots. So a hold that leaves the bookings within the budget keeps no place
        // behind it; one admitted past the budget on the measured room, or while the bookings are past it, keeps its place like any
        // later run (beagle-ab 2026-12-21: a 4-core build run waited 52 minutes past the bound while later holds were admitted,
        // some on the measured room past the budget). Whether the peer is busy is not asked: a hold within the budget does not move
        // the run's start, and keeping it waiting for the peer would make a hold the peer's own CI job took here wait on itself
        var candidateKeepsTheBudget = CoresFit(cost, booked, queue) && MemFits(cost, booked, queue);
        // before backfill-until a starving run starts at most a quarter past the core limit (StarvesPastTheCores), so a hold that takes
        // that quarter does delay it, and keeps its place behind it
        bool LeavesTheQuarter(RunRecord w)
        {
            if (w.Exclusive || PastBackfill(w, queue, now)) return true;
            var charges = ChargesFor(w);
            if (!WithinAQuarter(CostOf(w), Booked.Of(charges), queue)) return true;
            charges.Add(cost);
            return WithinAQuarter(CostOf(w), Booked.Of(charges), queue);
        }
        bool StartsBesideHolds(RunRecord w) =>
            (w.Exclusive || (!w.Hold && StarvesPastHolds(w))) && PastBudgetAllowed(w, CostOf(w)) && candidateKeepsTheBudget && LeavesTheQuarter(w);
        // whether anything the projections count on ending can ever let the waiter start: it fits once every projected run has ended
        // (only services and holds no history ends left), or, for a run the starvation or exclusive rule starts, what is left keeps the
        // bookings within the budget and its slots free. Outside load is not counted against a run: that rule starts it beside outside load.
        // It is counted against a hold, which starts only when it fits beside that load too, except on an empty queue with the peer idle,
        // where the starvation rule starts it whatever the load and its size: nothing says when outside load ends. So a hold whose room is
        // kept by work nothing projects to end or by outside load, or that is larger than the budget while the peer is busy, cannot start
        // now. A waiter nothing can start keeps no place against a later hold: the hold would wait for the waiter's queue timeout, with
        // room for it (design §8, INV-D3). Judged on every pass: once the load drops, the waiting hold has its place again
        bool StartReachable(RunRecord w) => Admission.StartReachable(w, queue, admitted, outside, before: candidate);
        var holder = ReservationHolder(queue.Name, all, now) is { } reserver && !Yielding.LetsPass(reserver, candidate) ? reserver : null;
        // a waiter that drains the queue: the reservation's holder, from the moment it joins, or a run that has waited past the queue's
        // backfill-until. A reserver whose reservation lapsed is the second kind: it no longer holds the queue, but it drains past
        // backfill-until as any waiter of its age does (docs/design/scheduling.md §3, S1). It used to drain nothing, ever: since a
        // reservation lapses at 30 min and backfill-until is 15, a big run that asked for priority ended below a plain waiter.
        // A hold past backfill-until drains for later HOLDS, which pass it by ending first or fitting beside, as any drainer is
        // passed: finite runs its admitted peers' owners queue behind it must still pass it, or a hold waiting on those peers would wait
        // on itself (design §8). Where the drain limit holds (DrainsForRuns; recorded only by default) a CI job's drains for later runs too, but for work an admitted run waits for, by the same
        // argument. Until 0.28.3 a hold drained nothing, and later holds passed it whenever nothing could say they would not end first:
        // beagle-ab 2026-12-21, a 4-core CI hold waited 45 minutes and was given back unadmitted
        var ownWork = AwaitedByAdmittedWork(candidate, all) || StartedWithin(candidate.OuterId, all);
        bool Drains(RunRecord o) => o.Id == holder?.Id || (PastBackfill(o, queue, now) && (!o.Hold || candidate.Hold || DrainsForRuns(o) && !ownWork));
        if (exclusive)
        {
            t_passWhy = "an exclusive run, whose turn is once no finite run is admitted";
            // an exclusive run starts once no finite run is admitted, whatever holds and outside
            // load remain, and no finite run starts while it holds the queue. Past the starvation
            // bound it stops waiting for finite runs too: a run admitted as finite may never end
            // (a dev server), and the exclusive run reserves the queue for everyone behind it.
            // Another exclusive run is finite and holds the queue on purpose, so it is waited for
            // starving or not: one exclusive run at a time
            if (ExclusiveHeld(queue.Name, all)) return false;
            // nor ahead of an earlier run that holds the queue's reservation: it would hold the queue
            // the reservation drains, and the reserver would wait for it on top of everything else
            // A reservation nobody asked for keeps it only up to the starvation bound: each of several large runs would hold it for its
            // own 30 minutes, one after the other (tests/Statewalk/models/reservers-in-turn.kdl)
            if (holder is not null && holder.Id != candidate.Id && candidate.QueuedUtc is not null && JoinedBefore(holder, candidate)
                && !(holder.ReservedBySize && InLine(candidate, now) >= StarvationBound))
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
            t_passWhy = "work of an admitted run";
            // a hold taken by an admitted run's own work (a CI job's step, a tman run's child: RunRecord.WithinRun) keeps no place in
            // line: that run may be waiting on it, and a waiter ahead may be waiting for that run to end. Room is all it waits for
            if (position is > 1 && !TakenByAdmittedWork(candidate, all))
            {
                // a run keeps its place only ahead of waiters it could delay. An exclusive waiter
                // waits for finite runs to drain, not for room, so judging a newcomer against its
                // cost — which always fits — refused everyone behind it for as long as it waited.
                // A hold delays no waiter that starts beside holds whatever they book (an exclusive or
                // starving one, while the hold leaves the bookings within the budget), nor one nothing can ever start; a finite run
                // passes an exclusive waiter until it starves, and from then on waits, so the host drains for it
                // in a queue that counts slots, a waiter that needs a slot is delayed by any booking
                // that takes one, a hold included, so it keeps its place ahead of slot-costing holds
                // even while it would otherwise start beside them.
                // A hold or a service that nothing can start keeps no place against a finite run either: a run the starvation rule would
                // start would wait behind it for as long as the holds, services and idle runs in its way last.
                // Nor does a finite run the machine's memory could not hold with all our own work ended: what the user's programs hold
                // comes back when they give it back, and nothing says when (MachineReachable). The same for the memory that work of the
                // other surface that never ends holds (StayingReachable), except of an exclusive run, which starts whatever the budget
                var ahead = EarlierWaiters(candidate, all).Where(o => !Yielding.LetsPass(o, candidate)).ToList();
                var earlier = ahead
                    .Where(o => candidate.Hold
                        ? (!StartsBesideHolds(o) || CompetesForSlots(o, cost, queue)) && StartReachable(o)
                        : (!o.Exclusive || Drains(o)) && KeepsPlaceAgainstRuns(o, queue, admitted, StartReachable, w => FitsNow(w, CostOf(w))))
                    .ToList();
                t_passWhy = ahead.Count == 0 ? "the runs before it yield"
                    : ahead.Any(o => o.Exclusive || candidate.Hold && StartsBesideHolds(o))
                    ? "it delays none of the runs before it"
                    : "the runs before it cannot start as things stand, so none of them keeps a place";
                // while an exclusive run holds the queue only a hold can start, so a finite waiter
                // keeps no place ahead of one
                if (exclusiveHeld) earlier = earlier.Where(o => o.Hold).ToList();
                // nor does a hold take the quarter past the core limit that a starving run ahead of it is about to start in (A9). That run
                // drains nothing before backfill-until, so the rules below would let the hold by. While the peer is busy the starvation rule
                // does not start it, and the hold may be the peer's own, so then nothing is kept
                if (candidate.Hold && !queue.PeerBusy && earlier.Any(o => !o.Exclusive && !o.Hold && StarvesPastHolds(o) && !LeavesTheQuarter(o))) return false;
                if (earlier.Count > 0)
                {
                    t_passWhy = "it fits a gap the first of them does not";
                    var first = earlier.OrderBy(o => LineTime(o)).ThenBy(o => o.Id, StringComparer.Ordinal).First();
                    var firstCost = CostOf(first);
                    if (FitsNow(first, firstCost) || !FitsNow(candidate, cost)) return false;
                    // a run that fits a gap an earlier, larger waiter cannot take may take it only if
                    // its history says it ends before that waiter could start anyway (BackfillEndsFirst).
                    // A waiter that drains the queue — a reservation, a starving run — is passed only so:
                    // or if that waiter is projected to start no later with the newcomer running for ever beside it
                    // (KeepsTheHeadsStart); with no history to say either, nothing passes it. A plain waiter is passed as before
                    // unless both histories say the newcomer would still be running when it could start
                    // A start by the measured room takes what nobody booked, so it leaves a waiting CI job its place from the first minute, as
                    // it would one that drains (§7, A10): the job's hold has a limit after which the job ends without having run
                    // A service stays, so it passes the first waiter only where that one, at fewer cores too, starts no later than is projected
                    // for it, and can still start at all if nothing is: by the starvation rule, once it has waited long enough
                    bool StandsInTheWayOf(RunRecord? w) => w is not null
                        && (StartsOf(candidate, w, admitted, outside, queue, now, measuredStart) is { Alone: not null, Kept: false }
                            || StartReachable(w) && !Admission.StartReachable(w, queue, [.. admitted, candidate], outside, before: candidate));
                    // the runs whose turn it is at a slot this one would take from them (SlotTurn). Holds take no part, and work of an admitted run waits for no turn
                    var losesSlot = ownWork || candidate.Hold || candidate.AlsoQueues is not { Count: > 0 } ? []
                        : LoseASlotTo(candidate, earlier.Where(o => !o.Hold && (Drains(o) || SlotTurn(o, queue, now))).ToList(), all);
                    var drainers = earlier.Where(o => Drains(o) || measured is not null && !ownWork && IsJobHold(o) || losesSlot.Contains(o)).ToList();
                    // whoever drains behind it: the loop below asks only for those
                    if (candidate.Service && !drainers.Contains(first) && (StandsInTheWayOf(first) || StandsInTheWayOf(AtFewestCores(first, queue)))) return false;
                    if (drainers.Count > 0)
                    {
                        PassNote? note = null;
                        foreach (var d in drainers)
                        {
                            // where the cutoff holds (recorded only by default), from it on only a run that fits beside it passes, whatever its history says (S2)
                            var inTime = ownWork || EndsByTheCutoff(candidate, d, queue, now);
                            var endsFirst = inTime && BackfillEndsFirst(candidate, d, admitted, outside, queue, now) is true;
                            // beside it in cores and memory is not beside it when both need the last slot of another queue
                            if (!endsFirst && (losesSlot.Contains(d) || !KeepsTheHeadsStart(candidate, d, admitted, outside, queue, now, measuredStart))) return RefusedFor(d);
                            // it may start sooner at fewer cores than it asked for, and that start is kept as well (AtFewestCores)
                            var fewest = AtFewestCores(d, queue);
                            if (fewest is not null)
                            {
                                endsFirst = inTime && BackfillEndsFirst(candidate, fewest, admitted, outside, queue, now) is true;
                                if (!endsFirst && !KeepsTheHeadsStart(candidate, fewest, admitted, outside, queue, now, measuredStart)) return RefusedFor(d);
                            }
                            // the first drainer in line is the one whose start the projection error lands on (E4)
                            note ??= new PassNote
                            {
                                Drainer = d.Id, Rule = endsFirst ? "ends-first" : "beside",
                                EndUtc = endsFirst && candidate.Prediction is { WallSeconds: > 0 } p ? now + TimeSpan.FromSeconds(p.WallSeconds) : null,
                                DrainerStartUtc = StartEta(CostOf(fewest ?? d), admitted, outside, queue, now, out _, out _, waiter: fewest ?? d),
                            };
                        }
                        t_passNote = note;
                        t_passWhy = note!.Rule == "ends-first" ? "it ends before the first of them can start" : "the first of them starts no later with it running";
                    }
                    // one that yields takes no cores from the first, so it passes it, however long it runs, where it does not take its memory either
                    else if (BackfillEndsFirst(candidate, first, admitted, outside, queue, now, onlyWhenItFits: true) is false
                        && !(Yielding.To(first, candidate) && KeepsTheHeadsStart(candidate, first, admitted, outside, queue, now, measuredStart)))
                        return false;
                }
            }
        }

        // an exclusive run that got here starts whatever the cores and memory budget, and a starving
        // one once no finite run is admitted (see above); the lone-run rule in Fits is the same
        // guarantee for an empty queue. The slot budget binds both: it counts holds and services,
        // which neither waits for, and a slot cap that starvation could pass is no cap.
        // Neither stacks. A queue already over budget admits neither until it is back under, and a
        // HOLD is not let past the budget by starvation beside other bookings: holds are what it
        // starts beside, so each one admitted that way left the next starving hold "beside only
        // holds" again, and they piled up. beagle-ab 2026-12-12: the default queue, 6 cores
        // effective, had 22 cores booked, nearly all of it holds admitted at the starvation bound.
        // The other exception does not go past the budget with its bookings: only load nobody booked kept that hold out (JobHoldStartsPastOutsideLoad).
        // The first is a CI job's hold beside work that never ends, in memory that is really free (JobHoldStartsBeside): it ends, so
        // the next starving hold finds more than never-ending work, and there is never a second.
        // A hold still starts past the bound on an otherwise empty queue (outside load alone can
        // last for hours), and a finite or exclusive run still starts beside holds it cannot drain
        // (build1 2026-10-14): that is one admission past the budget, which then holds the rest.
        // Starvation does not pass the other surface's work either: the bound is for a run waiting on this
        // surface's own undrainable bookings, and the peer's end on their own (a CI job, an E2E run). A run
        // larger than what the machine has left waits for both sides to be idle (Capacity.PeerBusy). Work there that never ends
        // is not waited for, and the run then has to fit the memory it leaves (NamedQueue.PeerStays).
        // A starving run is still admitted wherever one that is not would be: on the measured room, over the bookings or not.
        if (exclusive) return PastBudgetAllowed(candidate, cost);
        return FitsNow(candidate, cost) || ((StarvationStarts(candidate) || JobHoldStarts(candidate)) && PastBudgetAllowed(candidate, cost));
    }

    /// <summary>
    /// Claims the queue gate, retrying for up to <paramref name="wait"/> while another process holds it.
    /// The holder's work is a reap and one store read — tens of milliseconds with thousands of records
    /// — so a bounded wait usually outlasts it; a caller that still loses reports
    /// <see cref="Arbiter.Outcome.GateBusy"/> and retries at its own pace rather than parking, because
    /// no event follows a lost gate when nobody was admitted.
    /// </summary>
    internal static FileStream? ClaimGate(string gate, TimeSpan wait)
    {
        var deadline = Stopwatch.GetTimestamp() + (long)(Stopwatch.Frequency * wait.TotalSeconds);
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
    internal static bool Undrainable(RunRecord run) => run.Hold || run.Service;

    /// <summary>
    /// True when <paramref name="run"/> says of itself that it never ends: a service, or the hold dev-setup's container-holds keeps for a
    /// standing container. Any other hold (a CI job's, a lease, an agent's) is somebody's work, which ends.
    /// </summary>
    internal static bool NeverEnds(RunRecord run) => run.Service || run.Hold && IsContainer(run);

    /// <summary>Whether <paramref name="run"/> is labelled as a container's booking (<c>kind=container</c>).</summary>
    internal static bool IsContainer(RunRecord run) => run.Labels is not null && run.Labels.TryGetValue("kind", out var kind) && kind == "container";

    /// <summary>
    /// The virtual machine <paramref name="run"/> books (labels <c>kind=vm</c> and <c>vm=&lt;name&gt;</c>); null for anything else. Its work is not
    /// under its owner: the machine's process belongs to the service that runs it (<see cref="HoldUsage.VmPid"/>).
    /// </summary>
    internal static string? VmOf(RunRecord run) =>
        run is { Hold: true, Labels: { } l } && l.TryGetValue("kind", out var kind) && kind == "vm" && l.TryGetValue("vm", out var name) && name.Length > 0 ? name : null;

    /// <summary>
    /// A CI job's hold: it books the job a runner is about to start, and ends as the job does. Not a hold of work already running, and not an
    /// agent's or a container's.
    /// </summary>
    internal static bool IsJobHold(RunRecord run) => run is { Hold: true, HeldRunning: false, Labels: { } labels }
        && labels.TryGetValue("kind", out var kind) && kind == "ci" && labels.ContainsKey("job");

    /// <summary>
    /// Whether a CI job's hold that starves may start past the booked cores with nothing but <paramref name="beside"/> admitted
    /// (docs/design/scheduling.md §3, S3b): everything there says of itself that it never ends, the other surface has nothing running, and
    /// neither the slots nor any memory is overbooked. The memory must fit the budget beside the bookings and what is really free on the
    /// machine the job runs on; where nothing reads that, it does not start. The started hold ends, so a second starving hold finds more
    /// than never-ending work: one at a time. Model: tests/Statewalk/models/starved-ci-hold.kdl.
    /// </summary>
    internal static bool JobHoldStartsBeside(RunRecord hold, IReadOnlyCollection<RunRecord> beside, NamedQueue queue)
    {
        if (!JobHoldsStarve || !IsJobHold(hold) || queue.PeerBusy || !beside.All(NeverEnds) || OverBudget(hold, beside, queue)) return false;
        var (need, booked) = (CostOf(hold), Booked.Of(beside.Select(r => ChargeFor(hold, r))));
        return MemFits(need, booked, queue) && MemFitsBesideStaying(need, booked, queue) && SlotsFit(need, booked.Slots, queue)
            && queue.HoldsInFreeMemory?.Invoke(hold) is true;
    }

    /// <summary>
    /// The other start a CI job's starved hold gets beside bookings (docs/design/scheduling.md §3, S3c): its own booking fits the budget beside
    /// them, and only load nobody booked keeps it out. A starving run is started beside such load, so the hold used to wait for it to
    /// ease while runs queued after it started past the budget. Nothing piles up: the bookings stay within the budget. Asked only once nothing
    /// admitted ends but holds, as for a run, and memory is not taken past what is there: it fits beside that load too, and a fresh reading shows it free.
    /// </summary>
    internal static bool JobHoldStartsPastOutsideLoad(
        RunRecord hold, IReadOnlyCollection<RunRecord> beside, AdmissionCost? outside, NamedQueue queue, DateTime now)
    {
        if (!JobHoldsPassOutsideLoad || outside is not { } load || !IsJobHold(hold) || queue.PeerBusy || !beside.All(Undrainable)) return false;
        if (queue.Slowed && !PastBackfill(hold, queue, now)) return false;
        var charges = beside.Select(r => ChargeFor(hold, r)).ToList();
        var (need, booked) = (CostOf(hold), Booked.Of(charges));
        return CoresFit(need, booked, queue) && MemFits(need, Booked.Of([.. charges, load with { Unbooked = true }]), queue)
            && MemFitsBesideStaying(need, booked, queue) && SlotsFit(need, booked.Slots, queue)
            && queue.HoldsInFreeMemory?.Invoke(hold) is true;
    }

    /// <summary>Off only in a replay or a test of the rule before it.</summary>
    internal static bool JobHoldsPassOutsideLoad = true;

    /// <summary>Off only in a replay of the rule before it (tests/Tman.Replay).</summary>
    internal static bool JobHoldsStarve = true;

    /// <summary>True when what <paramref name="admitted"/> books is past the queue's cores or memory already, as <paramref name="waiter"/> is charged it.</summary>
    static bool OverBudget(RunRecord waiter, IEnumerable<RunRecord> admitted, NamedQueue queue)
    {
        var charged = Booked.Of(admitted.Select(r => ChargeFor(waiter, r)));
        var nothing = new AdmissionCost(0, 0, OnPeer: Capacity.RunsOnPeer(waiter));
        return !CoresFit(nothing, charged, queue) || !MemFits(nothing, charged, queue);
    }

    /// <summary>
    /// Whether the starvation rule will start <paramref name="waiter"/>, which drains the queue, once only <paramref name="beside"/> is left: the
    /// projections ask it, so a run behind holds that never end has a projected start and a cutoff (docs/design/scheduling.md §3, S3).
    /// </summary>
    static bool StarvationWillStart(RunRecord waiter, List<RunRecord> beside, NamedQueue queue, DateTime now)
    {
        if (!(ProjectsStarvation || CutoffActs(queue)) || waiter.Exclusive || !PastBackfill(waiter, queue, now)) return false;
        if (waiter.Hold) return beside.Count > 0 && JobHoldStartsBeside(waiter, beside, queue);
        if (queue.PeerBusy || OverBudget(waiter, beside, queue)) return false;
        if (!beside.All(r => Undrainable(r) || !waiter.Service && IdleRun(r, now))) return false;
        var charges = Booked.Of(beside.Select(r => ChargeFor(waiter, r)));
        return MemFitsBesideStaying(CostOf(waiter), charges, queue) && SlotsFit(CostOf(waiter), charges.Slots, queue);
    }

    /// <summary>On only in a replay that compares it alone (tests/Tman.Replay): otherwise it comes with the cutoff, which is set from it.</summary>
    internal static bool ProjectsStarvation;

    /// <summary>
    /// Whether a projection of when a waiter starts may count on <paramref name="run"/> ending: every run, and a CI job's hold whose job has a
    /// recorded duration. Other holds and services are projected to stay.
    /// </summary>
    internal static bool Projected(RunRecord run) => !run.Service && (!run.Hold || UnknownTakesItsAge && JobHoldsEnd && run.Prediction is { Source: "job", WallSeconds: > 0 });

    /// <summary>
    /// Whether an earlier waiter keeps its place against a finite run at all: something can start it. The rule of <see cref="Admits"/>,
    /// which says why, and of the report (<see cref="DrainingFor"/>).
    /// </summary>
    static bool KeepsPlaceAgainstRuns(RunRecord w, NamedQueue queue, List<RunRecord> admitted, Func<RunRecord, bool> startReachable, Func<RunRecord, bool> fitsNow) =>
        Undrainable(w) ? startReachable(w) || fitsNow(w)
        : MachineReachable(w, queue, admitted) && (w.Exclusive || StayingReachable(w, queue, admitted) || fitsNow(w));

    /// <summary>
    /// The waiter <paramref name="queue"/> drains for, against a finite run that would arrive now: the first in line that holds the
    /// reservation or is past its bound, and that keeps its place. As a pass judges it: a run of another queue that also books here, one
    /// another queue's slot or its class keeps waiting, one that yields, and one nothing can start hold nobody back. For reports only.
    /// </summary>
    internal static (RunRecord Run, bool Reserved)? DrainingFor(NamedQueue queue, List<RunRecord> all, List<RunRecord> admitted, AdmissionCost? outside, DateTime now)
    {
        var line = LineOnly(all).Where(r => r.Queue == queue.Name && r is { State: RunState.Queued, AdmittedUtc: null, QueuedUtc: not null }
            && Look.Alive(r)).ToList();
        var holder = ReservationHolder(queue.Name, line, now)?.Id;
        var first = line.Where(r => !Yielding.Is(r) && (r.Id == holder || PastBackfill(r, queue, now) && DrainsForRuns(r))
                && KeepsPlaceAgainstRuns(r, queue, admitted, w => StartReachable(w, queue, admitted, outside), Fits))
            .OrderBy(r => LineTime(r)).ThenBy(r => r.Id, StringComparer.Ordinal).FirstOrDefault();
        return first is null ? null : (first, first.Id == holder);

        // by the bookings; one that fits only the measured room starts at the next pass anyway
        bool Fits(RunRecord w) => StartEta(CostOf(w), admitted, outside, queue, now, out _, out var fits, waiter: w) is { } eta && fits && eta <= now;
    }

    /// <summary>
    /// <paramref name="all"/> without the waiters a pass leaves out of the line: those another queue's slot or their class holds, which hold
    /// nobody back and no reservation. The class is what the last pass recorded, so a report can be one pass behind, and does not know it
    /// while the pressure gate is shut.
    /// </summary>
    internal static List<RunRecord> LineOnly(List<RunRecord> all)
    {
        var elsewhere = BlockedByAlsoQueue(all);
        return all.Where(r => r.AdmittedUtc is not null || !elsewhere.Contains(r.Id) && r.Waiting?.Class is null).ToList();
    }

    /// <summary>
    /// Whether the machine's memory could hold <paramref name="w"/> once our own work has ended (<see cref="StartReachable"/>, of the one
    /// budget no rule starts a run past). True where the machine keeps no account.
    /// </summary>
    static bool MachineReachable(RunRecord w, NamedQueue queue, List<RunRecord> admitted) => queue.Machine is not { } m
        || MachineMemFits(CostOf(w), Booked.Of(admitted.Where(r => !EndsFor(w, r, Clock.UtcNow)).Select(r => ChargeFor(w, r)).ToList()),
            queue with { Machine = m with { MemMb = Math.Max(m.MemMb, m.ReachMb) } });

    /// <summary>
    /// Whether <paramref name="w"/>'s memory fits what work of the other surface that never ends leaves, once every other work that ends has
    /// (<see cref="NamedQueue.PeerStays"/>). A run it does not fit would drain the queue for a start that never comes.
    /// </summary>
    static bool StayingReachable(RunRecord w, NamedQueue queue, List<RunRecord> admitted) => queue.PeerStays is null
        || StayingLeaves(CostOf(w), Booked.Of(admitted.Where(r => !EndsFor(w, r, Clock.UtcNow)).Select(r => ChargeFor(w, r)).ToList()), OnceTheirWorkEnded(queue));

    /// <summary><paramref name="queue"/> as it is once the other surface's work that ends has ended: only what never ends still holds memory.</summary>
    static NamedQueue OnceTheirWorkEnded(NamedQueue queue) =>
        queue.PeerStays is { } p ? queue with { PeerStays = p with { NowMb = p.OnceEndedMb } } : queue;

    /// <summary>
    /// Whether <paramref name="w"/> can start once the work something projects to end has ended (INV-D3): only then does it keep a place
    /// before later holds. On a machine two surfaces share that includes our own work in other queues and on the other surface, which the
    /// queue's budget has already given away (<see cref="NamedQueue.Reach"/>); what the user's own programs hold stays held.
    /// </summary>
    /// <param name="before">The later waiter it would keep its place before. One that never ends would keep a hold that is only too young yet out for good.</param>
    internal static bool StartReachable(RunRecord w, NamedQueue queue, List<RunRecord> admitted, AdmissionCost? outside, RunRecord? before = null)
    {
        queue = OnceTheirWorkEnded(queue);
        if (queue.Machine is { } m)
            queue = queue with
            {
                Cores = Math.Max(queue.Cores, queue.Reach?.Cores ?? 0),
                MemMb = Math.Max(queue.MemMb, queue.Reach?.MemMb ?? 0),
                Machine = m with { Cores = Math.Max(m.Cores, m.ReachCores), MemMb = Math.Max(m.MemMb, m.ReachMb) },
            };
        var stays = admitted.Where(r => !EndsFor(w, r, Clock.UtcNow)).Select(r => ChargeFor(w, r)).ToList();
        var need = CostOf(w);
        if (w.Hold)
        {
            // the rule that starts a CI job's hold beside what never ends (S3b) starts it whatever the outside load, as it does a run. Not before the
            // hold starves, nor before it may go this far past the cores (StarvesPastTheCores, asked once nothing admitted ends: until then the
            // hold ages): it would keep a starving run waiting that can start now, for a hold that cannot
            var beside = admitted.Where(r => !EndsFor(w, r, Clock.UtcNow)).ToList();
            if (admitted.Count > 0 && Starving(w) && JobHoldStartsBeside(w, beside, queue)
                && (beside.Count < admitted.Count || before is not null && NeverEnds(before) || StarvesPastTheCores(w, stays, queue, Clock.UtcNow) is null)) return true;
            if (beside.Count > 0 && Starving(w) && JobHoldStartsPastOutsideLoad(w, beside, outside, queue, Clock.UtcNow)) return true;
            if (outside is not { } o) return Fits(need, stays, queue);
            // as Admits judges it with nothing admitted: the starvation rule with the peer idle, else FitsBesideOutside
            if (stays.Count == 0) return queue.PeerBusy ? FitsBesideOutside(need, o, queue) : SlotsFit(need, 0, queue) && MemFitsBesideStaying(need, Booked.Of([]), queue);
            return Fits(need, [.. stays, o], queue);
        }
        if (Fits(need, stays, queue)) return true;
        // the starvation rule starts no service beside an idle run (NothingEnds)
        if (Undrainable(w) && !admitted.All(Undrainable) && admitted.Any(r => IdleRun(r, Clock.UtcNow))) return false;
        var left = Booked.Of(stays);
        var nothing = new AdmissionCost(0, 0, OnPeer: need.OnPeer);
        return CoresFit(nothing, left, queue) && MemFits(nothing, left, queue)
            && (w.Exclusive ? MachineMemFits(need, left, queue) : MemFitsBesideStaying(need, left, queue)) && SlotsFit(need, left.Slots, queue);
    }

    /// <summary>
    /// Whether <paramref name="run"/> is a run, no hold or service, whose work does nothing (<see cref="HoldUsage.IdleSince"/>). Most often a
    /// server started without --service, and nothing says which one is: it may as well be a test that hangs until its timeout.
    /// </summary>
    internal static bool IdleRun(RunRecord run, DateTime now) => !Undrainable(run) && HoldUsage.IdleSince(run, now) is not null;

    /// <summary>
    /// <see cref="Projected"/>, for one waiter: a hold or a service is charged an idle run's whole booking (<see cref="ChargeFor"/>), and for it
    /// that run is projected to stay, as a service is. Projected to end, it kept a hold that can never start a place in line (design §8, INV-D3).
    /// </summary>
    internal static bool EndsFor(RunRecord? waiter, RunRecord run, DateTime now) =>
        Projected(run) && !(waiter is not null && Undrainable(waiter) && IdleRun(run, now));

    /// <summary>
    /// Whether the starvation rule could start <paramref name="waiter"/>, a run that ends, with nothing but <paramref name="beside"/> admitted, idle runs
    /// among it: its memory and its slots fit beside theirs, which an idle run does not lend, whatever the cores. The rule
    /// (<see cref="Admits"/>) and both projections ask this one question: a projection that waits for an idle run the rule does not wait for lets
    /// every later run pass until that run ends, and one that does not wait for an idle run the rule needs gone lets none pass.
    /// </summary>
    internal static bool StartsBesideIdle(RunRecord waiter, IEnumerable<RunRecord> beside, NamedQueue queue)
    {
        var charges = Booked.Of(beside.Select(r => ChargeFor(waiter, r)));
        var need = CostOf(waiter);
        return MemFits(need, charges, queue) && SlotsFit(need, charges.Slots, queue);
    }

    /// <summary>The rule of 0.27.1 (<see cref="PredictedEnd"/>); off only in a replay that compares it with the rule before.</summary>
    internal static bool UnknownTakesItsAge = true;

    /// <summary>A run with no history, or past its p90, is expected to take its age again, and at least <see cref="AgainAtLeast"/>.</summary>
    internal static TimeSpan Again(TimeSpan age) => age > AgainAtLeast ? age : AgainAtLeast;

    internal static TimeSpan AgainAtLeast = TimeSpan.FromMinutes(2);

    /// <summary>Whether a CI job's hold is projected to end as its job has; off only in a replay that compares the parts.</summary>
    internal static bool JobHoldsEnd = true;

    /// <summary>
    /// True when <paramref name="waiter"/> and a booking costing <paramref name="cost"/> both take
    /// slots of a queue that counts them, so admitting the booking can take the waiter's slot.
    /// </summary>
    static bool CompetesForSlots(RunRecord waiter, AdmissionCost cost, NamedQueue queue) =>
        queue.Slots is not null && cost.Slots > 0 && (waiter.AdmittedSlots ?? 0) > 0;

    /// <summary>The longest wait elsewhere that counts here: a wrong clock or a wrong time puts nobody ahead of a line for ever.</summary>
    internal static readonly TimeSpan MaxLineSince = TimeSpan.FromDays(1);

    /// <summary>
    /// The place in line of a run that began to wait at <paramref name="since"/> on another machine and joins here now (docs/design/scheduling.md
    /// §23, rule 3): that time, so its age counts here too, but behind the waiter this machine is kept for already. That one was told when it
    /// starts, by a line this run was not in. Behind it in the line's own order (<see cref="LineTime"/>), so a priority brought along does not
    /// pass it either. Never after now. Decided once, when it joins; from then on it is a waiter as any other.
    /// </summary>
    /// <param name="run">The run, with <see cref="RunRecord.QueuedUtc"/> set.</param>
    /// <param name="keptLines">The places of the waiters another queue or the machine's other side keeps room for; null when that is not known.</param>
    internal static DateTime PlaceSince(RunRecord run, DateTime since, NamedQueue queue, IReadOnlyCollection<RunRecord> all, IReadOnlyList<DateTime>? keptLines, DateTime now)
    {
        // it might pass one nobody could name here: its age is worth less than a promised start
        if (keptLines is null) return now;
        var at = since < now - MaxLineSince ? now - MaxLineSince : since;
        var ahead = run.QueuedUtc!.Value - LineTime(run);
        var drains = all.Where(o => o is { State: RunState.Queued, AdmittedUtc: null, QueuedUtc: not null } && o.Queue == queue.Name
                                    && PastBackfill(o, queue, now) && !Yielding.LetsPass(o, run) && Look.Alive(o))
            .OrderBy(LineTime).ThenBy(o => o.Id, StringComparer.Ordinal).FirstOrDefault();
        foreach (var kept in (RunRecord?[])[ReservationHolder(queue.Name, all, now), drains])
            if (kept is not null && !Yielding.LetsPass(kept, run)) keptLines = [.. keptLines, LineTime(kept)];
        foreach (var line in keptLines)
            if (at - ahead <= line) at = line + ahead + TimeSpan.FromMilliseconds(1);
        return at < now ? at : now;
    }

    /// <summary>True when <paramref name="run"/> has waited in line past <see cref="StarvationBound"/>.</summary>
    internal static bool Starving(RunRecord run) =>
        InLine(run, Clock.UtcNow) >= StarvationBound;

    /// <summary>
    /// How long <paramref name="run"/> has waited while the line could move: time a gate held it is left out
    /// (<see cref="PressureState.HeldSince"/>). Zero for a run in no line.
    /// </summary>
    internal static TimeSpan InLine(RunRecord run, DateTime now)
    {
        if (run.QueuedUtc is not { } at) return TimeSpan.Zero;
        var before = TimeSpan.Zero;
        // a run that also waits for another queue is in this line only while that queue could take it
        if (run is { AdmittedUtc: null, AlsoQueues.Count: > 0 })
        {
            if (run.AlsoFreeUtc is not { } free) return TimeSpan.Zero;
            (at, before) = (free, TimeSpan.FromSeconds(run.AlsoLineSeconds ?? 0));
        }
        return LessHeld(run, before + (now - at), at, now);
    }

    /// <summary><paramref name="waited"/> without the time since <paramref name="at"/> in which a gate held <paramref name="run"/>.</summary>
    static TimeSpan LessHeld(RunRecord run, TimeSpan waited, DateTime at, DateTime now) =>
        // the file is read only for a run that would be starving by the plain clock
        waited >= StarvationBound && PressureState.Lately() is { } s && s.Reaches(run) ? waited - s.HeldSince(at, now) : waited;

    /// <summary>
    /// Whether <paramref name="run"/>, which also waits for a slot of another queue, has its turn at that slot: its whole wait, the time the
    /// slot was taken included, is past <c>backfill-until</c>. Its own line does not count that time (<see cref="InLine"/>), so that it holds
    /// back nobody it does not compete with. Asked of runs of one main queue; holds take no part. Until this rule whoever
    /// fitted took the slot first (2026-12-29: 22 minutes in wait for it, then passed twice in 20 seconds). Model: tests/Statewalk/models/slot-turn.kdl.
    /// </summary>
    static bool SlotTurn(RunRecord run, NamedQueue queue, DateTime now) =>
        run is { AdmittedUtc: null, AlsoQueues.Count: > 0, QueuedUtc: { } at } && LessHeld(run, now - at, at, now) >= BackfillUntil(queue);

    /// <summary>
    /// Those of <paramref name="turns"/> that need a slot of a queue <paramref name="candidate"/> also books, where that queue has too few left
    /// for all of them once it is admitted.
    /// </summary>
    static List<RunRecord> LoseASlotTo(RunRecord candidate, List<RunRecord> turns, IReadOnlyCollection<RunRecord> all)
    {
        List<RunRecord> lose = [];
        foreach (var wanted in candidate.AlsoQueues ?? [])
        {
            int Needs(RunRecord o) => o.AlsoQueues?.Where(q => q.Name == wanted.Name).Sum(q => q.Slots) ?? 0;
            var need = turns.Where(o => Needs(o) > 0).ToList();
            if (need.Count > 0 && Config.MachineQueues().FirstOrDefault(q => q.Name == wanted.Name) is { Slots: { } slots }
                && slots - AdmittedRuns(wanted.Name, all).Sum(r => r.AdmittedSlots ?? 0) < wanted.Slots + need.Sum(Needs)) lose.AddRange(need);
        }
        return lose;
    }

    /// <summary>
    /// The older run that nested <paramref name="candidate"/>, which books nothing but a slot of <paramref name="queue"/> (<see cref="NestedSlot"/>),
    /// leaves the free slot to; null when it may take it. The older one stands in another queue's line and has waited past <c>backfill-until</c>.
    /// Only until the nested run has itself waited the starvation bound: the older one may lack room that the nested run's own parent holds.
    /// Meanwhile the older one's clock in its line runs (<see cref="RunRecord.AlsoFreeUtc"/>), so that line drains for it after three such waits at
    /// most. Until this rule nested work took every slot that came free (2026-12-30: 84 minutes in wait, a slot free 8 times).
    /// Model: tests/Statewalk/models/slot-turn-nested.kdl.
    /// </summary>
    internal static RunRecord? SlotOwedTo(RunRecord candidate, NamedQueue queue, AdmissionCost cost, IReadOnlyCollection<RunRecord> all,
        IReadOnlyCollection<RunRecord> admitted, DateTime now)
    {
        if (!candidate.IsNested || candidate.Hold || cost.Slots == 0 || queue.Slots is not { } slots || InLine(candidate, now) >= StarvationBound) return null;
        int Needs(RunRecord o) => o.AlsoQueues?.Where(q => q.Name == queue.Name).Sum(q => q.Slots) ?? 0;
        var left = slots - admitted.Sum(r => r.AdmittedSlots ?? 0) - cost.Slots;
        // in line order: a slot beside the older ones that come first is not owed to them
        foreach (var o in all.Where(o => o is { State: RunState.Queued, Hold: false } && o.Queue != queue.Name && Needs(o) > 0 && SlotTurn(o, queue, now)
                                         && LineTime(o) < LineTime(candidate) && Look.Alive(o)).OrderBy(o => LineTime(o)))
            if ((left -= Needs(o)) < 0) return o;
        return null;
    }

    /// <summary>
    /// Another queue <paramref name="run"/> also waits for can no longer take it: it leaves this line until that queue can again, and what it has
    /// waited here is kept (<see cref="RunRecord.AlsoLineSeconds"/>), without the time a gate held it.
    /// </summary>
    internal static void LeaveLine(RunRecord run, DateTime now)
    {
        if (run.AlsoFreeUtc is not { } free) return;
        var held = PressureState.Lately() is { } s && s.Reaches(run) ? s.HeldSince(free, now) : TimeSpan.Zero;
        run.AlsoLineSeconds = (run.AlsoLineSeconds ?? 0) + Math.Max(0, (now - free - held).TotalSeconds);
        run.AlsoFreeUtc = null;
    }

    /// <summary>
    /// How long a waiting run that does not fit lets later runs that do start ahead of it, when the machine config does
    /// not say (<c>scheduler { backfill-until "15m" }</c>): three times <see cref="StarvationBound"/>. The two bounds were
    /// one, and on a busy machine most waiters are past five minutes, so one large run at the head held the whole
    /// line while cores and memory stood free (2026-12-15: 25 cores and 6.5 GB free, eight runs waiting).
    /// </summary>
    internal static TimeSpan DefaultBackfillUntil => StarvationBound * 3;

    /// <summary>The bound in force in <paramref name="queue"/>. Never under <see cref="StarvationBound"/>, which is what it was.</summary>
    internal static TimeSpan BackfillUntil(NamedQueue queue) => BackfillUntil(queue.BackfillUntil);

    /// <summary>The bound for a machine whose `scheduler { backfill-until }` says <paramref name="declared"/> (null: it does not say).</summary>
    internal static TimeSpan BackfillUntil(TimeSpan? declared) =>
        (declared ?? DefaultBackfillUntil) is var t && t > StarvationBound ? t : StarvationBound;

    /// <summary>
    /// True when hold <paramref name="hold"/> was taken by an admitted run's own work (<see cref="RunRecord.WithinRun"/>): the run its
    /// TMAN_RUN_ID names is admitted, or running, among <paramref name="all"/>, or is the peer surface's (<c>peer:&lt;id&gt;</c>, a Windows CI
    /// job's steps: that run is in the peer's store, which a pass does not read). A TMAN_RUN_ID that names no such run (a stale
    /// environment, an id no record has: the CI hooks once wrote <c>ci-&lt;runner&gt;</c>) makes the hold no run's work, nothing can be waiting
    /// on it, and it keeps its place like any hold; taken at its word, it passed every waiter for as long as that environment lasted.
    /// </summary>
    internal static bool TakenByAdmittedWork(RunRecord hold, IEnumerable<RunRecord> all) =>
        hold.Hold && AwaitedByAdmittedWork(hold, all);

    /// <summary>
    /// The same for a run that ends as well: the step of a slots-only hold, which keeps its slots until the step has run.
    /// </summary>
    internal static bool AwaitedByAdmittedWork(RunRecord run, IEnumerable<RunRecord> all) => StartedWithin(run.WithinRun, all);

    /// <summary>
    /// True for a run started inside one that is admitted here and books nothing for it (<see cref="RunRecord.OuterId"/>): that one may wait for it.
    /// Not inside a run of the peer surface, whose record is not read here, so nothing would say when it has ended.
    /// </summary>
    internal static bool StartedInsideAnAdmittedHere(RunRecord run, IEnumerable<RunRecord> all) =>
        run.OuterId?.StartsWith(PeerRunPrefix, StringComparison.Ordinal) == false && StartedWithin(run.OuterId, all);

    static bool StartedWithin(string? outer, IEnumerable<RunRecord> all) =>
        outer is { Length: > 0 } id
        && (id.StartsWith(PeerRunPrefix, StringComparison.Ordinal)
            || all.Any(r => r.Id == id && !r.IsFinished && (r.AdmittedUtc is not null || r.State == RunState.Running)));

    /// <summary>The TMAN_RUN_ID prefix a peer surface's run carries on this one (a Windows CI job's steps: <c>peer:&lt;its hold's id&gt;</c>).</summary>
    internal const string PeerRunPrefix = "peer:";

    /// <summary>
    /// True when <paramref name="run"/> has waited so long that no later run starts ahead of it unless it would end first. An
    /// exclusive run waits for the queue to empty, not for room, so passing it fills no gap: it keeps the starvation bound.
    /// </summary>
    internal static bool PastBackfill(RunRecord run, NamedQueue queue, DateTime now) =>
        InLine(run, now) >= (run.Exclusive ? StarvationBound : BackfillUntil(queue));

    /// <summary>
    /// The run holding <paramref name="queue"/>'s reservation: the earliest live waiter that asked to
    /// reserve (`--reserve`) and whose reservation has not lapsed, in line order. One per queue: a
    /// later reserver waits in arrival order behind it, and takes the reservation when it is admitted,
    /// ends, its runner (or a hold's owner) dies, or it lapses. Derived from the records every time,
    /// so a reservation needs no release of its own — whatever ends the waiter ends it. One that yields holds it only while no other asks:
    /// it keeps no room from a run that does not yield (<see cref="Yielding.LetsPass"/>), so it may not keep it from reserving either.
    /// </summary>
    public static RunRecord? ReservationHolder(string queue, IEnumerable<RunRecord> all, DateTime? now = null)
    {
        var at = now ?? Clock.UtcNow;
        return all
            .Where(o => o is { State: RunState.Queued, AdmittedUtc: null, Reserve: true, QueuedUtc: not null }
                        && o.Queue == queue && !LapsedReserver(o, at) && Look.Alive(o))
            .OrderBy(Yielding.Is).ThenBy(o => LineTime(o)).ThenBy(o => o.Id, StringComparer.Ordinal)
            .FirstOrDefault();
    }

    /// <summary>The least `promise-share`: below it most runs would reserve, and the line would start in arrival order with room left empty.</summary>
    internal const double MinPromiseShare = 0.2;

    /// <summary>
    /// Whether <paramref name="run"/>, joining at <paramref name="cost"/>, reserves its queue without asking (docs/design/scheduling.md §15, PM1): its
    /// own history says it needs more than <see cref="NamedQueue.PromiseShare"/> of the queue's memory or cores. Smaller runs that fit would
    /// else pass it until backfill-until, and a `start-now` as long as the machine's room lasts. The history has to be of this work ("key") or
    /// this command ("shape"; "work" where the run carries no labels), never a pool's or two runs' ("pooled", "stem", "few", "job"), and what
    /// is booked has to be that large as well: a large first ask earns nothing, nor does a history the booking was cut below. Never a hold, a service (neither has an end), an exclusive run (it drains the queue by its own rule), or a run
    /// that waits for a slot or another queue, for which this queue would stand empty. Decided once, when it joins: an edit of the share changes
    /// nobody's place in line. From then on it is a reservation as any other: one holder at a time, and it lapses.
    /// </summary>
    internal static bool ReservesBySize(RunRecord run, AdmissionCost cost, NamedQueue queue)
    {
        if (queue.PromiseShare is not { } share || run.Hold || run.Service || cost.Slots > 0 || run.Exclusive) return false;
        if (run.Prediction is not { Source: "key" or "shape" or "work", WallOnly: false } own) return false;
        return Math.Min(own.MemMb, cost.MemMb) > share * queue.MemMb || Math.Min(own.Cores, cost.Cores) > share * queue.Cores + 1e-9;
    }

    /// <summary>True when <paramref name="run"/> held a reservation for <see cref="MaxReservationWait"/>.</summary>
    internal static bool LapsedReserver(RunRecord run, DateTime now) =>
        run.Reserve && run.ReservedUtc is { } at && now - at >= MaxReservationWait;

    /// <summary>How long after the start first projected for a drainer later runs that pass it by ending first are recorded as over its cutoff (`slip-budget`).</summary>
    internal static readonly TimeSpan DefaultSlipBudget = TimeSpan.FromMinutes(5);

    /// <summary>`slip-budget "off"`: no drainer has a cutoff.</summary>
    internal static readonly TimeSpan NoCutoff = TimeSpan.MaxValue;

    /// <summary>
    /// The two limits on who may pass a waiter that drains the queue (docs/design/scheduling.md §3): its cutoff (S2), with the projection of
    /// the starvation start that gives it one (S3), and a CI job's hold draining for later runs (S1).
    /// </summary>
    [Flags]
    internal enum PassLimits { None = 0, Cutoff = 1, Drain = 2 }

    /// <summary>
    /// The limits that hold a run back. None by default: in the replay of the recorded days neither made the longest wait shorter and both added
    /// waiting (scheduling.md §17.1), so they only record whom they would have held (<see cref="HeldByLimits"/>). Set by the replay and by tests;
    /// a machine turns the cutoff on for its queues by `pass-cutoff` (<see cref="NamedQueue.CutoffActs"/>).
    /// </summary>
    internal static PassLimits ActingLimits = PassLimits.None;

    /// <summary>The limits a judgement on this thread is made under besides those that act (<see cref="Under"/>).</summary>
    [ThreadStatic] static PassLimits t_limits;

    /// <summary>The drainer whose place refused the last candidate on this thread.</summary>
    [ThreadStatic] static RunRecord? t_refusedFor;

    static bool Limits(PassLimits limit) => ((ActingLimits | t_limits) & limit) != 0;

    /// <summary>Whether a cutoff holds later runs back in <paramref name="queue"/>: by its machine's `pass-cutoff "on"`, or in a judgement that asks.</summary>
    static bool CutoffActs(NamedQueue queue) => queue.CutoffActs || Limits(PassLimits.Cutoff);

    /// <summary>The drainer whose place refused the last candidate judged on this thread, and forgets it.</summary>
    internal static RunRecord? TakeRefusedFor()
    {
        var d = t_refusedFor;
        t_refusedFor = null;
        return d;
    }

    static bool RefusedFor(RunRecord drainer)
    {
        t_refusedFor = drainer;
        return false;
    }

    internal static T Under<T>(PassLimits limits, Func<T> judge)
    {
        var was = t_limits;
        t_limits |= limits;
        try { return judge(); }
        finally { t_limits = was; }
    }

    /// <summary>
    /// Which of the limits would have refused a run <paramref name="enters"/> admits, and the waiter it would have waited for; null when none
    /// would. Each is asked alone, as each is decided alone; "cutoff+drain" when only the two together refuse. Null too where
    /// <paramref name="enters"/> itself refuses: the run started by another rule than the one judged.
    /// </summary>
    internal static (string Limits, RunRecord Waiter)? HeldByLimits(Func<bool> enters)
    {
        if (!enters()) return null;
        RunRecord? For(PassLimits limits)
        {
            t_refusedFor = null;
            return Under(limits, enters) ? null : t_refusedFor;
        }
        var (cutoff, drain) = (For(PassLimits.Cutoff), For(PassLimits.Drain));
        if (cutoff is not null && drain is not null) return ("cutoff,drain", cutoff);
        if (cutoff is not null) return ("cutoff", cutoff);
        if (drain is not null) return ("drain", drain);
        return For(PassLimits.Cutoff | PassLimits.Drain) is { } both ? ("cutoff+drain", both) : null;
    }

    /// <summary>
    /// Whether <paramref name="waiter"/>, once it drains the queue, holds later runs back and not later holds alone: a run, and a CI job's hold, whose
    /// end is its job's, where that limit holds (<see cref="PassLimits.Drain"/>). Another hold's owner may have queued the work it is held for
    /// behind it (docs/design/scheduling.md §3 S1, §8).
    /// </summary>
    internal static bool DrainsForRuns(RunRecord waiter) => !waiter.Hold || Limits(PassLimits.Drain) && IsJobHold(waiter);

    /// <summary>
    /// Sets <paramref name="drainer"/>'s cutoff (<see cref="RunRecord.CutoffSeconds"/>) when it holds the queue back, has none yet and has a projected
    /// start; true when it did. Each pass by a run that ends first is judged by the drainer's start as projected then, and every overrun
    /// moves that start, so one such pass after another could go on without end. The cutoff does not move: where it holds
    /// (`pass-cutoff "on"`, <see cref="NamedQueue.CutoffActs"/>; recorded only by default), a later run passes from then on only by fitting beside it. The start is the one the passes keep: at the fewest cores it may start at
    /// (<see cref="AtFewestCores"/>). A move to another machine is a new record there, and is stamped by its own projection.
    /// Models: tests/Statewalk/models/pass-cutoff.kdl.
    /// </summary>
    internal static bool StampCutoff(RunRecord drainer, bool holdsReservation, List<RunRecord> admitted, AdmissionCost? outside, NamedQueue queue, DateTime now)
    {
        var budget = queue.SlipBudget ?? DefaultSlipBudget;
        if (budget == NoCutoff || drainer.CutoffSeconds is not null || drainer is { Hold: true, HeldRunning: true }) return false;
        if (!holdsReservation && !PastBackfill(drainer, queue, now)) return false;
        var asked = AtFewestCores(drainer, queue) ?? drainer;
        DateTime? start = null;
        var fits = false;
        _ = Under(PassLimits.Cutoff, () => start = StartEta(CostOf(asked), admitted, outside, queue, now, out _, out fits, waiter: asked));
        if (start is not { } first || !fits) return false;
        drainer.CutoffSeconds = Math.Round((InLine(drainer, now) + (first - now) + budget).TotalSeconds, 1);
        return true;
    }

    /// <summary>
    /// Stamps the cutoffs a check owes (<see cref="StampCutoff"/>), in line order, and returns the drainers it stamped. A drainer is stamped once it is
    /// the next in line to be drained for: the projected start asks only when the running work leaves room, so for a drainer behind another it is
    /// too early by all of that one's own run, and its cutoff would pass while it could not start anyway. From then on every later run would have
    /// to fit beside it, and the room it cannot use yet would stand empty. Until its turn the per-pass rules keep its start, and the drainer in
    /// front has a cutoff of its own, so its turn comes. One in front with no projected start (nothing says when its room comes) keeps nobody's
    /// stamp back, nor does a hold that only later holds wait behind (<see cref="DrainsForRuns"/>), except another such hold's, nor one that yields,
    /// except another that does.
    /// </summary>
    internal static List<RunRecord> StampCutoffs(IEnumerable<RunRecord> line, string? reserving, List<RunRecord> admitted, AdmissionCost? outside, NamedQueue queue, DateTime now)
    {
        var stamped = new List<RunRecord>();
        var heldBack = false;       // a hold that only later holds wait behind has its cutoff
        foreach (var w in line.OrderBy(Yielding.Is))
        {
            var forRuns = DrainsForRuns(w);
            if (heldBack && !forRuns) continue;
            var fresh = StampCutoff(w, w.Id == reserving, admitted, outside, queue, now);
            if (fresh) stamped.Add(w);
            if (StampsEveryDrainer || !fresh && (w.CutoffSeconds is null || !HasProjectedStart(w, admitted, outside, queue, now))) continue;
            if (forRuns) break;
            heldBack = true;
        }
        return stamped;
    }

    /// <summary>On only in a replay of the rule before it, which stamped every drainer at once (tests/Tman.Replay).</summary>
    internal static bool StampsEveryDrainer;

    static bool HasProjectedStart(RunRecord drainer, List<RunRecord> admitted, AdmissionCost? outside, NamedQueue queue, DateTime now)
    {
        var asked = AtFewestCores(drainer, queue) ?? drainer;
        return Under(PassLimits.Cutoff, () => StartEta(CostOf(asked), admitted, outside, queue, now, out _, out var fits, waiter: asked) is not null && fits);
    }

    /// <summary>
    /// Whether <paramref name="candidate"/>, started now, is predicted to have ended by <paramref name="drainer"/>'s cutoff; true where it has none.
    /// Its long end, as <see cref="BackfillEndsFirst"/> asks.
    /// </summary>
    static bool EndsByTheCutoff(RunRecord candidate, RunRecord drainer, NamedQueue queue, DateTime now) =>
        !CutoffActs(queue) || drainer.CutoffSeconds is not { } cutoff
        || candidate.Prediction is { WallSeconds: > 0 } p && p.WallSeconds * Stretch(candidate) <= cutoff - InLine(drainer, now).TotalSeconds;

    [ThreadStatic] static PassNote? t_passNote;
    [ThreadStatic] static string? t_passWhy;

    /// <summary>Which rule let the last run <see cref="Admits"/> was asked about go before earlier waiters; said only of one that has some.</summary>
    internal static string? PassWhy => t_passWhy;


    /// <summary>The drainer the last <see cref="Admits"/> on this thread let its candidate pass, and on what projection; taken once.</summary>
    internal static PassNote? TakePassNote()
    {
        var n = t_passNote;
        t_passNote = null;
        return n;
    }

    [ThreadStatic] static bool t_passSet;
    [ThreadStatic] static QueuePriority? t_pass;

    /// <summary>The priority one admission pass judges the line by (its <see cref="LiveQueue"/>'s), for everything it calls; disposed at the end of the pass.</summary>
    internal static IDisposable UsePassPriority(QueuePriority? priority)
    {
        t_pass = priority;
        t_passSet = true;
        return new PassPriorityScope();
    }

    /// <summary>The machine's priority as it is now, for a <see cref="Look"/>: read once, not for every place in line. Null, and nothing changed, where a pass has set it.</summary>
    internal static IDisposable? KeepPriority() => t_passSet ? null : UsePassPriority(PriorityNow());

    sealed class PassPriorityScope : IDisposable
    {
        public void Dispose() { t_passSet = false; t_pass = null; }
    }

    /// <summary>
    /// Where a run stands in the line by time: when it joined, less its class's head start (<c>priority</c> in the machine config), so a run of
    /// the class goes ahead of anything that joined less than the head start before it. A head start is bounded by design: a run
    /// that has waited longer than it is ahead of every newcomer of the class, so nothing waits behind the class for ever. A run
    /// of no class is its join time. Every reader of the line (admission, position, the reservation, the report) orders by this.
    /// </summary>
    public static DateTime LineTime(RunRecord r)
    {
        var at = r.QueuedUtc!.Value;
        if (PriorityNow() is { } p && IsOfKind(r, p)) at -= p.HeadStart;
        // the run's own priority (`tman prio`, or the `prio` label it was started with): aging too, PriorityStep a step, never a lane
        at -= PriorityStep * PriorityOf(r);
        return r.TurnBackSeconds is { } back ? at.AddSeconds(back) : at;
    }

    /// <summary>How far each run an agent already has here moves its next one back in line, and the most they do together.</summary>
    internal static readonly TimeSpan TurnStep = TimeSpan.FromMinutes(2), MaxTurnBack = TimeSpan.FromMinutes(10);

    /// <summary>
    /// How far behind its join time <paramref name="run"/> is placed so that agents take turns (`fair-turns "on"`): <see cref="TurnStep"/> for
    /// each other run its agent has waiting or running in this queue, at most <see cref="MaxTurnBack"/>. An agent that starts ten runs at once
    /// no longer keeps the next agent's first behind all ten. It is an order, not a wait: with room for all of them nobody waits for it, and a
    /// run is passed only by those that join within the bound after it. Only for runs labelled `by=agent`, by their `session`, else their `agent`
    /// (fleet-run gives each run its own name there: by it alone no run was ever an agent's second); never a hold, CI's
    /// or the user's own. The label is the caller's word: this keeps order among agents that mean well and is no protection from one that does not.
    /// </summary>
    internal static TimeSpan TurnBack(RunRecord run, IEnumerable<RunRecord> all)
    {
        if (TurnOwner(run) is not { } owner) return TimeSpan.Zero;
        var back = TurnStep * all.Count(o => o.Id != run.Id && !o.IsFinished && o.Queue == run.Queue && TurnOwner(o) == owner);
        return back < MaxTurnBack ? back : MaxTurnBack;
    }

    static string? TurnOwner(RunRecord r) =>
        !r.Hold && !r.IsNested && r.Labels is { } l && l.TryGetValue("by", out var by) && by == "agent" && !(l.TryGetValue("kind", out var kind) && kind == "ci")
            ? l.GetValueOrDefault("session") is { Length: > 0 } session ? "session " + session
                : l.GetValueOrDefault("agent") is { Length: > 0 } agent ? "agent " + agent : null
            : null;

    /// <summary>How long a run may be expected to take and still stand further forward in line (`short-first`).</summary>
    internal static readonly TimeSpan ShortRun = TimeSpan.FromMinutes(3);

    /// <summary>
    /// How far ahead of its join time <paramref name="run"/> is placed because it is over soon (`short-first`): <paramref name="head"/> for one whose
    /// earlier runs took <see cref="ShortRun"/> at most (their median), zero for any other. A place in line, never a lane: a longer run is passed
    /// only by those that join within that time after it. Never a hold, whose length its owner decides, and nothing without a history of three runs.
    /// </summary>
    internal static TimeSpan ShortHead(RunRecord run, TimeSpan head) =>
        !run.Hold && !run.IsNested && run.Prediction is { MedianWallSeconds: > 0, Source: not "few" } p && p.MedianWallSeconds <= ShortRun.TotalSeconds ? head : TimeSpan.Zero;

    /// <summary>
    /// How far behind its join time (ahead of it, below zero) a run that joins now is placed: `fair-turns` and `short-first` together. By the join time
    /// alone when the machine config cannot be read, which never keeps a run from joining.
    /// </summary>
    static TimeSpan PlaceInLine(RunRecord run)
    {
        Config.Switches switches;
        try { switches = Config.MachineSwitches(); }
        catch (Exception e) when (e is FormatException or IOException or UnauthorizedAccessException) { return TimeSpan.Zero; }
        return (switches.FairTurns ? TurnBack(run, Store.LoadLive()) : TimeSpan.Zero) - ShortHead(run, switches.ShortFirst ?? TimeSpan.Zero);
    }

    /// <summary>
    /// The machine's `priority` block: the pass's own reading inside one (one config for the whole sort). An edit of the machine config that
    /// does not parse is judged where the config is read (a waiter keeps its last good definition), not here, which runs for every waiter on
    /// every pass: no readable block is no priority.
    /// </summary>
    static QueuePriority? PriorityNow()
    {
        if (t_passSet) return t_pass;
        try { return Config.MachinePriority(); }
        catch (FormatException) { return null; }
    }

    static bool IsOfKind(RunRecord r, QueuePriority p) => r.Labels is { } l && l.TryGetValue("kind", out var kind) && kind == p.Kind;

    /// <summary>What a `start-now` would delay: the protected waiter, its projected start, and that start with the asked run beside it for ever (null: none).</summary>
    internal sealed record StartNowDelay(RunRecord Waiter, DateTime StartUtc, DateTime? WouldStartUtc);

    /// <summary>
    /// The first waiter `start-now` of <paramref name="candidate"/> would delay that it may not (docs/design/scheduling.md §3, S6), or null.
    /// Protected are a waiter of the kind the machine's `priority` names, one past backfill-until and the reservation's holder, each while it has a
    /// projected start. A protected waiter asked to start itself passes those that joined after it, and work tman has shown to be an
    /// admitted run's own (<see cref="RunRecord.ProvenWithin"/>) passes all of them: a protected waiter may be waiting for that run. Who
    /// asked and what reason they gave are text and do not enter. Model: tests/Statewalk/models/start-now-limit.kdl.
    /// </summary>
    internal static StartNowDelay? DelayedByStartNow(RunRecord candidate, IReadOnlyCollection<RunRecord> all, List<RunRecord> admitted,
        AdmissionCost? outside, NamedQueue queue, DateTime now, Func<RunRecord, RunRecord?, DateTime?>? measuredStart = null)
    {
        if (candidate.ProvenWithin is { } outer && all.Any(r => r.Id == outer && !r.IsFinished && (r.AdmittedUtc is not null || r.State == RunState.Running)))
            return null;
        var (priority, holder) = (PriorityNow(), ReservationHolder(queue.Name, all, now));
        bool Protected(RunRecord r) => r.Id == holder?.Id || PastBackfill(r, queue, now) || priority is { } p && IsOfKind(r, p);
        var commitment = Protected(candidate);
        foreach (var w in all.Where(r => r is { State: RunState.Queued, AdmittedUtc: null, QueuedUtc: not null } && r.Queue == queue.Name && r.Id != candidate.Id)
                     .OrderBy(r => r.QueuedUtc).ThenBy(r => r.Id, StringComparer.Ordinal))
        {
            if (!Protected(w) || Yielding.LetsPass(w, candidate) || commitment && candidate.QueuedUtc < w.QueuedUtc) continue;
            var starts = Under(PassLimits.Cutoff, () => StartsOf(candidate, w, admitted, outside, queue, now, measuredStart));   // by the start its cutoff is set from
            if (starts.Alone is { } alone && !starts.Kept) return new StartNowDelay(w, alone, starts.Beside);
        }
        return null;
    }

    /// <summary>How much head start one step of a run's priority is worth.</summary>
    public static readonly TimeSpan PriorityStep = TimeSpan.FromMinutes(5);
    public const int MaxPriority = 9;
    public const string PriorityLabel = "prio";

    /// <summary>A run's priority: set while it waits, else its <c>prio</c> label, else 0; bounded to ±<see cref="MaxPriority"/>.</summary>
    public static int PriorityOf(RunRecord r) =>
        Math.Clamp(r.Priority ?? (r.Labels is { } l && l.TryGetValue(PriorityLabel, out var v)
            && int.TryParse(v, System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out var n) ? n : 0),
            -MaxPriority, MaxPriority);

    /// <summary>True when <paramref name="a"/> joined the line before <paramref name="b"/>, as <see cref="Position"/> orders it.</summary>
    static bool JoinedBefore(RunRecord a, RunRecord b) =>
        LineTime(a) < LineTime(b) || (LineTime(a) == LineTime(b) && string.CompareOrdinal(a.Id, b.Id) < 0);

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
        // a service stays, whatever its earlier runs took: nothing predicts its end
        if (candidate.Service || candidate.Prediction is not { WallSeconds: > 0 } p) return null;
        if (StartEta(CostOf(blocker), admitted, outside, queue, now, out _, out var fits, waiter: blocker) is not { } eta) return null;
        if (onlyWhenItFits && !fits) return null;
        // a run admitted at fewer cores than predicted takes longer by as much (Stretch)
        return now + TimeSpan.FromSeconds(p.WallSeconds * Stretch(candidate)) <= eta;
    }

    /// <summary>Off only in a replay of the rule before it (tests/Tman.Replay).</summary>
    internal static bool PassBeside = true;

    /// <summary>
    /// How many times longer than predicted a capped run takes: 1 for an uncapped one. Over the work's uncapped CPU curve
    /// (<see cref="History.Prediction.CpuCurve"/>), the mean over its tenths of max(1, cores ÷ grant): a test phase near one core runs at
    /// its own speed under a cap above it, a build phase at eight runs four times as long under two (design §7 A4). Without a curve, the
    /// p90 peak cores ÷ grant, else predicted ÷ granted; never under 1. The grant is the one it started at (<see cref="RunRecord.CappedAtCores"/>):
    /// a grant raised later shortens what is left, and projecting the whole run by it would err early. Errs late (design P5).
    /// </summary>
    internal static double Stretch(RunRecord r)
    {
        if (r.CappedFromCores is not { } from || (r.CappedAtCores ?? r.AdmittedCores) is not { } granted || granted <= 0 || from <= granted) return 1;
        if (r.Prediction?.CpuCurve is { Length: > 0 } curve) return curve.Average(c => Math.Max(1, c / granted));
        if (r.Prediction is { PeakCores: > 0 } p) return Math.Max(1, p.PeakCores / granted);
        return from / granted;
    }

    /// <summary>
    /// The least share of its predicted cores a run is ever admitted at (<see cref="CapFloor"/>). Settable for the replay; production never
    /// changes it. Replayed over two runners' records (2026-12-20), a floor of one core alone or of a quarter capped 670-735 runs on the
    /// busier runner and made its CI jobs wait longer (p90 +34-50%); half capped 528 and held CI where it was. On the other runner every
    /// floor gave the same 45.
    /// </summary>
    internal static double CapFloorShare = 0.5;

    /// <summary>The fewest cores a run is ever admitted at, whatever its share (<see cref="CapFloor"/>). Settable for the replay.</summary>
    internal static double CapFloorCores = 1;

    /// <summary>
    /// The fewest cores a run predicted at <paramref name="predicted"/> cores is admitted at: <see cref="CapFloorShare"/> of them, and never under
    /// <see cref="CapFloorCores"/> (nor over <paramref name="predicted"/>). A sliver of a core would only stretch the run past its caller's
    /// patience while it holds its memory the whole time. Chosen by replay over two runners' lines of 2026-12-20 (CHANGELOG 0.28).
    /// </summary>
    internal static double CapFloor(double predicted) => Math.Min(predicted, Math.Max(CapFloorCores, CapFloorShare * predicted));

    /// <summary>The label by which a run says that it takes no fewer cores than it asked for: `--label cores=whole`.</summary>
    internal const string WholeCoresLabel = "cores";

    /// <summary>
    /// How much longer than it asked for a run's own time limits are, admitted at <paramref name="granted"/> of <paramref name="predicted"/>
    /// cores: the whole ratio, so that no run is ended for being as slow as its grant made it. Never less than <paramref name="before"/>, what an
    /// earlier start of the same run got: its limit counts the time of that start too.
    /// </summary>
    internal static double LimitStretch(double granted, double predicted, double? before) =>
        Math.Max(before ?? 1, granted > 0 ? Math.Max(1, predicted / granted) : 1);

    /// <summary>
    /// True when <paramref name="w"/> may be admitted at fewer cores than it asked for: finite work tman can hold to a CPU quota. A hold
    /// books work that runs elsewhere, an exclusive run starts whatever the budget, a service never ends (so its stretch is no plan), and a
    /// run joined to other queues or on the light lane is admitted by rules of their own. Nor one that says it takes no fewer cores: work
    /// whose result depends on its speed (a measurement, a test with tight times), by its label <see cref="WholeCoresLabel"/> or by its
    /// repository (`cpu-capped-not`).
    /// </summary>
    static bool Cappable(RunRecord w, NamedQueue queue) =>
        !(w.Labels is { } l && (l.TryGetValue(WholeCoresLabel, out var cores) && cores == "whole"
            || l.TryGetValue("repo", out var repo) && queue.NeverCapped?.Contains(repo) == true)) &&
        !w.Hold && !w.Exclusive && !w.Service && w.OnLightLane != true && w.AlsoQueues is not { Count: > 0 } && w.CappedFromCores is null;

    /// <summary>
    /// Waiter <paramref name="w"/> at the fewest cores <paramref name="queue"/> may start it at (<see cref="CapFloor"/>), or null when it starts
    /// only at what it asked for: CPU-capped admission is not on there (<see cref="NamedQueue.CapsCpu"/>), or it is never capped. The
    /// earliest it can start is its start at these cores, so whoever passes it may move neither that start nor the one at its full
    /// cores (<see cref="Admits"/>). Judged at its full cores alone, a run that fitted beside those took the cores it could have started on
    /// sooner. Model: tests/Statewalk/models/fewest-cores.kdl.
    /// </summary>
    internal static RunRecord? AtFewestCores(RunRecord w, NamedQueue queue) =>
        queue.CapsCpu && Cappable(w, queue) && CostOf(w).Cores is > 0 and var cores && CapFloor(cores) is var floor && floor < cores - 1e-9
            ? CappedAt(w, floor, cores) : null;

    /// <summary>
    /// CPU-capped admission: <paramref name="w"/>, which <see cref="Admits"/> keeps waiting at <paramref name="cost"/>, as it would be admitted
    /// at the cores that are free — the fewer of what it asked for and what the bookings (or, given <paramref name="roomFreeCores"/>, the
    /// measured room) leave — or null when it would not be. Its memory and slots are booked in full; it is admitted only when the rule
    /// admits it at those cores, so the line, the reservation, backfill-until and a starving waiter hold it exactly as they hold any run
    /// of that size, and a waiter ahead that drains the queue is passed only if it is projected to start no later, or the capped run to
    /// end first on its STRETCHED duration (the candidate carries <see cref="RunRecord.CappedFromCores"/>, so every projection reads it
    /// through <see cref="Stretch"/>). Never under <see cref="CapFloor"/>, never for a run that would fit at what it asked for.
    /// The candidate returned is a copy of <paramref name="w"/> as it would be admitted; nothing is written.
    /// </summary>
    internal static (RunRecord Candidate, AdmissionCost Cost)? CoreCapped(RunRecord w, NamedQueue queue, AdmissionCost cost,
        List<RunRecord> all, List<RunRecord> admitted, AdmissionCost? outside, MeasuredRoom? room, Func<RunRecord, RunRecord?, DateTime?>? bookedStart) =>
        (room is { } r ? CoreCapped(w, queue, cost, all, admitted, outside, r.FreeCores, r.Fits, r.Start) : null)
        ?? CoreCapped(w, queue, cost, all, admitted, outside, measuredStart: bookedStart);

    /// <summary>The measured room as a capped start is judged by it: its lasting cores (null: closed), what fits it, and when a waiter ahead would start in it (A10).</summary>
    internal readonly record struct MeasuredRoom(double? FreeCores, Func<RunRecord, AdmissionCost, bool, bool> Fits, Func<RunRecord, RunRecord?, DateTime?>? Start);

    /// <summary>The same by one of the two alone.</summary>
    internal static (RunRecord Candidate, AdmissionCost Cost)? CoreCapped(RunRecord w, NamedQueue queue, AdmissionCost cost,
        List<RunRecord> all, List<RunRecord> admitted, AdmissionCost? outside, double? roomFreeCores = null,
        Func<RunRecord, AdmissionCost, bool, bool>? measured = null, Func<RunRecord, RunRecord?, DateTime?>? measuredStart = null)
    {
        if (!Cappable(w, queue) || cost.Cores <= 0) return null;
        var free = FreeCores(queue, admitted, outside, w);
        if (roomFreeCores is { } room && room > free) free = room;
        // tenths of a core, rounded down: the quota is a share of a period, and a grant must never be more than was free
        var granted = Math.Floor(Math.Min(cost.Cores, free) * 10 + 1e-9) / 10;
        if (granted >= cost.Cores || granted < CapFloor(cost.Cores) - 1e-9) return null;
        var capped = CappedAt(w, granted, cost.Cores);
        var c = cost with { Cores = granted };
        return Admits(capped, queue, c, false, all, admitted, outside, measured, measuredStart) ? (capped, c) : null;
    }

    /// <summary>The cores the bookings leave in <paramref name="queue"/>: its budget less what each admitted run is charged and outside load.</summary>
    /// <summary>
    /// The capped runs of <paramref name="queue"/> to raise before anything new is admitted, and the cores to raise each to (design §5 I5):
    /// one that holds a counted slot another waiter wants, or any while a waiter drains the queue (the reservation's holder, one past
    /// backfill-until, or a starving one), takes the cores the bookings leave free, oldest admission first, toward its prediction and never
    /// past it. A grant never goes down. A slow run that others wait behind ends sooner; a cap that blocks nobody stays as it is.
    /// </summary>
    internal static List<(RunRecord Run, double Cores)> Uncaps(NamedQueue queue, List<RunRecord> all, List<RunRecord> admitted, AdmissionCost? outside)
    {
        var raised = new List<(RunRecord, double)>();
        var below = admitted.Where(r => r.CappedFromCores is { } f && r.AdmittedCores is { } g && g < f).OrderBy(r => r.AdmittedUtc).ToList();
        if (below.Count == 0) return raised;
        var now = Clock.UtcNow;
        var holder = ReservationHolder(queue.Name, all, now);
        var waiting = all.Where(o => o is { State: RunState.Queued, AdmittedUtc: null } && o.Queue == queue.Name).ToList();
        var drained = waiting.Any(o => o.Id == holder?.Id || (PastBackfill(o, queue, now) && DrainsForRuns(o) && !LapsedReserver(o, now)) || Starving(o));
        var slotWanted = queue.Slots is not null && waiting.Any(o => (o.AdmittedSlots ?? 0) > 0);
        var free = FreeCores(queue, admitted, outside);
        foreach (var r in below)
        {
            if (!(drained || slotWanted && (r.AdmittedSlots ?? 0) > 0)) continue;
            var to = Math.Floor(Math.Min(r.CappedFromCores!.Value, r.AdmittedCores!.Value + free) * 10 + 1e-9) / 10;
            if (to <= r.AdmittedCores.Value + 1e-9) continue;
            free -= to - r.AdmittedCores.Value;
            raised.Add((r, to));
        }
        return raised;
    }

    internal static double FreeCores(NamedQueue queue, List<RunRecord> admitted, AdmissionCost? outside, RunRecord? waiter = null)
    {
        var used = admitted.Sum(r => ChargeFor(waiter, r).Cores);
        // as FitsBesideOutside: outside load under the noise floor is none while nothing is admitted
        if (outside is { } o) used += admitted.Count == 0 && o.Cores < OutsideNoiseFloor.Cores ? 0 : o.Cores;
        return queue.Cores - used;
    }

    /// <summary><paramref name="w"/> as it is admitted at <paramref name="granted"/> of <paramref name="predicted"/> cores (never saved: a reading).</summary>
    internal static RunRecord CappedAt(RunRecord w, double granted, double predicted)
    {
        var copy = System.Text.Json.JsonSerializer.Deserialize(
            System.Text.Json.JsonSerializer.Serialize(w, RunRecordJsonContext.Default.RunRecord), RunRecordJsonContext.Default.RunRecord)!;
        (copy.AdmittedCores, copy.CappedAtCores, copy.CappedFromCores, copy.WouldYield) = (granted, granted, predicted, w.WouldYield);
        return copy;
    }

    /// <summary>
    /// True when <paramref name="head"/> is projected to start no later with <paramref name="candidate"/> admitted, taken to run for ever, than
    /// without it: it then fits beside the head, and may pass it however long it runs. There are two projections, the bookings' and, where
    /// measured admission is on, the measured room's (<paramref name="measuredStart"/>), and the head starts by either: the newcomer may
    /// move neither, so a measured room that closes later costs the head nothing. Runs that passed the head before
    /// (<see cref="PassedIt"/>) are taken to stay as well, or a later one would be let in on room an earlier one was only expected to free.
    /// False when the head's start cannot be projected. Before, only a run that would END first passed: on build3 (2026-12-20) 28 runs waited behind
    /// one of 7.9 GB with 4.8 GB free. Model: tests/Statewalk/models/backfill.kdl.
    /// </summary>
    internal static bool KeepsTheHeadsStart(RunRecord candidate, RunRecord head, List<RunRecord> admitted, AdmissionCost? outside,
        NamedQueue queue, DateTime now, Func<RunRecord, RunRecord?, DateTime?>? measuredStart) =>
        PassBeside && StartsOf(candidate, head, admitted, outside, queue, now, measuredStart).Kept;

    /// <summary>
    /// <paramref name="head"/>'s projected start as things are, its start with <paramref name="candidate"/> beside it for ever, and whether the second is
    /// no later by any projection there is (<see cref="KeepsTheHeadsStart"/>). No start at all: nothing is kept.
    /// </summary>
    static (DateTime? Alone, DateTime? Beside, bool Kept) StartsOf(RunRecord candidate, RunRecord head, List<RunRecord> admitted, AdmissionCost? outside,
        NamedQueue queue, DateTime now, Func<RunRecord, RunRecord?, DateTime?>? measuredStart)
    {
        DateTime? Booked(List<RunRecord> beside, bool starves = true) => StartEta(CostOf(head), beside, outside, queue, now, out _, out var fits, r => PassedIt(r, head, queue, now), head, starves) is { } eta && fits ? eta : null;
        static bool NoLater(DateTime? without, DateTime? with) => without is null || with <= without;
        var booked = Booked(admitted);
        var measured = measuredStart?.Invoke(head, null);
        // slots are never measured: a newcomer that takes one the head may need is judged by the bookings
        if (booked is null && (measured is null || CompetesForSlots(head, CostOf(candidate), queue))) return (null, null, false);
        // a hold is projected never to end; its labels say on which surface it takes its memory
        var stays = new RunRecord
        {
            Id = candidate.Id, Command = candidate.Command, Args = [], Hold = true, AdmittedUtc = now, Labels = candidate.Labels,
            AdmittedCores = candidate.AdmittedCores, AdmittedMemMb = candidate.AdmittedMemMb, AdmittedSlots = candidate.AdmittedSlots, Yields = Yielding.Is(candidate),
        };
        var (bookedBeside, measuredBeside) = (booked is null ? null : Booked([.. admitted, stays], Undrainable(candidate)), measured is null ? null : measuredStart!(head, candidate));
        return (booked ?? measured, booked is null ? measuredBeside : bookedBeside, NoLater(booked, bookedBeside) && NoLater(measured, measuredBeside));
    }

    /// <summary>True when <paramref name="run"/> was admitted while <paramref name="head"/> already waited past <c>backfill-until</c>.</summary>
    internal static bool PassedIt(RunRecord run, RunRecord head, NamedQueue queue, DateTime now) =>
        run.AdmittedUtc is { } at && PastBackfill(head, queue, now) && at >= now - (InLine(head, now) - BackfillUntil(queue));

    /// <summary>
    /// When an admitted run is predicted to end: its admission plus its median duration, or, once that has passed, plus its
    /// p90. A run with no history, or past its p90, is expected to take its age again (<see cref="Again"/>): taken as unknown, it
    /// let nobody pass a waiter behind it, however much was free (build3, 2026-12-20: 20 runs waited behind a 10 GB run, 28 cores
    /// idle, because a 4 GB run of no history stood in its way). A CI job's hold ends as its job has; other holds and services
    /// never (null). The time it was asked to hold nothing is no part of its age: its end moves on by as much.
    /// </summary>
    internal static DateTime? PredictedEnd(RunRecord r, DateTime now)
    {
        if (!Projected(r)) return null;
        if (r.AdmittedUtc is null) return null;
        var age = Measured.WorkedFor(r, now);
        var at = now - age;
        if (UnknownTakesItsAge && (r.Prediction is not { MedianWallSeconds: > 0 } || at + TimeSpan.FromSeconds(r.Prediction.WallSeconds) <= now))
            return now + Again(age);
        if (r.Prediction is not { MedianWallSeconds: > 0 } p) return null;
        // a run held to fewer cores than predicted is predicted to take longer by as much (Stretch)
        var stretch = Stretch(r);
        var median = at + TimeSpan.FromSeconds(p.MedianWallSeconds * stretch);
        if (median > now) return median;
        var late = at + TimeSpan.FromSeconds(p.WallSeconds * stretch);
        return late > now ? late : null;
    }

    /// <summary>
    /// When a waiter costing <paramref name="need"/> could start: now if it fits, else the predicted end of
    /// the admitted finite run after which it fits, ending them in predicted order. Holds, services and
    /// outside load are projected never to end. Null when a run it must wait for has no prediction, or
    /// when no finite run is in its way and it still does not fit.
    /// <paramref name="waitingOn"/> is the finite runs it waits for (all of them when the end is unknown);
    /// <paramref name="fits"/> says whether the projection saw it fit, rather than only run out of finite
    /// runs to end — in which case the ETA is the last of their ends, a floor under the real start.
    /// <paramref name="waiter"/> is the run it is asked for, where that decides what an idle run is charged (<see cref="ChargeFor"/>) and
    /// whether it is waited for: not by a hold or a service (<see cref="EndsFor"/>), and by a run that ends only for its memory or a slot, since the
    /// starvation rule starts that run beside idle ones. <paramref name="starves"/> false leaves that rule's own start out: a newcomer that ends
    /// stands in its way for as long as it runs (<see cref="KeepsTheHeadsStart"/>). Projected to end at its age again, days away, an idle server let every run with
    /// a history pass such a waiter, and the rule never came to start it.
    /// </summary>
    internal static DateTime? StartEta(AdmissionCost need, List<RunRecord> admitted, AdmissionCost? outside, NamedQueue queue,
        DateTime now, out List<RunRecord> waitingOn, out bool fits, Func<RunRecord, bool>? stays = null, RunRecord? waiter = null, bool starves = true)
    {
        var remaining = admitted.ToList();
        bool FitsBeside()
        {
            if (remaining.Count == 0)
                return outside is { } o ? FitsBesideOutside(need, o, queue) : Fits(need, [], queue);
            var costs = remaining.Select(r => ChargeFor(waiter, r)).ToList();
            if (outside is { } load) costs.Add(load with { Unbooked = true });
            return Fits(need, costs, queue);
        }
        waitingOn = [];
        fits = FitsBeside();
        if (fits) return now;
        var finite = admitted.Where(r => EndsFor(waiter, r, now) && stays?.Invoke(r) is not true)
            .Select(r => (Run: r, End: PredictedEnd(r, now), Idle: IdleRun(r, now)))
            .OrderBy(e => e.Idle).ThenBy(e => e.End ?? DateTime.MaxValue).ThenBy(e => e.Run.Id, StringComparer.Ordinal)
            .ToList();
        var last = now;
        foreach (var (run, end, idle) in finite)
        {
            if (idle && waiter is not null && StartsBesideIdle(waiter, remaining, queue))
            {
                fits = Starts();
                return waitingOn.Count == 0 && !fits ? null : last;
            }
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
        fits = Starts();
        return finite.Count == 0 && !fits ? null : last;

        // nothing that is left is projected to end, and it still does not fit: the starvation rule starts a run that drains the queue here
        bool Starts() => starves && waiter is not null && StarvationWillStart(waiter, remaining, queue, now);
    }

    /// <summary>A queue's reservation as the reports say it: who holds it, the runs it waits on, and when it could start.</summary>
    /// <param name="Behind">
    /// The run ahead of the holder in line that keeps it waiting though it would fit now; null when it waits for room. Its
    /// <paramref name="Eta"/> is then that run's: the holder cannot start before it, and may start later.
    /// </param>
    public sealed record ReservationInfo(RunRecord Holder, List<RunRecord> WaitingOn, DateTime? Eta, RunRecord? Behind = null);

    /// <summary>
    /// The reservation in <paramref name="queue"/> (the budget as admission judges it), or null when no
    /// run holds one. <paramref name="admitted"/> is the queue's admitted runs; null reads them from <paramref name="all"/>.
    /// </summary>
    internal static ReservationInfo? ReservationOf(NamedQueue queue, List<RunRecord> all, List<RunRecord>? admitted,
        AdmissionCost? outside, DateTime now)
    {
        if (ReservationHolder(queue.Name, all, now) is not { } holder) return null;
        admitted ??= AdmittedRuns(queue.Name, all);
        var eta = StartEta(CostOf(holder), admitted, outside, queue, now, out var on, out var fits, waiter: holder);
        // there is room for it and the rule still says no: somebody ahead in line is the reason, and "any moment" is not true
        if (fits && eta <= now && !Admits(holder, queue, CostOf(holder), holder.Exclusive, all, admitted, outside)
            && EarlierWaiters(holder, all).Where(o => !Yielding.LetsPass(o, holder)).OrderBy(o => LineTime(o)).ThenBy(o => o.Id, StringComparer.Ordinal).FirstOrDefault() is { } ahead)
        {
            eta = StartEta(CostOf(ahead), admitted, outside, queue, now, out on, out _, waiter: ahead);
            return new ReservationInfo(holder, on, eta, ahead);
        }
        return new ReservationInfo(holder, on, eta);
    }

    /// <summary>Whether <paramref name="info"/>'s reservation concerns <paramref name="self"/>: it holds it, or the holder is ahead of it in line. A holder drains
    /// for itself against later runs only, so a waiter ahead of it is not behind the reservation, however long the holder keeps it.</summary>
    internal static bool Concerns(ReservationInfo info, RunRecord self) =>
        info.Holder.Id == self.Id || JoinedBefore(info.Holder, self) && !Yielding.LetsPass(info.Holder, self);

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
        var on = info.Behind is { } head ? $"it would fit now, and waits behind {Who(head)}, which needs {head.AdmittedCores ?? 0:0.#} cores, {Canon.Mem(head.AdmittedMemMb ?? 0)}"
            : info.WaitingOn.Count == 0 ? "waiting for room beside holds and outside load"
            : $"waiting on {info.WaitingOn.Count} admitted run(s): " +
              string.Join(", ", info.WaitingOn.Take(4).Select(Who)) + (info.WaitingOn.Count > 4 ? ", ..." : "");
        return $"holding the reservation in '{queue}': draining, no later run starts ahead unless it ends first; " +
               $"{on}; {DescribeEta(info.Eta, now)} (lapses after {Canon.Duration(MaxReservationWait)})";
    }

    internal static List<RunRecord> EarlierWaiters(RunRecord run, IEnumerable<RunRecord> all)
    {
        var joined = LineTime(run);
        return all.Where(o =>
            o is { State: RunState.Queued, AdmittedUtc: null, QueuedUtc: not null }
            && o.Queue == run.Queue
            && LineTime(o) is var at && (at < joined || (at == joined && string.CompareOrdinal(o.Id, run.Id) < 0))
            && Look.Alive(o)).ToList();
    }

    /// <summary>The slot key a named queue's gate is claimed under, machine-wide.</summary>
    internal static string QueueKey(string queue) => "queue:" + queue;

    /// <summary>How often a named queue's waiter says where it stands.</summary>
    internal static TimeSpan QueueReportInterval = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Where <paramref name="run"/> stands in its named queue's line: 1 + the live waiters that
    /// joined before it, by join time and then id, so every reader agrees on the order. Null for a
    /// run not waiting in a named queue. A waiter whose tman died holds no place.
    /// </summary>
    public static int? Position(RunRecord run, IEnumerable<RunRecord> all)
    {
        if (run is not { State: RunState.Queued, AdmittedUtc: null, Queue: { } queue, QueuedUtc: not null }) return null;
        var joined = LineTime(run);
        return 1 + all.Count(o =>
            o is { State: RunState.Queued, AdmittedUtc: null, QueuedUtc: not null }
            && o.Queue == queue
            && LineTime(o) is var at && (at < joined || (at == joined && string.CompareOrdinal(o.Id, run.Id) < 0))
            && Look.Alive(o));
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
        record.StartedUtc = record.HeartbeatUtc = Clock.UtcNow;
        Store.Save(record);
        var since = Stopwatch.GetTimestamp();
        while (true)
        {
            // before every claim: a run told to stop must not be admitted on the way out
            if (Store.ReadKillRequest(record.Id) is { } requested)
                return EndQueued(record, requested, killRequested: true);
            if (ct.IsCancellationRequested)
                return EndQueued(record, Interrupt.Reason(CancelledReason));
            if (callerGone?.Invoke() is { } gone)
                return EndQueued(record, $"{CancelledReason}: {gone}");
            if (tryClaim() is { } slot) return slot;
            var elapsed = Stopwatch.GetElapsedTime(since);
            if (elapsed >= timeout)
                return EndQueued(record, $"queue timeout waiting for {waitingFor}", timedOutAfter: elapsed);
            waiting(elapsed);

            try { await Task.Delay(PollInterval, ct); }
            catch (OperationCanceledException) { continue; }
            record.HeartbeatUtc = Clock.UtcNow;
            Store.Save(record);
        }
    }

    static FileStream? EndQueued(RunRecord record, string reason, bool killRequested = false, TimeSpan? timedOutAfter = null)
    {
        Console.Error.WriteLine($"tman: {reason}");
        if (killRequested) record.EndOnKillRequest(reason);
        else if (timedOutAfter is { } waited) record.EndOnQueueTimeout(reason, waited);
        else record.EndCancelled(reason);
        record.HeartbeatUtc = Clock.UtcNow;
        // the save is a finished record, so Store.Save touches the queue event: a waiter leaving
        // the line frees a place for whoever was behind it
        Store.Save(record);
        return null;
    }
}
