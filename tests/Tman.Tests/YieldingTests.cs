using Xunit;

namespace Tman.Tests;

/// <summary>Runs that yield take no cores from runs that do not (docs/design/scheduling.md §25).</summary>
[Collection("cwd")] // changes TMAN_HOME and the variables a nested run reads
public sealed class YieldingTests : IDisposable
{
    readonly TempDir _home = new();
    readonly string? _homeBefore = Environment.GetEnvironmentVariable("TMAN_HOME");
    readonly Func<Host.Usage?> _measureBefore = Admission.MeasureHost;
    static readonly DateTime T0 = DateTime.UtcNow;
    // the machine's own cores would make every figure depend on where this runs; only the bound and the target count from them
    static readonly NamedQueue Box = new("q", Cores: 32, MemMb: 32 * 1024, TimeSpan.FromHours(1), 1, 1024);

    readonly Xunit.Abstractions.ITestOutputHelper _out;

    public YieldingTests(Xunit.Abstractions.ITestOutputHelper output)
    {
        _out = output;
        Environment.SetEnvironmentVariable("TMAN_HOME", _home.Path);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(Yielding.EnvVar, null);
        Environment.SetEnvironmentVariable("TMAN_HOME", _homeBefore);
        Admission.MeasureHost = _measureBefore;
        _home.Dispose();
    }

    static RunRecord Waiter(string id, double cores, long mem = 1024, int prio = 0, string? weight = null, int minutes = 1) => new()
    {
        Id = id, Name = id, Command = "x", Args = [], Queue = "q", RunnerPid = Environment.ProcessId, State = RunState.Queued, QueuedUtc = T0.AddMinutes(-minutes),
        AdmittedCores = cores, AdmittedMemMb = mem, Arbitrated = true, TellsItYields = true,
        Labels = weight is null ? new() { ["prio"] = $"{prio}" } : new() { ["prio"] = $"{prio}", ["cpu-weight"] = weight },
    };

    static RunRecord Tour(string id, double cores, long mem = 1024, int minutes = 1)
    {
        var r = Waiter(id, cores, mem, -3, "follows", minutes);
        r.WouldYield = true;
        return r;
    }

    static RunRecord Running(RunRecord r, double uses, int minutes = 5, bool yields = false)
    {
        (r.State, r.AdmittedUtc, r.CurrentCores, r.CurrentMemMb, r.MemNeedNowMb) = (RunState.Running, T0.AddMinutes(-minutes), uses, r.AdmittedMemMb, r.AdmittedMemMb);
        r.Yields = yields ? true : null;
        return r;
    }

    /// <summary>
    /// 2 January, 5:10 AM: tours filled a target of 48 of 32 CPUs while other runs were expected to use 26, and the next ten runs found 22 cores
    /// at once. What yields neither raises the target nor is in the sum it is cut from; a starved one counts as any run.
    /// </summary>
    [Fact]
    public void WhatYields_DoesNotRaiseTheCoreTarget()
    {
        double After(IReadOnlyCollection<RunRecord> live, double busy, double lost = 0.02, double from = 32)
        {
            var t = CoreTarget.At(from, T0);
            for (var s = 5; s <= 120; s += 5) t.See(new LostTime.Loss(lost, 3), live, busy, 32, 1.5, T0.AddSeconds(s));
            return t.Cores;
        }
        RunRecord Runs(string id, double cores) => Running(Waiter(id, cores), cores);
        RunRecord Yields(string id, double cores) => Running(Tour(id, cores), cores, yields: true);
        var waits = Waiter("w", 4);
        Assert.Equal(32, After([Runs("a", 16), Yields("t", 16), waits], busy: 32));
        Assert.Equal(48, After([Runs("a", 16), Runs("b", 16), Runs("c", 12), waits], busy: 32));   // work that is there proves the room
        Assert.Equal(0.85 * 20, CoreTargetOf([Runs("a", 20), Yields("t", 30), waits]), 6);
        var starved = Yields("t", 30);
        starved.Starved = true;
        Assert.Equal(0.85 * 32, CoreTargetOf([Runs("a", 20), starved, waits]), 6);

        double CoreTargetOf(IReadOnlyCollection<RunRecord> live)
        {
            var t = CoreTarget.At(32, T0);
            t.See(new LostTime.Loss(0.5, 3), live, 32, 20, 2, T0.AddSeconds(5));      // on 20 CPUs, so that no bound is in the way
            return t.Cores;
        }
    }

    static PressureState Busy(double cores, double yielding = 0) => new()
    {
        AtUtc = T0, Busy = [new(T0.AddSeconds(-80), cores, null, yielding), new(T0, cores, null, yielding)],
    };

    static Measured.Room Room(PressureState p, double busy, params RunRecord[] admitted) => Measured.RoomOf(Box, admitted, p, new Host.Usage(busy, admitted.Sum(r => r.CurrentMemMb ?? 0)), 0.05, T0);

