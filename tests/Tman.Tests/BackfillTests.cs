using Tman;
using Xunit;

namespace Tman.Tests;

/// <summary>Who may pass a waiter past backfill-until (Admission.KeepsTheHeadsStart; model tests/Statewalk/models/backfill.kdl).</summary>
[Collection("cwd")] // reads Admission.StarvationBound, which tests of that collection change
public class BackfillTests
{
    static readonly NamedQueue Box = new("q", 16, 24 * 1024, TimeSpan.FromHours(8), 1, 1024);
    static DateTime Now => Clock.UtcNow;

    static RunRecord Run(string id, double cores, long memMb, double waitedMinutes = 0, double? admittedMinutes = null, double medianSeconds = 0, double wallSeconds = 0) => new()
    {
        Id = id, Command = "x", Args = [], Queue = "q", RunnerPid = Environment.ProcessId, AdmittedCores = cores, AdmittedMemMb = memMb,
        QueuedUtc = Now.AddMinutes(-(admittedMinutes ?? waitedMinutes)), AdmittedUtc = admittedMinutes is { } a ? Now.AddMinutes(-a) : null,
        State = admittedMinutes is null ? RunState.Queued : RunState.Running,
        Prediction = medianSeconds > 0 || wallSeconds > 0 ? new History.Prediction { MemMb = memMb, Cores = cores, MedianWallSeconds = medianSeconds, WallSeconds = wallSeconds } : null,
    };

    // the clock moves between building a run and asking when it ends: a few ticks apart is the same moment
    static void Near(DateTime expected, DateTime? actual) =>
        Assert.True(actual is { } a && Math.Abs((a - expected).TotalSeconds) < 1, $"expected {expected:O}, got {actual:O}");

    static bool Starts(RunRecord who, RunRecord head, params RunRecord[] admitted) =>
        Admission.Admits(who, Box, Admission.CostOf(who), false, [.. admitted, head, who], [.. admitted], null);

    [Fact]
    public void ARunThatFitsBesideTheHeadPassesItHoweverLongItRuns()
    {
        var running = Run("a", 4, 14 * 1024, admittedMinutes: 8, medianSeconds: 600, wallSeconds: 900);
        var head = Run("h", 4, 16 * 1024, waitedMinutes: 20);
        Assert.False(Starts(head, head, running));
        Assert.True(Starts(Run("long", 4, 8 * 1024), head, running), "head and passer fit together once the running one has ended");
        Assert.False(Starts(Run("wide", 4, 9 * 1024), head, running), "beside it the head would not fit");
        Assert.False(Starts(Run("cores", 12.5, 1024), head, running), "nor for cores");
    }

    [Fact]
    public void NobodyPassesAHeadWhoseStartCannotBeProjected()
    {
        var hold = Run("a", 4, 14 * 1024, admittedMinutes: 8);           // a hold that is not a CI job's: it stays
        hold.Hold = true;
        var head = Run("h", 4, 16 * 1024, waitedMinutes: 20);
        Assert.False(Starts(Run("small", 1, 512), head, hold));
    }

    // build3, 2026-12-20: 20 runs waited behind a 10 GB run, 28 cores idle, because a 4 GB run of no history stood in its way
    [Fact]
    public void ARunOfNoHistoryIsExpectedToTakeItsAgeAgain()
    {
        var running = Run("a", 4, 14 * 1024, admittedMinutes: 8);
        Near(Now.AddMinutes(8), Admission.PredictedEnd(running, Now));
        var head = Run("h", 4, 16 * 1024, waitedMinutes: 20);
        Assert.True(Starts(Run("small", 1, 512), head, running), "beside the head once the running one has ended");
        Assert.False(Starts(Run("wide", 4, 9 * 1024), head, running), "a passer that would keep the head out still waits");
        Near(Now.AddMinutes(2), Admission.PredictedEnd(Run("young", 1, 512, admittedMinutes: 0.5), Now));
    }

    // the hub, 2026-12-21: a 0.05-core status service waited 17 minutes behind a 1-core publish that had waited 37, past backfill-until,
    // because a 1-core server of no history, admitted 35 hours before, had no predicted end and so neither had the head's start
    [Fact]
    public void ATinyServicePassesAHeadWaitingOnARunOfNoHistory_WhenTheyFitTogetherOnceItEnds()
    {
        var hub = new NamedQueue("q", 2, 24 * 1024, TimeSpan.FromHours(8), 1, 1024);
        var holds = Enumerable.Range(0, 6).Select(i => { var h = Run("hold" + i, 0.1, 768, admittedMinutes: 600); h.Hold = h.HeldRunning = true; return h; }).ToList();
        var server = Run("server", 1, 1024, admittedMinutes: 35 * 60);
        var head = Run("publish", 1, 1024, waitedMinutes: 37);
        var status = Run("status", 0.05, 219, waitedMinutes: 17);
        status.Service = true;
        RunRecord[] admitted = [.. holds, server];
        bool StartsHere(RunRecord who) => Admission.Admits(who, hub, Admission.CostOf(who), false, [.. admitted, head, status], [.. admitted], null);
        Assert.False(StartsHere(head), "0.4 cores are free and the head needs 1");
        Assert.True(StartsHere(status), "the head starts when the server ends, the status service beside it or not");
        try
        {
            Admission.UnknownTakesItsAge = false;   // the rule before 0.28: the server never ends, the head's start is unknown
            Assert.False(StartsHere(status));
        }
        finally { Admission.UnknownTakesItsAge = true; }
    }

