using Tman;
using Xunit;

namespace Tman.Tests;

/// <summary>
/// Overrides for a line held back by bookings rather than by the machine: `tman start-now` (past the line and the bookings, on the
/// measured room, with the pressure watcher and the floor still standing) and `tman prio` (a waiting run's place in line, aging).
/// Asked for on 2026-12-19, when runs on build3 waited 40 and 49 minutes on bookings while 19 GB was free.
/// </summary>
[Collection("cwd")]
public sealed class StartNowTests : IDisposable
{
    readonly TempDir _home = new();
    readonly string? _prevHome = Environment.GetEnvironmentVariable("TMAN_HOME");
    readonly Func<Host.Usage?> _prevHost = Admission.MeasureHost;

    public StartNowTests()
    {
        Environment.SetEnvironmentVariable("TMAN_HOME", _home.Path);
        _home.WriteFile("tman.kdl", "queue \"q\" { cores 8; mem \"8g\" }\nscheduler { pressure \"observe\"; floor \"observe\" }\n");
    }

    public void Dispose()
    {
        Admission.MeasureHost = _prevHost;
        Environment.SetEnvironmentVariable("TMAN_HOME", _prevHome);
        _home.Dispose();
    }

    static RunRecord Rec(string id, RunState state, long mem, bool hold = false, int queuedMinutesAgo = 1)
    {
        var me = ProcUtil.OwnStart();
        var now = DateTime.UtcNow;
        return new RunRecord
        {
            Id = id, Command = "/bin/sh", Args = [], State = state, Group = "g@" + id, Queue = "q", Cwd = "/tmp",
            AdmittedCores = 1, AdmittedMemMb = mem, Arbitrated = true, Hold = hold, HeldRunning = hold, Detached = hold,
            QueuedUtc = now.AddMinutes(-queuedMinutesAgo), StartedUtc = now.AddMinutes(-queuedMinutesAgo), HeartbeatUtc = now,
            AdmittedUtc = state == RunState.Running ? now.AddHours(-2) : null,
            RunnerPid = Environment.ProcessId, RunnerStartUtc = me.Utc, RunnerStartTicks = me.Ticks,
            OwnerPid = hold ? Environment.ProcessId : null, OwnerStartTicks = hold ? me.Ticks : null,
        };
    }

    void Calm(bool memory = false) => PressureState.Write(new PressureState
    {
        AtUtc = DateTime.UtcNow, Memory = memory, Busy = [new(DateTime.UtcNow.AddSeconds(-80), 0), new(DateTime.UtcNow, 0)],
    });

    [UnixFact("identifies runners through /proc and ps")]
    public void AWaiterAskedToStartNow_StartsPastTheBookings_WhenTheMeasuredRoomFitsIt()
    {
        Store.Save(Rec("hold00000001", RunState.Running, 7000, hold: true));
        var w = Rec("waiter000001", RunState.Queued, 3000);
        Store.Save(w);
        Admission.MeasureHost = () => new Host.Usage(1, 2000);
        Calm();
        Arbiter.Pass("q", null, TimeSpan.FromSeconds(2));
        Assert.Null(Store.Load(w.Id)!.AdmittedUtc);   // the bookings hold it, and measured is off

        var d = Store.Load(w.Id)!;
        (d.StartNowUtc, d.StartNowBy) = (DateTime.UtcNow, "test");
        Store.Save(d);
        Arbiter.Pass("q", null, TimeSpan.FromSeconds(2));
        Assert.NotNull(Store.Load(w.Id)!.AdmittedUtc);
        Assert.Contains("\"event\":\"start-now\"", File.ReadAllText(Path.Combine(_home.Path, Measured.LogName)));
    }

    [UnixFact("identifies runners through /proc and ps")]
    public void StartNow_StillWaits_WhileTheMachineIsShortOfMemory()
    {
        Store.Save(Rec("hold00000001", RunState.Running, 7000, hold: true));
        var w = Rec("waiter000001", RunState.Queued, 3000);
        (w.StartNowUtc, w.StartNowBy) = (DateTime.UtcNow, "test");
        Store.Save(w);
        Admission.MeasureHost = () => new Host.Usage(1, 2000);
        Calm(memory: true);
        Arbiter.Pass("q", null, TimeSpan.FromSeconds(2));
        var after = Store.Load(w.Id)!;
        Assert.Null(after.AdmittedUtc);
        Assert.Contains("asked to start now", after.Waiting?.Gate);
    }

