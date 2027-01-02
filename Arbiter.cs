using System.Diagnostics;

namespace Tman;

/// <summary>
/// Admission for a whole queue's line, made by one process at a time — the arbiter — and written into
/// each admitted waiter's record, so a waiting run does nothing but wait.
/// <para>
/// WHY. Every waiter used to admit itself: on each wake (any admission event, or its ten-second
/// backstop) it took the queue's gate, reaped orphans and read the whole run store, and judged its
/// own place. On build3 (2026-12-12; 31 cores, 28 GB, 8 GB swap full) about 28 queued runs sat at
/// 51-81 MB RSS each, every one a store of ~4,300 records deserialized into its heap, and every
/// release woke all 28 to read the store again — 28 reads to admit one run, on a host whose memory
/// was the very thing the line was waiting for. A waiter's cost was proportional to the store, and
/// the line's to the store times its length.
/// </para>
/// <para>
/// THE SHAPE, and why this one. A queued run stays the process its caller started — `tman run`'s pid
/// is what fleet-run's lifeline signals and what `tman kill` and the sweep identify the waiter by, so
/// the waiter cannot hand itself to another process (re-exec keeps the pid on POSIX but not on
/// Windows, and buys nothing the lean wait below does not). What changes is who decides. A pass —
/// <see cref="Pass"/>, under the queue's gate — reads the store once and walks the line in order,
/// admitting every waiter that fits by the unchanged rule (<see cref="Admission.Admits"/>), and
/// leaves each one it did not admit a note of where it stands (<see cref="WaitNote"/>): its position,
/// the budget it was judged by, whose reservation it is behind. A waiter reads only its own record
/// to learn either. A pass is run:
/// <list type="bullet">
/// <item>by a run as it joins, in its own process: it has read the store for its cost already, and
/// a run that fits at once starts with no extra process;</item>
/// <item>after that, for an event or the backstop, by ONE waiter elected by a lock
/// (<see cref="ElectionPath"/>), which starts a short-lived `tman _arbitrate` process for it and
/// waits for it to exit, so the store is never read into a waiting run's heap. A wake that some pass
/// already covered (<see cref="Due"/>) starts nothing.</item>
/// </list>
/// No daemon: whichever tman is waiting is the arbiter's host, and when nothing waits there is nothing
/// to admit. An arbiter that dies mid-pass leaves the gate to the kernel and the line to the next
/// wake, as a waiter that died mid-attempt always did.
/// </para>
/// <para>
/// THE WRITE RULE. A waiter's record now has two writers, the waiter and the arbiter, so while it is
/// queued both write it only under the queue's gate, and the waiter re-reads it first
/// (<see cref="Adopt"/>): the arbiter writes admission and the note, the waiter its heartbeat and its
/// end. A waiter an older tman started admits itself and carries no <see cref="RunRecord.Arbitrated"/>;
/// the arbiter keeps its place in line and never writes it, so a mixed fleet during an upgrade never
/// has two processes deciding one run.
/// </para>
/// </summary>
public static class Arbiter
{
    /// <summary>The hidden command a waiter starts a pass with: `tman _arbitrate &lt;queue&gt;`.</summary>
    internal const string Command = "_arbitrate";

    /// <summary>The `_arbitrate` exit for a gate another pass held throughout; the waiter retries.</summary>
    const int ExitGateBusy = 3;

    /// <summary>
    /// How old the last pass may be before a waiter's wake runs another even though no event came: the
    /// backstop for what the store cannot announce — the starvation bound passing, a reservation
    /// lapsing, outside load falling, a runner killed by SIGKILL. Below the waiters' ten-second
    /// backstop so that one of them, whichever wakes first, finds it due.
    /// </summary>
    internal static TimeSpan PassEvery = TimeSpan.FromSeconds(5);

    /// <summary>How long a pass waits for the gate. A holder holds it for one reap and one store read.</summary>
    static readonly TimeSpan PassGateWait = TimeSpan.FromSeconds(2);

    /// <summary>
    /// How long a waiter waits for the gate to write its own record. Short: an end must not be held
    /// for long by a stuck holder (a queue-timeout is honoured to within about this), and a heartbeat
    /// that loses simply waits for the next report.
    /// </summary>
    static readonly TimeSpan OwnWriteGateWait = TimeSpan.FromMilliseconds(500);

    /// <summary>How long a waiter waits for its arbiter process before abandoning it to finish alone.</summary>
    static readonly TimeSpan PassBound = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Passes one wake may start: one for the event, and one for an event that landed during it (its
    /// own admission touch among them). Anything later is the next wake's.
    /// </summary>
    const int RoundsPerWake = 3;

    static readonly TimeSpan GateRetryPace = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// The argv a pass process is started with, or null to run the pass in this process. Settable so a
    /// test can stand in a host; production never changes it.
    /// </summary>
    internal static Func<string[]?> PassHost = DefaultPassHost;

    public enum Outcome { Done, GateBusy, NoDefinition, Failed }

    /// <summary>
    /// Where a waiter stands, as the last pass saw it. Written by the arbiter into a waiter's record so
    /// the waiter can say where it stands without reading anyone else's.
    /// </summary>
    public sealed record WaitNote
    {
        /// <summary>1 + the live waiters ahead of it (<see cref="Admission.Position"/>).</summary>
        public int? Position { get; set; }
        /// <summary>The cores the pass judged by: the queue's, cut to what the surface may book.</summary>
        public double? BudgetCores { get; set; }
        /// <summary>The memory the pass judged by, as <see cref="BudgetCores"/>.</summary>
        public long? BudgetMemMb { get; set; }
        /// <summary>The id of the run holding the queue's reservation, if one does.</summary>
        public string? ReservationHolder { get; set; }
        /// <summary>That reservation in the line's words, from this waiter's side.</summary>
        public string? Reservation { get; set; }
        /// <summary>Why the machine's state keeps it waiting, whatever room there is (<see cref="Watcher"/>); null when it does not.</summary>
        public string? Gate { get; set; }
        /// <summary>What the waiter says as it starts, when its admission needs saying (an exclusive run past the starvation bound).</summary>
        public string? Admitted { get; set; }
        /// <summary>The other queue that keeps it waiting, when its own queue has room for it and that one has not (`--also-queue`).</summary>
        public string? AlsoQueue { get; set; }
        /// <summary>What CPU-capped admission would have done, observing (`cpu-capped "observe"`); null when it would not have started it.</summary>
        public string? WouldCap { get; set; }
        /// <summary>What the machine's own memory account would have done, where it is only watched (<see cref="MachineMemory"/>).</summary>
        public string? WouldMachine { get; set; }
        /// <summary>The class of runs whose memory ceiling keeps it waiting (<see cref="RunClass"/>); its <see cref="Gate"/> says why.</summary>
        public string? Class { get; set; }

        /// <summary><paramref name="queue"/> with the budget this pass judged by.</summary>
        internal NamedQueue Judged(NamedQueue queue) =>
            queue with { Cores = BudgetCores ?? queue.Cores, MemMb = BudgetMemMb ?? queue.MemMb };
    }

    static string Stem(string gate) => RunKey.LockStem(gate);

    /// <summary>
    /// What a pass is for: a queue's own line (its gate), or, for waiters that also hold a slot elsewhere, that line together with the
    /// other queues' gates, which are taken in one fixed order. The election, the stamp of what the last pass saw and the due test are
    /// per such key, so a release in any of the queues makes the pass owed for the waiters that wait on all of them.
    /// </summary>
    internal static string PassKey(string queue, IReadOnlyList<string>? also)
    {
        var gate = Admission.QueueKey(queue);
        return also is { Count: > 0 } ? gate + "+" + string.Join("+", also.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)) : gate;
    }

