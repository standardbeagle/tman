using Tman;
using Xunit;

namespace Tman.Tests;

/// <summary>
/// A tree's summed CPU jiffies go down when one of its processes ends between two samples (its CPU leaves the sum). A finished record said
/// CurrentCores -209.3, and bookings learn from it: that interval says nothing, and must not be a reading.
/// </summary>
public class CurrentCoresTests
{
    [Fact]
    public void CoresBetween_IsTheJiffiesOverTheInterval()
    {
        Assert.Equal(2.0, Runner.CoresBetween(1_000, 1_200, 1.0, 100));
        Assert.Equal(0.5, Runner.CoresBetween(1_000, 1_250, 5.0, 100));
        Assert.Equal(0.0, Runner.CoresBetween(1_000, 1_000, 1.0, 100));
    }

    [Theory]
    [InlineData(21_000, 100, 1.0)]    // the sum fell by 209 cores' worth in a second: a child that had 209 CPU-seconds exited
    [InlineData(1_000, 999, 1.0)]
    [InlineData(1_000, 1_200, 0.0)]   // no time between the samples
    [InlineData(1_000, 1_200, -1.0)]
    public void CoresBetween_SaysNothingWhenTheSumWentDownOrNoTimePassed(long previous, long now, double seconds)
    {
        Assert.Null(Runner.CoresBetween(previous, now, seconds, 100));
    }

    [Fact]
    public void CpuSeconds_NeverGoBackwards_AndCountWhatComesAfterAFall()
    {
        // 0 -> 10 s, a child holding 8 s leaves the sum (200), then the tree uses 7 s more (900): 17 s, not 10
        var cpu = Runner.CpuSecondsAfter(0, 0, 1_000, 100);
        Assert.Equal(10.0, cpu);
        cpu = Runner.CpuSecondsAfter(cpu, 1_000, 200, 100);
        Assert.Equal(10.0, cpu);
        cpu = Runner.CpuSecondsAfter(cpu, 200, 900, 100);
        Assert.Equal(17.0, cpu);
    }
}
