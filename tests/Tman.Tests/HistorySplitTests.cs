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
        Assert.Equal("memory args", filtered.Split);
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
        Assert.Equal("memory args", p.Split);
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
        Assert.Equal("duration args", p.Split);
        Assert.Equal(3840, p.MemMb); // 3400 x 1.1: memory is one kind, so it is the key's
        Assert.Equal(30, p.WallSeconds);
    }

    [Fact]
    public void ASecretInTheArgumentsIsInNeitherTheHistoryNorThePrediction_WhichNamesTheFlagOrThePosition()
    {
        var t = DateTime.UtcNow.AddHours(-5);
        for (var i = 0; i < 4; i++)
        {
            History.Record(Run(["-c", "x", "--token", "hunter2secret"], 1800, 60, at: t = t.AddMinutes(10)));
            History.Record(Run(["-c", "x", "--token", "SECRETtoken"], 12000, 900, at: t = t.AddMinutes(10)));
        }
        var p = History.Predict(Figma, "g", Run(["-c", "x", "--token", "hunter2secret"], 0, 0))!;
        Assert.Equal("memory args", p.Split);
        Assert.Contains("split from 8 runs by the value of --token", p.Why);
        var shown = string.Join('\n', Directory.GetFiles(History.Dir).Select(File.ReadAllText)) + System.Text.Json.JsonSerializer.Serialize(p);
        Assert.Contains("argDetail", shown);
        foreach (var secret in new[] { "hunter", "secret" }) Assert.DoesNotContain(secret, shown, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(new[] { "-c", "x", "--select=tests/A" }, 3, "the value of --select")]
    [InlineData(new[] { "-c", "x", "--select=tests/A" }, 4, "the arguments it lacks")]
    [InlineData(new[] { "-pSECRET", "db" }, 1, "argument 1")]
    [InlineData(new[] { "-pSECRET", "db" }, 2, "argument 2")]
    [InlineData(new[] { "--SECRET9", "db" }, 1, "argument 1")]
    [InlineData(new[] { "--lint" }, 1, "--lint")]
    public void AWordIsNamedByItsFlagOrPosition(string[] args, int word, string name) =>
        Assert.Equal(name, WorkIdentity.WordName(word, "/bin/bash", args));

    [Fact]
    public void ASplitPredictionNeverTakesTheLightLane()
    {
        var t = DateTime.UtcNow.AddHours(-5);
        for (var i = 0; i < 4; i++)
        {
            History.Record(Run(["-c", "x", "--lint"], 100, 2, at: t = t.AddMinutes(10)));
            History.Record(Run(["-c", "x"], 12000, 900, at: t = t.AddMinutes(10)));
        }
        var w = Run(["-c", "x", "--lint"], 0, 0);
        w.Prediction = new History.Prediction { Key = "k", Source = "key", Runs = 4, MemMb = 256, Cores = 0.1, WallSeconds = 2 };
        Assert.Equal("history", LightLane.Why(w, null)); // the same figures, not split
        w.Prediction.Split = "memory args";
        Assert.Null(LightLane.Why(w, null));

        w.Prediction = History.Predict(Figma, "g", w)!;
        Assert.Equal(("memory args", 256L), (w.Prediction.Split, w.Prediction.MemMb));
        Assert.Null(LightLane.Why(w, null));
        Assert.Equal("config", LightLane.Why(w, new HashSet<string> { "bash" })); // the machine config still names its programs
    }
}