    [Fact]
    public void AServiceNeverPassesADrainerOnTheLengthOfItsEarlierRuns()
    {
        var running = Run("a", 4, 14 * 1024, admittedMinutes: 8, medianSeconds: 600, wallSeconds: 900);
        var head = Run("h", 4, 16 * 1024, waitedMinutes: 20);
        var wide = Run("wide", 2, 9 * 1024, medianSeconds: 40, wallSeconds: 48);
        Assert.True(Starts(wide, head, running), "a run of 48 seconds is over before the head can start");
        wide.Service = true;
        Assert.False(Starts(wide, head, running), "a service whose earlier runs took 48 seconds stays, and the head does not fit beside it");
        var small = Run("small", 2, 8 * 1024, medianSeconds: 40, wallSeconds: 48);
        small.Service = true;
        Assert.True(Starts(small, head, running), "beside this one it does");
    }

    // a waiter younger than backfill-until is passed unless the newcomer is projected to be in its way when it could start
    [Fact]
    public void AServicePassesNoYoungWaiterItWouldDelay()
    {
        var running = Run("a", 4, 14 * 1024, admittedMinutes: 8, medianSeconds: 600, wallSeconds: 900);
        var head = Run("h", 4, 16 * 1024, waitedMinutes: 3);
        var wide = Run("wide", 2, 9 * 1024, medianSeconds: 40, wallSeconds: 48);
        Assert.True(Starts(wide, head, running));
        wide.Service = true;
        Assert.False(Starts(wide, head, running), "9 GB for good would keep the head out when the running one has ended");
        wide.Prediction = null;
        Assert.False(Starts(wide, head, running), "nor on its first start, with no history");
        var small = Run("small", 2, 8 * 1024, medianSeconds: 40, wallSeconds: 48);
        small.Service = true;
        Assert.True(Starts(small, head, running), "beside this one it starts as soon");
        small.Service = false;
        small.Prediction!.WallSeconds = 3600;
        Assert.False(Starts(small, head, running), "a run whose history says it is still running then is refused as before");
    }

    [Fact]
    public void AServiceDelaysNoYoungWaiterByTheMeasuredRoomEither()
    {
        var running = Run("a", 4, 14 * 1024, admittedMinutes: 8, medianSeconds: 600, wallSeconds: 900);
        var head = Run("h", 4, 16 * 1024, waitedMinutes: 3);
        var service = Run("svc", 2, 8 * 1024);
        service.Service = true;
        bool Judge(Func<RunRecord, RunRecord?, DateTime?> start) =>
            Admission.Admits(service, Box, Admission.CostOf(service), false, [running, head, service], [running], null, null, start);
        var soon = Now.AddMinutes(1);
        Assert.True(Judge((_, _) => soon));
        Assert.False(Judge((_, beside) => beside is null ? soon : null), "by the measured room the head would start in a minute, but not beside it");
        running.Hold = true;   // it stays, so by the bookings the head has no start
        running.Prediction = null;
        Assert.False(Judge((_, beside) => beside is null ? soon : null), "a start by the measured room alone is kept as well");
        Assert.True(Judge((_, _) => null));
    }

    [Fact]
    public void AServiceTakesNoSlotAYoungWaiterCannotEverStartWithout()
    {
        var slots = Box with { Slots = 2 };
        var hold = Run("a", 4, 14 * 1024, admittedMinutes: 8);
        hold.Hold = true;
        var head = Run("h", 4, 16 * 1024, waitedMinutes: 3);
        var service = Run("svc", 2, 4 * 1024);
        service.Service = true;
        var soon = Now.AddMinutes(1);
        // with no projected start it starts past the budget once it has waited long enough, but only with both slots free
        foreach (var start in new DateTime?[] { null, soon })
        {
            bool Judge(int taken, int needs)
            {
                (service.AdmittedSlots, head.AdmittedSlots) = (taken, needs);
                return Admission.Admits(service, slots, Admission.CostOf(service), false, [hold, head, service], [hold], null, null, (_, _) => start);
            }
            Assert.False(Judge(1, 2));
            Assert.True(Judge(0, 2));
            Assert.True(Judge(1, 1), "a slot for each of them");
            hold.AdmittedSlots = 1;
            Assert.True(Judge(1, 2), "the hold keeps it out for good already");
            hold.AdmittedSlots = 0;
        }
    }

