using Tman;
using Xunit;

namespace Tman.Tests;

/// <summary>
/// A hold that has waited past the starvation bound keeps its place against later holds: one passes it only when its history says it ends
/// before the waiting hold could start, or it fits beside it. beagle-ab (2026-12-21, the default queue): a 4-core, 8 GB CI hold waited 45
/// minutes and was given back unadmitted (`no-room`), while a stream of later holds that would fit was admitted at once. A waiting hold
/// drains nothing, and a later hold with no wall prediction passed it whenever the projection could not say it would not end first (null),
/// which, beside holds of the peer surface that are never predicted, was always.
/// </summary>
[Collection("cwd")]
public class HoldStarvationBoundTests : IDisposable
{
    readonly TempDir _home = new();
    readonly string? _prevHome = Environment.GetEnvironmentVariable("TMAN_HOME");
    readonly Func<Host.Usage?> _prevHost = Admission.MeasureHost;

    public HoldStarvationBoundTests()
    {
        Environment.SetEnvironmentVariable("TMAN_HOME", _home.Path);
        Admission.MeasureHost = () => new Host.Usage(0, 0);
    }

    public void Dispose()
    {
        Admission.MeasureHost = _prevHost;
        Environment.SetEnvironmentVariable("TMAN_HOME", _prevHome);
        _home.Dispose();
    }

    static readonly NamedQueue Eight = new("q", Cores: 8, MemMb: 16384, TimeSpan.FromHours(8), 1, 1024);

    static RunRecord Record(string id, double cores, long memMb, bool hold, TimeSpan waited, bool admitted = false, string? on = null,
        History.Prediction? prediction = null)
    {
        var me = ProcUtil.OwnStart();
        var now = DateTime.UtcNow;
        var r = new RunRecord
        {
            Id = id, Command = hold ? "hold" : "/bin/sh", Args = [], Group = "g@" + id, State = admitted ? RunState.Running : RunState.Queued,
            Queue = "q", Hold = hold, AdmittedCores = cores, AdmittedMemMb = memMb, QueuedUtc = now - waited,
            AdmittedUtc = admitted ? now - waited : null,
            StartedUtc = now - waited, HeartbeatUtc = now, Cwd = "/tmp",
            Pid = Environment.ProcessId, ChildStartUtc = me.Utc, ChildStartTicks = me.Ticks,
            RunnerPid = Environment.ProcessId, RunnerStartUtc = me.Utc, RunnerStartTicks = me.Ticks,
            Labels = new SortedDictionary<string, string> { ["kind"] = hold ? "ci" : "build" },
            Prediction = prediction,
        };
        if (on is not null) r.Labels[Capacity.OnLabel] = on;
        return r;
    }

    static History.Prediction Job(double wall, double median) =>
        new() { Key = "bucket|ci:acme/app:CI/x|12c", Source = "job", Runs = 32, WallSeconds = wall, MedianWallSeconds = median };

    static Admission.AdmissionCost Cost(RunRecord r) => new(r.AdmittedCores!.Value, r.AdmittedMemMb!.Value);

    static bool Admits(RunRecord r, List<RunRecord> all, List<RunRecord> admitted) =>
        Admission.Admits(r, Eight, Cost(r), false, all, admitted, null);

    // the incident's shape: 4.5 cores of holds admitted of 8, one of them on the peer surface, neither predicted; a 4-core CI hold that has
    // waited 20 minutes (past the starvation bound) and does not fit; a later 1.5-core hold that would
    static (RunRecord Big, List<RunRecord> All, List<RunRecord> Admitted) Incident(TimeSpan bigWaited, params RunRecord[] more)
    {
        var admitted = new List<RunRecord>
        {
            Record("peerhold0001", 2.5, 4864, hold: true, TimeSpan.FromMinutes(25), admitted: true, on: Capacity.OnPeer),
            Record("cihold000001", 2, 3072, hold: true, TimeSpan.FromMinutes(15), admitted: true),
        };
        var big = Record("bighold00001", 4, 8192, hold: true, bigWaited);
        return (big, [.. admitted, big, .. more], admitted);
    }

    [Fact]
    public void ALaterHoldWithNoWallPrediction_DoesNotPassAHoldPastTheStarvationBound()
    {
        var later = Record("laterhold001", 1.5, 1024, hold: true, TimeSpan.Zero);
        var (big, all, admitted) = Incident(TimeSpan.FromMinutes(20), later);
        Assert.False(Admits(big, all, admitted), "the big hold does not fit");
        Assert.False(Admits(later, all, admitted), "a later hold nothing predicts passed a hold past the starvation bound");
    }

