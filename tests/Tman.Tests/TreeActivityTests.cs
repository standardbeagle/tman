using Tman;
using Xunit;

namespace Tman.Tests;

/// <summary>What counts as a sign of life in a run that prints nothing.</summary>
public class TreeActivityTests
{
    static TreeSample Tick(string states, long cpu = 100, long io = 500) => new(cpu, io, 8, 1, states);

    static bool ShowsProgress(TreeSample prev, TreeSample now) =>
        new TreeActivity(TimeSpan.FromMinutes(30)).Observe(prev, now, 1);

    /// <summary>The longest time without progress in a tree whose counters stand at <paramref name="at"/> after each second.</summary>
    static int LongestSilence(TimeSpan stall, int seconds, Func<int, TreeSample> at)
    {
        var activity = new TreeActivity(stall);
        int last = 0, longest = 0;
        for (var t = 1; t <= seconds; t++)
        {
            if (activity.Observe(at(t - 1), at(t), 1)) last = t;
            longest = Math.Max(longest, t - last);
        }
        return longest;
    }

    [Fact]
    public void AnIdleRuntime_IsSilentForTheWholeRun()
    {
        // a hung `dotnet test`, as measured: a jiffy about every 6s, 22 bytes about every 9, and now and then both at three times that
        var silence = LongestSilence(TimeSpan.FromMinutes(30), 3600,
            t => Tick("SSS", cpu: 300 + t / 6 + t / 36 * 2, io: 5000 + t / 9 * 22 + t / 36 * 44));

        Assert.Equal(3600, silence);
    }

    [Theory]
    [InlineData(1800)]
    [InlineData(60)]
    [InlineData(4)]
    public void ATreeAtTheCpuFloor_IsSeenWithinTheStallWindow(int stallSeconds) =>
        Assert.InRange(LongestSilence(TimeSpan.FromSeconds(stallSeconds), 3600, t => Tick("S", cpu: 100 + t)), 0, stallSeconds / 2);

    [Theory]
    [InlineData(1800)]
    [InlineData(60)]
    [InlineData(4)]
    public void ASlowStream_IsSeenWithinTheStallWindow(int stallSeconds) =>
        Assert.InRange(LongestSilence(TimeSpan.FromSeconds(stallSeconds), 3600, t => Tick("S", io: 500 + 16 * t)), 0, stallSeconds / 2);

    [Fact]
    public void ABusyTree_IsSeenAtOnce()
    {
        Assert.True(ShowsProgress(Tick("S", cpu: 100), Tick("S", cpu: 200)));
        Assert.True(ShowsProgress(Tick("S", io: 500), Tick("S", io: 5000)));
    }

    [Fact]
    public void AMissedSample_CountsWhatTheTreeDidMeanwhile()
    {
        var activity = new TreeActivity(TimeSpan.FromMinutes(30));
        Assert.True(activity.Observe(Tick("S", cpu: 100), Tick("S", cpu: 190), seconds: 90));
    }

    [Fact]
    public void UninterruptibleSleep_IsProgress()
    {
        // D = the kernel is servicing an io request for this process, so a quiet tick is not
        // evidence of a hang and --stall must not kill for it. It is not evidence of health
        // either: a process wedged in D forever (dead NFS server, failing disk) is a real hang
        // that only --max-time bounds. See TreeActivity for why that is accepted.
        Assert.True(ShowsProgress(Tick("S"), Tick("D")));
        Assert.True(ShowsProgress(Tick("SS"), Tick("DS")));
    }

    [Fact]
    public void InterruptibleSleepAlone_IsNotProgress()
    {
        // `sleep 120` and a socket parked in recv() are both S. Reading S as activity would
        // disable stall detection outright, so it stays a non-signal.
        Assert.False(ShowsProgress(Tick("S"), Tick("S")));
    }

    [Fact]
    public void RunnableAlone_IsNotProgress()
    {
        // R is already accounted for by the cpu counter; without counter movement it adds nothing.
        Assert.False(ShowsProgress(Tick("S"), Tick("R")));
    }

    [Fact]
    public void AProcessThatEnded_IsProgress()
    {
        // it takes its counters out of the sum: `yes` killed under a shell that has not reaped it yet
        Assert.True(ShowsProgress(Tick("", cpu: 200), Tick("", cpu: 1)));
        Assert.True(ShowsProgress(Tick("", io: 500), Tick("", io: 0)));
    }

    [Fact]
    public void AProcessItsParentWaitedFor_IsProgress()
    {
        // the parent takes the child's counters over, so the sums stand still and only the count falls
        var two = new TreeSample(100, 500, 8, 2, "SS");
        Assert.True(ShowsProgress(two, two with { Procs = 1, States = "S" }));
        Assert.False(ShowsProgress(two, two with { Procs = 3, States = "SSS" }));
    }

    [Fact]
    public void ANoWaitStall_StillNeedsASignOfLife()
    {
        var activity = new TreeActivity(TimeSpan.Zero);
        Assert.False(activity.Observe(Tick("S"), Tick("S"), 1));
        Assert.True(activity.Observe(Tick("S", cpu: 100), Tick("S", cpu: 101), 1));
    }

    [Fact]
    public void WithoutStates_TheCountersCarryTheVerdictAlone()
    {
        // Off Linux a sample carries no states at all; the D signal must simply be unavailable
        // there rather than silently reading as progress.
        Assert.False(ShowsProgress(Tick(""), Tick("")));
        Assert.True(ShowsProgress(Tick("", cpu: 100), Tick("", cpu: 200)));
    }
}
