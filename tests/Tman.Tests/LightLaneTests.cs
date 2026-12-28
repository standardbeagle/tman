using Tman;
using Xunit;

namespace Tman.Tests;

/// <summary>
/// The light lane (LightLane): tiny control work starts past the line and the bookings, a few at a time, and the guard still holds it.
/// Asked for on 2026-12-19, when a BeagleTerm notice from the hub's review timer waited minutes in a two-core queue behind builds.
/// </summary>
[Collection("cwd")]
public sealed class LightLaneTests : IDisposable
{
    readonly TempDir _home = new();
    readonly string? _prevHome = Environment.GetEnvironmentVariable("TMAN_HOME");
    readonly Func<Host.Usage?> _prevHost = Admission.MeasureHost;

    public LightLaneTests()
    {
        Environment.SetEnvironmentVariable("TMAN_HOME", _home.Path);
        Config("scheduler { pressure \"observe\"; floor \"observe\"; light \"beaglectl\" }");
        Admission.MeasureHost = () => new Host.Usage(1, 2000);
    }

    void Config(string scheduler) => _home.WriteFile("tman.kdl", "queue \"q\" { cores 2; mem \"2g\" }\n" + scheduler + "\n");

    public void Dispose()
    {
        Admission.MeasureHost = _prevHost;
        Environment.SetEnvironmentVariable("TMAN_HOME", _prevHome);
        _home.Dispose();
    }

