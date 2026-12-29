using System.Diagnostics;
using Tman;
using Xunit;

namespace Tman.Tests;

/// <summary>
/// What may hold the head of a queue: a waiter whose caller is gone may not (it leaves the line), a booking
/// above what the queue can ever hold is cut to the budget, and a starving head that cannot start yet lets
/// runs predicted to be done before it could start go past it (backfill). build3 and beagle-ab, 2026-12-07.
/// </summary>
[Collection("cwd")]
[Trait("Tier", "long")]
public sealed class QueueHeadTests : IDisposable
{
    readonly TempDir _home = new();
    readonly string? _prevHome = Environment.GetEnvironmentVariable("TMAN_HOME");
    readonly string? _prevParent = Environment.GetEnvironmentVariable(Runner.ParentIdEnvVar);
    readonly string _prevCwd = Directory.GetCurrentDirectory();
    readonly TimeSpan _prevBound = Admission.StarvationBound;

    public QueueHeadTests()
    {
        Environment.SetEnvironmentVariable("TMAN_HOME", _home.Path);
        Environment.SetEnvironmentVariable(Runner.ParentIdEnvVar, null);
    }

    public void Dispose()
    {
        Admission.StarvationBound = _prevBound;
        if (Directory.Exists(_prevCwd)) Directory.SetCurrentDirectory(_prevCwd);
        foreach (var r in Store.LoadAll().Where(r => !r.IsFinished && r.Pid != Environment.ProcessId && r.RunnerPid != Environment.ProcessId))
            Reaper.KillRun(r, "test cleanup");
        Environment.SetEnvironmentVariable("TMAN_HOME", _prevHome);
        Environment.SetEnvironmentVariable(Runner.ParentIdEnvVar, _prevParent);
        _home.Dispose();
    }

    // ---- a waiter whose caller is gone leaves the line ----

