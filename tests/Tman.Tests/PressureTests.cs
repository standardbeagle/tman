using System.Text.Json;
using Tman;
using Xunit;

namespace Tman.Tests;

/// <summary>When a side counts as struggling, what closes and how it opens again, and what an admission pass does about it.</summary>
[Collection("cwd")]
[Trait("Tier", "long")]
public class PressureTests : IDisposable
{
    static readonly DateTime T0 = new(2026, 12, 15, 12, 0, 0, DateTimeKind.Utc);
    readonly TempDir _home = new();
    readonly string? _prevHome = Environment.GetEnvironmentVariable("TMAN_HOME");
    readonly string? _prevParent = Environment.GetEnvironmentVariable(Runner.ParentIdEnvVar);
    readonly TimeSpan _prevBound = Admission.StarvationBound;
    readonly Func<string?> _prevPeer = HostLoad.PeerStore;

    public PressureTests()
    {
        Environment.SetEnvironmentVariable("TMAN_HOME", _home.Path);
        Environment.SetEnvironmentVariable(Runner.ParentIdEnvVar, null);
        _home.WriteFile("tman.kdl", "queue \"q\" {\n    cores 8\n    mem 8g\n}\n");
        Store.EnsureDirs();
    }

    public void Dispose()
    {
        Admission.StarvationBound = _prevBound;
        HostLoad.PeerStore = _prevPeer;
        Environment.SetEnvironmentVariable("TMAN_HOME", _prevHome);
        Environment.SetEnvironmentVariable(Runner.ParentIdEnvVar, _prevParent);
        _home.Dispose();
    }

    /// <summary>A side at constant rates, sampled every five seconds, that has long known what is usual for it.</summary>
    sealed class Side
    {
        public readonly Usual Switches = new(), PageReads = new();
        public readonly PressureJudge Judge;
        PressureSample _at = new(1000, 0, 0, 0, 0, 0, 0);

        public Side(int cpus, bool knows = true)
        {
            if (knows) for (var i = 0; i < Usual.Enough; i++) { Switches.Add(2000); PageReads.Add(100); }
            Judge = new PressureJudge(cpus, Switches, PageReads);
        }

        public Side Run(double seconds, double stall = 0, double reclaimed = 0, double? reads = null, double queue = 1, double switches = 2000, double busy = 1)
        {
            for (double t = 0; t < seconds; t += 5)
            {
                _at = new(_at.AtSeconds + 5, _at.MemStallSeconds + 5 * stall, _at.Reclaimed + 5 * reclaimed,
                    reads is { } r ? (_at.PageReads ?? 0) + 5 * r : null, queue, _at.Switches + 5 * busy * switches, _at.BusyCpuSeconds + 5 * busy);
                Judge.Add(_at);
            }
            return this;
        }
    }

    // ---- the judge ----

    [Fact]
    public void WaitingOnMemory_WhileTheSideReclaims_IsTrouble_OnceItLasts()
    {
        Assert.True(new Side(32).Run(60, stall: 0.2, reclaimed: 5000).Judge.Memory);
        Assert.False(new Side(32).Run(60).Run(5, stall: 0.5, reclaimed: 5000).Run(20).Judge.Memory);
        // one run held at its own limit stalls, and nothing on the side is reclaimed
        Assert.False(new Side(32).Run(120, stall: 0.5).Judge.Memory);
        // reclaim without waiting is a full page cache doing its job
        Assert.False(new Side(32).Run(120, stall: 0.008, reclaimed: 10_000).Judge.Memory);
    }

    [Fact]
    public void Trouble_EndsOnlyAfterAMinuteUnderAThirdOfItsEntryLevel()
    {
        var s = new Side(32).Run(60, stall: 0.2, reclaimed: 5000).Run(180, stall: 0.05, reclaimed: 5000);
        Assert.True(s.Judge.Memory);
        Assert.True(s.Run(50, stall: 0.01).Judge.Memory);
        Assert.False(s.Run(40, stall: 0.01).Judge.Memory);
    }

    [Fact]
    public void ACrowdedCpu_IsTroubleOnlyWhenItSwitchesFarMoreThanUsual_OnThisSidesOwnCpuCount()
    {
        Assert.False(new Side(12).Run(120, queue: 60, switches: 2000, busy: 12).Judge.Cpu);
        Assert.False(new Side(32).Run(120, queue: 2, switches: 20_000, busy: 2).Judge.Cpu);
        Assert.True(new Side(12).Run(60, queue: 60, switches: 9000, busy: 12).Judge.Cpu);
        // the same 60 threads on 32 CPUs
        Assert.False(new Side(32).Run(60, queue: 60, switches: 9000, busy: 32).Judge.Cpu);
    }

    [Fact]
    public void SwitchingMuch_IsTroubleOnlyWhileMostCpusAreBusy()
    {
        Assert.False(new Side(6).Run(120, queue: 16, switches: 9000, busy: 3.6).Judge.Cpu);
        Assert.False(new Side(6).Run(120, queue: 16, switches: 9000, busy: 5.2).Judge.Cpu);
        Assert.True(new Side(6).Run(60, queue: 16, switches: 9000, busy: 5.7).Judge.Cpu);
        // the crowd has left and light work that talks a lot is what remains: over within a minute and the time it takes to see it
        var s = new Side(6).Run(60, queue: 16, switches: 9000, busy: 5.7);
        // closed above 90%, open at 70%: in between it stays as it is, and does not go to and fro
        Assert.True(s.Run(180, queue: 16, switches: 9000, busy: 4.5).Judge.Cpu);
        // one run with many threads in a small quota switches on for as long as it lasts, and CPUs are free for others
        Assert.True(s.Run(50, queue: 16, switches: 9000, busy: 3.6).Judge.Cpu);
        Assert.False(s.Run(40, queue: 16, switches: 9000, busy: 3.6).Judge.Cpu);
    }

    [Fact]
    public void SwitchingMuch_IsOverOnceItIsUnderTwiceTheUsual_ThoughTheSideStaysBusyAndCrowded()
    {
        // usual is 2000; half of all ordinary load lies above it, so waiting for less than that would keep a busy side closed
        var s = new Side(6).Run(60, queue: 16, switches: 9000, busy: 5.7);
        Assert.True(s.Run(180, queue: 16, switches: 5000, busy: 5).Judge.Cpu);
        Assert.True(s.Run(50, queue: 16, switches: 3000, busy: 5).Judge.Cpu);
        Assert.False(s.Run(40, queue: 16, switches: 3000, busy: 5).Judge.Cpu);
    }

