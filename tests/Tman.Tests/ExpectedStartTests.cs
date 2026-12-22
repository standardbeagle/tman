using Tman;
using Xunit;

namespace Tman.Tests;

/// <summary>When a run is expected to start on this machine (Measured.ExpectedStart): what a scheduler compares machines by.</summary>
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

    static double? Minutes(Measured.Room room, RunRecord run, RunRecord[] waiting, params RunRecord[] admitted) =>
        Measured.ExpectedStart(room, run, waiting, admitted, new NamedQueue("q", 32, 65536, TimeSpan.FromHours(8), 1, 1024), Now) is { } at ? (at - Now).TotalMinutes : null;

    [Fact]
    public void ARunThatFitsNowStartsNow() => Assert.Equal(0, Minutes(Room(4, 4096), Run("r", 4, 4096), []));

    [Fact]
    public void ElseWhenTheRunInItsWayHasTakenItsP90() =>
        Assert.Equal(6, Minutes(Room(0, 0), Run("r", 4, 4096), [], Run("a", 4, 4096, p90Minutes: 10, admittedMinutes: 4)));

    [Fact]
    public void ARunPastItsP90IsExpectedToTakeItsAgeAgain() =>
        Assert.Equal(15, Minutes(Room(0, 0), Run("r", 4, 4096), [], Run("a", 4, 4096, p90Minutes: 10, admittedMinutes: 15)));

    [Fact]
    public void TheOtherWaitersTakeTheRoomFirst()
    {
        var run = Run("r", 4, 4096);
        Assert.Equal(20, Minutes(Room(4, 4096), run, [Run("w", 4, 4096, p90Minutes: 20), run]));
        Assert.Null(Minutes(Room(4, 4096), run, [Run("unknown", 4, 4096), run]));
    }

    [Fact]
    public void NothingIsSaidOfAClosedRoomOrOneAHoldFills()
    {
        Assert.Null(Minutes(Room(0, 0), Run("r", 4, 4096), [], Run("h", 4, 4096, p90Minutes: 1, admittedMinutes: 4, hold: true)));
        var closed = Room(8, 8192);
        closed.Closed = "jobs here are waiting on memory";
        Assert.Null(Minutes(closed, Run("r", 4, 4096), []));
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
