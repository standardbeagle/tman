using Tman;
using Xunit;

namespace Tman.Tests;

/// <summary>
/// A hold keeps its place behind a starving finite waiter unless the starvation rule would start that waiter now. beagle-ab
/// (2026-12-21, the default queue): a 4-core build run waited 52 minutes, past the starvation bound from its fifth, while later holds
/// were admitted at once: it was "starting beside holds", so no hold kept its place behind it, but the peer surface was busy and the
/// queue was at times over its budget, so the starvation rule never started it.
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

    static RunRecord Record(string id, double cores, long memMb, bool hold, TimeSpan waited, bool admitted = false, string? on = null)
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
        };
        if (on is not null) r.Labels[Capacity.OnLabel] = on;
        return r;
    }

    static Admission.AdmissionCost Cost(RunRecord r) => new(r.AdmittedCores!.Value, r.AdmittedMemMb!.Value);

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
    public void WhileThePeerIsBusy_AStarvingRunCannotStartBesideHolds_SoALaterHoldDoesNotPassIt()
    {
        var q = Six with { PeerBusy = true };
        var (build, later, all, admitted) = Incident();
        Assert.False(Admission.Admits(build, q, Cost(build), false, all, admitted, null), "the starvation rule waits for an idle peer");
        Assert.False(Admission.Admits(later, q, Cost(later), false, all, admitted, null),
            "a later hold passed a starving run the starvation rule could not start");
    }

    [Fact]
    public void WhileTheQueueIsOverItsBudget_ALaterHoldThatFitsTheMeasuredRoomDoesNotPassAStarvingRun()
    {
        // 6.5 cores booked of 6: the starvation rule admits nobody past a budget already passed. The measured room has 2 cores free
        var (build, later, all, admitted) = Incident(Record("cihold000002", 2, 1024, hold: true, TimeSpan.FromMinutes(10), admitted: true));
        bool Room(Admission.AdmissionCost c) => c.Cores <= 2;
        Assert.False(Admission.Admits(build, Six, Cost(build), false, all, admitted, null, Room));
        Assert.False(Admission.Admits(later, Six, Cost(later), false, all, admitted, null, Room),
            "a later hold passed a starving run the starvation rule could not start");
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
        bool Room(Admission.AdmissionCost c) => c.Cores <= 2;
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
