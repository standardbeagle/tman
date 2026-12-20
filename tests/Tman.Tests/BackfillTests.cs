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
        var running = Run("a", 4, 14 * 1024, admittedMinutes: 8);       // no history: no end
        var head = Run("h", 4, 16 * 1024, waitedMinutes: 20);
        Assert.False(Starts(Run("small", 1, 512), head, running));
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
