using System.Text.Json.Nodes;
using Tman;
using Xunit;

namespace Tman.Tests;

/// <summary>
/// The limit on who may go before a waiter that drains the queue (docs/design/scheduling.md §3): its cutoff (S2), a CI job's hold that
/// drains for runs (S1) and starts beside work that never ends (S3b), and what `start-now` would delay (S6). The cases are the ones of
/// 2026-12-24, when a run was passed by a CI hold and by two `start-now` in one hour.
/// </summary>
[Collection("cwd")]
public sealed class PassLimitTests : IDisposable
{
    readonly TempDir _home = new();
    readonly string? _prevHome = Environment.GetEnvironmentVariable("TMAN_HOME");
    readonly Func<Host.Usage?> _prevHost = Admission.MeasureHost;

    public PassLimitTests()
    {
        Environment.SetEnvironmentVariable("TMAN_HOME", _home.Path);
        _home.WriteFile("tman.kdl", "queue \"q\" { cores 8; mem \"16g\" }\npriority { kind \"ci\"; head-start \"10m\" }\nscheduler { pressure \"observe\"; floor \"observe\" }\n");
        Admission.MeasureHost = () => new Host.Usage(1, 2000);
    }

    public void Dispose()
    {
        Admission.MeasureHost = _prevHost;
        Environment.SetEnvironmentVariable("TMAN_HOME", _prevHome);
        _home.Dispose();
    }

    static readonly NamedQueue Eight = new("q", Cores: 8, MemMb: 16384, TimeSpan.FromHours(8), 1, 1024);
    static readonly NamedQueue Roomy = Eight with { HoldsInFreeMemory = _ => true };

    static RunRecord Rec(string id, double cores, double waitedMinutes, bool admitted = false, double? wall = null, long memMb = 1024)
    {
        var me = ProcUtil.OwnStart();
        var now = DateTime.UtcNow;
        var since = now.AddMinutes(-waitedMinutes);
        return new RunRecord
        {
            Id = id, Command = "/bin/sh", Args = [], Group = "g@" + id, State = admitted ? RunState.Running : RunState.Queued, Queue = "q", Cwd = "/tmp",
            AdmittedCores = cores, AdmittedMemMb = memMb, Arbitrated = true, QueuedUtc = since, AdmittedUtc = admitted ? since : null, StartedUtc = since,
            HeartbeatUtc = now, Pid = Environment.ProcessId, ChildStartUtc = me.Utc, ChildStartTicks = me.Ticks,
            RunnerPid = Environment.ProcessId, RunnerStartUtc = me.Utc, RunnerStartTicks = me.Ticks,
            Prediction = wall is { } w ? new() { Key = "k", Source = "key", Runs = 20, WallSeconds = w, MedianWallSeconds = w } : null,
        };
    }

    /// <summary>The hold a runner takes for the job it is about to start.</summary>
    static RunRecord CiHold(string id, double cores, double waitedMinutes, bool admitted = false, double? wall = null, long memMb = 1024)
    {
        var r = Rec(id, cores, waitedMinutes, admitted, wall, memMb);
        (r.Hold, r.Detached) = (true, true);
        r.Labels = new() { ["kind"] = "ci", ["job"] = "test-build" };
        return r;
    }

    static RunRecord Service(string id, double cores, long memMb = 1024)
    {
        var r = Rec(id, cores, 300, admitted: true, memMb: memMb);
        r.Service = true;
        return r;
    }

    static bool Admits(RunRecord r, List<RunRecord> all, List<RunRecord> admitted, NamedQueue? q = null) =>
        Admission.Admits(r, q ?? Eight, Admission.CostOf(r), false, all, admitted, null);

    static bool Held(Admission.PassLimits limits, RunRecord r, List<RunRecord> all, List<RunRecord> admitted) =>
        !Admission.Under(limits, () => Admits(r, all, admitted));

    // 8 cores: a 5-core run that ends in 20 minutes, a 6-core drainer behind it, and a later 2-core run of 5 minutes
    static (RunRecord Drainer, RunRecord Later, List<RunRecord> All, List<RunRecord> Admitted) Line(double drainerWaited)
    {
        var running = Rec("running00001", 5, 10, admitted: true, wall: 1800);
        var drainer = Rec("drainer00001", 6, drainerWaited, wall: 600);
        var later = Rec("later0000001", 3, 1, wall: 300);
        return (drainer, later, [running, drainer, later], [running]);
    }

