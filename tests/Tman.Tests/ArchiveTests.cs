using System.Text.Json;
using Tman;
using Xunit;

namespace Tman.Tests;

/// <summary>
/// Finished runs leave the live directory (docs/storage-and-retention.md). build3's store held 4,321
/// records, six of them live, and every queued run re-parsed all of them on every wake: about 28
/// waiters at 51-81 MB of RSS each with swap full (2026-12-12). These pin that the live path no
/// longer sees history, that history is still there to read, and that the move loses nothing.
/// </summary>
[Collection("cwd")]
public class ArchiveTests : IDisposable
{
    readonly TempDir _home = new();
    readonly string? _prevHome = Environment.GetEnvironmentVariable("TMAN_HOME");

    public ArchiveTests() => Environment.SetEnvironmentVariable("TMAN_HOME", _home.Path);

    public void Dispose()
    {
        Store.AfterArchiveCopyForTest = null;
        Environment.SetEnvironmentVariable("TMAN_HOME", _prevHome);
        _home.Dispose();
    }

    string RunsDir => Path.Combine(_home.Path, "runs");
    string DoneDir => Path.Combine(RunsDir, "done");
    string Live(string id) => Path.Combine(RunsDir, id + ".json");
    string Archived(string id) => Path.Combine(DoneDir, id + ".json");

    static RunRecord Record(string id, RunState state = RunState.Exited, int pid = 0) => new()
    {
        Id = id,
        Name = "name-" + id,
        Group = "build@/repo",
        Command = "/bin/sh",
        Args = ["-c", "true"],
        State = state,
        ExitCode = state == RunState.Exited ? 0 : null,
        Pid = pid,
        StartedUtc = DateTime.UtcNow - TimeSpan.FromMinutes(5),
        HeartbeatUtc = DateTime.UtcNow,
        PeakMemMb = 100,
    };

    /// <summary>A record as an older tman leaves it: written straight into the live directory, never archived.</summary>
    void WriteLegacy(RunRecord r)
    {
        Store.EnsureDirs();
        File.WriteAllText(Live(r.Id), JsonSerializer.Serialize(r, RunRecordJsonContext.Default.RunRecord));
    }

    List<string> IndexIds() =>
        File.Exists(Store.IndexPath)
            ? File.ReadAllLines(Store.IndexPath).Select(RunSummary.FromLine).OfType<RunSummary>().Select(s => s.Id).ToList()
            : [];

    [Fact]
    public void AFinishedRun_MovesToTheArchiveAsItIsSaved()
    {
        Store.Save(Record("ended00001"));

        Assert.False(File.Exists(Live("ended00001")));
        Assert.True(File.Exists(Archived("ended00001")));
        Assert.Equal("name-ended00001", Store.Load("ended00001")!.Name);
        Assert.Equal(["ended00001"], IndexIds());
    }

    [Fact]
    public void ALiveRun_StaysLive_AndMovesWhenItEnds()
    {
        var r = Record("running001", RunState.Running);
        Store.Save(r);
        Assert.True(File.Exists(Live(r.Id)));
        Assert.False(File.Exists(Archived(r.Id)));

        r.State = RunState.Exited;
        Store.Save(r);
        Assert.False(File.Exists(Live(r.Id)));
        Assert.True(File.Exists(Archived(r.Id)));
    }

    [Fact]
    public void ARunWhoseContainersAreOwed_StaysLive_UntilTheyAreSwept()
    {
        // the sweep and an outer run find it among the live records, so it must stay there
        var r = Record("unswept001", pid: 4242);
        Store.Save(r);
        Assert.True(File.Exists(Live(r.Id)));

        r.ContainersSwept = true;
        Store.Save(r);
        Assert.False(File.Exists(Live(r.Id)));
        Assert.True(File.Exists(Archived(r.Id)));
    }

    [Fact]
    public void TheLiveScan_SkipsArchivedRuns_WhileHistoryStillHasThem()
    {
        Store.Save(Record("ended00002"));
        Store.Save(Record("running002", RunState.Running));

        Assert.Equal(["running002"], Store.LoadLive().Select(r => r.Id));
        Assert.Equal(["ended00002", "running002"], Store.LoadAll().Select(r => r.Id).Order());
        var history = Store.LoadHistory();
        Assert.Equal(["ended00002", "running002"], history.Select(r => r.Id).Order());
        var ended = history.Single(r => r.Id == "ended00002");
        Assert.Equal(RunState.Exited, ended.State);
        Assert.Equal(100, ended.PeakMemMb);
        Assert.Equal("build@/repo", ended.Group);
        // `tman status <id>` resolves it, whole while retention keeps the record
        Assert.Equal(["-c", "true"], Reaper.Resolve("ended00002")!.Args);
    }

