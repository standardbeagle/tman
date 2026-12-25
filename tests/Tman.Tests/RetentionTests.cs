using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Tman;
using Xunit;

namespace Tman.Tests;

/// <summary>
/// The [retention] half of docs/storage-and-retention.md: every kind of data keeps exactly what the
/// policy says — a success trimmed to its summary, a failure kept until its window or a cap, caps
/// evicting least valuable first — and every rewrite is staged, refused on a full volume, and leaves
/// nothing behind when it is cut short.
/// </summary>
[Collection("cwd")]
public class RetentionTests : IDisposable
{
    readonly TempDir _home = new();
    readonly TempDir _proj = new();
    readonly string? _prevHome = Environment.GetEnvironmentVariable("TMAN_HOME");
    readonly DateTime _now = DateTime.UtcNow;

    public RetentionTests()
    {
        Environment.SetEnvironmentVariable("TMAN_HOME", _home.Path);
        Store.EnsureDirs();
        Staged.ResetSaidForTest();
        // the archive's move compacts by the policy; a developer's .tman.kdl above the temp dir must not steer it
        Retention.PolicyForTest = RetentionPolicy.Default;
    }

    public void Dispose()
    {
        Staged.VolumeForTest = null;
        Staged.BeforeRenameForTest = null;
        Retention.DuringIndexCompactionForTest = null;
        Retention.AfterCompactionSummaryForTest = null;
        Retention.PolicyForTest = null;
        Environment.SetEnvironmentVariable("TMAN_HOME", _prevHome);
        _home.Dispose();
        _proj.Dispose();
    }

    string Runs => Path.Combine(_home.Path, "runs");
    string Done => Path.Combine(Runs, "done");
    string Index => Path.Combine(Done, "index.jsonl");

    static string IndexLine(string id, RunState state, int? exit, string group, DateTime ended) =>
        new JsonObject
        {
            ["Id"] = id, ["Group"] = group, ["Command"] = "sh", ["Args"] = new JsonArray(),
            ["State"] = (int)state, ["ExitCode"] = exit, ["HeartbeatUtc"] = ended.ToString("o"),
        }.ToJsonString();

    /// <summary>A finished record in the archive, written as the archive writes it: mtime = heartbeat, summary line first.</summary>
    string Archive(string id, RunState state, int? exit, string group, DateTime ended, int pad = 0, bool summary = true)
    {
        Directory.CreateDirectory(Done);
        var r = new RunRecord
        {
            Id = id, Command = "sh", Args = pad > 0 ? [new string('x', pad)] : [], State = state, ExitCode = exit,
            Group = group, StartedUtc = ended.AddMinutes(-1), HeartbeatUtc = ended,
        };
        if (summary) File.AppendAllText(Index, IndexLine(id, state, exit, group, ended) + "\n");
        var path = Path.Combine(Done, id + ".json");
        File.WriteAllText(path, JsonSerializer.Serialize(r, RunRecordJsonContext.Default.RunRecord));
        File.SetLastWriteTimeUtc(path, ended);
        return path;
    }

    string[] Archived() =>
        Directory.EnumerateFiles(Done, "*.json").Select(Path.GetFileNameWithoutExtension).Order().ToArray()!;

    string[] TempsUnder(string dir) =>
        Directory.EnumerateFiles(dir, "*.tmp", SearchOption.AllDirectories).ToArray();

    PruneReport Sweep(RetentionPolicy? p = null) =>
        Retention.Sweep(p ?? RetentionPolicy.Default, TimeSpan.FromHours(24), force: true, now: _now);

    static (string Err, T Result) CaptureErr<T>(Func<T> act)
    {
        var err = new StringWriter();
        var prev = Console.Error;
        Console.SetError(err);
        T result;
        try { result = act(); }
        finally { Console.SetError(prev); }
        return (err.ToString(), result);
    }

    [Fact]
    public void InATestHost_RetentionRefusesAStoreTmanHomeDoesNotName()
    {
        // the suite runs in a test host, and its store is named: the pass is allowed here
        Assert.True(Retention.UnderTestHost);
        Assert.True(Retention.MayTouchTheStore());
        // the same host with TMAN_HOME unset would fall back to the real ~/.tman: refused
        Assert.True(Retention.RefusesTheStore(null, underTestHost: true));
        Assert.True(Retention.RefusesTheStore("", underTestHost: true));
        Assert.False(Retention.RefusesTheStore(_home.Path, underTestHost: true));
        // the shipped binary prunes its real store, which is its job
        Assert.False(Retention.RefusesTheStore(null, underTestHost: false));
    }

