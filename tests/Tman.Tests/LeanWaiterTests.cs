using System.Diagnostics;
using System.Text.RegularExpressions;
using Tman;
using Xunit;

namespace Tman.Tests;

/// <summary>
/// A queued run is a waiter that does not decide its own admission: one pass at a time (see
/// <see cref="Arbiter"/>) admits the line, and a waiter reads only its own record. On build3
/// (2026-12-12) ~28 queued runs held 51-81 MB each and re-read a 4,300-record store on every event.
/// These drive real tman processes — the apphost, so a waiter starts its passes as `tman _arbitrate`
/// the way a published tman does — and pin what a supervisor sees of a queued run: arrival order, the
/// lines fleet-run reads on stderr, `tman kill` and SIGTERM ending a wait, and the queue-timeout.
/// </summary>
[Collection("cwd")]
public sealed class LeanWaiterTests : IDisposable
{
    readonly TempDir _home = new();
    readonly TempDir _proj = new();
    readonly string? _prevHome = Environment.GetEnvironmentVariable("TMAN_HOME");
    readonly string? _prevParent = Environment.GetEnvironmentVariable(Runner.ParentIdEnvVar);
    readonly Func<string[]?> _prevHost = Arbiter.PassHost;
    readonly List<Process> _procs = [];

    static string Apphost => Path.Combine(AppContext.BaseDirectory, "tman");

    public LeanWaiterTests()
    {
        Environment.SetEnvironmentVariable("TMAN_HOME", _home.Path);
        Environment.SetEnvironmentVariable(Runner.ParentIdEnvVar, null);
        _home.WriteFile("tman.kdl", "queue \"q\" {\n    cores 1\n    mem 1g\n}\n");
    }

    public void Dispose()
    {
        Arbiter.PassHost = _prevHost;
        foreach (var p in _procs)
        {
            try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            p.Dispose();
        }
        Environment.SetEnvironmentVariable("TMAN_HOME", _prevHome);
        Environment.SetEnvironmentVariable(Runner.ParentIdEnvVar, _prevParent);
        _home.Dispose();
        _proj.Dispose();
    }

    /// <summary>A tman apphost run, its stderr collected as fleet-run collects it.</summary>
    sealed record Waiter(Process Proc, System.Text.StringBuilder Err);

    Waiter Start(params string[] args) => StartAt(Apphost, args);

