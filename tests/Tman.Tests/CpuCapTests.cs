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
        _home.WriteFile("tman.kdl", "queue \"q\" { cores 6; mem \"20g\" }\n");
        Assert.Equal(Config.Switch.On, Config.MachineSwitches().CpuCapped);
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

    [UnixFact("identifies runners through /proc and ps")]
    public void TheArbiter_AdmitsItCapped_AndBooksTheGrant()
    {
        _home.WriteFile("tman.kdl", "queue \"q\" { cores 6; mem \"20g\" }\nscheduler { pressure \"observe\"; floor \"observe\" }\n");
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
        Assert.Equal(6144, after.AdmittedMemMb);
        Assert.Contains("\"event\":\"capped\"", File.ReadAllText(Path.Combine(_home.Path, Measured.LogName)));
    }
}
