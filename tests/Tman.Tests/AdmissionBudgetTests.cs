using System.Diagnostics;
using Tman;
using Xunit;

namespace Tman.Tests;

/// <summary>
/// The machine queue is the host's admission gate: a run joins the machine's "default" queue when
/// its project names no other, and admission is decided by the cost the run is expected to bear
/// (cores and memory), not by counting slots. History — the last records of the run's bucket —
/// sizes a run; an alias's declared limits, then the queue's defaults, stand in when there is none.
/// </summary>
[Collection("cwd")]
public class AdmissionBudgetTests : IDisposable
{
    readonly TempDir _home = new();
    readonly string? _prevHome = Environment.GetEnvironmentVariable("TMAN_HOME");
    readonly string? _prevParent = Environment.GetEnvironmentVariable(Runner.ParentIdEnvVar);
    readonly string _prevCwd = Directory.GetCurrentDirectory();

    public AdmissionBudgetTests()
    {
        Environment.SetEnvironmentVariable("TMAN_HOME", _home.Path);
        Environment.SetEnvironmentVariable(Runner.ParentIdEnvVar, null);
    }

    public void Dispose()
    {
        foreach (var r in Store.LoadAll().Where(r => !r.IsFinished)) Reaper.KillRun(r, "test cleanup");
        Directory.SetCurrentDirectory(_prevCwd);
        Environment.SetEnvironmentVariable("TMAN_HOME", _prevHome);
        Environment.SetEnvironmentVariable(Runner.ParentIdEnvVar, _prevParent);
        _home.Dispose();
    }

    // ---- root cause (1): a run with no queue named anywhere joins "default" ----

