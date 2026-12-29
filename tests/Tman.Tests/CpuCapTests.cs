using Tman;
using Xunit;

namespace Tman.Tests;

/// <summary>
/// CPU-capped admission (Admission.CoreCapped): a run whose memory fits but which waits only on cores starts at the cores that are free,
/// held to them by a CPU quota, its memory booked in full and its predicted duration stretched by predicted ÷ granted cores. On one runner
/// (2026-12-20) a filtered `dotnet test` predicted at 5.3 cores waited behind 6.9 cores of bookings in a 6-core queue, 3.3 cores busy and
/// 7.9 GB free, and re-queued 73 times at its caller's 300 s timeout; it would have run on about 2. Model: tests/Statewalk/models/cpu-cap.kdl.
/// </summary>
[Collection("cwd")] // reads Admission.StarvationBound, which tests of that collection change
public sealed class CpuCapTests : IDisposable
{
    static readonly NamedQueue Box = new("q", 6, 20 * 1024, TimeSpan.FromHours(1), 1, 1024);
    static DateTime Now => Clock.UtcNow;

    readonly TempDir _home = new();
    readonly string? _prevHome = Environment.GetEnvironmentVariable("TMAN_HOME");
    readonly Func<Host.Usage?> _prevHost = Admission.MeasureHost;

    public CpuCapTests() => Environment.SetEnvironmentVariable("TMAN_HOME", _home.Path);

    public void Dispose()
    {
        Admission.MeasureHost = _prevHost;
        Environment.SetEnvironmentVariable("TMAN_HOME", _prevHome);
        _home.Dispose();
    }

    static RunRecord Run(string id, double cores, long memMb, double waitedMinutes = 1, double? admittedMinutes = null,
        double medianSeconds = 0, double wallSeconds = 0, bool reserve = false, bool hold = false) => new()
    {
        Id = id, Command = "x", Args = [], Queue = "q", RunnerPid = Environment.ProcessId, AdmittedCores = cores, AdmittedMemMb = memMb,
        QueuedUtc = Now.AddMinutes(-(admittedMinutes ?? waitedMinutes)), AdmittedUtc = admittedMinutes is { } a ? Now.AddMinutes(-a) : null,
        State = admittedMinutes is null ? RunState.Queued : RunState.Running, Reserve = reserve, Hold = hold, HeldRunning = hold,
        Prediction = medianSeconds > 0 || wallSeconds > 0
            ? new History.Prediction { MemMb = memMb, Cores = cores, MedianWallSeconds = medianSeconds, WallSeconds = wallSeconds } : null,
    };

    static (RunRecord Candidate, Admission.AdmissionCost Cost)? Capped(RunRecord w, params RunRecord[] others)
    {
        var all = others.Append(w).ToList();
        var admitted = Admission.AdmittedRuns("q", all);
        return Admission.CoreCapped(w, Box, Admission.CostOf(w), all, admitted, null);
    }

    static readonly NamedQueue Capping = Box with { CapsCpu = true };

    /// <summary>Whether <paramref name="who"/> starts beside <paramref name="admitted"/> with <paramref name="head"/> waiting ahead of it past backfill-until.</summary>
    static bool Passes(NamedQueue queue, RunRecord who, RunRecord head, params RunRecord[] admitted) =>
        Admission.Admits(who, queue, Admission.CostOf(who), false, [.. admitted, head, who], [.. admitted], null);

