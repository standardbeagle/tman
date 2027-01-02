using Xunit;

namespace Tman.Tests;

/// <summary>
/// A waiter's own record says what it is short of and how long it will wait. One waited 86 minutes behind bookings of more memory than there is, and its record
/// named no reason and a limit of 5 minutes where 8 hours were in force.
/// </summary>
[Collection("cwd")] // changes TMAN_HOME and how often a waiter reports
public sealed class WaitReasonRecordTests : IDisposable
{
    readonly TempDir _home = new();
    readonly string? _homeBefore = Environment.GetEnvironmentVariable("TMAN_HOME");
    readonly (Func<Host.Usage?>, TimeSpan, TimeSpan) _before = (Admission.MeasureHost, Admission.QueueReportInterval, WaitReason.SaidAfter);

    public WaitReasonRecordTests()
    {
        Environment.SetEnvironmentVariable("TMAN_HOME", _home.Path);
        Admission.MeasureHost = () => null;
        (Admission.QueueReportInterval, WaitReason.SaidAfter) = (TimeSpan.Zero, TimeSpan.Zero);
        _home.WriteFile("tman.kdl", "queue \"q\" {\n    cores 1\n    mem 1g\n    queue-timeout \"8h\"\n}\n");
    }

    public void Dispose()
    {
        (Admission.MeasureHost, Admission.QueueReportInterval, WaitReason.SaidAfter) = _before;
        Environment.SetEnvironmentVariable("TMAN_HOME", _homeBefore);
        _home.Dispose();
    }

    static RunRecord Running(double cores, long memMb)
    {
        var me = ProcUtil.OwnStart();
        var run = new RunRecord
        {
            Id = "running00001", Name = "build", Command = "x", Args = [], State = RunState.Running, Group = "build@/a", Queue = "q", AdmittedCores = cores, AdmittedMemMb = memMb,
            QueuedUtc = DateTime.UtcNow, AdmittedUtc = DateTime.UtcNow, StartedUtc = DateTime.UtcNow, HeartbeatUtc = DateTime.UtcNow, Cwd = "/tmp",
            Pid = Environment.ProcessId, ChildStartUtc = me.Utc, ChildStartTicks = me.Ticks,
            RunnerPid = Environment.ProcessId, RunnerStartUtc = me.Utc, RunnerStartTicks = me.Ticks,
        };
        Store.Save(run);
        return run;
    }

    static RunRecord Mine() => Runner.NewRecord("x", [], new Caps { QueueTimeout = TimeSpan.FromMinutes(5) }, "mine", null, "mine@/b", "/tmp");

    [UnixFact("probes this test's own pid as the runs' runner")]
    public async Task ARunThatGaveUpSaysWhatItWasShortOf_WithTheNumbers()
    {
        Running(0.9, 1536);
        var mine = Mine();
        var queue = Config.Queue("q") with { Timeout = TimeSpan.FromMilliseconds(700) };
        Assert.False(await Admission.ClaimAdmission(mine, queue, new Admission.AdmissionCost(0.5, 256), false, null, null, default));

        var saved = Store.Load(mine.Id)!;
        Assert.StartsWith("short of cores: needs 0.5, 0.1 of 1 free; build (running00001) holds the most, 0.9 cores", saved.WaitReason);
        Assert.Contains("; short of memory: needs 256MB, none free of 1.0GB, 1.5GB taken; build (running00001) holds the most, 1.5GB", saved.WaitReason);
        Assert.Equal(queue.Timeout, saved.Caps.QueueTimeout);
    }

    [UnixFact("probes this test's own pid as the runs' runner")]
    public async Task ItsLimitIsTheOneInForce_AndTheReasonGoesWhenItStarts()
    {
        var before = Running(1, 512);
        var mine = Mine();
        var waits = Admission.ClaimAdmission(mine, Config.Queue("q"), new Admission.AdmissionCost(1, 256), false, null, null, default);
        await Saved(r => r.WaitReason?.StartsWith("short of cores: needs 1, 0 of 1 free") == true && r.Caps.QueueTimeout == TimeSpan.FromHours(8));

        before.State = RunState.Exited;
        Store.Save(before);
        Store.TouchQueue(Admission.QueueKey("q"));
        Assert.True(await waits.WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.Equal((null, null), (mine.WaitReason, Store.Load(mine.Id)!.WaitReason));

        // one that was stopped and goes on later waits without a limit
        (mine.State, mine.ExitCode) = (RunState.Exited, 0);
        Store.Save(mine);
        var resumed = Mine();
        Assert.True(await Admission.ClaimAdmission(resumed, Config.Queue("q"), new Admission.AdmissionCost(1, 256), false, null, null, default, again: true));
        Assert.Null(resumed.Caps.QueueTimeout);

        async Task Saved(Func<RunRecord, bool> says)
        {
            for (var i = 0; i < 300; i++)
            {
                if (Store.Load(mine.Id) is { } r && says(r)) return;
                await Task.Delay(100);
            }
            var last = Store.Load(mine.Id);
            Assert.Fail($"the record says: {last?.WaitReason}; queue-timeout {last?.Caps.QueueTimeout}");
        }
    }
}
