using System.Text.Json;
using Tman;
using Xunit;

namespace Tman.Tests;

/// <summary>When a run is expected to start on this machine (Measured.ExpectedStart): what a scheduler compares machines by.</summary>
[Collection("cwd")]
public class ExpectedStartTests
{
    static readonly DateTime Now = new(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc);

    static Measured.Room Room(double cores, long memMb) => new() { FreeCores = cores, FreeMemMb = memMb };

    static RunRecord Run(string id, double cores, long memMb, double p90Minutes = 0, double? admittedMinutes = null, bool hold = false) => new()
    {
        Id = id, Command = "x", Args = [], Queue = "q", AdmittedCores = cores, AdmittedMemMb = memMb, Hold = hold, QueuedUtc = Now,
        AdmittedUtc = admittedMinutes is { } a ? Now.AddMinutes(-a) : null, CurrentCores = cores, CurrentMemMb = memMb,
        State = admittedMinutes is null ? RunState.Queued : RunState.Running,
        Prediction = p90Minutes > 0 ? new History.Prediction { MemMb = memMb, Cores = cores, MedianWallSeconds = p90Minutes * 30, WallSeconds = p90Minutes * 60 } : null,
    };

    static double? Minutes(Measured.Room room, RunRecord run, RunRecord[] ahead, params RunRecord[] admitted) =>
        Measured.ExpectedStart(room, run, ahead, admitted, new NamedQueue("q", 32, 65536, TimeSpan.FromHours(8), 1, 1024), Now) is { } at ? (at - Now).TotalMinutes : null;

    [Fact]
    public void ARunThatFitsNowStartsNow() => Assert.Equal(0, Minutes(Room(4, 4096), Run("r", 4, 4096), []));

    [Fact]
    public void ElseWhenTheRunInItsWayHasTakenItsP90() =>
        Assert.Equal(6, Minutes(Room(0, 0), Run("r", 4, 4096), [], Run("a", 4, 4096, p90Minutes: 10, admittedMinutes: 4)));

    [Fact]
    public void ARunPastItsP90IsExpectedToTakeItsAgeAgain() =>
        Assert.Equal(15, Minutes(Room(0, 0), Run("r", 4, 4096), [], Run("a", 4, 4096, p90Minutes: 10, admittedMinutes: 15)));

    [Fact]
    public void TheWaitersAheadTakeTheRoomFirst() =>
        Assert.Equal(20, Minutes(Room(4, 4096), Run("r", 4, 4096), [Run("w", 4, 4096, p90Minutes: 20)]));

    [Fact]
    public void AWaiterAheadOfUnknownLengthEndsAfterAFewMinutes_OneThatStaysDoesNot()
    {
        var run = Run("r", 4, 4096);
        Assert.Equal(Measured.UnknownWaiterTakes.TotalMinutes, Minutes(Room(4, 4096), run, [Run("unknown", 4, 4096)]));
        Assert.Null(Minutes(Room(4, 4096), run, [Run("hold", 4, 4096, hold: true)]));
        var service = Run("service", 4, 4096, p90Minutes: 20);
        service.Service = true;
        Assert.Null(Minutes(Room(4, 4096), run, [service]));
    }

    /// <summary>
    /// 2 January 2027: 46 runs waited on 7 cores, and the last was told the same start as the first, for all ahead of it were taken to run at once. Runs went
    /// on joining that line while other machines were nearer to a start.
    /// </summary>
    [Fact]
    public void ALineStartsInTurn_NotAllAtOnce()
    {
        RunRecord[] Line(int n) => [.. Enumerable.Range(0, n).Select(i => Run($"w{i}", 4, 1024, p90Minutes: 10))];
        var run = Run("r", 4, 1024);
        Assert.Equal(0, Minutes(Room(8, 8192), run, Line(1)));
        Assert.Equal(10, Minutes(Room(8, 8192), run, Line(2)));
        Assert.Equal(10, Minutes(Room(8, 8192), run, Line(3)));
        Assert.Equal(20, Minutes(Room(8, 8192), run, Line(4)));
        Assert.Equal(230, Minutes(Room(8, 8192), run, Line(46)));
        // memory makes them take turns as well, and a small run does not start before the one ahead of it
        Assert.Equal(20, Minutes(Room(32, 1024), run, Line(2)));
        Assert.Equal(10, Minutes(Room(8, 8192), Run("small", 2, 512), [Run("a", 6, 1024, p90Minutes: 10), Run("b", 6, 1024, p90Minutes: 10)]));
    }