    // ── successes vs failures ────────────────────────────────────────────────────────────────

    [Fact]
    public void ASuccessPastRetainSuccess_KeepsOnlyItsSummary_AndAFailureIsKeptForTheWholeWindow()
    {
        Archive("s-old", RunState.Exited, 0, "g", _now.AddHours(-2));
        Archive("s-new", RunState.Exited, 0, "g", _now.AddMinutes(-10));
        Archive("s-nosum", RunState.Exited, 0, "g", _now.AddHours(-2), summary: false);
        Archive("f-mid", RunState.Exited, 1, "g", _now.AddHours(-2));
        Archive("k-mid", RunState.Killed, null, "g", _now.AddHours(-3));
        Archive("t-mid", RunState.TimedOut, null, "g", _now.AddHours(-5));
        Archive("f-old", RunState.Exited, 1, "g", _now.AddHours(-25));

        var report = Sweep();

        // a success with no summary line keeps its record: it is all that is left of the run
        Assert.Equal(new[] { "f-mid", "k-mid", "s-new", "s-nosum", "t-mid" }, Archived());
        Assert.Equal(1, report.Compacted);
        Assert.Equal(2, report.Freed[PruneReport.ArchivedRecords].Files);
        // the summary of the compacted success is still there to answer for it
        Assert.Contains(File.ReadAllLines(Index), l => l.Contains("\"s-old\""));
    }

    [Fact]
    public void OverTheArchiveCap_EvictsUnreadableThenSuccessesThenSupersededThenRepeatedFailuresThenTheOldest()
    {
        // all inside retain-success, so only the cap can take them
        var paths = new Dictionary<string, string>
        {
            ["unread"] = WriteUnreadable("unread", _now.AddMinutes(-1)),
            ["s1"] = Archive("s1", RunState.Exited, 0, "A", _now.AddMinutes(-30), pad: 2000),
            ["fA"] = Archive("fA", RunState.Exited, 1, "A", _now.AddMinutes(-29), pad: 2000),
            ["fB1"] = Archive("fB1", RunState.Exited, 1, "B", _now.AddMinutes(-28), pad: 2000),
            ["fC"] = Archive("fC", RunState.Culled, null, "C", _now.AddMinutes(-27), pad: 2000),
            ["fB2"] = Archive("fB2", RunState.Exited, 2, "B", _now.AddMinutes(-10), pad: 2000),
            // the pass that supersedes fA, five minutes after it failed
            ["s2"] = Archive("s2", RunState.Exited, 0, "A", _now.AddMinutes(-5), pad: 2000),
        };
        string[] order = ["unread", "s1", "s2", "fA", "fB1", "fC", "fB2"];

        for (var evicted = 1; evicted < order.Length; evicted++)
        {
            var survivors = order[evicted..];
            var cap = survivors.Sum(id => new FileInfo(paths[id]).Length) + 10;
            var report = Sweep(RetentionPolicy.Default with { ArchiveCapBytes = cap });
            Assert.Equal(survivors.Order().ToArray(), Archived());
            Assert.Equal(1, report.Evicted);
        }
    }

    string WriteUnreadable(string id, DateTime at)
    {
        Directory.CreateDirectory(Done);
        var path = Path.Combine(Done, id + ".json");
        File.WriteAllText(path, "{ not json" + new string(' ', 500));
        File.SetLastWriteTimeUtc(path, at);
        return path;
    }

    // ── the upgrade migration's compaction ───────────────────────────────────────────────────

    /// <summary>A finished record left in the live directory, as a store from before the archive has them.</summary>
    string Live(string id, RunState state, int? exit, DateTime ended)
    {
        var r = new RunRecord
        {
            Id = id, Command = "sh", Args = ["-c", new string('x', 1500)], State = state, ExitCode = exit,
            Group = "g", StartedUtc = ended.AddMinutes(-1), HeartbeatUtc = ended,
        };
        var path = Path.Combine(Runs, id + ".json");
        File.WriteAllText(path, JsonSerializer.Serialize(r, RunRecordJsonContext.Default.RunRecord));
        return path;
    }

    string[] IndexIds() => File.ReadAllLines(Index).Select(l => JsonNode.Parse(l)!["Id"]!.GetValue<string>()).ToArray();

