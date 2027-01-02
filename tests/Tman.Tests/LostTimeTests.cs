using Xunit;

namespace Tman.Tests;

public class LostTimeTests
{
    /// <summary>Looks 5 s apart at groups given as (cores used, share of time waiting, share of periods at the limit).</summary>
    static LostTime.Loss? After(int looks, params (double Cores, double Waits, double Limited)[] groups)
    {
        var t = new LostTime();
        LostTime.Loss? said = null;
        for (var i = 0; i <= looks; i++)
            said = t.Add(5 * i, groups.Select((g, n) => (n, g)).ToDictionary(x => $"/g{x.n}",
                x => new LostTime.Count((long)(x.g.Waits * 5e6 * i), (long)(x.g.Cores * 5e6 * i), 50 * i, (long)(x.g.Limited * 50 * i))));
        return said;
    }

    [Fact]
    public void OneLookSaysNothing_AndNoWorkLosesNothing()
    {
        Assert.Null(After(0, (2, 0.5, 0)));
        Assert.Equal(new LostTime.Loss(0, 0), After(3));
        Assert.Equal(new LostTime.Loss(0, 0), After(3, (0.01, 0.9, 0)));
    }

    [Fact]
    public void EachRunCountsOnce_SoOneWithTooManyThreadsDoesNotSpeakForAll()
    {
        // build3, 2027-01-01 7:40 PM: two browsers that wait on any busy machine, beside five runs that hardly do
        var l = After(3, (2.4, 0.9, 0), (2.3, 0.9, 0), (1, 0.03, 0), (0.7, 0.03, 0), (1.4, 0.06, 0), (1.4, 0.09, 0), (1.5, 0.08, 0))!.Value;
        Assert.Equal(7, l.Runs);
        Assert.Equal(0.08, l.Share, 6);
        Assert.Equal(0.3, After(3, (6, 0.2, 0), (1, 0.4, 0))!.Value.Share, 6);
    }

    [Fact]
    public void ARunAtALimitOfItsOwnIsLeftOut()
    {
        var l = After(3, (6, 0.9, 1), (6, 0.9, 1), (2, 0.02, 0.1))!.Value;
        Assert.Equal(1, l.Runs);
        Assert.Equal(0.02, l.Share, 6);
    }

    [Fact]
    public void OnlyTheLastHalfMinuteCounts()
    {
        var t = new LostTime();
        LostTime.Loss? said = null;
        for (var i = 0; i <= 20; i++)
        {
            var waited = 5e6 * Math.Min(i, 10);   // it waited all the time for 50 s, then never
            said = t.Add(5 * i, new() { ["/g"] = new LostTime.Count((long)waited, (long)(2 * 5e6 * i), 0, 0) });
        }
        Assert.Equal(0, said!.Value.Share, 6);
    }

    [Fact]
    public void TheKernelsAccountsAreReadAsTheyAreWritten() =>
        Assert.Equal(new LostTime.Count(7, 1500, 100, 30), LostTime.Parse(
            "usage_usec 1500\nuser_usec 1000\nsystem_usec 500\nnr_periods 100\nnr_throttled 30\nthrottled_usec 9\n",
            "some avg10=0.00 avg60=0.00 avg300=0.00 total=42\nfull avg10=0.00 avg60=0.00 avg300=0.00 total=7\n"));
}