    /// <summary>One ahead that nothing here ever makes room for holds its share and no more: the line behind it is still told a time.</summary>
    [Fact]
    public void OneThatNeverFits_KeepsNoTurn()
    {
        Assert.Equal(10, Minutes(Room(8, 8192), Run("r", 4, 1024), [Run("huge", 40, 1024, p90Minutes: 10), Run("w", 4, 1024, p90Minutes: 5)]));
    }

    /// <summary>The report counts only those ahead: a run is not said to wait for one that joined after it.</summary>
    [Fact]
    public void TheReportCountsNoWaiterBehind()
    {
        var queue = new NamedQueue("q", 32, 65536, TimeSpan.FromHours(8), 1, 1024);
        var snap = QueueReport.Take(queue, [], null, null, Now) with
        {
            Room = Room(4, 4096),
            Waiting = [Run("first", 4, 4096, p90Minutes: 10), Run("second", 4, 4096, p90Minutes: 30), Run("third", 4, 4096, p90Minutes: 1)],
        };
        using var json = JsonDocument.Parse(QueueReport.Json([snap], new Dictionary<string, string>(), Now));
        var starts = json.RootElement.GetProperty("queues")[0].GetProperty("waiting").EnumerateArray()
            .Select(w => w.GetProperty("expectedStartInSeconds").GetDouble() / 60);
        Assert.Equal([0, 10, 40], starts);      // the third after the second, which starts when the first ends
    }

    [Fact]
    public void NothingIsSaidOfAClosedRoomOrOneAHoldFills()
    {
        Assert.Null(Minutes(Room(0, 0), Run("r", 4, 4096), [], Run("h", 4, 4096, p90Minutes: 1, admittedMinutes: 4, hold: true)));
        var closed = Room(8, 8192);
        closed.Closed = "jobs here are waiting on memory";
        Assert.Null(Minutes(closed, Run("r", 4, 4096), []));
    }

    /// <summary>
    /// A WSL runner said "starts now" of runs that waited 50 minutes for Windows' memory (2026-12-31), and a scheduler sent it more. Past the bookings such a
    /// run has no start while the machine's own memory does not hold it, whatever this kernel's room says; by the bookings it starts as it does.
    /// </summary>
    [Fact]
    public void ARunTheMachinesMemoryDoesNotHold_IsExpectedOnceTheBookingsLetItIn()
    {
        var queue = new NamedQueue("q", 32, 8192, TimeSpan.FromHours(8), 1, 1024);
        var running = Run("a", 6, 6144, p90Minutes: 10, admittedMinutes: 4);
        double? At(bool holds, params RunRecord[] admitted) =>
            Measured.ExpectedStart(Room(32, 65536), Run("r", 4, 4096), [], admitted, queue, Now, (_, _) => holds) is { } at ? (at - Now).TotalMinutes : null;
        Assert.Equal(0, At(true, running));
        Assert.Equal(6, At(false, running));
        Assert.Equal(0, At(false));                        // it books what there is
        var stays = Run("h", 6, 6144, admittedMinutes: 4, hold: true);
        Assert.Null(At(false, stays));
        Assert.Null(Measured.ExpectedStart(Room(32, 65536), Run("r", 4, 4096), [], [stays], queue, Now, out var why, (_, _) => false));
        Assert.Contains("this machine's memory does not hold it", why);
    }