    [Fact]
    public void TheMigration_CompactsAnOldSuccessToItsSummary_AndMovesEverythingElse_LosingNoRun()
    {
        Live("oldpass00001", RunState.Exited, 0, _now.AddHours(-3));
        Live("newpass00001", RunState.Exited, 0, _now.AddMinutes(-10));
        Live("oldfail00001", RunState.Exited, 1, _now.AddHours(-3));
        var compactedBefore = Retention.ThisProcess.Compacted;

        Assert.Equal(3, Store.ArchiveFinished());

        Assert.Empty(Directory.EnumerateFiles(Runs, "*.json"));
        // compacted, not moved: the summary is all that is kept of a success past retain-success
        Assert.Equal(new[] { "newpass00001", "oldfail00001" }, Archived());
        Assert.Equal(new[] { "newpass00001", "oldfail00001", "oldpass00001" }, IndexIds().Order().ToArray());
        Assert.True(Retention.ThisProcess.Compacted > compactedBefore);
        // and every run still answers from history
        Assert.Equal(new[] { "newpass00001", "oldfail00001", "oldpass00001" },
            Store.LoadHistory().Select(r => r.Id).Order().ToArray());
        Assert.Empty(TempsUnder(_home.Path));
    }

    [Fact]
    public void AMigrationKilledBetweenTheSummaryAndTheDelete_LosesNothing_AndTheNextPassesLeaveNoDuplicate()
    {
        var path = Live("oldpass00002", RunState.Exited, 0, _now.AddHours(-3));
        Retention.AfterCompactionSummaryForTest = _ => throw new IOException("killed");

        Assert.Equal(0, Store.ArchiveFinished());

        // the summary is written and the record is still live: in both places, never in neither
        Assert.True(File.Exists(path));
        Assert.Equal(new[] { "oldpass00002" }, IndexIds());
        Assert.Equal(new[] { "oldpass00002" }, Store.LoadHistory().Select(r => r.Id).ToArray());

        Retention.AfterCompactionSummaryForTest = null;
        Assert.Equal(1, Store.ArchiveFinished());

        Assert.False(File.Exists(path));
        Assert.Equal(new[] { "oldpass00002", "oldpass00002" }, IndexIds());
        Assert.Equal(new[] { "oldpass00002" }, Store.LoadHistory().Select(r => r.Id).ToArray());

        // the index compaction takes the duplicate
        Assert.True(Retention.CompactIndex(RetentionPolicy.Default, _now, new PruneReport(), force: true));
        Assert.Equal(new[] { "oldpass00002" }, IndexIds());
        Assert.Equal(new[] { "oldpass00002" }, Store.LoadHistory().Select(r => r.Id).ToArray());
        Assert.Empty(TempsUnder(_home.Path));
    }

    [Fact]
    public void AnOldSuccessACutShortMoveLeftInBothPlaces_FinishesItsMove_ThenTheArchivePassTrimsIt()
    {
        var path = Live("bothplace02", RunState.Exited, 0, _now.AddHours(-3));
        Directory.CreateDirectory(Done);
        File.Copy(path, Path.Combine(Done, "bothplace02.json"));
        File.WriteAllText(Index, IndexLine("bothplace02", RunState.Exited, 0, "g", _now.AddHours(-3)) + "\n");

        Assert.Equal(1, Store.ArchiveFinished());

        // moved, not compacted, and not indexed twice
        Assert.False(File.Exists(path));
        Assert.Equal(new[] { "bothplace02" }, Archived());
        Assert.Equal(new[] { "bothplace02" }, IndexIds());

        Sweep();

        Assert.Empty(Archived());
        Assert.Equal(new[] { "bothplace02" }, IndexIds());
        Assert.Equal(new[] { "bothplace02" }, Store.LoadHistory().Select(r => r.Id).ToArray());
    }

    [Fact]
    public void OnAFullVolume_TheMigrationLeavesRecordsLive_AndWritesNothing()
    {
        var path = Live("oldpass00003", RunState.Exited, 0, _now.AddHours(-3));
        Staged.VolumeForTest = _ => (1024L * 1024, 100L * 1024 * 1024 * 1024);

        var (err, moved) = CaptureErr(() => Store.ArchiveFinished());

        Assert.Equal(0, moved);
        Assert.True(File.Exists(path));
        Assert.False(File.Exists(Index));
        Assert.Contains("skipped archiving finished records", err);
        Assert.Empty(TempsUnder(_home.Path));
    }

    // ── the summary index ────────────────────────────────────────────────────────────────────

