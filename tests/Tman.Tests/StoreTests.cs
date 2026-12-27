using Tman;
using Xunit;

namespace Tman.Tests;

[Collection("cwd")]
public class StoreTests : IDisposable
{
    readonly TempDir _home = new();
    readonly string? _prevHome = Environment.GetEnvironmentVariable("TMAN_HOME");

    public StoreTests() => Environment.SetEnvironmentVariable("TMAN_HOME", _home.Path);

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("TMAN_HOME", _prevHome);
        _home.Dispose();
    }

    static RunRecord NewRecord(string id, RunState state = RunState.Running) => new()
    {
        Id = id,
        Name = "name-" + id,
        Command = "echo",
        Args = new[] { "hi" },
        State = state,
        HeartbeatUtc = DateTime.UtcNow,
    };

    [Fact]
    public void SaveLoad_RoundTrips()
    {
        var r = NewRecord("abc123");
        r.RunnerStartUtc = DateTime.UtcNow;
        Store.Save(r);

        var loaded = Store.Load("abc123");

        Assert.NotNull(loaded);
        Assert.Equal("abc123", loaded.Id);
        Assert.Equal("name-abc123", loaded.Name);
        Assert.Equal(new[] { "hi" }, loaded.Args);
    }

    /// <summary>What a newer tman wrote on <paramref name="id"/>'s record: one field this one has no name for.</summary>
    static void WrittenByANewerTman(string id, string value)
    {
        var path = Store.RecordPathFor(id);
        File.WriteAllText(path, File.ReadAllText(path).TrimEnd()[..^1] + $",\"FieldOfANewerTman\":{{\"cores\":{value}}}}}");
    }

    [Fact]
    public void ARewrite_KeepsTheFieldsOnlyANewerTmanKnows()
    {
        Store.Save(NewRecord("newer1"));
        WrittenByANewerTman("newer1", "3");

        Assert.NotNull(Store.ChangeIfStill("newer1", r => { r.Name = "renamed"; return true; }));

        Assert.Equal("renamed", Store.Load("newer1")!.Name);
        Assert.Contains("\"FieldOfANewerTman\":{\"cores\":3}", File.ReadAllText(Store.RecordPathFor("newer1")));
    }

    [Fact]
    public void AWaiterThatTakesUpAPass_KeepsWhatANewerTmansPassWrote()
    {
        var mine = NewRecord("newer2", RunState.Queued);
        Store.Save(mine);
        WrittenByANewerTman("newer2", "3");

        Assert.True(Arbiter.Adopt(mine));
        Store.Save(mine);

        Assert.Contains("\"FieldOfANewerTman\":{\"cores\":3}", File.ReadAllText(Store.RecordPathFor("newer2")));
    }

    // Several tman processes list the store at once (every queued run polls it). On Windows a reader
    // opened without FILE_SHARE_DELETE made a runner's save of that record fail its rename until the
    // retries ran out, and the run was killed as "tman can no longer record this run".
    [Fact]
    public void Save_WhileAnotherTmanIsReadingTheRecord_Lands()
    {
        Store.Save(NewRecord("busy01"));
        var next = NewRecord("busy01");
        next.Name = "second";
        using (var reader = Store.OpenForRead(Store.RecordPathFor("busy01")))
        {
            Store.Save(next);
            Assert.True(reader.ReadByte() >= 0);   // the reader keeps the version it opened
        }
        Assert.Equal("second", Store.Load("busy01")!.Name);
    }

    [Fact]
    public void Load_Missing_ReturnsNull()
    {
        Assert.Null(Store.Load("nope"));
    }

    [Fact]
    public void Load_CorruptJson_ReturnsNull()
    {
        Store.EnsureDirs();
        File.WriteAllText(System.IO.Path.Combine(_home.Path, "runs", "bad.json"), "{ corrupt");
        Assert.Null(Store.Load("bad"));
    }

    [Fact]
    public void LoadAll_SkipsCorruptFiles()
    {
        Store.Save(NewRecord("good1"));
        Store.EnsureDirs();
        File.WriteAllText(System.IO.Path.Combine(_home.Path, "runs", "bad.json"), "{ corrupt");

        var all = Store.LoadAll();

        Assert.Single(all);
        Assert.Equal("good1", all[0].Id);
    }

    [Fact]
    public void Remove_DeletesRecord()
    {
        Store.Save(NewRecord("gone"));
        Store.Remove("gone");
        Assert.Null(Store.Load("gone"));
    }

    [Fact]
    public void Prune_RemovesOldCompleted_KeepsRunningAndRecent()
    {
        var old = NewRecord("old", RunState.Exited);
        old.HeartbeatUtc = DateTime.UtcNow - TimeSpan.FromHours(48);
        var recent = NewRecord("recent", RunState.Exited);
        var running = NewRecord("running");
        running.HeartbeatUtc = DateTime.UtcNow - TimeSpan.FromHours(48);
        Store.Save(old);
        Store.Save(recent);
        Store.Save(running);

        var pruned = Store.Prune(TimeSpan.FromHours(24));

        Assert.Equal(1, pruned);
        Assert.Null(Store.Load("old"));
        Assert.NotNull(Store.Load("recent"));
        Assert.NotNull(Store.Load("running"));
    }

    [Fact]
    public void Prune_RemovesUnreadableRecordsOnceTheyAreOld()
    {
        Store.EnsureDirs();
        var runsDir = System.IO.Path.Combine(_home.Path, "runs");
        var corrupt = System.IO.Path.Combine(runsDir, "corrupt.json");
        var fresh = System.IO.Path.Combine(runsDir, "fresh.json");
        File.WriteAllText(corrupt, "{ this is not json");
        File.WriteAllText(fresh, "{ also not json");
        File.SetLastWriteTimeUtc(corrupt, DateTime.UtcNow - TimeSpan.FromHours(48));

        var pruned = Store.Prune(TimeSpan.FromHours(24));

        Assert.Equal(1, pruned);
        Assert.False(File.Exists(corrupt));
        // a file being written right now must survive; it is not evidence of rot
        Assert.True(File.Exists(fresh));
    }

    [Fact]
    public void Prune_RemovesRecordsFromAnotherSchema()
    {
        // saved running so it stays in the live directory (a finished one goes to the archive as it is
        // saved); what this tman reads of it is only that its schema is another's
        var r = NewRecord("future", RunState.Running);
        r.HeartbeatUtc = DateTime.UtcNow - TimeSpan.FromHours(48);
        Store.Save(r);
        var path = System.IO.Path.Combine(_home.Path, "runs", "future.json");
        File.WriteAllText(path, File.ReadAllText(path).Replace(
            $"\"Schema\":{RunRecord.CurrentSchema}", $"\"Schema\":{RunRecord.JointWaitingSchema + 1}"));   // past the schemas this tman reads
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow - TimeSpan.FromHours(48));

        Assert.Null(Store.Load("future"));
        Assert.Equal(1, Store.Prune(TimeSpan.FromHours(24)));
    }

    [Fact]
    public void ARecordWrittenByTwoWritersAtOnce_SurvivesBothOfThem()
    {
        var r = NewRecord("shared00001");

        var atTheGate = new Barrier(4);
        var faults = new Exception?[4];
        var writers = Enumerable.Range(0, 4)
            .Select(t => new Thread(() =>
            {
                atTheGate.SignalAndWait();
                // a runner and any other command's housekeeping sweep both save the same record
                for (var i = 0; i < 50; i++)
                    try { Store.Save(r); } catch (Exception e) { faults[t] ??= e; return; }
            }))
            .ToList();
        foreach (var w in writers) w.Start();
        foreach (var w in writers) w.Join();

        Assert.All(faults, f => Assert.Null(f));
        Assert.NotNull(Store.Load("shared00001"));
    }

    /// <summary>
    /// The message a sharing violation carries; what MoveFileEx(MOVEFILE_REPLACE_EXISTING) raises
    /// while another writer holds the destination it is being asked to replace.
    /// </summary>
    static IOException TheDestinationIsHeldByAnotherWriter() =>
        new("The process cannot access the file because it is being used by another process.");

    [Fact]
    public void ASaveThatLosesTheRenameToAnotherWriter_WaitsForTheDestinationInsteadOfFailing()
    {
        var r = NewRecord("contended001");
        var renames = 0;

        Store.Save(r, (from, to) =>
        {
            if (++renames <= 3) throw TheDestinationIsHeldByAnotherWriter();
            File.Move(from, to, overwrite: true);
        });

        Assert.Equal(4, renames);
        Assert.NotNull(Store.Load("contended001"));
    }

    [Fact]
    public void ASaveThatNeverWinsTheRename_ThrowsRatherThanReportARecordItNeverPlaced()
    {
        var r = NewRecord("contended002");
        var renames = 0;
        var budget = TimeSpan.FromMilliseconds(300);
        var waited = System.Diagnostics.Stopwatch.StartNew();

        var e = Assert.Throws<KnownError>(() => Store.Save(r, (_, _) =>
        {
            renames++;
            throw TheDestinationIsHeldByAnotherWriter();
        }, budget));
        Assert.IsAssignableFrom<IOException>(e.InnerException);

        // bounded on both sides: a transient that is never waited out is the win-x64 defect, and a
        // wait with no end is a run that hangs instead of reporting a fault it cannot recover from.
        // The lower bound is what the budget buys; the upper bound is on attempts, not on time
        Assert.True(waited.Elapsed >= budget - TimeSpan.FromMilliseconds(260), $"gave up after {waited.Elapsed}");
        Assert.InRange(renames, 2, 64);
        Assert.Null(Store.Load("contended002"));
        AssertNoTempFileLeft();
    }

    // 0.15.0 waited about one second, and on beagle-ab-win (2026-12-13) a reader held a live build's
    // record longer than that: the build was killed 3.7 min in. A save that must land now waits seconds.
    [Fact]
    public void ASaveThatMustLand_WaitsSecondsForAHeldRecord_NotOneSecond()
    {
        Assert.True(Store.SaveBudget >= TimeSpan.FromSeconds(5), $"save budget {Store.SaveBudget}");
        Assert.True(Store.HeartbeatBudget >= TimeSpan.FromSeconds(1), $"heartbeat budget {Store.HeartbeatBudget}");
        Assert.True(Store.HeartbeatBudget < Store.SaveBudget);
    }

    [Fact]
    public void AHeldRecordThatIsReleasedWithinTheBudget_Lands()
    {
        var r = NewRecord("contended004");
        var released = DateTime.UtcNow.AddMilliseconds(1500);
        var renames = 0;

        // held for 1.5 s: past the whole retry budget of 0.15.0, well inside this one
        Store.Save(r, (from, to) =>
        {
            renames++;
            if (DateTime.UtcNow < released) throw TheDestinationIsHeldByAnotherWriter();
            File.Move(from, to, overwrite: true);
        });

        Assert.True(renames > 1);
        Assert.NotNull(Store.Load("contended004"));
        AssertNoTempFileLeft();
    }

    [Fact]
    public void AHeartbeatSaveOfAHeldRecord_ReturnsTheRefusalInsteadOfThrowing_AndLeavesNoTempFile()
    {
        Store.Save(NewRecord("contended005"));
        var next = NewRecord("contended005");
        next.Name = "second";

        var held = Store.SaveLive(next, (_, _) => throw TheDestinationIsHeldByAnotherWriter(), TimeSpan.FromMilliseconds(100));

        Assert.IsAssignableFrom<IOException>(held);
        // the record on disk is a heartbeat behind, never half-written and never gone
        Assert.Equal("name-contended005", Store.Load("contended005")!.Name);
        AssertNoTempFileLeft();

        Assert.Null(Store.SaveLive(next, (from, to) => File.Move(from, to, overwrite: true), TimeSpan.FromMilliseconds(100)));
        Assert.Equal("second", Store.Load("contended005")!.Name);
    }

    [Fact]
    public void AHeartbeatSaveIntoAStoreThatCannotTakeTheRecord_StillThrows()
    {
        var r = NewRecord("contended006");

        // only a held destination is deferred; a temp record that is gone is a fault at once
        var e = Assert.Throws<KnownError>(() => Store.SaveLive(r, (from, _) =>
        {
            File.Delete(from);
            throw new FileNotFoundException("gone", from);
        }, TimeSpan.FromSeconds(5)));
        Assert.IsType<FileNotFoundException>(e.InnerException);
    }

    // The real thing, not an injected refusal: a reader that shares read and write but not delete is
    // what PowerShell's Get-Content opens with, and on Windows it refuses even a POSIX-semantics rename.
    [WindowsFact("a reader without FILE_SHARE_DELETE blocks a rename only on Windows")]
    public void ASaveOfARecordAReaderHoldsWithoutSharingDelete_WaitsForTheReader()
    {
        Store.Save(NewRecord("heldbyps01"));
        var next = NewRecord("heldbyps01");
        next.Name = "second";
        var path = Store.RecordPathFor("heldbyps01");

        using (var reader = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            Assert.IsAssignableFrom<IOException>(Store.SaveLive(next, StoreRename.Replace, TimeSpan.FromMilliseconds(200)));
            AssertNoTempFileLeft();
        }

        var reading = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var release = Task.Run(async () => { await Task.Delay(1500); reading.Dispose(); });
        Store.Save(next);
        release.Wait(TimeSpan.FromSeconds(10));
        Assert.Equal("second", Store.Load("heldbyps01")!.Name);
        AssertNoTempFileLeft();
    }

    void AssertNoTempFileLeft() =>
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(_home.Path, "runs"), "*.tmp"));

    [Fact]
    public void ASaveWhoseTempRecordIsGone_ReportsItAtOnceRatherThanWaitingOnIt()
    {
        var r = NewRecord("contended003");
        var renames = 0;

        // nothing about this settles by waiting — only a destination held by another writer does
        var e = Assert.Throws<KnownError>(() => Store.Save(r, (from, _) =>
        {
            renames++;
            File.Delete(from);
            throw new FileNotFoundException("gone", from);
        }));
        Assert.IsType<FileNotFoundException>(e.InnerException);

        Assert.Equal(1, renames);
    }

    [Fact]
    public void AReleasedNameLock_StaysOnDiskAndNamesItsLastHolder()
    {
        var claimed = Store.TryAcquireNameLock("test@/repo");
        Assert.NotNull(claimed);
        var path = Store.LockPathFor("test@/repo");
        Assert.Null(Store.TryAcquireNameLock("test@/repo"));

        Store.ReleaseLock(claimed);

        // removing it is what let two runs share a name, and it buys nothing: the next claim opens
        // this same file. The stamp stays readable so a busy name can be traced to a process.
        Assert.True(File.Exists(path));
        Assert.StartsWith($"{Environment.ProcessId} ", File.ReadAllText(path));
        var again = Store.TryAcquireNameLock("test@/repo");
        Assert.NotNull(again);
        Store.ReleaseLock(again);
    }

    [Fact]
    public void LockPathFor_SanitizesKeyAndStaysReadable()
    {
        var p = Store.LockPathFor("my/test:name@/repo");
        Assert.EndsWith(".lock", p);
        Assert.StartsWith("my_test_name-", Path.GetFileName(p));
    }

    [Fact]
    public void LockPathFor_DiffersPerScopeDir()
    {
        Assert.NotEqual(Store.LockPathFor("test@/repo-a"), Store.LockPathFor("test@/repo-b"));
    }

    [Fact]
    public void Matches_ByNameOrId_CaseInsensitive()
    {
        var r = NewRecord("AbC");
        Assert.True(r.Matches("abc"));
        Assert.True(r.Matches("NAME-abc"));
        Assert.False(r.Matches("other"));
    }

    [Fact]
    public void Matches_ByIdPrefix_OnceLongEnoughToBeUnambiguous()
    {
        var r = NewRecord("351dd67eae5b");
        Assert.True(r.Matches("351d"));
        Assert.True(r.Matches("351DD67"));
        // a one- or two-character prefix would collide across runs
        Assert.False(r.Matches("35"));
        Assert.False(r.Matches("999d"));
    }
}