    [Fact]
    public void TheCutoff_IsTheFirstProjectedStartAndTheSlipBudget_AndNeverMoves()
    {
        var (d, _, _, admitted) = Line(20);
        var now = DateTime.UtcNow;
        Assert.True(Admission.StampCutoff(d, false, admitted, null, Eight, now));
        // 20 minutes in line, 20 to the running run's end, and 5 of slip
        Assert.InRange(d.CutoffSeconds!.Value, 44.5 * 60, 45.5 * 60);
        var was = d.CutoffSeconds;
        admitted.Add(Rec("running00002", 2, 1, admitted: true, wall: 7200));
        Assert.False(Admission.StampCutoff(d, false, admitted, null, Eight, now.AddMinutes(10)));
        Assert.Equal(was, d.CutoffSeconds);
    }

    [Fact]
    public void AWaiterThatDoesNotDrain_GetsNoCutoff_AndSlipBudgetOffGivesNone()
    {
        var (young, _, _, admitted) = Line(3);
        Assert.False(Admission.StampCutoff(young, false, admitted, null, Eight, DateTime.UtcNow));
        var (old, _, _, _) = Line(20);
        Assert.False(Admission.StampCutoff(old, false, admitted, null, Eight with { SlipBudget = Admission.NoCutoff }, DateTime.UtcNow));
        Assert.Null(old.CutoffSeconds);
    }

    /// <summary>Added to a projected start, a budget of ten million days is no date at all, and the pass that stamps it must not fail on it.</summary>
    [Theory]
    [InlineData("10675199d", true)]
    [InlineData("0s", true)]
    [InlineData("1d", false)]
    [InlineData("off", false)]
    public void ASlipBudget_IsAboveZeroAndUpToADay_OrOff(string value, bool refused)
    {
        _home.WriteFile("tman.kdl", $"queue \"q\" {{ cores 8; mem \"16g\" }}\nscheduler {{ slip-budget \"{value}\" }}\n");
        if (refused) Assert.Contains("slip-budget", Assert.Throws<FormatException>(() => global::Tman.Config.MachineQueues()).Message);
        else Assert.Single(global::Tman.Config.MachineQueues());
    }

    [Fact]
    public void OnlyTheNextDrainer_IsStamped_AndTheOneBehindItWhenItsTurnComes()
    {
        var running = Rec("running00001", 5, 40, admitted: true, wall: 3600);
        var (first, second) = (Rec("drainer00001", 6, 30, wall: 600), Rec("drainer00002", 7, 25, wall: 600));
        var now = DateTime.UtcNow;
        Assert.Equal([first], Admission.StampCutoffs([first, second], null, [running], null, Eight, now));
        Assert.Empty(Admission.StampCutoffs([first, second], null, [running], null, Eight, now));
        Assert.Null(second.CutoffSeconds);
        Assert.Equal([second], Admission.StampCutoffs([second], null, [running], null, Eight, now));
    }

    [Fact]
    public void ADrainerThatNothingLetsIn_KeepsNoOthersCutoffBack()
    {
        var stays = Service("service00001", 4);
        var (never, second) = (Rec("drainer00001", 6, 30, wall: 600), Rec("drainer00002", 4, 25, wall: 600));
        // the starvation rule goes past the cores and the memory budget, never past the slots
        (stays.AdmittedSlots, never.AdmittedSlots) = (1, 2);
        Assert.Equal([second], Admission.StampCutoffs([never, second], null, [stays], null, Eight with { Slots = 2 }, DateTime.UtcNow));
        Assert.Null(never.CutoffSeconds);
    }

    [Fact]
    public void AHoldThatOnlyHoldsWaitBehind_KeepsNoRunsCutoffBack()
    {
        var running = Rec("running00001", 5, 40, admitted: true, wall: 3600);
        var (one, two) = (CiHold("hold00000001", 6, 32, wall: 600), CiHold("hold00000002", 6, 31, wall: 600));
        one.Labels!.Remove("job");
        two.Labels!.Remove("job");
        var run = Rec("drainer00001", 6, 30, wall: 600);
        Assert.Equal([one, run], Admission.StampCutoffs([one, two, run], null, [running], null, Eight, DateTime.UtcNow));
    }