    // Until 0.28.8 a passer had to leave only the head's start at its FULL cores where it was, and took the cores it would have started on sooner
    [Fact]
    public void APasserMayNotTakeTheCoresAWaiterAheadCouldStartOnSooner()
    {
        // 1.5 of 6 cores are free. The head asks for 4 and may start at 2: when the first ends in 2 minutes, not when the second does in 52
        var first = Run("a", 1.5, 1024, admittedMinutes: 8, medianSeconds: 600, wallSeconds: 660);
        var second = Run("b", 3, 1024, admittedMinutes: 8, medianSeconds: 3600, wallSeconds: 3900);
        var head = Run("head", 4, 2048, waitedMinutes: 20);
        var passer = Run("p", 1.5, 512);
        Assert.Equal(2, Admission.AtFewestCores(head, Capping)!.AdmittedCores);
        Assert.Null(Admission.AtFewestCores(head, Box));
        // when `a` ends 3 cores are free: enough for the head at 2 beside a passer of 1, not beside one of 1.5
        Assert.True(Passes(Box, passer, head, first, second), "beside the head's 4 cores once both have ended it fits");
        Assert.False(Passes(Capping, passer, head, first, second), "the head would have started at 2 cores when the first ended");
        Assert.True(Passes(Capping, Run("small", 1, 512), head, first, second), "it leaves both starts where they are");
    }

    [Fact]
    public void APasserThatEndsBetweenTheTwoStartsOfAWaiterAheadWaits_OneThatEndsBeforeBothPasses()
    {
        var first = Run("a", 1.5, 1024, admittedMinutes: 8, medianSeconds: 600, wallSeconds: 660);
        var second = Run("b", 3, 1024, admittedMinutes: 8, medianSeconds: 3600, wallSeconds: 3900);
        var head = Run("head", 5, 2048, waitedMinutes: 20);
        Assert.Equal(2.5, Admission.AtFewestCores(head, Capping)!.AdmittedCores);
        // the first ends in 2 minutes (3 cores free: the head at 2.5), the second in 52 (all it asked for)
        var between = Run("between", 1.5, 512, medianSeconds: 500, wallSeconds: 600);
        var before = Run("before", 1.5, 512, medianSeconds: 50, wallSeconds: 60);
        Assert.True(Passes(Box, between, head, first, second));
        Assert.False(Passes(Capping, between, head, first, second));
        Assert.True(Passes(Capping, before, head, first, second));
    }

    [Fact]
    public void AWaiterThatIsNeverCappedHasOnlyItsFullStart()
    {
        Assert.Null(Admission.AtFewestCores(Run("small", 1, 512), Capping));
        Assert.Null(Admission.AtFewestCores(Run("hold", 4, 512, hold: true), Capping));
        var service = Run("service", 4, 512);
        service.Service = true;
        Assert.Null(Admission.AtFewestCores(service, Capping));
    }

    [Fact]
    public void ARunThatWaitsOnlyOnCores_StartsAtTheCoresThatAreFree_MemoryBookedInFull()
    {
        var ci = Run("ci", 3.5, 4096, admittedMinutes: 2, medianSeconds: 600, wallSeconds: 900);
        var w = Run("test", 4, 6144, wallSeconds: 120, medianSeconds: 100);
        Assert.False(Admission.Admits(w, Box, Admission.CostOf(w), false, [ci, w], [ci], null));
        var (candidate, cost) = Capped(w, ci)!.Value;
        Assert.Equal(2.5, cost.Cores, 2);
        Assert.Equal(6144, cost.MemMb);
        Assert.Equal(2.5, candidate.AdmittedCores!.Value, 2);
        Assert.Equal(4, candidate.CappedFromCores!.Value, 2);
    }

    [Fact]
    public void NeverAtASliverOfACore()
    {
        var ci = Run("ci", 5.5, 4096, admittedMinutes: 2);
        Assert.Null(Capped(Run("test", 5.3, 6144), ci));
        var share = Admission.CapFloor(5.3);
        Assert.True(share >= 1, "never under a core");
        Assert.True(Admission.CapFloor(0.5) <= 0.5, "nor over what the run asked for");
    }

    [Fact]
    public void NotWhenMemoryIsShort()
    {
        var big = Run("big", 2, 18 * 1024, admittedMinutes: 2);
        Assert.Null(Capped(Run("test", 5.3, 6144), big));
    }