    [Fact]
    public void IndexCompaction_DropsAgedDuplicateAndTornLines_ButNeverOneWhoseRecordIsStillArchived()
    {
        Directory.CreateDirectory(Done);
        var lines = new[]
        {
            IndexLine("a", RunState.Exited, 0, "g", _now.AddDays(-8)),
            IndexLine("b", RunState.Exited, 1, "g", _now.AddDays(-1)),
            "{\"Id\":\"c\",\"Sta",
            IndexLine("d", RunState.Exited, 1, "g", _now.AddDays(-8)),
            // camelCase, as the doc's example spells it: read by name, either case
            "{\"id\":\"e\",\"state\":\"exited\",\"exit\":0,\"ended\":\"" + _now.AddHours(-1).ToString("o") + "\"}",
            IndexLine("b", RunState.Exited, 0, "g", _now.AddHours(-20)),
        };
        File.WriteAllText(Index, string.Join("\n", lines) + "\n");
        File.WriteAllText(Path.Combine(Done, "d.json"), "{}");
        var report = new PruneReport { At = _now };

        Assert.True(Retention.CompactIndex(RetentionPolicy.Default, _now, report, force: true));

        Assert.Equal(new[] { lines[3], lines[4], lines[5] }, File.ReadAllLines(Index));
        Assert.Equal(3, report.Freed[PruneReport.RunSummaries].Files);
        Assert.Empty(TempsUnder(_home.Path));
    }

    [Fact]
    public void OverTheIndexCap_TheOldestLinesGo()
    {
        Directory.CreateDirectory(Done);
        var lines = Enumerable.Range(0, 100)
            .Select(i => IndexLine($"r{i:000}", RunState.Exited, 0, "g", _now.AddMinutes(-200 + i))).ToArray();
        File.WriteAllText(Index, string.Join("\n", lines) + "\n");
        var keep = lines[^30..];
        var cap = keep.Sum(l => Encoding.UTF8.GetByteCount(l) + 1);

        Assert.True(Retention.CompactIndex(RetentionPolicy.Default with { IndexCapBytes = cap }, _now, new PruneReport(), force: false));

        Assert.Equal(keep, File.ReadAllLines(Index));
    }

    [Fact]
    public void AnIndexCompactionCutShort_LeavesTheIndexWhole_AndACrashsTempFileIsReapedByAge()
    {
        Directory.CreateDirectory(Done);
        File.WriteAllText(Index,
            IndexLine("old", RunState.Exited, 0, "g", _now.AddDays(-9)) + "\n" +
            IndexLine("new", RunState.Exited, 0, "g", _now.AddHours(-1)) + "\n");
        var before = File.ReadAllBytes(Index);
        Retention.DuringIndexCompactionForTest = () => throw new IOException("power cut");

        var (err, compacted) = CaptureErr(() => Retention.CompactIndex(RetentionPolicy.Default, _now, new PruneReport(), force: true));

        Assert.False(compacted);
        Assert.Equal(before, File.ReadAllBytes(Index));
        Assert.Empty(TempsUnder(_home.Path));
        Assert.Contains("power cut", err);

        // a crash (no finally) leaves the temp file: the next pass past its age reaps it and compacts
        Retention.DuringIndexCompactionForTest = null;
        var leftover = Path.Combine(Done, "index.jsonl.999-1.tmp");
        File.WriteAllBytes(leftover, before);
        File.SetLastWriteTimeUtc(leftover, _now.AddHours(-2));

        var report = Sweep();

        Assert.False(File.Exists(leftover));
        Assert.Equal(1, report.Freed[PruneReport.TempFiles].Files);
        Assert.Equal(new[] { IndexLine("new", RunState.Exited, 0, "g", _now.AddHours(-1)) }, File.ReadAllLines(Index));
        Assert.Empty(TempsUnder(_home.Path));
    }

    // ── leftovers ────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void TempFilesOlderThanAnHour_AreReapedAnywhereInTheStore_AndYoungerOnesAreNot()
    {
        string Temp(string relative, TimeSpan age)
        {
            var path = _home.WriteFile(relative, "partial");
            File.SetLastWriteTimeUtc(path, _now - age);
            return path;
        }
        var stale = new[]
        {
            Temp("host-cpu.1234.tmp", TimeSpan.FromHours(2)),
            Temp("runs/abc.json.77-1.tmp", TimeSpan.FromHours(2)),
            Temp("runs/done/abc.json.77-1.tmp", TimeSpan.FromHours(3)),
            Temp("history/k.jsonl.77.tmp", TimeSpan.FromDays(2)),
        };
        var fresh = Temp("host-cpu.5678.tmp", TimeSpan.FromMinutes(5));
        var sample = _home.WriteFile("host-cpu", "1 2 3 4 5");
        File.SetLastWriteTimeUtc(sample, _now.AddDays(-3));

        var report = Sweep();

        Assert.All(stale, p => Assert.False(File.Exists(p), p));
        Assert.True(File.Exists(fresh));
        Assert.True(File.Exists(sample));
        Assert.Equal(4, report.Freed[PruneReport.TempFiles].Files);
    }

