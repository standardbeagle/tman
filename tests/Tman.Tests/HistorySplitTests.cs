using Tman;
using Xunit;

namespace Tman.Tests;

/// <summary>
/// A key whose runs are two kinds of work (<see cref="HistorySplit"/>): detected from the key's own runs, split by a feature that tells the
/// kinds apart, and left whole when none does.
/// </summary>
[Collection("cwd")]
public sealed class HistorySplitTests : IDisposable
{
    readonly TempDir _home = new();
    readonly string? _prevHome = Environment.GetEnvironmentVariable("TMAN_HOME");

    public HistorySplitTests() => Environment.SetEnvironmentVariable("TMAN_HOME", _home.Path);

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("TMAN_HOME", _prevHome);
        _home.Dispose();
    }

    static readonly Dictionary<string, string> Figma = new()
    {
        [History.RepoLabel] = "agnt", [History.FamilyLabel] = "figma-n", [History.ShapeLabel] = "bash_.figma-n.sh",
    };

    static RunRecord Run(string[] args, long peakMb, double wall, Dictionary<string, string>? labels = null, DateTime? at = null) => new()
    {
        Id = Guid.NewGuid().ToString("N")[..12], Command = "/bin/bash", Args = args, Group = "g", State = RunState.Exited,
        PeakMemMb = peakMb, CpuSeconds = wall, WallSeconds = wall, PeakCores = 1, HeartbeatUtc = at ?? DateTime.UtcNow, ExitCode = 0,
        Labels = new SortedDictionary<string, string>(labels ?? Figma, StringComparer.Ordinal),
    };

    [Fact]
    public void TwoClustersAreFoundAtTheWidestGap_WithTwoRunsOnEachSide_AndOneOutlierIsNotACluster()
    {
        Assert.Equal(Math.Sqrt(2000 * 12000), HistorySplit.Clusters([1800, 2000, 1900, 12000, 13000])!.Value, 3);
        Assert.Null(HistorySplit.Clusters([1800, 2000, 1900, 12000])); // one run up there is an outlier
        Assert.Null(HistorySplit.Clusters([1800, 2000, 3000, 3500])); // under 2x apart: one kind
    }

    [Fact]
    public void AKeyOfFilteredRunsAndFullSuites_PredictsAFilteredRunFromTheFilteredRuns_AndAFullOneFromTheFull()
    {
        var t = DateTime.UtcNow.AddHours(-5);
        for (var i = 0; i < 4; i++)
        {
            History.Record(Run(["-c", "x", "--select", "tests/A.cs"], 1800 + i * 20, 60, at: t = t.AddMinutes(10)));
            History.Record(Run(["-c", "x"], 12000 + i * 100, 900, at: t = t.AddMinutes(10)));
        }
        var filtered = History.Predict(Figma, "g", Run(["-c", "x", "--select", "tests/B.cs"], 0, 0))!;
        Assert.Equal(2048, filtered.MemMb); // 1860 x 1.1 = 2046 -> 2048: the filtered runs, not 13G
        Assert.Equal(60, filtered.WallSeconds);
        Assert.StartsWith("memory args=", filtered.Split);
        Assert.Contains("this the smaller", filtered.Why);

        var full = History.Predict(Figma, "g", Run(["-c", "x"], 0, 0))!;
        Assert.Equal(13568, full.MemMb); // 12300 x 1.1 = 13530 -> 13568
        Assert.Contains("this the larger", full.Why);

        // a run nobody can place (`tman predict`, no arguments) is booked as the larger kind
        var unknown = History.Predict(Figma, "g")!;
        Assert.Null(unknown.Split);
        Assert.Equal(13568, unknown.MemMb);
    }

    [Fact]
    public void ASplitNeverBooksUnderWhatARunOfTheClusterNeeded_ThoughThisRunsOwnValueNeededLess()
    {
        var t = DateTime.UtcNow.AddHours(-5);
        for (var i = 0; i < 12; i++) History.Record(Run(["-c", "x", "--select", "unit/A.cs"], 1000, 30, at: t = t.AddMinutes(5)));
        for (var i = 0; i < 3; i++) History.Record(Run(["-c", "x", "--select", "e2e/a.ts"], 1900, 90, at: t = t.AddMinutes(5)));
        for (var i = 0; i < 4; i++) History.Record(Run(["-c", "x"], 12000, 900, at: t = t.AddMinutes(5)));
        var p = History.Predict(Figma, "g", Run(["-c", "x", "--select", "unit/B.cs"], 0, 0))!;
        Assert.StartsWith("memory args=", p.Split);
        Assert.Equal(2304, p.MemMb); // the cluster's highest, 1900 x 1.1 = 2090 -> 2304, not the unit runs' 1000
        Assert.Equal(30, p.WallSeconds); // time is the unit runs'
    }

    [Fact]
    public void WhenNoFeatureTellsTheClustersApart_TheKeyKeepsItsP90()
    {
        var t = DateTime.UtcNow.AddHours(-5);
        for (var i = 0; i < 4; i++)
        {
            History.Record(Run(["-c", "x"], 1800, 60, at: t = t.AddMinutes(10)));
            History.Record(Run(["-c", "x"], 12000, 900, at: t = t.AddMinutes(10)));
        }
        var p = History.Predict(Figma, "g", Run(["-c", "x"], 0, 0))!;
        Assert.Null(p.Split);
        Assert.Equal(13312, p.MemMb); // 12000 x 1.1 = 13200 -> 13312
    }

    [Fact]
    public void AValueSeenInBothClustersSaysNothingAboutTheRun()
    {
        var t = DateTime.UtcNow.AddHours(-5);
        for (var i = 0; i < 4; i++)
        {
            History.Record(Run(["-c", "x", "--select", "tests/A.cs"], 1800, 60, at: t = t.AddMinutes(10)));
            History.Record(Run(["-c", "x"], 12000, 900, at: t = t.AddMinutes(10)));
        }
        // the full suite once ran under a filter that selected everything
        History.Record(Run(["-c", "x", "--select", "tests/all"], 12500, 900, at: t = t.AddMinutes(10)));
        History.Record(Run(["-c", "x", "--select", "tests/all"], 1700, 60, at: t.AddMinutes(10)));
        var p = History.Predict(Figma, "g", Run(["-c", "x", "--select", "tests/x"], 0, 0))!;
        Assert.Null(p.Split);
    }

    [Fact]
    public void AKeyWhoseDurationsAloneAreTwoKinds_SplitsTimeAndCores_AndKeepsItsMemory()
    {
        var t = DateTime.UtcNow.AddHours(-5);
        for (var i = 0; i < 4; i++)
        {
            History.Record(Run(["-c", "x", "--lint"], 3000, 30, at: t = t.AddMinutes(10)));
            History.Record(Run(["-c", "x"], 3400, 600, at: t = t.AddMinutes(10)));
        }
        var p = History.Predict(Figma, "g", Run(["-c", "x", "--lint"], 0, 0))!;
        Assert.StartsWith("duration args=", p.Split);
        Assert.Equal(3840, p.MemMb); // 3400 x 1.1: memory is one kind, so it is the key's
        Assert.Equal(30, p.WallSeconds);
    }
}
