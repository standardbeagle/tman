using System.Diagnostics;

namespace Tman;

/// <summary>What a record keeps of a run with <c>--service</c>: its rule, how often it was started again, and how it last ended (<see cref="ServiceKeeper"/>).</summary>
public sealed class Supervised
{
    /// <summary><see cref="ServiceKeeper.Always"/>, <see cref="ServiceKeeper.OnFailure"/> or <see cref="ServiceKeeper.Never"/>.</summary>
    public required string Restart { get; set; }
    /// <summary>Starts after the first one, those a person asked for included.</summary>
    public int Restarts { get; set; }
    /// <summary>When it is started again; null while it runs and once it is over.</summary>
    public DateTime? RestartAtUtc { get; set; }
    /// <summary>The ends nobody asked for that still counted at the last one. A reader leaves out those older than <see cref="ServiceKeeper.Times.Window"/>.</summary>
    public List<DateTime> CrashesUtc { get; set; } = [];
    public ServiceExit? LastExit { get; set; }
    /// <summary>How long its earlier starts ran together, in seconds: <see cref="RunRecord.WallSeconds"/> is of all of them, as the CPU seconds are.</summary>
    public double RanBeforeSeconds { get; set; }
    /// <summary>What it was over with: <see cref="ServiceKeeper.Stopped"/>, <see cref="ServiceKeeper.CrashLooping"/> or <see cref="ServiceKeeper.Ended"/>. Null while it is not, and when its tman died.</summary>
    public string? End { get; set; }
}

/// <summary>How a service's command ended. <see cref="Output"/> is what it said last, as it said it: nothing in it is made unreadable.</summary>
public sealed class ServiceExit
{
    public DateTime AtUtc { get; set; }
    public int? ExitCode { get; set; }
    public required string Reason { get; set; }
    public string? Output { get; set; }
}

/// <summary>
/// Starts a service again when it ends (<c>tman run --service --restart always|on-failure</c>), and when a person asks for it
/// (<c>tman restart</c>, whatever the rule). One run from the first start to the last end: one id, one record that says
/// <see cref="RunState.Running"/> with pid 0 between two starts, and one booking, kept meanwhile, or the line would give the room away and the
/// next start would come on top of it. Who stops it and who starts it again: tests/Statewalk/models/service-restart.kdl.
/// </summary>
internal sealed class ServiceKeeper(Supervised kept, TimeProvider? clock = null)
{
    internal const string Always = "always", OnFailure = "on-failure", Never = "never";
    internal const string Stopped = "stopped", CrashLooping = "crash-looping", Ended = "ended";
    internal const string RequestExtension = ".restart", TakenExtension = ".restarting";
    internal const string AskedReason = "restarted via tman restart";
    internal const string StillLivesReason = "part of the ended command could not be ended, so the service is not started again";

    /// <param name="First">The wait after the first crash; each crash after it doubles the wait, up to <paramref name="Most"/>.</param>
    /// <param name="Stable">A command that ran this long starts the waits over.</param>
    /// <param name="Loop">This many crashes inside <paramref name="Window"/> are a crash loop, and it is not started again.</param>
    internal sealed record Times(TimeSpan First, TimeSpan Most, TimeSpan Stable, TimeSpan Window, int Loop)
    {
        internal static readonly Times Default = new(TimeSpan.FromSeconds(5), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(10), 3);

        /// <summary>The wait after the <paramref name="nth"/> crash in a row, counted from 1.</summary>
        internal TimeSpan WaitAfter(int nth)
        {
            var wait = First;
            for (var i = 1; i < nth && wait < Most; i++) wait *= 2;
            return wait < Most ? wait : Most;
        }
    }

    static readonly AsyncLocal<Times?> s_timesForTest = new();
    /// <summary>A test's own waits, for its async flow only.</summary>
    internal static Times? TimesForTest { get => s_timesForTest.Value; set => s_timesForTest.Value = value; }

    /// <summary>How often a service that waits looks for a stop or a restart, and says it is alive.</summary>
    static readonly TimeSpan LookEvery = TimeSpan.FromMilliseconds(500);

    readonly Times _times = TimesForTest ?? Times.Default;
    readonly TimeProvider _clock = clock ?? TimeProvider.System;
    /// <summary>When the crashes that still count were, on the monotonic clock: a wall clock that is set must neither make a loop nor hide one.</summary>
    readonly List<long> _crashes = [];
    int _inARow;
    long _endedAt;
    TimeSpan _wait;