    [Fact]
    public void PastTheCutoff_ARunThatWouldEndFirst_WouldNoLongerPass()
    {
        var (d, later, all, admitted) = Line(20);
        Assert.True(Admits(later, all, admitted), "before any cutoff a run that ends first passes");
        d.CutoffSeconds = 24 * 60;      // four minutes from now, and the later run takes five
        Assert.True(Held(Admission.PassLimits.Cutoff, later, all, admitted), "a run that ends after the cutoff passed");
        Assert.True(Admits(later, all, admitted), "the cutoff held a run back, and it only records");
        var held = Admission.HeldByLimits(() => Admits(later, all, admitted));
        Assert.Equal(("cutoff", d), (held!.Value.Limits, held.Value.Waiter));
        d.CutoffSeconds = 40 * 60;
        Assert.False(Held(Admission.PassLimits.Cutoff, later, all, admitted), "a run that ends before the cutoff was held back");
        Assert.Null(Admission.HeldByLimits(() => Admits(later, all, admitted)));
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("pass-cutoff \"off\"", false)]
    [InlineData("pass-cutoff \"on\"", true)]
    public void PassCutoffOn_MakesTheCutoffHold_AndByDefaultItOnlyRecords(string setting, bool holds)
    {
        _home.WriteFile("tman.kdl", $"queue \"q\" {{ cores 8; mem \"16g\" }}\nscheduler {{ floor \"observe\"; {setting} }}\n");
        var queue = global::Tman.Config.Queue("q");
        var (d, later, all, admitted) = Line(20);
        d.CutoffSeconds = 24 * 60;      // four minutes from now, and the later run takes five
        Assert.Equal(!holds, Admits(later, all, admitted, queue));
        d.CutoffSeconds = 40 * 60;
        Assert.True(Admits(later, all, admitted, queue), "a run that ends before the cutoff was held back");
        d.CutoffSeconds = 60;
        var small = Rec("small0000001", 2, 1, wall: 300);
        Assert.True(Admits(small, [.. all, small], admitted, queue), "a run that fits beside the drainer's start was held back");
    }

    [Fact]
    public void PassCutoff_IsOnOrOff()
    {
        _home.WriteFile("tman.kdl", "queue \"q\" { cores 8; mem \"16g\" }\nscheduler { pass-cutoff \"observe\" }\n");
        Assert.Contains("pass-cutoff", Assert.Throws<FormatException>(() => global::Tman.Config.MachineQueues()).Message);
    }

    [UnixFact("identifies runners through /proc and ps")]
    public void ARunOnlyTheCutoffKeepsWaiting_IsRecorded_OnceWhenItBeginsAndOnceWhenItEnds()
    {
        _home.WriteFile("tman.kdl", "queue \"q\" { cores 8; mem \"16g\" }\nscheduler { pressure \"observe\"; floor \"observe\"; pass-cutoff \"on\" }\n");
        var (d, later, all, _) = Line(20);
        var tooBig = Rec("toobig000001", 7, 1, wall: 300);      // it does not fit beside the running 5 cores: the cutoff is not what holds it
        d.CutoffSeconds = 60;
        foreach (var r in (RunRecord[])[.. all, tooBig]) Store.Save(r);
        Quiet();
        Arbiter.Pass("q", null, TimeSpan.FromSeconds(2));
        Assert.Null(Store.Load(later.Id)!.AdmittedUtc);
        Assert.NotNull(Store.Load(later.Id)!.CutoffHeldUtc);
        Store.TouchQueue(Admission.QueueKey("q"));
        Arbiter.Pass("q", null, TimeSpan.FromSeconds(2));
        var held = JsonNode.Parse(Lines("cutoff-held").Single())!;
        Assert.Equal((later.Id, d.Id), ((string?)held["run"], (string?)held["behind"]));
        Assert.Empty(Lines("cutoff-let-go"));

        var gone = Store.Load(d.Id)!;
        gone.State = RunState.Killed;
        Store.Save(gone);
        var waited = Store.Load(later.Id)!;
        waited.CutoffHeldUtc = DateTime.UtcNow.AddSeconds(-90);
        Store.Save(waited);
        Store.TouchQueue(Admission.QueueKey("q"));
        Arbiter.Pass("q", null, TimeSpan.FromSeconds(2));
        Assert.NotNull(Store.Load(later.Id)!.AdmittedUtc);
        var freed = JsonNode.Parse(Lines("cutoff-let-go").Single())!;
        Assert.Equal((later.Id, true), ((string?)freed["run"], (bool)freed["starts"]!));
        Assert.InRange((double)freed["heldSeconds"]!, 90, 120);
    }

