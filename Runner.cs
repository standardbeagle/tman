using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;

namespace Tman;

public static class Runner
{
    public const int ExitTimeout = 124;
    public const int ExitStalled = 125;
    public const int ExitCulled = 126;
    public const int ExitNotFound = 127;
    public const int ExitKilled = 130;
    /// <summary>
    /// sysexits EX_TEMPFAIL: tman stopped the run — a kill request (`tman kill`, or `--replace` by
    /// another run), or a queue-timeout that ended it before its child started — not the run failing,
    /// a deadline, a cap or Ctrl+C. Its own code, so a supervisor can tell a deploy's or an operator's
    /// kill, or a host too busy to admit the run, from the work it judges, and re-run it.
    /// </summary>
    public const int ExitStoppedByTman = 75;
    /// <summary>EX_NOPERM: the caller may not do this, as opposed to the command failing.</summary>
    public const int ExitRefused = 77;
    /// <summary>sysexits EX_IOERR: tman's run store cannot be written, so no run can be recorded.</summary>
    public const int ExitStoreUnwritable = 74;

    // How long a failed start-stamp read waits to confirm the child really exited. A zombie reaps
    // at once; the bound only matters for a child that is somehow still running, which re-throws.
    const int ExitConfirmMs = 2000;
    /// <summary>What a command ended by <see cref="ProcUtil.KillTree(Process)"/> exits with: SIGKILL's 128 + 9, and the runtime's -1 on Windows.</summary>
    static readonly int ExitWhenKilled = OperatingSystem.IsWindows() ? -1 : 137;

    /// <summary>Set on supervised children so a nested tman knows which run launched it.</summary>
    public const string ParentIdEnvVar = "TMAN_RUN_ID";

    /// <summary>
    /// Set by a wrapper on the tman it starts un-nested (TMAN_RUN_ID removed) to the wrapper's own run id:
    /// <c>env -u TMAN_RUN_ID TMAN_WRAPPER_RUN="$TMAN_RUN_ID" tman run ...</c>. Recorded as
    /// <see cref="RunRecord.WrapperId"/>; read only when TMAN_RUN_ID is unset, and never passed on to a
    /// run's child, which would otherwise name a wrapper that is not its own.
    /// </summary>
    public const string WrapperIdEnvVar = "TMAN_WRAPPER_RUN";

    /// <summary>The wrapper this process's run names, or null: none named, nested (TMAN_RUN_ID is set), or not an id.</summary>
    internal static string? WrapperIdFromEnvironment()
    {
        if (Environment.GetEnvironmentVariable(ParentIdEnvVar) is { Length: > 0 }) return null;
        var id = Environment.GetEnvironmentVariable(WrapperIdEnvVar)?.Trim();
        return id is { Length: > 0 and <= 64 } && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') ? id : null;
    }

    /// <summary>
    /// Cores a tree used over <paramref name="seconds"/> between two samples of its summed CPU jiffies, one decimal, or null when the samples say
    /// nothing about the interval: no time passed, or the sum went DOWN (a process of the tree ended between them and its CPU left the sum).
    /// </summary>
    internal static double? CoresBetween(long previousJiffies, long jiffies, double seconds, double jiffiesPerSecond)
    {
        if (seconds <= 0 || jiffies < previousJiffies) return null;
        return Math.Round((jiffies - previousJiffies) / (seconds * jiffiesPerSecond), 1);
    }

    /// <summary>
    /// A tree's CPU seconds after one more sample: what it had, plus the rise in its summed jiffies since the last sample. A fall (a process
    /// of the tree ended and its CPU left the sum) adds nothing, and the rise after it is counted from the lower sum, not from the old peak.
    /// </summary>
    internal static double CpuSecondsAfter(double cpuSeconds, long previousJiffies, long jiffies, double jiffiesPerSecond) =>
        jiffies > previousJiffies ? cpuSeconds + (jiffies - previousJiffies) / jiffiesPerSecond : cpuSeconds;

    /// <summary>
    /// KillReason for a child that is gone without anyone reading its exit status. The one outcome
    /// tman may never paper over with a 0: a run it cannot vouch for is reported killed, whether the
    /// Runner lost the status or the Reaper found the child dead after the fact.
    /// </summary>
    public const string ExitStatusUnknownReason = "child exit status unknown";

    /// <summary>
    /// The file a run's program may write one word to before it exits, saying what its exit means (<see cref="RunRecord.ExitHint"/>):
    /// <c>busy</c> before a busy exit 75. The program declares it; tman never guesses it.
    /// </summary>
    public const string ExitHintEnvVar = "TMAN_EXIT_HINT_FILE";

    /// <summary>
    /// How soon after a nested run's limit word was written the outer run must end for the word to count: a word from a nested run that
    /// ended a while before (<c>tman run --stall 5m -- probe || true</c>, then a later step exits 125) is not why the outer run ended.
    /// </summary>
    internal static readonly TimeSpan LimitHintFreshFor = TimeSpan.FromSeconds(10);