    [Fact]
    public void TheWaitersAhead_TakeTheMachinesMemoryFirst()
    {
        var asked = new List<(long, long)>();
        Measured.ExpectedStart(Room(32, 65536), Run("r", 4, 4096), [Run("w1", 1, 1000), Run("w2", 1, 500)], [], new NamedQueue("q", 32, 65536, TimeSpan.FromHours(8), 1, 1024), Now,
            (c, before) => { asked.Add((c.MemMb, before)); return true; });
        Assert.Equal([(1000, 0), (500, 1000), (4096, 1500)], asked);
    }

    static string? Unknown(Measured.Room room, RunRecord[] ahead, params RunRecord[] admitted)
    {
        var at = Measured.ExpectedStart(room, Run("r", 4, 4096), ahead, admitted, new NamedQueue("q", 32, 65536, TimeSpan.FromHours(8), 1, 1024), Now, out var unknown);
        Assert.Equal(at is null, unknown is not null);
        return unknown;
    }

    [Fact]
    public void WithoutATimeItSaysWhatStandsInTheWay()
    {
        var hold = Run("h", 4, 4096, admittedMinutes: 4, hold: true);
        var service = Run("s", 4, 4096);
        service.Service = true;
        // a run that ends is in nobody's way for good, so it is not named
        Assert.Equal("no known end: hold h", Unknown(Room(0, 0), [], hold, Run("a", 1, 512, p90Minutes: 10, admittedMinutes: 4)));
        Assert.Equal("no known end: waiting service s", Unknown(Room(4, 4096), [service]));
        Assert.Contains("load that is no run of tman's", Unknown(Room(0, 0), [], Run("small", 1, 512, admittedMinutes: 4, hold: true)));
        Assert.Contains("load that is no run of tman's", Unknown(Room(0, 0), []));
        var closed = Room(8, 8192);
        closed.Closed = "jobs here are waiting on memory";
        Assert.Contains(closed.Closed, Unknown(closed, []));
        Assert.Null(Unknown(Room(4, 4096), []));
        Assert.Null(Unknown(Room(0, 0), [], Run("a", 4, 4096, p90Minutes: 10, admittedMinutes: 4)));
    }

    [Fact]
    public void TheReportSaysItForTheProbeAndEachWaiter()
    {
        var queue = new NamedQueue("q", 32, 65536, TimeSpan.FromHours(8), 1, 1024);
        var snap = QueueReport.Take(queue, [], null, null, Now) with
        {
            Room = Room(4, 4096), Waiting = [Run("hold", 4, 4096, hold: true), Run("second", 4, 4096)], ProbeStart = null, ProbeStartUnknown = "why",
        };
        using var json = JsonDocument.Parse(QueueReport.Json([snap], new Dictionary<string, string>(), Now));
        var q = json.RootElement.GetProperty("queues")[0];
        Assert.Equal("why", q.GetProperty("probe").GetProperty("expectedStartUnknown").GetString());
        Assert.Equal([null, "no known end: waiting hold hold"],
            q.GetProperty("waiting").EnumerateArray().Select(w => w.GetProperty("expectedStartUnknown").GetString()));
    }

    [Fact]
    public void ACiJobsHoldEndsAsItsJobHasLasted()
    {
        var hold = Run("ci", 4, 4096, admittedMinutes: 4, hold: true);
        hold.Prediction = new History.Prediction { Source = "job", MemMb = 4096, MedianWallSeconds = 300, WallSeconds = 600 };
        Assert.Equal(6, Minutes(Room(0, 0), Run("r", 4, 4096), [], hold));
    }

    [Fact]
    public void ACappedRunInTheWay_EndsByItsStretchedP90()
    {
        // predicted at 4 cores, held to 2 and no curve: its 10-minute p90 stretches to 20, so 4 in, it has 16 to go
        var capped = Run("a", 2, 4096, p90Minutes: 10, admittedMinutes: 4);
        capped.Prediction!.Cores = 4;
        (capped.CappedFromCores, capped.CappedAtCores) = (4, 2);
        Assert.Equal(16, Minutes(Room(0, 0), Run("r", 2, 4096), [], capped));
    }
}