    [Fact]
    public void PastTheCutoff_ARunThatFitsBesideTheDrainersStart_StillPasses()
    {
        var (d, _, all, admitted) = Line(20);
        d.CutoffSeconds = 60;
        var small = Rec("small0000001", 2, 1, wall: 300);
        Assert.False(Held(Admission.PassLimits.Cutoff, small, [.. all, small], admitted));
    }

    [Fact]
    public void WorkAnAdmittedRunWaitsFor_PassesWhateverTheCutoff()
    {
        var (d, later, all, admitted) = Line(20);
        d.CutoffSeconds = 60;
        later.WithinRun = admitted[0].Id;
        Assert.False(Held(Admission.PassLimits.Cutoff, later, all, admitted), "an admitted run would wait for work the drainer keeps out");
    }

    [Fact]
    public void ACiJobsHold_WouldDrainForLaterRuns_AndAnotherHoldNot()
    {
        var running = Rec("running00001", 5, 10, admitted: true, wall: 1800);
        var hold = CiHold("cihold000001", 6, 20, wall: 600);
        // no history: whatever drains the queue is passed only by a run known to end first, and a plain waiter by one not known to delay it
        var later = Rec("later0000001", 3, 1);
        List<RunRecord> all = [running, hold, later];
        Assert.True(Held(Admission.PassLimits.Drain, later, all, [running]), "a run of unknown length passed a CI job's hold past backfill-until");
        Assert.True(Admits(later, all, [running]), "a CI job's hold held a run back, and the drain only records");
        var held = Admission.HeldByLimits(() => Admits(later, all, [running]));
        Assert.Equal(("drain", hold), (held!.Value.Limits, held.Value.Waiter));
        hold.Labels!.Remove("job");
        Assert.False(Held(Admission.PassLimits.Drain, later, all, [running]), "an agent's hold held a run back");
    }

    [Fact]
    public void AStarvedCiHold_StartsBesideWorkThatNeverEnds_WhenTheFreeMemoryHoldsIt()
    {
        var service = Service("service00001", 4);
        var hold = CiHold("cihold000001", 5, 10);
        Assert.True(Admits(hold, [service, hold], [service], Roomy));
        Assert.False(Admits(hold, [service, hold], [service], Eight with { HoldsInFreeMemory = _ => false }));
        Assert.False(Admits(hold, [service, hold], [service]), "it started where nothing reads the free memory");
    }

    /// <summary>
    /// A CI job's hold of 3 cores waited for a run that ended. With only containers left and 1.7 cores of the budget free of other load, a run
    /// queued ten minutes after it got the start: it could start past the cores, and the hold could not (2026-12-24). Both have waited past
    /// backfill-until here; before it neither goes more than a quarter past the cores.
    /// </summary>
    [Fact]
    public void ARunQueuedAfterAStarvedCiHold_DoesNotTakeItsStart_WhenOnlyContainersAreLeft()
    {
        var container = Rec("container001", 0.8, 300, admitted: true);
        container.Hold = true;
        container.Labels = new() { ["kind"] = "container" };
        var hold = CiHold("cihold000001", 3, 26, wall: 596, memMb: 3328);
        var later = Rec("later0000001", 3, 16, wall: 1421, memMb: 11264);
        var busy = Roomy with { Cores = 1.73, MemMb = 41938 };
        Assert.True(Admits(later, [container, later], [container], busy), "the later run could not start here at all, so the case shows nothing");
        Assert.True(Admits(hold, [container, hold, later], [container], busy));
        Assert.False(Admits(later, [container, hold, later], [container], busy), "the later run took the start");
        hold.Labels!.Remove("job");
        Assert.True(Admits(later, [container, hold, later], [container], busy), "an agent's hold, which cannot start here, held the later run back");
    }

    // 6.5 cores: another CI job's hold books 2 and a container 0.25, and programs nobody booked use 2 more. The waiting hold asks 2.5, the later run 6
    static (RunRecord Hold, RunRecord Later, List<RunRecord> Admitted, Admission.AdmissionCost Outside, NamedQueue Queue) BesideOutsideLoad()
    {
        var container = Rec("container001", 0.25, 300, admitted: true);
        container.Hold = true;
        container.Labels = new() { ["kind"] = "container" };
        return (CiHold("cihold000001", 2.5, 40, memMb: 4864), Rec("later0000001", 6, 13, memMb: 3584),
            [container, CiHold("otherhold001", 2, 20, admitted: true)], new(2, 1000), Roomy with { Cores = 6.7 });   // the later run ends up within a quarter past the limit
    }

