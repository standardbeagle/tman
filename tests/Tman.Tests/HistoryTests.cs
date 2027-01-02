using System.Text.Json;
using Tman;
using Xunit;

namespace Tman.Tests;

/// <summary>
/// The per-key run history and the prediction it makes (<see cref="History"/>; README "Sizing and
/// charging a run"): bounded per key, pruned by age and count, keyed by the labels the caller sends,
/// and predicting memory, cores and time with the change factor and the docs-only scale.
/// </summary>
[Collection("cwd")]
[Trait("Tier", "long")]
public sealed class HistoryTests : IDisposable
{
    readonly TempDir _home = new();
    readonly TempDir _cwd = new();
    readonly string? _prevHome = Environment.GetEnvironmentVariable("TMAN_HOME");

    public HistoryTests() => Environment.SetEnvironmentVariable("TMAN_HOME", _home.Path);

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("TMAN_HOME", _prevHome);
        _home.Dispose();
        _cwd.Dispose();
    }

    static Dictionary<string, string> Work(string shape = "./test", string repo = "track", string? tests = null, bool docs = false)
    {
        var l = new Dictionary<string, string> { [History.RepoLabel] = repo, [History.FamilyLabel] = "t", [History.ShapeLabel] = shape };
        if (tests is not null) l[History.ChangeTests] = tests;
        if (docs) l[History.ChangeDocs] = "1";
        return l;
    }

    static RunRecord Finished(Dictionary<string, string> labels, long peakMb, double cpuSeconds, double wallSeconds, double peakCores = 8,
        RunState state = RunState.Exited) => new()
    {
        Id = Guid.NewGuid().ToString("N")[..12], Command = "sh", Args = [], Group = "g", State = state,
        PeakMemMb = peakMb, CpuSeconds = cpuSeconds, WallSeconds = wallSeconds, PeakCores = peakCores,
        HeartbeatUtc = DateTime.UtcNow, ExitCode = 0, Labels = new SortedDictionary<string, string>(labels, StringComparer.Ordinal),
    };

    [Fact]
    public void TheTimeARunStoodStill_IsNotLearnedAsItsLength()
    {
        for (var i = 0; i < 3; i++)
        {
            var r = Finished(Work(), 1000, 100, 160);
            r.RoomWaitedSeconds = 60;
            History.Record(r);
        }
        Assert.Equal(100, History.Predict(Work(), "g")!.WallSeconds);
    }

    [Fact]
    public void ARunIsRecordedUnderTheKeyItsLabelsName_AndOnlyTheLast32AreKept()
    {
        for (var i = 0; i < 40; i++) History.Record(Finished(Work(), 1000 + i, 100, 50));
        var files = Directory.GetFiles(History.Dir, "*.jsonl");
        Assert.Single(files);
        var lines = File.ReadAllLines(files[0]);
        Assert.Equal(History.Depth, lines.Length);
        Assert.Contains("\"peakMemMb\":1039", lines[^1]);
        Assert.Contains("\"peakMemMb\":1008", lines[0]);
    }

    /// <summary>
    /// The second run ends after the first has read the file and before it replaces it. Where an append keeps others out,
    /// the second waits for it; where it does not, the second is let finish first, and the first drops its line.
    /// </summary>
    [Fact]
    public async Task TwoRunsOfTheSameWorkEndingTogether_AreBothRecorded()
    {
        Task? second = null;
        await Task.Run(() =>
        {
            History.ReadForTest.Value = () =>
            {
                using (ExecutionContext.SuppressFlow()) second = Task.Run(() => History.Record(Finished(Work(), 5000, 100, 50)));
                if (!History.Appending) second.Wait();
            };
            History.Record(Finished(Work(), 1000, 100, 50));
        });
        await second!.WaitAsync(TimeSpan.FromSeconds(30));

        var lines = File.ReadAllLines(Assert.Single(Directory.GetFiles(History.Dir, "*.jsonl")));
        Assert.Equal(2, lines.Length);
        Assert.Contains(lines, l => l.Contains("\"peakMemMb\":5000"));
    }

    [Fact]
    public void AKilledOrNestedRunIsNotRecorded()
    {
        History.Record(Finished(Work(), 1000, 10, 10, state: RunState.Killed));
        var nested = Finished(Work(), 1000, 10, 10);
        nested.ParentId = "parent";
        History.Record(nested);
        Assert.False(Directory.Exists(History.Dir) && Directory.GetFiles(History.Dir, "*.jsonl").Length > 0);
    }

    [Fact]
    public void UnderTwoRuns_ThereIsNoPrediction_AndFromThreeItIsTheP90PeakTimesHeadroom()
    {
        History.Record(Finished(Work(), 3000, 400, 100));
        Assert.Null(History.Predict(Work(), "g"));
        History.Record(Finished(Work(), 3300, 200, 100));
        History.Record(Finished(Work(), 2000, 300, 120));
        var p = History.Predict(Work(), "g")!;
        Assert.Equal("key", p.Source);
        Assert.Equal(3, p.Runs);
        // the p90 of three peaks is the highest: 3300 x 1.1 = 3630, rounded up to 256 -> 3840
        Assert.Equal(3840, p.MemMb);
        // p90 of mean cores 4, 2, 2.5 is 4
        Assert.Equal(4, p.Cores);
        Assert.Equal(120, p.WallSeconds);
        Assert.Contains("3.8G: p90 peak 3.2G of 3 runs of this work × 1.1;", p.Why);
    }

    [Fact]
    public void AnOutlierPeakIsNotBooked_ButTheLatestRunsPeakIsAFloor()
    {
        // build3, 2026-12-17: booking 1.25 x the highest peak held 4.9x the core-hours runs used, and one
        // outlier sized every run after it
        History.Record(Finished(Work(), 9000, 400, 100));
        for (var i = 0; i < 19; i++) History.Record(Finished(Work(), 2180 - i * 10, 400, 100)); // the latest, 2000, is under the p90
        var p = History.Predict(Work(), "g")!;
        // peaks 2000..2180 and 9000: the nearest-rank p90 of twenty is the 18th, 2170. 2170 x 1.1 = 2387 -> 2560
        Assert.Equal(2560, p.MemMb);
        Assert.Contains("2.5G: p90 peak 2.1G of 20 runs of this work × 1.1;", p.Why);

        // the latest run grew past the p90: it is never booked under what it last needed
        History.Record(Finished(Work(), 7000, 400, 100));
        var grown = History.Predict(Work(), "g")!;
        Assert.Equal(7936, grown.MemMb); // 7000 x 1.1 = 7700 -> 7936
        Assert.Contains("latest run's peak 6.8G (over the p90 peak 2.1G of 21 runs of this work) × 1.1", grown.Why);
    }

    static Dictionary<string, string> Focus(Dictionary<string, string> l, string focus) { l[History.FocusLabel] = focus; return l; }

    [Fact]
    public void AFilteredRunLearnsOnlyFromFilteredRuns_AndAFullSuiteOnlyFromRunsNotKnownToBeFiltered()
    {
        // beagle-ab, 2026-12-20: a focused test run that peaks at 674 MB was predicted 5.2G, the p90 of the repository's full suites
        for (var i = 0; i < 5; i++) History.Record(Finished(Focus(Work("dotnet test"), "full"), 4700, 100, 100));
        Assert.Null(History.Predict(Focus(Work("dotnet test x"), "filtered"), "g"));   // nothing alike yet: the flag or the default books it
        for (var i = 0; i < 3; i++) History.Record(Finished(Focus(Work("dotnet test"), "filtered"), 600, 100, 100));
        var focused = History.Predict(Focus(Work("dotnet test x"), "filtered"), "g")!;
        Assert.Equal(768, focused.MemMb);   // 600 x 1.1 = 660 -> 768
        var full = History.Predict(Focus(Work("dotnet test x"), "full"), "g")!;
        Assert.Equal(5376, full.MemMb);     // 4700 x 1.1 = 5170 -> 5376
        // a run that says nothing of its focus is predicted as before, from every run
        Assert.Equal(5376, History.Predict(Work("dotnet test x"), "g")!.MemMb);
    }

    static Dictionary<string, string> Since(string? word, string name = "t")
    {
        var l = Named(Work(), name);
        if (word is not null) l["size.since"] = word;
        return l;
    }

    [Fact]
    public void FromTheFifthRunSinceAChange_OnlyThoseSizeTheNext_AndOneThatNeedsMoreRaisesItAtOnce()
    {
        for (var i = 0; i < 10; i++) History.Record(Finished(Since(null), 8000, 400, 100));
        for (var i = 0; i < 4; i++) History.Record(Finished(Since("smaller-pages"), 3000, 400, 100));
        for (var i = 0; i < 5; i++)   // stopped in the build: they say nothing of the peak
        {
            var broken = Finished(Since("smaller-pages"), 600, 40, 10);
            broken.ExitCode = 1;
            History.Record(broken);
        }
        Assert.Equal(8960, History.Predict(Since("smaller-pages"), "g")!.MemMb);   // 8000 x 1.1 = 8800 -> 8960: four say too little
        History.Record(Finished(Since("smaller-pages"), 3000, 400, 100));
        var p = History.Predict(Since("smaller-pages"), "g")!;
        Assert.Equal((3328, 10), (p.MemMb, p.Runs));   // 3000 x 1.1 = 3300 -> 3328; what failed counts as it always did, once there are five
        Assert.Contains("10 runs of this work since \"smaller-pages\"", p.Why);
        Assert.Equal(8960, History.Predict(Since("another"), "g")!.MemMb);   // a new word starts its own count

        History.Record(Finished(Since("smaller-pages"), 5000, 400, 100));
        Assert.Equal(5632, History.Predict(Since("smaller-pages"), "g")!.MemMb);   // 5000 x 1.1 = 5500 -> 5632
    }

    [Fact]
    public void ACheckoutFromBeforeTheChange_IsNotSizedByTheRunsSince()
    {
        for (var i = 0; i < 3; i++) History.Record(Finished(Since(null), 8000, 400, 100));
        for (var i = 0; i < 28; i++) History.Record(Finished(Since("smaller-pages"), 3000, 400, 100));
        Assert.Equal(8960, History.Predict(Since(null), "g")!.MemMb);   // with all 31 the p90 and the latest are both 3000
    }

    [Fact]
    public void ACheckoutFromBeforeTheChange_WhoseNameRanMostlyTheNewOne_LooksToOtherNames()
    {
        for (var i = 0; i < 3; i++) History.Record(Finished(Since(null, "other" + i), 8000, 400, 100));
        for (var i = 0; i < 2; i++) History.Record(Finished(Since(null, "mine"), 7000, 400, 100));
        for (var i = 0; i < 30; i++) History.Record(Finished(Since("smaller-pages", "mine"), 3000, 400, 100));
        var p = History.Predict(Since(null, "mine"), "g")!;
        Assert.Equal(("shape", 5, 8960), (p.Source, p.Runs, p.MemMb));
    }

    [Fact]
    public void ANewNameLearnsFromTheRunsSinceTheChange_AndANameWithOlderRunsOnlyFromItsOwn()
    {
        for (var i = 0; i < 3; i++) History.Record(Finished(Since(null, "mine"), 8000, 400, 100));
        for (var i = 0; i < 5; i++) History.Record(Finished(Since("smaller-pages", "agent" + i), 3000, 400, 100));
        var fresh = History.Predict(Since("smaller-pages", "fresh"), "g")!;
        Assert.Equal(("shape", 5, 3328), (fresh.Source, fresh.Runs, fresh.MemMb));
        Assert.Equal(8960, History.Predict(Since(null, "fresh"), "g")!.MemMb);
        // the same command can be a small part of the suite under another name: it does not replace what this name needed
        Assert.Equal(8960, History.Predict(Since("smaller-pages", "mine"), "g")!.MemMb);
    }

    [Fact]
    public void AFullSuiteIsNotSizedByFilteredRunsSinceTheChange()
    {
        for (var i = 0; i < 3; i++) History.Record(Finished(Focus(Since(null), "full"), 8000, 400, 100));
        for (var i = 0; i < 5; i++) History.Record(Finished(Focus(Since("smaller-pages"), "filtered"), 600, 400, 100));
        var full = History.Predict(Focus(Since("smaller-pages"), "full"), "g")!;
        Assert.Equal(("key", 8960), (full.Source, full.MemMb));
        Assert.Equal(768, History.Predict(Focus(Since("smaller-pages"), "filtered"), "g")!.MemMb);
    }

    [Theory]
    [InlineData(0, 4352)]   // 3900 x 1.1 = 4290 -> 4352, as before the word: not the 1280 of the builds
    [InlineData(2, 8192)]   // 7300 x 1.1 = 8030 -> 8192: what its own kind needed
    public void ACheckoutFromBeforeTheChange_WithTooFewRunsOfItsKind_IsNotSizedByOtherCommands(int ofItsKind, long memMb)
    {
        static Dictionary<string, string> Suite(string? word)
        {
            var l = Work("dotnet test");
            if (word is not null) l["size.since"] = word;
            return l;
        }
        for (var i = 0; i < 30; i++) History.Record(Finished(Work("dotnet build"), 1000, 400, 100));
        for (var i = 0; i < ofItsKind; i++) History.Record(Finished(Suite(null), 7300, 400, 100));
        for (var i = 0; i < 25; i++) History.Record(Finished(Suite("smaller-pages"), 3900, 400, 100));   // so many that the p90 of all is theirs
        Assert.Equal(memMb, History.Predict(Suite(null), "g")!.MemMb);
    }

    [Fact]
    public void ACheckoutFromBeforeTheChange_WhoseOwnRunIsOutOfThePool_IsNotSizedByOtherCommands()
    {
        static Dictionary<string, string> Suite(string name, string? word)
        {
            var l = Named(Work("dotnet test"), name);
            if (word is not null) l["size.since"] = word;
            return l;
        }
        History.Record(Finished(Suite("mine", null), 7300, 400, 100));
        for (var i = 0; i < 9; i++) History.Record(Finished(Suite("mine", "smaller-pages"), 3900, 400, 100));
        for (var i = 0; i < 128; i++) History.Record(Finished(Suite("other" + i % 4, "smaller-pages"), 3900, 400, 100));
        for (var i = 0; i < 120; i++) History.Record(Finished(Named(Work("dotnet build"), "build" + i % 4), 1000, 400, 100));
        Assert.Equal(4352, History.Predict(Suite("mine", null), "g")!.MemMb);   // as before the word; the builds alone say 1280
    }

    [Fact]
    public void ACheckoutFromBeforeTheChange_WithOnlyTwoRunsSinceIt_IsSizedByThose()
    {
        for (var i = 0; i < 2; i++) History.Record(Finished(Since("smaller-pages"), 3900, 400, 100));
        var p = History.Predict(Since(null), "g")!;
        Assert.Equal(("few", 5120), (p.Source, p.MemMb));   // 3900 x 1.25 = 4875 -> 5120, as before the word
    }

    [Fact]
    public void AnEmptyWordIsNone()
    {
        for (var i = 0; i < 3; i++) History.Record(Finished(Since(""), 8000, 400, 100));
        for (var i = 0; i < 28; i++) History.Record(Finished(Since("smaller-pages"), 3000, 400, 100));
        Assert.Equal(8960, History.Predict(Since(null), "g")!.MemMb);
    }

    static Dictionary<string, string> Named(Dictionary<string, string> l, string name) { l[History.FamilyLabel] = name; return l; }

    /// <summary>Rewrites every history line without its "focused" field, as tman 0.27 filed them.</summary>
    static void FiledBeforeFocusWasKept()
    {
        foreach (var file in Directory.GetFiles(History.Dir, "*.jsonl"))
            File.WriteAllLines(file, File.ReadAllLines(file).Select(line =>
            {
                var node = System.Text.Json.Nodes.JsonNode.Parse(line)!.AsObject();
                node.Remove("focused");
                return node.ToJsonString();
            }));
    }

    [Fact]
    public void ARunFiledBeforeFocusWasKept_CountsForAFilteredRunOfItsShape_ButNotInThePool()
    {
        // beagle-ab, 2026-12-21: 16 `tman testf` runs of beagle-term, each under its own run name, filed by 0.27 with no focus. testf builds
        // before it filters: peak 3.3G, ~5.6 cores, ~350 s. 0.28 left them out for a filtered run, so the next one booked 1 core and 1G.
        for (var i = 0; i < 16; i++)
            History.Record(Finished(Named(Work("tman_testf", "beagle-term"), $"branch{i}"), 3300, 5.6 * 350, 350));
        // the pool's other python3 work: a full suite, as the one-file pytest's pool held (dev-setup, 2026-12-21)
        for (var i = 0; i < 5; i++)
            History.Record(Finished(Named(Work("python3_-m_pytest", "beagle-term"), $"suite{i}"), 1200, 3.6 * 2000, 2000));
        FiledBeforeFocusWasKept();

        var testf = History.Predict(Focus(Named(Work("tman_testf", "beagle-term"), "pr628-merge"), "filtered"), "g")!;
        Assert.Equal("shape", testf.Source);
        Assert.Equal(3840, testf.MemMb);   // 3300 x 1.1 = 3630 -> 3840
        Assert.Equal(5.6, testf.Cores, 1);
        // the stem and the pool stay strict: a one-file pytest is not sized by the repository's other python3 runs
        Assert.Null(History.Predict(Focus(Named(Work("python3_-m_pytest_test_one.py", "beagle-term"), "one"), "filtered"), "g"));

        // once its shape has runs known to be filtered, those alone predict it
        for (var i = 0; i < 3; i++)
            History.Record(Finished(Focus(Named(Work("tman_testf", "beagle-term"), $"focused{i}"), "filtered"), 600, 100, 100));
        Assert.Equal(768, History.Predict(Focus(Named(Work("tman_testf", "beagle-term"), "pr629"), "filtered"), "g")!.MemMb);
    }

    [Fact]
    public void ARunsFocusIsItsLabel_ElseWhatItsCommandLineSays()
    {
        var run = Finished(Work(), 1, 1, 1);
        run.Command = "bash";
        run.Args = ["-c", "dotnet test tests/A.csproj --filter \"FullyQualifiedName~Inbox\" 2>&1 | tail"];
        Assert.True(History.FocusOf(null, run));
        run.Args = ["-c", "dotnet test tests/A.csproj"];
        Assert.False(History.FocusOf(null, run));
        Assert.True(History.FocusOf(Focus(Work(), "filtered"), run));
        Assert.Null(History.FocusOf(Work(), null));
        Assert.True(WorkIdentity.Filtered("pytest", ["-q", "-k", "lend"]));
        Assert.True(WorkIdentity.Filtered("npx", ["playwright", "test", "--grep=inbox"]));
        Assert.True(WorkIdentity.Filtered("tman", ["testf", "FullyQualifiedName~X"]));
        Assert.False(WorkIdentity.Filtered("dotnet", ["build", "-c", "Release"]));
        // what it is filed with
        History.Record(Focus(Work(), "filtered") is var l ? Finished(l, 500, 10, 10) : null!);
        Assert.Contains("\"focused\":true", File.ReadAllText(Directory.GetFiles(History.Dir, "*.jsonl")[0]));
    }

    [Fact]
    public void AKeyWithFewRunsFallsBackOnItsRepositorysPool_AndAnotherRepoIsNotPooled()
    {
        for (var i = 0; i < 3; i++) History.Record(Finished(Work("dotnet test"), 2048, 100, 100));
        for (var i = 0; i < 5; i++) History.Record(Finished(Work("./build", repo: "other"), 9000, 100, 100));
        var p = History.Predict(Work("dotnet format"), "g")!;
        Assert.Equal("pooled", p.Source);
        Assert.Equal(2304, p.MemMb); // 2048 x 1.1 = 2252.8 -> 2304
        Assert.Contains("p90 peak 2.0G of 3 pooled runs of the repository's dotnet commands", p.Why);
        Assert.Null(History.Predict(Work("dotnet format", repo: "third"), "g"));
    }

    // files in a /tmp that is memory are in no process: the kernel's figure has them, the processes' peak does not
    [Theory]
    [InlineData(2, null, "few", 2560)]       // 2000 x 1.25
    [InlineData(2, 4000L, "few", 5120)]      // 4000 x 1.25 = 5000 -> 5120
    [InlineData(3, 4000L, "key", 4608)]      // 4000 x 1.1 = 4400 -> 4608
    [InlineData(3, 500L, "key", 2304)]       // the processes held more: pages they share are counted for each, and the booking stays on the safe side
    public void WhatARunCouldNotGiveBack_SizesTheNextOne_WhereItIsMoreThanItsProcessesHeld(int runs, long? needMb, string source, long books)
    {
        for (var i = 0; i < runs; i++)
        {
            var r = Finished(Work(), 2000, 100, 100);
            r.MemNeedMb = needMb;
            History.Record(r);
        }
        var p = History.Predict(Work(), "g")!;
        Assert.Equal((source, books), (p.Source, p.MemMb));
    }

    [Fact]
    public void ACommandWithTwoRunsAndNoPool_BooksItsHighestPeakPlusAQuarter_AndNoCores()
    {
        Assert.Null(History.Predict(Work(), "g"));
        History.Record(Finished(Work(), 4000, 400, 100));
        Assert.Null(History.Predict(Work(), "g")); // one run says too little: the default stands
        History.Record(Finished(Work(), 1000, 300, 60));
        var p = History.Predict(Work(), "g")!;
        Assert.Equal(("few", 2), (p.Source, p.Runs));
        Assert.Equal(5120, p.MemMb); // 4000 x 1.25 = 5000 -> 5120: the highest, not the latest or the median
        Assert.Equal((0, 100), (p.Cores, p.WallSeconds));
        Assert.Contains("highest peak 3.9G of this command's 2 runs × 1.25", p.Why);

        History.Record(Finished(Work(), 1000, 300, 60));
        Assert.Equal("key", History.Predict(Work(), "g")!.Source); // the third: predicted as any other work
    }

    [Fact]
    public void TwoRunsBookMemory_AndTheCoresStayTheDefaults()
    {
        History.Record(Finished(Work(), 4000, 400, 100));
        History.Record(Finished(Work(), 3000, 400, 100));
        var queue = new NamedQueue("q", Cores: 16, MemMb: 32 * 1024, TimeSpan.FromHours(1), 3, 1024);
        var run = Finished(Work(), 0, 0, 0);
        run.State = RunState.Queued;
        Assert.Equal(new Admission.AdmissionCost(3, 5120), Admission.ExpectedCost(run, queue, null, null));
        Assert.Equal("few", run.Prediction!.Source);
        Assert.Equal(new Admission.AdmissionCost(3, 8192), Admission.ExpectedCost(run, queue, null, 8192)); // an alias's mem is a floor, as under any prediction
    }

    // mean cores of each earlier run, how much of its time its CPU cap slowed it, and whether its CPU was judged at all
    [Theory]
    [InlineData(2.0, 1.61, 0.0, true, 2.5)]     // the higher mean x 1.25, whichever run it was
    [InlineData(1.61, 2.0, 20.0, true, 2.5)]    // slowed by no more than a fifth still counts
    [InlineData(1.0, 1.61, 0.0, true, 2.02)]    // 2.0125: never rounded under what it is, or a caller's whole cores would be one short
    [InlineData(2.0, 1.61, 20.1, true, 0.0)]    // its cap, not its need
    [InlineData(2.0, 1.61, 0.0, null, 0.0)]     // not measured
    [InlineData(2.0, 1.61, 0.0, false, 2.5)]    // it waited for a CPU now and then: how much is the share above
    [InlineData(2.0, 1.61, null, false, 2.5)]   // no cap to be slowed by, on a crowded machine
    public async Task TwoRuns_AnswerTheirHigherMeanPlusAQuarter_UnlessOneWasSlowedOrNotMeasured(double first, double second, double? slowedPct, bool? clean, double cores)
    {
        void Record(double mean, double? pct, bool? verdict)
        {
            var r = Finished(Work(), 1000, mean * 100, 100);
            (r.CpuThrottledPct, r.CpuClean) = (pct, verdict);
            History.Record(r);
        }
        Record(first, 0, true);
        Assert.Equal(JsonValueKind.Null, (await Predicted()).ValueKind);   // one alone says nothing
        Record(second, slowedPct, clean);
        var p = await Predicted();
        Assert.Equal(("few", 1280, cores), (p.GetProperty("source").GetString(), p.GetProperty("memMb").GetInt64(), p.GetProperty("cores").GetDouble()));

        async Task<JsonElement> Predicted()
        {
            var ran = await TmanProcess.Run(_home.Path, _cwd.Path, null, ["predict", "--json", .. Work().SelectMany(l => new[] { "--label", $"{l.Key}={l.Value}" })]);
            return JsonDocument.Parse(ran.Out).RootElement.GetProperty("predicted");
        }
    }

    [Fact]
    public void ARunSlowedByACapOutsideItsOwnCgroup_DoesNotSayItsCores()
    {
        for (var i = 0; i < 2; i++)
        {
            var r = Finished(Work(), 1000, 100, 100 + i);
            (r.CpuClean, r.ThrottledSeconds) = (false, i * 30);   // seconds are all that is read of such a cap
            History.Record(r);
        }
        Assert.Equal(("few", 0.0), (History.Predict(Work(), "g")!.Source, History.Predict(Work(), "g")!.Cores));
    }

    [Fact]
    public void TwoRunsThatHardlyUsedACpu_AnswerTheLeastThereIs_AndNotThatNothingIsKnown()
    {
        for (var i = 0; i < 2; i++)
        {
            var r = Finished(Work(), 1000, 0.1, 30 + i);   // a mean of 0.00
            r.CpuClean = true;
            History.Record(r);
        }
        var p = History.Predict(Work(), "g")!;
        Assert.Equal(("few", 0.01), (p.Source, p.Cores));
        Assert.Contains("0.01 cores (highest mean 0.0 × 1.25)", p.Why);
    }

    [Fact]
    public void AFewRunsUnderOneNameJoinTheSameCommandUnderOtherNames_BeforeTheRepositoryPool()
    {
        var named = (string family) => new Dictionary<string, string>(Work()) { [History.FamilyLabel] = family };
        History.Record(Finished(named("tr-target"), 3000, 100, 100));
        History.Record(Finished(named("svcstart"), 3200, 100, 100));
        History.Record(Finished(named("runtmp"), 2800, 100, 100));
        History.Record(Finished(Work("dotnet build"), 9000, 100, 100));
        var p = History.Predict(named("new-agent"), "g")!;
        Assert.Equal("shape", p.Source);
        Assert.Equal(3, p.Runs);
        Assert.Equal(3584, p.MemMb); // 3200 x 1.1 = 3520 -> 3584; the build's 9000 is another command
        Assert.Contains("3 runs of this command under any run name", p.Why);
    }

    [Fact]
    public void APooledPredictionBooksThePoolsP90Peak_ButNeverUnderThisCommandsOwnFewPeaks()
    {
        for (var i = 0; i < 9; i++) History.Record(Finished(Work("pnpm_lint"), 1000, 100, 100));
        History.Record(Finished(Work("pnpm_build"), 5000, 100, 100));
        // the release tier: one run of its own, at 13G, among the repository's other pnpm commands
        var release = Work("pnpm_test-release");
        Assert.Equal(1024 + 256, History.Predict(Work("pnpm_other"), "g")!.MemMb); // p90 of ten is 1000, not the 5000
        History.Record(Finished(release, 13000, 100, 100));
        var p = History.Predict(release, "g")!;
        Assert.Equal("pooled", p.Source);
        Assert.Equal(14336, p.MemMb); // 13000 x 1.1 = 14300 -> 14336
        Assert.Contains("highest peak 12.7G of this command's 1 runs", p.Why);
    }

    [Fact]
    public void APooledPredictionPoolsOnlyTheRepositorysRunsOfTheSameProgram()
    {
        // beagle-ab, 2026-12-07: `echo hi` was predicted 7.8G, the p90 peak of the repository's test suites
        for (var i = 0; i < 6; i++) History.Record(Finished(Work("dotnet_test", tests: "5"), 6000, 100, 100));
        Assert.Null(History.Predict(Work("echo_hi"), "g"));
        var p = History.Predict(Work("dotnet_build"), "g")!;
        Assert.Equal("pooled", p.Source);
        Assert.Contains("pooled runs of the repository's dotnet commands", p.Why);
    }

    [Fact]
    public void ANewCommandIsPredictedFromItsProgramAndFirstWord_BeforeTheWholePool()
    {
        // agnt, 2026-12-20: `go vet ./internal/mocks` under a new run name fell to the pool of every go command (3.8G for a 2G vet)
        for (var i = 0; i < 4; i++) History.Record(Finished(Work("go_vet_./internal/daemon", repo: "agnt"), 1800, 100, 100));
        History.Record(Finished(Work("go_vet", repo: "agnt"), 2000, 100, 100));
        for (var i = 0; i < 6; i++) History.Record(Finished(Work("go_test_./...", repo: "agnt"), 7000, 100, 100));
        var p = History.Predict(Work("go_vet_./internal/mocks", repo: "agnt"), "g")!;
        Assert.Equal(("stem", 5), (p.Source, p.Runs));
        Assert.Equal(2304, p.MemMb);   // the vets' 2000 x 1.1 = 2200 -> 2304, not the tests' 7000
        Assert.Contains("5 runs of the repository's `go vet` commands", p.Why);
        Assert.Null(p.RestPeakMb);

        History.StemRule = false;
        try { Assert.Equal("pooled", History.Predict(Work("go_vet_./internal/mocks", repo: "agnt"), "g")!.Source); }
        finally { History.StemRule = true; }
    }

    [Fact]
    public void ACommandOfTwoWordsHasNoStemOfItsOwn_AndAStemOfTooFewRunsFallsToThePool()
    {
        Assert.Equal("go_vet", History.StemOf("agnt|f|go_vet_./internal/mocks|12c"));
        Assert.Equal("go_vet", History.StemOf("agnt|f|go_vet|12c"));
        Assert.Null(History.StemOf("agnt|f|./test|12c"));
        Assert.Null(History.StemOf("bucket|x@/w|12c"));
        for (var i = 0; i < 2; i++) History.Record(Finished(Work("go_vet_./a", repo: "agnt"), 1800, 100, 100));
        for (var i = 0; i < 6; i++) History.Record(Finished(Work("go_test_./...", repo: "agnt"), 7000, 100, 100));
        Assert.Equal("pooled", History.Predict(Work("go_vet_./b", repo: "agnt"), "g")!.Source);
    }

    [Fact]
    public void APooledPredictionIsNeverScaledByTheChange()
    {
        // build3, 2026-12-07: a 6G pooled p90 x a change factor of 1.7 x 1.25 (the headroom then) booked the 12.8G head that 16 runs
        // waited behind. The pool is other commands; its median of test projects says nothing about this one
        for (var i = 0; i < 6; i++) History.Record(Finished(Work("dotnet_test", tests: "2"), 6000, 400, 100));
        var p = History.Predict(Work("dotnet_test_X", tests: "40"), "g")!;
        Assert.Equal("stem", p.Source);   // the same program and first word: other commands too, so no more scaled than a pool
        Assert.Equal(1.0, p.Factor);
        Assert.Equal(6656, p.MemMb);   // 6000 x 1.1 = 6600 -> 6656, not doubled
        Assert.Equal(100, p.WallSeconds);
    }

    [Fact]
    public void TheChangeFactorIsTestProjectsOverTheHistoryMedian_BoundedHalfToTwo_AndScalesNothing()
    {
        for (var i = 0; i < 4; i++) History.Record(Finished(Work(tests: "4"), 2000, 400, 100));
        var wide = History.Predict(Work(tests: "40"), "g")!;
        Assert.Equal(2.0, wide.Factor);
        // nor duration: it predicted duration worse than the runs' own p90 (History.FactorOnTime)
        Assert.Equal(100, wide.WallSeconds);
        // cores are never scaled: more test projects run one after another, longer, not wider. One runner (2026-12-20) booked a
        // test gate 4.7 cores at 4 test projects and 7.1 at 6 for a 3.5-core p90 mean, its test phase measured at 0.77
        Assert.Equal(4, wide.Cores);
        Assert.Equal(2304, wide.MemMb); // memory is never scaled: 2000 x 1.1 = 2200 -> 2304
        var narrow = History.Predict(Work(tests: "1"), "g")!;
        Assert.Equal(0.5, narrow.Factor);
        Assert.Equal(100, narrow.WallSeconds);
        Assert.Equal(4, narrow.Cores);
        Assert.Equal(2304, narrow.MemMb);
        Assert.Contains("1 test projects vs median 4, which scales nothing", narrow.Why);
        Assert.Equal(1.0, History.Predict(Work(), "g")!.Factor);
    }

    [Fact]
    public void ADocsOnlyChangeScalesTimeByAThird_AndLeavesMemoryAndCores()
    {
        for (var i = 0; i < 3; i++) History.Record(Finished(Work(tests: "4"), 2000, 400, 100));
        var p = History.Predict(Work(tests: "0", docs: true), "g")!;
        Assert.Equal(1.0, p.Factor);
        Assert.Equal(30, p.WallSeconds);
        Assert.Equal(2304, p.MemMb);
        Assert.Equal(4, p.Cores);
        Assert.Contains("docs-only", p.Why);
    }

    [Fact]
    public void TheSweepDropsKeysUnusedThirtyDays_AndKeepsAtMost2000()
    {
        History.Record(Finished(Work("old"), 100, 1, 1));
        History.Record(Finished(Work("new"), 100, 1, 1));
        var old = Directory.GetFiles(History.Dir, "*.jsonl").Single(f => File.ReadAllText(f).Contains("|old|"));
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-31));
        Assert.Equal(1, History.Sweep(force: true));
        Assert.Single(Directory.GetFiles(History.Dir, "*.jsonl"));

        for (var i = 0; i < History.MaxKeys + 5; i++)
            File.WriteAllText(Path.Combine(History.Dir, $"x-{i}.jsonl"), "");
        History.Sweep(force: true);
        Assert.Equal(History.MaxKeys, Directory.GetFiles(History.Dir, "*.jsonl").Length);
        // at most once an hour unless forced
        File.WriteAllText(Path.Combine(History.Dir, "late.jsonl"), "");
        Assert.Equal(0, History.Sweep());
    }

    [UnixFact("probes this test's own pid as the queued run's runner")]
    public void AdmissionBooksThePrediction_WithTheDeclaredCostAsAFloor_AndTheQueueShowsBoth()
    {
        for (var i = 0; i < 3; i++) History.Record(Finished(Work(), 2320, 400, 100)); // x 1.1 = 2552 -> 2560
        var queue = new NamedQueue("q", Cores: 16, MemMb: 32 * 1024, TimeSpan.FromHours(1), 1, 1024);
        var run = Finished(Work(), 0, 0, 0);
        run.State = RunState.Queued;
        var cost = Admission.ExpectedCost(run, queue, aliasCores: 6, aliasMemMb: 1024);
        Assert.Equal(6, cost.Cores);        // the declared 6 over the predicted 4
        Assert.Equal(2560, cost.MemMb);     // the predicted 2.5G over the declared 1G
        Assert.NotNull(run.Prediction);

        run.AdmittedCores = cost.Cores;
        run.AdmittedMemMb = cost.MemMb;
        run.Queue = "q";
        run.QueuedUtc = run.StartedUtc = DateTime.UtcNow;
        var me = ProcUtil.OwnStart();
        run.RunnerPid = Environment.ProcessId;
        run.RunnerStartUtc = me.Utc;
        run.RunnerStartTicks = me.Ticks;
        Store.Save(run);
        var snap = QueueReport.Take(queue, Store.LoadAll(), null, null, DateTime.UtcNow, null, Capacity.Current());
        var json = QueueReport.Json([snap], new SortedDictionary<string, string>(), DateTime.UtcNow, Capacity.Current());
        var waiter = JsonDocument.Parse(json).RootElement.GetProperty("queues")[0].GetProperty("waiting")[0];
        Assert.Equal(6, waiter.GetProperty("cores").GetDouble());
        Assert.Equal(4, waiter.GetProperty("predicted").GetProperty("cores").GetDouble());
        Assert.Equal(2560, waiter.GetProperty("predicted").GetProperty("memMb").GetInt64());
        Assert.Equal(3, waiter.GetProperty("predicted").GetProperty("runs").GetInt32());
        var text = QueueReport.Text([snap], new SortedDictionary<string, string>(), DateTime.UtcNow);
        Assert.Contains("predicted 4 cores, 2.5GB, booked 6 cores, 2.5GB", text);
    }

    [Fact]
    public async Task ARunRecordsItsHistory_AndTmanPredictReadsIt()
    {
        var env = new Dictionary<string, string> { ["TMAN_LABELS"] = "repo=demo,size.family=t,size.shape=sh" };
        for (var i = 0; i < 3; i++)
        {
            // a run is recorded only once its memory was sampled above zero, and a bare `sleep` reads as 0 MB
            // on a slow runner (Intel macOS): hold ~8 MB for longer than one sample interval
            var r = await TmanProcess.Run(_home.Path, _cwd.Path, env, "run", "--no-queue", "--", "sh", "-c",
                "x=$(head -c 8000000 /dev/zero | tr '\\0' a); sleep 4; echo ${#x} >/dev/null");
            Assert.Equal(0, r.Exit);
        }
        var p = await TmanProcess.Run(_home.Path, _cwd.Path, null, "predict", "--json",
            "--label", "repo=demo", "--label", "size.family=t", "--label", "size.shape=sh");
        Assert.Equal(0, p.Exit);
        using var doc = JsonDocument.Parse(p.Out);
        var predicted = doc.RootElement.GetProperty("predicted");
        Assert.Equal(JsonValueKind.Object, predicted.ValueKind);
        Assert.Equal(3, predicted.GetProperty("runs").GetInt32());
        Assert.True(predicted.GetProperty("memMb").GetInt64() >= 256);
        Assert.StartsWith("demo|t|sh|", doc.RootElement.GetProperty("key").GetString());
    }
}