    static LineView View(Measured.Room room, List<RunRecord> line, params RunRecord[] admitted) => new(Box, [.. admitted, .. line], [.. admitted])
    {
        Room = room, RoomAdmits = true, StartInRoom = (head, beside) => Measured.StartEta(room, head, beside, admitted, Box, T0),
    };

    static Door Asks(LineView v, RunRecord w) => v.Decide(w, Admission.CostOf(w)).Door;

    // ---- who yields

    [UnixFact("CPU weights")]
    public void ItYieldsOnlyWithTheLabel_BelowOrdinaryPriority_AndWithNothingOthersWaitFor()
    {
        bool Marked(Action<RunRecord> change, Config.Switch measured = Config.Switch.On)
        {
            var r = Waiter("r", 2, prio: -3, weight: "follows");
            change(r);
            Yielding.Mark([r], measured, null);
            return Yielding.Is(r);
        }
        Assert.Equal(OperatingSystem.IsLinux(), Marked(_ => { }));
        Assert.Equal(OperatingSystem.IsLinux(), Marked(r => (r.Labels!["prio"], r.Priority) = ("5", -1)));   // as set while it waits
        foreach (var change in new Action<RunRecord>[]
        {
            r => r.Labels!.Remove("cpu-weight"), r => r.Labels!["cpu-weight"] = "fixed", r => r.Labels!["prio"] = "0", r => r.Priority = 0, r => r.Service = true,
            r => r.Hold = true, r => r.AdmittedSlots = 1, r => r.AlsoQueues = [new AlsoQueue { Name = "pg", Slots = 1 }], r => r.ParentId = "outer", r => r.Exclusive = true,
            r => r.TellsItYields = null,    // an older tman starts it, and tells it nothing
        })
            Assert.False(Marked(change));
        Assert.False(Marked(_ => { }, Config.Switch.Observe));
        Assert.False(Marked(_ => { }, Config.Switch.Off));
    }

    [Fact]
    public void AnAdmittedRunKeepsWhatItWas_WhateverItsPriorityIsNow()
    {
        var (tour, plain) = (Running(Tour("t", 4), 4, yields: true), Running(Tour("p", 4), 4));
        (tour.Priority, plain.Priority) = (5, -5);
        Yielding.Mark([tour, plain], Config.Switch.On, null);
        Assert.Equal((true, false), (Yielding.Is(tour), Yielding.Is(plain)));
    }

    /// <summary>
    /// After an update the new arbiter admits what joined under the older program, whose process starts the command and passes nothing on: five of six tours
    /// ran at the ordinary weight while the cores they used counted as free.
    /// </summary>
    [UnixFact("identifies runners through /proc and ps")]
    public async Task OnlyARunWhoseOwnTmanPassesItOnIsAdmittedAsYielding()
    {
        _home.WriteFile("tman.kdl", "scheduler { measured \"on\" }\nqueue \"q\" {\n    cores 4\n    mem 4g\n}\n");
        Admission.MeasureHost = () => new Host.Usage(0, 512);
        var me = ProcUtil.OwnStart();
        // what the older program saves as it joins
        var old = new RunRecord
        {
            Id = "oldwaiter001", Command = "x", Args = [], State = RunState.Queued, Group = "old@" + _home.Path, Queue = "q", AdmittedCores = 1, AdmittedMemMb = 512,
            Arbitrated = true, QueuedUtc = DateTime.UtcNow, StartedUtc = DateTime.UtcNow, HeartbeatUtc = DateTime.UtcNow, Cwd = "/tmp",
            RunnerPid = Environment.ProcessId, RunnerStartUtc = me.Utc, RunnerStartTicks = me.Ticks, Labels = new() { ["prio"] = "-3", ["cpu-weight"] = "follows" },
        };
        Store.Save(old);
        Assert.Equal(Arbiter.Outcome.Done, Arbiter.Pass("q", null, TimeSpan.FromSeconds(2)));
        var started = Store.Load(old.Id)!;
        Assert.NotNull(started.AdmittedUtc);

        // one of this program, in the same queue: here such a run does yield
        var mine = Runner.NewRecord("x", [], new Caps(), "mine", null, "mine@" + _home.Path, "/tmp");
        mine.Labels = new() { ["prio"] = "-3", ["cpu-weight"] = "follows" };
        Assert.True(await Admission.ClaimAdmission(mine, Config.Queue("q"), new Admission.AdmissionCost(1, 512), false, null, null, default));
        Assert.Equal((OperatingSystem.IsLinux(), OperatingSystem.IsLinux()), (mine.Yields == true, Store.Load(mine.Id)!.Yields == true));

        Assert.Null(started.Yields);
    }