    static bool Starts(RunRecord r, List<RunRecord> waiting, List<RunRecord> admitted, Admission.AdmissionCost? outside, NamedQueue q) =>
        Admission.Admits(r, q, Admission.CostOf(r), false, [.. admitted, .. waiting], admitted, outside);

    /// <summary>
    /// The hold fitted the budget beside the bookings and waited 40 minutes for load nobody booked to ease. A 6-core run queued 27 minutes after it
    /// was started past the budget beside that same load, and the hold ran out of time (2026-12-24, 16:19 UTC).
    /// </summary>
    [Fact]
    public void AStarvedCiHoldThatFitsBesideTheBookings_StartsBesideOutsideLoad_AndIsNotPassed()
    {
        var (hold, later, admitted, outside, q) = BesideOutsideLoad();
        Assert.True(Starts(later, [later], admitted, outside, q), "the later run could not start here at all, so the case shows nothing");
        Assert.True(Starts(hold, [hold, later], admitted, outside, q));
        Assert.False(Starts(later, [hold, later], admitted, outside, q), "the later run took the start");
        try
        {
            Admission.JobHoldsPassOutsideLoad = false;
            Assert.False(Starts(hold, [hold, later], admitted, outside, q));
            Assert.True(Starts(later, [hold, later], admitted, outside, q), "the rule before it no longer shows the fault");
        }
        finally { Admission.JobHoldsPassOutsideLoad = true; }
    }

    [Fact]
    public void ACiHoldBesideOutsideLoad_WaitsWhereItMustNotStart()
    {
        var (hold, _, admitted, outside, q) = BesideOutsideLoad();
        bool Now(RunRecord h, List<RunRecord>? beside = null, Admission.AdmissionCost? load = null, NamedQueue? queue = null) =>
            Starts(h, [h], beside ?? admitted, load ?? outside, queue ?? q);
        Assert.True(Now(hold));
        Assert.False(Now(CiHold("cihold000002", 4.5, 40)), "past the booked cores, where holds pile up");
        Assert.False(Now(CiHold("cihold000003", 2.5, 1)), "before the starvation bound");
        Assert.False(Now(hold, beside: [.. admitted, Rec("run000000001", 1, 5, admitted: true, wall: 600)]), "beside a run that ends and frees its room");
        Assert.False(Now(hold, load: new(2, 12_000)), "past the memory budget with that load");
        Assert.False(Now(hold, queue: q with { HoldsInFreeMemory = _ => false }), "without memory really free");
        Assert.False(Now(hold, queue: q with { HoldsInFreeMemory = null }), "without a reading of it");
        Assert.False(Now(hold, queue: q with { PeerBusy = true }), "beside the other surface's own work");
        Assert.True(Now(hold, queue: q with { Slowed = true }), "past backfill-until");
        Assert.False(Now(CiHold("cihold000004", 2.5, 4), queue: q with { Slowed = true }), "on a slowed machine before backfill-until");
        hold.Labels!.Remove("job");
        Assert.False(Now(hold), "an agent's hold");
    }

    [UnixFact("identifies runners through /proc and ps")]
    public void AStartBeforeAnEarlierWaiter_IsLogged_WithTheRuleThatAllowedIt()
    {
        var (d, later, all, _) = Line(20);
        foreach (var r in all) Store.Save(r);
        Quiet();
        Arbiter.Pass("q", null, TimeSpan.FromSeconds(2));
        Assert.NotNull(Store.Load(later.Id)!.AdmittedUtc);
        var log = JsonNode.Parse(Lines("\"passed\"").Single())!;
        Assert.Equal((later.Id, d.Id, 1), ((string?)log["run"], (string?)log["behind"], (int)log["behindCount"]!));
        Assert.Equal("it ends before the first of them can start", (string?)log["why"]);
        Assert.InRange((double)log["behindInLineSeconds"]!, 1200, 1260);
    }

    [UnixFact("identifies runners through /proc and ps")]
    public void AStartInTurn_IsNotLoggedAsAPass()
    {
        var (d, _, _, _) = Line(20);
        Store.Save(d);
        Quiet();
        Arbiter.Pass("q", null, TimeSpan.FromSeconds(2));
        Assert.NotNull(Store.Load(d.Id)!.AdmittedUtc);
        Assert.Empty(Lines("\"passed\""));
    }