    [Fact]
    public void ASummary_CutsALongCommandLine_ButNamesItByHash()
    {
        // fleet-run embeds its wrapper script in its args: a mean of 961 bytes on build3, 24 KB at most
        var a = Record("longcmd001");
        a.Args = ["-c", new string('x', 5000)];
        var b = Record("longcmd002");
        b.Args = ["-c", new string('x', 5000)];
        Store.Save(a);
        Store.Save(b);

        var lines = File.ReadAllLines(Store.IndexPath);
        Assert.All(lines, l => Assert.True(l.Length < 1500, $"a summary line of {l.Length} chars"));
        var summaries = lines.Select(RunSummary.FromLine).OfType<RunSummary>().ToList();
        Assert.Single(summaries.Select(s => s.CommandHash).Distinct());
        // the archived record itself keeps the whole command line while retention keeps it
        Assert.Equal(5000, Store.Load("longcmd001")!.Args[1].Length);
    }

    [Fact]
    public void TheMigration_MovesAnOlderTmansFinishedRecords_AndLeavesLiveOnes()
    {
        foreach (var id in new[] { "legacy0001", "legacy0002", "legacy0003" }) WriteLegacy(Record(id));
        WriteLegacy(Record("legacylive", RunState.Queued));
        // an unreadable file and one from a newer tman are not the migration's: Prune ages them out
        File.WriteAllText(Live("corrupt001"), "{ not json");
        var future = Record("future0001");
        future.Schema = 99;
        WriteLegacy(future);

        Assert.Equal(3, Store.ArchiveFinished());

        Assert.Equal(["legacylive"], Store.LoadLive().Select(r => r.Id));
        foreach (var id in new[] { "legacy0001", "legacy0002", "legacy0003" })
            Assert.True(File.Exists(Archived(id)));
        Assert.True(File.Exists(Live("corrupt001")));
        Assert.True(File.Exists(Live("future0001")));
        Assert.Equal(3, IndexIds().Count);
        // idempotent, and cheap with nothing to move
        Assert.Equal(0, Store.ArchiveFinished());
        Assert.Equal(3, IndexIds().Count);
    }

    [Fact]
    public void TheMigration_IsBoundedPerCall()
    {
        for (var i = 0; i < 7; i++) WriteLegacy(Record($"batch{i:00000}"));

        Assert.Equal(5, Store.ArchiveFinished(batch: 5));
        Assert.Equal(2, Store.ArchiveFinished(batch: 5));
        Assert.Equal(0, Store.ArchiveFinished(batch: 5));
        Assert.Empty(Store.LoadLive());
    }

    [Fact]
    public void ACrashBetweenTheCopyAndTheRemoval_LeavesADuplicate_NeverALoss()
    {
        WriteLegacy(Record("crash00001"));
        Store.AfterArchiveCopyForTest = id =>
        {
            // a newer finished version lands live while the copy is in flight, then the process dies
            var newer = Record(id);
            newer.Name = "newer";
            WriteLegacy(newer);
            throw new SimulatedCrash();
        };
        Assert.Throws<SimulatedCrash>(() => Store.ArchiveFinished());
        Store.AfterArchiveCopyForTest = null;

        Assert.True(File.Exists(Live("crash00001")));
        Assert.True(File.Exists(Archived("crash00001")));
        // every reader takes the live copy, once
        Assert.Equal("newer", Store.Load("crash00001")!.Name);
        Assert.Equal("newer", Assert.Single(Store.LoadAll()).Name);
        Assert.Equal("newer", Assert.Single(Store.LoadHistory()).Name);

        Assert.Equal(1, Store.ArchiveFinished());

        Assert.False(File.Exists(Live("crash00001")));
        Assert.Equal("newer", Store.Load("crash00001")!.Name);
        Assert.Equal("newer", Assert.Single(Store.LoadAll()).Name);
        // the index has the id twice; history reads it once, the last line winning
        Assert.Equal(2, IndexIds().Count(i => i == "crash00001"));
        Assert.Equal("newer", Assert.Single(Store.LoadHistory()).Name);
    }