    [Fact]
    public void NotARunThatFitsInFull_NorAHoldNorAnExclusiveRun()
    {
        var small = Run("small", 1, 1024, admittedMinutes: 2);
        Assert.Null(Capped(Run("fits", 4, 1024), small));
        Assert.Null(Capped(Run("hold", 5.3, 1024, hold: true), Run("ci", 3.5, 1024, admittedMinutes: 2)));
        var exclusive = Run("ex", 5.3, 1024);
        exclusive.Exclusive = true;
        Assert.Null(Capped(exclusive, Run("ci", 3.5, 1024, admittedMinutes: 2)));
    }

    [Fact]
    public void NeverPastAReservationWhoseStartItWouldDelay()
    {
        // the holder needs the cores the running one frees; a capped run that would still hold them when it ends keeps it waiting
        var running = Run("ci", 3.5, 4096, admittedMinutes: 2, medianSeconds: 600, wallSeconds: 900);
        var holder = Run("holder", 5, 4096, waitedMinutes: 3, reserve: true);
        var w = Run("test", 4, 2048, wallSeconds: 3600, medianSeconds: 3000);
        Assert.Null(Capped(w, running, holder));
    }

    [Fact]
    public void PastADrainingHead_EndingFirstIsJudgedOnTheStretchedDuration()
    {
        // at full cores it would end in 7 minutes, before the head could start in 8; capped at 2.5 of 4 it takes 11.2
        var running = Run("ci", 3.5, 4096, admittedMinutes: 2, medianSeconds: 600, wallSeconds: 900);
        var holder = Run("holder", 5, 4096, waitedMinutes: 3, reserve: true);
        var w = Run("test", 4, 2048, wallSeconds: 420, medianSeconds: 400);
        Assert.True(Admission.BackfillEndsFirst(w, holder, [running], null, Box, Now) == true, "uncapped it ends first");
        Assert.Null(Capped(w, running, holder));
    }

    [Fact]
    public void ACappedRunsPredictedEnd_IsStretchedByPredictedOverGrantedCores()
    {
        var r = Run("c", 2, 2048, admittedMinutes: 0, medianSeconds: 600, wallSeconds: 900);
        r.CappedFromCores = 5;
        Assert.Equal(2.5, Admission.Stretch(r), 3);
        var end = Admission.PredictedEnd(r, Now)!.Value;
        Assert.InRange((end - r.AdmittedUtc!.Value).TotalSeconds, 1499, 1501);
        r.CappedFromCores = null;
        Assert.Equal(1, Admission.Stretch(r));
    }

    [Fact]
    public void AnUncappedRunsCoresAreItsOwn() =>
        Assert.Equal(1, Admission.Stretch(Run("u", 2, 2048, admittedMinutes: 1)));

    [Fact]
    public void TheMachineConfigMayTurnItOff()
    {
        _home.WriteFile("tman.kdl", "queue \"q\" { cores 6; mem \"20g\" }\nscheduler { cpu-capped \"off\" }\n");
        Assert.Equal(Config.Switch.Off, Config.MachineSwitches().CpuCapped);
        Assert.Equal(Config.Switch.Off, Arbiter.CpuCapping(Config.Switch.On));
        _home.WriteFile("tman.kdl", "queue \"q\" { cores 6; mem \"20g\" }\nscheduler { cpu-capped \"on\" }\n");
        Assert.Equal(Config.Switch.On, Arbiter.CpuCapping(Config.Switch.Off));
    }

    [Fact]
    public void Unset_ItIsOnWhereMeasuredAdmissionIsOn_AndObservesElsewhere()
    {
        // design §17: a machine whose record the replay does not match observes; one that admits on measured room caps
        _home.WriteFile("tman.kdl", "queue \"q\" { cores 6; mem \"20g\" }\n");
        Assert.Null(Config.MachineSwitches().CpuCapped);
        Assert.Equal(Config.Switch.On, Arbiter.CpuCapping(Config.Switch.On));
        Assert.Equal(Config.Switch.Observe, Arbiter.CpuCapping(Config.Switch.Observe));
        Assert.Equal(Config.Switch.Observe, Arbiter.CpuCapping(Config.Switch.Off));
    }

