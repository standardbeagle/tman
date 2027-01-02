using Tman;
using Xunit;

namespace Tman.Tests;

/// <summary>
/// Measured admission judges a waiter by the room the machine really has: memory in use, plus what admitted work may still add,
/// plus a margin (Measured). On build3 (2026-12-19) 25 GB was booked, 9 GB was in use, and ten runs waited on an idle machine.
/// </summary>
[Collection("cwd")]
public sealed class MeasuredTests : IDisposable
{
    readonly TempDir _home = new();
    readonly string? _prevHome = Environment.GetEnvironmentVariable("TMAN_HOME");
    // now, not a fixed date: admission reads the real clock, and a waiter "queued" hours ago is starving
    static readonly DateTime T0 = DateTime.UtcNow;
    static readonly NamedQueue Box = new("q", Cores: 31, MemMb: 26 * 1024, TimeSpan.FromHours(1), 1, 1024);

    public MeasuredTests() => Environment.SetEnvironmentVariable("TMAN_HOME", _home.Path);

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("TMAN_HOME", _prevHome);
        _home.Dispose();
    }

    static RunRecord Admitted(string id, double cores, long mem, TimeSpan age, long? need = null, double? curCores = null,
        History.Prediction? p = null, bool hold = false) => new()
    {
        Id = id, Command = "sh", Args = [], State = RunState.Running, Queue = "q", Hold = hold, HeldRunning = hold, Detached = hold,
        QueuedUtc = T0 - age, AdmittedUtc = T0 - age, AdmittedCores = cores, AdmittedMemMb = mem,
        MemNeedNowMb = need, CurrentMemMb = need, CurrentCores = curCores, Prediction = p,
    };

    static RunRecord Waiter(string id, double cores, long mem, int queuedSecondsAgo = 60, History.Prediction? p = null) => new()
    {
        Id = id, Command = "sh", Args = [], State = RunState.Queued, Queue = "q", QueuedUtc = T0.AddSeconds(-queuedSecondsAgo),
        AdmittedCores = cores, AdmittedMemMb = mem, Prediction = p, Arbitrated = true,
    };

    static PressureState Calm() => new() { AtUtc = T0, Busy = [new(T0.AddSeconds(-80), 0), new(T0, 0)] };

    // ---- one reserve for the growth of all, where a run can be held still

    static readonly History.Prediction Peaks4G = new() { MemMb = 4000, MedianWallSeconds = 1200, WallSeconds = 1500 };
    static RunRecord Settled(string id, long need) => Admitted(id, 1, 5000, TimeSpan.FromMinutes(3), need: need, curCores: 1, p: Peaks4G);
    static PressureState Pausing(double share = 0.05) { var s = Calm(); s.GrowthReserve = share; return s; }
    [Fact]
    public void ACoreTarget_GivesARoomMoreCoresOverTheMachines_AndFewerUnderThem()
    {
        double Free(double? over)
        {
            var p = Calm();
            p.CoreTarget = over is { } o ? CoreTarget.At(Host.MachineCpus + o, T0) : null;
            return Room(p).FreeCores;
        }
        var plain = Free(null);
        Assert.InRange(plain, 1, Box.Cores);
        Assert.Equal(plain, Free(0));
        Assert.Equal(plain + 4, Free(4));
        Assert.Equal(plain - 3, Free(-3));
        // only recorded, it changes nothing
        var seen = Calm();
        seen.CoreTargetSeen = CoreTarget.At(Host.MachineCpus + 4, T0);
        Assert.Equal(plain, Room(seen).FreeCores);
    }

    static readonly HashSet<string> Mine = ["mine"];
    static RunRecord Labelled(string id, double cores, params (string Key, string Value)[] labels)
    {
        var r = Waiter(id, cores, 100);
        r.Labels = new(labels.ToDictionary(l => l.Key, l => l.Value));
        return r;
    }
    static RunRecord AgentsRun(string id, double cores, string repo = "mine") => Labelled(id, cores, ("by", "agent"), ("repo", repo), ("kind", "e2e"));

    [Fact]
    public void WhatATargetAddsToTheCores_IsOnlyForWorkThatCanGiveWay()
    {
        var p = Calm();
        p.CoreTarget = CoreTarget.At(Host.MachineCpus + 4, T0);
        var (room, plain) = (Room(p), Room(Calm()));
        Assert.Equal((plain.FreeCores + 4, plain.LastingCores + 4), (room.FreeCores, room.LastingCores));
        Assert.Same(room, room.For(AgentsRun("a", 1), Mine));
        var (service, slot) = (AgentsRun("s", 1), AgentsRun("k", 1));
        (service.Service, slot.AdmittedSlots) = (true, 1);
        foreach (var r in new[] { AgentsRun("o", 1, "other"), Labelled("u", 1, ("repo", "mine"), ("kind", "test")), Labelled("c", 1, ("by", "ci"), ("repo", "mine")), service, slot })
        {
            var own = room.For(r, Mine);
            Assert.Equal((plain.FreeCores, plain.LastingCores, plain.FreeMemMb), (own.FreeCores, own.LastingCores, own.FreeMemMb));
        }
        // a machine that lists no repository has nobody it could make give way
        Assert.Equal(plain.FreeCores, room.For(AgentsRun("a", 1), new HashSet<string>()).FreeCores);
        // a target under the cores is for everybody, and so is none
        p.CoreTarget = CoreTarget.At(Host.MachineCpus - 3, T0);
        Assert.Equal(plain.FreeCores - 3, Room(p).For(AgentsRun("o", 1, "other"), Mine).FreeCores);
    }

    [Fact]
    public void ARunThatCannotGiveWay_IsExpectedOnlyOnTheMachinesOwnCores()
    {
        File.WriteAllText(Path.Combine(_home.Path, "tman.kdl"), "scheduler { take-back-repos \"mine\" }\n");
        var p = Calm();
        p.CoreTarget = CoreTarget.At(Host.MachineCpus + 4, T0);
        var room = Room(p);
        var asks = Room(Calm()).FreeCores / Measured.EnoughCores + 1;   // past the cores that are enough, and not past the target
        DateTime? Eta(RunRecord r) => Measured.StartEta(room, r, null, [], Box with { Cores = 100 }, T0);
        DateTime? Expected(RunRecord r) => Measured.ExpectedStart(room, r, [], [], Box with { Cores = 100 }, T0);
        Assert.Equal((T0, T0), (Eta(AgentsRun("a", asks)), Expected(AgentsRun("a", asks))));
        Assert.Equal((null, null), (Eta(AgentsRun("o", asks, "other")), Expected(AgentsRun("o", asks, "other"))));
    }

    static Measured.Room Room(PressureState p, params RunRecord[] admitted) => Measured.RoomOf(Box, admitted, p, new Host.Usage(4, 6000), 0.05, T0);

    [Fact]
    public void WhereARunCanBeHeld_TheGrowthOfAllIsOneReserve()
    {
        RunRecord[] four = [Settled("a", 1000), Settled("b", 1000), Settled("c", 1000), Settled("d", 1000)];
        var (whole, shared) = (Room(Calm(), four), Room(Pausing(), four));
        Assert.Equal((12_000, false), (whole.ToComeMb, whole.GrowthIsShared));
        Assert.Equal(((long)(0.05 * Box.MemMb), (long)(0.10 * Box.MemMb)), (shared.ToComeMb, shared.MarginMb));
        Assert.Equal(Box.MemMb - 6000 - shared.ToComeMb - shared.MarginMb, shared.FreeMemMb);
        Assert.Contains("for all together", shared.Describe());
    }

    static RunRecord Fresh(string id, long mem) => Admitted(id, 1, mem, TimeSpan.FromSeconds(10), need: 100);

    [Fact]
    public void RunsThatHaveJustStarted_CountInPart_WhereTheGrowthIsShared()
    {
        RunRecord[] runs = [Fresh("a", 3100), Fresh("b", 3100), Fresh("c", 2100), Settled("d", 1000)];
        Assert.Equal(6000, Room(Pausing(), runs).ToComeMb);          // 0.75 of 3000 + 3000 + 2000
        Assert.Equal(8000 + 3000, Room(Calm(), runs).ToComeMb);      // each whole, where nothing can be held
    }

    [Fact]
    public void TheLargestThatHasJustStarted_CountsWhole_WhereTheGrowthIsShared()
    {
        Assert.Equal(8000, Room(Pausing(), Fresh("a", 8100), Settled("d", 1000)).ToComeMb);
        Assert.Equal(8000, Room(Pausing(), Fresh("a", 8100), Fresh("b", 600), Settled("d", 1000)).ToComeMb);
    }

    [Fact]
    public void AHoldThatHasJustStarted_CountsWhole_WhereTheGrowthIsShared()
    {
        var hold = Admitted("h", 1, 2000, TimeSpan.FromSeconds(10), hold: true);
        Assert.Equal(4500 + 2000, Room(Pausing(), Fresh("a", 3100), Fresh("b", 3100), hold, Settled("d", 1000)).ToComeMb);
    }

    [Fact]
    public void ARunThatGaveItsRoomInItsFirstMinute_CountsWhole_WhereTheGrowthIsShared()
    {
        var r = Fresh("a", 3100);
        r.RoomHeldMb = 3000;
        Assert.Equal(3000 + 3000, Room(Pausing(), r, Fresh("b", 3100), Settled("d", 1000)).ToComeMb);
    }

    [Fact]
    public void AsManyAsStartInOneMinute_CouldTakeAThirdMoreThanIsKept_AndNoMore()
    {
        var runs = new List<RunRecord>();
        while (Room(Pausing(), [.. runs]).FreeMemMb >= 1000 && runs.Count < 100) runs.Add(Fresh("r" + runs.Count, 1100));
        Assert.Equal(23, runs.Count);   // 1000 MB each into 17,962 MB
        Assert.InRange(1000 * runs.Count, 0, (Box.MemMb - 6000 - 0.10 * Box.MemMb) / Measured.StartingShare);
    }

    [Fact]
    public void TheRoomARunGaveBack_StaysItsOwn_WhereTheGrowthIsShared()
    {
        var r = Settled("a", 200);
        r.RoomHeldMb = 3000;
        Assert.Equal(2800 + (long)(0.05 * Box.MemMb), Room(Pausing(), r, Settled("b", 1000), Settled("c", 1000), Settled("d", 1000)).ToComeMb);
    }

    [Fact]
    public void TheReserveNeverLeavesLessRoomThanTheWholeGrowth()
    {
        var past = Admitted("a", 1, 5000, TimeSpan.FromHours(1), need: 4000, curCores: 1, p: Peaks4G);
        var (whole, shared) = (Room(Calm(), past), Room(Pausing(), past));
        Assert.Equal((whole.FreeMemMb, whole.ToComeMb, whole.MarginMb, false), (shared.FreeMemMb, shared.ToComeMb, shared.MarginMb, shared.GrowthIsShared));
    }

    /// <summary>A holds 10 GB and ends in 10 minutes; B holds 1 GB, will take 8 and runs for hours. The head fits once A has ended, if nobody takes its room.</summary>
    static (RunRecord[] Admitted, RunRecord Head, RunRecord Passer) AHeadBehindOneThatEnds()
    {
        RunRecord Of(string id, long need, long peak, double wall) =>
            Admitted(id, 1, peak, TimeSpan.FromMinutes(2), need: need, curCores: 1, p: new() { MemMb = peak, MedianWallSeconds = wall, WallSeconds = wall });
        RunRecord Waits(string id, long mem) => Waiter(id, 1, mem, p: new() { MemMb = mem, MedianWallSeconds = 9000, WallSeconds = 9000 });
        return ([Of("a", 10_000, 10_000, 720), Of("b", 1000, 8000, 10_800)], Waits("head", 14_000), Waits("x", 5000));
    }

    [Fact]
    public void AForecastKeepsTheWholeGrowth_SoOneLetPastDoesNotDelayTheHeadUnseen()
    {
        var (admitted, head, passer) = AHeadBehindOneThatEnds();
        Measured.Room Now(PressureState p) => Measured.RoomOf(Box, admitted, p, new Host.Usage(4, 11_500), 0.05, T0);
        var (whole, shared) = (Now(Calm()), Now(Pausing()));
        Assert.True(shared.FreeMemMb > whole.FreeMemMb + 1000, "the case needs a reserve that leaves more room");
        DateTime? Eta(Measured.Room room, RunRecord? beside) => Measured.StartEta(room, head, beside, admitted, Box, T0);
        Assert.Equal(T0.AddMinutes(10), Eta(whole, null));
        Assert.Equal((Eta(whole, null), Eta(whole, passer)), (Eta(shared, null), Eta(shared, passer)));
        Assert.NotEqual(Eta(shared, null), Eta(shared, passer));
        DateTime? Expected(Measured.Room room, params RunRecord[] ahead) => Measured.ExpectedStart(room, head, ahead, admitted, Box, T0);
        Assert.Equal((Expected(whole), Expected(whole, passer)), (Expected(shared), Expected(shared, passer)));
        Assert.NotEqual(Expected(shared), Expected(shared, passer));
    }

    [Fact]
    public void WhatFitsNow_IsExpectedNow_AlsoWhereOnlyTheSharedReserveLeavesTheRoom()
    {
        RunRecord[] four = [Settled("a", 1000), Settled("b", 1000), Settled("c", 1000), Settled("d", 1000)];
        var w = Waiter("w", 1, 12_000);
        Assert.NotEqual(T0, Measured.ExpectedStart(Room(Calm(), four), w, [], four, Box, T0));
        Assert.Equal(T0, Measured.ExpectedStart(Room(Pausing(), four), w, [], four, Box, T0));
    }

    [Theory]
    [InlineData("pause", "on", "on", "observe", true, true)]
    [InlineData("stop", "on", "on", "observe", true, false)]
    [InlineData("pause", "observe", "on", "observe", true, false)]
    [InlineData("pause", "on", "observe", "observe", true, false)]
    [InlineData("pause", "on", "on", "off", true, false)]        // nobody sees which run grows
    [InlineData("pause", "on", "on", "observe", false, false)]   // no repository whose runs may be held
    [InlineData("pause", "on", "on", "observe", true, false, "observe")]   // starts are not judged by the memory there is
    public void OnlyAWatcherThatHoldsRuns_SaysOneReserveIsEnough(string takeBack, string pressure, string floor, string samples, bool repos, bool says, string measured = "on")
    {
        File.WriteAllText(Path.Combine(_home.Path, Measured.TuningName), $"{{\"measured\": \"{measured}\"}}");
        if (!OperatingSystem.IsLinux()) return;
        _home.WriteFile("tman.kdl", $"scheduler {{\n    pressure \"{pressure}\"\n    floor \"{floor}\"\n    take-back \"{takeBack}\"\n    samples \"{samples}\"\n{(repos ? "    take-back-repos \"mine\"\n" : "")}    growth-reserve 0.07\n}}\n");
        var s = new PressureState { GrowthReserve = 0.3 };   // what the last watcher said does not stay
        Watcher.Decide(s, new PressureJudge(8, new Usual(), new Usual()), null, 100, 1000, 0, new Lasting(Gate.Step), 0, Config.MachineSwitches(), T0);
        Assert.Equal(says ? 0.07 : null, s.GrowthReserve);
        // and what is written is read
        PressureState.Write(s);
        Assert.Equal(s.GrowthReserve, PressureState.Read()!.GrowthReserve);
    }

    [Theory]
    [InlineData("off", null)]
    [InlineData("0.05", 0.05)]
    [InlineData("0", -1.0)]
    [InlineData("0.9", -1.0)]
    [InlineData("some", -1.0)]
    public void TheReserve_IsAShareOfTheBudget_OrOff(string value, double? expected)
    {
        _home.WriteFile("tman.kdl", $"scheduler {{\n    growth-reserve \"{value}\"\n}}\n");
        if (expected == -1.0) Assert.Contains("growth-reserve", Assert.Throws<FormatException>(Config.MachineSwitches).Message);
        else Assert.Equal(expected, Config.MachineSwitches().GrowthReserve);
    }

    [Fact]
    public void AFreshRun_MayStillTakeAllTheMemoryItBooked_AndHalfTheCores()
    {
        var r = Admitted("a", 4, 6000, TimeSpan.FromSeconds(10), need: 500);
        Assert.Equal(5500, Measured.ToComeMb(r, T0));
        Assert.Equal(2, Measured.ToComeCores(r, T0));
    }

    [Fact]
    public void AStartingRunsCores_AreCountedOnce_WhatItUsesAndTheRestOfHalfItsBooking()
    {
        // a runner, 2026-12-25: a build booked 6 of 6 cores and using 5 read as -4.86 cores free
        var build = Admitted("a", 6, 5632, TimeSpan.FromSeconds(50), curCores: 5);
        var queue = new NamedQueue("q", Cores: 6, MemMb: 16 * 1024, TimeSpan.FromHours(1), 1, 1024);
        var room = Measured.RoomOf(queue, [build], Calm(), new Host.Usage(5, 2000), 0.1, T0);
        Assert.Equal((0d, 0d, 1d), (room.ToComeCores, room.StartingCores, room.FreeCores));
        // one that uses less than half of what it booked may still come to the half
        var slow = Admitted("d", 6, 5632, TimeSpan.FromSeconds(50), curCores: 2);
        room = Measured.RoomOf(queue, [slow], Calm(), new Host.Usage(2, 2000), 0.1, T0);
        Assert.Equal((1d, 1d, 3d), (room.ToComeCores, room.StartingCores, room.FreeCores));
        Assert.Contains("1 cores (1 for runs in their first minute)", room.Describe());
        // the host's sample is older than the run's: what it does not show yet is not free
        room = Measured.RoomOf(queue, [build], Calm(), new Host.Usage(2, 2000), 0.1, T0);
        Assert.Equal((3d, 3d, 1d), (room.ToComeCores, room.StartingCores, room.FreeCores));
        // more than it booked is in the busy cores, and takes nothing off another run's booking
        var wide = Admitted("b", 2, 1000, TimeSpan.FromSeconds(50), curCores: 5);
        Assert.Equal(0, Measured.ToComeCores(wide, T0));
        // past its first minute the host's busy cores say it all
        var old = Admitted("c", 6, 5632, TimeSpan.FromSeconds(61), curCores: 1);
        Assert.Equal((0d, 0d), (Measured.ToComeCores(old, T0), Measured.RoomOf(queue, [old], Calm(), new Host.Usage(1, 2000), 0.1, T0).StartingCores));
    }

    [Fact]
    public void WhatTheHostDoesNotShowYetOfAStartingRun_IsNotFree_BesideASettledRunEither()
    {
        // four of the nine cores in use are the settled run's; the host's sample is from before the build used its five
        var settled = Admitted("s", 4, 1000, TimeSpan.FromMinutes(10), curCores: 4);
        var build = Admitted("b", 6, 1000, TimeSpan.FromSeconds(50), curCores: 5);
        var hold = Admitted("h", 0, 0, TimeSpan.FromSeconds(50), curCores: 3);
        hold.Hold = true;   // never sampled for its cores: whatever stands there counts as nobody's
        var queue = new NamedQueue("q", Cores: 12, MemMb: 16 * 1024, TimeSpan.FromHours(1), 1, 1024);
        Measured.Room RoomAt(double busy) => Measured.RoomOf(queue, [settled, build, hold], Calm(), new Host.Usage(busy, 2000), 0.1, T0);
        Assert.Equal((5d, 5d, 3d), (RoomAt(4).ToComeCores, RoomAt(4).StartingCores, RoomAt(4).FreeCores));
        Assert.Equal((0d, 3d), (RoomAt(9).ToComeCores, RoomAt(9).FreeCores));
        // the last 75 s had the build's five in them, so nothing is hidden there: 12 - 9 busy
        var lately = new PressureState { AtUtc = T0, Busy = [new(T0.AddSeconds(-80), 9), new(T0, 9)] };
        Assert.Equal(3, Measured.RoomOf(queue, [settled, build, hold], lately, new Host.Usage(4, 2000), 0.1, T0).LastingCores);
        // nor does a starting run that uses more than it booked hide another's: 12 - 5 busy - 3 not shown
        var (wide, late) = (Admitted("w", 2, 1000, TimeSpan.FromSeconds(40), curCores: 5), Admitted("l", 4, 1000, TimeSpan.FromSeconds(15), curCores: 3));
        Assert.Equal(4, Measured.RoomOf(queue, [wide, late], Calm(), new Host.Usage(5, 2000), 0.1, T0).FreeCores);
        // a settled run that uses more than the host shows is not charged for it: only what is starting is
        Assert.Equal(5, RoomAt(0).ToComeCores);
    }

    [Fact]
    public void AServiceStartedAgain_IsChargedItsCoresLikeANewRun()
    {
        var service = Admitted("s", 4, 1000, TimeSpan.FromHours(1), curCores: 0.5);
        service.Service = true;
        Assert.Equal(0, Measured.ToComeCores(service, T0));
        (service.StartedUtc, service.Supervised) = (T0.AddSeconds(-20), new Supervised { Restart = ServiceKeeper.Always, Restarts = 1 });
        Assert.Equal(1.5, Measured.ToComeCores(service, T0));
    }

    [Fact]
    public void AFreshRunWithAPrediction_MayTakeItsPredictedPeak_NotAFloorBookedOverIt()
    {
        var r = Admitted("a", 4, 6144, TimeSpan.FromSeconds(10), need: 150, p: new History.Prediction { MemMb = 1280 });
        Assert.Equal(1130, Measured.ToComeMb(r, T0));
        // and the memory floor reads it the same way
        Assert.Equal(1000 + 1130, Watcher.Expected(1000, [r], T0));
    }

    [Fact]
    public void AWarmRunWithNoPrediction_MayStillTakeItsBooking_ButOneWithAPrediction_OnlyThePredictedPeak()
    {
        // before young-charge-after (E5a): it has not shown its working set yet
        var bare = Admitted("a", 4, 6000, TimeSpan.FromMinutes(4), need: 1000, curCores: 1);
        Assert.Equal(5000, Measured.ToComeMb(bare, T0));
        var predicted = Admitted("b", 4, 6000, TimeSpan.FromMinutes(5), need: 1000, curCores: 1,
            p: new History.Prediction { MemMb = 2500, WallSeconds = 900, MedianWallSeconds = 600 });
        Assert.Equal(1500, Measured.ToComeMb(predicted, T0));
        Assert.Equal(0, Measured.ToComeCores(predicted, T0));
    }

    [Theory]
    [InlineData(0, 500, 6000, 2500)]      // no further than its booking
    [InlineData(4500, 500, 6000, 4000)]   // or than its predicted peak, where that is higher
    [InlineData(0, 2800, 6000, 6000)]     // near it, its whole growth
    public void AWarmRunsGrowth_IsChargedNoFurtherThanItIsExpectedToReach_UntilItIsNearThat(long predicted, long need, double growth, long toCome)
    {
        var r = Admitted("a", 4, 3000, TimeSpan.FromMinutes(4), need: need, curCores: 1, p: predicted > 0 ? new History.Prediction { MemMb = predicted } : null);
        r.MemGrowthNowMbPerMin = growth;
        Assert.Equal(toCome, Measured.ToComeMb(r, T0));
    }

    [Fact]
    public void ARunPastItsPeak_ByItsCurve_IsChargedOnlyWhatIsLeft()
    {
        // a build that peaks in its first half: by 70% of its life only 800MB is still to come at most
        var p = new History.Prediction { MemMb = 4000, MedianWallSeconds = 100, RestPeakMb = [4000, 4000, 4000, 3500, 3000, 1200, 900, 800, 800, 800] };
        var r = Admitted("a", 4, 4096, TimeSpan.FromSeconds(70), need: 600, curCores: 2, p: p);
        Assert.Equal(200, Measured.ToComeMb(r, T0));
        // and well past 1.5 x its median, only its own growth
        var late = Admitted("b", 4, 4096, TimeSpan.FromSeconds(200), need: 600, curCores: 2, p: p);
        Assert.Equal(0, Measured.ToComeMb(late, T0));
    }

    [Fact]
    public void ARunGrowingNow_IsChargedAMinuteOfItsGrowth()
    {
        var r = Admitted("a", 2, 2000, TimeSpan.FromMinutes(5), need: 1000, curCores: 1,
            p: new History.Prediction { MemMb = 1100, MedianWallSeconds = 600 });
        r.MemGrowthNowMbPerMin = 300;
        Assert.Equal(300, Measured.ToComeMb(r, T0));
    }

    [Fact]
    public void AnOldHoldOfRunningWork_IsInUseAlready_AndMayGrowByAQuarter()
    {
        var fresh = Admitted("h1", 2, 5120, TimeSpan.FromMinutes(1), hold: true);
        Assert.Equal(5120, Measured.ToComeMb(fresh, T0));
        var old = Admitted("h2", 2, 5120, TimeSpan.FromHours(2), hold: true);
        Assert.Equal(1280, Measured.ToComeMb(old, T0));
    }

    [Fact]
    public void AContainersHold_IsSettledWhenItIsMade()
    {
        // booked from days of what that container used, and booked anew at each restart: ten minutes of "still to come" each time
        var c = Admitted("h1", 2, 2640, TimeSpan.FromSeconds(5), hold: true);
        c.Labels = new SortedDictionary<string, string> { ["kind"] = "container" };
        Assert.Equal(660, Measured.ToComeMb(c, T0));
        Assert.Equal(0, Measured.ToComeCores(c, T0));
    }

    [Fact]
    public void AHold_MayStillTakeHalfTheCoresItBooked_InItsFirstMinuteOnly()
    {
        Assert.Equal(1, Measured.ToComeCores(Admitted("h1", 2, 5120, TimeSpan.FromSeconds(59), hold: true), T0));
        Assert.Equal(0, Measured.ToComeCores(Admitted("h2", 2, 5120, TimeSpan.FromHours(2), hold: true), T0));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]   // booked before its work began: the one whose job runs in a container it never sees
    public void AHoldPastItsFirstMinute_KeepsNoUnusedCores_ButAllOfItsMemory(bool running)
    {
        var h = Admitted("h1", 4, 5120, TimeSpan.FromMinutes(1), hold: true);
        h.HeldRunning = running;
        Assert.Equal(0, Measured.ToComeCores(h, T0));
        Assert.Equal(5120, Measured.ToComeMb(h, T0));
        var young = Admitted("h2", 4, 5120, TimeSpan.FromSeconds(59), hold: true);
        (young.HeldRunning, young.PeakCores) = (running, 2);
        Assert.Equal(1, Measured.ToComeCores(young, T0));
    }

    [Fact]
    public void HoldsWhoseWorkIsNotSeenInThem_DoNotKeepAnIdleMachineFromTheNextRun()
    {
        // build3, 2026-12-31: five holds of 4 cores with their jobs in containers, 8 of 32 cores busy, and a run of 4 waited for cores
        var queue = new NamedQueue("q", Cores: 32, MemMb: 64_000, TimeSpan.FromHours(1), 1, 1024);
        var holds = Enumerable.Range(1, 5).Select(i => Admitted($"h{i}", 4, 1024, TimeSpan.FromMinutes(5), hold: true)).ToList();
        var room = Measured.RoomOf(queue, holds, Calm(), new Host.Usage(8, 8_000), 0.1, T0);
        Assert.Equal((0d, 24d), (room.ToComeCores, room.FreeCores));
    }

    [Fact]
    public void WorkBookedHereThatRunsOnThePeer_IsChargedItsWholeBooking()
    {
        var peer = Admitted("p", 6, 8000, TimeSpan.FromHours(1), need: 10);
        peer.Labels = new SortedDictionary<string, string> { ["on"] = "peer" };
        var room = Measured.RoomOf(Box, [peer], Calm(), new Host.Usage(1, 1000), 0.1, T0);
        Assert.Equal(8000, room.ToComeMb);
        Assert.Equal(6, room.ToComeCores);
    }

    [Fact]
    public void TheRoom_IsTheBudgetLessUseLessWhatIsToComeLessTheMargin()
    {
        var admitted = new List<RunRecord> { Admitted("a", 4, 6000, TimeSpan.FromSeconds(5)) };
        var room = Measured.RoomOf(Box, admitted, Calm(), new Host.Usage(3, 9000), 0.1, T0);
        Assert.Null(room.Closed);
        Assert.Equal(26 * 1024 - 9000 - 6000 - (long)(0.1 * 26 * 1024), room.FreeMemMb);
        Assert.Equal(31 - 3 - 2, room.FreeCores);
        Assert.True(room.Fits(new Admission.AdmissionCost(4, 4096)));
        room.Take(new Admission.AdmissionCost(22, 4096));
        Assert.False(room.Fits(new Admission.AdmissionCost(5, 1024)), "the pass takes from the room as it admits");
    }

    [Theory]
    [InlineData("nohost")]
    [InlineData("nowatcher")]
    [InlineData("memory")]
    [InlineData("cpu")]
    [InlineData("floor")]
    public void TheRoom_IsClosed_WithoutEvidenceOrInTrouble(string why)
    {
        var p = Calm();
        if (why == "memory") p.Memory = true;
        if (why == "cpu") p.Cpu = true;
        if (why == "floor") p.Floor.State = Gate.Phase.Closed;
        var room = Measured.RoomOf(Box, [], why == "nowatcher" ? null : p, why == "nohost" ? null : new Host.Usage(1, 1000), 0.1, T0);
        Assert.NotNull(room.Closed);
        Assert.False(room.Fits(new Admission.AdmissionCost(0.1, 1)));
    }

    [Fact]
    public void AWaiterTheBookingsRefuse_IsAdmittedByTheRoom_AndTheNextIsJudgedBesideIt()
    {
        // build3 on paper: 25GB of 26 booked, mostly old holds; in use 9GB
        var holds = Enumerable.Range(0, 5).Select(i => Admitted($"h{i}", 0.5, 5000, TimeSpan.FromHours(3), hold: true)).ToList();
        var first = Waiter("w1", 4, 4096, 120);
        var second = Waiter("w2", 4, 6000, 60);
        var all = holds.Concat([first, second]).ToList();
        var room = Measured.RoomOf(Box, holds, Calm(), new Host.Usage(3, 9000), 0.1, T0);
        var cost = Admission.CostOf(first);
        Assert.False(Admission.Admits(first, Box, cost, false, all, holds, null), "the bookings leave no room");
        Assert.True(Admission.Admits(first, Box, cost, false, all, holds, null, (_, c, past) => room.Fits(c, past)));
        // as the pass admits the first it takes from the room, and the next is judged beside it
        room.Take(cost);
        Assert.False(Admission.Admits(second, Box, Admission.CostOf(second), false, all, [.. holds, first], null, (_, c, past) => room.Fits(c, past)));
    }

    [Fact]
    public void AWaiterIsJudgedAtItsPrediction_NotAFloorBookedOverIt()
    {
        var w = Waiter("w", 6, 8192, p: new History.Prediction { MemMb = 3072, Cores = 2 });
        var c = Measured.CandidateCost(w, Admission.CostOf(w));
        Assert.Equal(3072, c.MemMb);
        Assert.Equal(2, c.Cores);
        var bare = Waiter("b", 6, 8192);
        Assert.Equal(8192, Measured.CandidateCost(bare, Admission.CostOf(bare)).MemMb);
    }

    [Fact]
    public void TheTunersMargin_WinsOverTheConfig_WithinBounds()
    {
        File.WriteAllText(Path.Combine(_home.Path, "tman.kdl"), "scheduler { measured \"observe\"; measured-margin 0.2 }\n");
        Assert.Equal((Config.Switch.Observe, 0.2), Measured.Settings());
        File.WriteAllText(Path.Combine(_home.Path, Measured.TuningName), "{\"measuredMargin\": 0.15}");
        Assert.Equal(0.15, Measured.Settings().Margin);
        File.WriteAllText(Path.Combine(_home.Path, Measured.TuningName), "{\"measuredMargin\": 0.9}");
        Assert.Equal(0.2, Measured.Settings().Margin);
        Assert.True(Measured.SwitchingHolds());
        File.WriteAllText(Path.Combine(_home.Path, Measured.TuningName), "{\"switching\": \"observe\"}");
        Assert.False(Measured.SwitchingHolds());
        File.WriteAllText(Path.Combine(_home.Path, Measured.TuningName), "{\"switching\": \"sometimes\"}");
        Assert.True(Measured.SwitchingHolds());
        Assert.Equal(Config.Switch.Off, Measured.CoreTargeted());
        File.WriteAllText(Path.Combine(_home.Path, Measured.TuningName), "{\"coreTarget\": \"observe\"}");
        Assert.Equal(Config.Switch.Observe, Measured.CoreTargeted());
        Assert.True(Measured.SwitchingHolds());
        File.WriteAllText(Path.Combine(_home.Path, Measured.TuningName), "{\"coreTarget\": \"on\", \"switching\": \"on\"}");
        Assert.False(Measured.SwitchingHolds());
        File.WriteAllText(Path.Combine(_home.Path, Measured.TuningName), "{\"measured\": \"on\", \"measuredMargin\": 0.12}");
        Assert.Equal((Config.Switch.On, 0.12), Measured.Settings());
        File.WriteAllText(Path.Combine(_home.Path, Measured.TuningName), "{\"measured\": \"bogus\"}");
        Assert.Equal(Config.Switch.Observe, Measured.Settings().Mode);
        File.WriteAllText(Path.Combine(_home.Path, Measured.TuningName), "not json");
        Assert.Equal(0.2, Measured.Settings().Margin);
    }

    // the hub, 2026-12-21: 8 cores, 6 reserved for the user, a default queue of 2. The agents' sessions kept 2.9 cores busy, all inside
    // the reserve, and the room read -1.5 cores free while the queue's own runs used 0.6
    [Fact]
    public void TheUsersLoadInsideTheirReserve_IsNotTheQueues()
    {
        var hub = new NamedQueue("q", Cores: 2, MemMb: 24 * 1024, TimeSpan.FromHours(1), 1, 1024);
        var surface = new Capacity.Surface(new UserReserve(6, 6 * 1024), null, null, 2, 24 * 1024);
        var server = Admitted("a", 1, 1024, TimeSpan.FromHours(35), need: 20, curCores: 0.6);
        var usage = new Host.Usage(3.5, 6 * 1024);
        var reserve = Admission.ReserveLoad([server], surface, usage);
        Assert.Equal(2.9, reserve!.Value.Cores, 2);
        var room = Measured.RoomOf(hub, [server], Calm(), usage, 0.1, T0, reserve);
        Assert.Equal(0.6, room.BusyCores, 2);
        Assert.Equal(1.4, room.FreeCores, 2);
        Assert.True(room.Fits(new Admission.AdmissionCost(1, 1024)));
        // load past the reserve is the queue's to make room for, as the bookings charge it (Capacity.BeyondReserve)
        var heavy = new Host.Usage(9.6, 6 * 1024);
        var past = Measured.RoomOf(hub, [server], Calm(), heavy, 0.1, T0, Admission.ReserveLoad([server], surface, heavy));
        Assert.Equal(6, past.ReserveCores, 2);
        Assert.Equal(3.6, past.BusyCores, 2);
        Assert.False(past.Fits(new Admission.AdmissionCost(0.05, 219)));
        // no reserve configured: as before
        Assert.Equal(3.5, Measured.RoomOf(hub, [server], Calm(), usage, 0.1, T0, Admission.ReserveLoad([server], new Capacity.Surface(null, null, null, null, null), usage)).BusyCores, 2);
    }

    // build3, 2026-12-21: two runs nothing predicted booked 3 GB each, used 200 MB, and held 5 GB of the queue's room for their whole lives
    [Fact]
    public void ARunNothingPredicts_IsCharged_KTimesWhatItHasShown_OnceItHasRunFiveMinutes()
    {
        var young = Admitted("a", 4, 3072, TimeSpan.FromMinutes(4), need: 200);
        young.MemNeedMb = 220;
        Assert.Equal(3072 - 200, Measured.ToComeMb(young, T0));   // before N: its booking, as before
        var shown = Admitted("b", 4, 3072, TimeSpan.FromMinutes(5), need: 200);
        shown.MemNeedMb = 220;
        Assert.Equal(550 - 200, Measured.ToComeMb(shown, T0));     // 2.5 x the most it has needed (220), less its use
    }

    [Fact]
    public void TheShownCharge_IsNeverMoreThanTheBooking_NorLessThanAMinutesGrowth()
    {
        var big = Admitted("a", 4, 3072, TimeSpan.FromMinutes(6), need: 1500);
        big.MemNeedMb = 1500;
        Assert.Equal(3072 - 1500, Measured.ToComeMb(big, T0));     // 2.5 x 1500 is over its booking: the booking is the smaller figure
        var growing = Admitted("b", 4, 3072, TimeSpan.FromMinutes(6), need: 400);
        (growing.MemNeedMb, growing.MemGrowthNowMbPerMin) = (400, 800);
        Assert.Equal(800, Measured.ToComeMb(growing, T0));         // growing 800 MB a minute: more than 2.5 x 400 - 400 = 600
    }

    [Fact]
    public void ARunWithAPrediction_KeepsItsCurve_AndTheSwitchTurnsTheShownChargeOff()
    {
        var predicted = Admitted("a", 4, 6000, TimeSpan.FromMinutes(6), need: 300,
            p: new History.Prediction { MemMb = 2500, WallSeconds = 900, MedianWallSeconds = 600 });
        predicted.MemNeedMb = 300;
        Assert.Equal(2200, Measured.ToComeMb(predicted, T0));
        var bare = Admitted("b", 4, 3072, TimeSpan.FromMinutes(6), need: 200);
        bare.MemNeedMb = 200;
        File.WriteAllText(Path.Combine(_home.Path, "tman.kdl"), "scheduler { young-charge \"off\" }\n");
        Assert.Equal(3072 - 200, Measured.ToComeMb(bare, T0));
        File.WriteAllText(Path.Combine(_home.Path, "tman.kdl"), "scheduler { young-charge \"observe\" }\n");
        Assert.Equal(3072 - 200, Measured.ToComeMb(bare, T0));    // observe logs, charges nothing new
        File.WriteAllText(Path.Combine(_home.Path, "tman.kdl"), "scheduler { young-charge-after 10m; young-charge-k 3 }\n");
        Assert.Equal(3072 - 200, Measured.ToComeMb(bare, T0));    // not yet 10 minutes
        var older = Admitted("c", 4, 3072, TimeSpan.FromMinutes(10), need: 200);
        older.MemNeedMb = 200;
        Assert.Equal(400, Measured.ToComeMb(older, T0));           // 3 x 200, less 200
    }

    // review of #99: with no sampler the most it has needed is unknown, and use now can be far below an earlier peak; a nested run is
    // its parent's work. Both keep the booking, never k x a dip
    [Fact]
    public void ARunWithNoSampler_OrANestedRun_KeepsItsBooking()
    {
        var unsampled = Admitted("a", 4, 3072, TimeSpan.FromMinutes(6), need: null);
        unsampled.CurrentMemMb = 150;                               // it reached 2 GB, and is between phases now
        Assert.Equal(3072 - 150, Measured.ToComeMb(unsampled, T0));
        var nested = Admitted("b", 4, 3072, TimeSpan.FromMinutes(6), need: 200);
        (nested.MemNeedMb, nested.ParentId) = (220, "parent000001");
        Assert.Equal(3072 - 200, Measured.ToComeMb(nested, T0));
    }

    [Theory]
    [InlineData("young-charge-k 0.5")]
    [InlineData("young-charge-k 11")]
    [InlineData("young-charge-after 30s")]
    [InlineData("young-charge \"maybe\"")]
    public void ABadYoungChargeSetting_IsRefused(string line)
    {
        File.WriteAllText(Path.Combine(_home.Path, "tman.kdl"), "scheduler { " + line + " }\n");
        Assert.Throws<FormatException>(() => Config.MachineSwitches());
    }

    [Fact]
    public void ARunTheShownChargeServed_LogsWhetherItOutgrewIt_AtItsEnd()
    {
        var log = Path.Combine(Store.Root, Measured.LogName);
        string[] Lines() => File.Exists(log) ? File.ReadAllLines(log) : [];
        // measured admission off (the default): nothing was charged, so nothing is logged as charged
        var unserved = Admitted("z", 4, 3072, TimeSpan.FromMinutes(20), need: 100);
        (unserved.MemNeedAtChargeMb, unserved.MemNeedMb) = (200, 480);
        Measured.LogYoungCharge(unserved, T0);
        Assert.Empty(Lines());
        File.WriteAllText(Path.Combine(_home.Path, "tman.kdl"), "scheduler { measured \"observe\" }\n");
        var kept = Admitted("a", 4, 3072, TimeSpan.FromMinutes(20), need: 100);
        (kept.MemNeedAtChargeMb, kept.MemNeedMb) = (200, 480);
        Measured.LogYoungCharge(kept, T0);
        var outgrew = Admitted("b", 4, 3072, TimeSpan.FromMinutes(20), need: 100);
        (outgrew.MemNeedAtChargeMb, outgrew.MemNeedMb) = (200, 900);
        Measured.LogYoungCharge(outgrew, T0);
        // not served by it: a prediction, its booking the smaller figure, a run that ended before N, a hold
        var predicted = Admitted("c", 4, 3072, TimeSpan.FromMinutes(20), need: 100, p: new History.Prediction { MemMb = 800 });
        predicted.MemNeedAtChargeMb = 200;
        var small = Admitted("d", 4, 400, TimeSpan.FromMinutes(20), need: 100);
        small.MemNeedAtChargeMb = 200;
        var quick = Admitted("e", 4, 3072, TimeSpan.FromMinutes(2), need: 100);
        var hold = Admitted("f", 4, 3072, TimeSpan.FromMinutes(20), need: 100, hold: true);
        hold.MemNeedAtChargeMb = 200;
        foreach (var r in new[] { predicted, small, quick, hold }) Measured.LogYoungCharge(r, T0);

        var lines = Lines().Select(l => System.Text.Json.Nodes.JsonNode.Parse(l)!).ToList();
        Assert.Equal(["a", "b"], lines.Select(l => (string)l["run"]!));
        Assert.All(lines, l => Assert.Equal("young-charge", (string?)l["event"]));
        Assert.Equal([false, true], lines.Select(l => (bool)l["outgrown"]!));
        Assert.Equal(500, (long)lines[1]["chargedMb"]!);
        Assert.Equal(900, (long)lines[1]["finalNeedMb"]!);
        Assert.Equal(2.5, (double)lines[1]["k"]!);
    }

    [Fact]
    public void TheSampler_KeepsWhatARunHadNeeded_WhenTheShownChargeBegins()
    {
        long need = 100;
        var s = new RunSampler(_ => new RunSampler.Look(need, From: "cgroup"));
        var r = Admitted("a", 4, 3072, TimeSpan.Zero);
        s.Tick(r, 0);
        need = 300; s.Tick(r, 200);
        Assert.Null(r.MemNeedAtChargeMb);
        need = 250; s.Tick(r, 300);
        Assert.Equal(300, r.MemNeedAtChargeMb);
        need = 900; s.Tick(r, 400);
        Assert.Equal(300, r.MemNeedAtChargeMb);   // kept as it was at N
    }

    [Fact]
    public void ABadMargin_InTheConfig_IsRefused()
    {
        File.WriteAllText(Path.Combine(_home.Path, "tman.kdl"), "scheduler { measured-margin 2 }\n");
        Assert.Throws<FormatException>(() => Config.MachineSwitches());
    }

    [Fact]
    public void TheCurve_KeepsTheMostInEachTenth_ForARunOfAnyLength()
    {
        Assert.Equal([5, 5, 9, 9, 9, 2, 2, 2, 2, 2], RunSampler.Tenths([5, 9, 2, 2], 25, 100));
        var t = RunSampler.Tenths([1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20], 1, 20);
        Assert.Equal([2, 4, 6, 8, 10, 12, 14, 16, 18, 20], t);
    }

    /// <summary>A booking sized below the predicted peak bounds the charge; a run that has outgrown it is charged its growth alone.</summary>
    [Fact]
    public void WhatARunMayStillAdd_IsNeverPastItsBooking()
    {
        var p = new History.Prediction { MemMb = 5800, MedianWallSeconds = 600 };
        var r = Admitted("a", 2, 2816, TimeSpan.FromMinutes(2), need: 2293);
        r.Prediction = p;
        Assert.Equal(2816 - 2293, Measured.ToComeMb(r, T0));
        r.MemNeedNowMb = 3000;
        Assert.Equal(0, Measured.ToComeMb(r, T0));
        // one that booked nothing has no booking to end at
        r.AdmittedMemMb = 0;
        Assert.Equal(5800 - 3000, Measured.ToComeMb(r, T0));
    }

    [Fact]
    public void AGapInReading_TakesTheLastNeedRead()
    {
        // read until 45 s at the peak, then not until 55 s: the peak may have gone on
        Assert.Equal([4000, 4000, 4000, 4000, 4000, 4000, 400, 400, 400, 400], CurveOf(100, t => t < 45 ? 4000 : t < 55 ? null : 400));
        // the peak was over before the gap, although the stretch before it, widened since, holds the peak as well
        Assert.Equal([4000, 4000, 4000, 4000, 400, 400, 400, 400, 400, 400], CurveOf(400, t => t < 127 ? 4000 : t is > 127 and < 200 ? null : 400));
    }

    static long[] CurveOf(int seconds, Func<int, long?> needAt)
    {
        long need = 0;
        var s = new RunSampler(_ => new RunSampler.Look(need, From: "cgroup"));
        var r = Admitted("a", 4, 5000, TimeSpan.Zero);
        for (var t = 0; t < seconds; t++)
            if (needAt(t) is { } n) { need = n; s.Tick(r, t); }
        r.WallSeconds = seconds;
        s.Finish(r);
        return r.MemNeedCurve!;
    }

    [Fact]
    public void TheCurve_KeepsTheMostOfEachStretch() =>   // the last sample of every stretch is a low one
        Assert.Equal([400, 400, 400, 4000, 400, 400, 400, 400, 400, 400], CurveOf(1000, t => t is >= 320 and < 380 && t % 2 == 0 ? 4000 : 400));

    /// <summary>Each new bin started from the one before it, so of 4,971 filed curves none ever fell, and nothing past its peak was charged less.</summary>
    [Fact]
    public void TheCurve_FallsWithTheNeed() =>
        Assert.Equal([4000, 4000, 4000, 400, 400, 400, 400, 400, 400, 400], CurveOf(100, t => t < 30 ? 4000 : 400));

    [Fact]
    public void TheCurve_FallsToNothing_AndATenthNoSampleReachedTakesTheOneBefore()
    {
        Assert.Equal([4000, 4000, 4000, 0, 0, 0, 0, 0, 0, 0], CurveOf(100, t => t < 30 ? 4000 : 0));
        Assert.Equal([4000, 4000, 4000, 4000, 4000, 400, 400, 400, 400, 400], RunSampler.Tenths([4000, 400], 50, 100));
        Assert.Equal([4000, 4000, 4000, 4000, 4000, 400, 400, 400, 400, 400], RunSampler.Tenths([4000, 400], 10, 20));
        Assert.Equal([4000, 400, 400, 400, 400, 400, 400, 400, 400, 400], RunSampler.Tenths([4000, 400], 10, 100));
    }

    [Fact]
    public void TheRestPeak_IsTheP90OfWhatRunsStillNeededFromEachTenth()
    {
        History.Entry E(params long[] c) => new() { MemNeedCurve = c };
        var entries = new[] { E(1, 9, 3, 3, 3, 3, 3, 3, 3, 1), E(1, 8, 2, 2, 2, 2, 2, 2, 2, 1), E(1, 10, 4, 4, 4, 4, 4, 4, 4, 1) };
        var rest = History.RestPeak(entries)!;
        Assert.Equal(11, rest[0]);   // 10 x 1.1, rounded up
        Assert.Equal(5, rest[2]);    // 4 x 1.1
        Assert.Equal(2, rest[9]);    // 1 x 1.1
        Assert.Null(History.RestPeak(entries[..2]));
    }

    // beagle-ab, 2026-12-20: the replay could not tell how busy its cores were while its runs waited, since nothing was logged between admissions
    [Fact]
    public void AQueueWithWaitersLogsItsRoom_BusyCoresIncluded_AtMostOnceAMinute()
    {
        var room = new Measured.Room { BudgetCores = 11, BusyCores = 10.6, ToComeCores = 1.5, FreeCores = -1.1, InUseMb = 5000, FreeMemMb = 22000 };
        var log = Path.Combine(Store.Root, Measured.LogName);
        string[] Lines() => File.Exists(log) ? File.ReadAllLines(log) : [];

        Measured.Sample("q", room, waiting: 0, T0);
        Assert.Empty(Lines());   // nothing waits: nothing to explain

        Measured.Sample("q", room, waiting: 3, T0);
        var line = System.Text.Json.Nodes.JsonNode.Parse(Assert.Single(Lines()))!;
        Assert.Equal("sample", (string?)line["event"]);
        Assert.Equal(3, (int)line["waiting"]!);
        Assert.Equal(10.6, (double)line["busyCores"]!);
        Assert.Equal(1.5, (double)line["toComeCores"]!);
        Assert.Equal(11, (double)line["budgetCores"]!);

        Measured.Sample("q", room, waiting: 3, T0.AddSeconds(30));
        Measured.Sample("other", room, waiting: 1, T0.AddSeconds(30));   // another queue samples on its own clock
        Assert.Equal(2, Lines().Length);
        Measured.Sample("q", room, waiting: 2, T0 + Measured.SampleEvery);
        Assert.Equal(3, Lines().Length);
    }

    /// <summary>At the head of a line a run that lacked 0.02 of its 4 cores kept everybody waiting. Of memory nothing may be missing.</summary>
    [Theory]
    [InlineData(3.98, 1024, true)]
    [InlineData(3.6, 1024, true)]
    [InlineData(3.5, 1024, false)]
    [InlineData(4, 1023, false)]
    public void NineTenthsOfTheCoresAreEnough_OfTheMemoryAllOfIt(double cores, int memMb, bool starts)
    {
        var need = new Admission.AdmissionCost(4, 1024);
        Assert.Equal(starts, new Measured.Room { FreeCores = cores, LastingCores = cores, FreeMemMb = memMb }.Fits(need, past: false));
        Assert.Equal(starts, new Measured.Room { FreeCores = 32, LastingCores = cores, FreeMemMb = memMb }.Fits(need, past: true));
    }
}
