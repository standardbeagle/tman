using Xunit;

namespace Tman.Tests;

/// <summary>
/// Starts that take the booked cores past the queue's limit (docs/design/scheduling.md §7 A9, INV-A9; model recent-peak.kdl). A machine that is
/// quiet for a moment has no room, nothing starts past the cores while the gate says slowed, and the starvation rule stops at a quarter past.
/// </summary>
[Collection("cwd")]
public sealed class RecentPeakTests : IDisposable
{
    readonly TempDir _home = new();
    readonly string? _prevHome = Environment.GetEnvironmentVariable("TMAN_HOME");

    public RecentPeakTests() => Environment.SetEnvironmentVariable("TMAN_HOME", _home.Path);

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("TMAN_HOME", _prevHome);
        _home.Dispose();
    }

    static readonly DateTime Now = DateTime.UtcNow;

    /// <summary>build1's queue: 6 of its 8 cores.</summary>
    static readonly NamedQueue Six = new("default", 6, 24 * 1024, TimeSpan.FromHours(8), 1, 1024);
    static readonly NamedQueue SixSlowed = Six with { Slowed = true };

    static RunRecord CiHold(double cores, double minutes = 60) => new()
    {
        Id = $"ci{cores}", Command = "hold", Args = [], Hold = true, Queue = "default", RunnerPid = Environment.ProcessId, State = RunState.Running,
        QueuedUtc = Now.AddMinutes(-minutes), AdmittedUtc = Now.AddMinutes(-minutes), AdmittedCores = cores, AdmittedMemMb = 1024,
    };

    /// <summary>A run that computes now, so the busy cores show what it takes.</summary>
    static RunRecord Suite(double cores)
    {
        var run = CiHold(cores);
        (run.Hold, run.CurrentCores) = (false, cores);
        return run;
    }

    static RunRecord Waits(string id, double minutes, double cores, bool hold = false) => new()
    {
        Id = id, Command = "x", Args = [], Hold = hold, Queue = "default", RunnerPid = Environment.ProcessId, State = RunState.Queued,
        QueuedUtc = Now.AddMinutes(-minutes), AdmittedCores = cores, AdmittedMemMb = 1024,
    };

    static bool Starts(RunRecord w, NamedQueue queue, RunRecord[] admitted, RunRecord[]? line = null, Measured.Room? room = null) =>
        Admission.Admits(w, queue, Admission.CostOf(w), false, [.. admitted, .. line ?? [], w], [.. admitted], null, room is null ? null : (_, c, past) => room.Fits(c, past));

    static PressureState Read(params (double SecondsAgo, double Cores)[] readings)
    {
        var s = new PressureState { AtUtc = Now };
        foreach (var (ago, cores) in readings) s.SawBusy(cores, Now.AddSeconds(-ago));
        return s;
    }

    /// <summary>A watcher that read every ten seconds; each figure lasts until the next one.</summary>
    static PressureState Watched(params (double SecondsAgo, double Cores)[] from) => Read(
        [.. Enumerable.Range(0, (int)from[0].SecondsAgo / 10 + 1).Select(i => from[0].SecondsAgo - 10 * i).Select(ago => (ago, from.Last(f => f.SecondsAgo >= ago).Cores))]);

    static Measured.Room RoomWith(PressureState? watched, double busyNow, params RunRecord[] admitted) =>
        Measured.RoomOf(Six, admitted, watched, new Host.Usage(busyNow, 4096), 0.1, Now);

    [Fact]
    public void EachReadingCountsUntilTheNext_AndTheAverageIsKnownOnceTheyCoverTheWindow()
    {
        Assert.Equal(275 / 75d, Watched((80, 1), (40, 6), (0, 2)).BusyLately(Now)!.Value, precision: 6);   // 35 s of 1, 40 s of 6
        Assert.Equal(115 / 75d, Watched((120, 6), (80, 1), (40, 2), (0, 2)).BusyLately(Now)!.Value, precision: 6);   // that peak is over
        Assert.Null(Watched((40, 1), (0, 1)).BusyLately(Now));                          // not watched long enough
        Assert.Null(Read((200, 1), (0, 1)).BusyLately(Now));                            // nobody looked in between
        Assert.Null(Read((120, 1), (100, 1), (80, 1)).BusyLately(Now));                 // and nobody looks any more
        Assert.Null(new PressureState { AtUtc = Now }.BusyLately(Now));
    }

    // build1, 2026-12-23 19:17:45Z: 6.0 cores busy at 19:16:19Z, 3.9 a minute later, and a 2-core hold started on the difference
    [Fact]
    public void AQuietMoment_IsNoRoomPastTheBookedCores()
    {
        var suite = Suite(5);
        var room = RoomWith(Watched((80, 5), (60, 6), (0, 3.9)), busyNow: 3.9, suite);
        Assert.True(room.FreeCores >= 2, room.Describe());
        Assert.True(room.LastingCores < 1, room.Describe());
        Assert.False(Starts(Waits("w", 1, 2), Six, [suite], room: room));      // 7 of 6 booked: by the cores that last
        Assert.True(Starts(Waits("w", 1, 1), Six, [suite], room: room));       // 6 of 6: the bookings hold it as ever

        var quiet = RoomWith(Watched((80, 3.9), (60, 3.5), (0, 3.9)), busyNow: 3.9, suite);
        Assert.True(Starts(Waits("w", 1, 2), Six, [suite], room: quiet));      // quiet all along: this room is real
    }

    /// <summary>Many runs at once swing: what the busiest moment left is not what is free. Load of right now counts all the same.</summary>
    [Fact]
    public void OnALargeMachine_WhatIsFreeOnAverageIsRoom()
    {
        var large = Six with { Cores = 32, MemMb = 64 * 1024 };
        var hold = CiHoldForGood(31);
        var swings = Read([.. Enumerable.Range(0, 11).Select(i => (100d - 10 * i, i % 2 == 0 ? 20d : 31d))]);
        Measured.Room At(double busyNow) => Measured.RoomOf(large, [hold], swings, new Host.Usage(busyNow, 4096), 0.1, Now);
        Assert.True(Starts(Waits("w", 1, 3), large, [hold], room: At(20)), At(20).Describe());
        Assert.False(Starts(Waits("w", 1, 3), large, [hold], room: At(31)), At(31).Describe());
    }

    /// <summary>
    /// Two surfaces share the cores (WSL and Windows). What Windows' unbooked load takes is off the budget only while it lasts, so a dip there
    /// showed as room, as a dip here once did.
    /// </summary>
    [Theory]
    [InlineData(4.0)]      // busy there until 10 s ago
    [InlineData(0.0)]      // idle there all along: the room is real
    public void AQuietMomentOfTheOtherSurface_IsNoRoomPastTheBookedCores(double outsideThen)
    {
        var s = new PressureState { AtUtc = Now };
        for (var ago = 90; ago >= 0; ago -= 10) s.SawBusy(2, Now.AddSeconds(-ago), ago > 10 ? outsideThen : 0);
        var room = Measured.RoomOf(Six with { Cores = 8, BeforeOutside = (8, 8) }, [CiHoldForGood(3)], s, new Host.Usage(2, 4096), 0.1, Now);
        var idle = Measured.RoomOf(Six with { Cores = 8, BeforeOutside = (8, 8) }, [CiHoldForGood(3)], Watched((90, 2), (0, 2)), new Host.Usage(2, 4096), 0.1, Now);
        Assert.Equal(idle.LastingCores!.Value - outsideThen * 65 / 75, room.LastingCores!.Value, precision: 2);
        Assert.Equal(idle.FreeCores, room.FreeCores);       // what fits the bookings is judged by now, as ever
    }

    [Fact]
    public void LoadOfTheOtherSurfaceThatIsOffTheBudgetAlready_IsNotCountedTwice()
    {
        var s = new PressureState { AtUtc = Now };
        for (var ago = 90; ago >= 0; ago -= 10) s.SawBusy(2, Now.AddSeconds(-ago), ago >= 40 ? 3 : null);
        NamedQueue With(double outsideNow) => Six with { Cores = 8 - outsideNow, BeforeOutside = (8, 8) };
        Assert.Equal(2, s.BusyLately(Now, With(3))!.Value, precision: 6);                                                 // the same 3, or not known: as now
        Assert.Equal(2 + 2 * 45 / 75d, s.BusyLately(Now, With(1))!.Value, precision: 6);                       // it was 2 more, for 45 s
    }

    [Fact]
    public void WhatIsBusyNow_CountsEvenBeforeTheWatcherSeesIt()
    {
        var room = RoomWith(Watched((80, 1), (0, 1)), busyNow: 5);
        Assert.Equal(5, room.BusyLatelyCores);
    }

    [Fact]
    public void WhileSlowedOrUnwatched_NothingStartsPastTheBookedCores_ButWhatFitsThemDoes()
    {
        var suite = CiHold(5);
        suite.CurrentCores = 1;
        var slowed = Watched((80, 1), (40, 1), (0, 1));
        slowed.Pressure.State = Gate.Phase.Closed;                             // recorded only: the room itself stays open
        foreach (var watched in new[] { slowed, Watched((40, 1), (0, 1)) })
        {
            var room = RoomWith(watched, busyNow: 1, suite);
            Assert.Null(room.Closed);
            Assert.Null(room.LastingCores);
            Assert.Contains(room.NotLasting!, room.Describe());
            Assert.False(Starts(Waits("w", 1, 2), Six, [suite], room: room));
            Assert.True(Starts(Waits("w", 1, 1), Six, [suite], room: room));
        }
        // nobody watches, or it switches threads more than it works: no measured room at all
        slowed.Cpu = true;
        Assert.NotNull(RoomWith(slowed, busyNow: 1, suite).Closed);
        Assert.NotNull(RoomWith(null, busyNow: 1, suite).Closed);
    }

    [Fact]
    public void Slowed_IsThreadSwitchingOrTheClosedPressureGate_AndNotAShortageOfMemory()
    {
        Assert.False(new PressureState().Slowed);
        Assert.False(new PressureState { Memory = true }.Slowed);
        Assert.True(new PressureState { Cpu = true }.Slowed);
        var closed = new PressureState();
        closed.Pressure.State = Gate.Phase.Closed;
        Assert.True(closed.Slowed);
    }

    /// <summary>A watcher that takes over reads for half a minute before its first word. With short runs that hand the watch on, a window
    /// emptied each time would never fill.</summary>
    [Fact]
    public void AHandoverBetweenWatchers_KeepsTheWindow()
    {
        Assert.Equal(185 / 75d, Read((90, 1), (70, 6), (50, 1), (10, 2), (0, 2)).BusyLately(Now)!.Value, precision: 6);      // 40 s without a reading
        Assert.Null(Read((90, 1), (75, 6), (10, 2), (0, 2)).BusyLately(Now));                    // 65 s: nobody watched
    }

    [Fact]
    public void AWatcherThatEndedBeforeItsFirstWord_DoesNotEmptyTheWindow()
    {
        var left = Read((90, 1), (70, 6), (50, 1));
        left.AtUtc = Now.AddSeconds(-50);
        left.Cpu = true;
        var s = Watcher.Afresh(left);
        Assert.False(s.Slowed);                                                // what it judged is not believed
        s.SawBusy(2, Now);
        Assert.Equal(175 / 75d, s.BusyLately(Now)!.Value, precision: 6);       // 5 s of 1, 20 s of 6, 50 s of 1
    }

    [Fact]
    public void ASlowedMachine_PromisesNoStartPastTheBookings()
    {
        var suite = Suite(5);
        suite.CurrentCores = 2.9;
        suite.Prediction = new History.Prediction { WallSeconds = 6000 };
        var slowed = Watched((80, 2.9), (0, 2.9));
        slowed.Pressure.State = Gate.Phase.Closed;
        var room = RoomWith(slowed, 2.9, suite);
        // not in 75 s: once the suite has ended, for then it fits the bookings
        Assert.True(Measured.ExpectedStart(room, Waits("w", 1, 3), [], [suite], Six, Now) > Now.AddMinutes(10));
        Assert.Null(Measured.ExpectedStart(room, Waits("w", 1, 3), [], [CiHoldForGood(5)], Six, Now, out var unknown));
        Assert.Contains("slowed", unknown);
    }

    static RunRecord CiHoldForGood(double cores)
    {
        var hold = CiHold(cores);
        (hold.Service, hold.CurrentCores, hold.PeakCores) = (true, 1, cores);
        return hold;
    }

    // the peak a minute ago is forgotten long before the suite ends, and the head then starts: a later run that never ends must not take its room
    [Fact]
    public void APeak_DoesNotLetALaterRunDelayTheHead()
    {
        var suite = Suite(5);
        suite.CurrentCores = 2.9;
        suite.PeakCores = 5;
        suite.Prediction = new History.Prediction { WallSeconds = 6000 };
        var room = RoomWith(Watched((80, 2.9), (60, 6), (0, 2.9)), 2.9, suite);
        Assert.True(room.FreeCores >= 3 && room.LastingCores < 1, room.Describe());
        var head = Waits("head", 20, 3);
        DateTime? StartOf(RunRecord h, RunRecord? beside) => Measured.StartEta(room, h, beside, [suite], Six, Now);
        Assert.Equal(Now + PressureState.Recent, StartOf(head, null));
        Assert.Equal(Now + PressureState.Recent, Measured.ExpectedStart(room, head, [], [suite], Six, Now));
        Assert.False(Admission.KeepsTheHeadsStart(Waits("later", 1, 1), head, [suite], null, Six, Now, StartOf));
        Assert.True(Admission.KeepsTheHeadsStart(Waits("later", 1, 0.1), head, [suite], null, Six, Now, StartOf));
    }

    [UnixFact("identifies runners through /proc and ps")]
    public void APass_HoldsAStarvingRunPastTheCores_WhileTheGateOnlyRecordsSlowed()
    {
        _home.WriteFile("tman.kdl", "queue \"q\" { cores 8; mem \"8g\" }\nscheduler { measured \"off\"; pressure \"observe\"; floor \"observe\" }\n");
        var me = ProcUtil.OwnStart();
        RunRecord Rec(string id, double cores, bool hold) => new()
        {
            Id = id, Command = "/bin/sh", Args = [], State = hold ? RunState.Running : RunState.Queued, Group = "g@" + id, Queue = "q", Cwd = "/tmp",
            AdmittedCores = cores, AdmittedMemMb = 1000, Arbitrated = true, Hold = hold, HeldRunning = hold, Detached = hold,
            QueuedUtc = Now.AddMinutes(-6), StartedUtc = Now.AddMinutes(-6), HeartbeatUtc = Now, AdmittedUtc = hold ? Now.AddHours(-2) : null,
            RunnerPid = Environment.ProcessId, RunnerStartUtc = me.Utc, RunnerStartTicks = me.Ticks,
            OwnerPid = hold ? Environment.ProcessId : null, OwnerStartTicks = hold ? me.Ticks : null,
        };
        var before = Admission.MeasureHost;
        try
        {
            Admission.MeasureHost = () => new Host.Usage(1, 2000);
            Store.Save(Rec("hold00000001", 4, hold: true));
            Store.Save(Rec("waiter000001", 5, hold: false));                   // 9 of 8, within a quarter
            var state = new PressureState { AtUtc = DateTime.UtcNow };
            state.Pressure.State = Gate.Phase.Closed;
            PressureState.Write(state);
            Arbiter.Pass("q", null, TimeSpan.FromSeconds(2));
            Assert.Null(Store.Load("waiter000001")!.AdmittedUtc);
            Assert.Contains("slowed", Store.Load("waiter000001")!.Waiting?.Gate);

            PressureState.Write(new PressureState { AtUtc = DateTime.UtcNow });
            Arbiter.Pass("q", null, TimeSpan.FromSeconds(2));
            Assert.NotNull(Store.Load("waiter000001")!.AdmittedUtc);
        }
        finally { Admission.MeasureHost = before; }
    }

    [Fact]
    public void ARunThatStarts_TakesFromBothFigures()
    {
        var room = RoomWith(Watched((80, 1), (60, 2), (0, 1)), busyNow: 1);
        var (free, lasting) = (room.FreeCores, room.LastingCores);
        room.Take(new Admission.AdmissionCost(1, 512));
        Assert.Equal((free - 1, lasting - 1), (room.FreeCores, room.LastingCores));
    }

    /// <summary>The promise made to the head must not be earlier than the pass that has to keep it.</summary>
    [Fact]
    public void AProjectionPastTheBookings_StartsFromTheCoresThatLast()
    {
        var suite = Suite(5);
        var head = Waits("head", 6, 2);
        Assert.Equal(Now, Measured.StartEta(RoomWith(Watched((80, 3.9), (0, 3.9)), 3.9, suite), head, null, [suite], Six, Now));
        // after a peak, not before the suite ends
        Assert.True(Measured.StartEta(RoomWith(Watched((80, 3.9), (60, 6), (0, 3.9)), 3.9, suite), head, null, [suite], Six, Now) > Now.AddMinutes(1));
    }

    // build1, 2026-12-23 19:21:02Z: a 5-core run started by the 5-minute rule beside 2.6 cores of holds, 7.6 of 6
    [Fact]
    public void AStarvingRun_StartsAtMostAQuarterPastTheCores_UntilItHasWaitedPastBackfillUntil()
    {
        Assert.True(Starts(Waits("w", 6, 5), Six, [CiHold(2.5)]));             // 7.5 of 6 is a quarter past
        Assert.False(Starts(Waits("w", 6, 5), Six, [CiHold(2.6)]));
        Assert.True(Starts(Waits("w", 16, 5), Six, [CiHold(2.6)]));            // the longest wait: then as before
        Assert.Contains("quarter", Admission.StarvesPastTheCores(Waits("w", 6, 5), [Admission.CostOf(CiHold(2.6))], Six, Now));
    }

    [Fact]
    public void AStarvingRun_DoesNotStartPastTheCoresOfASlowedMachine_UntilItHasWaitedPastBackfillUntil()
    {
        Assert.False(Starts(Waits("w", 6, 5), SixSlowed, [CiHold(2)]));
        Assert.True(Starts(Waits("w", 6, 4), SixSlowed, [CiHold(2)]));         // within the cores: slowed or not
        Assert.True(Starts(Waits("w", 16, 5), SixSlowed, [CiHold(2)]));
        Assert.Contains("slowed", Admission.StarvesPastTheCores(Waits("w", 6, 5), [Admission.CostOf(CiHold(2))], SixSlowed, Now));
    }

    [Fact]
    public void ARunThatAloneBooksMoreThanAQuarterPast_IsMeasuredAgainstItsOwnBooking()
    {
        Assert.False(Starts(Waits("w", 6, 8), Six, [CiHold(0.5)]));
        Assert.True(Starts(Waits("w", 16, 8), Six, [CiHold(0.5)]));
    }

    /// <summary>Before A9 a hold beside a starving run did not delay it: it started past the budget whatever was booked. Now it can.</summary>
    [Fact]
    public void ALaterHold_DoesNotTakeTheQuarterAStarvingRunWaitsFor()
    {
        var starving = Waits("w", 6, 5);
        Assert.True(Starts(Waits("later", 1, 0.5, hold: true), SixSlowed, [CiHold(2)], [starving]));   // 7.5 of 6 with both: leaves it
        Assert.False(Starts(Waits("later", 1, 1, hold: true), SixSlowed, [CiHold(2)], [starving]));
        Assert.True(Starts(Waits("later", 1, 1, hold: true), SixSlowed, [CiHold(2)], [Waits("w", 16, 5)]));   // it starts whatever is booked
    }
}