    [Fact]
    public void WindowsPageReads_AreComparedWithWhatIsUsualThere_AndNothingIsJudgedBeforeThatIsKnown()
    {
        Assert.True(new Side(8).Run(60, reads: 900).Judge.Memory);
        Assert.False(new Side(8).Run(60, reads: 300).Judge.Memory);
        Assert.False(new Side(8, knows: false).Run(60, reads: 5000, queue: 60, switches: 90_000, busy: 8).Judge.Memory);
        Assert.False(new Side(8, knows: false).Run(60, queue: 60, switches: 90_000, busy: 8).Judge.Cpu);
    }

    [Fact]
    public void WhatIsUsual_IsNotLearnedFromTrouble()
    {
        var s = new Side(8).Run(60, reads: 900);
        var before = s.PageReads.Counts.Values.Sum();
        s.Run(300, reads: 900);
        Assert.Equal(before, s.PageReads.Counts.Values.Sum());
        Assert.InRange(s.PageReads.At(0.99)!.Value, 90, 1000);
    }

    // ---- the gate ----

    static RunRecord Started(DateTime at) => new() { Id = Guid.NewGuid().ToString("N"), Command = "x", Args = [], AdmittedUtc = at };

    [Fact]
    public void AGate_ReopensOneThenTwoThenFour_AndStartsAgainWhenTroubleReturns()
    {
        var (g, runs, cost) = (new Gate(), new List<RunRecord>(), new Admission.AdmissionCost(4, 4096));
        int Starts(DateTime now) { var n = 0; while (n < 20 && g.Admits(cost, runs, now)) { runs.Add(Started(now)); n++; } return n; }

        Assert.Equal(20, Starts(T0));
        g.See("memory", false, T0);
        Assert.Equal(0, Starts(T0.AddSeconds(1)));
        var started = new List<int>();
        for (var t = 60; t < 180; t += 5) { g.See(null, false, T0.AddSeconds(t)); started.Add(Starts(T0.AddSeconds(t))); if (g.State == Gate.Phase.Open) break; }
        Assert.Equal([1, 2, 4, 20], started.Where(n => n > 0));
        Assert.Equal(90, (started.Count - 1) * 5);

        g.See("memory", false, T0.AddSeconds(200));
        g.See(null, false, T0.AddSeconds(260));
        Assert.Equal(1, Starts(T0.AddSeconds(261)));
        g.See("memory", false, T0.AddSeconds(270));
        Assert.Equal(0, Starts(T0.AddSeconds(271)));
        g.See(null, false, T0.AddSeconds(340));
        Assert.Equal(1, Starts(T0.AddSeconds(341)));
    }

    [Fact]
    public void ClosedForTheCpu_OneSmallJobIsTriedEveryTenMinutes_AndNeverForMemory()
    {
        foreach (var cpu in new[] { true, false })
        {
            var (g, runs) = (new Gate(), new List<RunRecord>());
            var (small, large) = (new Admission.AdmissionCost(1, 512), new Admission.AdmissionCost(4, 512));
            var tries = new List<int>();
            for (var t = 0; t < 1500; t += 5)
            {
                var now = T0.AddSeconds(t);
                g.See("busy", cpu, now);
                Assert.False(g.Admits(large, runs, now));
                if (g.Admits(small, runs, now)) { tries.Add(t); runs.Add(Started(now)); }
            }
            Assert.Equal(cpu ? [600, 1200] : [], tries);
        }
    }

    // ---- the decision ----

    static readonly Config.Switches On = new(Pressure: Config.Switch.On, Floor: Config.Switch.On);

    static PressureState Decided(Side side, Config.Switches switches, HostPressure? peer = null, long expected = 100, long limit = 1000)
    {
        var s = new PressureState();
        var floor = new Lasting(Gate.Step);
        for (var i = 0; i < 3; i++) Watcher.Decide(s, side.Judge, peer, expected, limit, 5000, floor, 1000 + 5 * i, switches, T0.AddSeconds(5 * i));
        return s;
    }

    [Fact]
    public void MemoryTroubleStaysOnItsSide_UnlessItIsWindows_AndCpuTroubleIsShared()
    {
        Gate.Phase Seen(bool memory, bool cpu, bool windows) => Decided(new Side(8), On, new HostPressure(T0, memory, cpu, windows)).Pressure.State;
        Assert.Equal(Gate.Phase.Open, Seen(memory: true, cpu: false, windows: false));
        Assert.Equal(Gate.Phase.Closed, Seen(memory: true, cpu: false, windows: true));
        Assert.Equal(Gate.Phase.Closed, Seen(memory: false, cpu: true, windows: false));
        Assert.Equal(Gate.Phase.Open, Seen(memory: false, cpu: false, windows: true));
    }

    [Fact]
    public void SwitchingThatIsOnlyObserved_KeepsNothingOut_AndIsStillSeen_WhileMemoryKeepsClosing()
    {
        PressureState Of(Side side, bool holds, HostPressure? peer = null)
        {
            var s = new PressureState();
            Watcher.Decide(s, side.Judge, peer, 100, 1000, 5000, new Lasting(Gate.Step), 1000, On, T0, switchingHolds: holds);
            return s;
        }
        Side Switches() => new Side(6).Run(60, queue: 16, switches: 9000, busy: 5.7);
        Assert.Equal((Gate.Phase.Closed, true, true), (Of(Switches(), true).Pressure.State, Of(Switches(), true).Slowed, Of(Switches(), true).Switching));
        // nor does it count as slowed, which refuses every start past the booked cores (A9)
        Assert.Equal((Gate.Phase.Open, false, true), (Of(Switches(), false).Pressure.State, Of(Switches(), false).Slowed, Of(Switches(), false).Switching));
        Assert.Equal(Gate.Phase.Open, Of(new Side(6), false, new HostPressure(T0, false, true, false)).Pressure.State);
        Assert.Equal(Gate.Phase.Closed, Of(new Side(6), false, new HostPressure(T0, true, false, true)).Pressure.State);

        // a gate shut for it before opens step by step once it only observes
        var shut = Of(Switches(), true);
        Watcher.Decide(shut, Switches().Judge, null, 100, 1000, 5000, new Lasting(Gate.Step), 1005, On, T0.AddSeconds(5), switchingHolds: false);
        Assert.Equal(Gate.Phase.Reopening, shut.Pressure.State);
    }

    [Fact]
    public void TheFloor_ClosesOnWhatIsExpected_NotOnBookings_AndAMissingReadingClosesNothing()
    {
        Assert.Equal(Gate.Phase.Open, Decided(new Side(8), On, expected: 900).Floor.State);
        Assert.Equal(Gate.Phase.Closed, Decided(new Side(8), On, expected: 1001).Floor.State);
        var s = new PressureState();
        Watcher.Decide(s, new Side(8).Judge, null, null, 1000, 5000, new Lasting(Gate.Step), 1000, On, T0);
        Assert.Equal(Gate.Phase.Open, s.Floor.State);
        Assert.Equal(5000, s.BookedMb);
    }