    Waiter StartAt(string program, string[] args)
    {
        var psi = new ProcessStartInfo(program)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            WorkingDirectory = _proj.Path,
            UseShellExecute = false,
        };
        psi.Environment["TMAN_HOME"] = _home.Path;
        foreach (var name in new[] { Runner.ParentIdEnvVar, "TMAN_LABELS", "CLAUDE_CODE_SESSION_ID" }) psi.Environment.Remove(name);
        foreach (var a in args) psi.ArgumentList.Add(a);
        var proc = Process.Start(psi)!;
        _procs.Add(proc);
        var err = new System.Text.StringBuilder();
        proc.ErrorDataReceived += (_, e) => { if (e.Data is { } d) lock (err) err.AppendLine(d); };
        proc.OutputDataReceived += (_, _) => { };
        proc.BeginErrorReadLine();
        proc.BeginOutputReadLine();
        return new Waiter(proc, err);
    }

    static string Text(Waiter w) { lock (w.Err) return w.Err.ToString(); }

    /// <summary>
    /// A queued run in queue q costing 1 core and 512 MB, which writes <paramref name="marker"/> once it
    /// starts. Named after its marker: unnamed runs of one command in one project share a bucket, whose
    /// `max-parallel` (2) would hold a third in the bucket's wait before it ever joined the queue.
    /// </summary>
    Waiter Queue(string marker, params string[] extra) =>
        Start(["run", "--name", marker, "--queue", "q", "--cores", "1", "--mem", "512m", .. extra, "--", "touch", Path.Combine(_proj.Path, marker)]);

    static async Task<RunRecord> Await(Func<RunRecord, bool> match, TimeSpan? within = null)
    {
        var deadline = Stopwatch.GetTimestamp() + (long)(Stopwatch.Frequency * (within ?? TimeSpan.FromSeconds(20)).TotalSeconds);
        while (Stopwatch.GetTimestamp() < deadline)
        {
            if (Store.LoadAll().FirstOrDefault(match) is { } r) return r;
            await Task.Delay(50);
        }
        throw new TimeoutException("no matching run record in time");
    }

    /// <summary>Waits until the run started by <paramref name="w"/> is in line, and returns its record.</summary>
    static Task<RunRecord> InLine(Waiter w) =>
        Await(r => r.RunnerPid == w.Proc.Id && r is { State: RunState.Queued, AdmittedUtc: null } && r.Waiting is not null);

    void Occupy(string id, double cores, long memMb)
    {
        var me = ProcUtil.OwnStart();
        Store.Save(new RunRecord
        {
            Id = id, Command = "/bin/sh", Args = [], Group = "occupy@" + _home.Path, State = RunState.Running,
            Queue = "q", AdmittedUtc = DateTime.UtcNow, AdmittedCores = cores, AdmittedMemMb = memMb,
            QueuedUtc = DateTime.UtcNow, StartedUtc = DateTime.UtcNow, HeartbeatUtc = DateTime.UtcNow,
            Cwd = "/tmp", Pid = Environment.ProcessId, ChildStartUtc = me.Utc, ChildStartTicks = me.Ticks,
            RunnerPid = Environment.ProcessId, RunnerStartUtc = me.Utc, RunnerStartTicks = me.Ticks,
        });
    }

    static void Clear(string id)
    {
        var r = Store.Load(id)!;
        r.State = RunState.Killed;
        r.KillReason = "test";
        Store.Save(r);
    }

    static async Task<int> Exit(Waiter w, TimeSpan within)
    {
        using var deadline = new CancellationTokenSource(within);
        await w.Proc.WaitForExitAsync(deadline.Token);
        return w.Proc.ExitCode;
    }

    // what fleet-run and a person read on a queued run's stderr: the form is fixed, the figures vary
    static readonly Regex QueuedLine = new(
        @"^tman: queued for 'q' \(needs 1 cores, 512MB; budget 1 cores, 1\.0GB, queue-timeout \S+\)$", RegexOptions.Multiline);
    static readonly Regex AdmittedLine = new(@"^tman: admitted to 'q' after \S+$", RegexOptions.Multiline);

    [UnixFact("runs real tman apphosts")]
    public async Task QueuedRunsInSeveralProcesses_StartInArrivalOrder_AndSayTheirLines()
    {
        Occupy("occupy000001", cores: 1, memMb: 1024);
        // each joins only once the one before it is in line, so the arrival order is known; each costs
        // the whole budget, so they can only start one at a time
        var waiters = new List<(Waiter W, RunRecord R)>();
        for (var i = 0; i < 4; i++)
        {
            var w = Queue($"started{i}");
            waiters.Add((w, await InLine(w)));
        }
        await Task.Delay(500);
        for (var i = 0; i < waiters.Count; i++)
            Assert.False(File.Exists(Path.Combine(_proj.Path, $"started{i}")), $"waiter {i} started while the budget was held");
        var cleared = DateTime.UtcNow;
        Clear("occupy000001");

        foreach (var (w, _) in waiters) Assert.Equal(0, await Exit(w, TimeSpan.FromSeconds(60)));
        var ended = waiters.Select(x => Store.Load(x.R.Id)!).ToList();
        // admitted in the order they joined, every one after the budget was freed
        for (var i = 0; i < ended.Count; i++)
        {
            Assert.Equal(RunState.Exited, ended[i].State);
            Assert.True(ended[i].AdmittedUtc >= cleared, $"waiter {i} was admitted before the budget was freed");
            if (i > 0) Assert.True(ended[i].AdmittedUtc > ended[i - 1].AdmittedUtc, $"waiter {i} started before waiter {i - 1}");
            Assert.True(ended[i].Arbitrated);
        }
        foreach (var (w, _) in waiters)
        {
            var err = Text(w);
            Assert.True(QueuedLine.IsMatch(err), err);
            Assert.True(AdmittedLine.IsMatch(err), err);
        }
    }

    [UnixFact("runs real tman apphosts")]
    public async Task AWaiter_MakesOnlyItsJoiningPass_AndIsAdmittedByPassesItStartsInOtherProcesses()
    {
        Occupy("occupy000001", cores: 1, memMb: 1024);
        // every pass after the joining one runs as `tman _arbitrate`, as it does under a published tman
        Arbiter.PassHost = () => [Apphost];
        Admission.ResetAttemptsForTest();
        var record = Runner.NewRecord("go", ["test"], new Caps(), "lean", null, "lean@/l", "/tmp");
        var q = Config.Queue("q") with { Timeout = TimeSpan.FromSeconds(30) };
        var claim = Admission.ClaimAdmission(record, q, new Admission.AdmissionCost(1, 512), false, null, null, default);

        await Await(r => r.Id == record.Id && r.Waiting is not null);
        // a queue event with no room behind it: the wake runs a pass, in another process
        Store.TouchQueue(Admission.QueueKey("q"));
        await Task.Delay(1_000);
        Assert.False(claim.IsCompleted, "the waiter was admitted while the budget was held");
        Clear("occupy000001");

        Assert.True(await claim.WaitAsync(TimeSpan.FromSeconds(20)));
        Assert.NotNull(record.AdmittedUtc);
        // the waiter itself read the store for one pass only: the one it made as it joined
        Assert.Equal(1, Interlocked.Read(ref Admission.AttemptsForTest));
        Clear(record.Id);
    }

    [UnixFact("starts a shell script as the pass")]
    public async Task APassWhoseProgramIsReplacedAsItStarts_IsMadeInTheWaitersOwnProcess()
    {
        var refuses = Path.Combine(_proj.Path, "refuses");
        File.WriteAllText(refuses, "#!/bin/sh\nexit 64\n");
        File.SetUnixFileMode(refuses, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        // still the program at its path: its failure is the pass's
        Arbiter.PassHost = () => [refuses];
        Assert.Equal(Arbiter.Outcome.Failed, await Arbiter.RunPass("q", null, default));

        // there when it was looked at, another one by the time it had failed
        var looks = 0;
        Arbiter.PassHost = () => looks++ == 0 ? [refuses] : null;
        Assert.Equal(Arbiter.Outcome.Done, await Arbiter.RunPass("q", null, default));
    }

    [Fact]
    public void APassInTheWaitersOwnProcess_ThatFails_DoesNotEndTheWaiter()
    {
        Assert.Equal(Arbiter.Outcome.Failed, Arbiter.InProcess("q", () => throw new KnownError("another run's record cannot be written", [], Runner.ExitStoreUnwritable)));
        Assert.Equal(Arbiter.Outcome.Done, Arbiter.InProcess("q", () => Arbiter.Outcome.Done));
    }

    /// <summary>
    /// The file a waiter was started from is known by its length and its time. One that differs in either is another program, and the waiter passes by
    /// itself. One that differs in neither is taken for its own: that it is then started, and refuses, shows that a waiter does pass through its file.
    /// </summary>
    [UnixTheory("runs a real tman apphost and replaces it while its run waits")]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task AWaiter_WhoseProgramIsReplacedByOneThatCannotPass_IsStillAdmitted(bool sameLength, bool sameTime)
    {
        using var installed = new TempDir();
        foreach (var file in Directory.GetFiles(AppContext.BaseDirectory, "*tman*")) File.Copy(file, Path.Combine(installed.Path, Path.GetFileName(file)));
        var program = Path.Combine(installed.Path, "tman");
        Occupy("occupy000001", cores: 1, memMb: 1024);
        var w = StartAt(program, ["run", "--name", "across", "--queue", "q", "--cores", "1", "--mem", "512m", "--", "touch", Path.Combine(_proj.Path, "across")]);
        await InLine(w);
        // a pass it starts from its path: before the first of them it has not read that path, and passes in process whatever is there
        // (the pass marks the queue after it has written the waiter's note, so the note alone does not say that the mark is there)
        string[] marks = [];
        for (var i = 0; i < 200 && marks.Length == 0; i++)
        {
            marks = Directory.GetFiles(_home.Path, "*-gate.arb", SearchOption.AllDirectories);
            if (marks.Length == 0) await Task.Delay(50);
        }
        var mark = Assert.Single(marks);
        var joined = File.GetLastWriteTimeUtc(mark);
        Store.TouchQueue(Admission.QueueKey("q"));
        for (var i = 0; i < 200 && File.GetLastWriteTimeUtc(mark) == joined; i++) await Task.Delay(50);
        Assert.NotEqual(joined, File.GetLastWriteTimeUtc(mark));

        var own = new FileInfo(program);
        const string refuses = "#!/bin/sh\nexit 64\n";
        File.WriteAllText(program + ".next", sameLength ? refuses.PadRight((int)own.Length, '\n') : refuses);
        File.SetLastWriteTimeUtc(program + ".next", sameTime ? own.LastWriteTimeUtc : own.LastWriteTimeUtc.AddMinutes(1));
        File.SetUnixFileMode(program + ".next", UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        File.Move(program + ".next", program, overwrite: true);
        Clear("occupy000001");

        if (sameLength && sameTime)
        {
            for (var i = 0; i < 600 && !Text(w).Contains("failed (exit 64)"); i++) await Task.Delay(50);
            Assert.Contains("the admission pass for queue 'q' failed (exit 64)", Text(w));
            return;
        }
        Assert.Equal(0, await Exit(w, TimeSpan.FromSeconds(30)));
        Assert.True(File.Exists(Path.Combine(_proj.Path, "across")));
    }

    [UnixFact("runs real tman apphosts")]
    public async Task AReservationHeldByALeanWaiter_StillDrainsTheQueue()
    {
        _home.WriteFile("tman.kdl", "queue \"q\" {\n    cores 8\n    mem 8g\n}\n");
        Arbiter.PassHost = () => [Apphost];
        Occupy("occupy000001", cores: 4, memMb: 4096);
        var q = Config.Queue("q") with { Timeout = TimeSpan.FromSeconds(30) };
        var reserver = Runner.NewRecord("go", ["test"], new Caps(), "big", null, "big@/b", "/tmp");
        var claim = Admission.ClaimAdmission(reserver, q, new Admission.AdmissionCost(8, 8192), false, null, null, default, reserve: true);
        await Await(r => r.Id == reserver.Id && r.ReservedUtc is not null);

        // a later run that fits beside the admitted one waits behind the reservation
        var small = Runner.NewRecord("go", ["test"], new Caps(), "small", null, "small@/s", "/tmp");
        Assert.False(await Admission.ClaimAdmission(small, q with { Timeout = TimeSpan.FromSeconds(1) },
            new Admission.AdmissionCost(1, 512), false, null, null, default), "a later run was admitted ahead of a reservation");

        Clear("occupy000001");
        Assert.True(await claim.WaitAsync(TimeSpan.FromSeconds(20)), "the reserver did not start once the queue drained");
        Clear(reserver.Id);
    }

    [UnixFact("runs real tman apphosts and kills one by name")]
    public async Task AQueuedRun_EndsOnTmanKill_WithExit75_WithoutStarting()
    {
        Occupy("occupy000001", cores: 1, memMb: 1024);
        var w = Queue("started");
        var queued = await InLine(w);

        Assert.Equal(0, await Program.Main(["kill", queued.Id]));
        Assert.Equal(Runner.ExitStoppedByTman, await Exit(w, TimeSpan.FromSeconds(15)));
        var ended = Store.Load(queued.Id)!;
        Assert.True(ended.KillRequested);
        Assert.Null(ended.AdmittedUtc);
        Assert.Contains("tman: killed via tman kill", Text(w));
        Clear("occupy000001");
        await Task.Delay(500);
        Assert.False(File.Exists(Path.Combine(_proj.Path, "started")));
    }

    [UnixFact("signals a real tman apphost with SIGTERM")]
    public async Task SIGTERM_ToAQueuedRun_GivesUpItsPlace()
    {
        // fleet-run's lifeline ends a queued run with SIGTERM when its caller goes; the run behind it
        // must then be first in line, and the signalled one must never start
        Occupy("occupy000001", cores: 1, memMb: 1024);
        var first = Queue("first");
        var firstRecord = await InLine(first);
        var second = Queue("second");
        await InLine(second);

        using (var term = Process.Start("kill", ["-TERM", first.Proc.Id.ToString()])) await term.WaitForExitAsync();
        await Exit(first, TimeSpan.FromSeconds(15));
        Clear("occupy000001");

        Assert.Equal(0, await Exit(second, TimeSpan.FromSeconds(30)));
        Assert.True(File.Exists(Path.Combine(_proj.Path, "second")));
        Assert.False(File.Exists(Path.Combine(_proj.Path, "first")), "a run that was sent SIGTERM while queued started");
        var gone = Store.Load(firstRecord.Id)!;
        Assert.Null(gone.AdmittedUtc);
        // it ended its own record: before, the sweep found it still queued and wrote "runner died while queued"
        Assert.Equal($"{Admission.CancelledReason}: terminated", gone.KillReason);
        Assert.Contains("tman: cancelled while queued: terminated", Text(first));
        Assert.Equal(new RunOutcome.Verdict(RunOutcome.Cancelled, "cancelled", "owner"), RunOutcome.Of(gone));
    }

    [UnixFact("runs a real tman apphost")]
    public async Task AQueuedRun_GivesUpAtItsQueueTimeout_WithExit75()
    {
        Occupy("occupy000001", cores: 1, memMb: 1024);
        var w = Queue("started", "--queue-timeout", "2s");
        var queued = await InLine(w);

        Assert.Equal(Runner.ExitStoppedByTman, await Exit(w, TimeSpan.FromSeconds(15)));
        var ended = Store.Load(queued.Id)!;
        Assert.True(ended.QueueTimedOut);
        Assert.InRange(ended.QueuedSeconds ?? 0, 1.5, 10);
        Assert.Contains("tman: queue timeout waiting for queue 'q'", Text(w));
        Assert.False(File.Exists(Path.Combine(_proj.Path, "started")));
    }
}