    internal OutputTail Tail { get; } = new();

    /// <summary>The command ended, and the run goes on: <see cref="NextStart"/> says when.</summary>
    internal bool StartsAgain { get; private set; }

    internal static string ParseRule(string? raw, string label) =>
        raw is Always or OnFailure or Never ? raw : throw new FormatException($"bad {label} \"{raw}\": expected always, on-failure or never");

    // ── the request to restart ──────────────────────────────────────────────────────────────────

    internal static string RequestPath(string id) => Store.MarkerPath(id + RequestExtension);
    internal static void Ask(string id) => Store.WriteMark(RequestPath(id), AskedReason);
    internal static bool IsAsked(string id) => File.Exists(RequestPath(id));

    static string TakenPath(string id) => Store.MarkerPath(id + TakenExtension);

    /// <summary>
    /// A start is about to begin, and gives the restart asked for before it: the request goes under another name, so one that comes while the
    /// start is under way stands beside it and is not used up by it. False when none was asked for.
    /// </summary>
    internal static bool Take(string id)
    {
        if (!IsAsked(id)) return false;
        try { StoreRename.Replace(RequestPath(id), TakenPath(id)); }
        // whoever asked took it back, or it cannot be renamed just now: then it stands, and the command that comes up is restarted for it
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
        return true;
    }

    /// <summary>Asked for and not given yet. In this order: a request that is taken between the two looks is seen by the first.</summary>
    internal static bool IsPending(string id) => IsAsked(id) || File.Exists(TakenPath(id));

    /// <summary>What is left of requests, once the run is over.</summary>
    internal static void Forget(string id)
    {
        Store.Delete(RequestPath(id));
        Store.Delete(TakenPath(id));
    }

    // ── what an end of the command means ────────────────────────────────────────────────────────

    /// <summary>
    /// The command is up and its record says so, or it could not be started and the record says that: a restart that was asked for has been
    /// given either way. After the save, for whoever asked waits for the request to go and then reads the record.
    /// </summary>
    internal static void Given(string id) => Store.Delete(TakenPath(id));

    /// <summary>
    /// Judges one end of the command that no stop caused; called once for each. Every end nobody asked for counts as a crash, exit 0 too under
    /// <c>always</c>: a server that leaves at once with 0 loops as well. True when it is to be started again.
    /// </summary>
    /// <param name="asked">A person asked for the restart: no crash, and those before it are forgotten.</param>
    internal bool Judge(bool asked, bool failed, TimeSpan ran, DateTime nowUtc)
    {
        _endedAt = _clock.GetTimestamp();
        if (asked)
        {
            Forget();
            _wait = TimeSpan.Zero;
            return StartsAgain = true;
        }
        if (kept.Restart == Never || (kept.Restart == OnFailure && !failed)) return StartsAgain = false;
        if (ran >= _times.Stable) _inARow = 0;
        _inARow++;
        _crashes.RemoveAll(at => _clock.GetElapsedTime(at, _endedAt) > _times.Window);
        _crashes.Add(_endedAt);
        kept.CrashesUtc.Add(nowUtc);
        if (kept.CrashesUtc.Count > _crashes.Count) kept.CrashesUtc.RemoveRange(0, kept.CrashesUtc.Count - _crashes.Count);
        _wait = _times.WaitAfter(_inARow);
        return StartsAgain = _crashes.Count < _times.Loop;
    }

    bool Loops => _crashes.Count >= _times.Loop;

    void Forget()
    {
        _crashes.Clear();
        kept.CrashesUtc.Clear();
        _inARow = 0;
    }

    /// <summary>Nothing says yet that the run goes on: a start is under way, or what <see cref="Judge"/> let go on is over after all.</summary>
    internal void Reset() => StartsAgain = false;