    [Theory]
    [InlineData(3917, 6144, 3721)] // build4's distro, 2026-12-23: the reserve is larger than the VM, so the other side holds it
    [InlineData(6145, 6144, 5837)] // and just above it, where 1 MB would be left
    [InlineData(12_287, 6144, 11_672)]
    [InlineData(12_288, 6144, 6144)]
    [InlineData(15_996, 6144, 9852)]
    [InlineData(32_000, 0, 30_400)]
    public void TheFloorsLimit_LeavesTheReserve_ExceptInAVmTooSmallForIt(long hostMb, long reserveMb, long limitMb) =>
        Assert.Equal(limitMb, Watcher.LimitOf(hostMb, reserveMb));

    [Fact]
    public void WhatIsExpected_IsUsePlusAMinuteOfGrowth_AndABookingOnlyWhileARunIsNew()
    {
        RunRecord Run(double admittedAgo, long booked, long need, double growth, bool hold = false) => new()
        {
            Id = Guid.NewGuid().ToString("N"), Command = "x", Args = [], State = RunState.Running, AdmittedUtc = T0.AddSeconds(-admittedAgo),
            AdmittedMemMb = booked, MemNeedNowMb = need, MemGrowthNowMbPerMin = growth, Hold = hold,
        };
        Assert.Equal(1000, Watcher.Expected(1000, [Run(600, 8000, 500, 0), Run(600, 12_000, 0, 0, hold: true)], T0));
        Assert.Equal(1300, Watcher.Expected(1000, [Run(600, 8000, 500, 300), Run(600, 8000, 500, -900)], T0));
        Assert.Equal(1000 + 7500, Watcher.Expected(1000, [Run(5, 8000, 500, 60)], T0));
        // with one reserve for the growth of all, only what is seen to grow, half a minute on
        Assert.Equal(1000 + 30, Watcher.Expected(1000, [Run(5, 8000, 500, 60)], T0, sharedGrowth: true));
    }

    [Theory]
    // booked, predicted (0: nothing predicts it), needs now, growth in MB/min, what the forecast adds
    [InlineData(3000, 0, 500, 6000, 2500)]       // no further than its booking
    [InlineData(3000, 4500, 500, 6000, 4000)]    // or than its predicted peak, where that is higher
    [InlineData(4500, 3000, 500, 6000, 4000)]
    [InlineData(3000, 0, 500, 1000, 1000)]       // a growth that ends before counts as it is
    [InlineData(3000, 0, 2699, 6000, 301)]
    [InlineData(3000, 0, 2700, 6000, 6000)]      // at nine tenths of it, it may be one of those that need more: its whole growth
    [InlineData(3000, 0, 3500, 6000, 6000)]
    [InlineData(0, 0, 500, 6000, 6000)]          // nothing says how far it goes
    [InlineData(3000, 0, 500, -900, 0)]
    public void ARunsGrowth_IsCarriedOnNoFurtherThanItIsExpectedToReach_UntilItIsNearThat(long booked, long predicted, long need, double growth, long adds)
    {
        var r = new RunRecord
        {
            Id = "g", Command = "x", Args = [], State = RunState.Running, AdmittedUtc = T0.AddMinutes(-10), AdmittedMemMb = booked, MemNeedNowMb = need,
            MemGrowthNowMbPerMin = growth, Prediction = predicted > 0 ? new History.Prediction { MemMb = predicted } : null,
        };
        Assert.Equal(1000 + adds, Watcher.Expected(1000, [r], T0));
        Assert.Equal(adds, Measured.GrowthMb(r));
    }

    [Theory]
    // needs now, growth in MB/min, what the forecast adds: booked 3000
    [InlineData(500, 1000, 500)]
    [InlineData(500, 4000, 2000)]
    [InlineData(500, 9000, 2500)]    // still no further than its booking
    [InlineData(2700, 6000, 3000)]   // near its booking: its whole growth
    public void WhereARunCanBeHeld_AGrowthIsCarriedOnForHalfAMinute(long need, double growth, long adds)
    {
        var r = new RunRecord
        {
            Id = "g", Command = "x", Args = [], State = RunState.Running, AdmittedUtc = T0.AddMinutes(-10), AdmittedMemMb = 3000, MemNeedNowMb = need,
            MemGrowthNowMbPerMin = growth,
        };
        Assert.Equal(1000 + adds, Watcher.Expected(1000, [r], T0, sharedGrowth: true));
    }

    [Theory]
    [InlineData(1000, 3000)]   // back to what it has needed already
    [InlineData(3600, 6000)]   // near that, it may go past it again
    public void ARunThatNeededMoreThanItsBooking_IsNotHeldToTheBookingAfterADip(long need, long adds)
    {
        var r = new RunRecord
        {
            Id = "g", Command = "x", Args = [], State = RunState.Running, AdmittedUtc = T0.AddMinutes(-10), AdmittedMemMb = 1500, MemNeedMb = 4000,
            MemNeedNowMb = need, MemGrowthNowMbPerMin = 6000,
        };
        Assert.Equal(1000 + adds, Watcher.Expected(1000, [r], T0));
        Assert.Equal(adds, Measured.ToComeMb(r, T0));
    }

    [Fact]
    public void ManyRunsThatStartFast_DoNotShutTheFloorWithHalfTheMemoryFree()
    {
        // build3, 2026-12-29: 29.3 GB expected of the 28.2 there may be, with 14.5 in use and at most 12.7 seen in the minute after
        var runs = Enumerable.Range(0, 4).Select(i => new RunRecord
        {
            Id = "r" + i, Command = "x", Args = [], State = RunState.Running, AdmittedUtc = T0.AddSeconds(-70), AdmittedMemMb = 1536, MemNeedNowMb = 700,
            MemGrowthNowMbPerMin = 3700,
        }).ToList();
        Assert.Equal(14_500 + 4 * (1536 - 700), Watcher.Expected(14_500, runs, T0));
        Assert.InRange(Watcher.Expected(14_500, runs, T0), 0, Watcher.LimitOf(29_732, 0));
    }

    [Fact]
    public void SwitchedOff_AGateOpensAtOnce()
    {
        var s = Decided(new Side(8), On, expected: 2000);
        Assert.Single(s.Holds);
        Watcher.Decide(s, new Side(8).Judge, null, 2000, 1000, 0, new Lasting(Gate.Step), 2000, On with { Floor = Config.Switch.Off }, T0.AddSeconds(60));
        Assert.Equal(Gate.Phase.Open, s.Floor.State);
        Assert.NotNull(s.Holds.Single().ToUtc);
    }

