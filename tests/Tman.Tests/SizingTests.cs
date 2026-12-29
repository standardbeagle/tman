using Tman;
using Xunit;

namespace Tman.Tests;

/// <summary>Memory booked from what the same work needed (<see cref="Sizing"/>): the highest need plus a quarter, and the asked figure again at the first sign that it is too little.</summary>
[Collection("cwd")]
public sealed class SizingTests : IDisposable
{
    readonly TempDir _home = new();
    readonly string? _prevHome = Environment.GetEnvironmentVariable("TMAN_HOME");

    public SizingTests() => Environment.SetEnvironmentVariable("TMAN_HOME", _home.Path);

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("TMAN_HOME", _prevHome);
        _home.Dispose();
    }

    static readonly Admission.AdmissionCost Asked = new(4, 8192);

    void Switch(string sizes) => _home.WriteFile("tman.kdl", $"scheduler {{\n    sizes \"{sizes}\"\n}}\n");

    static RunRecord NewRun(string family = "a", string? kind = null)
    {
        var labels = new SortedDictionary<string, string>(StringComparer.Ordinal)
            { [History.RepoLabel] = "app", [History.FamilyLabel] = family, [History.ShapeLabel] = "make_test" };
        if (kind is not null) labels["kind"] = kind;
        return new()
        {
            Id = Guid.NewGuid().ToString("N")[..12], Command = "sh", Args = [], Group = "g", State = RunState.Exited, ExitCode = 0,
            Labels = labels,
        };
    }

    /// <summary>One run from admission to its history; returns what it booked and what it was sized at.</summary>
    static (long Booked, long? Sized) Run(long need, bool clean = true, long? cache = 0, long? project = null, string family = "a", string? kind = null, string? since = null)
    {
        var r = NewRun(family, kind);
        if (since is not null) r.Labels!["size.since"] = since;
        var booked = Sizing.Apply(r, Asked, project).MemMb;
        (r.PeakMemMb, r.WallSeconds, r.CpuSeconds, r.HeartbeatUtc) = (need, 10, 10, DateTime.UtcNow);
        (r.MemNeedMb, r.MemClean, r.ActiveCacheMb) = (need, clean, cache);
        History.Record(r);
        return (booked, r.SizedMemMb);
    }

    [Fact]
    public void ARunFromBeforeAChange_IsNotCutToWhatTheRunsSinceNeeded()
    {
        Switch("on");
        for (var i = 0; i < 6; i++) Run(2000, since: "smaller-pages");
        Assert.Equal(2560, Run(2000, since: "smaller-pages").Booked);   // 2000 x 1.25, to 64 MB
        Assert.Equal(8192, Run(7000).Booked);
    }

    [Fact]
    public void OnBooksTheHighestNeedPlusAQuarter_AtOnce_AfterFiveCleanRuns()
    {
        Switch("on");
        var booked = Enumerable.Range(0, 12).Select(i => Run(i == 3 ? 2400 : 2000, family: "agent" + i).Booked).ToList();
        Assert.Equal(Enumerable.Repeat(8192L, 5), booked.Take(5));
        Assert.Equal(Enumerable.Repeat(3008L, 7), booked.Skip(5));      // 2400 × 1.25, to 64 MB
        Run(7000);
        Assert.Equal(8192, Run(2000).Booked);                           // never more than was asked
    }

    [Fact]
    public void SizesKinds_BooksTheSizeOnlyForTheKindsNamed_AndObservesEveryOtherRun()
    {
        _home.WriteFile("tman.kdl", "scheduler {\n    sizes \"on\"\n    sizes-kinds \"test\" \"build\"\n}\n");
        var tests = Enumerable.Range(0, 40).Select(_ => Run(2000, family: "t", kind: "test")).ToList();
        var e2e = Enumerable.Range(0, 40).Select(_ => Run(2000, family: "e", kind: "e2e")).ToList();
        var bare = Enumerable.Range(0, 40).Select(_ => Run(2000, family: "u")).ToList();
        Assert.Equal(2560, tests[^1].Booked);                      // named: booked at its size
        Assert.All(e2e.Concat(bare), r => Assert.Equal(8192, r.Booked)); // not named, or no kind: what was asked
        Assert.Equal(2560, e2e[^1].Sized);                         // ... and still observed
        Assert.Equal(2560, bare[^1].Sized);
    }

    [Theory]
    [InlineData("sizes-kinds")]
    [InlineData("sizes-kinds \"Test\"")]
    [InlineData("sizes-kinds \"a b\"")]
    public void SizesKinds_ThatNamesNoPlainKind_IsRefused(string line)
    {
        _home.WriteFile("tman.kdl", "scheduler {\n    sizes \"on\"\n    " + line + "\n}\n");
        Assert.Throws<FormatException>(() => Config.MachineSizesKinds());
    }

    [Fact]
    public void ObserveIsTheDefault_ItBooksWhatWasAsked_AndRecordsWhatItWouldHave()
    {
        var runs = Enumerable.Range(0, 40).Select(_ => Run(2000)).ToList();
        Assert.All(runs, r => Assert.Equal(8192, r.Booked));
        Assert.Equal(2560, runs[^1].Sized);
        Switch("off");
        Assert.Equal((8192, null), Run(2000));
    }

    [Fact]
    public void ARunNearItsSizeGivesTheCutBack_UntilFiveCleanRunsAtTheAskedFigure()
    {
        Switch("on");
        for (var i = 0; i < 5; i++) Run(2000);
        Assert.Equal(2560, Run(2432, clean: false).Booked);              // 95% of 2560: it may have been held to it
        Assert.All(Enumerable.Range(0, 2).Select(_ => Run(2000)), r => Assert.Equal(8192, r.Booked));
        Assert.Equal(8192, Run(2000, clean: false).Booked);              // not clean: shows nothing, and counts for nothing
        Assert.All(Enumerable.Range(0, 2).Select(_ => Run(2000)), r => Assert.Equal(8192, r.Booked));
        Assert.Equal(8192, Run(3000).Booked);                            // the fifth, and what the work needs when nothing holds it
        Assert.Equal(3776, Run(2000).Booked);                            // 3000 × 1.25
    }

    [Fact]
    public void ARunStillOnACutCountsForNothingOnTheWayBack()
    {
        var s = new Sizing.State { Back = 2 };
        Assert.False(Sizing.Advance(s, 8192, 2560, 2000, true));
        Assert.True(Sizing.Advance(s, 8192, 8192, 2000, true));
        Assert.True(Sizing.Advance(s, 8192, 2560, 2500, true));
        Assert.Equal(Sizing.CleanRuns, s.Back);
    }

    [Fact]
    public void RunsThatWereNotCleanEarnNoCut_ButWhatTheyHeldCounts()
    {
        Switch("on");
        Assert.All(Enumerable.Range(0, 12).Select(_ => Run(2000, clean: false)), r => Assert.Equal((8192, null), r));
        foreach (var _ in Enumerable.Range(0, 5)) Run(1000);
        Run(5000, clean: false);
        for (var i = 0; i < 20; i++) Run(1000);
        Assert.Equal(6272, Run(1000).Booked);   // 5000 × 1.25
    }

    [Fact]
    public void AProjectsOwnFigureIsNeverCut()
    {
        Switch("on");
        for (var i = 0; i < 10; i++) Run(2000, cache: null);
        Assert.Equal(6144, Run(2000, cache: null, project: 6144).Booked);
        Assert.Equal(2560, Run(2000, cache: null).Booked);               // file cache is no need: the kernel gives it back
    }

    [Fact]
    public void RunsThatEndTogetherDoNotUndoACutGivenBack()
    {
        Switch("on");
        for (var i = 0; i < 8; i++) Run(2000);
        var runs = Enumerable.Range(0, 24).Select(i =>
        {
            var r = NewRun();
            Sizing.Apply(r, Asked, null);
            (r.MemNeedMb, r.MemClean) = (i == 12 ? 2500 : 2000, true);   // one of them nearly fills its size
            return r;
        }).ToList();
        Assert.All(runs, r => Assert.Equal(2560, r.SizedMemMb));
        Parallel.ForEach(runs, new ParallelOptions { MaxDegreeOfParallelism = 12 },
            r => Sizing.Ran(History.KeyFor(r.Labels, r.Group), r));
        Assert.Equal(Sizing.CleanRuns, Sizing.Load(Directory.GetFiles(History.Dir, "*.size").Single()).Back);
    }

    [Fact]
    public void ALostStateOrAnOlderTmansIsReadAsNoCutGivenBack()
    {
        Switch("on");
        for (var i = 0; i < 6; i++) Run(2000);
        Run(2500);
        var f = Directory.GetFiles(History.Dir, "*.size").Single();
        Assert.Equal(8192, Run(2000).Booked);
        foreach (var text in new[] { "{", "{\"at\":0.64,\"before\":0.8,\"step\":0.2,\"runs\":3}", "{\"back\":99}" })
        {
            File.WriteAllText(f, text);
            Assert.Equal(3136, Run(2000).Booked);                        // 2500 × 1.25
        }
    }
}