    [Fact]
    public void AServiceDelaysNoYoungWaiter_WhoeverDrainsTheQueueBehindIt()
    {
        var running = Run("a", 4, 14 * 1024, admittedMinutes: 8, medianSeconds: 600, wallSeconds: 900);
        var first = Run("h", 4, 16 * 1024, waitedMinutes: 3);
        var reserves = Run("r", 2, 11 * 1024, waitedMinutes: 2);
        reserves.Reserve = true;
        bool Judge(RunRecord who) => Admission.Admits(who, Box, Admission.CostOf(who), false, [running, first, reserves, who], [running], null);
        var wide = Run("wide", 2, 9 * 1024, medianSeconds: 40, wallSeconds: 48);
        Assert.True(Judge(wide), "a short run ends before either could start");
        wide.Service = true;
        Assert.False(Judge(wide), "it fits beside the reservation, not beside the first in line");
        var small = Run("small", 2, 8 * 1024);
        small.Service = true;
        Assert.True(Judge(small));
    }

    [Fact]
    public void AServicePassesAYoungWaiterThatHasNoProjectedStart()
    {
        var hold = Run("a", 4, 14 * 1024, admittedMinutes: 8);   // it stays, so nothing says when the head starts, and nothing can delay that
        hold.Hold = true;
        var head = Run("h", 4, 16 * 1024, waitedMinutes: 3);
        var service = Run("svc", 1, 512, medianSeconds: 40, wallSeconds: 48);
        service.Service = true;
        Assert.True(Starts(service, head, hold));
        Assert.True(Starts(service, head, hold, Run("c", 1, 1024, admittedMinutes: 8, medianSeconds: 600, wallSeconds: 900)), "nor does a run that ends make room for it");
    }

    [Fact]
    public void AServicePassesNoYoungWaiterThatCouldStartAtFewerCoresWithoutIt()
    {
        // at its 12 cores the head starts once both have ended, the service beside it or not; at 6 it starts in two minutes, but not beside 4 more
        var capping = Box with { CapsCpu = true };
        var soon = Run("a", 5, 1024, admittedMinutes: 8, medianSeconds: 600, wallSeconds: 900);
        var later = Run("b", 7, 1024, admittedMinutes: 8, medianSeconds: 1800, wallSeconds: 2400);
        var head = Run("h", 12, 4 * 1024, waitedMinutes: 3);
        var service = Run("svc", 4, 1024, medianSeconds: 40, wallSeconds: 48);
        service.Service = true;
        bool StartsOn(NamedQueue queue) => Admission.Admits(service, queue, Admission.CostOf(service), false, [soon, later, head, service], [soon, later], null);
        Assert.True(StartsOn(Box));
        Assert.False(StartsOn(capping));
        // beside a hold that stays it starts at 6 cores or not at all: that start is kept as well
        var hold = Run("hold", 6, 2 * 1024, admittedMinutes: 8);
        hold.Hold = true;
        bool StartsBesideTheHold(double cores)
        {
            service.AdmittedCores = cores;
            return Admission.Admits(service, capping, Admission.CostOf(service), false, [hold, soon, head, service], [hold, soon], null);
        }
        Assert.False(StartsBesideTheHold(5));
        Assert.True(StartsBesideTheHold(4));
    }

    [Fact]
    public void ARunPastItsP90IsExpectedToTakeItsAgeAgain() =>
        Near(Now.AddMinutes(20), Admission.PredictedEnd(Run("late", 4, 1024, admittedMinutes: 20, medianSeconds: 300, wallSeconds: 600), Now));

    [Fact]
    public void ACiJobsHoldEndsAsItsJobHasAndOtherHoldsStay()
    {
        var ci = Run("ci", 2, 5 * 1024, admittedMinutes: 3);
        ci.Hold = true;
        Assert.Null(Admission.PredictedEnd(ci, Now));
        ci.Prediction = new History.Prediction { Source = "job", MemMb = 4096, WallSeconds = 900, MedianWallSeconds = 600 };
        Near(Now.AddMinutes(7), Admission.PredictedEnd(ci, Now));
        Assert.True(Admission.Projected(ci));
        var service = Run("svc", 1, 512, admittedMinutes: 3);
        service.Service = true;
        Assert.False(Admission.Projected(service));
    }