    [Fact]
    public void AKillRequestForARunWithNoLiveRecord_IsReaped_AndOneForALiveRunIsKept()
    {
        string Kill(string id, TimeSpan age)
        {
            var path = Path.Combine(Runs, id + ".kill");
            File.WriteAllText(path, "reason");
            File.SetLastWriteTimeUtc(path, _now - age);
            return path;
        }
        var gone = Kill("gone", TimeSpan.FromHours(2));
        var live = Kill("live", TimeSpan.FromHours(2));
        File.WriteAllText(Path.Combine(Runs, "live.json"), "{}");
        var fresh = Kill("fresh", TimeSpan.FromMinutes(5));

        // a room file and who followed it go the same way
        var room = Path.ChangeExtension(gone, RoomFile.Extension);
        File.Copy(gone, room);
        File.SetLastWriteTimeUtc(room, File.GetLastWriteTimeUtc(gone));

        var report = Sweep();

        Assert.False(File.Exists(gone));
        Assert.False(File.Exists(room));
        Assert.True(File.Exists(live));
        Assert.True(File.Exists(fresh));
        Assert.Equal(2, report.Freed[PruneReport.KillRequests].Files);
    }

    [Fact]
    public void AStalePassIsNotRerun_UntilItIsDue()
    {
        Assert.True(Retention.Sweep(RetentionPolicy.Default, TimeSpan.FromHours(24), now: _now).Ran);
        Assert.False(Retention.Sweep(RetentionPolicy.Default, TimeSpan.FromHours(24), now: _now.AddMinutes(1)).Ran);
        Assert.True(Retention.Sweep(RetentionPolicy.Default, TimeSpan.FromHours(24), now: _now + Retention.PassEvery).Ran);
    }

    // ── append-only logs ─────────────────────────────────────────────────────────────────────

    [Fact]
    public void TheCeilingOverrideLog_IsCappedToItsNewestHalf_OnWholeLines()
    {
        var path = RunCeiling.OverrideLogPath;
        var cap = RunCeiling.OverrideLogCapBytes;
        var sb = new StringBuilder();
        for (var i = 0; sb.Length < cap + 200_000; i++)
            sb.Append(new JsonObject { ["n"] = i, ["pad"] = new string('x', 90) }.ToJsonString()).Append('\n');
        File.WriteAllText(path, sb.ToString());

        new RunCeiling(2048, null, 2048, null, "FLEET_HUB_OK", null).LogOverride("the-latest", ["--x"], "/");

        var size = new FileInfo(path).Length;
        Assert.InRange(size, cap / 2 - 200, cap / 2 + 400);
        var lines = File.ReadAllLines(path);
        Assert.All(lines, l => JsonNode.Parse(l));
        Assert.Equal("the-latest", JsonNode.Parse(lines[^1])!["command"]!.GetValue<string>());
        Assert.Empty(TempsUnder(_home.Path));
    }

    [Fact]
    public void TheHistory_IsCappedByBytes_NewestKept()
    {
        var dir = Path.Combine(_home.Path, "history");
        Directory.CreateDirectory(dir);
        for (var i = 0; i < 5; i++)
        {
            var f = Path.Combine(dir, $"k{i}.jsonl");
            File.WriteAllText(f, new string('x', 1000));
            File.SetLastWriteTimeUtc(f, _now.AddMinutes(-10 + i));
        }

        var (files, bytes) = History.CapBytes(2500);

        Assert.Equal((3, 3000L), (files, bytes));
        Assert.Equal(new[] { "k3.jsonl", "k4.jsonl" }, Directory.EnumerateFiles(dir, "*.jsonl").Select(Path.GetFileName).Order().ToArray());
    }

    // ── space and staging ────────────────────────────────────────────────────────────────────