    [UnixFact("runs a real tman apphost and closes its output pipes")]
    public async Task AWaiterWhoseCallerStoppedReadingItsOutput_LeavesTheQueueWithoutStarting()
    {
        // beagle-ab, 2026-12-07: a killed fleet-run's run stayed queued for 1h16m at the head of the queue;
        // its ssh session had closed, so nobody would ever read what it ran
        _home.WriteFile("tman.kdl", "queue \"default\" {\n    cores 1\n    mem 1g\n}\n");
        Occupy("occupy000001", cores: 1, memMb: 1024, queue: "default");
        using var proj = new TempDir();
        var marker = Path.Combine(proj.Path, "started");

        var psi = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "tman"))
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            WorkingDirectory = proj.Path,
        };
        psi.Environment["TMAN_HOME"] = _home.Path;
        psi.Environment.Remove(Runner.ParentIdEnvVar);
        foreach (var a in new[] { "run", "--queue", "default", "--cores", "1", "--mem", "512m", "--", "touch", marker })
            psi.ArgumentList.Add(a);
        using var proc = Process.Start(psi)!;
        try
        {
            var queued = await Await(r => r.Queue == "default" && r.State == RunState.Queued && r.AdmittedUtc is null);
            // the caller goes: both of its read ends close, as ssh's do when its client is killed
            proc.StandardOutput.BaseStream.Dispose();
            proc.StandardError.BaseStream.Dispose();
            // one idle backstop (10s) at most, plus slack
            var ended = await Await(r => r.Id == queued.Id && r.IsFinished, TimeSpan.FromSeconds(25));
            Assert.Equal(RunState.Killed, ended.State);
            Assert.Contains("caller is gone", ended.KillReason);
            Assert.True(proc.WaitForExit(10_000), "tman kept waiting after its caller went");

            // the run never started, even once there is room
            Clear("occupy000001");
            await Task.Delay(500);
            Assert.False(File.Exists(marker), "the run started for a caller that was gone");
        }
        finally
        {
            if (!proc.HasExited) proc.Kill(entireProcessTree: true);
        }
    }

    [UnixFact("runs a real tman apphost")]
    public async Task AWaiterWhoseCallerStillReads_KeepsItsPlace()
    {
        _home.WriteFile("tman.kdl", "queue \"default\" {\n    cores 1\n    mem 1g\n}\n");
        Occupy("occupy000001", cores: 1, memMb: 1024, queue: "default");
        using var proj = new TempDir();
        var psi = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "tman"))
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = proj.Path,
        };
        psi.Environment["TMAN_HOME"] = _home.Path;
        psi.Environment.Remove(Runner.ParentIdEnvVar);
        foreach (var a in new[] { "run", "--queue", "default", "--cores", "1", "--mem", "512m", "--", "true" })
            psi.ArgumentList.Add(a);
        using var proc = Process.Start(psi)!;
        var stderr = proc.StandardError.ReadToEndAsync();
        var stdout = proc.StandardOutput.ReadToEndAsync();
        try
        {
            var queued = await Await(r => r.Queue == "default" && r.State == RunState.Queued);
            await Task.Delay(TimeSpan.FromSeconds(12));   // past one idle backstop
            Assert.False(Store.Load(queued.Id)!.IsFinished, "a waiter whose caller still reads it left the line");
            Clear("occupy000001");
            Assert.True(proc.WaitForExit(20_000));
            Assert.Equal(0, proc.ExitCode);
        }
        finally
        {
            if (!proc.HasExited) proc.Kill(entireProcessTree: true);
            await Task.WhenAll(stderr, stdout);
        }
    }

    // ---- a booking above what the queue can ever hold ----

    [Fact]
    public void ABookingAboveTheQueuesBudget_IsCutToTheBudget()
    {
        _home.WriteFile("tman.kdl", "queue \"q\" {\n    cores 8\n    mem 12g\n}\n");
        var q = Config.Queue("q");
        var cost = Admission.ExpectedCost(
            Runner.NewRecord("go", ["test"], new Caps(), "t", null, "t@/a", "/a"), q, aliasCores: 16, aliasMemMb: 16 * 1024);
        Assert.Equal(8, cost.Cores);
        Assert.Equal(12 * 1024, cost.MemMb);
        // within the budget nothing changes
        var small = Admission.ExpectedCost(
            Runner.NewRecord("go", ["test"], new Caps(), "t", null, "t@/b", "/b"), q, aliasCores: 2, aliasMemMb: 2048);
        Assert.Equal(2, small.Cores);
        Assert.Equal(2048, small.MemMb);
    }

    // ---- backfill past a starving head ----

    static Admission.AdmissionCost Small => new(1, 512);

    RunRecord Candidate(double? wallSeconds)
    {
        var r = Runner.NewRecord("go", ["test"], new Caps(), "small", null, "small@/s", "/tmp");
        if (wallSeconds is { } w) r.Prediction = new History.Prediction { WallSeconds = w, Cores = 1, MemMb = 512 };
        return r;
    }

    NamedQueue StarvingHeadBehind(double? admittedWallSeconds, TimeSpan admittedAgo = default)
    {
        _home.WriteFile("tman.kdl", "queue \"q\" {\n    cores 4\n    mem 4g\n}\n");
        Admission.StarvationBound = TimeSpan.FromMilliseconds(100);
        // a finite run holds 3 of 4 cores and GiB; it is predicted to run 10 minutes
        Occupy("occupy000001", cores: 3, memMb: 3 * 1024, wallSeconds: admittedWallSeconds, admittedAgo: admittedAgo);
        // the head needs the whole queue, and has starved: it reserves the budget
        Wait("largewaiting1", cost: (4, 4 * 1024), joinedAgo: TimeSpan.FromSeconds(1));
        return Config.Queue("q") with { Timeout = TimeSpan.FromMilliseconds(400) };
    }

    [UnixFact("writes records this process's runner owns")]
    public async Task ARunPredictedToBeDoneBeforeAStarvingHeadCouldStart_GoesPastIt()
    {
        var q = StarvingHeadBehind(admittedWallSeconds: 600);
        var quick = Candidate(wallSeconds: 60);
        Assert.True(await Admission.ClaimAdmission(quick, q, Small, false, null, null, default),
            "a one-minute run waited behind a head that cannot start for ten");
    }

    [UnixFact("writes records this process's runner owns")]
    public async Task ARunThatWouldOutlastTheHeadsStart_StillWaits()
    {
        var q = StarvingHeadBehind(admittedWallSeconds: 600);
        Assert.False(await Admission.ClaimAdmission(Candidate(wallSeconds: 3600), q, Small, false, null, null, default),
            "an hour-long run went past a head that could start in ten minutes");
        Assert.False(await Admission.ClaimAdmission(Candidate(wallSeconds: null), q, Small, false, null, null, default),
            "a run with no predicted duration went past a starving head");
    }

    [UnixFact("writes records this process's runner owns")]
    public async Task NothingGoesPastAStarvingHead_WhenWhatHoldsItIsAHoldThatNeverEnds()
    {
        var q = StarvingHeadBehind(admittedWallSeconds: null);
        var hold = Store.Load("occupy000001")!;
        hold.Hold = true;   // not a CI job's hold with a recorded duration: it stays
        Store.Save(hold);
        Assert.False(await Admission.ClaimAdmission(Candidate(wallSeconds: 1), q, Small, false, null, null, default),
            "a run went past a starving head whose blocker never ends");
    }

    // build3, 2026-12-20: 20 runs waited behind a 10 GB head, 28 cores idle, because a run of no history stood in its way. Since 0.28 a blocker
    // with no history, or past its p90, is expected to take its age again (at least 2 minutes): only a run that ends before then goes past.
    [UnixFact("writes records this process's runner owns")]
    public async Task ABlockerWithNoHistoryOrPastItsP90_IsExpectedToTakeItsAgeAgain_AndOnlyARunThatEndsFirstGoesPast()
    {
        var q = StarvingHeadBehind(admittedWallSeconds: null, admittedAgo: TimeSpan.FromMinutes(5));
        Assert.False(await Admission.ClaimAdmission(Candidate(wallSeconds: 3600), q, Small, false, null, null, default),
            "an hour-long run went past a head projected to start in five minutes");
        Assert.True(await Admission.ClaimAdmission(Candidate(wallSeconds: 1), q, Small, false, null, null, default),
            "a one-second run waited behind a head whose blocker has no history");

        Clear("occupy000001");
        Occupy("occupy000002", cores: 3, memMb: 3 * 1024, wallSeconds: 60, admittedAgo: TimeSpan.FromMinutes(5));   // overdue: the same
        Assert.False(await Admission.ClaimAdmission(Candidate(wallSeconds: 3600), q, Small, false, null, null, default),
            "an hour-long run went past a head whose blocker is overdue");
    }

    [UnixFact("writes records this process's runner owns")]
    public async Task KillQueued_TakesOnlyAWaitingRun_AndNoPassAdmitsItAfterwards()
    {
        _home.WriteFile("tman.kdl", "queue \"q\" {\n    cores 4\n    mem 4g\n}\n");
        Occupy("occupy000001", cores: 4, memMb: 4 * 1024);
        Wait("waiting00001", cost: (1, 1024), joinedAgo: TimeSpan.FromSeconds(1));
        var waiter = Store.Load("waiting00001")!;
        waiter.Arbitrated = true;
        waiter.Pid = 0;   // a waiter has no child; the helper names this process
        Store.Save(waiter);

        // an admitted run is never touched, whatever its caller read a moment ago
        Assert.Equal(3, await Program.Main(["kill", "occupy000001", "--queued"]));
        Assert.Equal(RunState.Running, Store.Load("occupy000001")!.State);
        Assert.Null(Store.ReadKillRequest("occupy000001"));
        Assert.Equal(3, await Program.Main(["kill", "nosuchrun0001", "--queued"]));

        // a pass holds the gate: the answer is "not done", never a guess
        using (Admission.ClaimGate(Admission.QueueKey("q"), TimeSpan.Zero))
        {
            Assert.Equal(1, await Program.Main(["kill", "waiting00001", "--queued"]));
            Assert.Null(Store.ReadKillRequest("waiting00001"));
        }

        Assert.Equal(0, await Program.Main(["kill", "waiting00001", "--queued", "--reason", "moved"]));
        // the room it waited for comes free before its runner has read the request: it still never starts
        Clear("occupy000001");
        Assert.Equal(Arbiter.Outcome.Done, Arbiter.Pass("q", null, TimeSpan.FromSeconds(2)));
        Assert.Null(Store.Load("waiting00001")!.AdmittedUtc);
        Assert.Equal(127, await Program.Main(["kill", "all", "--queued"]));
    }

    // ---- helpers ----

    static async Task<RunRecord> Await(Func<RunRecord, bool> match, TimeSpan? within = null)
    {
        var deadline = Stopwatch.GetTimestamp() + (long)(Stopwatch.Frequency * (within ?? TimeSpan.FromSeconds(15)).TotalSeconds);
        while (Stopwatch.GetTimestamp() < deadline)
        {
            if (Store.LoadAll().FirstOrDefault(match) is { } r) return r;
            await Task.Delay(50);
        }
        throw new TimeoutException("no matching run record in time");
    }

    void Occupy(string id, double cores, long memMb, string queue = "q", double? wallSeconds = null, TimeSpan admittedAgo = default)
    {
        var me = ProcUtil.OwnStart();
        var at = DateTime.UtcNow - admittedAgo;
        Store.Save(new RunRecord
        {
            Id = id, Command = "/bin/sh", Args = [], Group = "occupy@" + _home.Path, State = RunState.Running,
            Queue = queue, AdmittedUtc = at, AdmittedCores = cores, AdmittedMemMb = memMb,
            QueuedUtc = at, StartedUtc = at, HeartbeatUtc = DateTime.UtcNow,
            Cwd = "/tmp", Pid = Environment.ProcessId, ChildStartUtc = me.Utc, ChildStartTicks = me.Ticks,
            RunnerPid = Environment.ProcessId, RunnerStartUtc = me.Utc, RunnerStartTicks = me.Ticks,
            Prediction = wallSeconds is { } w ? new History.Prediction { WallSeconds = w, MedianWallSeconds = w, Cores = cores, MemMb = memMb } : null,
        });
    }

    void Clear(string id)
    {
        var r = Store.Load(id)!;
        r.State = RunState.Killed;
        r.KillReason = "test";
        Store.Save(r);
    }

    void Wait(string id, (double Cores, long MemMb) cost, TimeSpan joinedAgo)
    {
        var me = ProcUtil.OwnStart();
        Store.Save(new RunRecord
        {
            Id = id, Command = "/bin/sh", Args = [], Group = "wait@" + _home.Path, State = RunState.Queued,
            Queue = "q", AdmittedCores = cost.Cores, AdmittedMemMb = cost.MemMb,
            QueuedUtc = DateTime.UtcNow - joinedAgo, StartedUtc = DateTime.UtcNow, HeartbeatUtc = DateTime.UtcNow,
            Cwd = "/tmp", Pid = Environment.ProcessId,
            RunnerPid = Environment.ProcessId, RunnerStartUtc = me.Utc, RunnerStartTicks = me.Ticks,
        });
    }
}