    /// <summary>It got a place from the moment it joined, and a run past the starvation bound that could start at once waited behind it.</summary>
    [Fact]
    public void ACiHoldThatHasNotStarved_KeepsNoPlaceForAStartItCannotMakeYet()
    {
        var service = Service("service00001", 4);
        var young = CiHold("cihold000001", 5, 1);
        Assert.False(Admission.StartReachable(young, Roomy, [service], null));
        Assert.True(Admission.StartReachable(CiHold("cihold000002", 5, 10), Roomy, [service], null));
        var starving = Rec("starving0001", 5, 10, wall: 300);
        Assert.True(Admits(starving, [service, young, starving], [service], Roomy));
    }

    /// <summary>
    /// The head start puts a hold that has waited 7 minutes before a run that has waited 16. Before backfill-until the hold may not start this
    /// far past the cores, and the run may: with nothing admitted that ends, the run waited out the hold's 15 minutes and nothing ran.
    /// </summary>
    [Fact]
    public void AStarvedCiHoldTooFarPastTheCores_KeepsNoPlaceUntilItMayStart()
    {
        var container = Rec("container001", 0.8, 300, admitted: true);
        container.Hold = true;
        container.Labels = new() { ["kind"] = "container" };
        var hold = CiHold("cihold000001", 3, 7, wall: 596, memMb: 3328);
        var later = Rec("later0000001", 3, 16, wall: 1421, memMb: 11264);
        var busy = Roomy with { Cores = 1.73, MemMb = 41938 };
        Assert.False(Admits(hold, [container, hold, later], [container], busy), "the hold could start, so the case shows nothing");
        Assert.True(Admits(later, [container, hold, later], [container], busy), "nothing starts until the hold has waited 15 minutes");
        // within a quarter of 4 cores, so it could start now; it never ends, and the hold would find the bookings past the budget for good
        var (four, service) = (Roomy with { Cores = 4 }, Rec("service00001", 4.2, 6));
        service.Service = true;
        var bigger = CiHold("cihold000004", 5, 7);
        Assert.True(Admits(service, [container, service], [container], four), "the service could not start here at all");
        Assert.False(Admits(bigger, [container, bigger, service], [container], four));
        Assert.False(Admits(service, [container, bigger, service], [container], four), "a service took the hold's place for good");
        var ends = Rec("running00001", 0.5, 10, admitted: true, wall: 1800);
        Assert.True(Admission.StartReachable(hold, busy, [container, ends], null), "beside a run that ends it may be past backfill-until once that has");
        Assert.True(Admission.StartReachable(CiHold("cihold000002", 3, 16), busy, [container], null));
        Assert.True(Admission.StartReachable(CiHold("cihold000003", 5, 7), Roomy, [Service("service00001", 4)], null), "within a quarter it may start now");
    }

    /// <summary>What memory the machine keeps for draining waiters is asked with this (MachineGate.KeptFrom), and a run's own word is not enough there.</summary>
    [Fact]
    public void ARunThatOnlyNamesItsOuterRun_IsNotAwaitedByIt()
    {
        var outer = Rec("outer0000001", 1, 10, admitted: true);
        var nested = Rec("nested000001", 1, 1);
        nested.OuterId = outer.Id;
        Assert.False(Admission.AwaitedByAdmittedWork(nested, [outer, nested]));
        nested.WithinRun = outer.Id;
        Assert.True(Admission.AwaitedByAdmittedWork(nested, [outer, nested]));
    }

    [Fact]
    public void AStarvedCiHold_NeverOverbooksMemory_AndWaitsForWorkThatEnds()
    {
        var service = Service("service00001", 4, memMb: 12288);
        var big = CiHold("cihold000001", 5, 10, memMb: 8192);
        Assert.False(Admits(big, [service, big], [service], Roomy), "past the memory budget");
        var small = CiHold("cihold000002", 5, 10);
        var ends = Rec("running00001", 1, 10, admitted: true, wall: 1800);
        Assert.False(Admits(small, [service, ends, small], [service, ends], Roomy), "beside a run that ends");
    }

    [Fact]
    public void OfTwoStarvedCiHolds_OnlyOneStarts()
    {
        var service = Service("service00001", 4);
        var (a, b) = (CiHold("cihold000001", 5, 12), CiHold("cihold000002", 5, 10));
        Assert.True(Admits(a, [service, a, b], [service], Roomy));
        (a.State, a.AdmittedUtc) = (RunState.Running, DateTime.UtcNow);
        Assert.False(Admits(b, [service, a, b], [service, a], Roomy));
    }