    [Fact]
    public void TheStretch_FollowsTheWorksUncappedCpuCurve()
    {
        // design §7 A4: half its life at 4 cores, half at 1, granted 2: the first half runs twice as long, the second at its own speed
        var r = Run("c", 2, 2048, admittedMinutes: 0, medianSeconds: 600, wallSeconds: 900);
        r.CappedFromCores = 4;
        r.Prediction!.CpuCurve = [4, 4, 4, 4, 4, 1, 1, 1, 1, 1];
        Assert.Equal(1.5, Admission.Stretch(r), 3);
        var end = Admission.PredictedEnd(r, Now)!.Value;
        Assert.InRange((end - r.AdmittedUtc!.Value).TotalSeconds, 899, 901);
        // a test phase near one core is not slowed by a cap above it
        r.Prediction.CpuCurve = [1, 1, 1, 1, 1, 1, 1, 1, 1, 1];
        Assert.Equal(1, Admission.Stretch(r), 3);
    }

    [Fact]
    public void WithoutACurve_TheStretchIsThePeakOverTheGrant_ElsePredictedOverGranted()
    {
        var r = Run("c", 2, 2048, admittedMinutes: 0, medianSeconds: 600);
        r.CappedFromCores = 4;
        r.Prediction!.PeakCores = 6;
        Assert.Equal(3, Admission.Stretch(r), 3);
        r.Prediction.PeakCores = 0;
        Assert.Equal(2, Admission.Stretch(r), 3);
    }

    [Fact]
    public void ARaisedGrant_StillStretchesByTheGrantItStartedAt()
    {
        // the time it ran at the lower grant is spent: projecting by the raised one would err early (P5)
        var r = Run("c", 3, 2048, admittedMinutes: 0, medianSeconds: 600);
        (r.CappedFromCores, r.CappedAtCores) = (4, 2);
        Assert.Equal(2, Admission.Stretch(r), 3);
    }

    [Fact]
    public void ACappedRunThatHoldsASlotOthersWaitFor_IsRaisedFirst_FromTheFreedCores()
    {
        // design §5 I5: the slot queue's capped run takes freed cores before anything new is admitted
        var slots = Box with { Slots = 2 };
        var capped = Run("cap", 2, 2048, admittedMinutes: 5, medianSeconds: 600);
        (capped.CappedFromCores, capped.CappedAtCores, capped.AdmittedSlots) = (4, 2, 1);
        var other = Run("other", 1, 1024, admittedMinutes: 1);
        other.AdmittedSlots = 1;
        var waiter = Run("w", 1, 1024, waitedMinutes: 1);
        waiter.AdmittedSlots = 1;
        var all = new List<RunRecord> { capped, other, waiter };
        var raised = Admission.Uncaps(slots, all, [capped, other], null);
        var (run, cores) = Assert.Single(raised);
        Assert.Same(capped, run);
        Assert.Equal(4, cores, 2); // 6 cores less 2 + 1 booked leaves 3: enough to raise it to its prediction
    }

    [Fact]
    public void ACappedRunBeforeADrainingWaiter_IsRaisedFirst_ButNeverPastItsPrediction_NorTheFreeCores()
    {
        var capped = Run("cap", 2, 2048, admittedMinutes: 5, medianSeconds: 600);
        (capped.CappedFromCores, capped.CappedAtCores) = (5, 2);
        var big = Run("big", 3, 1024, admittedMinutes: 1);
        var holder = Run("holder", 5, 4096, waitedMinutes: 3, reserve: true);
        var all = new List<RunRecord> { capped, big, holder };
        var (_, cores) = Assert.Single(Admission.Uncaps(Box, all, [capped, big], null));
        Assert.Equal(3, cores, 2); // 6 − 2 − 3 = 1 free: 2 + 1
    }

    [Fact]
    public void ACappedRunThatBlocksNobody_StaysAtItsGrant()
    {
        var capped = Run("cap", 2, 2048, admittedMinutes: 5, medianSeconds: 600);
        (capped.CappedFromCores, capped.CappedAtCores) = (4, 2);
        var fresh = Run("w", 1, 1024, waitedMinutes: 0.1);
        Assert.Empty(Admission.Uncaps(Box, [capped, fresh], [capped], null));
    }