    [Fact]
    public void Observing_WakesNobody_AndLeavesAdmissionsCpuSampleAlone()
    {
        var floor = new Lasting(Gate.Step);
        foreach (var on in new[] { Config.Switch.Observe, Config.Switch.On })
        {
            var (s, woke) = (new PressureState(), false);
            for (var t = 0; t < 300; t += 5)
                woke |= Watcher.Decide(s, new Side(8).Judge, new HostPressure(T0, false, t < 60, false), 100, 1000, 0, floor, t, new Config.Switches(Pressure: on), T0.AddSeconds(t));
            Assert.Equal(on == Config.Switch.On, woke);
            Assert.Equal(Gate.Phase.Open, s.Pressure.State);
        }
        var before = Environment.GetEnvironmentVariable(Host.LoadEnvVar);
        Environment.SetEnvironmentVariable(Host.LoadEnvVar, null);
        try
        {
            Assert.Equal(!OperatingSystem.IsMacOS(), Host.MemoryInUseMb() > 0);
            Assert.False(File.Exists(Path.Combine(_home.Path, "host-cpu")));
        }
        finally { Environment.SetEnvironmentVariable(Host.LoadEnvVar, before); }
    }

    // ---- an admission pass ----

    static void Shut(bool enforced, DateTime? at = null)
    {
        var now = at ?? DateTime.UtcNow;
        var s = new PressureState { AtUtc = now, Memory = true };
        s.Pressure.Enforced = enforced;
        s.Pressure.See("jobs here are waiting on memory", false, now);
        PressureState.Write(s);
    }

    static RunRecord Waiter(string id, double secondsAgo, long memMb = 256, bool running = false, bool reserve = false)
    {
        var me = ProcUtil.OwnStart();
        var r = new RunRecord
        {
            Id = id, Name = id, Command = "/bin/sh", Args = [], State = RunState.Queued, Queue = "q", AdmittedCores = 1, AdmittedMemMb = memMb,
            QueuedUtc = DateTime.UtcNow.AddSeconds(-secondsAgo), HeartbeatUtc = DateTime.UtcNow, Arbitrated = true, Hold = running, HeldRunning = running,
            Reserve = reserve, RunnerPid = Environment.ProcessId, RunnerStartUtc = me.Utc, RunnerStartTicks = me.Ticks,
        };
        Store.Save(r);
        return r;
    }

    static bool Admitted(string id) => Store.Load(id)!.AdmittedUtc is not null;
    static void Pass() => Assert.Equal(Arbiter.Outcome.Done, Arbiter.Pass("q", null, TimeSpan.FromSeconds(5)));

    [Fact]
    public void WhileAGateIsShut_NothingNewStarts_AndTheWaiterAndTheReportSayWhy()
    {
        Shut(enforced: true);
        Waiter("newwork00001", 5);
        Waiter("running00001", 4, running: true);
        Pass();
        Assert.False(Admitted("newwork00001"));
        Assert.Contains("waiting on memory", Store.Load("newwork00001")!.Waiting!.Gate);
        Assert.True(Admitted("running00001"));

        var now = DateTime.UtcNow;
        var snapshot = QueueReport.Take(Config.Queue("q"), Store.LoadLive(), 1, 256, now);
        Assert.False(snapshot.AdmitsProbe);
        using var doc = JsonDocument.Parse(QueueReport.Json([snapshot], new Dictionary<string, string>(), now));
        Assert.Equal("closed", doc.RootElement.GetProperty("host").GetProperty("pressure").GetProperty("pressureGate").GetProperty("state").GetString());
        Assert.Contains("nothing new starts here now", QueueReport.Text([snapshot], new Dictionary<string, string>(), now));

        // a watcher that went away closes nothing
        Shut(enforced: true, at: now.AddMinutes(-2));
        Pass();
        Assert.True(Admitted("newwork00001"));
    }

    [Theory]
    [InlineData("pause", "mine")]
    [InlineData("stop", "mine")]
    [InlineData("observe", null)]
    [InlineData("off", null)]
    public void TheGatesReachOnlyTheRepositoriesRoomIsTakenBackFrom(string takeBack, string? reached)
    {
        _home.WriteFile("tman.kdl", $"scheduler {{\n    take-back \"{takeBack}\"\n    take-back-repos \"mine\"\n}}\n");
        var s = new PressureState();
        Watcher.Decide(s, new Side(8).Judge, null, 100, 1000, 0, new Lasting(Gate.Step), 1000, Config.MachineSwitches(), T0);
        PressureState.Write(s);
        Assert.Equal(reached is null ? null : [reached], PressureState.Read()!.KeepsOut);
    }

    static void Labelled(string id, double ago, string? by, string? repo, string? kind = "test", bool hold = false, long memMb = 5000, Action<RunRecord>? also = null)
    {
        var r = Waiter(id, ago, memMb);
        (r.Labels, r.Hold) = (new SortedDictionary<string, string>(), hold);
        foreach (var (k, v) in new[] { ("by", by), ("repo", repo), ("kind", kind) }) if (v is not null) r.Labels[k] = v;
        also?.Invoke(r);
        Store.Save(r);
    }

    static void KeepingOut(Action<PressureState>? also = null)
    {
        var s = PressureState.Read()!;
        s.KeepsOut = ["mine"];
        also?.Invoke(s);
        PressureState.Write(s);
    }

    [Theory]
    [InlineData(null, "mine", "ci", true)]          // a CI job's hold
    [InlineData("agent", "client", "test", false)]  // another repository
    [InlineData(null, "mine", "test", false)]       // the user's own
    [InlineData("agent", "mine", "release", false)]
    [InlineData(null, null, null, false)]
    public void WhileAGateIsShut_WorkThatNeverGivesRoomBack_StartsAsBefore_AlsoPastOneThatHasTo(string? by, string? repo, string? kind, bool hold)
    {
        Shut(enforced: true);
        KeepingOut();
        Labelled("agentsrun001", 50, "agent", "mine");   // two of them do not fit the queue's 8 GB
        Labelled("other0000001", 5, by, repo, kind, hold);
        Pass();
        Assert.False(Admitted("agentsrun001"));
        Assert.True(Admitted("other0000001"));
    }

    [Fact]
    public void WhatAnAdmittedRunWaitsFor_AndAService_AreNeverKeptOut()
    {
        var s = new PressureState { KeepsOut = ["mine"] };
        bool Reached(Action<RunRecord>? also = null) { Labelled("x", 0, "agent", "mine", also: also); return s.Reaches(Store.Load("x")!); }
        Assert.True(Reached());
        Assert.False(Reached(r => r.Service = true));
        Assert.False(Reached(r => r.WithinRun = "outer"));
        Assert.True(new PressureState().Reaches(Waiter("y", 0)));
    }

