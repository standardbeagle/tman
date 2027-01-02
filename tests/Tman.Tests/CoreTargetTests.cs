using Xunit;

namespace Tman.Tests;

public class CoreTargetTests
{
    static readonly DateTime T0 = new(2027, 1, 2, 12, 0, 0, DateTimeKind.Utc);

    static double After(double seconds, double? lost, double expected, CoreTarget t, bool waiting = true, DateTime? from = null, double most = 1.5, int runs = 3)
    {
        for (var s = 5.0; s <= seconds; s += 5) t.See(lost is { } l ? new LostTime.Loss(l, runs) : null, waiting, expected, 32, most, (from ?? T0).AddSeconds(s));
        return t.Cores;
    }

    [Fact]
    public void ItGrowsInSteps_WhileRunsAreNotSlowedAndSomebodyWaits_UpToItsBound()
    {
        Assert.Equal(34, After(15, 0.02, 32, CoreTarget.At(32, T0)));
        Assert.Equal(36, After(30, 0.02, 34, CoreTarget.At(32, T0)));
        Assert.Equal(48, After(600, 0.02, 48, CoreTarget.At(32, T0)));
        Assert.Equal(32, After(600, 0.02, 32, CoreTarget.At(32, T0), waiting: false));
        Assert.Equal(32, After(600, 0.15, 32, CoreTarget.At(32, T0)));
        Assert.Equal(32, After(600, null, 32, CoreTarget.At(32, T0)));
    }

    [Fact]
    public void RoomNobodyHasFilled_IsNoReasonToGrow() => Assert.Equal(32, After(600, 0.02, 20, CoreTarget.At(32, T0)));

    [Fact]
    public void ItFallsAtOnceUnderWhatIsInUse_NeverUnderItsLeast_AndNotTwiceInTwoMinutes()
    {
        var t = CoreTarget.At(44, T0);
        Assert.Equal(0.85 * 40, After(5, 0.5, 40, t));
        Assert.Equal(0.85 * 40, After(110, 0.5, 36, t, from: T0.AddSeconds(5)));
        Assert.Equal(0.85 * 0.85 * 40, After(5, 0.5, 36, t, from: T0.AddSeconds(125)), 6);   // from the target, which is under what is in use by now
        Assert.Equal(24, After(5, 0.5, 10, CoreTarget.At(44, T0)));
        Assert.Equal(0.85 * 30, After(5, 0.5, 60, CoreTarget.At(30, T0)));   // work over the target is no reason to raise it
    }

    /// <summary>
    /// Whatever work is expected, from none to four times the machine: slowed runs lower a target that is not at its least, nothing raises it then,
    /// and it stays between its bounds.
    /// </summary>
    [Fact]
    public void ForAnyExpectedUse_SlowedRunsLowerTheTarget_AndItStaysWithinItsBounds()
    {
        for (var from = 24.0; from <= 48; from += 1.5)
            for (var expected = 0.0; expected <= 128; expected += 0.5)
                foreach (var lost in new[] { 0.0, 0.05, 0.1, 0.21, 0.5, 1 })
                {
                    var t = CoreTarget.At(from, T0);
                    t.See(new LostTime.Loss(lost, 3), waiting: true, expected, 32, 1.5, T0.AddSeconds(15));
                    Assert.InRange(t.Cores, 24, 48);
                    if (lost > CoreTarget.SlowedOver) Assert.True(from == 24 ? t.Cores == 24 : t.Cores < from, $"from {from}, {expected} expected, {lost} lost: {t.Cores}");
                }
    }

    /// <summary>2 January, 5:16 AM: 32 CPUs, target 48, over 57 cores of work expected, the median run stood still 30%, and the target stayed at 48.</summary>
    [Fact]
    public void WithMoreWorkThanTheTarget_ItStillFalls_StepByStepToItsLeast()
    {
        var t = CoreTarget.At(48, T0);
        Assert.Equal(0.85 * 48, After(5, 0.3, 60, t));
        Assert.Equal(0.85 * 0.85 * 48, After(5, 0.3, 60, t, from: T0.AddSeconds(125)), 6);
        Assert.Equal(24, After(600, 0.3, 60, t, from: T0.AddSeconds(250)));
    }