    static Admission.StartNowDelay? Delayed(RunRecord r, List<RunRecord> all, List<RunRecord> admitted, NamedQueue? q = null) =>
        Admission.DelayedByStartNow(r, all, admitted, null, q ?? Eight, DateTime.UtcNow);

    [Fact]
    public void StartNow_ThatWouldDelayAnOlderDrainer_NamesIt_WhateverReasonItGives()
    {
        var (d, later, all, admitted) = Line(20);
        later.StartNowBy = "the user: asked from the window";
        var delay = Delayed(later, all, admitted);
        Assert.Equal(d.Id, delay?.Waiter.Id);
        Assert.InRange((delay!.StartUtc - DateTime.UtcNow).TotalMinutes, 18, 21);
        // beside a run taken to stay for ever, 6 cores never come free
        Assert.Null(delay.WouldStartUtc);
    }

    [Fact]
    public void StartNow_OfARunThatFitsBeside_OrPastNobodyProtected_DelaysNothing()
    {
        var (_, _, all, admitted) = Line(20);
        var small = Rec("small0000001", 2, 1, wall: 300);
        Assert.Null(Delayed(small, [.. all, small], admitted));
        var (_, later, young, _) = Line(3);
        Assert.Null(Delayed(later, young, admitted));
    }

    /// <summary>A large run reserves as it joins (`promise-share`), so S6 protects it from its first minute and not from backfill-until on.</summary>
    [Fact]
    public void StartNow_ThatWouldDelayAYoungRunThatReserves_NamesIt()
    {
        var (d, later, all, admitted) = Line(3);
        Assert.Null(Delayed(later, all, admitted));
        d.Reserve = d.ReservedBySize = true;
        Assert.Equal(d.Id, Delayed(later, all, admitted)?.Waiter.Id);
        // a lapsed one is young again: nothing protects it before backfill-until
        d.ReservedUtc = DateTime.UtcNow - Admission.MaxReservationWait;
        Assert.Null(Delayed(later, all, admitted));
    }

    [Fact]
    public void StartNow_OfAHeldUpMergeShard_PassesRuns_ButNeverAnOlderProtectedOne()
    {
        var running = Rec("running00001", 5, 10, admitted: true, wall: 1800);
        var shard = CiHold("cihold000001", 4, 10);
        var younger = Rec("younger00001", 6, 5);
        Assert.Null(Delayed(shard, [running, shard, younger], [running]));
        // an older shard waits until the cores are free, or only never-ending work is left
        var olderShard = CiHold("cihold000002", 6, 25);
        Assert.Equal(olderShard.Id, Delayed(shard, [running, shard, olderShard], [running])?.Waiter.Id);
        // an older run is delayed by a slot, not by the budget: the starvation rule starts it beside a hold past the budget, never past a slot
        var older = Rec("older0000001", 6, 25);
        Assert.Null(Delayed(shard, [running, shard, older], [running]));
        (older.AdmittedSlots, shard.AdmittedSlots) = (1, 1);
        Assert.Equal(older.Id, Delayed(shard, [running, shard, older], [running], Eight with { Slots = 1 })?.Waiter.Id);
    }

    [Fact]
    public void StartNow_OfAnAdmittedRunsOwnWork_NeedsTmansProof_NotAClaim()
    {
        var (d, later, all, admitted) = Line(20);
        (later.WithinRun, later.OuterId) = (admitted[0].Id, admitted[0].Id);
        Assert.Equal(d.Id, Delayed(later, all, admitted)?.Waiter.Id);
        later.ProvenWithin = admitted[0].Id;
        Assert.Null(Delayed(later, all, admitted));
        later.ProvenWithin = "gone00000001";
        Assert.Equal(d.Id, Delayed(later, all, admitted)?.Waiter.Id);
    }

    [UnixFact("reads process ancestry from /proc")]
    public void ARunIsProvenByItsProcess_NotByTheIdItCarries()
    {
        if (!OperatingSystem.IsLinux()) return;
        var parent = Rec("parent000001", 1, 1, admitted: true);
        Assert.Null(Nesting.ProvenOuter(null, [parent]));      // this process itself, not one below it
        parent.Pid = ProcUtil.ParentOf(Environment.ProcessId)!.Value;
        Assert.Null(Nesting.ProvenOuter(null, [parent]));      // the pid matches and the start does not
        Assert.Equal(parent.Id, Nesting.ProvenOuter($"tman-{parent.Id}.scope", [parent]));
    }