    [Fact]
    public void TimeAGateHeldTheLine_IsTakenFromTheAgeOfThoseItKeepsOutOnly()
    {
        Admission.StarvationBound = TimeSpan.FromMinutes(5);
        var now = DateTime.UtcNow;
        Shut(enforced: true, at: now);
        KeepingOut(s => s.Holds = [new(now.AddMinutes(-20), null)]);
        Labelled("agentsrun001", 1200, "agent", "mine");
        Labelled("cihold000001", 1200, null, "mine", "ci", hold: true);
        Assert.InRange(Admission.InLine(Store.Load("agentsrun001")!, now).TotalMinutes, -0.1, 0.1);
        Assert.InRange(Admission.InLine(Store.Load("cihold000001")!, now).TotalMinutes, 19.9, 20.1);
    }

    [Fact]
    public void WhileAGateReopens_TheOthersTakeNoTurnOfThoseItKeepsOut()
    {
        var now = DateTime.UtcNow;
        var s = new PressureState { AtUtc = now, KeepsOut = ["mine"] };
        (s.Floor.State, s.Floor.Enforced, s.Floor.Allow, s.Floor.StepUtc, s.Floor.SinceUtc) = (Gate.Phase.Reopening, true, 1, now.AddSeconds(-20), now.AddMinutes(-2));
        RunRecord Started(string repo) { Labelled("s", 30, "agent", repo, also: r => r.AdmittedUtc = now.AddSeconds(-5)); return Store.Load("s")!; }
        Assert.Null(s.Refusing(new(1, 100), [Started("client")], now));
        Assert.NotNull(s.Refusing(new(1, 100), [Started("mine")], now));
    }

    [Fact]
    public void WhereARunStandsStill_TheRoomIsShutOnlyToWorkThatGivesWay()
    {
        Measured.Room Of(List<string>? keepsOut) => Measured.RoomOf(Config.Queue("q"), [],
            new PressureState { AtUtc = T0, KeepsOut = keepsOut, Paused = ["p"] }, new(1, 1000), 0.05, T0);
        Assert.NotNull(Of(null).Closed);
        Assert.Null(Of(["mine"]).Closed);
        Assert.NotNull(Of(["mine"]).ClosedToGiving);
        Assert.False(Of(["mine"]).HasMemoryFor(new(1, 1)));
    }

    [Fact]
    public void AStartIntoMemoryThatIsNotThere_IsSeen_AndWhereNothingIsMeasuredNothingIsHeld()
    {
        Measured.Room Of(Host.Usage? host) => Measured.RoomOf(Config.Queue("q"), [], new PressureState { AtUtc = T0, KeepsOut = ["mine"] }, host, 0.05, T0);
        Assert.True(Of(new(1, 4000)).HasMemoryFor(new(1, 3000)));
        Assert.False(Of(new(1, 4000)).HasMemoryFor(new(1, 5000)));
        Assert.True(Of(null).HasMemoryFor(new(1, 5000)));
    }

    [Theory]
    [InlineData(0.05, true, false)]
    [InlineData(null, true, true)]    // the whole growth is kept for each: the bookings hold, as before
    [InlineData(0.05, false, true)]   // nothing here that ends: it would wait for ever
    public void WithOneReserve_WhatGivesWayStartsOnlyIntoMemoryThatIsThere_AndCiGoesPastIt(double? reserve, bool working, bool starts)
    {
        _home.WriteFile(Measured.TuningName, "{\"measured\": \"on\"}");
        // every gate open, but a run stands still for want of memory
        PressureState.Write(new PressureState { AtUtc = DateTime.UtcNow, KeepsOut = ["mine"], GrowthReserve = reserve, Paused = ["p"] });
        if (working) Labelled("working00001", 60, null, "client", memMb: 100, also: r => (r.State, r.AdmittedUtc) = (RunState.Running, DateTime.UtcNow.AddSeconds(-50)));
        Labelled("agentsrun001", 50, "agent", "mine");
        Pass();
        Assert.Equal(starts, Admitted("agentsrun001"));
        if (starts) return;
        Assert.Contains("no memory for it", Store.Load("agentsrun001")!.Waiting!.Gate);
        Labelled("cihold000001", 5, null, "mine", "ci", hold: true);
        Labelled("smaller00001", 4, "agent", "mine", memMb: 10);
        Pass();
        Assert.True(Admitted("cihold000001"));
        Assert.False(Admitted("smaller00001"));   // nobody of them while one stands still
    }

    [Theory]
    [InlineData(1, 40, true)]        // the first of them has no memory: a small one that has it does not wait for it
    [InlineData(1200, 40, false)]    // until it has waited so long that the line drains for it
    public void OneThereIsNoMemoryFor_LetsSmallerOnesPast_ForAWhile(double waited, long smallMb, bool past)
    {
        const long used = 10_000;
        var (host, bound) = (Admission.MeasureHost, Admission.StarvationBound);
        (Admission.MeasureHost, Admission.StarvationBound) = (() => new Host.Usage(1, used), TimeSpan.FromMinutes(5));
        try
        {
            _home.WriteFile("tman.kdl", "queue \"q\" {\n    cores 4000\n    mem 4000g\n}\n");
            _home.WriteFile(Measured.TuningName, "{\"measured\": \"on\"}");
            // a machine with 3 GB more than what is in use now, and a little for the reserve and the margin
            PressureState.Write(new PressureState { AtUtc = DateTime.UtcNow, KeepsOut = ["mine"], GrowthReserve = 0.02, LimitMb = (long)((used + 3000) / 0.93) });
            Labelled("working00001", 60, null, "client", memMb: 100, also: r => (r.State, r.AdmittedUtc, r.MemNeedNowMb) = (RunState.Running, DateTime.UtcNow.AddSeconds(-300), 100));
            Labelled("bigone000001", waited, "agent", "mine", memMb: 500_000);
            Labelled("smaller00001", 0.5, "agent", "mine", memMb: smallMb);
            Pass();
            Assert.False(Admitted("bigone000001"));
            Assert.Equal(past, Admitted("smaller00001"));
        }
        finally { (Admission.MeasureHost, Admission.StarvationBound) = (host, bound); }
    }

