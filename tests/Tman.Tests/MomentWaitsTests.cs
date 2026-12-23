using Tman;
using Tman.Replay;
using Xunit;

namespace Tman.Tests;

/// <summary>
/// What `tman-replay moment` says about waiting. It once counted a run cancelled while it waited as waiting to the end of the window under the
/// rule that never started it, which made the other rule look better by up to the length of the window.
/// </summary>
public sealed class MomentWaitsTests
{
    static readonly DateTime From = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc), To = From.AddMinutes(90);

    static RunRecord Run(string id, double queued, double? admitted) => new()
    {
        Id = id, Command = "sh", Args = [], Group = "g", State = admitted is null ? RunState.Killed : RunState.Exited,
        QueuedUtc = From.AddMinutes(queued), AdmittedUtc = admitted is { } a ? From.AddMinutes(a) : null,
    };

    static Dictionary<string, DateTime> At(params (string Id, double Minute)[] starts) => starts.ToDictionary(s => s.Id, s => From.AddMinutes(s.Minute));

    // cancelled 10 minutes into the window after a wait of 15; one that started; one still waiting when the window ends
    static readonly RunRecord Cancelled = Run("cancelled", -5, null), Started = Run("started", 0, 20), Waiting = Run("waiting", 30, null);

    static MomentWaits Waits() => new([Cancelled, Started, Waiting],
        new Dictionary<string, DateTime> { ["cancelled"] = From.AddMinutes(10), ["started"] = From.AddMinutes(40), ["waiting"] = DateTime.MaxValue }, From, To);

    [Fact]
    public void ARunCancelledWhileItWaited_StopsWaitingWhenItWasCancelled()
    {
        var starts = At(("started", 20));
        Assert.Equal(From.AddMinutes(10), Waits().WaitEnd(starts, Cancelled));
        Assert.Equal(10 + 20 + 60, Waits().Total(starts), 6);
        Assert.Equal(60, Waits().Longest(starts), 6); // the one still waiting, not the cancelled one's 95 to the end of the window
    }

    [Fact]
    public void ARunCancelledWhileItWaited_IsNeverAFirstWaiterThatStarted()
    {
        var c = Waits().Compare(At(("started", 20)), At(("started", 25)), _ => true);
        Assert.Equal(3, c.Runs);
        Assert.Equal([5], c.Shifts);
        Assert.Equal((0, 0, 2), (c.OnlyOld, c.OnlyNew, c.Neither));
        Assert.Equal(0, c.OthersMinutes, 6);
    }

    [Fact]
    public void ARunOnlyOneRuleStartedBeforeItsCancel_CountsToItsCancelUnderTheOther_AndIsNoShiftOfAStart()
    {
        var c = Waits().Compare(At(("started", 20)), At(("started", 20), ("cancelled", 4)), r => r.Id != "waiting");
        Assert.Equal([0], c.Shifts);
        Assert.Equal((0, 1, 0), (c.OnlyOld, c.OnlyNew, c.Neither));
        Assert.Equal(-6, c.OthersMinutes, 6); // not the 86 to the end of the window
    }

    [Fact]
    public void ARunThatReallyStartedAfterTheWindow_WaitedInItToItsEnd_AsInAReplay()
    {
        var late = Run("late", 80, 200);
        var waits = new MomentWaits([Started, late], new Dictionary<string, DateTime> { ["started"] = From.AddMinutes(40), ["late"] = From.AddMinutes(210) }, From, To);
        Assert.Equal(["started"], waits.Recorded().Keys);
        Assert.Equal(20 + 10, waits.Total(waits.Recorded()), 6); // not the 120 to its start
    }
}
