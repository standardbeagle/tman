using Tman;
using Tman.Replay;
using Xunit;

namespace Tman.Tests;

/// <summary>The replay judges recorded work by tman's own admission rules on a fake clock (tests/Tman.Replay).</summary>
[Collection("cwd")]
public sealed class ReplayTests
{
    static readonly DateTime T0 = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    static RunRecord Ran(string id, int queuedAt, int waited, int ran, double cores = 1, long mem = 1024, string? session = null, bool hold = false) => new()
    {
        Id = id, Command = "sh", Args = [], Group = "g", State = RunState.Exited, ExitCode = 0, Hold = hold, Detached = hold,
        Labels = session is null ? null : new SortedDictionary<string, string>(StringComparer.Ordinal) { ["session"] = session },
        QueuedUtc = T0.AddSeconds(queuedAt), AdmittedUtc = T0.AddSeconds(queuedAt + waited),
        StartedUtc = T0.AddSeconds(queuedAt), HeartbeatUtc = T0.AddSeconds(queuedAt + waited + ran),
        AdmittedCores = cores, AdmittedMemMb = mem,
    };

    static Dictionary<string, double> Waits(Line line, Func<RunRecord, (double, long)>? size = null) =>
        Simulator.Run(line, size).ToDictionary(w => w.Run.Id, w => w.Replayed.TotalSeconds);

    [Fact]
    public void ARunWaitsForTheRoomTheRulesGiveIt_AndASmallerBookingGivesItSooner()
    {
        var line = new Line("m", 4, 8192, [Ran("a", 0, 0, 100, mem: 6000), Ran("b", 10, 90, 50, mem: 6000), Ran("c", 20, 80, 10, mem: 2000)]);
        var w = Waits(line);
        Assert.Equal(0, w["a"]);
        Assert.Equal(90, w["b"]);
        Assert.Equal(0, w["c"]);       // it fits beside a, and b is no worse off
        Assert.Equal(0, Waits(line, r => (1, 3000))["b"]);
    }

    [Fact]
    public void AHoldOfRunningWorkTakesNoPlace_ButItsRoom()
    {
        var w = Waits(new Line("m", 4, 8192, [Ran("h", 0, 0, 100, mem: 6000, hold: true), Ran("a", 10, 1, 10, mem: 6000)]));
        Assert.Equal(["a"], w.Keys);
        Assert.Equal(90, w["a"]);
    }

    [Fact]
    public void PastTheStarvationBoundARunStartsBesideAHold_OnTheReplaysClock()
    {
        var w = Waits(new Line("m", 4, 8192, [Ran("h", 0, 0, 5000, mem: 6000, hold: true), Ran("a", 10, 1, 10, mem: 6000)]));
        Assert.Equal(Admission.StarvationBound.TotalSeconds, w["a"]);
    }

    [Fact]
    public void AnAgentsNextJobFollowsItsReplayedPredecessorByTheRecordedGap()
    {
        // recorded: a waited 500 s, and b came 5 s after it ended. Replayed, a starts at once, so b comes 500 s sooner
        var line = new Line("m", 4, 8192, [Ran("a", 0, 500, 100, session: "s"), Ran("b", 605, 0, 10, session: "s")]);
        var started = Simulator.Run(line).ToDictionary(w => w.Run.Id, w => (w.StartedUtc - T0).TotalSeconds);
        Assert.Equal(0, started["a"]);
        Assert.Equal(105, started["b"]);
    }

    [Fact]
    public void AWindowOpensWithWhatWasRunningThen()
    {
        var service = Ran("h", 0, 0, 1, mem: 6000, hold: true);
        service.State = RunState.Running;   // it had not ended when the records were read
        var w = Simulator.Run(new Line("m", 4, 8192, [service, Ran("old", 50, 0, 100, mem: 2000), Ran("gone", 10, 0, 5), Ran("a", 100, 1, 10, mem: 2000)]),
            from: T0.AddSeconds(90));
        Assert.Equal("a", Assert.Single(w).Run.Id);
        Assert.Equal(50, w[0].Replayed.TotalSeconds);   // until "old" ends
    }

    [Fact]
    public void AMeasuredReplay_StartsARunTheBookingsHeldBack_OnceTheRunAheadShowsWhatItNeeds()
    {
        // a booked 6000 of 8192 and was recorded to need 1000; b (6000) waited for it to end. Measured, b starts once a has run a minute
        var a = Ran("a", 0, 0, 600, mem: 6000);
        a.MemNeedMb = 1000;
        var b = Ran("b", 10, 590, 50, mem: 6000);
        var line = new Line("m", 8, 10240, [a, b]);
        Assert.Equal(590, Waits(new Line("m", 8, 8192, [a, b]))["b"]);
        var w = Simulator.Run(line with { MemMb = 10240 }, measured: 0.1).ToDictionary(x => x.Run.Id, x => x.Replayed.TotalSeconds);
        Assert.InRange(w["b"], 50, 90);   // at the first pass after a's first minute
        // a run whose need was never recorded is charged its booking all its life
        a.MemNeedMb = null;
        a.PeakMemMb = 0;
        Assert.Equal(590, Simulator.Run(line with { MemMb = 10240 }, measured: 0.1).Single(x => x.Run.Id == "b").Replayed.TotalSeconds);
    }

    [Fact]
    public void TheClockIsTheRealOneAgainAfterwards()
    {
        Simulator.Run(new Line("m", 4, 8192, [Ran("a", 0, 0, 1)]));
        Assert.True((DateTime.UtcNow - Clock.UtcNow).Duration() < TimeSpan.FromMinutes(1));
    }
}