    [UnixFact("identifies runners through /proc and ps")]
    public void StartNow_InObserveMode_IsJudgedOnTheRealRoom_NotOnWhatAWouldStartLogTookFromIt()
    {
        // observe: w1, ahead in line, is only noted as one the room would have started; the room fits one waiter, so a
        // would-start that took from the room start-now is judged by kept w2 waiting, where `off` would have started it
        _home.WriteFile("tman.kdl", "queue \"q\" { cores 8; mem \"8g\" }\nscheduler { measured \"observe\"; pressure \"observe\"; floor \"observe\" }\n");
        Store.Save(Rec("hold00000001", RunState.Running, 7000, hold: true));
        var w1 = Rec("waiter000001", RunState.Queued, 3000, queuedMinutesAgo: 2);
        var w2 = Rec("waiter000002", RunState.Queued, 3000, queuedMinutesAgo: 1);
        (w2.StartNowUtc, w2.StartNowBy) = (DateTime.UtcNow, "test");
        Store.Save(w1);
        Store.Save(w2);
        // free = 8192 - 2000 in use - 1750 the settled hold may add - 819 margin = 3623: one waiter, not two
        Admission.MeasureHost = () => new Host.Usage(1, 2000);
        Calm();
        Arbiter.Pass("q", null, TimeSpan.FromSeconds(2));
        Assert.Null(Store.Load(w1.Id)!.AdmittedUtc);
        Assert.NotNull(Store.Load(w1.Id)!.MeasuredSinceUtc);   // still logged as one that would have started
        Assert.NotNull(Store.Load(w2.Id)!.AdmittedUtc);
    }

    [UnixFact("identifies runners through /proc and ps")]
    public void StartNow_NeverStartsARunBesideAnAdmittedExclusiveRun()
    {
        var exclusive = Rec("exclusive001", RunState.Running, 1000);
        exclusive.Exclusive = true;
        Store.Save(exclusive);
        var w = Rec("waiter000001", RunState.Queued, 1000);
        (w.StartNowUtc, w.StartNowBy) = (DateTime.UtcNow, "test");
        Store.Save(w);
        Admission.MeasureHost = () => new Host.Usage(1, 2000);
        Calm();
        Arbiter.Pass("q", null, TimeSpan.FromSeconds(2));
        var after = Store.Load(w.Id)!;
        Assert.Null(after.AdmittedUtc);
        Assert.Contains("exclusive run holds the queue", after.Waiting?.Gate);
    }

    [UnixFact("identifies runners through /proc and ps")]
    public void StartNow_OnAnExclusiveRun_PassesTheLine_AndStillWaitsToRunAlone()
    {
        Store.Save(Rec("hold00000001", RunState.Running, 500, hold: true));
        var running = Rec("running00001", RunState.Running, 1000);
        Store.Save(running);
        Store.Save(Rec("earlier00001", RunState.Queued, 100_000, queuedMinutesAgo: 2)); // ahead in line, and too big to start
        var w = Rec("exclusive001", RunState.Queued, 1000);
        (w.Exclusive, w.StartNowUtc, w.StartNowBy) = (true, DateTime.UtcNow, "test");
        Store.Save(w);
        Admission.MeasureHost = () => new Host.Usage(1, 2000);
        Calm();
        Arbiter.Pass("q", null, TimeSpan.FromSeconds(2));
        var after = Store.Load(w.Id)!;
        Assert.Null(after.AdmittedUtc);
        Assert.Contains("it runs alone", after.Waiting?.Gate);

        var ended = Store.Load(running.Id)!;
        ended.State = RunState.Exited;
        Store.Save(ended);
        Arbiter.Pass("q", null, TimeSpan.FromSeconds(2));
        Assert.NotNull(Store.Load(w.Id)!.AdmittedUtc); // a hold never ends, so it waits for none
    }

    [Fact]
    public void APriority_PlacesARunEarlierInLine_ByFiveMinutesAStep_AndALabelSetsItsStart()
    {
        var a = Rec("a00000000001", RunState.Queued, 100, queuedMinutesAgo: 12);
        var b = Rec("b00000000001", RunState.Queued, 100, queuedMinutesAgo: 1);
        Assert.Equal(1, Admission.Position(a, [a, b]));
        b.Priority = 3;   // 15 minutes ahead of its join: ahead of a, which joined 11 minutes earlier
        Assert.Equal(1, Admission.Position(b, [a, b]));
        b.Priority = 2;   // 10: not enough
        Assert.Equal(2, Admission.Position(b, [a, b]));
        b.Priority = null;
        b.Labels = new SortedDictionary<string, string> { [Admission.PriorityLabel] = "9" };
        Assert.Equal(9, Admission.PriorityOf(b));
        b.Labels[Admission.PriorityLabel] = "99";
        Assert.Equal(Admission.MaxPriority, Admission.PriorityOf(b));
    }
}