    [Fact]
    public void ALaterPeerHold_DoesNotPassIt_EvenWithAPredictionTheStartCannotBeJudgedBy()
    {
        // the waiting hold's start cannot be projected (it waits on holds that are not predicted to end): ending first cannot be shown
        var later = Record("laterpeer001", 2.5, 1024, hold: true, TimeSpan.Zero, on: Capacity.OnPeer, prediction: Job(60, 50));
        var (big, all, admitted) = Incident(TimeSpan.FromMinutes(20), later);
        Assert.False(Admits(later, all, admitted), "a later hold passed a hold past the starvation bound with nothing to show it ends first");
    }

    [Fact]
    public void BeforeTheBound_ALaterHoldStillPassesAsBefore()
    {
        var later = Record("laterhold001", 1.5, 1024, hold: true, TimeSpan.Zero);
        var (_, all, admitted) = Incident(TimeSpan.FromMinutes(1), later);
        Assert.True(Admits(later, all, admitted));
    }

    [Fact]
    public void AFiniteRun_StillPassesAHoldPastTheBound_ForItsPeersOwnersMayHaveQueuedIt()
    {
        var finite = Record("finite000001", 1.5, 1024, hold: false, TimeSpan.Zero);
        var (_, all, admitted) = Incident(TimeSpan.FromMinutes(20), finite);
        Assert.True(Admits(finite, all, admitted));
    }

    [Fact]
    public void ALaterHoldPredictedToEndBeforeTheWaitingHoldCouldStart_Passes()
    {
        // the peer hold is now predicted (its job's wall time): it ends in about 8 minutes, and then the big hold fits. A 27-second
        // installers job ends long before
        var (big, all, admitted) = Incident(TimeSpan.FromMinutes(20));
        admitted[0].Prediction = Job(900, 600);
        admitted[0].AdmittedUtc = DateTime.UtcNow - TimeSpan.FromMinutes(2);
        var quick = Record("installers01", 1.5, 1024, hold: true, TimeSpan.Zero, prediction: Job(28, 26));
        var slow = Record("slowhold0001", 2.5, 1024, hold: true, TimeSpan.Zero, prediction: Job(3600, 2400));
        Assert.True(Admits(quick, [.. all, quick], admitted), "a job that ends first passes");
        Assert.False(Admits(slow, [.. all, slow], admitted), "a job that would still run when the big hold could start does not");
        Assert.False(Admits(big, [.. all, quick], admitted));
    }

    static RunRecord PeerJobHold(string id, DateTime at, double wallSeconds, string on = Capacity.OnPeer)
    {
        var r = new RunRecord
        {
            Id = id, Name = "hold", Command = "hold", Args = [], Hold = true, Detached = true, State = RunState.Exited,
            Labels = new SortedDictionary<string, string> { ["kind"] = "ci", ["agent"] = "ci:win-runner:acme/app:Checks/windows" },
            AdmittedMemMb = 4864, AdmittedCores = 2.5, AdmittedUtc = at, HeartbeatUtc = at.AddSeconds(wallSeconds), PeakMemMb = 140, OwnerPid = 1,
        };
        if (on.Length > 0) r.Labels[Capacity.OnLabel] = on;
        return r;
    }

    [Fact]
    public void APeerSurfacesCiHold_IsPredictedItsJobsWallTime_ButNoneOfItsUsage()
    {
        var t0 = new DateTime(2027, 1, 15, 7, 0, 0, DateTimeKind.Utc);
        for (var i = 0; i < 3; i++)
        {
            Assert.Null(History.PredictJob(PeerJobHold("n", t0, 0), 4864));
            History.RecordJob(PeerJobHold("p" + i, t0.AddMinutes(i * 30), 600 + 100 * i));
        }
        var fresh = PeerJobHold("f", t0.AddHours(2), 0);
        fresh.State = RunState.Queued;
        var p = History.PredictJob(fresh, 4864);
        Assert.NotNull(p);
        Assert.Equal("job", p!.Source);
        Assert.True(p.WallSeconds >= 700 && p.MedianWallSeconds >= 600, $"wall {p.WallSeconds}, median {p.MedianWallSeconds}");
        Assert.Equal(0, p.MemMb);                // what the WSL side measured is not the job's: it runs on the peer
        Assert.Equal(0, p.Cores);
        fresh.Prediction = p;
        fresh.AdmittedUtc = t0.AddHours(2);
        Assert.True(Admission.Projected(fresh), "a peer hold with a wall prediction is projected to end");
        // the peer runs do not stand in for this surface's own runs of the job, nor the other way round
        Assert.Null(History.PredictJob(PeerJobHold("local", t0.AddHours(2), 0, on: ""), 4864));
    }
}