    [Fact]
    public void ARoomOpenToAllButThoseThatGiveWay_KeepsOneOfThemWaiting_AndThePassGoesOn()
    {
        var host = Admission.MeasureHost;
        Admission.MeasureHost = () => new Host.Usage(1, 10_000);
        try
        {
            _home.WriteFile("tman.kdl", "queue \"q\" {\n    cores 4000\n    mem 4000g\n}\n");
            _home.WriteFile(Measured.TuningName, "{\"measured\": \"on\"}");
            PressureState.Write(new PressureState { AtUtc = DateTime.UtcNow, KeepsOut = ["mine"], Paused = ["p"] });
            // the bookings are full with a run that uses next to nothing
            Labelled("working00001", 900, null, "client", memMb: 4_096_000, also: r => (r.State, r.AdmittedUtc, r.MemNeedNowMb, r.MemNeedMb) = (RunState.Running, DateTime.UtcNow.AddMinutes(-10), 10, 10));
            Labelled("agentsrun001", 5, "agent", "mine", memMb: 100);
            Labelled("others000001", 4, "agent", "client", memMb: 100);
            Pass();
            Assert.False(Admitted("agentsrun001"));
            Assert.True(Admitted("others000001"));
        }
        finally { Admission.MeasureHost = host; }
    }

    [Theory]
    [InlineData(Gate.Phase.Closed, false)]
    [InlineData(Gate.Phase.Reopening, true)]
    public void WhileTheFloorReopens_WhatGivesWayHasTheRoomAgain(Gate.Phase floor, bool room)
    {
        var s = new PressureState { AtUtc = T0, KeepsOut = ["mine"] };
        s.Floor.State = floor;
        Assert.Equal(room, Measured.RoomOf(Config.Queue("q"), [], s, new(1, 1000), 0.05, T0).HasMemoryFor(new(1, 100)));
    }

    [Fact]
    public void WithOneReserveForAllGrowth_TheRoomIsNeverMoreThanTheMachineHas()
    {
        long Budget(double? reserve, long limit) => Measured.RoomOf(Config.Queue("q"), [],
            new PressureState { AtUtc = T0, GrowthReserve = reserve, LimitMb = limit }, new(1, 1000), 0.05, T0).BudgetMemMb;
        Assert.Equal(8192, Budget(null, 6000));
        Assert.Equal(6000, Budget(0.05, 6000));
        Assert.Equal(8192, Budget(0.05, 9000));
    }

    [Fact]
    public void Observing_ChangesNothing_AndLogsWhoWouldHaveWaited()
    {
        Shut(enforced: false);
        Waiter("newwork00001", 5);
        Pass();
        Assert.True(Admitted("newwork00001"));
        var line = File.ReadAllLines(Path.Combine(_home.Path, Watcher.LogName)).Single();
        Assert.Contains("would have waited", line);
        Assert.Contains("newwork00001", line);
    }

    [Fact]
    public void AnObservingWatcher_ChangesNoAdmission()
    {
        // one line, judged with nobody watching and then with every state an observing watcher can leave behind
        string Judge(Action<PressureState>? seen)
        {
            foreach (var f in Directory.EnumerateFiles(Path.Combine(_home.Path, "runs"))) File.Delete(f);
            File.Delete(Path.Combine(_home.Path, PressureState.FileName));
            if (seen is not null)
            {
                var s = new PressureState { AtUtc = DateTime.UtcNow };
                seen(s);
                Assert.All(s.Gates, g => Assert.False(g.Enforced));
                PressureState.Write(s);
            }
            // past both bounds, inside them, and new; some fit and some do not
            Waiter("large0000001", 1200, memMb: 6000);
            Waiter("large0000002", 700, memMb: 6000);
            Waiter("medium000001", 400, memMb: 1500);
            Waiter("reserver0001", 200, memMb: 1500, reserve: true);
            Waiter("small0000001", 20);
            Waiter("running00001", 10, running: true);
            Pass();
            var now = DateTime.UtcNow;
            var all = Store.LoadLive();
            return string.Join(" ", all.OrderBy(r => r.Id, StringComparer.Ordinal).Select(r => $"{r.Id}:{r.AdmittedUtc is not null}:{r.Waiting?.Position}:{r.Waiting?.ReservationHolder}:{r.Waiting?.Gate}"))
                + $" probe:{QueueReport.Take(Config.Queue("q"), all, 1, 256, now).AdmitsProbe}";
        }
        var alone = Judge(null);
        Assert.Contains("True", alone);
        Assert.Contains("False", alone);
        var longAgo = DateTime.UtcNow.AddMinutes(-30);
        Assert.Equal(alone, Judge(_ => { }));
        Assert.Equal(alone, Judge(s => { s.Memory = true; s.Pressure.See("memory", false, longAgo); s.Floor.See("floor", false, longAgo); }));
        Assert.Equal(alone, Judge(s => { s.Pressure.See("memory", false, longAgo); s.Pressure.See(null, false, DateTime.UtcNow); }));
    }

    [Fact]
    public void TimeAGateHeldTheLine_DoesNotStarveAWaiter()
    {
        Admission.StarvationBound = TimeSpan.FromMinutes(5);
        var r = Waiter("newwork00001", 360);
        var now = DateTime.UtcNow;
        Assert.True(Admission.InLine(r, now) >= Admission.StarvationBound);
        PressureState.Write(new PressureState { AtUtc = now, Holds = [new(now.AddMinutes(-4), now.AddMinutes(-1))] });
        Assert.Equal(3, Admission.InLine(r, now).TotalMinutes, 1);
    }

    // ---- between the two sides, and the config ----

    [Fact]
    public void ThePeersPressure_StandsUntilItIsStale_ThoughAnotherWriterDropsIt()
    {
        HostLoad.PeerStore = () => Path.Combine(_home.Path, "no-such-peer");
        var now = DateTime.UtcNow;
        var theirs = new HostPressure(now, true, false, true);
        HostLoad.Write(Store.Root, new HostLoad.Reading(now, "windows", 4, 8000, 0, 0, Pressure: theirs), HostLoad.PeerFileName);
        Assert.Equal(theirs, HostLoad.PeerPressure(now));
        HostLoad.Write(Store.Root, new HostLoad.Reading(now, "windows", 4, 8000, 0, 0), HostLoad.PeerFileName);
        Assert.Equal(theirs, HostLoad.PeerPressure(now.AddSeconds(10)));
        Assert.Null(HostLoad.PeerPressure(now.AddMinutes(5)));
    }

    [Fact]
    public void BothGates_ObserveUnlessTheMachineSaysOtherwise()
    {
        Assert.Equal(new Config.Switches(), Config.MachineSwitches());
        Assert.Equal(Config.Switch.Observe, Config.MachineSwitches().Pressure);
        Assert.Equal(Config.Switch.Observe, Config.MachineSwitches().Floor);
        _home.WriteFile("tman.kdl", "scheduler {\n    pressure \"on\"\n    floor \"off\"\n}\n");
        Assert.Equal((Config.Switch.On, Config.Switch.Off), (Config.MachineSwitches().Pressure, Config.MachineSwitches().Floor));
    }