    [Fact]
    public void OnAFullVolume_RewritesAreSkippedAndSaid_WhileDeletesStillFreeSpace()
    {
        Directory.CreateDirectory(Done);
        File.WriteAllText(Index,
            IndexLine("old", RunState.Exited, 0, "g", _now.AddDays(-9)) + "\n" +
            IndexLine("new", RunState.Exited, 0, "g", _now.AddHours(-1)) + "\n");
        Archive("expired", RunState.Exited, 1, "g", _now.AddHours(-30));
        var index = File.ReadAllBytes(Index);
        var log = _proj.WriteFile(".tman/test.log", string.Concat(Enumerable.Range(0, 20_000).Select(i => $"line {i}\n")));
        var logBytes = File.ReadAllBytes(log);
        Staged.VolumeForTest = _ => (10L * 1024 * 1024, 100L * 1024 * 1024 * 1024);

        var (err, report) = CaptureErr(() =>
        {
            var r = Sweep();
            Assert.Equal(0, Retention.CutLogToTail(log, 1024, "the run passed"));
            return r;
        });

        Assert.Equal(index, File.ReadAllBytes(Index));
        Assert.Equal(logBytes, File.ReadAllBytes(log));
        Assert.Contains("skipped compacting the run summary index", err);
        Assert.Contains("skipped trimming test.log", err);
        // removing needs no room: the expired record still went
        Assert.DoesNotContain("expired", Archived());
        Assert.Equal(1, report.Freed[PruneReport.ArchivedRecords].Files);
        Assert.Empty(TempsUnder(_home.Path));
        Assert.Empty(TempsUnder(_proj.Path));
    }

    [Fact]
    public void AStagedWriteThatFails_LeavesTheOriginalAndNoTempFile()
    {
        var path = _home.WriteFile("target.txt", "original");

        var (err, ok) = CaptureErr(() => Staged.Replace(path, 100, s =>
        {
            s.Write(new byte[50]);
            throw new IOException("No space left on device");
        }, "testing a write"));

        Assert.False(ok);
        Assert.Equal("original", File.ReadAllText(path));
        Assert.Empty(TempsUnder(_home.Path));
        Assert.Contains("No space left on device", err);

        // a write that comes up short of what it promised fails its verify step the same way
        Assert.False(CaptureErr(() => Staged.Replace(path, 100, s => s.Write(new byte[99]), "testing a short write")).Result);
        Assert.Equal("original", File.ReadAllText(path));
        Assert.Empty(TempsUnder(_home.Path));
    }

    // ── run logs ─────────────────────────────────────────────────────────────────────────────

    string Logs => Path.Combine(_proj.Path, RunLog.DirName);

    static string Lines(int count, string prefix = "line") =>
        string.Concat(Enumerable.Range(0, count).Select(i => $"{prefix} {i:000000}\n"));

    [Fact]
    public void APassingRunsLog_IsCutToItsTail_AndAFailingRunsIsKeptWhole()
    {
        var policy = RetentionPolicy.Default;
        var output = Lines(60_000);   // ~720 KB

        using (var log = RunLog.Open(_proj.Path, "pass", "pass", "sh")!)
        {
            log.Write(output);
            log.Complete(new RunRecord { Id = "p", Command = "sh", Args = [], State = RunState.Exited, ExitCode = 0 });
        }
        var passed = File.ReadAllText(Path.Combine(Logs, "pass.log"));
        Assert.StartsWith("── tman: the run passed; kept the last", passed);
        Assert.True(Encoding.UTF8.GetByteCount(passed) <= policy.LogTailBytes + 200);
        Assert.EndsWith("line 059999\n", passed);
        // the tail starts on a whole line
        Assert.StartsWith("line ", passed.Split('\n')[1]);

        var err = new StringWriter();
        var prev = Console.Error;
        Console.SetError(err);
        try
        {
            using var log = RunLog.Open(_proj.Path, "fail", "fail", "sh")!;
            log.Write(output);
            log.Complete(new RunRecord { Id = "f", Command = "sh", Args = [], State = RunState.Exited, ExitCode = 1 });
        }
        finally { Console.SetError(prev); }
        Assert.Equal(output, File.ReadAllText(Path.Combine(Logs, "fail.log")));
        Assert.True(File.Exists(Path.Combine(Logs, "fail.fail.log")));
        Assert.Empty(TempsUnder(_proj.Path));
    }

    string Slug(string slug, int lines, TimeSpan age, bool failed, bool withLock = true)
    {
        Directory.CreateDirectory(Logs);
        var log = Path.Combine(Logs, slug + RunLog.LogSuffix);
        File.WriteAllText(log, Lines(lines, slug));
        var files = new List<string> { log };
        if (failed) { File.WriteAllText(Path.Combine(Logs, slug + RunLog.DigestSuffix), "digest"); files.Add(Path.Combine(Logs, slug + RunLog.DigestSuffix)); }
        if (withLock) { File.WriteAllText(Path.Combine(Logs, slug + RunLog.LockSuffix), ""); files.Add(Path.Combine(Logs, slug + RunLog.LockSuffix)); }
        foreach (var f in files) File.SetLastWriteTimeUtc(f, _now - age);
        return log;
    }