    /// <summary>The run somebody asks about would be started by this program, so it yields by its labels like one that joins.</summary>
    [UnixFact("identifies runners through /proc and ps")]
    public void TheRunAskedAboutYieldsByItsLabels()
    {
        _home.WriteFile("tman.kdl", "scheduler { measured \"on\" }\nqueue \"q\" {\n    cores 1\n    mem 4g\n}\n");
        Admission.MeasureHost = () => new Host.Usage(0, 512);
        var me = ProcUtil.OwnStart();
        var tour = Running(Tour("tour00000001", 1, 512), 1, yields: true);
        (tour.Cwd, tour.Group, tour.HeartbeatUtc) = ("/tmp", "tour@" + _home.Path, DateTime.UtcNow);
        (tour.RunnerStartUtc, tour.RunnerStartTicks, tour.Pid, tour.ChildStartUtc, tour.ChildStartTicks) = (me.Utc, me.Ticks, Environment.ProcessId, me.Utc, me.Ticks);
        Store.Save(tour);
        bool Fits(params (string, string)[] labels) =>
            QueueReport.Take(Config.Queue("q"), Store.LoadLive(), 1, 512, DateTime.UtcNow, probeLabels: new(labels.ToDictionary(l => l.Item1, l => l.Item2))).BookedAdmitsProbe;
        Assert.True(Fits(("prio", "-3")));      // the tour's core is free for it
        Assert.Equal(!OperatingSystem.IsLinux(), Fits(("prio", "-3"), ("cpu-weight", "follows")));     // and not for another that yields
    }

    [UnixTheory("runs sh")]
    [InlineData(true, false, "1")]
    [InlineData(false, false, "")]     // what an outer run was told says nothing to a run that is not nested
    [InlineData(false, true, "1")]
    public async Task ItsCommandIsToldSo(bool yields, bool nested, string told)
    {
        var run = Runner.NewRecord("sh", ["-c", "printf %s \"$TMAN_CPU_YIELDS\" > told"], new Caps(), null, null, null, _home.Path);
        run.Yields = yields ? true : null;
        if (nested) run.ParentId = "outer";
        if (!yields) Environment.SetEnvironmentVariable(Yielding.EnvVar, "1");
        await Runner.Supervise(run);
        Assert.Equal(told, File.ReadAllText(Path.Combine(_home.Path, "told")));
    }

    // ---- what it leaves free

    [Fact]
    public void WhatYieldingRunsUseIsFreeForOthers_NotForThemselves()
    {
        var (tour, build) = (Running(Tour("t", 20), 20, yields: true), Running(Waiter("b", 6), 6));
        var room = Room(Busy(28, yielding: 20), 28, tour, build);
        Assert.Equal((4, 4), (room.FreeCores, room.LastingCores));
        var (plain, yields) = (room.For(Waiter("w", 1)), room.For(Tour("y", 1)));
        Assert.Equal((24, 24), (plain.FreeCores, plain.LastingCores));
        Assert.Equal(room.FreeMemMb, plain.FreeMemMb);
        Assert.Equal(Math.Min(4, Yielding.Left([tour])), yields.FreeCores);
        // a tman that kept no share with its readings had nothing of it free lately
        Assert.Equal((24, 4), (Room(Busy(28), 28, tour, build).For(Waiter("w", 1)) is var old ? (old.FreeCores, old.LastingCores!.Value) : default));
    }

    [Fact]
    public void AYieldingRunGoesByTheCoresFreeNow_EveryOtherByThoseThatLasted()
    {
        // a run of 20 cores has just ended
        var p = new PressureState { AtUtc = T0, Busy = [new(T0.AddSeconds(-80), 30, null), new(T0, 10, null)] };
        var build = Running(Waiter("b", 10), 10);
        var room = Room(p, 10, build);
        Assert.Equal((22, 2), (room.FreeCores, room.LastingCores));
        Assert.Equal((22, 2), (room.For(Waiter("w", 8)).FreeCores, room.For(Waiter("w", 8)).LastingCores));
        var free = Math.Min(22, Yielding.Left([build]));
        Assert.Equal((free, free), (room.For(Tour("y", 8)).FreeCores, room.For(Tour("y", 8)).LastingCores));
        // what the first takes is gone for the next
        room.Take(new(8, 100), yields: true);
        Assert.Equal(Math.Min(14, Yielding.Left([build]) - 8), room.For(Tour("y", 8)).LastingCores);
        // nobody knows what is free on a machine that is slowed, or that was not watched: no start past the bookings for it either
        (p.Pressure.State, p.Pressure.SinceUtc) = (Gate.Phase.Closed, T0);
        var slowed = Room(p, 10, build);
        Assert.Null(slowed.LastingCores);
        Assert.Null(slowed.For(Tour("y", 8)).LastingCores);
        Assert.Null(Room(new() { AtUtc = T0, Busy = [new(T0, 10, null)] }, 10, build).For(Tour("y", 8)).LastingCores);
    }