    sealed class SimulatedCrash : Exception;

    /// <summary>
    /// build3's store as the first released tman with the archive will find it (2026-12-12): a test run
    /// of this branch reached the runner's real ~/.tman and half-migrated it, and a retention pass then
    /// deleted archived successes' JSON while their index lines stayed (917 records in runs/done, 2,500
    /// index lines, ~2,030 records still in runs/, an archive.lock left behind). The upgrade must carry
    /// that over as it stands: move what is still live-and-finished once, keep every summary readable,
    /// never re-migrate or re-index what is already archived, and leave nothing stranded.
    /// </summary>
    [Fact]
    public void APartlyMigratedStore_IsCarriedOverAsItStands()
    {
        // archived by the earlier pass: JSON and index line
        foreach (var id in new[] { "donejson01", "donejson02" }) Store.Save(Record(id));
        // archived, then its JSON deleted by retention: only the index line is left
        Store.Save(Record("indexonly1"));
        File.Delete(Archived("indexonly1"));
        // archived, then saved live again (a duplicate an older tman or a cut-short move left)
        var twice = Record("bothplace1");
        Store.Save(twice);
        WriteLegacy(twice);
        // never reached by the earlier pass: finished and live records an older tman left in runs/
        foreach (var id in new[] { "legacydone1", "legacydone2" }) WriteLegacy(Record(id));
        WriteLegacy(Record("stilllive1", RunState.Queued));
        // the lock the interrupted pass held, stamped by a process long gone
        File.WriteAllText(Path.Combine(RunsDir, "archive.lock"), "999999 2026-12-12T21:35:02.0000000Z\n");
        var indexBefore = File.ReadAllLines(Store.IndexPath).Length;

        Assert.Equal(3, Store.ArchiveFinished());

        Assert.Equal(["stilllive1"], Store.LoadLive().Select(r => r.Id));
        Assert.Equal(["bothplace1", "donejson01", "donejson02", "legacydone1", "legacydone2"],
            Directory.EnumerateFiles(DoneDir, "*.json").Select(Path.GetFileNameWithoutExtension).Order());
        // one new line for each record that was not yet archived; none for the duplicate
        Assert.Equal(indexBefore + 2, File.ReadAllLines(Store.IndexPath).Length);
        Assert.Equal(1, IndexIds().Count(i => i == "bothplace1"));
        // a summary whose JSON is gone still reads as history, and `status` resolves it from the summary
        var history = Store.LoadHistory();
        Assert.Equal(
            ["bothplace1", "donejson01", "donejson02", "indexonly1", "legacydone1", "legacydone2", "stilllive1"],
            history.Select(r => r.Id).Order());
        Assert.Equal(RunState.Exited, Reaper.Resolve("indexonly1")!.State);
        Assert.Empty(Directory.EnumerateFiles(DoneDir, "*.tmp"));

        // the next tman finds nothing to do
        var indexAfter = File.ReadAllLines(Store.IndexPath).Length;
        Assert.Equal(0, Store.ArchiveFinished());
        Assert.Equal(indexAfter, File.ReadAllLines(Store.IndexPath).Length);
    }

    [Fact]
    public void History_KeepsOnlyTheNewestMatches_WhenAskedFor()
    {
        // a cost read from past runs wants a run's last few predecessors, not every one in the window
        for (var i = 0; i < 40; i++) Store.Save(Record($"hist{i:000000}"));
        var other = Record("othergroup");
        other.Group = "lint@/repo";
        Store.Save(other);

        var newest = Store.LoadHistory(r => r.Group == "build@/repo", newest: 3);

        Assert.Equal(["hist000039", "hist000038", "hist000037"], newest.Select(r => r.Id));
        Assert.Equal(40, Store.LoadHistory(r => r.Group == "build@/repo").Count);
    }

    [Fact]
    public void ATornIndexLine_CostsOnlyItself()
    {
        Store.Save(Record("before0001"));
        // a crash mid-append: half a line, no newline
        File.AppendAllText(Store.IndexPath, "{\"Id\":\"torn");
        Store.Save(Record("after00001"));

        Assert.Equal(["after00001", "before0001"], Store.LoadHistory().Select(r => r.Id).Order());
    }