    [Fact]
    public void OneOrTwoRunsThatStandStill_AreNoWordOnTheMachine()
    {
        Assert.Equal(44, After(55, 0.6, 40, CoreTarget.At(44, T0), runs: 2));
        Assert.Equal(0.85 * 40, After(60, 0.6, 40, CoreTarget.At(44, T0), runs: 3));
        Assert.Equal(32, After(600, 0.02, 32, CoreTarget.At(32, T0), runs: 2));
    }

    [Fact]
    public void WithNobodyToJudgeBy_ItGoesBackToTheMachinesCores_StepByStep_FromBothSides()
    {
        foreach (var (lost, runs) in new (double?, int)[] { (0.02, 2), (0.6, 1), (0, 0), (null, 0) })
        {
            Assert.Equal(42, After(60, lost, 40, CoreTarget.At(44, T0), runs: runs));
            Assert.Equal(32, After(600, lost, 40, CoreTarget.At(44, T0), runs: runs));
            Assert.Equal(26, After(60, lost, 10, CoreTarget.At(24, T0), runs: runs));
            Assert.Equal(32, After(600, lost, 10, CoreTarget.At(24, T0), waiting: false, runs: runs));
        }
        // one look with a verdict, and the minute starts again
        var t = CoreTarget.At(44, T0);
        After(55, 0.02, 40, t, runs: 2);
        t.See(new LostTime.Loss(0.1, 3), true, 40, 32, 1.5, T0.AddSeconds(58));
        Assert.Equal(44, After(50, 0.02, 40, t, from: T0.AddSeconds(60), runs: 2));
    }

    [Fact]
    public void AfterAFall_ItDoesNotGrowForTwoMinutes()
    {
        var t = CoreTarget.At(44, T0);
        After(5, 0.5, 40, t);
        Assert.Equal(34, After(115, 0.02, 34, t, from: T0.AddSeconds(5)));
        Assert.Equal(36, After(10, 0.02, 34, t, from: T0.AddSeconds(120)));
    }

    [Fact]
    public void WhatIsExpected_IsHistoryOverBooking_UseWhereItIsMore_AndLoadThatIsNotOurs()
    {
        RunRecord Run(double booked, double now, double predicted = 0, bool hold = false) => new()
        {
            Id = "r", Command = "work", Args = [], AdmittedCores = booked, CurrentCores = now, Hold = hold, AdmittedUtc = T0,
            Prediction = predicted > 0 ? new History.Prediction { MemMb = 1024, Cores = predicted, Source = "key" } : null,
        };
        Assert.Equal(1.8, CoreTarget.Expected([Run(4, 1, 1.8)], 1), 3);
        Assert.Equal(4, CoreTarget.Expected([Run(4, 1)], 1), 3);
        Assert.Equal(5, CoreTarget.Expected([Run(4, 5, 1.8)], 5), 3);
        Assert.Equal(0.5, CoreTarget.Expected([Run(8, 0.5, hold: true)], 0.5), 3);
        Assert.Equal(1.8 + 6, CoreTarget.Expected([Run(4, 1, 1.8)], 7), 3);
    }

    [Fact]
    public void TheTargetAddsRoomOverTheMachinesCores_TakesItAwayUnderThem_AndNeverMakesAStartWaitThatHadRoom()
    {
        Assert.Equal(6, CoreTarget.Free(free: 0, over: 8, budget: 32, expected: 34));
        Assert.Equal(10, CoreTarget.Free(free: 10, over: 8, budget: 32, expected: 34));
        Assert.Equal(10, CoreTarget.Free(free: 10, over: 0, budget: 32, expected: 30));
        Assert.Equal(2, CoreTarget.Free(free: 10, over: -8, budget: 32, expected: 30));
    }
}
