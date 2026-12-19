using Tman;
using Xunit;

namespace Tman.Tests;

/// <summary>Memory booked from what the same work needed (<see cref="Sizing"/>): down in steps, back at the first sign of need.</summary>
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
    static (long Booked, long? Sized) Run(long need, bool clean = true, long? cache = 0, long? project = null, string family = "a", string? kind = null)
    {
        var r = NewRun(family, kind);
        var booked = Sizing.Apply(r, Asked, project).MemMb;
        (r.PeakMemMb, r.WallSeconds, r.CpuSeconds, r.HeartbeatUtc) = (need, 10, 10, DateTime.UtcNow);
        (r.MemNeedMb, r.MemClean, r.ActiveCacheMb) = (need, clean, cache);
        History.Record(r);
        return (booked, r.SizedMemMb);
    }

    [Fact]
    public void OnBooksAFifthLessAtATime_FiveCleanRunsApart_DownToWhatTheWorkNeeds()
    {
        Switch("on");
        var booked = Enumerable.Range(0, 40).Select(i => Run(2000, family: "agent" + i).Booked).ToList();
        Assert.Equal(Enumerable.Repeat(8192L, 6), booked.Take(6));      // five to learn from, one measured at the asked size
        Assert.Equal(Enumerable.Repeat(6592L, 5), booked.Skip(6).Take(5));
        Assert.Equal(Enumerable.Repeat(5248L, 5), booked.Skip(11).Take(5));
        Assert.Equal(2304, booked[^1]);                                 // 2000 × 1.15, to 64 MB
    }

    [Fact]
    public void SizesKinds_BooksTheSizeOnlyForTheKindsNamed_AndObservesEveryOtherRun()
    {
        _home.WriteFile("tman.kdl", "scheduler {\n    sizes \"on\"\n    sizes-kinds \"test\" \"build\"\n}\n");
        var tests = Enumerable.Range(0, 40).Select(_ => Run(2000, family: "t", kind: "test")).ToList();
        var e2e = Enumerable.Range(0, 40).Select(_ => Run(2000, family: "e", kind: "e2e")).ToList();
        var bare = Enumerable.Range(0, 40).Select(_ => Run(2000, family: "u")).ToList();
        Assert.Equal(2304, tests[^1].Booked);                      // named: booked at its size
        Assert.All(e2e.Concat(bare), r => Assert.Equal(8192, r.Booked)); // not named, or no kind: what was asked
        Assert.Equal(2304, e2e[^1].Sized);                         // ... and still observed
        Assert.Equal(2304, bare[^1].Sized);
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
        Assert.Equal(2304, runs[^1].Sized);
        Switch("off");
        Assert.Equal((8192, null), Run(2000));
    }

    [Fact]
    public void OneRunNearItsSizeGivesTheCutBack_AndTheNextTryIsAWeekLaterAndHalfAsDeep()
    {
        var s = new Sizing.State { Runs = Sizing.CleanRuns };
        var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        Sizing.Advance(s, 8192, 8192, 2000, true, 2300, now);
        Assert.Equal(0.8, s.At);
        // it needs no clean run to take a cut back: a run that came this near is the evidence
        Sizing.Advance(s, 8192, 6592, 6300, false, 7245, now);
        Assert.Equal((1, 0.1), (s.At, s.Step));
        for (var i = 0; i < 20; i++) Sizing.Advance(s, 8192, 8192, 2000, true, 2300, now.AddDays(6));
        Assert.Equal(1, s.At);
        Sizing.Advance(s, 8192, 8192, 2000, true, 2300, now.AddDays(7));
        Assert.Equal(0.9, s.At);
    }

    [Fact]
    public void RunsThatWereNotCleanEarnNoCut_ButWhatTheyHeldCounts()
    {
        Switch("on");
        Assert.All(Enumerable.Range(0, 12).Select(_ => Run(2000, clean: false)), r => Assert.Equal((8192, null), r));
        foreach (var _ in Enumerable.Range(0, 5)) Run(1000);
        Run(5000, clean: false);
        for (var i = 0; i < 20; i++) Run(1000);
        Assert.Equal(5760, Run(1000).Booked);   // 5000 × 1.15
    }

    [Fact]
    public void AProjectsOwnFigureIsNeverCut_AndAnUnknownCacheIsAllowedAFixedAmount()
    {
        Switch("on");
        for (var i = 0; i < 40; i++) Run(2000, cache: null);
        Assert.Equal(6144, Run(2000, cache: null, project: 6144).Booked);
        Assert.Equal(2816, Run(2000, cache: null).Booked);              // 2300 + 512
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
            (r.MemNeedMb, r.MemClean) = (i == 12 ? 6500 : 2000, true);   // one of them nearly fills its size
            return r;
        }).ToList();
        Assert.All(runs, r => Assert.Equal(6592, r.SizedMemMb));
        Parallel.ForEach(runs, new ParallelOptions { MaxDegreeOfParallelism = 12 },
            r => Sizing.Ran(History.KeyFor(r.Labels, r.Group), r, DateTime.UtcNow));
        var state = Sizing.Load(Directory.GetFiles(History.Dir, "*.size").Single());
        Assert.Equal(0.1, state.Step);
        Assert.True(state.RestUntilUtc > DateTime.UtcNow.AddDays(6));
    }

    [Fact]
    public void ALostStateBooksTheAskedFigureAgain()
    {
        Switch("on");
        for (var i = 0; i < 20; i++) Run(2000);
        foreach (var f in Directory.GetFiles(History.Dir, "*.size")) File.WriteAllText(f, "{");
        Assert.Equal(8192, Run(2000).Booked);
    }
}