    [Theory]
    [InlineData(24.8, true, true)]     // 7.2 of its 8 cores free: nine tenths
    [InlineData(25, true, false)]
    [InlineData(26, true, false)]      // 6: three quarters
    [InlineData(26.1, false, false)]
    public void ThreeQuartersOfItsCoresAreEnoughForAYieldingRun_NineTenthsForTheOthers(double busy, bool yielding, bool other)
    {
        var room = Room(Busy(busy), busy);
        foreach (var (w, starts) in new[] { (Tour("y", 8), yielding), (Waiter("w", 8), other) })
        {
            Assert.Equal((starts, starts), (room.For(w).Fits(new(8, 1024), past: false), room.For(w).Fits(new(8, 1024), past: true)));
            Assert.Equal(starts, Measured.StartEta(room, w, null, [], Box, T0) == T0);
        }
    }

    [Fact]
    public void WhatAYieldingRunMayStillTakeIsFreeForOthersToo()
    {
        var tour = Running(Tour("t", 20), 2, minutes: 0, yields: true);
        var room = Room(Busy(2, yielding: 2), 2, tour);
        Assert.Equal(22, room.FreeCores);
        Assert.Equal(32, room.For(Waiter("w", 1)).FreeCores);
    }

    [Fact]
    public void AHostReadingOlderThanTheRunsOwnHidesNoOtherLoad()
    {
        // the host's sample shows 10 busy cores, the yielding run alone already says 14: nothing under zero comes back
        var room = Room(Busy(10, yielding: 14), 10, Running(Tour("t", 14), 14, yields: true));
        Assert.Equal(32, room.For(Waiter("w", 1)).FreeCores);
    }

    [Fact]
    public void AStarvedOneCountsAtItsExpectedUse_AndNobodyFillsItsPlace()
    {
        var tour = Running(Tour("t", 20), 0.5, yields: true);
        tour.Starved = true;
        var room = Room(Busy(4, yielding: 0.5), 4, tour);
        foreach (var w in new[] { Waiter("w", 1), Tour("y", 1) })
            Assert.Equal(Math.Min(32 - 4 - 19.5, w.WouldYield ? Yielding.Left([tour]) : 99), room.For(w).FreeCores);
        Assert.Equal(20, Admission.ChargeFor(Waiter("w", 1), tour).Cores);
        tour.Starved = false;
        Assert.Equal(0, Admission.ChargeFor(Waiter("w", 1), tour).Cores);
        Assert.Equal(20, Admission.ChargeFor(Tour("y", 1), tour).Cores);
        Assert.Equal(1024, Admission.ChargeFor(Waiter("w", 1), tour).MemMb);
    }

    [Fact]
    public void ATargetsCoresAreForYieldingRuns_AndTogetherTheyExpectNoMoreThanItsBound()
    {
        var (cpus, most) = (Host.MachineCpus, CoreTarget.DefaultMost * Host.MachineCpus);
        var p = Busy(0);
        // a budget of all this machine's cores: with one of its own, a small host's bound would hide whether the target counts
        p.CoreTarget = CoreTarget.At(cpus + 1, T0);
        var raised = Measured.RoomOf(Box with { Cores = cpus }, [], p, new Host.Usage(0, 0), 0.05, T0);
        Assert.Equal(cpus + 1, raised.For(Tour("y", 1)).FreeCores);
        Assert.Equal(cpus, raised.For(Waiter("w", 1)).FreeCores);
        // idle now, but expected to use all but one of the cores the bound leaves
        var tour = Running(Tour("t", most - 1), 0, yields: true);
        var room = Room(Busy(0), 0, tour);
        Assert.Equal(1, room.For(Tour("y", 1)).FreeCores);
        Assert.Equal(32, room.For(Waiter("w", 1)).FreeCores);
        room.Take(new(1, 100), yields: true);
        Assert.Equal((0, 32), (room.For(Tour("y", 1)).FreeCores, room.For(Waiter("w", 1)).FreeCores));
        room.Take(new(3, 100));
        Assert.Equal(29, room.For(Waiter("w", 1)).FreeCores);
    }

    // ---- the line

    [Fact]
    public void ARunThatDoesNotYieldStartsBesideThem_WhateverTheyBookAndUse_ButNotWithoutItsMemory()
    {
        var tour = Running(Tour("t", 31, 20 * 1024), 31, yields: true);
        var room = Room(Busy(31, yielding: 31), 31, tour);
        Assert.NotEqual(Door.None, Asks(View(room, [Waiter("w", 8)], tour), Waiter("w", 8)));
        Assert.Equal(Door.None, Asks(View(room, [Waiter("w", 8, 14 * 1024)], tour), Waiter("w", 8, 14 * 1024)));
        Assert.Equal(Door.None, Asks(View(room, [Tour("y", 8)], tour), Tour("y", 8)));
        // also where the room is closed: the bookings count the same way
        Assert.Equal(Door.Bookings, Asks(View(new() { Closed = "shut" }, [Waiter("w", 8)], tour), Waiter("w", 8)));
        tour.Yields = null;
        Assert.Equal(Door.None, Asks(View(Room(Busy(31), 31, tour), [Waiter("w", 8)], tour), Waiter("w", 8)));
    }

