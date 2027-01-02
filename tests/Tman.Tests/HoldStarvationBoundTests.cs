using Tman;
using Xunit;

namespace Tman.Tests;

/// <summary>
/// A hold that has waited past backfill-until keeps its place against later holds, as any waiter that drains the queue does: one passes it
/// only when its history says it ends before the waiting hold could start, or it fits beside the waiting hold's projected start. beagle-ab
/// (2026-12-21, the default queue): a 4-core, 8 GB CI hold waited 45 minutes and was given back unadmitted (`no-room`), while a stream of
/// later holds that would fit was admitted at once. A waiting hold drains nothing for finite runs, and a later hold with no wall prediction
/// passed it whenever the projection could not say it would not end first (null). Two waits that could never end are excluded (design
/// §8): a waiting hold nothing projected will let fit keeps no place, and a hold an admitted run's own work took keeps none in line.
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
    // waited 20 minutes (past the starvation bound and backfill-until) and does not fit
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

    // as the incident, but the peer surface's hold is predicted (its job's wall time): admitted 25 minutes ago, past its median, it ends
    // at its p90, in about 5 minutes, and then the big hold fits beside the CI hold. It was admitted before the big hold had waited past
    // backfill-until, so it did not pass it (PassedIt) and the projections count on its end
    static (RunRecord Big, List<RunRecord> All, List<RunRecord> Admitted) Predicted(TimeSpan bigWaited, params RunRecord[] more)
    {
        var (big, all, admitted) = Incident(bigWaited, more);
        admitted[0].Prediction = Job(1800, 1500);
        return (big, all, admitted);
    }

    [Fact]
    public void ALaterHoldWithNoWallPrediction_ThatWouldNotFitBesideIt_DoesNotPassAHoldPastBackfillUntil()
    {
        // 2.5 cores: beside the CI hold and the big one, 8.5 of 8, so it would hold the big hold back for as long as it runs
        var later = Record("laterhold001", 2.5, 1024, hold: true, TimeSpan.Zero);
        var (big, all, admitted) = Predicted(TimeSpan.FromMinutes(20), later);
        Assert.False(Admits(big, all, admitted), "the big hold does not fit");
        Assert.False(Admits(later, all, admitted), "a later hold nothing predicts passed a hold past backfill-until");
    }

    [Fact]
    public void ALaterHoldThatFitsBesideTheWaitingHoldsStart_Passes()
    {
        // 1.5 cores: once the peer's hold ends, the big hold fits beside it (7.5 of 8). Taken to run for ever it moves the big hold's
        // start not at all, so it passes, as it would pass any waiter that drains the queue (review of #115, finding 3)
        var later = Record("laterhold001", 1.5, 1024, hold: true, TimeSpan.Zero);
        var (big, all, admitted) = Predicted(TimeSpan.FromMinutes(20), later);
        Assert.True(Admits(later, all, admitted), "a later hold that fits beside the waiting hold's start was refused");
        Assert.Equal("beside", Admission.TakePassNote()?.Rule);
    }

    [Fact]
    public void WhenNothingProjectedFreesItsRoom_AWaitingHoldKeepsNoPlace_AndALaterHoldPasses()
    {
        // neither admitted hold is predicted to end, so nothing the projections count on lets the big hold fit: kept behind it, a later
        // hold would wait for the big hold's queue timeout with room for it (review of #115, finding 2a; INV-D3)
        var later = Record("laterpeer001", 2.5, 1024, hold: true, TimeSpan.Zero, on: Capacity.OnPeer, prediction: Job(60, 50));
        var (_, all, admitted) = Incident(TimeSpan.FromMinutes(20), later);
        Assert.True(Admits(later, all, admitted), "a later hold waited behind a hold that can never fit");
    }

    [Fact]
    public void AWaitingHoldLargerThanTheBudget_KeepsNoPlace_ForOnlyAnEmptyQueueCouldStartIt()
    {
        // 9 cores of 8, the peer busy: only the starvation rule on an empty queue, with the peer idle, starts it, and finite runs pass a
        // waiting hold, so nothing drives the queue empty for it. Later holds kept behind it would wait up to its queue timeout (finding 2b)
        var q = Eight with { PeerBusy = true };
        var ci = Record("cihold000001", 2, 3072, hold: true, TimeSpan.FromMinutes(15), admitted: true, prediction: Job(1800, 1500));
        var huge = Record("hugehold0001", 9, 8192, hold: true, TimeSpan.FromMinutes(20));
        var later = Record("laterhold001", 1, 1024, hold: true, TimeSpan.Zero);
        List<RunRecord> admitted = [ci];
        List<RunRecord> all = [ci, huge, later];
        Assert.False(Admission.Admits(huge, q, Cost(huge), false, all, admitted, null));
        Assert.True(Admission.Admits(later, q, Cost(later), false, all, admitted, null), "a later hold waited behind a hold larger than the budget");
    }

    [Fact]
    public void AHoldAnAdmittedJobsStepTook_PassesAWaitingHold_ForTheJobMayBeWaitingOnIt()
    {
        // a testwalk batch hold taken by a step of the admitted CI job (TMAN_RUN_ID names the job's hold): the big hold waits for that job
        // to end, and the job for this hold. Kept in line it would wait on itself (finding 1; fixed by RunRecord.WithinRun, #117)
        var later = Record("batchhold001", 2.5, 1024, hold: true, TimeSpan.Zero);
        later.WithinRun = "cihold000001";
        var (_, all, admitted) = Predicted(TimeSpan.FromMinutes(20), later);
        Assert.True(Admits(later, all, admitted), "a hold of an admitted job's own work kept its place behind a hold waiting for that job");
    }

    [Fact]
    public void BeforeBackfillUntil_AWaitingHoldIsAPlainWaiter_AndALaterHoldNothingPredictsPasses()
    {
        // 10 minutes: past the starvation bound but not backfill-until. Holds and runs keep their place behind a waiter by one rule: from
        // backfill-until it drains; before, a later run passes unless both histories say it would still run when the waiter could start
        // (review of #115 and #117, finding 12)
        var later = Record("laterhold001", 2.5, 1024, hold: true, TimeSpan.Zero);
        var (_, all, admitted) = Predicted(TimeSpan.FromMinutes(10), later);
        Assert.True(Admits(later, all, admitted));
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
        // the peer hold is now predicted (its job's wall time): it ends in about 5 minutes, and then the big hold fits. A 27-second
        // installers job ends long before
        var (big, all, admitted) = Predicted(TimeSpan.FromMinutes(20));
        var quick = Record("installers01", 1.5, 1024, hold: true, TimeSpan.Zero, prediction: Job(28, 26));
        var slow = Record("slowhold0001", 2.5, 1024, hold: true, TimeSpan.Zero, prediction: Job(3600, 2400));
        Assert.True(Admits(quick, [.. all, quick], admitted), "a job that ends first passes");
        Assert.False(Admits(slow, [.. all, slow], admitted), "a job that would still run when the big hold could start does not");
        Assert.False(Admits(big, [.. all, quick], admitted));
    }

    // load on this host that nothing booked: a 1-core container hold no history ends, and a 5-core hold past backfill-until that would
    // fit beside it (6 of 8) but for the outside load. The later hold's job lasts 28 seconds
    static (RunRecord Big, RunRecord Later, List<RunRecord> All, List<RunRecord> Admitted) BesideOutsideLoad()
    {
        var container = Record("container001", 1, 1024, hold: true, TimeSpan.FromHours(5), admitted: true);
        var big = Record("bighold00001", 5, 8192, hold: true, TimeSpan.FromMinutes(20));
        var later = Record("laterhold001", 1, 1024, hold: true, TimeSpan.Zero, prediction: Job(28, 26));
        return (big, later, [container, big, later], [container]);
    }

    [Theory]
    [InlineData(3.0, 0L)]      // 1 + 5 + 3 cores of 8
    [InlineData(0.0, 8192L)]   // 1 + 8 + 8 GB of 16
    public void AWaitingHoldOutsideLoadKeepsOut_KeepsNoPlace_AndALaterHoldThatFitsPasses(double outsideCores, long outsideMemMb)
    {
        // no rule starts a hold past outside load beside other bookings, and nothing says when that load ends: kept behind it, a later hold
        // waited for its queue timeout with room for it (final review of #115, finding 1; INV-D3)
        var outside = new Admission.AdmissionCost(outsideCores, outsideMemMb);
        var (big, later, all, admitted) = BesideOutsideLoad();
        Assert.False(Admission.Admits(big, Eight, Cost(big), false, all, admitted, outside), "the outside load keeps the big hold out");
        Assert.True(Admission.Admits(later, Eight, Cost(later), false, all, admitted, outside),
            "a later hold that fits waited behind a hold only outside load keeps out");
    }

    [Fact]
    public void OnAnEmptyQueueWithThePeerBusy_AWaitingHoldOutsideLoadKeepsOut_KeepsNoPlace()
    {
        // nothing admitted, but the peer is busy: the starvation rule does not start the hold, and it does not fit beside the load
        var q = Eight with { PeerBusy = true };
        var outside = new Admission.AdmissionCost(4, 0);
        var (big, later, _, _) = BesideOutsideLoad();
        List<RunRecord> all = [big, later];
        Assert.False(Admission.Admits(big, q, Cost(big), false, all, [], outside));
        Assert.True(Admission.Admits(later, q, Cost(later), false, all, [], outside));
    }

    [Fact]
    public void OnAnOtherwiseEmptyQueueWithThePeerIdle_AWaitingHoldKeepsItsPlace_WhateverTheOutsideLoad()
    {
        // the starvation rule starts the hold once nothing is admitted here and the peer is idle, whatever the outside load: with nothing
        // admitted now, and once a CI hold projected to end has ended
        var outside = new Admission.AdmissionCost(4, 0);
        var (big, _, _, _) = BesideOutsideLoad();
        var later = Record("laterhold001", 1, 1024, hold: true, TimeSpan.Zero);
        Assert.True(Admission.Admits(big, Eight, Cost(big), false, [big, later], [], outside), "past the bound, on an empty queue, it starts");
        Assert.False(Admission.Admits(later, Eight, Cost(later), false, [big, later], [], outside),
            "a later hold passed a waiting hold the starvation rule starts");
        var ci = Record("cihold000001", 1, 1024, hold: true, TimeSpan.FromMinutes(15), admitted: true, prediction: Job(1800, 1500));
        List<RunRecord> all = [ci, big, later];
        Assert.False(Admission.Admits(big, Eight, Cost(big), false, all, [ci], outside));
        Assert.False(Admission.Admits(later, Eight, Cost(later), false, all, [ci], outside),
            "a later hold passed a waiting hold that starts once the CI hold has ended");
    }

    [Fact]
    public void AStarvingFiniteRunOutsideLoadKeepsOut_KeepsItsPlace_ForTheStarvationRuleStartsIt()
    {
        // the starvation rule starts a finite run beside holds and outside load alike, once the peer is idle: outside load is no reason to
        // take its place away. The later hold fits only the measured room, past the budget, so it is not exempt (StartsBesideHolds)
        var outside = new Admission.AdmissionCost(7.5, 0);
        var container = Record("container001", 1, 1024, hold: true, TimeSpan.FromHours(5), admitted: true);
        var run = Record("build0000001", 8, 8192, hold: false, TimeSpan.FromMinutes(20));
        var later = Record("laterhold001", 7.5, 1024, hold: true, TimeSpan.Zero);
        List<RunRecord> all = [container, run, later];
        bool Room(RunRecord r, Admission.AdmissionCost c, bool past) => c.Cores <= 7.5;
        Assert.True(Admission.Admits(run, Eight, Cost(run), false, all, [container], outside), "the starvation rule starts it past the outside load");
        var busy = Eight with { PeerBusy = true };
        Assert.False(Admission.Admits(run, busy, Cost(run), false, all, [container], outside, Room));
        Assert.False(Admission.Admits(later, busy, Cost(later), false, all, [container], outside, Room),
            "a later hold past the budget passed a starving run that starts once the peer is idle");
    }

    static RunRecord PeerJobHold(string id, DateTime at, double wallSeconds, string on = Capacity.OnPeer)
    {
        var r = new RunRecord
        {
            Id = id, Name = "hold", Command = "hold", Args = [], Hold = true, Detached = true, State = RunState.Exited,
            Labels = new SortedDictionary<string, string> { ["kind"] = "ci", ["agent"] = "ci:win-runner:acme/app:Checks/windows" },
            AdmittedMemMb = 4864, AdmittedCores = 2.5, AdmittedUtc = at, HeartbeatUtc = at.AddSeconds(wallSeconds), PeakMemMb = 140, OwnerPid = 1,
            KillReason = Program.ReleasedReason, Released = true,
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

    [Fact]
    public void APeerHoldThatDidNotEndByAPlainRelease_IsNotFiledAsItsJobsWallTime()
    {
        // ended with its owner gone (the runner crashed) or killed: its wall time is not the job's, and every such early end would pull
        // the job's p90 down, the side that lets a hold pass a waiter it then holds back (review of #115, finding 4). A job's hold ends
        // by its job-completed hook's release
        var t0 = new DateTime(2027, 1, 15, 7, 0, 0, DateTimeKind.Utc);
        (RunState State, string Reason)[] early = [(RunState.Exited, "owner pid 1 exited"), (RunState.Killed, "killed via tman kill"),
            (RunState.Exited, "owner pid 2 exited")];
        for (var i = 0; i < early.Length; i++)
        {
            var r = PeerJobHold("e" + i, t0.AddMinutes(i * 30), 20);
            (r.State, r.KillReason, r.Released) = (early[i].State, early[i].Reason, false);
            History.RecordJob(r);
        }
        for (var i = 0; i < 3; i++) History.RecordJob(PeerJobHold("p" + i, t0.AddHours(2).AddMinutes(i * 30), 600 + 100 * i));
        var p = History.PredictJob(PeerJobHold("f", t0.AddHours(4), 0), 4864);
        Assert.NotNull(p);
        Assert.Equal(3, p!.Runs);
        Assert.True(p.WallSeconds >= 700, $"wall {p.WallSeconds}");
    }

    [Fact]
    public void AFinishedPeerHoldSavedTwice_IsFiledOnce()
    {
        // a release that reports figures saves the finished record a second time (Program.CmdRelease), and the store files a peer hold
        // on every save of a finished one; the side file guarded the other path by being deleted, this one had no guard (finding 5)
        var t0 = new DateTime(2027, 1, 15, 7, 0, 0, DateTimeKind.Utc);
        for (var i = 0; i < 3; i++)
        {
            var r = PeerJobHold("p" + i, t0.AddMinutes(i * 30), 600);
            HoldUsage.ForgetOnEnd(r);
            HoldUsage.ForgetOnEnd(r);
        }
        Assert.Equal(3, History.PredictJob(PeerJobHold("f", t0.AddHours(4), 0), 4864)!.Runs);
    }

    [Fact]
    public void APeerHoldsPrediction_SaysWallTimeOnly_NotZeroCoresAndMemory()
    {
        // its use is the peer's: `tman queue` said "predicted 0 cores, 0 B", and the JSON memMb 0 (finding 7)
        var t0 = new DateTime(2027, 1, 15, 7, 0, 0, DateTimeKind.Utc);
        for (var i = 0; i < 3; i++) History.RecordJob(PeerJobHold("p" + i, t0.AddMinutes(i * 30), 600 + 100 * i));
        var p = History.PredictJob(PeerJobHold("f", t0.AddHours(4), 0), 4864)!;
        Assert.True(p.WallOnly);
        var text = QueueReport.PredictionText(p);
        Assert.DoesNotContain("0 cores", text);
        Assert.Contains("wall time", text);
        using var buffer = new MemoryStream();
        using (var w = new System.Text.Json.Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            QueueReport.Predicted(w, p);
            w.WriteEndObject();
        }
        var json = System.Text.Json.JsonDocument.Parse(buffer.ToArray()).RootElement.GetProperty("predicted");
        Assert.True(json.GetProperty("wallOnly").GetBoolean());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, json.GetProperty("memMb").ValueKind);
        Assert.Equal(System.Text.Json.JsonValueKind.Null, json.GetProperty("cores").ValueKind);
        Assert.Equal(p.WallSeconds, json.GetProperty("wallSeconds").GetDouble());
    }

    [Fact]
    public void APredictedPeerHold_IsCountedOnToEnd_WhenAWaiterIsProjected()
    {
        // the reach of 6b (finding 4): every projection of a start now counts on a predicted peer hold ending, freeing its booking here
        var (big, _, admitted) = Predicted(TimeSpan.FromMinutes(20));
        var eta = Admission.StartEta(Admission.CostOf(big), admitted, null, Eight, DateTime.UtcNow, out var on, out var fits);
        Assert.True(fits);
        Assert.Contains(on, r => r.Id == "peerhold0001");
        Assert.True(eta > DateTime.UtcNow);
    }
}