    [UnixFact("runs the sleep binary through Program.Main")]
    public async Task ARun_WhoseProjectNamesNoQueue_JoinsTheMachineDefaultQueue()
    {
        _home.WriteFile("tman.kdl", """
            queue "default" {
                cores "80%"
                mem "80%"
            }
            """);
        using var proj = new TempDir();
        Directory.SetCurrentDirectory(proj.Path);

        var run = Task.Run(() => Program.Main(["run", "--", "sleep", "30"]));
        var record = await Await(r => r.Queue == "default");
        Assert.Equal("default", record.Queue);

        Assert.Equal(0, await Program.Main(["kill", record.Id]));
        Assert.Equal(Runner.ExitKilled, await run.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [UnixFact("runs the sleep binary through Program.Main")]
    public async Task ANoQueueRun_IsExemptFromTheMachineDefaultQueue()
    {
        _home.WriteFile("tman.kdl", """
            queue "default" {
                cores "80%"
                mem "80%"
            }
            """);
        using var proj = new TempDir();
        Directory.SetCurrentDirectory(proj.Path);

        var run = Task.Run(() => Program.Main(["run", "--no-queue", "--", "sleep", "30"]));
        var record = await Await(r => r is { State: RunState.Running });
        Assert.Null(record.Queue);

        Assert.Equal(0, await Program.Main(["kill", record.Id]));
        Assert.Equal(Runner.ExitKilled, await run.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    static async Task<RunRecord> Await(Func<RunRecord, bool> match)
    {
        for (var i = 0; i < 200; i++)
        {
            if (Store.LoadAll().FirstOrDefault(match) is { } r) return r;
            await Task.Delay(50);
        }
        throw new TimeoutException("no matching run record within 10s");
    }

    // ---- root cause (2): admission is by measured cost, not slot count ----

    static NamedQueue Queue(double cores, long memMb) =>
        new("q", cores, memMb, NamedQueue.DefaultTimeout, NamedQueue.FallbackCores, NamedQueue.FallbackMemMb);

    [Fact]
    public void ASmallRun_FitsBesideABigOne_WhenTheBudgetAllows()
    {
        var q = Queue(cores: 6, memMb: 40 * 1024);
        Assert.True(Admission.Fits(new Admission.AdmissionCost(3, 20 * 1024),
            [new Admission.AdmissionCost(3, 20 * 1024)], q), "two 3-core suites should share a 6-core budget");
        // the same two, when the big one claims more memory than is left
        Assert.False(Admission.Fits(new Admission.AdmissionCost(3, 20 * 1024),
            [new Admission.AdmissionCost(3, 25 * 1024)], q), "the second suite should not fit past the memory budget");
    }

    [Fact]
    public void ALoneRunLargerThanTheBudget_IsStillAdmitted()
    {
        // a suite bigger than the declared budget must still be able to start, alone, or a queue
        // sized too small would deadlock every run
        var q = Queue(cores: 2, memMb: 2 * 1024);
        Assert.True(Admission.Fits(new Admission.AdmissionCost(8, 30 * 1024), [], q));
        Assert.False(Admission.Fits(new Admission.AdmissionCost(8, 30 * 1024),
            [new Admission.AdmissionCost(1, 512)], q));
    }

    [Fact]
    public void ExpectedCost_UsesTheHighPercentileOfTheBucketsHistory()
    {
        _home.WriteFile("tman.kdl", "queue \"q\" {\n    cores 8\n    mem 64g\n}\n");
        var q = Config.Queue("q");
        // a bucket's recent finished records: mostly small, one suite that peaked at 5 cores / 6 GiB
        for (var i = 0; i < 8; i++)
            Store.Save(Finished("hist" + i, "test@/a", cores: 1, memMb: 200));
        Store.Save(Finished("bighist00001", "test@/a", cores: 5, memMb: 6 * 1024));

        var cost = Admission.ExpectedCost(
            Runner.NewRecord("go", ["test"], new Caps(), "test", null, "test@/a", "/a"), q, null, null);

        // nearest-rank p90 of nine samples is the largest, so the suite that once cost 5 cores sizes it
        Assert.Equal(5, cost.Cores);
        Assert.Equal(6 * 1024, cost.MemMb);
    }

    [Fact]
    public void ExpectedCost_FallsBackToTheAliasThenTheQueue_WithNoHistory()
    {
        _home.WriteFile("tman.kdl", "queue \"q\" {\n    cores 8\n    mem 64g\n    cores-default 2\n    mem-default 3g\n}\n");
        var q = Config.Queue("q");
        var record = Runner.NewRecord("go", ["test"], new Caps(), "test", null, "test@/new", "/new");

        Assert.Equal(new Admission.AdmissionCost(5, 4 * 1024),
            Admission.ExpectedCost(record, q, aliasCores: 5, aliasMemMb: 4 * 1024));
        Assert.Equal(new Admission.AdmissionCost(2, 3 * 1024),
            Admission.ExpectedCost(record, q, null, null));
    }

    static RunRecord Finished(string id, string group, double cores, long memMb) => new()
    {
        Id = id, Command = "/bin/true", Args = [], Group = group, State = RunState.Exited,
        PeakCores = cores, PeakMemMb = memMb, StartedUtc = DateTime.UtcNow, HeartbeatUtc = DateTime.UtcNow,
        Cwd = "/tmp",
    };

    [Fact]
    public void MachineDefaultQueue_IsDeclaredOnlyWhenTheMachineNamesOne()
    {
        Assert.Null(Config.MachineDefaultQueue());
        _home.WriteFile("tman.kdl", "queue \"compile\" {\n    cores 4\n    mem 8g\n}\n");
        Assert.Null(Config.MachineDefaultQueue());
        _home.WriteFile("tman.kdl", "queue \"compile\" {\n    cores 4\n    mem 8g\n}\nqueue \"default\" {\n    cores \"80%\"\n    mem \"80%\"\n}\n");
        Assert.Equal("default", Config.MachineDefaultQueue());
    }

    [UnixFact("writes records this process's runner owns")]
    public async Task AnExclusiveRun_WaitsForAdmittedWork_ThenHoldsTheQueueAlone()
    {
        _home.WriteFile("tman.kdl", "queue \"q\" {\n    cores 4\n    mem 4g\n}\n");
        var q = Config.Queue("q") with { Timeout = TimeSpan.FromMilliseconds(700) };
        Occupy("normalocc001", cores: 1, memMb: 512);

        var audit = Runner.NewRecord("audit", [], new Caps(), "audit", null, "audit@/a", "/tmp");
        var exclusiveCost = new Admission.AdmissionCost(1, 512);
        // exclusive waits for admitted work to finish even though its cost fits
        Assert.False(await Admission.ClaimAdmission(audit, q, exclusiveCost, exclusive: true, null, null, default),
            "an exclusive run started beside admitted work");

        Clear("normalocc001");
        Assert.True(await Admission.ClaimAdmission(audit, q, exclusiveCost, exclusive: true, null, null, default));
        Assert.True(audit.Exclusive);
        Assert.NotNull(audit.AdmittedUtc);

        // while the exclusive run holds the queue, a normal run of any size waits
        var normal = Runner.NewRecord("test", [], new Caps(), "test", null, "test@/b", "/tmp");
        Assert.False(await Admission.ClaimAdmission(normal, q, new Admission.AdmissionCost(1, 512), false, null, null, default),
            "a normal run started while an exclusive run held the queue");
    }

    void Occupy(string id, double cores, long memMb)
    {
        var me = ProcUtil.OwnStart();
        Store.Save(new RunRecord
        {
            Id = id, Command = "/bin/sh", Args = [], Group = "hold@" + _home.Path, State = RunState.Running,
            Queue = "q", AdmittedUtc = DateTime.UtcNow, AdmittedCores = cores, AdmittedMemMb = memMb,
            QueuedUtc = DateTime.UtcNow, StartedUtc = DateTime.UtcNow, HeartbeatUtc = DateTime.UtcNow,
            Cwd = "/tmp", Pid = Environment.ProcessId, ChildStartUtc = me.Utc, ChildStartTicks = me.Ticks,
            RunnerPid = Environment.ProcessId, RunnerStartUtc = me.Utc, RunnerStartTicks = me.Ticks,
        });
    }

    void Clear(string id)
    {
        var r = Store.Load(id)!;
        r.State = RunState.Killed;
        r.KillReason = "test";
        Store.Save(r);
    }

    [UnixFact("runs a real tman apphost")]
    public async Task AHold_ReservesAdmissionWithoutTmanKnowingTheWork()
    {
        _home.WriteFile("tman.kdl", "queue \"default\" {\n    cores 1\n    mem 1g\n}\n");
        using var proj = new TempDir();
        Directory.SetCurrentDirectory(proj.Path);

        var psi = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "tman"))
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = proj.Path,
        };
        psi.Environment["TMAN_HOME"] = _home.Path;
        psi.Environment.Remove(Runner.ParentIdEnvVar);
        foreach (var a in new[] { "hold", "--cores", "1", "--mem", "1g" }) psi.ArgumentList.Add(a);
        using var hold = Process.Start(psi)!;
        try
        {
            var rec = await Await(r => r.Queue == "default" && r.AdmittedUtc is not null);
            Assert.Equal(1, rec.AdmittedCores);
            Assert.Equal(1024, rec.AdmittedMemMb);
            Assert.Equal("hold", rec.Command);
        }
        finally
        {
            if (!hold.HasExited) hold.Kill(entireProcessTree: true);
        }
    }
}