    /// <summary>
    /// Writes one end of the command into the record, which already says how the command ended: as the wait for the next start, or as the
    /// end of the run.
    /// </summary>
    internal void Write(RunRecord r, bool asked, TimeSpan ran, DateTime nowUtc)
    {
        var why = asked ? AskedReason : r.KillReason ?? (r.ExitCode is { } code ? $"exit {code}" : Runner.ExitStatusUnknownReason);
        kept.LastExit = new ServiceExit { AtUtc = nowUtc, ExitCode = r.ExitCode, Reason = why, Output = Tail.Take() };
        if (StartsAgain)
        {
            kept.RestartAtUtc = nowUtc + _wait;
            kept.RanBeforeSeconds = Math.Round(kept.RanBeforeSeconds + ran.TotalSeconds, 1);
            r.FirstStartUtc ??= r.StartedUtc;
            r.State = RunState.Running;
            // nothing of the ended command: no process, no outcome, and nothing it uses
            (r.Pid, r.ChildStartUtc, r.ChildStartTicks) = (0, null, null);
            (r.ExitCode, r.ExitHint, r.KillReason, r.CulledBy) = (null, null, null, null);
            (r.CurrentMemMb, r.CurrentCores, r.MemNeedNowMb, r.MemGrowthNowMbPerMin, r.ActiveUtc) = (null, null, null, null, null);
            (r.RoomHeldMb, r.RoomBackUtc, r.RoomWaitedSeconds) = (null, null, null);
            return;
        }
        if (Loops && !r.KillRequested && !IsStop(r))
        {
            kept.End = CrashLooping;
            r.State = RunState.Killed;
            r.CulledBy = null;
            r.ExitCode = null;
            r.KillReason = $"crash loop: it ended {_crashes.Count} times within {Canon.Duration(_times.Window)}, the last time with: {why}";
            return;
        }
        kept.End = IsStop(r) ? Stopped : Ended;
    }

    /// <summary>`tman kill` and Ctrl+C mean the service; a signal to tman itself means tman, and whoever sent it may start the service again.</summary>
    static bool IsStop(RunRecord r) => r.KillRequested || (r.State == RunState.Killed && (r.KillReason is Interrupted or Cancelled));
    /// <summary>A Ctrl+C, seen by the running command's tman, or just before that listened for it.</summary>
    internal const string Interrupted = "interrupted", Cancelled = "cancelled";

    /// <summary>What tman says when the command has ended and is started again.</summary>
    internal string Says(string why) => _wait == TimeSpan.Zero
        ? $"tman: {why}: the service starts again"
        : $"tman: the service ended ({why}): it starts again in {Canon.Duration(_wait)} (crash {_crashes.Count} of {_times.Loop} within {Canon.Duration(_times.Window)})";

    // ── between two starts ──────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Waits for the next start. Null when it is due; else the run ended meanwhile, its outcome is on disk, and this is its exit. A stop is
    /// looked for before anything else and once more right before the start, so it wins over the wait and over a restart; one that comes after
    /// that look is seen by the running command's own tman.
    /// </summary>
    internal async Task<int?> NextStart(RunRecord r, RunLog? log, CancellationToken ct)
    {
        // containers it left up would share a name or a port with the next start's own
        Containers.AfterStop(r);
        while (true)
        {
            if (Store.ReadKillRequest(r.Id) is { } requested) return Over(() => r.EndOnKillRequest(requested));
            if (ct.IsCancellationRequested)
                return Over(() => (r.State, r.KillReason) = (RunState.Killed, Interrupt.StopWords ?? Interrupted));
            if (IsAsked(r.Id))
            {
                Forget();
                break;
            }
            var left = _wait - _clock.GetElapsedTime(_endedAt);
            if (left <= TimeSpan.Zero) break;
            r.HeartbeatUtc = _clock.GetUtcNow().UtcDateTime;
            // one held off by another process is saved at the next look
            Store.SaveLive(r);
            try { await Task.Delay(left < LookEvery ? left : LookEvery, ct); }
            catch (OperationCanceledException) { }
        }
        kept.Restarts++;
        kept.RestartAtUtc = null;
        return null;

        int Over(Action end)
        {
            StartsAgain = false;
            end();
            kept.RestartAtUtc = null;
            kept.End = IsStop(r) ? Stopped : Ended;
            r.HeartbeatUtc = _clock.GetUtcNow().UtcDateTime;
            // an earlier stop, of a command that is long gone
            (r.StopAskedUtc, r.StopAskedFor, r.StopOutcome) = (null, null, null);
            Runner.SaveOutcome(r, log);
            Forget(r.Id);
            Containers.AfterRun(r);
            return Runner.ExitCodeFor(r);
        }
    }