    [Fact]
    public void TheHistory_LearnsTheCpuCurveOnlyFromUncappedRuns()
    {
        var curve = new double[] { 4, 4, 4, 3, 2, 1, 1, 1, 1, 1 };
        var labels = new Dictionary<string, string> { [History.ShapeLabel] = "dotnet_test", [History.RepoLabel] = "r" };
        for (var i = 0; i < 3; i++)
        {
            var r = new RunRecord { Id = "h" + i, Command = "dotnet", Args = [], Labels = new(labels), State = RunState.Exited, ExitCode = 0,
                WallSeconds = 100, CpuSeconds = 220, PeakCores = 4, PeakMemMb = 1000, HeartbeatUtc = Now, CpuCurve = curve };
            History.Record(r);
        }
        var capped = new RunRecord { Id = "hc", Command = "dotnet", Args = [], Labels = new(labels), State = RunState.Exited, ExitCode = 0,
            WallSeconds = 200, CpuSeconds = 400, PeakCores = 2, PeakMemMb = 1000, HeartbeatUtc = Now, CpuCurve = [2, 2, 2, 2, 2, 2, 2, 2, 2, 2],
            AdmittedCores = 2, CappedFromCores = 4 };
        History.Record(capped);
        var p = History.Predict(labels, "g")!;
        Assert.Equal(curve, p.CpuCurve);
        Assert.Equal(4, p.PeakCores, 2);
    }

    [Fact]
    public void TheSampler_RecordsMeanCoresInEachTenth()
    {
        var s = new RunSampler(look: _ => null, struggling: () => false);
        var r = new RunRecord { Id = "s", Command = "x", Args = [] };
        for (var t = 0; t <= 100; t++)
        {
            r.CpuSeconds = t <= 50 ? t * 4.0 : 200 + (t - 50) * 1.0;
            s.Tick(r, t);
        }
        r.WallSeconds = 100;
        s.Finish(r);
        Assert.NotNull(r.CpuCurve);
        Assert.Equal(4, r.CpuCurve![0], 1);
        Assert.Equal(1, r.CpuCurve[9], 1);
    }

    [Fact]
    public void ARaisedGrant_IsWhatTheRunnerTakesUp_NeverALowerOne()
    {
        var mine = Run("m", 2, 2048, admittedMinutes: 1);
        (mine.CappedFromCores, mine.CappedAtCores) = (4, 2);
        var disk = Run("m", 3, 2048, admittedMinutes: 1);
        (disk.CappedFromCores, disk.CappedAtCores) = (4, 2);
        Assert.Equal(3, Arbiter.RaisedGrant(mine, disk));
        disk.AdmittedCores = 1.5;
        Assert.Null(Arbiter.RaisedGrant(mine, disk));
        mine.CappedFromCores = null;
        disk.AdmittedCores = 3;
        Assert.Null(Arbiter.RaisedGrant(mine, disk));
    }

    [Fact]
    public void TheQuota_IsTheGrantedCores()
    {
        var r = Run("c", 2.5, 2048, admittedMinutes: 0);
        r.CappedFromCores = 5.3;
        var caps = Confinement.WithAdmissionCap(new Caps(), r, machineCpus: 10);
        Assert.Equal(25, caps.MaxCpuPct!.Value, 2);
        Assert.False(caps.KillsOnCpu());
        // a tighter max-cpu of the run's own stands; an uncapped run is left alone
        Assert.Equal(10, Confinement.WithAdmissionCap(new Caps { MaxCpuPct = 10 }, r, 10).MaxCpuPct);
        r.CappedFromCores = null;
        Assert.Null(Confinement.WithAdmissionCap(new Caps(), r, 10).MaxCpuPct);
    }