    [LinuxFact("reads /proc")]
    public async Task ARealWatcher_JudgesARealMachine()
    {
        var before = Environment.GetEnvironmentVariable(Host.LoadEnvVar);
        Environment.SetEnvironmentVariable(Host.LoadEnvVar, null);
        try
        {
            if (PressureSource.Take() is null) return; // a kernel without PSI has no watcher, which is the rule
            // admission averages outside load over the time since its own last sample: a watcher must not take one
            Assert.NotNull(Host.MeasureUsage());
            var sample = Path.Combine(_home.Path, "host-cpu");
            var taken = File.ReadAllText(sample);
            var touched = Directory.GetFiles(Path.Combine(_home.Path, "runs"), "*.evt").Length;
            // the Windows host of this side: 1000 cores busy, this side's own among them, and nobody booked them
            var peer = Path.Combine(_home.Path, "peer");
            Directory.CreateDirectory(peer);
            HostLoad.Write(peer, new HostLoad.Reading(DateTime.UtcNow, "windows", 1000, 1024, 0, 0));
            _home.WriteFile("tman.kdl", $"physical-host \"box\" {{ cores 64; mem 64g; share \"50%\"; peer \"{peer}\" }}\n");
            using (Watcher.Offer())
            using (Watcher.Offer())
            {
                var since = DateTime.UtcNow;
                while (PressureState.Current(DateTime.UtcNow) is null)
                {
                    Assert.True(DateTime.UtcNow - since < TimeSpan.FromSeconds(60), "no judgement within a minute");
                    await Task.Delay(500);
                }
                await Task.Delay(2 * Watcher.Every);
            }
            var s = PressureState.Read()!;
            Assert.NotNull(s.Reading!.MemStallPct);
            Assert.Equal(1000 - s.Busy[^1].Cores, s.Busy[^1].Outside!.Value, precision: 6);   // less the reading's own figure, not a sample of its own
            Assert.Equal(taken, File.ReadAllText(sample));
            Assert.Equal(touched, Directory.GetFiles(Path.Combine(_home.Path, "runs"), "*.evt").Length);
            Assert.True(s.LimitMb > 0);
        }
        finally { Environment.SetEnvironmentVariable(Host.LoadEnvVar, before); }
    }

    /// <summary>A machine that starts by real use, with one reserve for the growth of all and about 3 GB more than what is in use; "mine" gives way.</summary>
    /// <param name="bookGb">What may be booked: more than there is, and what does not give way starts by its booking.</param>
    void WithThreeGbFree(Action test, int bookGb = 13)
    {
        const long used = 10_000;
        var (host, bound) = (Admission.MeasureHost, Admission.StarvationBound);
        (Admission.MeasureHost, Admission.StarvationBound) = (() => new Host.Usage(1, used), TimeSpan.FromMinutes(5));
        try
        {
            _home.WriteFile("tman.kdl", "queue \"q\" {\n    cores 4000\n    mem " + bookGb + "g\n}\n");
            _home.WriteFile(Measured.TuningName, "{\"measured\": \"on\"}");
            PressureState.Write(new PressureState { AtUtc = DateTime.UtcNow, KeepsOut = ["mine"], GrowthReserve = 0.02, LimitMb = (long)((used + 3000) / 0.93) });
            test();
        }
        finally { (Admission.MeasureHost, Admission.StarvationBound) = (host, bound); }
    }

    static string Why(string id) => Store.Load(id) is { } r ? $"{id}: {r.State}, {r.Waiting?.Gate ?? "no reason"}" : $"{id}: gone";

    // ends in ten minutes, by its history
    static void Working(long memMb, long? nowMb = null) => Labelled("working00001", 1300, null, "client", memMb: memMb, also: r => (r.State, r.AdmittedUtc, r.MemNeedNowMb, r.Prediction) =
        (RunState.Running, DateTime.UtcNow.AddSeconds(-300), nowMb ?? memMb, new History.Prediction { MemMb = memMb, Cores = 1, MedianWallSeconds = 900, WallSeconds = 900 }));

    static void Small(string repo = "mine", Action<RunRecord>? also = null) => Labelled("smaller00001", 5, "agent", repo, memMb: 40, also: r =>
    {
        r.Prediction = new History.Prediction { MemMb = 40, Cores = 1, MedianWallSeconds = 5, WallSeconds = 5 };
        also?.Invoke(r);
    });

    // The work here may still grow by 2.9 GB, so one reserve is kept for all growth, with the wider margin:
    // 13 GB less 10 in use, the reserve and a margin of 10% (1331 MB) leave about 1.7 GB, and half the margin is about 0.7 GB more
    [Theory]
    [InlineData(2100, 100, true, false)]     // it misses by less than half the margin; what it leaves of that half is for nobody, however small
    [InlineData(2600, 2100, false, false)]   // it misses by more: nobody behind it gets what it could not use
    [InlineData(500, 2100, true, false)]     // it fits as it is; the next one is then the longest there is no memory for, and misses by more
    [InlineData(100, 2100, true, true)]      // and here by less
    public void TheLongestWaiterThereIsNoMemoryFor_MayTakeHalfTheMargin_AndNobodyElse(long firstMb, long secondMb, bool first, bool second) => WithThreeGbFree(() =>
    {
        Working(3000, nowMb: 100);
        Labelled("longest00001", 60, "agent", "mine", memMb: firstMb, also: Known);
        Labelled("nextone00001", 30, "agent", "mine", memMb: secondMb, also: Known);
        Pass();
        Assert.Equal(first, Admitted("longest00001"));
        Assert.Equal(second, Admitted("nextone00001"));
    });

    static void Known(RunRecord r) => r.Prediction = new History.Prediction { Source = "key", MemMb = r.AdmittedMemMb ?? 0, Cores = 1, MedianWallSeconds = 60, WallSeconds = 60 };

    // the margin is for what nobody foresaw, and what a run without a history needs is not foreseen
    [Theory]
    [InlineData("key", 2100, 2100, true)]
    [InlineData("pooled", 1500, 2100, true)]
    [InlineData(null, 0, 2100, false)]        // no history
    [InlineData("few", 2100, 2100, false)]    // two runs prove nothing
    [InlineData("key", 2101, 2100, false)]    // it books less than such runs needed
    [InlineData(null, 0, 500, true)]          // what fits without the margin starts all the same
    public void TheMarginIsLent_OnlyToARunWhoseNeedIsKnown(string? source, long predictedMb, long bookedMb, bool admits) => WithThreeGbFree(() =>
    {
        Working(3000, nowMb: 100);
        Labelled("longest00001", 60, "agent", "mine", memMb: bookedMb, also: r =>
        {
            if (source is not null) r.Prediction = new History.Prediction { Source = source, MemMb = predictedMb, Cores = 1, MedianWallSeconds = 60, WallSeconds = 60 };
        });
        Pass();
        Assert.Equal(admits, Admitted("longest00001"));
    });