    static readonly System.Text.RegularExpressions.Regex LimitHintWord =
        new(@"^(limit-[a-z-]+)-([0-9a-f]{" + RunRecord.IdLength + "})$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>
    /// The exit hint left for <paramref name="outer"/>, removed as it is read. A program's own word is taken as it is. A limit word a nested
    /// run wrote (<c>&lt;cause&gt;-&lt;its id&gt;</c>, <see cref="TellParentWhyItEnded"/>) is taken as its cause only when that run is nested in this
    /// one, ended by that cause, and wrote it within <see cref="LimitHintFreshFor"/> of now; otherwise it is dropped, and said.
    /// </summary>
    internal static string? TakeExitHintFor(RunRecord outer, DateTime nowUtc)
    {
        var hint = Store.TakeExitHint(outer.Id, out DateTime? writtenUtc);
        if (hint is null || LimitHintWord.Match(hint) is not { Success: true } m) return hint;
        var (cause, id) = (m.Groups[1].Value, m.Groups[2].Value);
        if (!RunOutcome.LimitHints.Contains(cause)) return hint;
        string? why =
            // nested, or the work of a run that books nothing for it (Nesting.Kind.UnboundedParent, UnderSlotsHold): named by OuterId
            Store.Load(id) is not { } nested || (nested.ParentId != outer.Id && nested.OuterId != outer.Id) ? $"run {id} is not nested in this one"
            : RunOutcome.Of(nested)?.Cause != cause ? $"run {id} did not end by {cause}"
            : writtenUtc is not { } at || nowUtc - at > LimitHintFreshFor ? $"run {id} ended more than {LimitHintFreshFor.TotalSeconds:0}s before this one did"
            : null;
        if (why is null) return cause;
        Say($"tman: this run's outcome does not take {cause} from a nested run: {why}, so it is not why this one ended");
        return null;
    }

    /// <summary>
    /// A nested run ended by one of tman's own limits says so to the run it is nested in, through the exit hint file that run gave it
    /// (<see cref="ExitHintEnvVar"/>, in this environment): the outer run sees only the exit (126 for a cull, 124, 125), which says
    /// nothing of why, and its outcome was <c>tool-missing</c> or, read by fleet-run off a grandchild, <c>exit-unknown</c> (beagle-ab2,
    /// 2026-12-22). The word is this run's own outcome cause (<c>limit-cpu</c>, <c>limit-mem</c>, …), which
    /// <see cref="RunOutcome.Classify"/> takes on the matching exit. Only a hint file of this store's own runs is written: the path
    /// comes from the environment, and tman writes nowhere an environment variable alone names.
    /// </summary>
    internal static void TellParentWhyItEnded(RunRecord record)
    {
        // a run that books as its own under a live one (Nesting: UnboundedParent, UnderSlotsHold) has TMAN_RUN_ID cleared; its OuterId names that one
        if ((Environment.GetEnvironmentVariable(ParentIdEnvVar) is { Length: > 0 } id ? id : record.OuterId) is not { Length: > 0 } parent) return;
        if (Environment.GetEnvironmentVariable(ExitHintEnvVar) is not { Length: > 0 } path) return;
        if (RunOutcome.Of(record) is not { Cause: { } cause } || !RunOutcome.LimitHints.Contains(cause)) return;
        if (!string.Equals(Path.GetFullPath(path), Path.GetFullPath(Store.ExitHintPathFor(parent)), StringComparison.Ordinal))
        {
            Say($"tman: not telling the outer run why this one ended: its exit hint file is not run {parent}'s in this store");
            return;
        }
        try { File.WriteAllText(path, $"{cause}-{record.Id}"); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Say($"tman: could not tell the outer run why this one ended ({e.Message}); its outcome reads only the exit");
        }
    }

    const int MonitorTickMs = 1000;
    /// <summary>What a capped run tells the runs inside it: how many times longer its limits are (<see cref="RunRecord.LimitStretch"/>).</summary>
    internal const string LimitStretchEnvVar = "TMAN_LIMIT_STRETCH";

    /// <summary>
    /// How many times longer this run's limits are: by its own capped start, or by that of the run it is nested in, whichever is more.
    /// An outer value counts only for a nested run, and one that is no number of 1 or more says nothing.
    /// </summary>
    static double LimitStretch(RunRecord record)
    {
        var own = record.LimitStretch ?? 1;
        return record.IsNested && double.TryParse(Environment.GetEnvironmentVariable(LimitStretchEnvVar), NumberStyles.Float, CultureInfo.InvariantCulture, out var outer)
            && double.IsFinite(outer) ? Math.Max(own, outer) : Math.Max(own, 1);
    }

    /// <summary>How often a capped run looks for a grant a pass raised (<see cref="Arbiter.RaisedGrant"/>): a read of its own record.</summary>
    static readonly TimeSpan GrantLookEvery = TimeSpan.FromSeconds(5);

    /// <summary>
    /// How long a live run's record may stay held by another process, heartbeat after heartbeat,
    /// before the run is ended as one tman can no longer record. A held record is a transient on
    /// Windows (a reader without FILE_SHARE_DELETE, a scanner); a minute of it in a row is not, and a
    /// run whose record stops moving for that long is one other tmans see frozen.
    /// </summary>
    internal static readonly TimeSpan DefaultHeldRecordGrace = TimeSpan.FromMinutes(1);

    static readonly AsyncLocal<TimeSpan?> s_heldRecordGraceForTest = new();

    /// <summary>A test's own grace, for its async flow only (see <see cref="Store.RenameForTest"/>).</summary>
    internal static TimeSpan? HeldRecordGraceForTest
    {
        get => s_heldRecordGraceForTest.Value;
        set => s_heldRecordGraceForTest.Value = value;
    }

    static TimeSpan HeldRecordGrace => s_heldRecordGraceForTest.Value ?? DefaultHeldRecordGrace;

    /// <summary>
    /// How long output may keep flowing once the root has exited. What the root wrote is already in
    /// the pipe and drains at once; this only runs out when something else still holds the pipe open.
    /// </summary>
    static readonly TimeSpan OutputDrainGrace = TimeSpan.FromSeconds(2);
    const int CpuBreachLimit = 3;
    const int SampleFailLimit = 5;

    /// <summary>
    /// Clock ticks per second behind <see cref="TreeSample.CpuJiffies"/>. Linux /proc reports
    /// utime+stime in USER_HZ, fixed at 100 on every supported arch; the macOS and Windows samplers
    /// convert into the same unit, so one constant serves all three.
    /// </summary>
    internal const double JiffiesPerSecond = 100;

    public static Task<int> RunAsync(
        string command,
        string[] args,
        Caps caps,
        string? name,
        string? alias,
        string? group = null,
        CancellationToken ct = default,
        RunLog? log = null,
        string? cwd = null)
        => RunAsync(command, args, caps, name, alias, group, ct, sampler: null, log: log, cwd: cwd);

    /// <summary>
    /// Test seam. <paramref name="sampler"/> stands in for the real <see cref="TreeStats.TrySample"/>
    /// walk so a test can put a real child through a real stall window while deciding exactly what
    /// the monitor sees — frozen counters plus a chosen process state. Reproducing a genuine
    /// uninterruptible io wait on demand is not possible; deciding on one is what needs pinning.
    /// </summary>
    /// <param name="cwd">Directory the child runs in; null means where tman itself is standing.</param>
    /// <param name="clock">
    /// Null means the system clock. Every cap is enforced on its monotonic timestamps; its wall clock
    /// only stamps the record, so a test can step the wall clock and see that no deadline moves.
    /// </param>
    internal static Task<int> RunAsync(
        string command,
        string[] args,
        Caps caps,
        string? name,
        string? alias,
        string? group,
        CancellationToken ct,
        Func<int, TreeSample?>? sampler,
        RunLog? log = null,
        string? cwd = null,
        TimeProvider? clock = null)
        => Supervise(NewRecord(command, args, caps, name, alias, group, cwd), ct, sampler, log, clock);

    /// <summary>
    /// A run's identity, before anything has happened to it: who it is, what it runs, where, and
    /// under which caps. Made by whoever admits the run, so a run that waits for a slot and the run
    /// it then becomes are one record under one id.
    /// </summary>
    /// <param name="cwd">Directory the child runs in; null means where tman itself is standing.</param>
    /// <param name="labels">The run's scope, already merged from its doors (see <see cref="Labels.ForNewRun"/>).</param>
    public static RunRecord NewRecord(
        string command, string[] args, Caps caps, string? name, string? alias, string? group, string? cwd,
        SortedDictionary<string, string>? labels = null)
    {
        var runnerStart = ProcUtil.OwnStart();
        return new RunRecord
        {
            Id = RunRecord.NewId(),
            Name = name ?? alias,
            Alias = alias,
            RunnerPid = Environment.ProcessId,
            RunnerStartUtc = runnerStart.Utc,
            RunnerStartTicks = runnerStart.Ticks,
            Command = command,
            Args = args,
            Cwd = Canon.Dir(cwd ?? WorkFolder.Here()),
            // from where tman was invoked, not the alias's cwd: the caller's scope is its own cwd
            ProjectRoot = Scope.CurrentProjectRoot(),
            AgentSession = Scope.CurrentSession(),
            Group = group,
            ParentId = Environment.GetEnvironmentVariable(ParentIdEnvVar),
            WrapperId = WrapperIdFromEnvironment(),
            Labels = labels,
            Caps = caps,
        };
    }

    /// <summary>Starts <paramref name="record"/>'s command and supervises it to an outcome, which it records.</summary>
    /// <param name="clock">See the RunAsync test seam.</param>
    /// <param name="mayGoOnLater">
    /// The caller takes the run back into its line when it was stopped to give its room back (<see cref="StopOrder"/>): the record then says
    /// <see cref="RunState.Queued"/> when this returns, and the number returned means nothing. Otherwise such an order is not read.
    /// </param>
    /// <param name="service">
    /// Judges each end of a service's command. When it is to be started again (<see cref="ServiceKeeper.StartsAgain"/>) the record says so when this
    /// returns, the run is not over, and the number returned means nothing.
    /// </param>
    internal static async Task<int> Supervise(
        RunRecord record,
        CancellationToken ct = default,
        Func<int, TreeSample?>? sampler = null,
        RunLog? log = null,
        TimeProvider? clock = null,
        bool mayGoOnLater = false,
        ServiceKeeper? service = null)
    {
        // An NTP step, a WSL resync after sleep, or a user setting the date moves the wall clock by
        // any amount in either direction; a deadline measured on it fires early or never.
        clock ??= TimeProvider.System;
        DateTime Utc() => clock.GetUtcNow().UtcDateTime;
        var (command, caps) = (record.Command, record.Caps);

        var psi = new ProcessStartInfo
        {
            FileName = command,
            WorkingDirectory = record.Cwd,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var a in record.Args) psi.ArgumentList.Add(a);
        var grace = PoliteStop.GraceOf(record);
        record.StopGraceSeconds = grace.TotalSeconds;
        (record.StopAskedUtc, record.StopAskedFor, record.StopOutcome, record.StopAsked) = (null, null, null, null);
        // only a group of its own can be sent a Ctrl+Break that does not reach tman too
        if (OperatingSystem.IsWindows() && grace > TimeSpan.Zero) psi.CreateNewProcessGroup = true;
        psi.Environment[ParentIdEnvVar] = record.Id;
        // this run's own, never an outer run's: a hint is about the exit of the program this run started
        psi.Environment[ExitHintEnvVar] = Store.ExitHintPathFor(record.Id);
        // likewise its own room file, or none; a nested run keeps the outer run's, whose room it uses
        var room = RoomWatch.For(record);
        if (!record.IsNested)
        {
            if (room is null) psi.Environment.Remove(RoomFile.Variable);
            else psi.Environment[RoomFile.Variable] = RoomFile.PathFor(record.Id);
        }
        // a nested run is part of its outer run's command, and is told what that one was told
        if (record.Stops is > 0 || record.Supervised is { Restarts: > 0 }) psi.Environment[StopOrder.RestartVariable] = "1";
        else if (!record.IsNested) psi.Environment.Remove(StopOrder.RestartVariable);
        // a run inside a capped one is as slow as that one: its own limits grow with it
        var stretch = LimitStretch(record);
        if (stretch > 1) psi.Environment[LimitStretchEnvVar] = stretch.ToString("0.###", CultureInfo.InvariantCulture);
        else psi.Environment.Remove(LimitStretchEnvVar);
        // the cores an outer run is held to are no word about a run that is not part of it; this run's own are set as its child starts
        if (!record.IsNested) psi.Environment.Remove(Confinement.CpuLimitEnvVar);
        // likewise whether it yields: its command sets its CPU weight by it, and a nested run has that of its outer run
        if (record.Yields == true) psi.Environment[Yielding.EnvVar] = "1";
        else if (!record.IsNested) psi.Environment.Remove(Yielding.EnvVar);
        // addressed to this tman only: a tman the child starts un-nested names its own wrapper, or none
        psi.Environment.Remove(WrapperIdEnvVar);
        // the merged set, so a tman the child starts files itself under the scope this run carries
        // but not size.learned: it is the caller's word about the run it labels, and a child carrying it was booked at the queue's default
        // instead of its own history (Admission.Uncapped)
        if (record.Labels is { Count: > 0 } labels)
        {
            var passed = labels.Where(kv => kv.Key != History.SizeLearnedLabel).ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
            if (passed.Count > 0) psi.Environment[Labels.EnvVar] = Labels.Format(passed);
            else psi.Environment.Remove(Labels.EnvVar);
        }

        // Ctrl+C reaches the child through the terminal at the same moment it reaches tman. Killing
        // the tree from here and letting the loop read whatever exit code the child chose would let
        // a runner that traps SIGINT and shuts down cleanly report 0 for work that never finished.
        // An interrupt is a cancellation: the loop ends on it and the run is reported killed.
        // Subscribed before the child exists: once the record is saved anyone watching the store can
        // signal, and a SIGINT that lands before the handler is installed takes the .NET default —
        // tman dies on the signal with nothing on stderr and no final record.
        using var interrupt = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var interrupted = false;
        ConsoleCancelEventHandler onCancel = (_, e) =>
        {
            e.Cancel = true;
            interrupted = true;
            interrupt.Cancel();
        };
        Interrupt.Listen(onCancel);
        // the handler above runs on a thread the runtime starts for the signal, which can run after
        // the child's exit is read; the count moves in signal context, before that exit can be seen
        var sigintsBefore = Interrupt.Received;
        // a SIGTERM or SIGHUP reaches the run through the caller's token (Program.CmdRun), and says
        // which it was: the caller stopped its run, which is not the bare "cancelled" of a token
        string? StopReason() =>
            interrupted || Interrupt.Received != sigintsBefore ? "interrupted"
            : interrupt.IsCancellationRequested ? Interrupt.StopWords ?? "cancelled"
            : null;

        // an order meant for the start before this one
        if (mayGoOnLater) StopOrder.Forget(record.Id);
        record.CanGoOnLater = mayGoOnLater ? true : null;
        record.State = RunState.Running;
        record.StartedUtc = record.HeartbeatUtc = record.LastOutputUtc = Utc();

        // only a restart asked for before this start is given by it: one that comes while it is under way may be for a program replaced since
        var asked = service is not null && ServiceKeeper.Take(record.Id);
        Confinement confinement;
        try { confinement = Confinement.For(record); }
        catch (Exception e) when (e is FormatException or Win32Exception)
        {
            Interrupt.Unlisten(onCancel);
            return RecordStartFailure(record, e.Message, log, service, asked, StopReason(), Utc());
        }

        // the child's own temp, removed once it has exited and its output has drained (PrivateTmp)
        var privateTmp = PrivateTmp.Create(record.Id);
        if (privateTmp is { } pt) PrivateTmp.Apply(psi.Environment, pt.Tmp);

        // a child that re-enters tman before this record is saved waits for it while this says the run is starting (Nesting.LoadLive)
        Store.MarkStarting(record.Id, record.ParentId, record.OuterId);
        Process proc;
        try
        {
            proc = confinement.Start(psi);
        }
        catch (Exception e)
        {
            Store.ClearStarting(record.Id);
            Interrupt.Unlisten(onCancel);
            confinement.Dispose();
            if (privateTmp is { } failed) PrivateTmp.Remove(failed.Dir);
            return RecordStartFailure(record, $"cannot start '{command}': {e.Message}", log, service, asked, StopReason(), Utc());
        }
        var startedAt = clock.GetTimestamp();
        // a Windows job that could not take the child with its CPU rate cap gave the cap up at start
        if (!confinement.HoldsCpu) (record.CpuLimitCores, record.CpuLimitedBy) = (null, null);
        string[] outputPipes;
        (DateTime Utc, long? Ticks)? childStart;
        try
        {
            // read now, while both ends are certainly open: after the root exits these are how the
            // processes still holding its output are told apart from every other process
            outputPipes = OperatingSystem.IsLinux()
                ? ProcUtil.PipeIds(proc.StandardOutput.BaseStream, proc.StandardError.BaseStream)
                : [];
            try { childStart = ProcUtil.StartStamp(proc); }
            // the child exited before its start could be read: the record says so rather than inventing a
            // start, and a record with no start never identifies as a live run. Once the runtime has seen
            // the exit, StartTime refuses outright; before that, /proc is already gone (Linux) or
            // proc_pidinfo refuses the unreaped zombie (macOS) while HasExited, which only asks
            // kill(pid, 0), still calls it alive. It is this user's own child, so the read cannot have
            // been refused for privilege: the exit is confirmed by reaping it, which returns at once for
            // a zombie. A child that is still running after that re-throws.
            catch (Exception e) when ((e is InvalidOperationException || ProcUtil.VerdictFor(e) is not null)
                                      && proc.WaitForExit(ExitConfirmMs)) { childStart = null; }
        }
        // a start that cannot be read is a run that can never be recorded: it goes as a save failure does, its mark with it,
        // or a child re-entering tman would wait on a start nobody finishes, and the release of its hold would see it for good
        catch
        {
            Store.ClearStarting(record.Id);
            Interrupt.Unlisten(onCancel);
            ProcUtil.KillTree(proc);
            proc.WaitForExit();
            proc.Dispose();
            confinement.Dispose();
            if (privateTmp is { } unread) PrivateTmp.Remove(unread.Dir);
            log?.Dispose();
            throw;
        }
        // a tman killed from here to the save below leaves a command only the mark knows of
        if (childStart is { } began) Store.MarkStarted(record.Id, record.ParentId, record.OuterId, proc.Id, began.Utc, began.Ticks);
#if TMAN_STATEWALK_SEAMS
        // the command runs and no record says so
        Seams.Pause("runner.started");
#endif
        record.Pid = proc.Id;
        record.ChildStartUtc = childStart?.Utc;
        record.ChildStartTicks = childStart?.Ticks;

        try { Store.Save(record); }
        // a run tman cannot record is one nothing can list, reap, or kill by name, so it is not left
        // running behind the error that reports it
        catch (KnownError)
        {
            Store.ClearStarting(record.Id);
            Interrupt.Unlisten(onCancel);
            ProcUtil.KillTree(proc);
            proc.WaitForExit();
            proc.Dispose();
            confinement.Dispose();
            if (privateTmp is { } unsaved) PrivateTmp.Remove(unsaved.Dir);
            log?.Dispose();
            throw;
        }

        Store.ClearStarting(record.Id);
        service?.Reset();
        if (asked) ServiceKeeper.Given(record.Id);
        long outputBytes = 0;
        // not the caller's token: a command asked to end by the signal that cancels it still says what it saves
        using var stopReading = new CancellationTokenSource();
        var outPump = new OutputPump(proc.StandardOutput, Console.Out, log, n => Interlocked.Add(ref outputBytes, n), stopReading.Token, service?.Tail).Start();
        var errPump = new OutputPump(proc.StandardError, Console.Error, log, n => Interlocked.Add(ref outputBytes, n), stopReading.Token, service?.Tail).Start();

        string? killReason = null;
        string? stopReason = null;
        // whether the kill of a stopped command's tree reached all of it
        var treeEnded = true;
        var ranBefore = TimeSpan.FromSeconds(record.RanBeforeSeconds ?? 0);
        // max-time is of one start of a service; what the run used is of all of them
        var servedBefore = TimeSpan.FromSeconds(record.Supervised?.RanBeforeSeconds ?? 0);
        // a person asked for the service to be started again: it is stopped as for a kill, and the run goes on
        var restartAsked = false;
        // why tman recycles the service, once it does, and the judge of that
        string? recycled = null;
        using var recycle = service?.WatchStart(record);
        RunState killState = RunState.Killed;
        string? culledBy = null;
        var killRequested = false;
        var prevCpu = TimeSpan.Zero;
        var prevTick = clock.GetTimestamp();
        var cpuBreaches = 0;
        try { prevCpu = proc.TotalProcessorTime; }
        catch (Exception e) when (ExitedMeanwhile(e, proc)) { }

        var lastOutput = record.LastOutputUtc;
        var lastProgress = startedAt;
        var (maxTime, stall) = (caps.MaxTime * stretch, (service?.RecycleStall ?? caps.Stall) * stretch);
        var longer = stretch > 1 ? $" ({stretch:0.#}x what it asked for: it was started on fewer cores)" : "";
        var activity = new TreeActivity(stall);
        var lastGrantLook = DateTime.MinValue;
        DateTime? holdLimitSince = null;   // since when a run in a hold is held to its hold's cores (HoldCores)
        var prevOutputBytes = 0L;
        var haveSample = TrySample(sampler, record.Pid, out var prevSample);
        var lastJiffies = haveSample ? prevSample.CpuJiffies : -1;
        var prevSampleTick = prevTick;
        var sampleFailures = 0;
        DateTime? lastActive = null;
        var treeDiag = "unknown";
        var memPressure = new MemPressure();
        var treeMemory = new TreeMemory();
        var saidShared = false;
        var samples = RunSampler.ForRun();
        KnownError? unrecorded = null;
        long? heldSince = null;

        // Asks the tree to end, waits at most the grace, and kills what is left. Memory over its limit, a Ctrl+C or `tman kill --now` meanwhile
        // ends the wait
        async Task EndPolitely(string reason)
        {
            (record.StopAskedUtc, record.StopAskedFor) = (Utc(), reason);
            var asking = new PoliteStop.Asking(proc, record, Save);
            var since = Stopwatch.GetTimestamp();
            asking.Look();
            Say(asking.Over
                ? $"tman: killing pid {record.Pid}: {reason}"
                : $"tman: asking pid {record.Pid} to end within {Canon.Duration(grace)}: {reason}");
            var nextLook = TimeSpan.Zero;
            var nextTick = TimeSpan.Zero;
            string? cut = null;
            while (!asking.Over)
            {
                var waited = Stopwatch.GetElapsedTime(since);
                if (waited >= grace) break;
                if (interrupted || Interrupt.Received != sigintsBefore) { cut = "interrupted"; break; }
                if (waited >= nextLook)
                {
                    asking.Look();
                    // a walk of a large tree is not free: a tenth of the time at most
                    var after = Stopwatch.GetElapsedTime(since);
                    nextLook = after + 9 * (after - waited);
                }
                if (waited >= nextTick)
                {
                    nextTick = waited + TimeSpan.FromSeconds(1);
                    cut = Store.KillsNow(record.Id) ? "it is to end now" : confinement.Breach() ?? OverMaxMem(asking);
                    if (cut is not null) break;
                    // held by a watcher that had read the record before it said so: it could not save its work, nor end
                    if (record.EndsAPause == true && Pause.Since(record.Id) is not null) Pause.End(record);
                    record.HeartbeatUtc = Utc();
                    Save();
                }
                await Task.Delay(50);
            }
            // past this whoever asked kills it itself, should this tman have stood still
            var inTime = Stopwatch.GetElapsedTime(since) < grace + PoliteStop.AskerSlack;
            // a root that has ended counts as gone before the runtime has read its exit, so that is waited for
            var gone = asking.Over && !asking.Refused && proc.WaitForExit(ExitConfirmMs);
            // gone is not left by itself: `--now`, or the kernel out of memory, may have killed it
            record.StopOutcome = gone && inTime && TryReadExitCode(proc) != ExitWhenKilled && !Store.KillsNow(record.Id) ? "ended" : "killed";
            if (!gone)
            {
                if (!asking.Over) Say($"tman: killing what is left of pid {record.Pid}: {cut ?? $"it did not end within {Canon.Duration(grace)}"}");
                treeEnded = ProcUtil.KillTree(proc);
                // the root may have gone first, and then nothing else names what it left
                treeEnded &= PoliteStop.KillAsked(record);
            }
            record.StopAsked = null;

            // the outcome's save says it when the store refuses for good
            void Save() { try { Store.SaveLive(record); } catch (KnownError) { } }
        }

        // the largest tree of those that are left: once the root has gone each may be one of its own
        string? OverMaxMem(PoliteStop.Asking asking)
        {
            if (caps.MaxMemMb is not { } most) return null;
            var largest = (Pid: 0, Mb: 0L);
            foreach (var pid in proc.HasExited ? asking.Living : [record.Pid])
                if (TrySample(sampler, pid, out var now) && now.RssMb > largest.Mb) largest = (pid, now.RssMb);
            return largest.Pid != 0 && treeMemory.Above(largest.Pid, largest.Mb, most) is { } counted ? $"tree memory {counted}MB > max-mem {most}MB" : null;
        }

        var saidHeld = false;

        try
        {
            while (!proc.HasExited)
            {
                try { await Task.Delay(MonitorTickMs, interrupt.Token); }
                catch (OperationCanceledException) { break; }
                // a root that exited during the delay finished inside every cap it is about to be
                // measured against; judging it at this tick reported a run that ended in time as timed out
                if (proc.HasExited) break;

                var now = clock.GetTimestamp();
                var nowUtc = Utc();
                record.HeartbeatUtc = nowUtc;
                record.WallSeconds = (servedBefore + ranBefore + clock.GetElapsedTime(startedAt, now)).TotalSeconds;

                var outNow = Interlocked.Read(ref outputBytes);
                var progressed = outNow != prevOutputBytes;
                prevOutputBytes = outNow;
                if (progressed) lastOutput = nowUtc;
                record.LastOutputUtc = lastOutput;

                long memMb = 0;
                double cpuPct = 0;
                var sampleOk = TrySample(sampler, record.Pid, out var sample);
                if (sampleOk)
                {
                    memMb = sample.RssMb;
                    if (haveSample)
                    {
                        // cpu of the whole tree, over the interval the two samples actually span —
                        // a missed tick in between is spread over its true elapsed, not the last tick
                        var sinceSample = clock.GetElapsedTime(prevSampleTick, now).TotalSeconds;
                        if (activity.Observe(prevSample, sample, sinceSample)) progressed = true;
                        // a tree's jiffies are the sum over the processes alive at the sample: when one ends between two samples its CPU leaves
                        // the sum, and the difference is negative (a finished record said CurrentCores -209.3, and bookings learn from it).
                        // That is no reading of the interval, not a reading of nothing: the last one stands.
                        if (CoresBetween(prevSample.CpuJiffies, sample.CpuJiffies, sinceSample, JiffiesPerSecond) is { } cores)
                        {
#if TMAN_STATEWALK_SEAMS
                            cores = Seams.CoresOf(record.Name) ?? cores;
#endif
                            cpuPct = cores * 100.0 / Host.MachineCpus;
                            record.CurrentCores = cores;
                            if (cores > record.PeakCores) record.PeakCores = cores;
                        }
                    }
                    // never backwards: the sum loses what an exited process took with it, and the history's mean cores is this over the wall time.
                    // Summed per interval, so a fall costs only its own interval: what the tree uses after it still counts.
                    if (lastJiffies >= 0) record.CpuSeconds = CpuSecondsAfter(record.CpuSeconds, lastJiffies, sample.CpuJiffies, JiffiesPerSecond);
                    lastJiffies = sample.CpuJiffies;
                    treeDiag = $"{sample.Procs} proc [{sample.States}]";
                    prevSample = sample;
                    prevSampleTick = now;
                    haveSample = true;
                    sampleFailures = 0;
                }
                else
                {
                    sampleFailures++;
                }
                // A tree the kernel throttled this tick wanted more CPU than its quota let it have: it is
                // working, held, not hung. Its own counters advance too — a quota is never zero — but
                // the throttle is the direct evidence, and it is what tells a slow run from a stuck one.
                // Only the run's own cgroup counts: an enclosing one's throttling may be someone else's.
                if (confinement.SampleThrottle(record.Pid) is { } throttle)
                {
                    record.ThrottledPeriods = throttle.Periods;
                    record.ThrottledSeconds = Math.Round(throttle.Seconds ?? 0, 3);
                    record.ThrottledNow = throttle.Now;
                    if (throttle.Now && throttle.OwnCgroup) progressed = true;
                }
                samples?.Tick(record, record.WallSeconds ?? 0);
                // design §5 I5: a pass may have raised this capped run's grant because a waiter needs what it holds; take it up and widen
                // the quota. Its own max-cpu, if tighter, still stands
                if (record.CappedFromCores is { } capFrom && (record.AdmittedCores ?? 0) < capFrom && nowUtc - lastGrantLook >= GrantLookEvery)
                {
                    lastGrantLook = nowUtc;
                    if (Store.Load(record.Id) is { } onDisk && Arbiter.RaisedGrant(record, onDisk) is { } grant)
                    {
                        record.AdmittedCores = grant;
                        var own = caps.MaxCpuPct is { } pct && !caps.KillsOnCpu() ? pct / 100.0 * Host.MachineCpus : (double?)null;
                        if (confinement.RaiseCpuQuota(grant, own) is { } heldNow) record.CpuLimitCores = Math.Round(heldNow, 2);
                        Say($"tman: raised to {grant:0.#} of its predicted {capFrom:0.#} cores: a waiter needs what it holds");
                    }
                }
                if (confinement.HoldLimitCores is { } share && nowUtc - lastGrantLook >= GrantLookEvery)
                {
                    lastGrantLook = nowUtc;
                    var hold = HoldCores.Holds(holdLimitSince, PressureState.Current(nowUtc)?.Reading?.QueuePerCpu, nowUtc);
                    if (hold != (holdLimitSince is not null) && confinement.HoldTo(hold))
                    {
                        holdLimitSince = hold ? nowUtc : null;
                        (record.CpuLimitCores, record.CpuLimitedBy) = (hold ? share : null, hold ? "hold" : null);
                        Say(hold ? $"tman: cores are short on this machine: held to {share:0.#} while they are, as its hold books no more"
                            : "tman: cores are free again: no longer held to its hold's");
                    }
                }
                if (memPressure.Sample(record.Pid) is { } held)
                {
                    record.MemHighEvents = held.HighEvents;
                    if (held.Held && !record.MemThrottledNow)
                        Say(
                            $"tman: pid {record.Pid} is held at its memory.high (reclaim; full pressure {held.FullAvg10:0.#}%): it runs, slowly");
                    record.MemThrottledNow = held.Held;
                }
                if (progressed)
                {
                    lastProgress = now;
                    lastActive = nowUtc;
                }
                // asked to hold nothing, it does nothing: the stall clock stands still meanwhile, and what it had counted before stays counted
                if (room?.See(clock.GetElapsedTime(prevTick, now), nowUtc, Say) == true) lastProgress = Math.Min(now, lastProgress + (now - prevTick));
                // a tree tman cannot read may be busy: say nothing of it, as --stall does not judge it by its first failed samples.
                // The next sample is compared with the last one that worked, so what it did meanwhile still counts
                record.ActiveUtc = sampleFailures < SampleFailLimit ? lastActive : progressed ? nowUtc : null;

                // the sample fails mostly because the child is exiting, so this read must survive that
                if (!sampleOk)
                {
                    try
                    {
                        proc.Refresh();
                        memMb = proc.WorkingSet64 / (1024 * 1024);
                    }
                    catch (Exception e) when (ExitedMeanwhile(e, proc)) { }
                }
                if (memMb > 0) record.CurrentMemMb = memMb;
                if (memMb > record.PeakMemMb) record.PeakMemMb = memMb;

                // Only when there is no tree sample to read — the root is exiting under the sample —
                // the root's own processor time stands in for the tree's.
                try
                {
                    var curCpu = proc.TotalProcessorTime;
                    var elapsed = clock.GetElapsedTime(prevTick, now).TotalSeconds;
                    if (!sampleOk && elapsed > 0)
                        cpuPct = (curCpu - prevCpu).TotalSeconds / (elapsed * Host.MachineCpus) * 100.0;
                    prevCpu = curCpu;
                }
                catch (Exception e) when (ExitedMeanwhile(e, proc)) { }
                prevTick = now;

                if (Store.ReadKillRequest(record.Id) is { } requested)
                { killReason = requested; killState = RunState.Killed; killRequested = true; }
                else if (confinement.Breach() is { } breach)
                { killReason = breach; killState = RunState.Culled; culledBy = "limit-mem"; }
                else if (maxTime is { } mt && ranBefore + clock.GetElapsedTime(startedAt, now) - (room?.Waited ?? TimeSpan.Zero) > mt)
                { killReason = $"exceeded max-time {mt}{longer}"; killState = RunState.TimedOut; }
                else if (stall is { } st && clock.GetElapsedTime(lastProgress, now) > st &&
                         (sampleOk || sampleFailures >= SampleFailLimit))
                { killReason = $"no output or activity for {st}{longer} (tree: {treeDiag})"; killState = RunState.Stalled; if (service?.RecycleStall is not null) recycled = RecycleWatch.Stall; }
                else if (caps.MaxMemMb is { } mm && treeMemory.Above(record.Pid, memMb, mm, sampleOk) is { } counted)
                { killReason = $"tree memory {counted}MB > max-mem {mm}MB"; killState = RunState.Culled; culledBy = "max-mem"; }
                // max-cpu is a limit the kernel holds, or none where it cannot: only `max-cpu-action kill` culls (CpuHold.Unheld)
                else if (caps.MaxCpuPct is { } mc && caps.KillsOnCpu() && !confinement.HoldsCpu)
                {
                    cpuBreaches = cpuPct > mc ? cpuBreaches + 1 : 0;
                    if (cpuBreaches >= CpuBreachLimit)
                    { killReason = $"cpu {cpuPct:F0}% > max-cpu {mc:F0}% sustained"; killState = RunState.Culled; culledBy = "max-cpu"; }
                }

                if (killReason is null && service is not null && ServiceKeeper.IsAsked(record.Id))
                { killReason = ServiceKeeper.AskedReason; killState = RunState.Killed; restartAsked = true; }

                if (killReason is null && recycle?.Look(clock.GetElapsedTime(startedAt, now), record.Pid, sampleOk ? memMb : null, clock.GetElapsedTime(lastProgress, now)) is { } due)
                { killReason = $"recycled: {due.Words}"; killState = RunState.Killed; recycled = due.Reason; }
                service?.SeeSettled(recycle?.SettledMb);
                if (recycled is not null) service!.Recycles(recycled);

                if (killReason is not null) break;
                // last: whatever ends the run for good goes before it
                if (mayGoOnLater && StopOrder.Read(record.Id) is { } order)
                {
                    stopReason = order;
                    break;
                }
                if (treeMemory.Spared is { } once && !saidShared)
                {
                    saidShared = true;
                    Say($"tman: the processes of this run add up to {memMb}MB, over max-mem {caps.MaxMemMb}MB, but hold {once}MB with shared memory counted once: it goes on");
                }
                // a heartbeat another process holds off is a heartbeat late, not a run unrecorded: the
                // record is on disk from the start save and every earlier tick. The command keeps
                // running and the next tick saves again; only a record held for HeldRecordGrace in a
                // row, or a store that refuses the write outright, ends the run
                Exception? refusal;
                try { refusal = Store.SaveLive(record); }
                catch (KnownError e)
                {
                    unrecorded = e;
                    killReason = "tman can no longer record this run";
                    break;
                }
                if (refusal is not null)
                {
                    heldSince ??= now;
                    var heldFor = clock.GetElapsedTime(heldSince.Value, clock.GetTimestamp());
                    if (heldFor >= HeldRecordGrace)
                    {
                        unrecorded = Store.Unwritable(refusal);
                        killReason = "tman can no longer record this run";
                        break;
                    }
                    if (!saidHeld)
                    {
                        Say(
                            $"tman: this run's record is held by another process ({refusal.Message}); " +
                            $"the run continues and tman saves it again next heartbeat (gives up after {Canon.Duration(HeldRecordGrace)})");
                        saidHeld = true;
                    }
                }
                else if (heldSince is { } since)
                {
                    Say(
                        $"tman: this run's record is saved again after {Canon.Duration(clock.GetElapsedTime(since, clock.GetTimestamp()))}");
                    heldSince = null;
                    saidHeld = false;
                }
            }
        }
        finally
        {
            // it asks after a command that is about to go
            recycle?.Dispose();
            // checked here and not only where the delay was cut short: the loop can also end because
            // the child exited on the same signal, and that exit is still not a finished run
            if (killReason is null && StopReason() is { } stopped)
            {
                killReason = stopped;
                killState = RunState.Killed;
            }
            // and here, after the loop, because the usual way a requested kill shows up is the child
            // dying of it between two ticks: the request was left before the kill, so it is on disk
            // by the time the exit is
            if (killReason is null && Store.ReadKillRequest(record.Id) is { } requested)
            {
                killReason = requested;
                killState = RunState.Killed;
                killRequested = true;
            }

            // held still it could not end when asked, and what left its tree would stay held after it
            if (record.EndsAPause == true && Pause.Since(record.Id) is not null) Pause.End(record);

            // a Ctrl+C has reached the command through the terminal already, and whoever pressed it waits
            bool CtrlC() => interrupted || Interrupt.Received != sigintsBefore;
            var cancelledAtOnce = interrupt.IsCancellationRequested && Interrupt.StopWords is null;
            if (killReason is not null && grace > TimeSpan.Zero && killState != RunState.Culled && unrecorded is null
                && !CtrlC() && !cancelledAtOnce && !proc.HasExited && !(killRequested && Store.KillsNow(record.Id)))
            {
                await EndPolitely(killReason);
            }
            else if (killReason is not null)
            {
                if (ct.IsCancellationRequested) stopReading.Cancel();
                // through the object that started it: its pid cannot have been handed on while it is held
                treeEnded = ProcUtil.KillTree(proc);
                Say($"tman: killing pid {record.Pid}: {killReason}");
            }
            // a command that came to its own end first has a result, and that result stands
            else if (stopReason is not null && !proc.HasExited)
            {
                treeEnded = ProcUtil.KillTree(proc);
                Say($"tman: stopping pid {record.Pid} to go on later: {stopReason}");
            }
            else stopReason = null;

            await proc.WaitForExitAsync();
            // what holds the output is of the ended command: a service must not be started beside it
            var drained = await DrainOutput([outPump, errPump], outputPipes);
            // after the drain: a process the run left behind holding its output was killed there,
            // and one still writing into the temp dir would race its removal
            if (privateTmp is { } done) PrivateTmp.Remove(done.Dir);
            // and once more now the child is reaped and drained: the same Ctrl+C reaches the child
            // and tman together, and a child that handles it at once can exit before tman's own
            // handler has run — an interrupted run, whichever of the two noticed first. The SIGINT
            // count has moved by now whatever that handler's thread is doing
            if (killReason is null && StopReason() is { } stoppedAsItExited)
            {
                killReason = stoppedAsItExited;
                killState = RunState.Killed;
            }
            Interrupt.Unlisten(onCancel);
            // a limit the kernel enforced ended the run without tman doing anything, so it is only
            // known once the run is over — and it outranks the bare signal the root died of
            // asked even when tman did the killing: asking is also what clears a scope that failed
            var verdict = confinement.Verdict();
            if (killReason is null && verdict is not null)
            {
                // the machine's ceiling, not the project's own limit: say so, and what to do instead
                if (record.Ceiling is not null && record.CeilingAdvice is { } advice) verdict = $"{verdict}: {advice}";
                else if (record.BookingLimit is not null && record.LimitMb is { } limitMb)
                {
                    // killed at the limit: at least this much, so the next booking of this work goes up by itself
                    record.PeakMemMb = Math.Max(record.PeakMemMb, limitMb);
                    verdict = BookingLimits.KillMessage(record);
                }
                Say($"tman: pid {record.Pid} ended: {verdict}");
                killReason = verdict;
                killState = RunState.Culled;
                culledBy = "limit-mem";
            }
            // it may have ended by itself in the moment before the kill reached it; the exit code tells whose end it was
            if (stopReason is not null && TryReadExitCode(proc) is { } own && own != ExitWhenKilled) stopReason = null;
            // in line it must hold nothing, and its next start must not meet a process of this one
            if (stopReason is not null && killReason is null && !(await confinement.EndWhatIsLeft() ?? treeEnded))
            {
                killReason = StopOrder.StillLivesReason;
                killState = RunState.Killed;
                killRequested = true;
                Say($"tman: {killReason}");
            }
            var (startsAgain, stoppedByOwner) = (false, false);
            // why the service was stopped, if it was. `tman kill` goes before a signal to tman: it means the service, the signal only this tman
            string? ServiceStopped()
            {
                if (Store.ReadKillRequest(record.Id) is not { } killed) return StopReason();
                killRequested = true;
                return killed;
            }
            if (service is not null && stopReason is null && unrecorded is null && !killRequested)
            {
                // a stop wins over all that was ending the command, also one that came while it was given its grace: the record says who
                // stopped the service, for that says whether anyone may start it again
                if (ServiceStopped() is { } stoppedMeanwhile)
                    (stoppedByOwner, killReason, killState, culledBy, restartAsked) = (true, stoppedMeanwhile, RunState.Killed, null, false);
            }
            if (service is not null && stopReason is null && unrecorded is null && !killRequested && !stoppedByOwner)
            {
                restartAsked |= ServiceKeeper.IsAsked(record.Id);
                startsAgain = service.Judge(restartAsked, failed: killReason is not null || TryReadExitCode(proc) is not 0, clock.GetElapsedTime(startedAt), Utc(), recycled, recycle?.WasWell ?? true);
                // the next start must not meet a process of this one: they would share a port, and one booking
                if (startsAgain && !(await confinement.EndWhatIsLeft() ?? (treeEnded && drained)))
                {
                    service.Reset();
                    (startsAgain, restartAsked) = (false, false);
                    // ending what is left can take a while, and a stop can have come in it
                    (killReason, killState, culledBy) = (ServiceStopped() ?? ServiceKeeper.StillLivesReason, RunState.Killed, null);
                    Say($"tman: {killReason}");
                }
            }
            confinement.Dispose();
            // a kill can come while the tree ends and its output drains, and it is the end of the run
            if (stopReason is not null && killReason is null && Store.ReadKillRequest(record.Id) is { } late)
            {
                killReason = late;
                killState = RunState.Killed;
                killRequested = true;
            }
            if (killReason is not null) stopReason = null;

            record.HeartbeatUtc = Utc();
            var ranThisTime = clock.GetElapsedTime(startedAt);
            record.WallSeconds = (servedBefore + ranBefore + ranThisTime).TotalSeconds;
            samples?.Finish(record);
            Measured.LogYoungCharge(record, record.HeartbeatUtc);
            BookingLimits.Finish(record);
            record.ThrottledNow = false;
            record.MemThrottledNow = false;
            // the curves are of one start, by tenths of a life this record spreads over several: no shape to learn from
            if (stopReason is not null || startsAgain || record.Stops is > 0 || record.Supervised is { Restarts: > 0 }) (record.MemNeedCurve, record.CpuCurve) = (null, null);
            if (stopReason is not null)
            {
                log?.Write($"tman: stopped to give its room back: {stopReason}; it goes on later{Environment.NewLine}");
                StopOrder.GoesOnLater(record, ranThisTime - (room?.Waited ?? TimeSpan.Zero), record.HeartbeatUtc);
                StopOrder.Note(record, "back in line", stopReason, record.HeartbeatUtc);
            }
            else if (killReason is not null && killRequested)
            {
                record.EndOnKillRequest(killReason);
            }
            else if (killReason is not null)
            {
                record.State = killState;
                record.KillReason = killReason;
                if (killState == RunState.Culled) record.CulledBy = culledBy;
                if (!startsAgain) TellParentWhyItEnded(record);
            }
            else if (TryReadExitCode(proc) is { } exitCode)
            {
                record.State = RunState.Exited;
                record.ExitCode = exitCode;
                record.ExitHint = TakeExitHintFor(record, DateTime.UtcNow);
                // ended by a nested run's limit it took: passed on, so a run three deep still names it at the top
                if (!startsAgain) TellParentWhyItEnded(record);
            }
            else
            {
                record.State = RunState.Killed;
                record.KillReason = ExitStatusUnknownReason;
                Say($"tman: exit status of pid {record.Pid} is unknown; reporting {ExitKilled}");
            }
            if (service is not null && stopReason is null) service.Write(record, restartAsked, ranThisTime, record.HeartbeatUtc, restartAsked ? null : recycled, recycle?.SettledMb);
#if TMAN_STATEWALK_SEAMS
            // the outcome is decided and not yet on disk: a sweep that read the record before now holds a stale copy
            Seams.Pause("runner.final");
#endif
            if (startsAgain) KeepForNextStart(record, log, service!);
            else if (stopReason is null)
            {
                SaveOutcome(record, log);
                // after the outcome: until then the watcher may still ask it
                if (!record.IsNested) { RoomFile.Forget(record.Id); Pause.Forget(record.Id); }
                if (mayGoOnLater) StopOrder.EndedFirst(record, Utc());
            }
            if (outPump.SinkStuck || errPump.SinkStuck)
                Say("tman: whatever reads tman's output stopped reading it, so the end of the run's output was not shown" +
                    (log is { IsWhole: true } && outPump.Read.IsCompleted && errPump.Read.IsCompleted ? $"; {log.LogPath} has it" : ""));
            proc.Dispose();
        }
        if (unrecorded is not null) throw unrecorded;
        if (stopReason is not null || service is { StartsAgain: true }) return 0;
        // what the work used, under its key, for the next run's prediction
        History.Record(record);
        // after the outcome is on disk: the run is over in the store before its fixtures are judged
        Containers.AfterRun(record);

        return ExitCodeFor(record);
    }

    /// <summary>
    /// A program that cannot be started is a run with an outcome like any other: recorded, so
    /// `tman status` can answer for it, and completed in its log, so the digest that was cleared when
    /// the log opened is replaced by one saying why — not left absent, which reads as a pass.
    /// </summary>
    /// <param name="service">
    /// A service that ran before is started again after a start that failed, as after a crash: its program may be being replaced just now.
    /// One that never ran has a wrong command, and ends.
    /// </param>
    /// <param name="stopped">Why tman itself was told to end, when it was: with a `tman kill`, that is the end of such a service, and not a crash.</param>
    static int RecordStartFailure(RunRecord record, string reason, RunLog? log, ServiceKeeper? service, bool asked, string? stopped, DateTime nowUtc)
    {
        Say($"tman: {reason}");
        record.State = RunState.StartFailed;
        record.KillReason = reason;
        log?.Write($"tman: {reason}{Environment.NewLine}");
        if (service is not null)
        {
            service.Reset();
            var again = false;
            if (record.Supervised is { Restarts: > 0 })
            {
                if (Store.ReadKillRequest(record.Id) is { } killed) record.EndOnKillRequest(killed);
                else if (stopped is not null) (record.State, record.KillReason) = (RunState.Killed, stopped);
                else again = service.Judge(asked: false, failed: true, TimeSpan.Zero, nowUtc, startFailed: true);
            }
            record.Pid = 0;
            record.HeartbeatUtc = nowUtc;
            service.Write(record, asked: false, TimeSpan.Zero, nowUtc);
            if (again) KeepForNextStart(record, log, service);
            else SaveOutcome(record, log);
            if (asked) ServiceKeeper.Given(record.Id);
            return again ? 0 : ExitCodeFor(record);
        }
        SaveOutcome(record, log);
        return ExitCodeFor(record);
    }

    /// <summary>
    /// Puts a decided outcome on disk, and what the log keeps of it: the digest first, then the record. Whoever
    /// sees the run ended looks for the digest, and none there reads as a pass.
    /// </summary>
    internal static void SaveOutcome(RunRecord record, RunLog? log)
    {
        if (log is null) Store.Save(record);
        else log.Complete(record, () => Store.Save(record));
    }

    /// <summary>The command of a service ended and the run goes on: on disk in one save, so nobody who reads the store finds the run ended.</summary>
    static void KeepForNextStart(RunRecord record, RunLog? log, ServiceKeeper service)
    {
        Store.Delete(Store.ExitHintPathFor(record.Id));
        Store.Save(record);
        if (!record.IsNested) { RoomFile.Forget(record.Id); Pause.Forget(record.Id); }
        var line = service.Says(record.Supervised!.LastExit!.Reason);
        log?.Write(line + Environment.NewLine);
        Say(line);
    }

    /// <summary>
    /// A line on stderr that the run does not depend on. Where nobody reads tman's stderr the write waits for good, and the
    /// run's outcome, and its slot, would wait with it: it is given <see cref="OutputDrainGrace"/>, and the run goes on
    /// without it, as it does when stderr cannot be written at all.
    /// </summary>
    internal static void Say(string line)
    {
        var said = Task.Run(() =>
        {
            try { Console.Error.WriteLine(line); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ObjectDisposedException) { }
        });
        said.Wait(OutputDrainGrace);
    }

    /// <summary>The exit a finished <paramref name="record"/> reports, queued runs that never started included.</summary>
    internal static int ExitCodeFor(RunRecord record) =>
        record.State switch
        {
            RunState.Exited => record.ExitCode!.Value,
            // never 0, whatever its last end was: it did not stay up
            RunState.Killed when record.Supervised is { End: ServiceKeeper.CrashLooping } s => s.LastExit?.ExitCode is { } last and not 0 ? last : 1,
            RunState.Killed when record.KillRequested || record.QueueTimedOut || record.TooLarge => ExitStoppedByTman,
            RunState.StartFailed => ExitNotFound,
            RunState.TimedOut => ExitTimeout,
            RunState.Stalled => ExitStalled,
            RunState.Culled => ExitCulled,
            _ => ExitKilled,
        };

    /// <summary>
    /// Waits for the run's output to end, after its root has exited. Output ends when every holder of
    /// the pipes has closed them, so a descendant the root left running — `server &amp;`, a daemon that
    /// kept stdout — holds the run open for as long as it lives, and with it the run's slot and
    /// every deadline: the monitor has already stopped. The run is over when its root is, so after
    /// <see cref="OutputDrainGrace"/> the holders are the run's leftovers. On Linux they are found
    /// by the pipes themselves and killed; elsewhere tman cannot name them, says so, and stops
    /// waiting — exiting closes its end, and the next write they make fails.
    /// </summary>
    /// <remarks>
    /// Output can also be late because tman's own stream is not being read: a pump then waits in its write, not in its
    /// read, and no process holds anything. A pump that stood in one write for the whole grace goes on without tman's
    /// stream, and what is left in its pipe goes to the log alone (<see cref="OutputPump.GoesOnAfterGrace"/>).
    /// </remarks>
    /// <returns>False when a process of the run may still live: what holds its output could not be named, or not ended.</returns>
    static async Task<bool> DrainOutput(OutputPump[] pumps, string[] outputPipes)
    {
        if (await Ends()) return true;
        if (outputPipes.Length == 0)
        {
            Say("tman: a process the run left behind still holds its output; not waiting for it");
            return false;
        }
        foreach (var pid in ProcUtil.PipeHolders(outputPipes))
        {
            try
            {
                using var holder = Process.GetProcessById(pid);
                var line = $"tman: killing pid {pid} ({holder.ProcessName}): still holds the run's output after it exited";
                ProcUtil.KillTree(holder);
                Say(line);
            }
            catch (Exception e) when (ProcUtil.VerdictFor(e) is not null || e is InvalidOperationException) { }
        }
        if (await Ends()) return true;
        Say("tman: the run's output is still held open after its leftovers were killed; not waiting for it");
        return false;

        async Task<bool> Ends()
        {
            foreach (var p in pumps) p.StartGrace();
            for (var grace = 1; ; grace++)
            {
                try
                {
                    await Task.WhenAll(pumps.Select(p => p.Read)).WaitAsync(OutputDrainGrace);
                    return true;
                }
                catch (TimeoutException) { }
                // every pump is asked: one that is stuck does not wait for one that is only slow
                if (pumps.Count(p => p.GoesOnAfterGrace(waitForSlowReader: grace < SlowReaderGraces)) == 0) return false;
            }
        }
    }

    /// <summary>
    /// The graces a reader of tman's output that is slow, and not stopped, gets for the end of a run's output: a pipe
    /// holds 64 KB, which a slow link takes in a few seconds.
    /// </summary>
    const int SlowReaderGraces = 5;

    /// <summary>
    /// A read of the child's counters failed because the child exited under it: the runtime raises
    /// InvalidOperationException once it knows, Win32Exception when the OS entry went first. Any
    /// other failure, or either one from a child still running, is a defect and propagates.
    /// </summary>
    static bool ExitedMeanwhile(Exception e, Process proc) =>
        e is InvalidOperationException or Win32Exception && proc.HasExited;

    static int? TryReadExitCode(Process proc)
    {
        try { return proc.HasExited ? proc.ExitCode : null; }
        catch (InvalidOperationException) { return null; }
    }

    static bool TrySample(Func<int, TreeSample?>? sampler, int pid, out TreeSample sample)
    {
        if (sampler is null) return TreeStats.TrySample(pid, out sample);
        var injected = sampler(pid);
        sample = injected ?? default;
        return injected is not null;
    }
}