    [UnixFact("identifies runners through /proc and ps")]
    public void TheLimit_RecordsWhatItWouldRefuse_AndRefusesNothing()
    {
        var (d, later, all, _) = Line(20);
        (later.StartNowUtc, later.StartNowBy) = (DateTime.UtcNow, "agent: a reason");
        // room beside the running 5 cores for the asked run now, and too little for both once those end
        (d.AdmittedCores, later.AdmittedCores) = (7, 2);
        Admission.MeasureHost = () => new Host.Usage(0.5, 2000);
        foreach (var r in all) Store.Save(r);
        PressureState.Write(new PressureState { AtUtc = DateTime.UtcNow, Busy = [new(DateTime.UtcNow.AddSeconds(-80), 0), new(DateTime.UtcNow, 0)] });
        Arbiter.Pass("q", null, TimeSpan.FromSeconds(2));
        Assert.NotNull(Store.Load(later.Id)!.AdmittedUtc);
        var log = File.ReadLines(Path.Combine(_home.Path, Measured.LogName)).Single(l => l.Contains("start-now-would-refuse"));
        Assert.Contains($"\"delays\":\"{d.Id}\"", log);
        Assert.NotNull(Store.Load(d.Id)!.CutoffSeconds);
    }

    [UnixFact("identifies runners through /proc and ps")]
    public void ARunPastTheCutoff_Starts_AndTheLogNamesWhomItPassed()
    {
        var (d, later, all, _) = Line(20);
        d.CutoffSeconds = 60;
        foreach (var r in all) Store.Save(r);
        Quiet();
        Arbiter.Pass("q", null, TimeSpan.FromSeconds(2));
        Assert.NotNull(Store.Load(later.Id)!.AdmittedUtc);
        var log = Lines("pass-would-wait").Single();
        Assert.Contains("\"limits\":\"cutoff\"", log);
        Assert.Contains($"\"behind\":\"{d.Id}\"", log);
        Assert.Contains($"\"run\":\"{later.Id}\"", log);
    }

    [UnixFact("identifies runners through /proc and ps")]
    public void ADrainerThatStarts_RecordsHowLateItIs()
    {
        var (d, _, _, _) = Line(20);
        (d.CutoffSeconds, d.ProjectedStartUtc) = (15 * 60, DateTime.UtcNow.AddMinutes(-10));
        Store.Save(d);
        Quiet();
        Arbiter.Pass("q", null, TimeSpan.FromSeconds(2));
        var log = JsonNode.Parse(Lines("drainer-started").Single())!;
        Assert.Equal(d.Id, (string?)log["run"]);
        Assert.InRange((double)log["lateSeconds"]!, 600, 660);
        Assert.InRange((double)log["pastCutoffSeconds"]!, 300, 360);
        Assert.InRange((double)log["waitedSeconds"]!, 1200, 1260);
    }

    [UnixFact("identifies runners through /proc and ps")]
    public void TheQueueReport_WhereACiHoldDrainsForRuns_KeepsThePlaceOfOneThatStartsPastTheCores()
    {
        var container = Rec("container001", 6, 300, admitted: true);
        container.Hold = true;
        container.Labels = new() { ["kind"] = "container" };
        Quiet();
        QueueReport.Snapshot Report(params RunRecord[] line) => Admission.Under(Admission.PassLimits.Drain, () =>
            QueueReport.Take(Config.Queue("q"), [container, .. line], 1, 256, DateTime.UtcNow, surface: Capacity.Compute(null, null)));
        Assert.True(Report().AdmitsProbe, "nothing fits here at all, so the case shows nothing");
        var hold = CiHold("cihold000001", 4, 40);
        var report = Report(hold);
        Assert.False(report.AdmitsProbe, "a run queued now would take the start the hold waits for");
        Assert.Equal(hold.Id, report.DrainingFor?.Run.Id);
        report = Report(CiHold("cihold000002", 4, 40, memMb: 15_000));
        Assert.True(report.AdmitsProbe, "a hold whose memory is not free kept a run waiting");
        Assert.Null(report.DrainingFor);
    }

    static void Quiet()
    {
        Admission.MeasureHost = () => new Host.Usage(0.5, 2000);
        PressureState.Write(new PressureState { AtUtc = DateTime.UtcNow, Busy = [new(DateTime.UtcNow.AddSeconds(-80), 0), new(DateTime.UtcNow, 0)] });
    }

    List<string> Lines(string what) => File.ReadLines(Path.Combine(_home.Path, Measured.LogName)).Where(l => l.Contains(what)).ToList();
}