    [Fact]
    public async Task ConcurrentStarters_NeitherLoseNorDoubleMoveARecord()
    {
        const int records = 300;
        var ids = Enumerable.Range(0, records).Select(i => $"race{i:000000}").ToList();
        foreach (var id in ids) WriteLegacy(Record(id));

        var moved = 0;
        using var go = new ManualResetEventSlim();
        var starters = Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
        {
            go.Wait();
            // each starter runs its sweep's move until the live directory has nothing left to move;
            // a starter that finds the lock held moves nothing and tries again. Bounded by time, not by rounds: a starter that keeps
            // losing the lock burns a round in a millisecond, and with a count every loser could give up while the holder fsynced its
            // batch, leaving records unmoved (CI linux-x64: 275 of 300)
            var until = DateTime.UtcNow.AddSeconds(90);
            while (DateTime.UtcNow < until && Directory.EnumerateFiles(RunsDir, "*.json").Any())
            {
                Interlocked.Add(ref moved, Store.ArchiveFinished(batch: 25));
                Thread.Yield();
            }
        })).ToList();
        go.Set();
        await Task.WhenAll(starters).WaitAsync(TimeSpan.FromMinutes(2));

        Assert.Equal(records, moved);
        Assert.Empty(Directory.EnumerateFiles(RunsDir, "*.json"));
        Assert.Equal(ids, Directory.EnumerateFiles(DoneDir, "*.json").Select(Path.GetFileNameWithoutExtension).Order());
        // one summary per record: no record was moved twice
        Assert.Equal(ids, IndexIds().Order());
        Assert.Empty(Directory.EnumerateFiles(DoneDir, "*.tmp"));
    }

    [Fact]
    public void AContainerSweep_FollowsAnArchivedParent()
    {
        // a nested run's containers are kept while a run above it is going; a parent that ended is in
        // the archive, not among the live records the sweep is given, and must not read as going
        var parent = Record("parent0001");
        Store.Save(parent);
        var child = Record("child00001", pid: 4242);
        child.ParentId = parent.Id;
        Store.Save(child);

        var live = Store.LoadLive();
        Assert.Equal(["child00001"], live.Select(r => r.Id));
        Assert.True(Containers.Due(live.Single(), live));
    }

    [Fact]
    public void Prune_AgesTheArchiveByHeartbeat_WithoutReadingIt()
    {
        var old = Record("oldended01");
        old.HeartbeatUtc = DateTime.UtcNow - TimeSpan.FromHours(48);
        Store.Save(old);
        Store.Save(Record("newended01"));
        File.WriteAllText(Path.Combine(DoneDir, "stale.json.1-1.tmp"), "half");
        File.SetLastWriteTimeUtc(Path.Combine(DoneDir, "stale.json.1-1.tmp"), DateTime.UtcNow - TimeSpan.FromHours(48));

        Assert.Equal(2, Store.Prune(TimeSpan.FromHours(24)));

        Assert.Null(Store.Load("oldended01"));
        Assert.NotNull(Store.Load("newended01"));
        Assert.True(File.Exists(Store.IndexPath));
    }

    /// <summary>
    /// The live path's cost must not grow with history: what admission reads per attempt, measured as
    /// bytes allocated, is the same with 10,000 archived runs as with none.
    /// </summary>
    [Fact]
    public void TheLivePath_StaysFlat_WhileHistoryGrows()
    {
        for (var i = 0; i < 5; i++) Store.Save(Record($"live{i:000000}", RunState.Running));

        long LivePathBytes()
        {
            // warm once, so JIT and first-use allocations are not counted
            Admission.AdmittedRuns("default", Store.LoadLive());
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 5; i++) Admission.AdmittedRuns("default", Store.LoadLive());
            return GC.GetAllocatedBytesForCurrentThread() - before;
        }

        var small = LivePathBytes();

        Directory.CreateDirectory(DoneDir);
        var template = Record("template01");
        template.Args = ["-c", new string('x', 1000)];   // a fleet-run record's weight
        for (var i = 0; i < 10_000; i++)
        {
            template.Id = $"hist{i:000000}";
            File.WriteAllText(Archived(template.Id), JsonSerializer.Serialize(template, RunRecordJsonContext.Default.RunRecord));
        }

        var large = LivePathBytes();

        // before the archive this read was every record: ~10,000 parses, tens of megabytes
        Assert.True(large < small * 1.5 + 64 * 1024, $"live path allocated {small} B with no history and {large} B with 10,000 archived runs");
    }
}