    [Fact]
    public void ItsStartIsExpectedWhenItStarts()
    {
        var tour = Running(Tour("t", 31), 31, yields: true);
        var room = Room(Busy(31, yielding: 31), 31, tour);
        foreach (var (w, at) in new[] { (Waiter("w", 8), (DateTime?)T0), (Waiter("big", 40), null) })
        {
            Assert.Equal(at, Measured.StartEta(room, w, null, [tour], Box, T0));
            Assert.Equal(at, Measured.ExpectedStart(room, w, [], [tour], Box, T0));
        }
        Assert.NotEqual(T0, Measured.ExpectedStart(room, Tour("y", 8), [], [tour], Box, T0));
        // one ahead of it that yields takes no cores from it
        Assert.Equal(T0, Measured.ExpectedStart(room, Waiter("w", 8), [Tour("y", 31)], [tour], Box, T0));
        Assert.NotEqual(T0, Measured.ExpectedStart(room, Waiter("w", 8), [Waiter("p", 31)], [tour], Box, T0));
    }

    [Theory]
    [InlineData(true)]      // the line is kept clear for it
    [InlineData(false)]     // an ordinary waiter
    public void AYieldingRunPassesAWaiterItTakesNothingFrom(bool keptClear)
    {
        var build = Running(Waiter("b", 28, minutes: 50), 28, minutes: 45);   // since before the head was old enough to be kept clear for
        build.Prediction = new() { MemMb = 1024, Cores = 28, MedianWallSeconds = 3000, WallSeconds = 3300 };
        var head = Waiter("h", 8, 16 * 1024, minutes: keptClear ? 40 : 2);
        LineView With(RunRecord w) => View(Room(Busy(28), 28, build), [head, w], build);
        RunRecord Long(RunRecord w) { w.Prediction = new() { MemMb = w.AdmittedMemMb!.Value, Cores = w.AdmittedCores!.Value, MedianWallSeconds = 5000, WallSeconds = 6000 }; return w; }
        Assert.Equal(Door.None, Asks(With(Long(Tour("y", 4))), head));
        Assert.NotEqual(Door.None, Asks(With(Long(Tour("y", 4))), Long(Tour("y", 4))));
        Assert.Equal(Door.None, Asks(With(Long(Waiter("p", 4))) with { Line = [build, head, Long(Waiter("p", 28))] }, Long(Waiter("p", 28))));
        // beside the head's 8 cores once the build has ended, 4 more fit; 26 do not
        (build.AdmittedCores, build.CurrentCores) = (5, 5);
        var tight = Waiter("h", 28, 16 * 1024, minutes: keptClear ? 40 : 2);
        LineView Tight(RunRecord w) => View(Room(Busy(5), 5, build), [tight, w], build);
        Assert.Equal(Door.None, Asks(Tight(Long(Waiter("p", 10))), Long(Waiter("p", 10))));
        Assert.NotEqual(Door.None, Asks(Tight(Long(Tour("y", 10))), Long(Tour("y", 10))));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AYieldingRunDoesNotPassAWaiterWhoseMemoryItWouldTake(bool keptClear)
    {
        var build = Running(Waiter("b", 2, 20 * 1024, minutes: 50), 2, minutes: 45);
        build.Prediction = new() { MemMb = 20 * 1024, Cores = 2, MedianWallSeconds = 3000, WallSeconds = 3300 };
        var head = Waiter("h", 4, 28 * 1024, minutes: keptClear ? 40 : 2);
        var view = (RunRecord w) => View(Room(Busy(2), 2, build), [head, w], build);
        RunRecord Long(RunRecord w) { w.Prediction = new() { MemMb = w.AdmittedMemMb!.Value, Cores = 1, MedianWallSeconds = 5000, WallSeconds = 6000 }; return w; }
        Assert.Equal(Door.None, Asks(view(Long(Tour("y", 1, 8 * 1024))), Long(Tour("y", 1, 8 * 1024))));
        Assert.NotEqual(Door.None, Asks(view(Long(Tour("y", 1, 256))), Long(Tour("y", 1, 256))));
    }

    /// <summary>A build holds 20 of 32 GB for a while yet; the first in line yields, wants 28 and is old enough, or has reserved, to have the line kept clear.</summary>
    static (RunRecord First, RunRecord Build) AtTheHead(bool reserved)
    {
        var build = Running(Waiter("b", 2, 20 * 1024, minutes: 50), 2, minutes: 45);
        build.Prediction = new() { MemMb = 20 * 1024, Cores = 2, MedianWallSeconds = 3000, WallSeconds = 3300 };
        var first = Tour("first", 4, 28 * 1024, minutes: reserved ? 5 : 90);
        first.Reserve = reserved;
        return (first, build);
    }

    static RunRecord Long(RunRecord w)
    {
        w.Prediction = new() { MemMb = w.AdmittedMemMb!.Value, Cores = 1, MedianWallSeconds = 50000, WallSeconds = 60000 };
        return w;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AWaiterThatYieldsKeepsNoRoomFromARunThatDoesNot_OnlyFromItsOwn(bool reserved)
    {
        var (first, build) = AtTheHead(reserved);
        Door Behind(RunRecord w) => Asks(View(Room(Busy(2), 2, build), [first, w], build), w);
        Assert.Equal(Door.Bookings, Behind(Long(Waiter("w", 1, 8 * 1024, prio: -3))));
        Assert.Equal(Door.None, Behind(Long(Tour("y", 1, 8 * 1024))));
        Assert.Null(Admission.DrainingFor(Box, [build, first], [build], null, T0));
        first.WouldYield = false;
        Assert.Equal(Door.None, Behind(Long(Waiter("w", 1, 8 * 1024, prio: -3))));
        Assert.Equal("first", Admission.DrainingFor(Box, [build, first], [build], null, T0)?.Run.Id);
    }

    [Fact]
    public void OneThatYieldsHoldsTheReservationOnlyWhileNoOtherAsks()
    {
        var (first, build) = AtTheHead(reserved: true);
        Assert.Equal("first", Admission.ReservationHolder("q", [build, first], T0)?.Id);
        var other = Waiter("other", 4, 28 * 1024, prio: -3);   // behind it in line
        other.Reserve = true;
        Assert.True(Admission.LineTime(first) < Admission.LineTime(other));
        Assert.Equal("other", Admission.ReservationHolder("q", [build, first, other], T0)?.Id);
        // and then it keeps the other's room as any run does
        Assert.Equal(Door.None, Asks(View(Room(Busy(2), 2, build), [first, other, Long(Tour("y", 1, 8 * 1024))], build), Long(Tour("y", 1, 8 * 1024))));
        Assert.False(Admission.Concerns(new(first, [], null), Waiter("w", 1)));
        Assert.True(Admission.Concerns(new(first, [], null), Tour("y", 1)));
    }

    /// <summary>An exclusive run waits for whoever holds the reservation, not for its room: for one that yields it does not wait.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AReservationOfOneThatYieldsKeepsNoExclusiveRun(bool yields)
    {
        var (first, job) = (AtTheHead(reserved: true).First, Running(Waiter("job", 2, 20 * 1024, minutes: 50), 2, minutes: 45));
        (job.Hold, first.WouldYield) = (true, yields);
        var alone = Waiter("alone", 1, prio: -3);   // behind it in line
        alone.Exclusive = true;
        Assert.True(Admission.LineTime(first) < Admission.LineTime(alone));
        Assert.Equal("first", Admission.ReservationHolder("q", [job, first, alone], T0)?.Id);
        Assert.Equal(yields, Asks(new(Box, [job, first, alone], [job]), alone) != Door.None);
    }

    [Fact]
    public void AClassKeepsNoRoomForOneThatYieldsEither()
    {
        var (first, build) = AtTheHead(reserved: false);
        var c = new RunClass("c", new Dictionary<string, string> { ["class"] = "c" }, 32 * 1024);
        foreach (var r in new[] { first, build }) r.Labels!["class"] = "c";
        RunRecord Member(RunRecord r) { r.Labels!["class"] = "c"; return r; }
        (RunClass Class, string Why)? Held(RunRecord w) => RunClass.Blocker(w, [c], [build, first, w], _ => 20 * 1024, T0, TimeSpan.FromMinutes(15));
        Assert.Null(Held(Member(Waiter("w", 1, 8 * 1024))));
        Assert.NotNull(Held(Member(Tour("y", 1, 8 * 1024))));
    }

    // ---- the night it was made for

    /// <summary>
    /// 32 cores, 22.7 busy and 27 of late, 15 GB of memory free; 75 wait: one of 8 cores the line is kept clear for, one of 7 that has reserved (4 GB each), 52
    /// tours of 2 to 4 cores and 3 GB, 21 others like them. Of the running work tours use 15 cores. Nobody knows how long anything takes.
    /// </summary>
    static (List<string> Started, double Cores) TheNight(bool yields)
    {
        var box = new NamedQueue("q", 32, 60 * 1024, TimeSpan.FromHours(8), 1, 1024);
        RunRecord Background(string id, double cores, int minutes) => yields ? Tour(id, cores, 3 * 1024, minutes) : Waiter(id, cores, 3 * 1024, -3, "follows", minutes);
        List<RunRecord> admitted = [
            .. Enumerable.Range(0, 6).Select(i => Running(Background($"tour-{i}", 3.5, 60), 2.5, 40, yields)),
            .. Enumerable.Range(0, 3).Select(i => Running(Waiter($"build-{i}", 3, 9 * 1024, minutes: 60), 7.7 / 3, 40)),
        ];
        var (head, second) = (Waiter("head", 8, 4 * 1024, minutes: 42), Waiter("second", 7, 4 * 1024, minutes: 25));
        second.Reserve = true;
        List<RunRecord> line = [head, second,
            .. Enumerable.Range(0, 73).Select(i => i % 7 is 1 or 4 && i < 73 ? Waiter($"run-{i:00}", 2 + i % 3, 3 * 1024, minutes: 20) : Background($"wait-{i:00}", 2 + i % 3, 20))];
        Assert.Equal((75, 52), (line.Count, line.Count(w => Admission.PriorityOf(w) < 0)));
        // the watcher's readings; what the machine holds besides leaves 15 GB
        var now = Busy(22.7, yielding: 15);
        now.Busy = [new(T0.AddSeconds(-80), 27, null, 15), new(T0, 22.7, null, 15)];
        var room = Measured.RoomOf(box, admitted, now, new Host.Usage(22.7, 49 * 1024), 0, T0);
        // the bound is of the machine this runs on; here the machine has 32
        room.YieldingMayTake += CoreTarget.DefaultMost * (32 - Host.MachineCpus);
        room.FreeMemMb = 15 * 1024;
        List<string> started = [];
        var cores = 0.0;
        foreach (var w in line.OrderBy(Admission.LineTime).ThenBy(r => r.Id, StringComparer.Ordinal).ToList())
        {
            var view = new LineView(box, [.. admitted, .. line.Where(o => o.AdmittedUtc is null)], admitted)
                { Room = room, RoomAdmits = true, StartInRoom = (h, beside) => Measured.StartEta(room, h, beside, admitted, box, T0) };
            var d = view.Decide(w, Admission.CostOf(w));
            if (d.Door == Door.None) continue;
            room.Take(Measured.CandidateCost(w, Admission.CostOf(w)), Yielding.Is(w));
            (w.Yields, w.AdmittedUtc, w.State) = (Yielding.Is(w) ? true : null, T0, RunState.Running);
            admitted = [.. admitted, w];
            started.Add(w.Id);
            cores += w.AdmittedCores!.Value;
        }
        return (started, cores);
    }

    [Fact]
    public void TheNightItWasMadeFor()
    {
        var (alone, yielding) = (TheNight(yields: false), TheNight(yields: true));
        _out.WriteLine($"without: {alone.Started.Count} start, {alone.Cores} cores: {string.Join(' ', alone.Started)}");
        _out.WriteLine($"yielding: {yielding.Started.Count} start, {yielding.Cores} cores: {string.Join(' ', yielding.Started)}");
        Assert.Empty(alone.Started);
        Assert.Equal(["head", "second"], yielding.Started.Take(2));
        Assert.Equal(4, yielding.Started.Count);    // then the memory is used up: 4 + 4 + 3 + 3 of 15 GB
    }

    /// <summary>
    /// A machine of 7 cores, where a job's hold of one core and other load use 2.7, later 1.9. A run that takes no fewer than its 4 cores is first in line; one
    /// tour runs, another starts because it should end before the first does, and a normal run of 2 cores follows. The tours use more than they book.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OneTourNoLongerKeepsAFourCoreRunWaiting(bool yields)
    {
        var box = new NamedQueue("q", 7, 16 * 1024, TimeSpan.FromHours(8), 1, 1024) { CapsCpu = true };
        var job = Running(Waiter("job", 1, 3 * 1024), 1, 25);
        (job.Hold, job.CurrentMemMb, job.MemNeedNowMb) = (true, null, null);   // what it may still take is kept for it
        var (first, before, tour, normal) = (Waiter("first", 4, 5632, minutes: 8), Running(Waiter("before", 2, 2048, prio: -3), 2.7, 10),
            Running(Waiter("tour", 2, 2048, prio: -3, weight: "follows"), 3, 3, yields), Waiter("normal", 2, 4096, minutes: 7));
        first.Labels!["cores"] = "whole";
        first.Prediction = new() { MemMb = 5632, Cores = 3.5, WallSeconds = 4333, MedianWallSeconds = 1433 };
        Door Decide(RunRecord w, double others, List<RunRecord> line, params RunRecord[] with)
        {
            RunRecord[] admitted = [job, .. with];
            var (tours, all) = (with.Where(r => r.Yields == true).Sum(r => r.CurrentCores ?? 0), others + with.Sum(r => r.CurrentCores ?? 0));
            var room = Measured.RoomOf(box, admitted, Busy(all, tours), new Host.Usage(all, admitted.Sum(r => r.CurrentMemMb ?? 0)), 0, T0);
            return new LineView(box, [.. admitted, .. line], [.. admitted], new Admission.AdmissionCost(others - 1, 0))
                { Room = room, RoomAdmits = true, StartInRoom = (h, beside) => Measured.StartEta(room, h, beside, admitted, box, T0) }.Decide(w, Admission.CostOf(w), fewerCores: true).Door;
        }
        // while the tour that does not say it yields runs, both wait for it
        Assert.Equal(Door.None, Decide(first, 2.7, [first, normal], before));
        // from its end on only the other tour is in the way
        Assert.Equal(yields, Decide(first, 2.7, [first, normal], tour) != Door.None);
        if (!yields) Assert.Equal(Door.FewerCores, Decide(normal, 2.7, [first, normal], tour));   // and the normal run goes ahead
        // also once the normal run has, and the others use less
        Assert.Equal(yields, Decide(first, 1.9, [first], tour, Running(normal, 1, 8)) != Door.None);
    }

    [Fact]
    public void ARunStartedAtFewerCoresYieldsAsTheWaiterDid()
    {
        var capped = Admission.CappedAt(Tour("y", 4), 2, 4);
        Assert.True(Yielding.Is(capped));
        Assert.Equal(32, Admission.FreeCores(Box, [Running(Tour("t", 20), 20, yields: true)], null, Waiter("w", 1)));
        Assert.Equal(12, Admission.FreeCores(Box, [Running(Tour("t", 20), 20, yields: true)], null, Tour("y", 1)));
    }

    // ---- the watcher

    [Fact]
    public void StandingStillForFiveMinutesIsStarved_UntilItRunsAgain()
    {
        var standing = new Dictionary<string, PressureState.Standing>();
        (int Starved, int Recovered) Look(double minutes, double? share) =>
            Yielding.See(standing, share is { } s ? new Dictionary<string, double> { ["t"] = s } : [], T0.AddMinutes(minutes)) is var x ? (x.Starved.Count, x.Recovered.Count) : default;
        Assert.Equal((0, 0), Look(0, 0.9));
        Assert.Equal((0, 0), Look(4.9, 0.9));
        Assert.Equal((0, 0), Look(4.95, 0.8));      // the five minutes begin again
        Assert.Equal((0, 0), Look(5, 0.81));
        Assert.Equal((0, 0), Look(9.9, 0.81));
        Assert.Equal((1, 0), Look(10, 0.81));
        Assert.Equal((0, 0), Look(11, 0.95));       // said once
        var (tour, plain) = (Running(Tour("t", 4), 0, yields: true), Running(Waiter("t", 4), 0));
        Yielding.Mark([tour, plain], Config.Switch.On, new PressureState { StandsStill = standing });
        Assert.Equal((true, false), (tour.Starved, plain.Starved));
        Assert.Equal((0, 1), Look(12, 0.5));
        Yielding.Mark([tour], Config.Switch.On, new PressureState { StandsStill = standing });
        Assert.False(tour.Starved);
        Look(13, 1);
        Look(18, 1);
        Assert.Equal((0, 1), Look(18.1, null));     // it has ended
        Assert.Empty(standing);
    }

    [Fact]
    public void YieldingRunsSayNothingOfTheMachine_AndAreWatchedHoweverLittleTheyWork()
    {
        var t = new LostTime();
        LostTime.Loss? said = null;
        LostTime.Count At(int i, double cores, double waits, double limited = 0) => new((long)(waits * 5e6 * i), (long)(cores * 5e6 * i), 50 * i, (long)(limited * 50 * i));
        for (var i = 0; i <= 3; i++)
        {
            said = t.Add(5 * i, new() { ["a"] = At(i, 2, 0.1), ["t"] = At(i, 0.001, 0.95), ["u"] = At(i, 3, 0.6), ["capped"] = At(i, 1, 0.9, 1) }, ["t", "u", "capped"]);
            if (i == 0) Assert.Null(t.Stood);
        }
        Assert.Equal(new LostTime.Loss(0.1, 1), said);
        Assert.Equal(["t", "u"], t.Stood!.Keys.Order());
        Assert.Equal(0.95, t.Stood["t"], 6);
    }

    [Fact]
    public void TheWatcherKeepsTheirShareWithEachReading()
    {
        var s = new PressureState { AtUtc = T0 };
        foreach (var (ago, cores, yielding) in new[] { (80, 20.0, 12.0), (40, 20, 30) }) s.SawBusy(cores, T0.AddSeconds(-ago), null, yielding);
        s.SawBusy(20, T0);
        Assert.Equal(20, s.BusyLately(T0)!.Value, 6);
        Assert.Equal((35 * 8 + 40 * 0) / 75.0, s.BusyLately(T0, yielding: false)!.Value, 6);
        Assert.Null(s.Busy[^1].Yielding);
    }
}
