using Tman;
using Xunit;

namespace Tman.Tests;

/// <summary>A CI job's containers are not in its owner's process tree: their memory is reported beside the hold and joins its sample.</summary>
[Collection("cwd")]
public sealed class HoldContainersTests : IDisposable
{
    readonly TempDir _home = new();
    readonly string? _prevHome = Environment.GetEnvironmentVariable("TMAN_HOME");
    readonly Func<int, TreeSample?> _prevSampler = HoldUsage.Sampler;
    static readonly DateTime T0 = new(2027, 1, 15, 7, 0, 0, DateTimeKind.Utc);

    public HoldContainersTests()
    {
        Environment.SetEnvironmentVariable("TMAN_HOME", _home.Path);
        HoldUsage.Sampler = _ => new TreeSample(1_000, 0, 300, 3, "S");
    }

    public void Dispose()
    {
        HoldUsage.Sampler = _prevSampler;
        Environment.SetEnvironmentVariable("TMAN_HOME", _prevHome);
        _home.Dispose();
    }

    static RunRecord Job() => new()
    {
        Id = "job1", Command = "hold", Args = [], Hold = true, State = RunState.Running, Queue = "q", QueuedUtc = T0, AdmittedUtc = T0,
        AdmittedCores = 2, AdmittedMemMb = 5120, OwnerPid = 4711,
    };

    static void Report(string json, string id = "job1")
    {
        Directory.CreateDirectory(Path.GetDirectoryName(HoldUsage.ContainersFile(id))!);
        File.WriteAllText(HoldUsage.ContainersFile(id), json);
    }

    [Fact]
    public void WhatTheContainersHold_JoinsThePeak_AndIsNoLongerStillToCome()
    {
        var job = Job();
        Assert.True(HoldUsage.Sample(job, T0));
        Assert.Equal(4820, Measured.ToComeMb(job, T0));                // the tree alone
        Report("""{"at":"2027-01-15T07:00:20Z","memNowMb":3000,"peakMemMb":9999,"cpuSeconds":40.5}""");
        Assert.True(HoldUsage.Sample(job, T0.AddSeconds(30)));
        Assert.Equal(3300, job.PeakMemMb);
        Assert.Equal(1820, Measured.ToComeMb(job, T0.AddSeconds(30)));
        Assert.Equal(0, job.PeakCores);                                // their CPU is not read as the tree's
        Report("""{"at":"2027-01-15T07:00:50Z","memNowMb":100}""");
        Assert.True(HoldUsage.Sample(job, T0.AddSeconds(60)));
        Assert.Equal(3300, job.PeakMemMb);                             // a peak stays
        Assert.Equal(1820 + 2900, Measured.ToComeMb(job, T0.AddSeconds(60)));   // what they gave back may be taken again
    }

    [Fact]
    public void AReportThatWentStale_GivesTheBookingBack_AlsoForALevelHold()
    {
        var job = Job();
        Report("""{"at":"2027-01-15T07:00:00Z","memNowMb":4500}""");
        Assert.True(HoldUsage.Sample(job, T0));
        Assert.Equal(320, Measured.ToComeMb(job, T0));
        Assert.True(HoldUsage.Sample(job, T0.AddMinutes(3)));
        Assert.Equal(4820, Measured.ToComeMb(job, T0.AddMinutes(3)));
        // level for hours at a peak its containers no longer hold
        var late = T0.AddHours(3);
        Assert.True(HoldUsage.Sample(job, late));
        Assert.True(HoldUsage.Level(job, late));
        Assert.Equal(4500, Measured.ToComeMb(job, late));
    }

    static void Tree(long mb) => HoldUsage.Sampler = _ => new TreeSample(1_000, 0, mb, 3, "S");

    [Fact]
    public void ContainersAfterTheTreesPeak_AreStillToComeOnceTheyStop()
    {
        var job = Job();
        Tree(3000);                                                    // the build, with no container yet
        Assert.True(HoldUsage.Sample(job, T0));
        Tree(200);
        Report("""{"at":"2027-01-15T07:00:30Z","memNowMb":2700}""");   // then the tests, below that peak
        Assert.True(HoldUsage.Sample(job, T0.AddSeconds(30)));
        Assert.Equal(2120, Measured.ToComeMb(job, T0.AddSeconds(30)));
        Report("""{"at":"2027-01-15T07:01:00Z","memNowMb":0}""");
        Assert.True(HoldUsage.Sample(job, T0.AddSeconds(60)));
        Assert.Equal(2120 + 2700, Measured.ToComeMb(job, T0.AddSeconds(60)));
    }