    static RunRecord Rec(string id, RunState state, long mem, string command = "/bin/sh", bool hold = false, int queuedMinutesAgo = 1)
    {
        var me = ProcUtil.OwnStart();
        var now = DateTime.UtcNow;
        return new RunRecord
        {
            Id = id, Command = command, Args = [], State = state, Group = "g@" + id, Queue = "q", Cwd = "/tmp",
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

    void Full()
    {
        // the queue is full on bookings, and a big run waits ahead of the light one
        Store.Save(Rec("hold00000001", RunState.Running, 2000, hold: true));
        Store.Save(Rec("big000000001", RunState.Queued, 1500, queuedMinutesAgo: 3));
    }

    static History.Prediction Tiny(string source = "key", int runs = 5, long mem = 256, double cores = 0.1, double wall = 3) =>
        new() { Key = "k", Source = source, Runs = runs, MemMb = mem, Cores = cores, WallSeconds = wall };

    [UnixFact("identifies runners through /proc and ps")]
    public void AProgramTheConfigNames_StartsPastTheLineAndTheBookings_BookedAtTheLanesSize()
    {
        Full();
        var w = Rec("light0000001", RunState.Queued, 1024, command: "/home/u/.beagle-term/beaglectl");
        Store.Save(w);
        Calm();
        Arbiter.Pass("q", null, TimeSpan.FromSeconds(2));
        var after = Store.Load(w.Id)!;
        Assert.NotNull(after.AdmittedUtc);
        Assert.True(after.OnLightLane);
        Assert.Equal(LightLane.MaxMemMb, after.AdmittedMemMb);
        Assert.Equal(LightLane.MaxCores, after.AdmittedCores);
        Assert.Null(Store.Load("big000000001")!.AdmittedUtc);   // the line and the bookings still hold everything else
        Assert.Contains("\"event\":\"light\"", File.ReadAllText(Path.Combine(_home.Path, Measured.LogName)));
    }

    [UnixFact("identifies runners through /proc and ps")]
    public void WorkWhoseOwnHistoryIsTiny_TakesTheLane_ButAPoolNeverDoes()
    {
        Config("scheduler { pressure \"observe\"; floor \"observe\" }");
        Full();
        var own = Rec("light0000001", RunState.Queued, 1024);
        own.Prediction = Tiny();
        var pooled = Rec("light0000002", RunState.Queued, 1024);
        pooled.Prediction = Tiny(source: "pooled");
        var slow = Rec("light0000003", RunState.Queued, 1024);
        slow.Prediction = Tiny(wall: 120);
        var few = Rec("light0000004", RunState.Queued, 1024);
        few.Prediction = Tiny(runs: 2);
        foreach (var r in new[] { own, pooled, slow, few }) Store.Save(r);
        Calm();
        Arbiter.Pass("q", null, TimeSpan.FromSeconds(2));
        Assert.True(Store.Load(own.Id)!.OnLightLane);
        Assert.Null(Store.Load(pooled.Id)!.AdmittedUtc);
        Assert.Null(Store.Load(slow.Id)!.AdmittedUtc);
        Assert.Null(Store.Load(few.Id)!.AdmittedUtc);
    }

    [UnixFact("identifies runners through /proc and ps")]
    public void TheLane_TakesAFewAtOnce()
    {
        Full();
        var ids = Enumerable.Range(1, LightLane.MaxConcurrent + 2).Select(i => $"light{i:0000000}").ToList();
        foreach (var id in ids) Store.Save(Rec(id, RunState.Queued, 64, command: "beaglectl"));
        Calm();
        Arbiter.Pass("q", null, TimeSpan.FromSeconds(2));
        Assert.Equal(LightLane.MaxConcurrent, ids.Count(id => Store.Load(id)!.AdmittedUtc is not null));
    }

    [UnixFact("identifies runners through /proc and ps")]
    public void TheGuard_StillHoldsTheLane()
    {
        Full();
        var w = Rec("light0000001", RunState.Queued, 64, command: "beaglectl");
        Store.Save(w);
        // the watcher has closed an enforced gate: nothing new starts, the light lane included
        var s = new PressureState { AtUtc = DateTime.UtcNow, Memory = true };
        (s.Pressure.State, s.Pressure.Enforced, s.Pressure.Why, s.Pressure.SinceUtc) = (Gate.Phase.Closed, true, "memory", DateTime.UtcNow);
        PressureState.Write(s);
        Arbiter.Pass("q", null, TimeSpan.FromSeconds(2));
        Assert.Null(Store.Load(w.Id)!.AdmittedUtc);
    }

    [UnixFact("identifies runners through /proc and ps")]
    public void TheLane_NeverStartsARunBesideAnAdmittedExclusiveRun()
    {
        var exclusive = Rec("exclusive001", RunState.Running, 500);
        exclusive.Exclusive = true;
        Store.Save(exclusive);
        var w = Rec("light0000001", RunState.Queued, 1024, command: "beaglectl");
        Store.Save(w);
        Calm();
        Arbiter.Pass("q", null, TimeSpan.FromSeconds(2));
        var after = Store.Load(w.Id)!;
        Assert.Null(after.AdmittedUtc);
        Assert.NotEqual(true, after.OnLightLane);
    }

    [UnixFact("runs sleep")]
    public async Task AProgramTheConfigNames_WaitsForNoBucketSlot()
    {
        // two of one bucket (the same command in the same directory), one slot: the second would end at its queue timeout
        _home.WriteFile("tman.kdl", "queue \"default\" { cores 4; mem \"4g\" }\nscheduler { pressure \"observe\"; floor \"observe\"; light \"sleep\" }\n");
        using var cwd = new TempDir();
        var first = TmanProcess.Run(_home.Path, cwd.Path, null, "run", "--max-parallel", "1", "--", "sleep", "60");
        for (var i = 0; i < 300 && !Store.LoadLive().Any(r => r.State == RunState.Running); i++) await Task.Delay(100);
        var running = Assert.Single(Store.LoadLive(), r => r.State == RunState.Running);
        Assert.True(running.OnLightLane);
        Assert.Equal((LightLane.MaxCores, LightLane.MaxMemMb), (running.AdmittedCores, running.AdmittedMemMb));
        var second = await TmanProcess.Run(_home.Path, cwd.Path, null, "run", "--max-parallel", "1", "--queue-timeout", "3s", "--", "sleep", "0")
            .WaitAsync(TimeSpan.FromSeconds(45));
        Assert.Equal(0, await Program.Main(["kill", running.Id]));
        await first.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(second.Exit == 0, second.Err);
    }

    [UnixFact("runs sleep")]
    public async Task TheLanesLimit_CountsTheRunsAlreadyStarted()
    {
        // four light runs fill a one-core queue at the lane's size; the fifth, started after them, waits for an ordinary booking
        _home.WriteFile("tman.kdl", "queue \"default\" { cores 1; mem \"4g\" }\nscheduler { pressure \"observe\"; floor \"observe\"; light \"sleep\" }\n");
        using var cwd = new TempDir();
        List<RunRecord> Live(RunState state) => Store.LoadLive().Where(r => r.State == state).ToList();
        async Task Until(Func<bool> done) { for (var i = 0; i < 300 && !done(); i++) await Task.Delay(100); Assert.True(done()); }
        var runs = new List<Task>();
        for (var n = 1; n <= LightLane.MaxConcurrent; n++)
        {
            runs.Add(TmanProcess.Run(_home.Path, cwd.Path, null, "run", "--", "sleep", "120"));
            await Until(() => Live(RunState.Running).Count == n);
        }
        Assert.All(Live(RunState.Running), r => Assert.True(r.OnLightLane));
        runs.Add(TmanProcess.Run(_home.Path, cwd.Path, null, "run", "--", "sleep", "120"));
        await Until(() => Store.LoadLive().Any(r => r.State == RunState.Queued && r.Waiting is not null));
        Assert.Equal(LightLane.MaxConcurrent, Live(RunState.Running).Count);
        foreach (var r in Live(RunState.Queued).Concat(Live(RunState.Running))) await Program.Main(["kill", r.Id]);
        await Task.WhenAll(runs).WaitAsync(TimeSpan.FromSeconds(60));
    }

    [Fact]
    public void AServiceTakesTheLaneOnlyByName_NotByTheLengthOfItsEarlierRuns()
    {
        var run = new RunRecord { Id = "a", Command = "beaglectl", Args = [], Prediction = Tiny() };
        Assert.Equal("history", LightLane.Why(run, null));
        run.Service = true;
        Assert.Null(LightLane.Why(run, null));
        Assert.Equal("config", LightLane.Why(run, new HashSet<string> { "beaglectl" }));
    }

    [Fact]
    public void AHoldOrAnExclusiveRun_NeverTakesTheLane()
    {
        var progs = new HashSet<string> { "beaglectl" };
        var hold = new RunRecord { Id = "a", Command = "beaglectl", Args = [], Hold = true };
        var excl = new RunRecord { Id = "b", Command = "beaglectl", Args = [], Exclusive = true };
        var slots = new RunRecord { Id = "c", Command = "beaglectl", Args = [], AdmittedSlots = 1 };
        var plain = new RunRecord { Id = "d", Command = "beaglectl", Args = [] };
        Assert.Null(LightLane.Why(hold, progs));
        Assert.Null(LightLane.Why(excl, progs));
        Assert.Null(LightLane.Why(slots, progs));
        Assert.Equal("config", LightLane.Why(plain, progs));
        Assert.Null(LightLane.Why(plain, null));
    }

    [Fact]
    public void ALightLineWithAPath_IsRefused()
    {
        Config("scheduler { light \"/usr/bin/beaglectl\" }");
        Assert.Throws<FormatException>(() => Tman.Config.MachineSwitches());
    }
}
