using Tman;
using Xunit;

namespace Tman.Tests;

/// <summary>
/// A later hold keeps no place behind a waiter the starvation rule (or the exclusive rule) will start beside holds whatever they book,
/// now or once the admitted finite runs end, as long as the hold leaves the bookings within the budget. A hold that would take them past
/// it, or come while they are past it, keeps its place like any later run, unless the waiter can never start (what holds it back never
/// ends), or the hold is the work of an admitted run (it may be what that run waits on). beagle-ab (2026-12-21, the default queue): a
/// 4-core build run waited 52 minutes, past the starvation bound from its fifth, while later holds were admitted at once, some on the
/// measured room past the budget the starvation rule needs.
/// </summary>
[Collection("cwd")]
public class StarvingBesideHoldsTests : IDisposable
{
    readonly TempDir _home = new();
    readonly string? _prevHome = Environment.GetEnvironmentVariable("TMAN_HOME");
    readonly Func<Host.Usage?> _prevHost = Admission.MeasureHost;

    public StarvingBesideHoldsTests()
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

    static readonly NamedQueue Six = new("q", Cores: 6, MemMb: 16384, TimeSpan.FromHours(8), 1, 1024);

    static RunRecord Record(string id, double cores, long memMb, bool hold, TimeSpan waited, bool admitted = false, string? on = null,
        History.Prediction? prediction = null, bool service = false, bool exclusive = false)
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
            Prediction = prediction, Service = service, Exclusive = exclusive,
        };
        if (on is not null) r.Labels[Capacity.OnLabel] = on;
        return r;
    }

    static Admission.AdmissionCost Cost(RunRecord r) => new(r.AdmittedCores!.Value, r.AdmittedMemMb!.Value);

    /// <summary>A CI job's prediction: its hold is projected to end as its job has (<see cref="Admission.Projected"/>).</summary>
    static History.Prediction Job(double wall, double median) =>
        new() { Source = "job", Runs = 5, WallSeconds = wall, MedianWallSeconds = median, Why = "test" };

    // the bookings past the budget by CI holds projected to end: 6.5 cores of 6. The measured room has the cores below
    static (RunRecord Build, RunRecord Later, List<RunRecord> All, List<RunRecord> Admitted) OverByProjectedHolds(
        double laterCores = 1, bool exclusive = false)
    {
        var admitted = new List<RunRecord>
        {
            Record("cihold000001", 2.5, 4096, hold: true, TimeSpan.FromMinutes(20), admitted: true, prediction: Job(1800, 1500)),
            Record("cihold000002", 2, 3072, hold: true, TimeSpan.FromMinutes(20), admitted: true, prediction: Job(1800, 1500)),
            Record("cihold000003", 2, 1024, hold: true, TimeSpan.FromMinutes(10), admitted: true, prediction: Job(1800, 1500)),
        };
        var build = Record("build0000001", 4, 3072, hold: false, TimeSpan.FromMinutes(50), exclusive: exclusive);
        var later = Record("laterhold001", laterCores, 1024, hold: true, TimeSpan.Zero);
        return (build, later, [.. admitted, build, later], admitted);
    }

    // the incident's shape: 4.5 cores of holds booked of 6, one on the peer surface; a 4-core build run that joined 50 minutes ago
    // (past the starvation bound and backfill-until); a 1-core CI hold that joined now and would fit
    static (RunRecord Build, RunRecord Later, List<RunRecord> All, List<RunRecord> Admitted) Incident(params RunRecord[] extraAdmitted)
    {
        var admitted = new List<RunRecord>
        {
            Record("peerhold0001", 2.5, 4864, hold: true, TimeSpan.FromMinutes(30), admitted: true, on: Capacity.OnPeer),
            Record("cihold000001", 2, 3072, hold: true, TimeSpan.FromMinutes(20), admitted: true),
        };
        admitted.AddRange(extraAdmitted);
        var build = Record("build0000001", 4, 3072, hold: false, TimeSpan.FromMinutes(50));
        var later = Record("laterhold001", 1, 1024, hold: true, TimeSpan.Zero);
        return (build, later, [.. admitted, build, later], admitted);
    }

    [Fact]
    public void WhileThePeerIsBusy_AHoldWithinTheBudget_IsNoDelayToAStarvingRun_AndPassesIt()
    {
        // the starvation rule waits for the peer to be idle, then starts the run beside whatever holds are admitted: a hold that leaves
        // the bookings within the budget delays nothing. Keeping its place would make the run's start wait on the peer, and the peer's
        // work may itself wait on this hold (its CI job's steps take holds here): a cycle (review of #117, finding 8)
        var q = Six with { PeerBusy = true };
        var (build, later, all, admitted) = Incident();
        Assert.False(Admission.Admits(build, q, Cost(build), false, all, admitted, null), "the starvation rule waits for an idle peer");
        Assert.True(Admission.Admits(later, q, Cost(later), false, all, admitted, null),
            "a later hold within the budget kept its place behind a run only the peer holds back");
    }

    [Fact]
    public void WhileTheQueueIsOverItsBudget_ALaterHoldThatFitsTheMeasuredRoomDoesNotPassAStarvingRun()
    {
        // 6.5 cores booked of 6, by CI holds projected to end: the starvation rule admits nobody past a budget already passed, and admits
        // the run once they end. The measured room has 2 cores free
        var (build, later, all, admitted) = OverByProjectedHolds();
        bool Room(RunRecord r, Admission.AdmissionCost c, bool past) => c.Cores <= 2;
        Assert.False(Admission.Admits(build, Six, Cost(build), false, all, admitted, null, Room));
        Assert.False(Admission.Admits(later, Six, Cost(later), false, all, admitted, null, Room),
            "a later hold passed a starving run the starvation rule could not start");
    }

    [Fact]
    public void AHoldTakenByAnAdmittedRunsWork_PassesAStarvingRun_ForThatRunMayBeWaitingOnIt()
    {
        // as above, but the later hold was taken by a step of an admitted CI job (TMAN_RUN_ID names that job's hold): the job ends only
        // once this hold has run, and the starving run waits for the job's hold to end. Kept in line, it would wait on itself (review of
        // #115, finding 1)
        var (_, later, all, admitted) = OverByProjectedHolds();
        later.WithinRun = "cihold000001";
        bool Room(RunRecord r, Admission.AdmissionCost c, bool past) => c.Cores <= 2;
        Assert.True(Admission.Admits(later, Six, Cost(later), false, all, admitted, null, Room),
            "a hold of an admitted run's work kept its place behind a run that waits for that run to end");
    }

    [Fact]
    public void AHoldWhoseTmanRunIdNamesNoAdmittedRun_KeepsItsPlace_LikeAnyLaterHold()
    {
        // as above, but TMAN_RUN_ID names no run admitted here: a stale environment (a shell started from a run that has ended), or an id
        // no record has (the CI hooks once wrote ci-<runner>). The hold is no run's work, so nothing ahead can be waiting on it; skipping
        // the line, it passed every waiter for as long as that environment lasted
        var (_, later, all, admitted) = OverByProjectedHolds();
        bool Room(RunRecord r, Admission.AdmissionCost c, bool past) => c.Cores <= 2;
        foreach (var stale in new[] { "endedrun0001", "build0000001" })
        {
            later.WithinRun = stale;
            Assert.False(Admission.Admits(later, Six, Cost(later), false, all, admitted, null, Room),
                $"a hold under TMAN_RUN_ID={stale}, which names no admitted run, passed a starving run it holds back");
        }
    }

    [Fact]
    public void AHoldTakenByThePeersRunsWork_PassesAStarvingRun_ForThatRunMayBeWaitingOnIt()
    {
        // a Windows CI job's step carries TMAN_RUN_ID=peer:<its hold's id>: the run is in the peer's store, which this pass does not read,
        // and the starving run may be waiting for the peer to go idle, which waits on this hold (review of #117, finding 8)
        var (_, later, all, admitted) = OverByProjectedHolds();
        later.WithinRun = "peer:cihold000009";
        bool Room(RunRecord r, Admission.AdmissionCost c, bool past) => c.Cores <= 2;
        Assert.True(Admission.Admits(later, Six, Cost(later), false, all, admitted, null, Room),
            "a hold of the peer's admitted work kept its place behind a run that waits for the peer");
    }

    [Fact]
    public void OverTheBudgetByWorkThatNeverEnds_AStarvingRunCannotStart_SoAHoldThatFitsPassesIt()
    {
        // 6.5 cores of 6 by a service (it never ends) and an agent's hold (no prediction: projected to stay): the starvation rule never
        // starts the run, so a hold kept behind it would wait for its queue timeout with room for it (review of #117, finding 9; INV-D3)
        var admitted = new List<RunRecord>
        {
            Record("service00001", 3, 2048, hold: false, TimeSpan.FromHours(3), admitted: true, service: true),
            Record("agenthold001", 3.5, 4096, hold: true, TimeSpan.FromHours(2), admitted: true),
        };
        var build = Record("build0000001", 4, 3072, hold: false, TimeSpan.FromMinutes(50));
        var later = Record("laterhold001", 1, 1024, hold: true, TimeSpan.Zero);
        List<RunRecord> all = [.. admitted, build, later];
        bool Room(RunRecord r, Admission.AdmissionCost c, bool past) => c.Cores <= 2;
        Assert.False(Admission.Admits(build, Six, Cost(build), false, all, admitted, null, Room));
        Assert.True(Admission.Admits(later, Six, Cost(later), false, all, admitted, null, Room),
            "a later hold that fits waited behind a run that can never start");
    }

    [Fact]
    public void AnExclusiveWaiter_OverTheBudget_KeepsItsPlaceAgainstAHoldThatFitsOnlyTheMeasuredRoom()
    {
        // an exclusive run starts beside holds too, but never into a queue over its budget: a hold admitted past the budget on the
        // measured room keeps it there and delays the exclusive run as it would a starving one (review of #117, finding 10)
        var (excl, later, all, admitted) = OverByProjectedHolds(laterCores: 2.5, exclusive: true);
        bool Room(RunRecord r, Admission.AdmissionCost c, bool past) => c.Cores <= 2.5;
        Assert.False(Admission.Admits(excl, Six, Cost(excl), true, all, admitted, null, Room));
        Assert.False(Admission.Admits(later, Six, Cost(later), false, all, admitted, null, Room),
            "a later hold passed an exclusive run the queue's budget holds back");
    }

    [Fact]
    public void AHoldTheMeasuredRoomWouldAdmitPastTheBudget_DoesNotPassAStarvingRun()
    {
        // under the budget now, but the later hold fits only the measured room: admitted, it would put the bookings past the budget,
        // and the starvation rule admits nobody past a budget already passed
        var (_, other, all, admitted) = Incident();
        all.Remove(other);                                             // the only later hold in line
        var later = Record("laterhold002", 2, 1024, hold: true, TimeSpan.Zero);
        all.Add(later);
        bool Room(RunRecord r, Admission.AdmissionCost c, bool past) => c.Cores <= 2;
        Assert.False(Admission.Admits(later, Six, Cost(later), false, all, admitted, null, Room),
            "a later hold passed a starving run, taking the bookings past the budget the starvation rule needs");
    }

    [Fact]
    public void BesideAFiniteRun_AHoldStillPasses_ForTheStarvingRunStartsBesideItOnceTheFiniteRunEnds()
    {
        // the starvation rule starts the run as soon as the finite run ends, whatever holds are admitted then: the hold delays nothing
        var (build, later, all, admitted) = Incident();
        var finite = Record("finite000001", 0.5, 1024, hold: false, TimeSpan.FromMinutes(3), admitted: true);
        admitted.Add(finite);
        all.Add(finite);
        Assert.False(Admission.Admits(build, Six, Cost(build), false, all, admitted, null));
        Assert.True(Admission.Admits(later, Six, Cost(later), false, all, admitted, null));
    }

    [Fact]
    public void WhenTheStarvationRuleStartsIt_TheRunStartsBesideHolds_AndAHoldBehindItIsNoDelayToIt()
    {
        var (build, later, all, admitted) = Incident();
        Assert.True(Admission.Admits(build, Six, Cost(build), false, all, admitted, null), "past the bound, beside only holds, peer idle");
        Assert.True(Admission.Admits(later, Six, Cost(later), false, all, admitted, null));
    }
}