    [Fact]
    public void TheProjectSweep_KeepsEachSlugToThePolicy_AndLeavesAHeldOneAlone()
    {
        var policy = RetentionPolicy.Default;
        Slug("stale", 100, TimeSpan.FromDays(31), failed: true);
        var flaky = Slug("flaky", 60_000, TimeSpan.FromDays(8), failed: true);
        var broken = Slug("broken", 60_000, TimeSpan.FromDays(1), failed: true);
        var big = Slug("big", 60_000, TimeSpan.FromHours(1), failed: false);
        var busy = Slug("busy", 60_000, TimeSpan.FromHours(1), failed: false);
        var brokenBytes = File.ReadAllBytes(broken);
        var busyBytes = File.ReadAllBytes(busy);
        var leftover = _proj.WriteFile(".tman/big.log.1-1.tmp", "x");
        File.SetLastWriteTimeUtc(leftover, _now.AddHours(-2));

        using (Store.TryClaimLock(Path.Combine(Logs, "busy" + RunLog.LockSuffix)))
            Retention.SweepProjectLogs(Logs, ownSlug: null, policy, _now);

        // unused for 30 days: the log, its digest and its lock, all three
        Assert.False(File.Exists(Path.Combine(Logs, "stale.log")));
        Assert.False(File.Exists(Path.Combine(Logs, "stale.fail.log")));
        Assert.False(File.Exists(Path.Combine(Logs, "stale.lock")));
        // a failure not superseded in 7 days: cut to its tail, its digest kept
        Assert.True(new FileInfo(flaky).Length <= policy.LogTailBytes + 200);
        Assert.True(File.Exists(Path.Combine(Logs, "flaky.fail.log")));
        // a recent failure is evidence, whole
        Assert.Equal(brokenBytes, File.ReadAllBytes(broken));
        // a pass an older tman left whole: cut to its tail
        Assert.True(new FileInfo(big).Length <= policy.LogTailBytes + 200);
        // a slug a run holds is that run's
        Assert.Equal(busyBytes, File.ReadAllBytes(busy));
        Assert.False(File.Exists(leftover));
    }

    [Fact]
    public void OverTheProjectCap_PassingLogsGoFirst_ThenTheOldestFailures_KeepingTheirDigests()
    {
        var pass1 = Slug("pass1", 1000, TimeSpan.FromHours(5), failed: false);
        var pass2 = Slug("pass2", 1000, TimeSpan.FromHours(1), failed: false);
        var fail1 = Slug("fail1", 1000, TimeSpan.FromHours(6), failed: true);
        var fail2 = Slug("fail2", 1000, TimeSpan.FromHours(2), failed: true);
        var digests = Directory.EnumerateFiles(Logs, "*" + RunLog.DigestSuffix).Sum(f => new FileInfo(f).Length);
        // room for one log beside the digests: both passes and the older failure go
        var cap = digests + new FileInfo(fail2).Length;

        var report = Retention.SweepProjectLogs(Logs, ownSlug: null, RetentionPolicy.Default with { ProjectLogCapBytes = cap }, _now);

        Assert.False(File.Exists(pass1));
        Assert.False(File.Exists(pass2));
        Assert.False(File.Exists(fail1));
        Assert.True(File.Exists(fail2));
        Assert.True(File.Exists(Path.Combine(Logs, "fail1.fail.log")));
        Assert.Equal(3, report.Evicted);
    }

    /// <summary>The run ends, failed, once the sweep has judged its log and before the sweep has its lock.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ALogWhoseRunFailsUnderTheSweep_IsKeptWhole(bool overTheCap)
    {
        var log = Slug("live", 50_000, TimeSpan.FromMinutes(1), failed: false);
        var bytes = File.ReadAllBytes(log);
        var policy = overTheCap
            ? RetentionPolicy.Default with { LogTailBytes = 1_000_000, ProjectLogCapBytes = 1 }
            : RetentionPolicy.Default with { LogTailBytes = 1000 };
        var ended = 0;
        Retention.JudgedForTest.Value = slug =>
        {
            if (ended++ == 0) File.WriteAllText(Path.Combine(Logs, slug + RunLog.DigestSuffix), "FAILED tests/b.py::test_widget\n");
        };

        Retention.SweepProjectLogs(Logs, ownSlug: null, policy, _now);

        Assert.Equal(1, ended);
        Assert.Equal(bytes, File.ReadAllBytes(log));
    }