    // ── what others read ────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// The <c>supervised.state</c> of a run; null while it waits in its queue for its first start. One that ended in that queue has no
    /// <see cref="Supervised.End"/>: a Ctrl+C there is a stop too, and a signal or a caller that went is named after the same words.
    /// </summary>
    internal static string? StateOf(RunRecord r) => r switch
    {
        { Supervised: null } => null,
        { State: RunState.Queued } => null,
        { IsFinished: true } => r.Supervised.End ?? (r.KillRequested || r.KillReason == Admission.CancelledReason ? Stopped : Ended),
        { StopAskedUtc: not null, StopOutcome: null } => "stopping",
        { Pid: 0 } => "waiting-to-restart",
        _ => "running",
    };

    /// <summary>
    /// Since when an admitted run is at its work: a service that was started again takes its memory from nothing again, however long ago it
    /// was admitted. Null for a run that is not admitted.
    /// </summary>
    internal static DateTime? AtWorkSince(RunRecord r) =>
        r is { AdmittedUtc: { } admitted, Supervised.Restarts: > 0 } && r.StartedUtc > admitted ? r.StartedUtc : r.AdmittedUtc;

    internal static int CrashesNow(Supervised s, DateTime nowUtc) => s.CrashesUtc.Count(at => nowUtc - at <= Times.Default.Window);

    // ── tman restart ────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// `tman restart`: leaves the request and waits until the run's own tman has given it, for that one alone starts the command. Says what came of it.
    /// </summary>
    internal static bool Restart(RunRecord r)
    {
        var who = r.Name ?? r.Id;
        bool Refuse(string why) { Console.Error.WriteLine($"tman: {who} is not restarted: {why}"); return false; }
        if (r.Supervised is null) return Refuse("only a run started with --service can be, by a tman that knows how");
        if (r.State == RunState.Queued) return Refuse("it still waits in its queue for its first start");
        if (Store.ReadKillRequest(r.Id) is not null) return Refuse("it is being stopped");
        Ask(r.Id);
        // its grace, what is left of its tree, its containers, and the start
        var most = TimeSpan.FromSeconds(r.StopGraceSeconds ?? 0) + TimeSpan.FromSeconds(45);
        var since = Stopwatch.GetTimestamp();
        while (true)
        {
            var given = !IsPending(r.Id);
            var read = Store.TryLoad(r.Id, out var now);
            if (read && now is not { IsFinished: false })
            {
                Forget(r.Id);
                return Refuse($"it ended ({now?.KillReason ?? "its record is gone"})");
            }
            if (read && given && now is { Pid: > 0 })
            {
                Console.WriteLine($"tman: restarted {who} (pid {now.Pid})");
                return true;
            }
            if (read && given && now is { Pid: 0, Supervised.LastExit: { } last }) return Refuse($"it was started and ended again ({last.Reason})");
            if (!Reaper.RunnerAlive(r) || Stopwatch.GetElapsedTime(since) > most)
                return Refuse("its tman has not answered; see `tman list`");
            Thread.Sleep(50);
        }
    }
}

/// <summary>The last of what a command said, from both its streams as they came: enough for <see cref="ServiceExit.Output"/>.</summary>
internal sealed class OutputTail
{
    internal const int Lines = 8, Chars = 1200;
    readonly object _gate = new();
    string _last = "";

    internal void Write(ReadOnlySpan<char> chunk)
    {
        lock (_gate)
        {
            // trailing line ends do not count as lines, so more than the limit is kept until it is taken
            const int keep = 2 * Chars;
            _last = chunk.Length >= keep ? chunk[^keep..].ToString() : string.Concat(_last.AsSpan(Math.Max(0, _last.Length + chunk.Length - keep)), chunk);
        }
    }

    /// <summary>At most the last <see cref="Lines"/> lines and <see cref="Chars"/> characters, and nothing of them for the next start; null when it said nothing.</summary>
    internal string? Take()
    {
        string said;
        lock (_gate) (said, _last) = (_last, "");
        var lines = said.ReplaceLineEndings("\n").TrimEnd().Split('\n');
        var text = string.Join('\n', lines.TakeLast(Lines));
        if (text.Length > Chars) text = text[^Chars..];
        // cut inside a pair, its second half alone is no character
        if (text.Length > 0 && char.IsLowSurrogate(text[0])) text = text[1..];
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }
}