    [Fact]
    public void WhatTheTreeTookOverFromTheContainers_IsNotStillToCome()
    {
        var job = Job();
        Tree(300);
        Report("""{"at":"2027-01-15T07:00:00Z","memNowMb":3000}""");
        Assert.True(HoldUsage.Sample(job, T0));
        Tree(3000);
        Report("""{"at":"2027-01-15T07:00:30Z","memNowMb":0}""");
        Assert.True(HoldUsage.Sample(job, T0.AddSeconds(30)));
        Assert.Equal(1820 + 300, Measured.ToComeMb(job, T0.AddSeconds(30)));
    }

    [Fact]
    public void ASettledHoldsContainers_AreStillToComeInFull()
    {
        var job = Job();
        job.HeldRunning = true;
        Tree(300);
        Report("""{"at":"2027-01-15T07:00:00Z","memNowMb":3000}""");
        Assert.True(HoldUsage.Sample(job, T0));
        var later = T0.AddMinutes(11);                                 // settled, not yet level
        Assert.True(HoldUsage.Sample(job, later));
        Assert.False(HoldUsage.Level(job, later));
        Assert.Equal(1820 / 4 + 3000, Measured.ToComeMb(job, later));
    }

    [Fact]
    public void ADetachedHoldsContainers_AreKeptInItsSideFile()
    {
        var job = Job();
        (job.OwnerPid, job.Detached) = (Environment.ProcessId, true);
        Store.Save(job);
        var now = DateTime.UtcNow;
        Report($$"""{"at":"{{now:o}}","memNowMb":3000}""");
        HoldUsage.SampleDetached([job]);
        Assert.Equal(1820, Measured.ToComeMb(job, now));
        Assert.Equal(0, HoldUsage.GoneMb(job));
        var side = File.ReadAllText(Store.MarkerPath($"hold-usage.{job.Id}.use"));
        Assert.Contains("\"containersPeakMb\":3000,\"containersGoneMb\":0", side);
        File.WriteAllText(Store.MarkerPath($"hold-usage.{job.Id}.use"), side.Replace("\"containersGoneMb\":0", "\"containersGoneMb\":2000"));
        Assert.Equal(3820, Measured.ToComeMb(job, now));
        File.WriteAllText(Store.MarkerPath($"hold-usage.{job.Id}.use"), side.Replace(",\"containersPeakMb\":3000,\"containersGoneMb\":0", ""));   // a tman's from before
        Assert.Equal(1820, Measured.ToComeMb(job, now));
    }

    [Theory]
    [InlineData("""{"at":"2027-01-15T06:57:59Z","memNowMb":3000}""")]  // its writer is gone
    [InlineData("""{"at":"2027-01-15T07:05:00Z","memNowMb":3000}""")]  // from before the clock was set back
    [InlineData("""{"at":"2027-01-15T07:00:00Z","memNowMb":-3000}""")]
    [InlineData("""{"at":"2027-01-15T07:00:00Z","memNowMb":"3000"}""")]
    [InlineData("""{"at":"2027-01-15T07:00:00Z","memNowMb":3000000000}""")]   // bytes
    [InlineData("""{"at":null,"memNowMb":3000}""")]
    [InlineData("""{"memNowMb":3000}""")]
    [InlineData("""{"at":"2027-01""")]
    [InlineData("[]")]
    [InlineData("")]
    public void AReportThatDoesNotSayWhatIsHeldNow_LeavesTheTreesReading(string json)
    {
        var job = Job();
        Report(json);
        Assert.True(HoldUsage.Sample(job, T0));
        Assert.Equal(300, job.PeakMemMb);
    }

    [Fact]
    public void AnotherHoldsReport_IsNotThisOnes()
    {
        var job = Job();
        Report("""{"at":"2027-01-15T07:00:00Z","memNowMb":3000}""", "job2");
        Assert.True(HoldUsage.Sample(job, T0));
        Assert.Equal(300, job.PeakMemMb);
    }
}