    /// <summary>The slug is run again, and passes, once the sweep has judged it and before the sweep has its lock.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ALogWrittenAgainUnderTheSweep_IsKept(bool overTheCap)
    {
        var age = overTheCap ? TimeSpan.FromMinutes(1) : RetentionPolicy.Default.SlugUnusedAfter + TimeSpan.FromDays(1);
        var log = Slug("back", 5_000, age, failed: false);
        var policy = overTheCap ? RetentionPolicy.Default with { ProjectLogCapBytes = 1 } : RetentionPolicy.Default;
        var ran = 0;
        Retention.JudgedForTest.Value = _ =>
        {
            ran++;
            File.WriteAllText(log, "the later run\n");
            File.SetLastWriteTimeUtc(log, _now);
        };

        Retention.SweepProjectLogs(Logs, ownSlug: null, policy, _now);

        Assert.Equal(1, ran);
        Assert.Equal("the later run\n", File.ReadAllText(log));
    }

    // ── tman storage ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task TmanStorage_ReportsEveryKindThePolicyAndTheLastPrune_AsTextAndAsJson()
    {
        Archive("s", RunState.Exited, 0, "g", _now.AddMinutes(-5), pad: 3000);
        Archive("f", RunState.Exited, 1, "g", _now.AddMinutes(-4));
        var stale = _home.WriteFile("host-cpu.42.tmp", "x");
        File.SetLastWriteTimeUtc(stale, _now.AddHours(-3));
        _proj.WriteFile(Config.FileName, "defaults {\n    retain-success \"2h\"\n    retain-summary \"14d\"\n}\n");
        _proj.WriteFile(".tman/test.log", "hello\n");

        var text = await TmanProcess.Run(_home.Path, _proj.Path, null, "storage");
        Assert.Equal(0, text.Exit);
        foreach (var label in new[] { "live records", "archived records", "run summaries", "history keys", "locks",
                     "kill requests", "temp files", "ceiling overrides", "run logs (this project)" })
            Assert.Contains(label, text.Out);
        Assert.Contains("successes 2h", text.Out);
        Assert.Contains("14d", text.Out);
        // the sweep the command ran first took the stale temp file, and says so
        Assert.Matches(@"last prune: .*temp files: 1 file\(s\)", text.Out);

        var json = await TmanProcess.Run(_home.Path, _proj.Path, null, "storage", "--json");
        Assert.Equal(0, json.Exit);
        var doc = JsonNode.Parse(json.Out)!;
        Assert.Equal(1, doc["schema"]!.GetValue<int>());
        var kinds = doc["kinds"]!.AsArray().ToDictionary(k => k!["kind"]!.GetValue<string>());
        Assert.Equal(2, kinds["archived-records"]!["files"]!.GetValue<int>());
        Assert.Equal(64L * 1024 * 1024, kinds["archived-records"]!["capBytes"]!.GetValue<long>());
        Assert.Equal(2, kinds["run-summaries"]!["files"]!.GetValue<int>());
        Assert.Equal(0, kinds["temp-files"]!["files"]!.GetValue<int>());
        Assert.Equal(1, kinds["run-logs"]!["files"]!.GetValue<int>());
        Assert.Equal(7200, doc["policy"]!["retainSuccessSeconds"]!.GetValue<double>());
        Assert.Equal(14 * 86400, doc["policy"]!["retainSummarySeconds"]!.GetValue<double>());
        Assert.NotNull(doc["lastPrune"]!["at"]);

        Assert.NotEqual(0, (await TmanProcess.Run(_home.Path, _proj.Path, null, "storage", "--bogus")).Exit);
    }

    [Fact]
    public void RetentionWindows_AreReadFromTmanKdl_WithDays()
    {
        Assert.Equal(TimeSpan.FromDays(14), Caps.ParseDuration("14d"));
        var caps = Caps.With(Caps.With(new Caps(), "retain-success", "30m", "retain-success"), "retain-summary", "3d", "retain-summary");
        Assert.Equal((TimeSpan.FromMinutes(30), TimeSpan.FromDays(3)), (caps.RetainSuccess!.Value, caps.RetainSummary!.Value));
        // a success never outlives a failure, a summary never its record
        var odd = RetentionPolicyFrom("retain \"2h\"\n    retain-success \"5h\"\n    retain-summary \"1h\"");
        Assert.Equal((TimeSpan.FromHours(2), TimeSpan.FromHours(2)), (odd.RetainSuccess, odd.RetainSummary));
    }

    RetentionPolicy RetentionPolicyFrom(string defaults)
    {
        _proj.WriteFile(Config.FileName, $"defaults {{\n    {defaults}\n}}\n");
        var prev = Directory.GetCurrentDirectory();
        Directory.SetCurrentDirectory(_proj.Path);
        try { return RetentionPolicy.FromConfig(Config.EffectiveCaps(null, new Caps(), Config.Load()).Retain!.Value); }
        finally { Directory.SetCurrentDirectory(prev); }
    }
}
