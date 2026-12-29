using Tman;
using Xunit;

namespace Tman.Tests;

/// <summary>
/// An unlabelled run's repository and argument shape (<see cref="WorkIdentity"/>), and the fallback they give a bucket key with too
/// few runs of its own (<see cref="History.Predict"/>): worktrack's hardset gives every attempt its own run name and its own clone.
/// </summary>
[Collection("cwd")]
public sealed class WorkIdentityTests : IDisposable
{
    readonly TempDir _home = new();
    readonly TempDir _tree = new();
    readonly string? _prevHome = Environment.GetEnvironmentVariable("TMAN_HOME");

    public WorkIdentityTests() => Environment.SetEnvironmentVariable("TMAN_HOME", _home.Path);

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("TMAN_HOME", _prevHome);
        _home.Dispose();
        _tree.Dispose();
    }

    [Theory]
    [InlineData("git@github.com:standardbeagle/BifrostQL.git", "github.com/standardbeagle/bifrostql")]
    [InlineData("https://github.com/standardbeagle/track", "github.com/standardbeagle/track")]
    [InlineData("ssh://git@github.com/standardbeagle/track.git/", "github.com/standardbeagle/track")]
    [InlineData("/srv/git/track.git", "/srv/git/track")]
    public void AnOriginHasOneSpellingPerRepository(string url, string expected) =>
        Assert.Equal(expected, WorkIdentity.NormaliseUrl(url));

    [Theory]
    [InlineData(new[] { "test", "tests/X.Test", "--no-build", "--filter", "FullyQualifiedName~Y" }, "dotnet test tests/X.Test --no-build --filter *")]
    [InlineData(new[] { "test", "tests/X.Test", "--filter", "FullyQualifiedName~Z|FullyQualifiedName~W" }, "dotnet test tests/X.Test --filter *")]
    [InlineData(new[] { "test", "-f", "net10.0" }, "dotnet test -f *")]
    [InlineData(new[] { "build", "--tier=db" }, "dotnet build --tier=*")]
    public void AnArgumentShapeKeepsSubcommandsPathsAndFlags_AndDropsValues(string[] args, string expected) =>
        Assert.Equal(expected, WorkIdentity.ArgShape("/usr/bin/dotnet", args));

    [Fact]
    public void AFilteredScriptRunIsOneShape_AndTheBareRunAnother()
    {
        var script = "/home/u/wt/task/arm/build-and-test.sh";
        Assert.Equal("build-and-test.sh", WorkIdentity.ArgShape(script, []));
        Assert.Equal("build-and-test.sh *", WorkIdentity.ArgShape(script, ["FullyQualifiedName~Worktrack.Tests.Lease"]));
        Assert.Equal("build-and-test.sh *", WorkIdentity.ArgShape(script, ["A_halt_whose_row_wins_the_race"]));
        Assert.Equal("sh tests/postgres/admit-test.sh * --select *",
            WorkIdentity.ArgShape("/usr/bin/sh", ["tests/postgres/admit-test.sh", "2", "--select", "tests/A.cs", "tests/B.cs"]));
        Assert.Equal("bash scripts/x.sh", WorkIdentity.ArgShape("/bin/bash", ["/home/u/wt/scripts/x.sh"], "/home/u/wt"));
    }

    void Git(string dir, string config)
    {
        Directory.CreateDirectory(Path.Combine(dir, ".git"));
        File.WriteAllText(Path.Combine(dir, ".git", "config"), config);
    }

    const string Core = "[core]\n\trepositoryformatversion = 0\n";

    [Fact]
    public void ARepositoryIsItsOrigin_ASubdirectoryIsMarked_AndALinkedWorktreeReadsTheCommonConfig()
    {
        var main = Path.Combine(_tree.Path, "track");
        Git(main, Core + "[remote \"upstream\"]\n\turl = https://example.com/fork\n[remote \"origin\"]\n\turl = git@github.com:sb/track.git\n");
        Directory.CreateDirectory(Path.Combine(main, "v2", "src"));
        Assert.Equal("github.com/sb/track", WorkIdentity.RepoOf(main));
        Assert.Equal("github.com/sb/track#v2", WorkIdentity.RepoOf(Path.Combine(main, "v2")));

        var linked = Path.Combine(_tree.Path, "track.tasks", "t1");
        Directory.CreateDirectory(linked);
        var gitDir = Path.Combine(main, ".git", "worktrees", "t1");
        Directory.CreateDirectory(gitDir);
        File.WriteAllText(Path.Combine(gitDir, "commondir"), "../..\n");
        File.WriteAllText(Path.Combine(linked, ".git"), "gitdir: " + gitDir + "\n");
        Assert.Equal("github.com/sb/track", WorkIdentity.RepoOf(linked));
    }

    [Fact]
    public void ACloneWithItsRemoteRemovedIsTheRepositoryItBorrowsObjectsFrom()
    {
        var src = Path.Combine(_tree.Path, "src", "bifrost");
        Git(src, Core + "[remote \"origin\"]\n\turl = git@github.com:sb/BifrostQL.git\n");
        Directory.CreateDirectory(Path.Combine(src, ".git", "objects"));
        foreach (var arm in new[] { "a1", "a2" })
        {
            var clone = Path.Combine(_tree.Path, "wt", "task", arm);
            Git(clone, Core);
            Directory.CreateDirectory(Path.Combine(clone, ".git", "objects", "info"));
            File.WriteAllText(Path.Combine(clone, ".git", "objects", "info", "alternates"), Path.Combine(src, ".git", "objects") + "\n");
            Assert.Equal("github.com/sb/bifrostql", WorkIdentity.RepoOf(clone));
        }
        var lone = Path.Combine(_tree.Path, "lone");
        Git(lone, Core);
        Assert.Equal("dir:" + Canon.Dir(Path.Combine(lone, ".git")), WorkIdentity.RepoOf(lone));
        Assert.Null(WorkIdentity.RepoOf(Path.GetPathRoot(_tree.Path)));
    }

    RunRecord Run(string clone, string? name, string[] args, long peakMb, double cpuSeconds = 400, double wall = 100) => new()
    {
        Id = Guid.NewGuid().ToString("N")[..12], Name = name, Command = Path.Combine(clone, "build-and-test.sh"), Args = args,
        Cwd = clone, ProjectRoot = clone, Group = RunKey.For(name, "build-and-test.sh", clone), State = RunState.Exited,
        PeakMemMb = peakMb, CpuSeconds = cpuSeconds, WallSeconds = wall, PeakCores = 8, HeartbeatUtc = DateTime.UtcNow, ExitCode = 0,
    };

    string Arm(string arm)
    {
        var clone = Path.Combine(_tree.Path, "wt", arm);
        Git(clone, Core + "[remote \"origin\"]\n\turl = https://github.com/sb/track\n");
        return clone;
    }

    [Fact]
    public void ANewCloneLearnsFromTheRunsSinceAChangeInEveryClone()
    {
        RunRecord Labelled(string clone, long peakMb)
        {
            var r = Run(clone, "suite", [], peakMb);
            r.Labels = new SortedDictionary<string, string>(StringComparer.Ordinal) { ["size.since"] = "smaller-pages" };
            return r;
        }
        for (var i = 0; i < 3; i++) History.Record(Run(Arm("old" + i), "suite", [], 8000));
        for (var i = 0; i < 5; i++) History.Record(Labelled(Arm("arm" + i), 3000));
        var (next, before) = (Labelled(Arm("fresh"), 0), Run(Arm("fresh"), "suite", [], 0));
        var p = History.Predict(next.Labels, next.Group, next)!;
        Assert.Equal(("work", 5, 3328), (p.Source, p.Runs, p.MemMb));
        p = History.Predict(before.Labels, before.Group, before)!;
        Assert.Equal(("work", 3, 8960), (p.Source, p.Runs, p.MemMb));
    }

    // an alias whose script names what it runs, so that no two runs have one argument shape
    int _selection;
    RunRecord Since(string clone, string? word, long peakMb, string? name = "test-run-select", int exit = 0, string? focus = null)
    {
        var r = Run(clone, name, ["part" + _selection++ + "/spec.ts"], peakMb);
        r.Labels = new SortedDictionary<string, string>(StringComparer.Ordinal);
        if (word is not null) r.Labels["size.since"] = word;
        if (focus is not null) r.Labels["size.focus"] = focus;
        (r.ExitCode, r.HeartbeatUtc) = (exit, DateTime.UtcNow.AddSeconds(_selection - 1000));
        return r;
    }

    static History.Prediction Next(RunRecord r) => History.Predict(r.Labels, r.Group, r)!;

    [Fact]
    public void ACheckoutWithOlderRuns_IsSizedByTheRunsSinceAChangeInEveryCheckout_OnceFiveEndedWell()
    {
        // build3, 2026-12-29: each task has a checkout of its own, none reached five, and all kept booking 8.5 GB for runs that peak at 4.9
        for (var i = 0; i < 5; i++) History.Record(Since(Arm("mine"), null, 7600));
        for (var i = 0; i < 4; i++) History.Record(Since(Arm("task" + i), "pr36", 4400));
        for (var i = 0; i < 3; i++) History.Record(Since(Arm("task" + i), "pr36", 1900, exit: 1));
        var here = Since(Arm("mine"), "pr36", 0);
        Assert.Equal(("key", 8448), (Next(here).Source, Next(here).MemMb));   // 7600 x 1.1 = 8360 -> 8448: four that ended well say too little

        History.Record(Since(Arm("task9"), "pr36", 4400));
        var p = Next(here);
        Assert.Equal(("work", 8, 4864), (p.Source, p.Runs, p.MemMb));   // 4400 x 1.1 = 4840 -> 4864
        Assert.Contains("since \"pr36\"", p.Why);
        Assert.Equal(("work", 8, 4864), (Next(Since(Arm("fresh"), "pr36", 0)).Source, Next(Since(Arm("fresh"), "pr36", 0)).Runs, Next(Since(Arm("fresh"), "pr36", 0)).MemMb));
        Assert.Equal(8448, Next(Since(Arm("mine"), null, 0)).MemMb);       // a checkout without the change
        Assert.Equal(8448, Next(Since(Arm("mine"), "other", 0)).MemMb);    // another change
        var filtered = Since(Arm("mine"), "pr36", 0, focus: "filtered");   // none of these is one, so nothing here says what it needs
        Assert.Null(History.Predict(filtered.Labels, filtered.Group, filtered));
    }

    [Fact]
    public void TheRunsSinceAChangeInOtherCheckouts_CountOnlyUnderTheSameNameInTheSameRepository()
    {
        for (var i = 0; i < 5; i++) History.Record(Since(Arm("mine"), null, 7600));
        for (var i = 0; i < 6; i++) History.Record(Since(Arm("task" + i), "pr36", 1000, name: "test-run"));
        for (var i = 0; i < 6; i++) History.Record(Since(Arm("task" + i), "pr36", 1000, name: "test-run-select@v2"));
        for (var i = 0; i < 5; i++) History.Record(Since(Arm("mine"), null, 7600, name: null));   // a run without a name is any run of its program
        for (var i = 0; i < 6; i++) History.Record(Since(Arm("task" + i), "pr36", 1000, name: null));
        Assert.Equal(8448, Next(Since(Arm("mine"), "pr36", 0, name: null)).MemMb);
        var other = Path.Combine(_tree.Path, "elsewhere");
        Git(other, Core + "[remote \"origin\"]\n\turl = https://github.com/sb/other\n");
        for (var i = 0; i < 6; i++) History.Record(Since(other, "pr36", 1000));
        Assert.Equal(("key", 8448), (Next(Since(Arm("mine"), "pr36", 0)).Source, Next(Since(Arm("mine"), "pr36", 0)).MemMb));
    }

    [Fact]
    public void ARunThatNeedsMore_RaisesTheNextEverywhere_AndInItsOwnCheckoutUntilFiveThereSayOtherwise()
    {
        for (var i = 0; i < 20; i++) History.Record(Since(Arm("task" + i % 5), "pr36", 3000));
        History.Record(Since(Arm("mine"), "pr36", 6000));
        Assert.Equal(6656, Next(Since(Arm("task1"), "pr36", 0)).MemMb);    // 6000 x 1.1 = 6600 -> 6656: the latest anywhere
        History.Record(Since(Arm("task1"), "pr36", 3000));
        Assert.Equal(3328, Next(Since(Arm("task1"), "pr36", 0)).MemMb);    // one of 22 is over the p90
        History.Record(Since(Arm("mine"), "pr36", 3000));
        Assert.Equal(6656, Next(Since(Arm("mine"), "pr36", 0)).MemMb);     // here one of two needed it
        Assert.Contains("in this checkout", Next(Since(Arm("mine"), "pr36", 0)).Why);
    }

    [Fact]
    public void AFullRunUnderANameThatAlsoRunsSmallSelections_IsNotSizedByThose()
    {
        RunRecord Full(string clone, long peakMb) { var r = Since(clone, "pr36", peakMb); r.Args = ["all"]; return r; }
        for (var i = 0; i < 2; i++) History.Record(Full(Arm("task" + i), 6000));
        for (var i = 0; i < 20; i++) History.Record(Since(Arm("task" + i % 5), "pr36", 1000));
        Assert.Equal(1280, Next(Since(Arm("fresh"), "pr36", 0)).MemMb);   // 1000 x 1.1 = 1100 -> 1280
        Assert.Equal(6656, Next(Full(Arm("fresh"), 0)).MemMb);            // 6000 x 1.1 = 6600 -> 6656
    }

    [Fact]
    public void ACheckoutWithFiveRunsSinceAChange_LearnsFromItsOwn()
    {
        for (var i = 0; i < 5; i++) History.Record(Since(Arm("mine"), "pr36", 2000));
        for (var i = 0; i < 9; i++) History.Record(Since(Arm("task" + i), "pr36", 5000));
        Assert.Equal(("key", 5, 2304), (Next(Since(Arm("mine"), "pr36", 0)).Source, Next(Since(Arm("mine"), "pr36", 0)).Runs, Next(Since(Arm("mine"), "pr36", 0)).MemMb));
    }

    [Fact]
    public void ABucketKeyWithFewRunsFallsBackOnTheSameCommandShapeInTheSameRepository_UnderAnyNameOrClone()
    {
        // hardset: each attempt its own name and clone, so each key has a run or two and booked the queue's default
        for (var i = 0; i < 3; i++)
        {
            var clone = Arm("arm" + i);
            History.Record(Run(clone, $"hardset-task-arm{i}", ["FullyQualifiedName~Lease"], 2000 + i * 100));
            History.Record(Run(clone, $"hardset-task-arm{i}", [], 6000, cpuSeconds: 680, wall: 300));
        }
        var other = Path.Combine(_tree.Path, "elsewhere");
        Git(other, Core + "[remote \"origin\"]\n\turl = https://github.com/sb/other\n");
        for (var i = 0; i < 3; i++) History.Record(Run(other, "o", ["FullyQualifiedName~Lease"], 30000));

        var fresh = Arm("arm9");
        var filtered = History.Predict(null, RunKey.For("hardset-task-arm9", "build-and-test.sh", fresh), Run(fresh, "hardset-task-arm9", ["FullyQualifiedName~Store"], 0))!;
        Assert.Equal("work", filtered.Source);
        Assert.Equal(3, filtered.Runs);
        Assert.Equal(2560, filtered.MemMb); // 2200 x 1.1 = 2420 -> 2560: the filtered runs only, not the full suites or the other repository
        Assert.Contains("3 runs of this command in this repository under any run name or clone", filtered.Why);

        var full = History.Predict(null, RunKey.For("hardset-task-arm9", "build-and-test.sh", fresh), Run(fresh, "hardset-task-arm9", [], 0))!;
        Assert.Equal("work", full.Source);
        Assert.Equal(6656, full.MemMb); // 6000 x 1.1 = 6600 -> 6656
        Assert.Equal(2.3, full.Cores); // 680 / 300

        // without the run (`tman predict`), or with no repository, a bucket key has nothing to fall back on
        Assert.Null(History.Predict(null, RunKey.For("hardset-task-arm9", "build-and-test.sh", fresh)));
        var bare = Path.Combine(_tree.Path, "bare");
        Directory.CreateDirectory(bare);
        Assert.Null(History.Predict(null, RunKey.For("x", "build-and-test.sh", bare), Run(bare, "x", [], 0)));
    }

    [Fact]
    public void ANewArgumentShapeFallsBackOnTheRepositorysRunsOfTheSameProgram_FlooredByItsOwnFewRuns()
    {
        for (var i = 0; i < 9; i++) History.Record(Run(Arm("a" + i), "h" + i, ["--quick"], 1000));
        var clone = Arm("new");
        History.Record(Run(clone, "n", ["--all", "--slow"], 9000));
        var p = History.Predict(null, RunKey.For("n2", "build-and-test.sh", clone), Run(clone, "n2", ["--all", "--slow"], 0))!;
        Assert.Equal("pooled", p.Source);
        Assert.Equal(9984, p.MemMb); // its own run's 9000 over the pool's p90 1000: 9900 -> 9984
        Assert.Contains("repository's build-and-test.sh commands", p.Why);
    }

    [Fact]
    public void AFilteredRunIsNotPooledWithFullOnes_NorAFullOneWithFilteredOnes()
    {
        for (var i = 0; i < 9; i++) History.Record(Run(Arm("f" + i), "f" + i, ["FullyQualifiedName~X"], 600));
        for (var i = 0; i < 9; i++) History.Record(Run(Arm("w" + i), "w" + i, ["--all"], 5000));
        var clone = Arm("new");
        var focused = History.Predict(null, RunKey.For("n", "build-and-test.sh", clone), Run(clone, "n", ["FullyQualifiedName~Y"], 0))!;
        Assert.Equal(768, focused.MemMb);   // the filtered runs' 600 x 1.1 -> 768, not the full runs' 5000
        var full = History.Predict(null, RunKey.For("n", "build-and-test.sh", clone), Run(clone, "n", ["--slow"], 0))!;
        Assert.Equal(5632, full.MemMb);     // 5000 x 1.1 = 5500 -> 5632
    }

    [Fact]
    public void ABucketKeysRunsFromBeforeTheRepositoryNamedItsFileMoveIntoTheRepositorysFile()
    {
        var clone = Arm("legacy");
        var group = RunKey.For("legacy", "build-and-test.sh", clone);
        var key = History.KeyFor(null, group);
        // as tman 0.24 filed it: <key hash>.jsonl, no shape, no repository
        History.Append(new History.Entry { Key = key, EndedUtc = DateTime.UtcNow.AddHours(-1), PeakMemMb = 1500, WallSeconds = 10, MeanCores = 1 });
        History.Append(new History.Entry { Key = key, EndedUtc = DateTime.UtcNow.AddHours(-1), PeakMemMb = 1600, WallSeconds = 10, MeanCores = 1 });
        Assert.Single(Directory.GetFiles(History.Dir, "*.jsonl"));
        History.Record(Run(clone, "legacy", [], 1700));
        var file = Assert.Single(Directory.GetFiles(History.Dir, "*.jsonl"));
        Assert.StartsWith("r", Path.GetFileName(file));
        Assert.Equal(3, File.ReadAllLines(file).Length);
        Assert.Equal("key", History.Predict(null, group)!.Source);
    }

    [Fact]
    public void AHistoryLineHoldsNoArgumentText_AndRunsOfOneShapeStillMatch()
    {
        var clone = Arm("vault");
        (string Command, string[] Args)[] runs =
        [
            ("/usr/bin/login", ["login", "hunter2secret"]),
            ("/usr/bin/mysql", ["-pSECRETpw", "db"]),
            ("/usr/bin/mysql", ["--password=SECRETpw", "--token", "SECRETtoken"]),
            ("/usr/bin/cat", ["/home/u/SECRETdir/key.pem"]),
        ];
        var labels = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            [History.RepoLabel] = "r", [History.FamilyLabel] = "f", [History.ShapeLabel] = "s",
        };
        foreach (var (command, args) in runs)
            foreach (var l in new[] { null, labels })
                for (var i = 0; i < 3; i++)
                {
                    var r = Run(clone, "n" + i, args, 1000);
                    (r.Command, r.Labels, r.Group) = (command, l, RunKey.For("n" + i, command, clone));
                    History.Record(r);
                }
        var filed = string.Join('\n', Directory.GetFiles(History.Dir).Select(File.ReadAllText));
        Assert.Equal(24, filed.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
        Assert.Contains("\"argShape\":\"mysql ", filed); // the program is readable, for the pool by program
        foreach (var (command, args) in runs)
        {
            foreach (var secret in new[] { "hunter2", "SECRET", "key.pem", "password" }) Assert.DoesNotContain(secret, filed, StringComparison.OrdinalIgnoreCase);
            var next = Run(clone, "fresh", args, 0);
            next.Command = command;
            var p = History.Predict(null, RunKey.For("fresh", command, clone), next)!;
            Assert.Equal(("work", 3), (p.Source, p.Runs));
            Assert.DoesNotContain("SECRET", System.Text.Json.JsonSerializer.Serialize(p), StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("hunter2", p.Why);
        }
    }

    [Fact]
    public void AShapeIsHashedUnderThisMachinesKey_WhichOnlyItsOwnerReads()
    {
        var shape = WorkIdentity.FiledShape("login *")!;
        Assert.Equal(shape, WorkIdentity.FiledShape("login *"));
        Assert.Equal("login", WorkIdentity.FiledShape("login"));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(HistoryKey.File));
        File.Delete(HistoryKey.File);
        Assert.NotEqual(shape, WorkIdentity.FiledShape("login *")); // another key, another hash: a guess needs the key
    }

    [Fact]
    public void RunsThatMakeTheKeyAtOnceAgreeOnIt()
    {
        for (var round = 0; round < 50; round++)
        {
            File.Delete(HistoryKey.File);
            var hashes = new string?[8];
            using var start = new Barrier(hashes.Length);
            var makers = Enumerable.Range(0, hashes.Length)
                .Select(i => new Thread(() => { start.SignalAndWait(); hashes[i] = HistoryKey.Digest("x"); })).ToList();
            makers.ForEach(t => t.Start());
            makers.ForEach(t => t.Join());
            Assert.NotNull(hashes[0]);
            Assert.Single(hashes.Distinct());
        }
        Assert.Single(Directory.GetFiles(_home.Path, "history.key*"));
    }
}