    /// <summary>The gates a pass for <paramref name="queue"/> and <paramref name="also"/> holds, in the one order every pass takes them.</summary>
    internal static List<string> GatesOf(string queue, IReadOnlyList<string>? also) =>
        new[] { Admission.QueueKey(queue) }.Concat((also ?? []).Select(Admission.QueueKey)).Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal).ToList();

    /// <summary>The lock that elects the one waiter that starts a pass. Its holder only waits.</summary>
    static string ElectionPath(string gate) => Store.MarkerPath(Stem(gate) + "-arbiter.lock");

    /// <summary>What the last pass saw of the queue's event file and machine config when it began.</summary>
    static string ArbitratedPath(string gate) => Store.MarkerPath(Stem(gate) + "-gate.arb");

    /// <summary>
    /// What can change a queue's admissions, as one string: its event file (every admission, release
    /// and departure touches it) and the machine config's size and time (an edit can raise a budget).
    /// </summary>
    static string Stamp(string key)
    {
        var parts = new List<string>();
        foreach (var gate in key.Split('+'))
        {
            try
            {
                using var reader = new StreamReader(Store.OpenForRead(Store.QueueEventPath(gate)));
                parts.Add(reader.ReadToEnd());
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { parts.Add(""); }
        }
        // the machine config's files, drop-ins included: an edit of any of them can raise a budget or a class's ceiling
        return $"{string.Join(",", parts)}|{Config.MachineStamp()}";
    }

    /// <summary>
    /// True when a pass is owed: something changed since the last pass began, or it is older than
    /// <see cref="PassEvery"/>. Two small reads, so a wake that some pass already covered costs nothing.
    /// </summary>
    static bool Due(string gate)
    {
        var path = ArbitratedPath(gate);
        string seen;
        try
        {
            using var reader = new StreamReader(Store.OpenForRead(path));
            seen = reader.ReadToEnd();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return true; }
        if (seen != Stamp(gate)) return true;
        DateTime at;
        try { at = File.GetLastWriteTimeUtc(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return true; }
        return DateTime.UtcNow - at >= PassEvery;
    }

    static void MarkArbitrated(string gate, string stamp)
    {
        var path = ArbitratedPath(gate);
        try
        {
            var tmp = $"{path}.{Environment.ProcessId}-{Environment.CurrentManagedThreadId}.tmp";
            File.WriteAllText(tmp, stamp);
            StoreRename.Replace(tmp, path);
        }
        // a stamp that cannot be written only makes the next wake pass again
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>
    /// A waiter's wake: runs a pass for <paramref name="queue"/> when one is owed and no other waiter
    /// is already running one. Returns when this wake's passes are done — never having read the store
    /// itself unless no tman executable can be started for it (<see cref="PassHost"/>).
    /// </summary>
    /// <param name="force">Pass even when none is owed: a waiter's last look before its queue-timeout.</param>
    internal static async Task Request(string queue, CancellationToken ct, bool force = false, IReadOnlyList<string>? also = null)
    {
        var gate = PassKey(queue, also);
#if TMAN_STATEWALK_SEAMS
        // the driver makes every pass itself (`tman _arbitrate`), so it knows which process holds the gate
        if (Seams.Off("arbiter.request")) return;
#endif
        for (var round = 0; round < RoundsPerWake && !ct.IsCancellationRequested; round++)
        {
            if (!force && !Due(gate)) return;
            Outcome outcome;
            using (var elected = Store.TryClaimLock(ElectionPath(gate)))
            {
                // another waiter is passing for the line; an event that lands during its pass is its
                // to cover, since it checks again before it lets go
                if (elected is null) return;
                if (!force && !Due(gate)) return;
                force = false;
                outcome = await RunPass(queue, also, ct);
            }
            if (outcome == Outcome.GateBusy)
            {
                try { await Task.Delay(GateRetryPace, ct); }
                catch (OperationCanceledException) { return; }
            }
            else if (outcome != Outcome.Done) return;
        }
    }

    static string? s_saidFailure;

    internal static async Task<Outcome> RunPass(string queue, IReadOnlyList<string>? also, CancellationToken ct)
    {
        if (PassHost() is { } host)
        {
            var outcome = await StartPass(host, queue, also, ct);
            // a pass that failed because the program was replaced between the look and the start is made here after all: it may be the
            // waiter's last before its timeout
            if (outcome != Outcome.Failed || ct.IsCancellationRequested || PassHost() is not null) return outcome;
        }
        return InProcess(queue, () => Pass(queue, live: null, PassGateWait, also));
    }

    static async Task<Outcome> StartPass(string[] host, string queue, IReadOnlyList<string>? also, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = host[0],
            UseShellExecute = false,
            // its own pipes, never the waiter's: a pass that held the caller's stdout would keep an
            // ssh session (fleet-run's lifeline) open past the waiter, and Caller reads those ends
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var a in host.Skip(1)) psi.ArgumentList.Add(a);
        psi.ArgumentList.Add(Command);
        psi.ArgumentList.Add(queue);
        foreach (var other in also ?? []) psi.ArgumentList.Add(other);
        Process proc;
        try { proc = Process.Start(psi)!; }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException)
        {
            Say($"tman: cannot start an admission pass for queue '{queue}' ({e.Message}); waiting for the next wake");
            return Outcome.Failed;
        }
        using (proc)
        {
            proc.StandardInput.Close();
            var output = proc.StandardOutput.ReadToEndAsync(CancellationToken.None);
            var errors = proc.StandardError.ReadToEndAsync(CancellationToken.None);
            using var bound = CancellationTokenSource.CreateLinkedTokenSource(ct);
            bound.CancelAfter(PassBound);
            try
            {
                await proc.WaitForExitAsync(bound.Token);
                await Task.WhenAll(output, errors);
            }
            // cancelled (Ctrl+C): the pass finishes on its own, and the waiter goes to end itself.
            // Out of time: a pass stuck on a hung store is abandoned, and the next wake starts another
            catch (OperationCanceledException)
            {
                if (!ct.IsCancellationRequested)
                {
                    try { proc.Kill(entireProcessTree: true); }
                    catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                }
                return Outcome.Failed;
            }
            switch (proc.ExitCode)
            {
                case 0: return Outcome.Done;
                case ExitGateBusy: return Outcome.GateBusy;
                default:
                    // said once per distinct failure: a store the pass cannot write is the waiter's
                    // problem too, but a line per wake would bury the run's own output
                    var why = (await errors).Trim();
                    Say($"tman: the admission pass for queue '{queue}' failed (exit {proc.ExitCode})" +
                        (why.Length > 0 ? $": {why.ReplaceLineEndings(" ")}" : ""));
                    return Outcome.Failed;
            }
        }

    }

    /// <summary>
    /// A waiter's pass in its own process, which must cost it no more than one in another would: whatever goes wrong while the line is passed
    /// (another run's record that cannot be written) is said and tried again at the next wake, and does not end the waiter.
    /// </summary>
    internal static Outcome InProcess(string queue, Func<Outcome> pass)
    {
        try { return pass(); }
        catch (Exception e)
        {
            Say($"tman: the admission pass for queue '{queue}' failed: {e.Message.ReplaceLineEndings(" ")}");
            return Outcome.Failed;
        }
    }

    static void Say(string line)
    {
        if (line == s_saidFailure) return;
        s_saidFailure = line;
        Console.Error.WriteLine(line);
    }

    /// <summary>
    /// This executable, when it can be started as tman: the published apphost, or the JIT host running
    /// tman's own dll as its entry point (`dotnet tman.dll`, as the suite's out-of-process tests run
    /// it). Anything else — the test host this suite runs in — passes in process.
    /// <para>
    /// THE INVARIANT: a waiter's pass is made by the program the waiter is. Another tman may be at its path by now (an update, or the way
    /// back), or a file that is no program at all, and nothing says that one can make this waiter's pass; so a waiter whose file has been
    /// replaced passes in process, heap and all. Those are the few that wait across a swap, and one of them passes at a time.
    /// </para>
    /// </summary>
    static string[]? DefaultPassHost() => s_startedFrom is { } own && OwnProgram() is { } now && now.File == own.File && now.Stamp == own.Stamp ? now.Host : null;

    static (string[] Host, string File, (DateTime, long) Stamp)? s_startedFrom;

    /// <summary>Notes the file this process was started from, before anything can have replaced it (<see cref="DefaultPassHost"/>).</summary>
    internal static void NoteOwnProgram() => s_startedFrom = OwnProgram();

    static (string[] Host, string File, (DateTime, long) Stamp)? OwnProgram()
    {
        var path = Environment.ProcessPath;
        string[] host;
        if (Hook.IsProvenTmanExecutable(path)) host = [path!];
        else if (path is not null && System.Reflection.Assembly.GetEntryAssembly()?.GetName().Name == "tman")
            host = [path, Path.Combine(AppContext.BaseDirectory, "tman.dll")];
        else return null;
        try
        {
            var file = new FileInfo(host[^1]);
            return file.Exists ? (host, file.FullName, (file.LastWriteTimeUtc, file.Length)) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>`tman _arbitrate &lt;queue&gt;`: one pass, started by a waiter (<see cref="Request"/>).</summary>
    internal static int Cmd(string[] argv)
    {
        if (argv.Length < 1) throw new FormatException($"usage: tman {Command} <queue> [<also-queue>...]");
        // the waiter it was started for may be in a terminal's foreground group: its Ctrl+C is that
        // run's to answer, and a pass cut short by it would leave the line to the next backstop
        Console.CancelKeyPress += (_, e) => e.Cancel = true;
        return Pass(argv[0], live: null, PassGateWait, argv.Length > 1 ? argv[1..] : null) == Outcome.GateBusy ? ExitGateBusy : 0;
    }

    /// <summary>
    /// One pass over <paramref name="queueName"/>'s line under its gate: every waiter that fits is
    /// admitted, in line order, and every other is told where it stands. <paramref name="live"/> is the
    /// definition to judge by — a joining run's own reading — or null for the machine config's
    /// (<see cref="LiveQueue.ForArbiter"/>).
    /// </summary>
    internal static Outcome Pass(string queueName, LiveQueue? live, TimeSpan gateWait, IReadOnlyList<string>? also = null)
    {
        Interlocked.Increment(ref Admission.AttemptsForTest);
        // before the gate, since it reads process trees: a waiter blocked beside idle work must not need somebody to run a tman command for
        // that work to be seen idle, or to stay so (a reading is good for ten minutes)
        HoldUsage.SampleLive();
        var gate = Admission.QueueKey(queueName);
        var key = PassKey(queueName, also);
        // The gates of every queue this pass is for, in one fixed order, each with a bounded wait; one not got in time gives back every
        // gate already held and reports GateBusy. Nothing holds one queue while it waits for another beyond that bound, so two passes
        // for A+B and B+A cannot wait on each other, and the stamp below is not marked: the pass stays owed, and the waiter's next wake
        // (the retry pace, its event files, at the latest its backstop) tries again.
        var held = new List<FileStream>();
        try
        {
            foreach (var g in GatesOf(queueName, also))
            {
                if (Admission.ClaimGate(g, gateWait) is not { } got) return Outcome.GateBusy;
                held.Add(got);
            }
            return PassHeld(queueName, live, also, gate, key, gateWait);
        }
        finally
        {
            foreach (var h in held) h.Dispose();
        }
    }

    /// <summary>The lock a pass judges class members under, beside its queues' gates: members of one class may wait in several queues.</summary>
    internal const string ClassesGate = "classes";

    static Outcome PassHeld(string queueName, LiveQueue? live, IReadOnlyList<string>? also, string gate, string key, TimeSpan gateWait)
    {
        // read before the store: a change that lands after this read is one this pass may miss, and
        // its stamp then differs from what is marked below, so the next wake passes again
        var stamp = Stamp(key);
        live ??= LiveQueue.ForArbiter(queueName);
        if (live is null)
        {
            MarkArbitrated(key, stamp);
            return Outcome.NoDefinition;
        }
        // A class's members may wait in several queues, and each queue's pass holds only its own gates: two passes reading the store at
        // once could each admit a member into the same room under the ceiling. A pass whose line holds a member therefore passes under one
        // lock more, taken after the gates (in the one order every pass takes them, and nothing waits on a gate while holding it), so a
        // pass that reads the store has every admission of a member before it, in any queue. One not got in time is a busy gate. A pass
        // with no member in its line admits none, so it cannot change what a class holds and does not wait for the lock: taken for every
        // pass, it made every queue on a machine that declares a class wait on every other's pass. A member that joins after this look
        // is left to the pass its joining wakes (see the loop)
        // (a member, or work a member books: a run its hold or parent books is admitted into the booker's charge, member or not)
        var lockRecords = live.Classes.Count > 0 ? Store.LoadLive() : [];
        var classLockNeeded = lockRecords.Any(r =>
            r is { State: RunState.Queued, AdmittedUtc: null } && r.Queue == queueName && live.Classes.Any(c => c.Concerns(r, lockRecords)));
        using var classLock = classLockNeeded ? Admission.ClaimGate(ClassesGate, gateWait) : null;
        if (classLockNeeded && classLock is null) return Outcome.GateBusy;
        // A reap can wait on a dying process, so it comes before the lock the other surface waits for.
        Reaper.ReapOrphans(quiet: true);
        // On a machine that keeps one memory account over Windows and WSL (MachineMemory), the pass reads both stores and books under one
        // lock both surfaces share, so what one admits is on disk before the other reads. Taken last and held to the end of the pass;
        // nothing waits for another lock while holding it.
        using var machineGate = MachineGate.Claim(live.Physical, gateWait);
        if (machineGate.Busy) return Outcome.GateBusy;
        LiveQueue.RememberGood(queueName);
        using var linePriority = Admission.UsePassPriority(live.Priority);

        // live records only (Store.LoadLive): a pass runs on queue events for as long as anyone waits,
        // and finished runs are in the archive, where it never looks
        var all = Store.LoadLive();
        using var look = Look.Open();
        var queue = live.Queue;
        var admitted = Admission.AdmittedRuns(queueName, all);
        // the budget admission judges by is the queue's cut to what this surface may book now: the
        // user's reserve and the peer surface's bookings come off the machine (see Capacity)
        var surface = machineGate.Judge(live.Surface());
        var now = Clock.UtcNow;
        HoldUsage.JudgeOnce(all, now);
        // a surface that shares its machine says what its host is doing, for the peer that cannot see it
        if (surface.Physical is not null) HostLoad.Publish(all, now, surface.Peer?.Reachable ?? false);
        var effective = Capacity.Effective(queue, surface);
        // measured once, against what was admitted when the pass began: a run this pass admits has
        // not started, so the host does not show its load yet, and it is booked by its cost instead
        var host = Admission.MeasureHost();
        var outside = Admission.OutsideLoad(admitted, surface, host);
        // the user's own load inside their reserve: the budget already leaves it out, so the measured room does too
        var reserveLoad = Admission.ReserveLoad(admitted, surface, host);

        // the holder's reservation is stamped when it begins, under the gate, so the lapse is measured
        // from the moment it started draining the queue, not from a wait behind an earlier reserver.
        // Only an arbitrated waiter's: an older tman's waiter stamps its own
        var changed = new HashSet<RunRecord>();
        // what each class's admitted members are charged, in every queue, and taken from as this pass admits members (RunClass)
        // keyed by the class itself, not its name: a class declared in two files applies twice, each copy a ceiling of its own (Config)
        var classHeld = live.Classes.ToDictionary(c => c, c => c.HeldMb(all), ReferenceEqualityComparer.Instance);
        var classDrainAfter = Admission.BackfillUntil(queue);
        // the waiters their class holds, in every queue, found before any is judged: each is ahead of nobody outside its class (no
        // head-of-line blocking, RunClass), joint members this pass leaves to the joint pass included, and none holds the reservation.
        // Found only for the waiters this pass judged, a joint member stayed in the line a non-member behind it was judged by, and a held
        // reserver was stamped the holder. A charge only grows within a pass, so a waiter held here is held for the rest of it; the loop
        // adds those its own admissions hold
        var classBlocked = RunClass.HeldWaiters(live.Classes, all, c => classHeld[c], now, classDrainAfter);
        var unheld = classBlocked.Count == 0 ? all : all.Where(o => !classBlocked.Contains(o.Id)).ToList();
        if (Admission.ReservationHolder(queueName, unheld, now) is { Arbitrated: true, ReservedUtc: null } holder)
        {
            holder.ReservedUtc = now;
            changed.Add(holder);
        }

        var line = all
            .Where(r => r is { State: RunState.Queued, AdmittedUtc: null, QueuedUtc: not null }
                        && r.Queue == queueName && Look.Alive(r))
            .OrderBy(r => Admission.LineTime(r)).ThenBy(r => r.Id, StringComparer.Ordinal)
            .ToList();
        var any = false;
        var announced = false;
        var admittedJoint = new List<RunRecord>();
        var pressure = PressureState.Current(now);
        // the room the machine really has, taken from as this pass admits (Measured); off: none
        var (measuredMode, margin) = Measured.Settings();
        Yielding.Mark(all, measuredMode, pressure);
        var room = measuredMode == Config.Switch.Off ? null : Measured.RoomOf(effective, admitted, pressure, host, margin, now, reserveLoad);
        // observing, the would-start log takes from a room of its own, as `on` would have admitted: a waiter it only notes is
        // not admitted, so the room a real admission (start-now) is judged by must not lose what that waiter would have taken
        var shadow = measuredMode == Config.Switch.Observe ? Measured.RoomOf(effective, admitted, pressure, host, margin, now, reserveLoad) : null;
        if (room is not null) Measured.Sample(queueName, room, line.Count, now);
        var lightPrograms = LightPrograms();
        // CPU-capped admission (Admission.CoreCapped), where a CPU quota can hold the run to what it is granted
        var capping = Confinement.CanHoldCpuQuota ? CpuCapping(measuredMode) : Config.Switch.Off;
        effective = effective with { CapsCpu = capping == Config.Switch.On, NeverCapped = NeverCapped(), Slowed = pressure?.Slowed == true };
        // design §5 I5: a capped run that blocks a waiter takes the cores that have freed up before anything new is admitted; this
        // pass then judges every waiter against the raised booking. Written under the record lock; its runner takes the grant up
        // (RaisedGrant) and raises its quota. A heartbeat that lands first overwrites it, and the next pass raises it again: the booking
        // is never below the quota the runner holds, only, for a moment, above it
        foreach (var (run, to) in Admission.Uncaps(effective, all, admitted, outside))
        {
            var was = run.AdmittedCores;
            if (Store.ChangeIfStill(run.Id, d =>
                {
                    if (d is not { AdmittedUtc: not null, CappedFromCores: not null } || (d.AdmittedCores ?? 0) >= to) return false;
                    d.AdmittedCores = to;
                    return true;
                }) is null) continue;
            run.AdmittedCores = to;
            Measured.Log("uncapped", run, measuredMode, room, now, l =>
                (l["fromCores"], l["toCores"], l["predictedCores"]) = (was, to, run.CappedFromCores));
        }
        // the machine's account where it is only watched (machine-memory "observe"): what it would have said, beside what today's rule does
        var watching = surface.Machine is { Setting.Mode: Config.Switch.Observe };
        var hasWatched = watching;
        var watched = Watch(() => Capacity.OnTheMachine(effective, queue, surface, surface.Machine!));
        var watchedRoom = Watch(() => watched is null || room is null ? null : Measured.RoomOf(watched, admitted, pressure, host, margin, now, reserveLoad));
        // watching never decides, so a fault in it must not end the pass that does: the rest of the pass goes on without it
        T? Watch<T>(Func<T?> look)
        {
            if (!watching) return default;
            try { return look(); }
            catch (Exception e)
            {
                watching = false;
                Measured.Fault("machine-memory", e, now);
                return default;
            }
        }
        // what this pass started on the machine's memory: its free figure was read before
        long machineTaken = 0;
        // the room a CI job's hold needs to start past the core limit beside work that never ends (Admission.JobHoldStartsBeside): really
        // free, by this pass's readings, on the machine its work runs on. No reading there is no room. Also where measured admission or the
        // machine's account only watches: it can keep a start back, never make one
        effective = effective with { HoldsInFreeMemory = HoldsInFreeMemory };
        bool HoldsInFreeMemory(RunRecord hold) => HoldIsFree(hold, effective.Machine ?? watched?.Machine, machineTaken,
            () => room ?? Measured.RoomOf(effective, admitted, pressure, host, margin, now, reserveLoad));
        // A start past the bookings takes memory nobody booked, so it must fit what is free on the machine itself, whether the account decides or
        // only watches (scheduling.md §7, A10): the room measured here is this kernel's, and says nothing of the other surface's memory
        bool FreeOnTheMachine(Admission.AdmissionCost c, Admission.AdmissionCost? beside = null) =>
            MachineMemory.HoldsUnbooked(c, effective.Machine ?? watched?.Machine, !hasWatched || watched is not null, machineTaken, beside);
        // the waiters that drain the queue get their cutoff before any later run is judged against it. Recorded only (scheduling.md §17.1), so a
        // fault here costs the record and never the pass
        try
        {
            var reserving = Admission.ReservationHolder(queueName, unheld, now)?.Id;
            changed.UnionWith(Admission.StampCutoffs(line.Where(w => w.Arbitrated), reserving, admitted, outside, effective, now));
        }
        catch (Exception e) { Measured.Fault("cutoffs", e, now); }
        // the waiters this pass found held by nothing but room another line keeps, and that do not drain this queue
        var keptOut = new HashSet<string>(StringComparer.Ordinal);
        // Where the gates keep only some runs out (PressureState.KeepsOut), those they do are not ahead of the others: a CI job would wait for the
        // memory they wait for. Before each other they keep their place, but one there is no memory for lets smaller ones past until the line drains for it,
        // and work started inside an admitted run always: the memory it waits for may be that run's, which ends only once its own work has
        var givesWay = pressure?.KeepsOut is null ? [] : line.Where(pressure.Reaches).ToList();
        var noMemory = new HashSet<string>(StringComparer.Ordinal);
        var keepsTheRoom = givesWay.Count == 0 ? null : Admission.ReservationHolder(queueName, unheld, now)?.Id;
        HashSet<string> NotAheadOf(RunRecord w) => givesWay.Count == 0 ? []
            : pressure!.Reaches(w) ? [.. givesWay.Where(o => noMemory.Contains(o.Id) && (Admission.StartedInsideAnAdmittedHere(w, all) || o.Id != keepsTheRoom && !Admission.PastBackfill(o, effective, now))).Select(o => o.Id)]
            : [.. givesWay.Where(o => noMemory.Contains(o.Id) || pressure.Refusing(Admission.CostOf(o), all, now) is not null).Select(o => o.Id)];
        var marginAsked = false;
        foreach (var w in line)
        {
            room?.EndLoan();     // it was the last waiter's
            // an older tman's waiter admits itself, and a waiter told to stop must not start on the way out
            if (!w.Arbitrated || Store.ReadKillRequest(w.Id) is not null) continue;
            // A waiter that also books another queue is admitted only by a pass that holds that queue's gate as well (this one's key
            // names it); any other pass leaves it to that one, which its own waiter requests whenever either queue changes.
            var joint = w.AlsoQueues is { Count: > 0 };
            if (joint && !w.AlsoQueues!.All(a => also?.Contains(a.Name) == true)) continue;
            // a member that joined after this pass looked for one, so it holds no class lock: the pass its joining woke judges it
            if (classLock is null && live.Classes.Any(c => c.Concerns(w, all))) continue;
            // when its other queues last became free for it starts this queue's clocks for it (RunRecord.AlsoFreeUtc), stopped when they close again
            var working0 = w is { Hold: true, HeldRunning: true };
            var behindUs = NotAheadOf(w);
            var alsoBlock = joint && !working0 ? Admission.AlsoBlocker(w, behindUs.Count == 0 ? all : all.Where(o => !behindUs.Contains(o.Id))) : null;
            if (joint && alsoBlock is null && w.AlsoFreeUtc is null) { w.AlsoFreeUtc = now; changed.Add(w); }
            else if (joint && alsoBlock is not null && w.AlsoFreeUtc is not null) { Admission.LeaveLine(w, now); changed.Add(w); }
            // a class's ceiling holds a member whatever room the host has, and by every door (the line, the light lane, start-now, the
            // measured room); a hold of work already running is admitted as the queue admits it, since its work is there already
            var classBlock = live.Classes.Count == 0 || working0 ? null
                : RunClass.Blocker(w, live.Classes, all, c => classHeld[c], now, classDrainAfter);
            if (classBlock is not null) classBlocked.Add(w.Id);
            // the line as this waiter sees it: a run that waits only for another queue's slot is not ahead of it, nor is one its class holds
            var blockedIds = Admission.BlockedByAlsoQueue(all);
            var seen = blockedIds.Count == 0 && classBlocked.Count == 0 && behindUs.Count == 0 ? all
                : all.Where(o => o.Id == w.Id || !blockedIds.Contains(o.Id) && !classBlocked.Contains(o.Id) && !behindUs.Contains(o.Id)).ToList();
            var cost = Admission.CostOf(w);
            // a hold of work already running is not new work: refusing it would only hide load that is there
            var working = w is { Hold: true, HeldRunning: true };
            var shut = working || pressure?.Reaches(w) == false ? null : pressure?.Refusing(cost, all, now);
            // the memory free now decides last, for every door into the queue; the waiter keeps its place in the line meanwhile
            var memBlock = working ? null : MachineMemory.Block(cost, effective.Machine, machineTaken);
            // Room that the other surface, or another queue here, keeps for a waiter earlier in the line of the whole machine (INV-S2). The
            // waiter is judged as before and then again without that room, so every rule of its own line holds unchanged. The light lane
            // and start-now pass the draining waiters of their own queue, and this one as well
            var kept = working ? [] : machineGate.KeptFrom(w, queueName, all, now);
            var beyond = MachineGate.Less(effective, kept);
            // an admitted exclusive run holds the queue until it exits: neither way past the line (the light lane, start-now) starts
            // a run beside it; a hold may start, as the line lets it
            var behindExclusive = !w.Hold && Admission.ExclusiveHeld(queueName, all);
            // the light lane (LightLane): tiny control work starts past the line and the bookings, a few runs at a time, booked at no
            // more than the lane's size; the guard (shut), another queue's slot and an exclusive run still hold it
            var light = false;
            if (shut is null && alsoBlock is null && classBlock is null && memBlock is null && !behindExclusive && LightLane.Why(w, lightPrograms) is { } lightWhy && LightLane.Admitted(admitted) < LightLane.MaxConcurrent)
            {
                light = true;
                cost = LightLane.Cost(cost);
                (w.AdmittedCores, w.AdmittedMemMb, w.OnLightLane) = (cost.Cores, cost.MemMb, true);
                Measured.Log("light", w, measuredMode, room, now, l =>
                {
                    l["why"] = lightWhy;
                    l["waitedSeconds"] = Math.Round((now - w.QueuedUtc!.Value).TotalSeconds, 1);
                });
            }
            var real = Measured.CandidateCost(w, cost);
            var yields = Yielding.Is(w);
            var judged = shadow ?? room;
            // with one reserve for the growth of all, what gives way for memory starts by the bookings too only into memory that is there: the floor
            // no longer counts what a new run is to take. With no work running here that ends, it starts as ever, or it might never
            var givesWayHere = !working && pressure is { KeepsOut: not null } && pressure.Reaches(w);
            // the longest waiter there is no memory for may take half the margin, if its need is known, and nobody else in this pass, whether it does or not
            if (givesWayHere && !light && !marginAsked && shut is null && alsoBlock is null && classBlock is null && memBlock is null && room?.HasMemoryFor(real) == false)
            {
                marginAsked = true;
                if (Measured.NeedIsKnown(w, real)) room.Lend(real);
            }
            var noRoom = givesWayHere && !light && pressure!.GrowthReserve is not null && room?.HasMemoryFor(real) == false
                && admitted.Any(r => !Admission.Undrainable(r) && !Admission.IdleRun(r, now));
            // with no such reserve the bookings may still start it; while they do not, others do not wait behind it for a room that is shut to it alone
            if (noRoom || givesWayHere && room?.ClosedToGiving is not null) noMemory.Add(w.Id);
            // when a waiter ahead would fit that room, for the runs that may pass it (Admission.KeepsTheHeadsStart)
            Func<RunRecord, RunRecord?, DateTime?>? startOf = judged is null ? null : (head, beside) => Measured.StartEta(judged, head, beside, admitted, effective, now);
            var byMeasure = false;
            // `tman start-now`: past the line and the bookings, on the room the machine really has, whatever the measured switch says;
            // trouble (shut, a closed room), another queue's slot and an exclusive run still hold it
            var forced = false;
            // passing the line is all it asks for: an exclusive run still runs alone, so it waits for the finite runs admitted here
            // to end (past the starvation bound the line itself starts it beside them, and names them)
            var waitsToRunAlone = w.Exclusive && admitted.Any(r => !Admission.Undrainable(r));
            RunRecord? passedByUser = null;
            if (!light && !noRoom && w.StartNowUtc is not null && shut is null && alsoBlock is null && classBlock is null && memBlock is null && !behindExclusive && !waitsToRunAlone)
            {
                var r0 = room ?? Measured.RoomOf(effective, admitted, pressure, host, margin, now, reserveLoad);
                room ??= measuredMode == Config.Switch.Off ? null : r0;
                // by the cores that last, as any start past the bookings (A9)
                var past = !Admission.CoresFit(cost, Admission.Booked.Of(admitted.Select(a => Admission.ChargeFor(w, a))), effective);
                if (r0.For(w).Fits(real, past) && Admission.SlotsFit(cost, admitted.Sum(a => a.AdmittedSlots ?? 0), effective)
                    && Admission.MachineMemFits(cost, Admission.Booked.Of(admitted.Select(Admission.ChargeOf)), effective))
                {
                    forced = true;
                    // S6: past a protected waiter only on the window's grant (O4). Where no window key is installed nothing can prove that
                    // the user asked, so nothing is refused and the delay is recorded only. A waiter its class holds could not start now
                    // anyway, so it is not asked for. A fault in judging it refuses nothing: the request is the one thing known
                    Admission.StartNowDelay? asked = null;
                    try { asked = Admission.DelayedByStartNow(w, unheld, admitted, outside, effective, now, measuredMode == Config.Switch.On ? startOf : null); }
                    catch (Exception e) { Measured.Fault("start-now-limit", e, now); }
                    if (asked is { } delay)
                    {
                        forced = w.StartNowGranted == true || !WindowGrant.KeyInstalled();
                        LogDelay(!forced ? "start-now-refused" : w.StartNowGranted == true ? "start-now-over" : "start-now-would-refuse", w, delay, measuredMode, r0, now);
                        if (!forced)
                        {
                            // it keeps its place, and is judged as any other waiter from here on
                            (w.StartNowUtc, w.StartNowBy, w.StartNowRefused) = (null, null, DescribeDelay(delay, now));
                            changed.Add(w);
                        }
                        else if (w.StartNowGranted == true)
                        {
                            passedByUser = delay.Waiter;     // said on its record once the run has started
                        }
                    }
                    if (forced)
                    {
                        if (!ReferenceEquals(r0, room)) r0.Take(real, yields);
                        Measured.Log("start-now", w, measuredMode, r0, now, l =>
                        {
                            l["by"] = w.StartNowBy;
                            l["waitedSeconds"] = Math.Round((now - w.QueuedUtc!.Value).TotalSeconds, 1);
                        });
                    }
                }
            }
            // asked before the real judgement, whose note of a pass past a drainer (Admission.TakePassNote) must be the last one written
            bool? machineSays = watched is null || working || light || forced || shut is not null || alsoBlock is not null || classBlock is not null
                || behindExclusive ? null : Watch<bool?>(() => MachineWouldStart(watched, watchedRoom));
            bool MachineWouldStart(NamedQueue machine, Measured.Room? open)
            {
                if (MachineMemory.Block(cost, machine.Machine, machineTaken) is not null) return false;
                return new LineView(machine, seen, admitted, outside)
                {
                    Room = open, RoomAdmits = measuredMode == Config.Switch.On,
                    StartInRoom = open is null ? null : (head, beside) => Measured.StartEta(open, head, beside, admitted, machine, now),
                }.Decide(w, cost).Door != Door.None;
            }
            // A waiter ahead that only another line's kept room holds would start in every other respect, so judged without that room it would
            // hold everyone behind it, however small. It is left out there; judged with the kept room taken off it has its place as any
            // waiter that does not fit. One that drains the queue keeps its place in both: nothing says when the kept room comes back
            var ahead = kept.Count == 0 || keptOut.Count == 0 ? seen : seen.Where(o => o.Id == w.Id || !keptOut.Contains(o.Id)).ToList();
            LineView ViewOf(NamedQueue here, NamedQueue past) => new(here, seen, admitted, outside)
            {
                Room = judged, StartInRoom = startOf, FreeOnTheMachine = FreeOnTheMachine,
                RoomAdmits = measuredMode == Config.Switch.On && !(givesWayHere && judged?.ClosedToGiving is not null),
                Kept = kept.Count == 0 ? null : new(past, kept.Sum(k => k.Cores), c => MachineMemory.Block(c, past.Machine, machineTaken) is null, ahead),
            };
            var view = ViewOf(effective, beyond);
            // past the line, or kept out before any room is asked for: nothing is left to decide
            var open = shut is null && alsoBlock is null && classBlock is null && memBlock is null && !noRoom;
            var judgedByLine = open && !light && !forced;
            _ = Admission.TakeRefusedFor();
            var decision = !judgedByLine ? default : view.Decide(w, cost, fewerCores: !behindExclusive && capping != Config.Switch.Off);
            // whom the cutoff alone keeps back (`pass-cutoff "on"`): refused here, and started by the same line without it
            var cutoffHolder = judgedByLine && effective.CutoffActs && decision.Door == Door.None && Admission.TakeRefusedFor() is { CutoffSeconds: not null } keeper
                && ViewOf(effective with { CutoffActs = false }, beyond with { CutoffActs = false }).Decide(w, cost, fewerCores: !behindExclusive && capping == Config.Switch.On).Door != Door.None
                ? keeper : null;
            // the bookings keep it waiting and the room the machine really has would not: on, it starts; observing, it is logged once
            byMeasure = decision.Door == Door.Room;
            if (decision.RoomWould && shadow is not null)   // null: the room was open, but not to work that gives way
            {
                shadow.Take(real, yields);
                if (w.MeasuredSinceUtc is null)
                {
                    w.MeasuredSinceUtc = now;
                    changed.Add(w);
                    Measured.Log("would-start", w, measuredMode, shadow, now);
                }
            }
            var admit = open && (light || forced || decision.Door is Door.Bookings or Door.Room);
            // the bookings keep it waiting, its memory fits and only cores are short: on, it starts at the cores that are free, held to
            // them; observing, it is logged once. The rule judges it at those cores, so the line and every reservation hold it as before
            string? wouldCap = null;
            double? cappedFrom = null;
            if (decision.Door == Door.FewerCores)
            {
                if (capping == Config.Switch.On)
                {
                    (cappedFrom, cost, real, admit) = (cost.Cores, decision.Cost, decision.Takes, true);
                    (w.AdmittedCores, w.CappedAtCores, w.CappedFromCores) = (cost.Cores, cost.Cores, cappedFrom);
                    w.LimitStretch = Admission.LimitStretch(cost.Cores, cappedFrom!.Value, w.LimitStretch);
                }
                else
                {
                    wouldCap = $"would start at {decision.Cost.Cores:0.#} of its {cost.Cores:0.#} cores, held to them (cpu-capped \"observe\")";
                    if (w.Waiting?.WouldCap is null)
                        Measured.Log("would-cap", w, measuredMode, room, now, l => (l["grantedCores"], l["predictedCores"]) = (decision.Cost.Cores, cost.Cores));
                }
            }
            if (cutoffHolder is not null && w.CutoffHeldUtc is null)
            {
                w.CutoffHeldUtc = now;
                changed.Add(w);
                Measured.Log("cutoff-held", w, measuredMode, room, now, l =>
                {
                    (l["behind"], l["behindName"], l["behindCutoffSeconds"]) = (cutoffHolder.Id, cutoffHolder.Name, cutoffHolder.CutoffSeconds);
                    l["behindInLineSeconds"] = Math.Round(Admission.InLine(cutoffHolder, now).TotalSeconds, 1);
                });
            }
            else if (cutoffHolder is null && w.CutoffHeldUtc is { } heldSince)
            {
                w.CutoffHeldUtc = null;
                changed.Add(w);
                Measured.Log("cutoff-let-go", w, measuredMode, room, now, l => (l["heldSeconds"], l["starts"]) = (Math.Round((now - heldSince).TotalSeconds, 1), admit));
            }
            var passWhy = forced ? "start-now" : light ? "a light run" : Admission.PassWhy;
            string? wouldMachine = null;
            if (machineSays is { } says && says != admit)
            {
                var account = watched!.Machine!;
                // the free figure is in the log only: it moves with every pass, and each change of the note is a write of the record
                if (!admit) wouldMachine = "would start by this machine's own memory (machine-memory \"observe\")";
                // a waiter that would start is told once; one that would wait starts now, which happens once
                if (admit || w.Waiting?.WouldMachine is null) Watch<object>(() =>
                {
                    Measured.Log(admit ? "machine-would-wait" : "machine-would-start", w, measuredMode, room, now, l =>
                    {
                        (l["machineFreeMb"], l["machineTakenMb"], l["machineAccountMb"], l["machineCores"]) =
                            (account.FreeMb, machineTaken, account.MemMb, account.Cores);
                        (l["machineUnreadable"], l["onPeer"], l["cores"], l["memMb"]) = (account.Unreadable, cost.OnPeer, cost.Cores, cost.MemMb);
                        l["why"] = admit ? MachineMemory.Block(cost, account, machineTaken) ?? "the bookings on both surfaces together do not leave its room" : null;
                    });
                    return null;
                });
            }
            // written before the admission is: the other surface may otherwise judge by a reading that lacks it
            if (admit && !working)
                if (machineGate.Announce(now)) announced = true;
                else (admit, memBlock) = (false, "waiting for this machine's memory figures: the lock Windows and WSL share could not be written");
            if (admit)
            {
                // the projection a pass past a drainer relied on, kept to be judged when both have run (scheduling.md §13, E4)
                var pass = Admission.TakePassNote();
                if (forced || light) pass = null;
                // S1 and S2, recorded only: whom they would have held back. Asked while the room is still as it was judged
                if (!working && !forced && !light)
                    try
                    {
                        if (Admission.HeldByLimits(() => view.ByBookings(w, cost) || byMeasure && view.ByRoom(w, cost)) is { } limited)
                            Measured.Log("pass-would-wait", w, measuredMode, room, now, l =>
                            {
                                (l["limits"], l["behind"], l["behindName"]) = (limited.Limits, limited.Waiter.Id, limited.Waiter.Name);
                                l["behindInLineSeconds"] = Math.Round(Admission.InLine(limited.Waiter, now).TotalSeconds, 1);
                                l["behindCutoffSeconds"] = limited.Waiter.CutoffSeconds;
                                l["waitedSeconds"] = Math.Round((now - w.QueuedUtc!.Value).TotalSeconds, 1);
                            });
                    }
                    catch (Exception e) { Measured.Fault("pass-limits", e, now); }
                // every start that goes before earlier waiters says before whom and by which rule: read afterwards, it is the only word on why one
                // waited. Asked before the admission changes the line, written once it is saved
                List<RunRecord> passed = working ? [] : [.. Admission.EarlierWaiters(w, seen).OrderBy(o => Admission.LineTime(o)).ThenBy(o => o.Id, StringComparer.Ordinal)];
                // how late a waiter that drained the queue starts: against the start first projected when a run passed it, and its cutoff
                if (w.CutoffSeconds is not null || w.ProjectedStartUtc is not null)
                    Measured.Log("drainer-started", w, measuredMode, room, now, l =>
                    {
                        l["waitedSeconds"] = Math.Round((now - w.QueuedUtc!.Value).TotalSeconds, 1);
                        l["lateSeconds"] = w.ProjectedStartUtc is { } first ? Math.Round((now - first).TotalSeconds, 1) : null;
                        l["pastCutoffSeconds"] = w.CutoffSeconds is { } cutoff ? Math.Round(Admission.InLine(w, now).TotalSeconds - cutoff, 1) : null;
                    });
                if (cappedFrom is { } from)
                    Measured.Log("capped", w, measuredMode, room, now, l =>
                    {
                        (l["grantedCores"], l["predictedCores"]) = (w.AdmittedCores, from);
                        l["waitedSeconds"] = Math.Round((now - w.QueuedUtc!.Value).TotalSeconds, 1);
                    });
                room?.Take(real, yields);
                shadow?.Take(real, yields);
                watchedRoom?.Take(real, yields);
                if (byMeasure) w.MeasuredSinceUtc ??= now;
                if (w.MeasuredSinceUtc is { } since && !forced && !light)
                    Measured.Log(byMeasure ? "started" : "admitted", w, measuredMode, room, now, l =>
                    {
                        l["waitedSeconds"] = Math.Round((now - w.QueuedUtc!.Value).TotalSeconds, 1);
                        l["soonerSeconds"] = Math.Round((now - since).TotalSeconds, 1);
                    });
                if (!working && pressure?.Reaches(w) != false && pressure?.Refusing(cost, all, now, enforced: false) is { } would)
                    Watcher.Log(would == pressure.Floor ? "floor" : "pressure", "would have waited", would.Describe(), false, pressure, now, w);
                var beside = w.Exclusive ? admitted.Where(r => !Admission.Undrainable(r)).ToList() : new List<RunRecord>();
                w.Passed = pass;
                if (pass is not null && seen.FirstOrDefault(o => o.Id == pass.Drainer) is { ProjectedStartUtc: null } drainer && pass.DrainerStartUtc is { } projected)
                {
                    drainer.ProjectedStartUtc = projected;
                    changed.Add(drainer);
                }
                // once, here: the run gets its CPU weight as it starts
                w.Yields = yields ? true : null;
                w.AdmittedUtc = now;
                // the wait is stamped in the same save that admits the run, so every door that claims
                // an admission — a run, a hold — records it in the write that books the cost
                w.QueuedSeconds = (now - w.QueuedUtc!.Value).TotalSeconds;
                w.WaitingForOutside = null;
                w.WaitReason = null;
                w.HeartbeatUtc = now;
                w.Waiting = new WaitNote
                {
                    BudgetCores = effective.Cores,
                    BudgetMemMb = effective.MemMb,
                    Admitted = cappedFrom is { } predicted0
                        ? $"tman: admitted at {w.AdmittedCores:0.#} of its predicted {predicted0:0.#} cores, the cores free in '{queueName}' now; held to them, " +
                          $"so it may take up to {Admission.Stretch(w):0.#}x as long, and its max-time and stall limits are {w.LimitStretch ?? 1:0.#}x as long (scheduler {{ cpu-capped \"off\" }} turns this off)"
                        : beside.Count == 0 ? null :
                        $"tman: exclusive run waited past the starvation bound ({Canon.Duration(Admission.StarvationBound)}) in queue " +
                        $"'{queueName}'; starting beside {beside.Count} admitted run(s) that did not end: " +
                        string.Join(", ", beside.Select(r => $"{r.Name ?? Path.GetFileName(r.Command)} ({r.Id})")),
                };
#if TMAN_STATEWALK_SEAMS
                // admitted on what this pass read; the waiter may leave the line before the write below
                Seams.Pause("arbiter.admit");
#endif
                changed.Remove(w);
                // only a waiter still waiting: one that left the line since the store was read (a kill, its
                // queue-timeout, its caller gone) wrote its end while this pass held the gate, and an admission
                // saved over that end brought a finished run back as admitted, booking a slot for a runner
                // that had exited until a sweep ended it again, with its kill request gone
                if (!Store.SaveIfStill(w, StillWaiting)) continue;
                if (passed.Count > 0)
                    try
                    {
                        Measured.Log("passed", w, measuredMode, null, now, l =>
                        {
                            (l["why"], l["behind"], l["behindName"], l["behindCount"]) = (passWhy, passed[0].Id, passed[0].Name, passed.Count);
                            (l["behindCores"], l["behindMemMb"]) = (passed[0].AdmittedCores, passed[0].AdmittedMemMb);
                            l["behindInLineSeconds"] = Math.Round(Admission.InLine(passed[0], now).TotalSeconds, 1);
                            l["behindNote"] = passed[0].Waiting?.Gate;
                            l["drainer"] = pass?.Drainer;   // the waiter the reason speaks of, where that is not the first
                        });
                    }
                    catch (Exception e) { Measured.Fault("passed", e, now); }
                if (passedByUser is not null)
                {
                    passedByUser.PassedByUser = w.Id;
                    changed.Add(passedByUser);
                }
                // admitted in every queue it books, in this one write: from here an older tman reads it as it reads any run
                if (joint) admittedJoint.Add(w);   // saved as an ordinary run: the schema follows the state in Store.Save
                // the rest of the line is judged beside it, as the next waiter's attempt used to be
                admitted.Add(w);
                if (cost.OnPeer || (effective.Machine ?? watched?.Machine)?.CountsAll == true) machineTaken += cost.MemMb;
                // re-read whole: a booked run's admission can raise its booker's charge (RunClass.HeldMb), and it may belong to no class itself.
                // O(n²) in the live records per class: HeldMb asks BookedBy of each, and a label check scans the records (the parent walk is
                // indexed by id and each run's answer kept, so a chain is walked once per reading); fine at the tens to hundreds a machine holds
                foreach (var c in live.Classes) classHeld[c] = c.HeldMb(all);
                any = true;
                continue;
            }

            // said only when outside load is the whole reason: the same run would start on a quiet host
            var blocked = classBlock is null && admitted.Count == 0 && outside is not null && Admission.Admits(w, effective, cost, w.Exclusive, seen, admitted, null)
                ? outside : null;
            // the reservation as the line has it: a waiter its class holds does not hold it (C3), so it is neither named nor waited for
            var reservation = Admission.ReservationOf(effective, classBlocked.Count == 0 ? all : all.Where(o => !classBlocked.Contains(o.Id)).ToList(),
                admitted, outside, now);
            if (reservation is not null && !Admission.Concerns(reservation, w)) reservation = null;
            var keptHere = open && memBlock is null && view.OnlyKeptRoomHolds(w, cost);   // memBlock: the announcement may have failed since
            if (keptHere && Admission.ReservationHolder(queueName, seen, now)?.Id != w.Id && !Admission.PastBackfill(w, effective, now)) keptOut.Add(w.Id);
            // an exclusive run starts whatever the budget and the other surface book, except past the memory of the machine's one account. The runs
            // here it waits for anyway, so it is judged beside what does not end
            var besideIt = (w.Exclusive ? admitted.Where(Admission.Undrainable) : admitted).Select(Admission.ChargeOf).ToList();
            var heldByPeer = w.Exclusive && Admission.MachineMemFits(cost, Admission.Booked.Of(besideIt), effective) ? null
                : Capacity.HeldByPeer(cost, besideIt, effective, queue, surface);
            // a starving run that only the limit on starts past the cores still keeps here (A9)
            var starvesPastTheCores = !w.Exclusive && Admission.Starving(w) && admitted.All(Admission.Undrainable) && Admission.Position(w, seen) is 1
                ? Admission.StarvesPastTheCores(w, admitted.Select(r => Admission.ChargeFor(w, r)), effective, now) : null;
            // a starving CI hold beside nothing but work that never ends, kept back by the memory really free (S3b)
            if (starvesPastTheCores is null && Admission.IsJobHold(w) && Admission.Starving(w) && admitted.Count > 0 && admitted.All(Admission.NeverEnds) && !HoldsInFreeMemory(w))
                starvesPastTheCores = "only work that never ends is admitted here, so it could start past the core limit; the memory really free now, less the reserve, does not hold it";
            var note = new WaitNote
            {
                Position = Admission.Position(w, seen),
                AlsoQueue = alsoBlock,
                WouldCap = wouldCap,
                WouldMachine = wouldMachine,
                Class = shut is null ? classBlock?.Class.Name : null,
                BudgetCores = effective.Cores,
                BudgetMemMb = effective.MemMb,
                ReservationHolder = reservation?.Holder.Id,
                Gate = shut is not null ? $"nothing new starts here now: {shut.Describe()}"
                    : noRoom ? $"the machine has no memory for it now: {room!.ClosedToGiving ?? "what is free is kept for the growth of running work"}"
                    : classBlock is { } held ? held.Why
                    : memBlock is not null ? memBlock
                    : keptHere ? MachineGate.Describe(kept)
                    : w.StartNowUtc is not null && behindExclusive ? "asked to start now; an exclusive run holds the queue until it exits"
                    : w.StartNowUtc is not null && waitsToRunAlone ? "asked to start now; it runs alone (--exclusive), so it waits for the runs admitted here to end"
                    : heldByPeer is not null ? (w.StartNowUtc is null ? "" : "asked to start now, which does not pass it; ") + heldByPeer
                    : w.StartNowUtc is not null ? $"asked to start now; the room the machine really has does not fit it yet: {(room ?? Measured.RoomOf(effective, admitted, pressure, host, margin, now, reserveLoad)).Describe()}"
                    : starvesPastTheCores ?? w.StartNowRefused,
                Reservation = reservation is null ? null : Admission.DescribeReservation(reservation, w, queueName, now),
            };
            if (blocked == w.WaitingForOutside && note == w.Waiting && !changed.Contains(w)) continue;
            w.WaitingForOutside = blocked;
            w.Waiting = note;
            w.HeartbeatUtc = now;
            Store.SaveIfStill(w, StillWaiting);
            changed.Remove(w);
        }
        foreach (var r in changed) Store.SaveIfStill(r, StillWaiting);
        if (machineGate.Held) machineGate.Reserve(KeepOf(), queueName, now);
        // under the lock both surfaces share, the reading the other one judges by must carry this pass's admissions before the lock goes: an
        // announced admission that did not happen too (its waiter left the line), or the other surface waits for a reading newer than it
        if ((any || announced) && machineGate.Held && surface.Physical is not null) HostLoad.Publish(all, Clock.UtcNow, surface.Peer?.Reachable ?? false);
        // an admission changes the admitted set, which can free a gap or a turn for another waiter,
        // and it is what wakes the waiter that was admitted
        if (any) Store.TouchQueue(gate);
        foreach (var also2 in admittedJoint.SelectMany(r => r.AlsoQueues!).Select(a => a.Name).Distinct(StringComparer.Ordinal)) Store.TouchQueue(Admission.QueueKey(also2));
        MarkArbitrated(key, stamp);
        return Outcome.Done;

        // the first waiter that drains this queue and that ending work will let start; one the user's own programs keep out keeps nothing, nor does
        // one that yields: the other line cannot tell for whom the room is kept
        MachineGate.Keep? KeepOf()
        {
            var alsoBlocked = Admission.BlockedByAlsoQueue(all);
            var reserver = Admission.ReservationHolder(queueName, all.Where(o => !classBlocked.Contains(o.Id)).ToList(), now)?.Id;
            var first = line.FirstOrDefault(w => w is { AdmittedUtc: null, Arbitrated: true } && w is not { Hold: true, HeldRunning: true }
                && !classBlocked.Contains(w.Id) && !alsoBlocked.Contains(w.Id) && Store.ReadKillRequest(w.Id) is null
                && !Yielding.Is(w) && (w.Id == reserver || Admission.PastBackfill(w, queue, now))
                && Admission.StartReachable(w, effective, admitted, outside));
            if (first is null) return null;
            var need = Admission.CostOf(first);
            return new(now, Admission.LineTime(first), need.Cores, need.OnPeer || effective.Machine?.CountsAll == true ? need.MemMb : 0,
                !Admission.DrainsForRuns(first) && first.Id != reserver, first.Id, queueName);
        }
    }

    /// <summary>
    /// The machine config's cpu-capped switch; unset, <c>on</c> where measured admission is on and <c>observe</c> elsewhere (design §17: on a
    /// machine whose record the replay does not reproduce, the cap is watched before it acts). Off when the file cannot be read, which
    /// never stops a pass.
    /// </summary>
    internal static Config.Switch CpuCapping(Config.Switch measured)
    {
        try { return Config.MachineSwitches().CpuCapped ?? (measured == Config.Switch.On ? Config.Switch.On : Config.Switch.Observe); }
        catch (Exception e) when (e is FormatException or IOException or UnauthorizedAccessException) { return Config.Switch.Off; }
    }

    /// <summary>The repositories whose runs are never capped (`cpu-capped-not`); none when the file cannot be read: then nothing is capped at all (<see cref="CpuCapping"/>).</summary>
    internal static IReadOnlySet<string>? NeverCapped()
    {
        try { return Config.MachineSwitches().NeverCapped; }
        catch (Exception e) when (e is FormatException or IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// The grant a capped run's runner takes up from <paramref name="disk"/>, which a pass may have raised (<see cref="Admission.Uncaps"/>):
    /// only a higher one, never a lower; null for an uncapped run or no change.
    /// </summary>
    internal static double? RaisedGrant(RunRecord mine, RunRecord disk) =>
        mine.CappedFromCores is { } from && disk.CappedFromCores is not null && disk.AdmittedCores is { } raised
        && raised > (mine.AdmittedCores ?? 0) + 1e-9 ? Math.Min(raised, from) : null;

    /// <summary>The machine config's light programs (<see cref="LightLane"/>); none when the file cannot be read, which never stops a pass.</summary>
    internal static IReadOnlySet<string>? LightPrograms()
    {
        try { return Config.MachineSwitches().Light; }
        catch (Exception e) when (e is FormatException or IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>What a `start-now` would do to the protected waiter it delays, for the caller, the wait note and the record.</summary>
    internal static string DescribeDelay(Admission.StartNowDelay d, DateTime now) =>
        $"start-now refused: it would delay {d.Waiter.Name ?? d.Waiter.Id} ({d.Waiter.Id}), which has waited {Canon.Duration(Whole(now - d.Waiter.QueuedUtc!.Value))}"
        + $" and is expected to start in {Canon.Duration(Whole(d.StartUtc - now))}";

    static TimeSpan Whole(TimeSpan d) => TimeSpan.FromSeconds(Math.Max(0, Math.Round(d.TotalSeconds)));

    internal static void LogDelay(string what, RunRecord w, Admission.StartNowDelay delay, Config.Switch mode, Measured.Room? room, DateTime now) =>
        Measured.Log(what, w, mode, room, now, l =>
        {
            (l["by"], l["delays"], l["delaysName"]) = (w.StartNowBy, delay.Waiter.Id, delay.Waiter.Name);
            l["delaysWaitedSeconds"] = Math.Round((now - delay.Waiter.QueuedUtc!.Value).TotalSeconds, 1);
            l["startsInSeconds"] = Math.Round((delay.StartUtc - now).TotalSeconds, 1);
            l["wouldStartInSeconds"] = delay.WouldStartUtc is { } late ? Math.Round((late - now).TotalSeconds, 1) : null;
        });

    /// <summary>
    /// Whom a `start-now` of the waiting run <paramref name="id"/> would delay, judged as the next pass would (<see cref="Admission.DelayedByStartNow"/>)
    /// and when the run is expected to fit; null when it delays nobody protected, or the queue has no definition here (the pass judges it
    /// again in any case). Under the queue's gate; the lock both sides of a machine share is not taken, since nothing is admitted here.
    /// </summary>
    internal static (Admission.StartNowDelay Delay, DateTime? FitsUtc)? StartNowWouldDelay(string id, string queueName, DateTime now)
    {
        if (LiveQueue.ForArbiter(queueName) is not { } live) return null;
        using var linePriority = Admission.UsePassPriority(live.Priority);
        var all = Store.LoadLive();
        if (all.FirstOrDefault(r => r.Id == id) is not { } w) return null;
        var admitted = Admission.AdmittedRuns(queueName, all);
        var surface = live.Surface();
        var effective = Capacity.Effective(live.Queue, surface);
        var host = Admission.MeasureHost();
        var outside = Admission.OutsideLoad(admitted, surface, host);
        var (mode, margin) = Measured.Settings();
        var pressure = PressureState.Current(now);
        Yielding.Mark(all, mode, pressure);
        var room = Measured.RoomOf(effective, admitted, pressure, host, margin, now, Admission.ReserveLoad(admitted, surface, host));
        // the rest of what the pass judges by: without it a CI hold that starts past the cores (S3b) had no projected start here
        effective = KnowingFreeMemory(effective, live.Queue, surface, room) with
        {
            CapsCpu = Confinement.CanHoldCpuQuota && CpuCapping(mode) == Config.Switch.On,
            NeverCapped = NeverCapped(),
            Slowed = pressure?.Slowed == true,
        };
        Func<RunRecord, RunRecord?, DateTime?>? starts = mode == Config.Switch.On ? (head, beside) => Measured.StartEta(room, head, beside, admitted, effective, now) : null;
        // as the pass does: a waiter its class holds could not start now anyway
        var held = live.Classes.ToDictionary(c => c, c => c.HeldMb(all), ReferenceEqualityComparer.Instance);
        var classBlocked = RunClass.HeldWaiters(live.Classes, all, c => held[c], now, Admission.BackfillUntil(live.Queue));
        var unheld = classBlocked.Count == 0 ? all : all.Where(o => !classBlocked.Contains(o.Id)).ToList();
        if (Admission.DelayedByStartNow(w, unheld, admitted, outside, effective, now, starts) is not { } delay) return null;
        return (delay, Measured.ExpectedStart(room, w, Admission.EarlierWaiters(w, all).Where(o => !Yielding.LetsPass(o, w)), admitted, effective, now,
            (c, before) => MachineMemory.HoldsUnbooked(c, MachineAccount(effective, live.Queue, surface), known: true, before)));
    }

    /// <summary><paramref name="effective"/> as a pass judges it, able to say whether a hold's memory is really free: for what looks at the line outside a pass.</summary>
    internal static NamedQueue KnowingFreeMemory(NamedQueue effective, NamedQueue declared, Capacity.Surface surface, Measured.Room room)
    {
        var account = MachineAccount(effective, declared, surface);
        return effective with { HoldsInFreeMemory = h => HoldIsFree(h, account, 0, () => room) };
    }

    /// <summary>The machine's account a pass asks, where it decides and where it only watches; null where the machine keeps none.</summary>
    internal static HostAccount? MachineAccount(NamedQueue effective, NamedQueue declared, Capacity.Surface surface) => effective.Machine
        ?? (surface.Machine is { Setting.Mode: Config.Switch.Observe } m ? Capacity.OnTheMachine(effective, declared, surface, m).Machine : null);

    /// <summary>Whether a hold's memory is really free: on the machine's account where one is read, and here where its work runs here.</summary>
    static bool HoldIsFree(RunRecord hold, HostAccount? account, long machineTaken, Func<Measured.Room> roomNow)
    {
        var c = Admission.CostOf(hold);
        if (c.OnPeer ? account is not { Unreadable: null } : account is { Unreadable: not null }) return false;
        if (MachineMemory.Block(c, account, machineTaken) is not null) return false;
        var free = roomNow();
        // what runs on Windows takes nothing of this VM's memory, which is what the room measures
        return free.Closed is null && (c.OnPeer || c.MemMb <= free.FreeMemMb);
    }

    /// <summary>A waiter's record as the arbiter may write it: still queued, not yet admitted, not ended.</summary>
    static bool StillWaiting(RunRecord disk) => disk is { State: RunState.Queued, AdmittedUtc: null };

    /// <summary>
    /// Copies what the arbiter writes from <paramref name="mine"/>'s record on disk into the copy its
    /// waiter holds, which is the one the run goes on to save. False when the record cannot be read.
    /// </summary>
    internal static bool Adopt(RunRecord mine)
    {
        if (Store.Load(mine.Id) is not { } disk) return false;
        (mine.AdmittedUtc, mine.Yields) = (disk.AdmittedUtc, disk.Yields);
        mine.QueuedSeconds = disk.QueuedSeconds;
        mine.WaitingForOutside = disk.WaitingForOutside;
        (mine.AlsoFreeUtc, mine.AlsoLineSeconds) = (disk.AlsoFreeUtc, disk.AlsoLineSeconds);
        mine.ReservedUtc = disk.ReservedUtc;
        (mine.CutoffSeconds, mine.CutoffHeldUtc) = (disk.CutoffSeconds, disk.CutoffHeldUtc);
        mine.Waiting = disk.Waiting;
        if (disk.AdmittedUtc is not null) mine.WaitReason = null;
        mine.MeasuredSinceUtc = disk.MeasuredSinceUtc;
        mine.Priority = disk.Priority;
        (mine.StartNowUtc, mine.StartNowBy, mine.StartNowGranted) = (disk.StartNowUtc, disk.StartNowBy, disk.StartNowGranted);
        (mine.StartNowRefused, mine.PassedByUser) = (disk.StartNowRefused, disk.PassedByUser);
        // whom it passed and by which rule, and when a passed drainer was first projected to start: without them the run's next save takes them off the record
        (mine.Passed, mine.ProjectedStartUtc) = (disk.Passed, disk.ProjectedStartUtc);
        // the light lane's booking and mark are the arbiter's: without them the run books what it asked for, and is not counted in its lane
        if (disk.OnLightLane == true)
            (mine.OnLightLane, mine.AdmittedCores, mine.AdmittedMemMb) = (true, disk.AdmittedCores, disk.AdmittedMemMb);
        // so are a capped admission's cores: without them the run books, and is held to, what it asked for
        if (disk.CappedFromCores is not null)
            (mine.CappedFromCores, mine.CappedAtCores, mine.AdmittedCores, mine.LimitStretch) = (disk.CappedFromCores, disk.CappedAtCores, disk.AdmittedCores, disk.LimitStretch);
        if (disk.HeartbeatUtc > mine.HeartbeatUtc) mine.HeartbeatUtc = disk.HeartbeatUtc;
        // what a newer tman's pass wrote of this waiter goes on with it
        foreach (var (name, value) in disk.Unknown ?? []) (mine.Unknown ??= [])[name] = value;
        return true;
    }

    /// <summary>
    /// Saves a waiter's own record under its queue's gate, after adopting what the arbiter wrote, so
    /// the two writers never lose each other's fields. <paramref name="mustLand"/>: a write that ends
    /// the run goes in even when the gate stays busy — an exit cannot wait on a hung store, and a
    /// finished record is finished whatever it overwrote. Otherwise a busy gate skips the write.
    /// </summary>
    internal static void SaveOwn(RunRecord mine, Action<RunRecord> change, bool mustLand)
    {
        using var held = Admission.ClaimGate(Admission.QueueKey(mine.Queue!), OwnWriteGateWait);
        if (held is null && !mustLand) return;
        // an end written without the gate is ordered against the arbiter by the record lock instead: the pass
        // that holds the gate writes a waiter only under it, after reading it again (StillWaiting), so it either
        // wrote before this read (adopted below) or sees this end and leaves it. A record lock that stays held
        // past the save budget is a stuck holder, and an end still lands without it
        using var ordered = held is null ? Store.ClaimRecordLock(Store.SaveBudget) : null;
        Adopt(mine);
        change(mine);
        // a waiter's heartbeat that another process holds off is saved with the next report; only a
        // write that must land (leaving the line) waits the whole save budget and refuses after it
        if (mustLand) Store.Save(mine);
        else Store.SaveLive(mine);
    }

    /// <summary>
    /// Gives a waiting run's garbage back to the host. A joining run read the store for its cost and
    /// its first pass, and the GC keeps a heap it grew for the next burst; a waiter's next burst may be
    /// an hour away, so it compacts and decommits instead (<see cref="GCCollectionMode.Aggressive"/>).
    /// After that a waiter allocates only its own record's reads, and is trimmed again once those add
    /// up to <see cref="TrimAfterBytes"/>.
    /// </summary>
    internal static void Trim(ref long allocatedAtTrim, bool force = false)
    {
        var allocated = GC.GetTotalAllocatedBytes();
        if (!force && allocated - allocatedAtTrim < TrimAfterBytes) return;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        allocatedAtTrim = GC.GetTotalAllocatedBytes();
    }

    const long TrimAfterBytes = 4 * 1024 * 1024;
}