    static readonly SortedDictionary<string, string> Mine = new(StringComparer.Ordinal) { ["by"] = "agent", ["repo"] = "mine", ["kind"] = "test" };

    [Theory]
    [InlineData(null, 2100, true)]     // nobody waits for memory: the run that arrives is the longest there is none for
    [InlineData(null, 2600, false)]    // more than half the margin
    [InlineData(3000L, 2100, false)]   // one that waits for memory already has it
    [InlineData(500L, 2100, false)]    // that one takes its room first, and with it the arrival misses by more than half
    public void ARunThatArrives_IsToldWhatThePassWouldLendIt(long? waitingMb, long probeMb, bool admits) => WithThreeGbFree(() =>
    {
        Working(12_000, nowMb: 100);     // the bookings are full, so only the memory that is there decides
        if (waitingMb is { } mb) Labelled("longest00001", 60, "agent", "mine", memMb: mb);
        QueueReport.Snapshot Asked(SortedDictionary<string, string>? labels) =>
            QueueReport.Take(Config.Queue("q"), Store.LoadLive(), 1, probeMb, DateTime.UtcNow, probeLabels: labels);
        Assert.Equal(admits, Asked(Mine).AdmitsProbe);
        Assert.False(Asked(null).MeasuredAdmitsProbe);     // no word of who asks: nothing is lent
        Assert.False(Asked(new(Mine) { ["repo"] = "client" }).MeasuredAdmitsProbe);
        using var doc = JsonDocument.Parse(QueueReport.Json([Asked(null)], new Dictionary<string, string>(), DateTime.UtcNow));
        var measured = doc.RootElement.GetProperty("queues")[0].GetProperty("measured");
        Assert.Equal(waitingMb is not 3000, measured.TryGetProperty("lends", out var lends));
        if (waitingMb is 3000) return;
        Assert.InRange(lends.GetProperty("memMb").GetInt64(), 660, 670);
        Assert.Equal("mine", Assert.Single(lends.GetProperty("repos").EnumerateArray().ToList()).GetString());
        // and the pass does as it was told
        Labelled("arrives00001", 0, "agent", "mine", memMb: probeMb, also: Known);
        Pass();
        if (waitingMb is null) Assert.Equal(admits, Admitted("arrives00001"));
    });

    [Theory]
    [InlineData("mine", 2100, true)]
    [InlineData("mine", 2600, false)]      // the bookings have room for it, the memory does not
    [InlineData("client", 2600, true)]     // work that gives way to nobody starts by its booking
    public void ARunThatArrives_IsNotToldToCome_WhereOnlyTheBookingsHaveRoom(string repo, long probeMb, bool admits) => WithThreeGbFree(() =>
    {
        Working(3000, nowMb: 100);
        Assert.Equal(admits, QueueReport.Take(Config.Queue("q"), Store.LoadLive(), 1, probeMb, DateTime.UtcNow,
            probeLabels: new(Mine) { ["repo"] = repo }).AdmitsProbe);
        Labelled("arrives00001", 0, "agent", repo, memMb: probeMb, also: Known);
        Pass();
        Assert.Equal(admits, Admitted("arrives00001"));
    });

    [Fact]
    public void NoMarginIsLent_WhereTheWholeGrowthIsKept_OrOneStandsStill()
    {
        Measured.Room Of(double? reserve, params string[] paused) => Measured.RoomOf(Config.Queue("q") with { MemMb = 10_000 }, [],
            new PressureState { AtUtc = T0, KeepsOut = ["mine"], GrowthReserve = reserve, Paused = [.. paused] }, new(1, 5000), 0.05, T0);
        var room = Of(0.02);
        Assert.Equal((4500, 500), (room.FreeMemMb, room.MarginMb));     // nothing here grows: the narrow margin
        Assert.False(room.HasMemoryFor(new(1, 4600)));
        Assert.True(room.Lend(new(1, 4600)));
        Assert.True(room.HasMemoryFor(new(1, 4600)) && room.Fits(new(1, 4600)));
        room.EndLoan();
        Assert.False(room.HasMemoryFor(new(1, 4600)) || room.Fits(new(1, 4600)));
        Assert.False(room.Lend(new(1, 4800)));                     // more than half
        Assert.False(room.Lend(new(1, 100)));                      // it needs none
        Assert.False(Of(null).Lend(new(1, 4600)));
        Assert.False(Of(0.02, "p").Lend(new(1, 4600)));
    }

    [Theory]
    [InlineData(600, "mine", "mine")]
    [InlineData(1200, "mine", "mine")]      // also once the large one is past `backfill-until`: it ends first, by its history
    [InlineData(1200, "client", "mine")]
    [InlineData(1200, "mine", "client")]
    public void AShortRunStartsAheadOfALargeOne_ThatWaitsForWorkEndingLater(double waited, string bigRepo, string smallRepo) => WithThreeGbFree(() =>
    {
        Working(9000);
        Labelled("bigone000001", waited, "agent", bigRepo, memMb: 5000);
        Small(smallRepo);
        Pass();
        Assert.False(Admitted("bigone000001"), Why("bigone000001"));
        Assert.True(Admitted("smaller00001"), Why("smaller00001"));
        var ended = Store.Load("working00001")!;
        ended.State = RunState.Exited;
        Store.Save(ended);
        Admission.MeasureHost = () => new Host.Usage(1, 1000);
        Pass();
        Assert.True(Admitted("bigone000001"), Why("bigone000001"));
    });

    [Theory]
    [InlineData("working00001", true)]
    [InlineData("nobody000001", false)]    // no run of that id is admitted here
    [InlineData("peer:working1", false)]   // nothing here says when a run of the other side ends, so its work would pass for ever
    public void WorkStartedInsideAnAdmittedRun_DoesNotWaitBehindOneThatWaitsForThatRunsMemory(string outer, bool starts) => WithThreeGbFree(() =>
    {
        // books nothing, as a wrapper does whose own runs book for themselves, and holds 9 GB all the same
        Labelled("working00001", 1300, null, "client", memMb: 0, also: r => (r.State, r.AdmittedUtc, r.AdmittedCores, r.MemNeedNowMb, r.CurrentMemMb) =
            (RunState.Running, DateTime.UtcNow.AddSeconds(-300), 0, 9000, 9000));
        Labelled("bigone000001", 1200, "agent", "mine", memMb: 5000);     // fits the bookings: only memory keeps it waiting
        Small(also: r => (r.OuterId, r.Prediction) = (outer, null));       // nothing says that it ends first
        Pass();
        Assert.False(Admitted("bigone000001"), Why("bigone000001"));
        Assert.Equal(starts, Admitted("smaller00001"));
    }, bookGb: 30);     // more than there is, so the bookings alone would let the large one start
}