    [LinuxFact("identifies runners through /proc, and nothing is admitted capped on macOS")]
    public void TheArbiter_AdmitsItCapped_AndBooksTheGrant()
    {
        _home.WriteFile("tman.kdl", "queue \"q\" { cores 6; mem \"20g\" }\nscheduler { pressure \"observe\"; floor \"observe\"; cpu-capped \"on\" }\n");
        Admission.MeasureHost = () => new Host.Usage(3.3, 4000);
        var me = ProcUtil.OwnStart();
        RunRecord Rec(string id, RunState state, double cores, long mem) => new()
        {
            Id = id, Command = "/bin/sh", Args = [], State = state, Group = "g@" + id, Queue = "q", Cwd = "/tmp",
            AdmittedCores = cores, AdmittedMemMb = mem, Arbitrated = true,
            QueuedUtc = Now.AddMinutes(-1), StartedUtc = Now.AddMinutes(-1), HeartbeatUtc = Now,
            AdmittedUtc = state == RunState.Running ? Now.AddMinutes(-1) : null,
            RunnerPid = Environment.ProcessId, RunnerStartUtc = me.Utc, RunnerStartTicks = me.Ticks,
        };
        Store.Save(Rec("ci0000000001", RunState.Running, 3.5, 4096));
        var w = Rec("test00000001", RunState.Queued, 4, 6144);
        Store.Save(w);
        Arbiter.Pass("q", null, TimeSpan.FromSeconds(2));
        var after = Store.Load(w.Id)!;
        Assert.NotNull(after.AdmittedUtc);
        Assert.Equal(2.5, after.AdmittedCores!.Value, 2);
        Assert.Equal(4, after.CappedFromCores!.Value, 2);
        Assert.Equal(2.5, after.CappedAtCores!.Value, 2);
        Assert.Equal(1.6, after.LimitStretch!.Value, 2);
        Assert.Equal(6144, after.AdmittedMemMb);
        Assert.Contains("\"event\":\"capped\"", File.ReadAllText(Path.Combine(_home.Path, Measured.LogName)));
    }

    [LinuxFact("identifies runners through /proc, and nothing is admitted capped on macOS")]
    public void TheArbiter_KeepsAWaitersStartAtItsFewestCores_OnlyWhereRunsAreCapped()
    {
        void Capping(string to) => _home.WriteFile("tman.kdl",
            $"queue \"q\" {{ cores 6; mem \"20g\" }}\nscheduler {{ measured \"off\"; pressure \"observe\"; floor \"observe\"; cpu-capped \"{to}\" }}\n");
        Admission.MeasureHost = () => new Host.Usage(3.3, 4000);
        var me = ProcUtil.OwnStart();
        RunRecord Saved(RunRecord r)
        {
            (r.Command, r.Group, r.Cwd, r.Arbitrated, r.StartedUtc, r.HeartbeatUtc) = ("/bin/sh", "g@" + r.Id, "/tmp", true, r.QueuedUtc!.Value, Now);
            (r.RunnerStartUtc, r.RunnerStartTicks) = (me.Utc, me.Ticks);
            Store.Save(r);
            return r;
        }
        // the first ends in 2 minutes: 3 cores free then, enough for the head at 2.5 but not beside the passer's 1; the second in 52, and all 5 fit beside it
        Saved(Run("first0000001", 1.5, 1024, admittedMinutes: 8, medianSeconds: 600, wallSeconds: 660));
        Saved(Run("second000001", 3, 1024, admittedMinutes: 8, medianSeconds: 3600, wallSeconds: 3900));
        Saved(Run("head00000001", 5, 2048, waitedMinutes: 20));
        var passer = Saved(Run("passer000001", 1, 512));
        Capping("on");
        Arbiter.Pass("q", null, TimeSpan.FromSeconds(2));
        Assert.Null(Store.Load(passer.Id)!.AdmittedUtc);
        Capping("off");
        Arbiter.Pass("q", null, TimeSpan.FromSeconds(2));
        Assert.NotNull(Store.Load(passer.Id)!.AdmittedUtc);
    }
}