    [Fact]
    public void ARunWithNoEndInNobodysWayHoldsNobody()
    {
        // the head fits once the predicted run has ended, whatever the other does
        var head = Run("h", 4, 16 * 1024, waitedMinutes: 20);
        var known = Run("a", 4, 12 * 1024, admittedMinutes: 8, medianSeconds: 600, wallSeconds: 900);
        var endless = Run("b", 2, 2 * 1024, admittedMinutes: 8);
        Assert.True(Starts(Run("small", 2, 4 * 1024), head, known, endless));
        Assert.False(Starts(Run("wide", 2, 7 * 1024), head, known, endless));
    }

    [Fact]
    public void AfterOnePassesTheNextIsJudgedBesideIt()
    {
        var running = Run("a", 4, 10 * 1024, admittedMinutes: 8, medianSeconds: 600, wallSeconds: 900);
        var head = Run("h", 4, 16 * 1024, waitedMinutes: 20);
        var first = Run("p1", 2, 5 * 1024);
        Assert.True(Starts(first, head, running));
        first.AdmittedUtc = Now; first.State = RunState.Running;
        Assert.False(Starts(Run("p2", 2, 5 * 1024), head, running, first), "the two together would keep the head out");
        Assert.True(Starts(Run("p3", 2, 3 * 1024), head, running, first) , "what is left beside the head and the first");
    }

    [Fact]
    public void WhereTheHeadWouldStartSoonerByTheMeasuredRoomThePasserIsJudgedByThat()
    {
        var running = Run("a", 4, 14 * 1024, admittedMinutes: 8, medianSeconds: 600, wallSeconds: 900);
        var head = Run("h", 4, 16 * 1024, waitedMinutes: 20);
        var passer = Run("p", 4, 8 * 1024);
        bool Judge(Func<RunRecord, RunRecord?, DateTime?> start) =>
            Admission.Admits(passer, Box, Admission.CostOf(passer), false, [running, head, passer], [running], null, null, start);
        var soon = Now.AddMinutes(1);
        Assert.False(Judge((_, beside) => beside is null ? soon : null), "it would move the head from one minute to the bookings' eight");
        Assert.True(Judge((_, _) => soon));
    }

    [Fact]
    public void APasserThatTakesTheSlotTheHeadNeedsIsHeldWhateverTheMeasuredRoomSays()
    {
        var slots = Box with { Slots = 2 };
        RunRecord With(RunRecord r, int n) { r.AdmittedSlots = n; return r; }
        var running = With(Run("a", 4, 14 * 1024, admittedMinutes: 8, medianSeconds: 600, wallSeconds: 900), 1);
        var head = With(Run("h", 4, 16 * 1024, waitedMinutes: 20), 2);
        var soon = Now;
        bool Judge(RunRecord p) => Admission.Admits(p, slots, Admission.CostOf(p), false, [running, head, p], [running], null, null, (_, _) => soon);
        Assert.False(Judge(With(Run("takes", 1, 1024), 1)));
        Assert.True(Judge(With(Run("none", 1, 1024), 0)));
    }

    [Fact]
    public void ALaterPasserIsNotLetInOnRoomAnEarlierOneIsOnlyExpectedToFree()
    {
        var running = Run("a", 4, 10 * 1024, admittedMinutes: 8, medianSeconds: 600, wallSeconds: 900);
        var head = Run("h", 4, 16 * 1024, waitedMinutes: 20);
        // passed the head a minute ago, and its history says it ends before the running one does
        var first = Run("p1", 2, 5 * 1024, admittedMinutes: 1, medianSeconds: 70, wallSeconds: 90);
        Assert.False(Starts(Run("p2", 2, 5 * 1024), head, running, first), "if the first overruns, the two keep the head out");
        Assert.True(Starts(Run("p3", 2, 3 * 1024), head, running, first));
        // the same run admitted before the head had waited that long is no passer: its end is believed
        Assert.True(Starts(Run("p2", 2, 5 * 1024), head, running, Run("b", 2, 5 * 1024, admittedMinutes: 8, medianSeconds: 500, wallSeconds: 520)));
    }

    [Fact]
    public void APasserMayMoveNeitherProjectionOfTheHeadsStart()
    {
        var running = Run("a", 4, 14 * 1024, admittedMinutes: 8, medianSeconds: 600, wallSeconds: 900);
        var head = Run("h", 4, 16 * 1024, waitedMinutes: 20);
        bool Judge(RunRecord p, DateTime? measured) =>
            Admission.Admits(p, Box, Admission.CostOf(p), false, [running, head, p], [running], null, null, (_, _) => measured);
        var soon = Now.AddSeconds(30);
        // by the bookings 9 GB beside the head is too much: should the measured room close, the head would have lost its place
        Assert.False(Judge(Run("wide", 4, 9 * 1024), soon));
        Assert.True(Judge(Run("fits", 4, 8 * 1024), soon));
        Assert.True(Judge(Run("fits", 4, 8 * 1024), null), "a closed measured room leaves the bookings");
    }
}
