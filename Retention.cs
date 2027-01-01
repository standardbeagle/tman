using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Tman;

/// <summary>
/// How long each kind of data tman keeps survives, and how large each may grow
/// (docs/storage-and-retention.md, the parts marked [retention]). The windows come from `.tman.kdl`
/// (<c>retain</c>, <c>retain-success</c>, <c>retain-summary</c>); the byte caps are fixed.
/// </summary>
public sealed record RetentionPolicy
{
    /// <summary>A failure's full archived record, and every finished record's longest life.</summary>
    public TimeSpan Retain { get; init; } = TimeSpan.FromHours(24);
    /// <summary>A success's full archived record; after it only the summary line is left.</summary>
    public TimeSpan RetainSuccess { get; init; } = TimeSpan.FromHours(1);
    /// <summary>A summary line in the archive's index.</summary>
    public TimeSpan RetainSummary { get; init; } = TimeSpan.FromDays(7);

    public long ArchiveCapBytes { get; init; } = 64L * 1024 * 1024;
    public long IndexCapBytes { get; init; } = 16L * 1024 * 1024;
    public long HistoryCapBytes { get; init; } = 16L * 1024 * 1024;
    public long OverridesCapBytes { get; init; } = 1024 * 1024;
    /// <summary>A temp file older than this is a killed writer's, never a write in progress.</summary>
    public TimeSpan TempAge { get; init; } = TimeSpan.FromHours(1);

    /// <summary>What a passing run's log is cut to, and a failing one's once it has stood unsuperseded for <see cref="FailedLogTailAfter"/>.</summary>
    public long LogTailBytes { get; init; } = 256 * 1024;
    public long ProjectLogCapBytes { get; init; } = 256L * 1024 * 1024;
    public TimeSpan FailedLogTailAfter { get; init; } = TimeSpan.FromDays(7);
    /// <summary>A slug whose log, digest and lock have all been untouched this long goes, all three.</summary>
    public TimeSpan SlugUnusedAfter { get; init; } = TimeSpan.FromDays(30);

    public static readonly RetentionPolicy Default = new();

    /// <summary>
    /// The policy `.tman.kdl` sets around <paramref name="retain"/>. A config that cannot be read falls back
    /// to the defaults, as <c>retain</c> itself does: a broken config must not stop housekeeping. A success
    /// is never kept longer than a failure, and a summary never shorter than the record it summarises.
    /// </summary>
    public static RetentionPolicy FromConfig(TimeSpan retain)
    {
        Caps? caps = null;
        try { caps = Config.EffectiveCaps(null, new Caps(), Config.Load()); }
        catch (Exception e) when (e is FormatException or KnownError or IOException or UnauthorizedAccessException) { }
        var success = caps?.RetainSuccess ?? Default.RetainSuccess;
        var summary = caps?.RetainSummary ?? Default.RetainSummary;
        return new RetentionPolicy
        {
            Retain = retain,
            RetainSuccess = success < retain ? success : retain,
            RetainSummary = summary > retain ? summary : retain,
        };
    }
}

/// <summary>What one retention pass removed, per kind of data. Counts only what actually went.</summary>
public sealed class PruneReport
{
    public const string ArchivedRecords = "archived records";
    /// <summary>Finished records compacted out of the live directory by the archive's move.</summary>
    public const string LiveRecords = "live records";
    public const string RunSummaries = "run summaries";
    public const string TempFiles = "temp files";
    public const string KillRequests = "kill requests";
    public const string HistoryKeys = "history keys";
    public const string CeilingOverrides = "ceiling overrides";
    public const string RunLogs = "run logs";

    public DateTime At { get; init; }
    public bool Ran { get; set; }
    public bool Forced { get; init; }
    /// <summary>Successes whose full record went, leaving their summary line.</summary>
    public int Compacted { get; set; }
    /// <summary>Entries that went because a byte cap was reached rather than a window.</summary>
    public int Evicted { get; set; }
    public readonly SortedDictionary<string, (int Files, long Bytes)> Freed = new(StringComparer.Ordinal);

    public void Add(string kind, int files, long bytes)
    {
        if (files == 0 && bytes == 0) return;
        Freed.TryGetValue(kind, out var was);
        Freed[kind] = (was.Files + files, was.Bytes + bytes);
    }

    public int Files => Freed.Values.Sum(v => v.Files);
    public long Bytes => Freed.Values.Sum(v => v.Bytes);

    public void AddAll(PruneReport other)
    {
        foreach (var (kind, (files, bytes)) in other.Freed) Add(kind, files, bytes);
        Compacted += other.Compacted;
        Evicted += other.Evicted;
        Ran |= other.Ran;
    }
}

/// <summary>
/// The retention pass: ages and caps the archive of finished runs and its summary index, reaps temp files
/// killed writers left and kill requests for runs that are gone, caps the ceiling-override log and the
/// prediction history by bytes. Runs from every command's sweep at most once per <see cref="PassEvery"/>
/// (`tman clean` forces it) and records what it did in <c>runs/prune.last</c>, which `tman storage` reads.
/// Deleting needs no free space, so the pass removes what is due even on a full disk; only its rewrites
/// (index compaction, log tails, the override log) are skipped there (<see cref="Staged.HasRoom"/>).
/// </summary>
public static class Retention
{
    /// <summary>The least time between two passes from the automatic sweep.</summary>
    public static readonly TimeSpan PassEvery = TimeSpan.FromMinutes(15);

    internal static string RunsDir => Path.Combine(Store.Root, "runs");
    /// <summary>The archive of finished records (owned by the archive split, see <see cref="Store"/>).</summary>
    internal static string ArchiveDir => Path.Combine(RunsDir, "done");
    internal static string IndexPath => Path.Combine(ArchiveDir, "index.jsonl");
    internal static string ArchiveLockPath => Path.Combine(RunsDir, "archive.lock");
    internal static string StampPath => Path.Combine(RunsDir, "prune.last");
    internal static string OverridesLockPath => Path.Combine(Store.Root, "ceiling-overrides.lock");

    /// <summary>Everything the passes of this process freed, for `tman clean` to report.</summary>
    public static readonly PruneReport ThisProcess = new();

    /// <summary>Test seam: called between a compacted success's summary landing and its live record's delete.</summary>
    internal static Action<string>? AfterCompactionSummaryForTest;

    /// <summary>Test seam: the policy the archive's move compacts by, in place of `.tman.kdl`'s.</summary>
    internal static RetentionPolicy? PolicyForTest;

    static RetentionPolicy? _configured;

    /// <summary>The policy of this process's `.tman.kdl`, read once.</summary>
    static RetentionPolicy Configured
    {
        get
        {
            if (PolicyForTest is { } p) return p;
            if (_configured is { } c) return c;
            TimeSpan retain;
            try { retain = Config.EffectiveCaps(null, new Caps(), Config.Load()).Retain ?? Reaper.DefaultRetain; }
            catch (Exception e) when (e is FormatException or KnownError or IOException or UnauthorizedAccessException) { retain = Reaper.DefaultRetain; }
            return _configured = RetentionPolicy.FromConfig(retain);
        }
    }

    /// <summary>
    /// True when the archive's move (<c>Store.ArchiveOne</c>) should compact <paramref name="r"/> instead
    /// of moving it: a success already older than <see cref="RetentionPolicy.RetainSuccess"/>, whose full
    /// record would only be deleted by the next pass. This is the upgrade migration's compaction step:
    /// build3's backlog of finished successes becomes summary lines without a copy each.
    /// </summary>
    internal static bool CompactsInsteadOfMoving(RunRecord r) =>
        MayTouchTheStore() && Passed(r.State, r.ExitCode) && DateTime.UtcNow - r.HeartbeatUtc > Configured.RetainSuccess;

    /// <summary>
    /// False inside a test host whose TMAN_HOME is not set: there <see cref="Store.Root"/> falls back to the
    /// real <c>~/.tman</c> of whoever runs the suite, and a test that reached the store after its class put
    /// TMAN_HOME back to unset ran this pass against build3's live store (2026-12-12: 306 archived records
    /// deleted). The suite sets a throwaway default (NeverTheRealStore); this is the second lock on the
    /// same door, owned by the code that deletes. The shipped binary is never a test host.
    /// </summary>
    internal static bool MayTouchTheStore() =>
        !RefusesTheStore(Environment.GetEnvironmentVariable("TMAN_HOME"), UnderTestHost);

    internal static bool RefusesTheStore(string? tmanHome, bool underTestHost) =>
        underTestHost && string.IsNullOrEmpty(tmanHome);

    internal static readonly bool UnderTestHost =
        System.Reflection.Assembly.GetEntryAssembly()?.GetName().Name is { } entry
        && (entry.Equals("testhost", StringComparison.OrdinalIgnoreCase)
            || entry.StartsWith("testhost.", StringComparison.OrdinalIgnoreCase)
            || entry.Contains("xunit", StringComparison.OrdinalIgnoreCase));

    /// <summary>Counts a success the archive's move compacted, for `tman clean`.</summary>
    internal static void CountCompacted(long bytes)
    {
        lock (ThisProcess)
        {
            ThisProcess.Compacted++;
            ThisProcess.Add(PruneReport.LiveRecords, 1, bytes);
        }
    }

    /// <summary>Test seam: called after the index's compacted copy is staged, before it replaces the index.</summary>
    internal static Action? DuringIndexCompactionForTest;

    /// <summary>
    /// Runs the retention pass when it is due (or <paramref name="force"/>). Never throws for the
    /// filesystem: a step that fails says so on stderr and the rest still run.
    /// </summary>
    public static PruneReport Sweep(TimeSpan retain, bool force = false, DateTime? now = null) =>
        Sweep(null, retain, force, now);

    internal static PruneReport Sweep(RetentionPolicy? policy, TimeSpan retain, bool force = false, DateTime? now = null)
    {
        var at = now ?? DateTime.UtcNow;
        var report = new PruneReport { At = at, Forced = force };
        if (!MayTouchTheStore()) return report;
        if (!force && !Due(at)) return report;
        if (!ClaimPass(at)) return report;
        var p = policy ?? RetentionPolicy.FromConfig(retain);
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        report.Ran = true;

        Step("reaping temp files", () => ReapTemps(p, at, report));
        Step("reaping kill requests", () => ReapKillRequests(p, at, report));
        DateTime? compacted = null;
        Step("pruning the archive", () =>
        {
            using var held = ClaimLock(ArchiveLockPath, TimeSpan.FromMilliseconds(200));
            // a mover or another pass holds it: the archive is left to the next pass, never waited on
            if (held is null) return;
            PruneArchive(p, at, report);
            if (CompactIndex(p, at, report, force)) compacted = at;
        });
        Step("capping the ceiling-override log", () =>
            report.Add(PruneReport.CeilingOverrides, 0, CapAppendLog(RunCeiling.OverrideLogPath, OverridesLockPath, p.OverridesCapBytes)));
        Step("capping the prediction history", () =>
        {
            var (files, bytes) = History.CapBytes(p.HistoryCapBytes);
            report.Add(PruneReport.HistoryKeys, files, bytes);
            report.Evicted += files;
        });
        Step("recording the prune", () => WriteStamp(report, System.Diagnostics.Stopwatch.GetElapsedTime(started), compacted));
        lock (ThisProcess) ThisProcess.AddAll(report);
        return report;
    }

    static void Step(string what, Action step)
    {
        try { step(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Staged.SayOnce("retention:" + what, $"tman: {what} failed: {e.Message}");
        }
    }

    /// <summary>True when the last pass (the stamp's write time) is <see cref="PassEvery"/> old or more, or there was none.</summary>
    static bool Due(DateTime at)
    {
        try
        {
            if (!File.Exists(StampPath)) return true;
            var age = at - File.GetLastWriteTimeUtc(StampPath);
            return age >= PassEvery || age < TimeSpan.Zero;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>
    /// Marks the pass as taken before doing it, so the tman calls that start in the same moment do not all
    /// run it. A store where the stamp cannot be written runs no pass: that is a store a sweep cannot
    /// clean either, and trying on every command would only make each one slower.
    /// </summary>
    static bool ClaimPass(DateTime at)
    {
        try
        {
            Directory.CreateDirectory(RunsDir);
            if (!File.Exists(StampPath)) File.WriteAllBytes(StampPath, []);
            File.SetLastWriteTimeUtc(StampPath, at);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>Claims a lock file, retrying for up to <paramref name="wait"/>. Null when it stays held.</summary>
    internal static FileStream? ClaimLock(string path, TimeSpan wait)
    {
        var until = DateTime.UtcNow + wait;
        while (true)
        {
            var held = Store.TryClaimLock(path);
            if (held is not null || DateTime.UtcNow >= until) return held;
            Thread.Sleep(10);
        }
    }

    /// <summary>Deletes <paramref name="path"/> and adds it to <paramref name="kind"/>; counts only a file that actually went.</summary>
    static bool Remove(string path, string kind, PruneReport report)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return false;
            var bytes = info.Length;
            info.Delete();
            if (File.Exists(path)) return false;
            report.Add(kind, 1, bytes);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    static long Length(string path)
    {
        try { return new FileInfo(path) is { Exists: true } f ? f.Length : 0; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return 0; }
    }

    // ── temp files and sidecars ─────────────────────────────────────────────────────────────────

    /// <summary>
    /// Every <c>*.tmp</c> under the store older than <see cref="RetentionPolicy.TempAge"/>: what a writer
    /// killed between its write and its rename left (<c>host-cpu.&lt;pid&gt;.tmp</c>, a record's, a history
    /// key's, an archive copy's). A write takes milliseconds, so an hour-old temp file is nobody's.
    /// </summary>
    internal static void ReapTemps(RetentionPolicy p, DateTime at, PruneReport report)
    {
        if (!Directory.Exists(Store.Root)) return;
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            MaxRecursionDepth = 4,
        };
        foreach (var f in new DirectoryInfo(Store.Root).EnumerateFiles("*.tmp", options).ToList())
            if (at - f.LastWriteTimeUtc > p.TempAge) Remove(f.FullName, PruneReport.TempFiles, report);
    }

    /// <summary>
    /// Kill requests (<c>runs/&lt;id&gt;.kill</c>) whose run has no live record: the run ended, and a request
    /// to kill it is moot. So is what is left of its room file and of who followed it (<see cref="RoomFile"/>), when its tman was
    /// killed too. The age guard keeps a request written a moment before its run's record moved.
    /// </summary>
    internal static void ReapKillRequests(RetentionPolicy p, DateTime at, PruneReport report)
    {
        if (!Directory.Exists(RunsDir)) return;
        foreach (var f in new DirectoryInfo(RunsDir).EnumerateFiles().Where(f => f.Extension is ".kill" or ServiceKeeper.RequestExtension or ServiceKeeper.TakenExtension or StopOrder.Extension or Pause.Extension or RoomFile.Extension or RoomFile.FollowsExtension).ToList())
        {
            if (at - f.LastWriteTimeUtc <= p.TempAge) continue;
            var id = Path.GetFileNameWithoutExtension(f.Name);
            if (File.Exists(Path.Combine(RunsDir, id + ".json"))) continue;
            // the only list of what it holds: let go first, and kept when that fails
            if (f.Extension == Pause.Extension && !Pause.Forget(id)) continue;
            Remove(f.FullName, PruneReport.KillRequests, report);
        }
    }

    // ── the archive ─────────────────────────────────────────────────────────────────────────────

    /// <summary>One finished run as retention judges it: from its index line, else from its record.</summary>
    internal readonly record struct Outcome(string Id, DateTime Ended, bool Passed, string? Group, bool HasSummary);

    readonly record struct Archived(string Path, string Id, long Bytes, DateTime Mtime);

    /// <summary>
    /// Ages and caps <c>runs/done</c>, by file write time (the record's heartbeat, set when it was moved):
    /// <list type="number">
    /// <item>past <see cref="RetentionPolicy.Retain"/>: gone, whatever it was;</item>
    /// <item>a success past <see cref="RetentionPolicy.RetainSuccess"/> whose summary is in the index:
    /// its full record goes (compacted). One with no summary line is kept to the full window, since its
    /// record is all that is left of it;</item>
    /// <item>over <see cref="RetentionPolicy.ArchiveCapBytes"/>: evicted least valuable first — records that
    /// cannot be read, then successes, then failures a later pass of the same group superseded, then
    /// failures a later failure of the same group repeats, then the rest; oldest first within each.</item>
    /// </list>
    /// The index is read only for the records it must judge, and parsed only on the lines that name one.
    /// Runs under the archive lock.
    /// </summary>
    internal static void PruneArchive(RetentionPolicy p, DateTime at, PruneReport report)
    {
        if (!Directory.Exists(ArchiveDir)) return;
        var remaining = new List<Archived>();
        foreach (var f in new DirectoryInfo(ArchiveDir).EnumerateFiles("*.json").ToList())
        {
            if (at - f.LastWriteTimeUtc > p.Retain) Remove(f.FullName, PruneReport.ArchivedRecords, report);
            else remaining.Add(new Archived(f.FullName, Path.GetFileNameWithoutExtension(f.Name), f.Length, f.LastWriteTimeUtc));
        }

        var overCap = remaining.Sum(a => a.Bytes) > p.ArchiveCapBytes;
        var judged = remaining.Where(a => overCap || at - a.Mtime > p.RetainSuccess).ToList();
        if (judged.Count == 0) return;
        var outcomes = ReadIndex(judged.Select(a => a.Id).ToHashSet(StringComparer.Ordinal), allGroups: overCap,
            out var lastPassByGroup);
        foreach (var a in judged)
            if (!outcomes.ContainsKey(a.Id) && Store.LoadPath(a.Path) is { } r)
                outcomes[a.Id] = new Outcome(a.Id, r.HeartbeatUtc, Passed(r.State, r.ExitCode), r.Group, HasSummary: false);

        foreach (var a in judged)
        {
            if (at - a.Mtime <= p.RetainSuccess) continue;
            if (outcomes.TryGetValue(a.Id, out var o) && o is { Passed: true, HasSummary: true }
                && Remove(a.Path, PruneReport.ArchivedRecords, report))
            {
                report.Compacted++;
                remaining.Remove(a);
            }
        }

        var total = remaining.Sum(a => a.Bytes);
        if (total <= p.ArchiveCapBytes) return;
        var latestFailureByGroup = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        foreach (var a in remaining)
            if (outcomes.TryGetValue(a.Id, out var o) && !o.Passed && o.Group is { } g
                && (!latestFailureByGroup.TryGetValue(g, out var t) || o.Ended > t))
                latestFailureByGroup[g] = o.Ended;
        int Rank(Archived a)
        {
            if (!outcomes.TryGetValue(a.Id, out var o)) return 0;
            if (o.Passed) return 1;
            if (o.Group is { } g && lastPassByGroup.TryGetValue(g, out var passed) && passed > o.Ended) return 2;
            if (o.Group is { } h && latestFailureByGroup.TryGetValue(h, out var newest) && newest > o.Ended) return 3;
            return 4;
        }
        foreach (var a in remaining.OrderBy(Rank).ThenBy(a => a.Mtime).ToList())
        {
            if (total <= p.ArchiveCapBytes) break;
            if (Remove(a.Path, PruneReport.ArchivedRecords, report))
            {
                total -= a.Bytes;
                report.Evicted++;
            }
        }
    }

    internal static bool Passed(RunState state, int? exit) => state == RunState.Exited && exit == 0;

    /// <summary>
    /// The outcomes of <paramref name="ids"/> from the index, the last line for an id winning. With
    /// <paramref name="allGroups"/>, also the latest passing run of every group the index names (a
    /// superseded failure is one older than it); that parses every line, so it is asked only when the
    /// archive is over its cap.
    /// </summary>
    internal static Dictionary<string, Outcome> ReadIndex(IReadOnlySet<string> ids, bool allGroups,
        out Dictionary<string, DateTime> lastPassByGroup)
    {
        var found = new Dictionary<string, Outcome>(StringComparer.Ordinal);
        lastPassByGroup = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        if (!File.Exists(IndexPath)) return found;
        using var reader = new StreamReader(Store.OpenForRead(IndexPath), Encoding.UTF8);
        while (reader.ReadLine() is { } line)
        {
            if (!allGroups && (QuickId(line) is not { } quick || !ids.Contains(quick))) continue;
            if (ReadIndexLine(line) is not { } o) continue;
            if (ids.Contains(o.Id)) found[o.Id] = o;
            if (allGroups && o is { Passed: true, Group: { } g }
                && (!lastPassByGroup.TryGetValue(g, out var t) || o.Ended > t))
                lastPassByGroup[g] = o.Ended;
        }
        return found;
    }

    static readonly string[] IdKeys = ["\"Id\":\"", "\"id\":\""];

    /// <summary>The id an index line names, found without parsing it; null when the shape is not the expected one.</summary>
    static string? QuickId(string line)
    {
        foreach (var key in IdKeys)
        {
            var at = line.IndexOf(key, StringComparison.Ordinal);
            if (at < 0) continue;
            var start = at + key.Length;
            var end = line.IndexOf('"', start);
            return end > start ? line[start..end] : null;
        }
        return null;
    }

    /// <summary>
    /// What retention needs of an index line: id, when the run ended, whether it passed, its group. Read by
    /// name, either case, so it does not depend on the rest of the summary's shape; a state may be the
    /// enum's number or its name. Null for a line that does not parse (a torn last line) or names no id.
    /// </summary>
    internal static Outcome? ReadIndexLine(string line)
    {
        if (line.Length == 0) return null;
        try
        {
            using var doc = JsonDocument.Parse(line);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            string? id = null, group = null;
            DateTime ended = default;
            RunState? state = null;
            int? exit = null;
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                var v = prop.Value;
                switch (prop.Name.ToLowerInvariant())
                {
                    case "id" when v.ValueKind == JsonValueKind.String: id = v.GetString(); break;
                    case "group" when v.ValueKind == JsonValueKind.String: group = v.GetString(); break;
                    case "heartbeatutc" or "ended" when v.ValueKind == JsonValueKind.String && v.TryGetDateTime(out var t):
                        ended = t.Kind == DateTimeKind.Local ? t.ToUniversalTime() : DateTime.SpecifyKind(t, DateTimeKind.Utc);
                        break;
                    case "state" when v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n): state = (RunState)n; break;
                    case "state" when v.ValueKind == JsonValueKind.String:
                        state = Enum.TryParse<RunState>(v.GetString(), ignoreCase: true, out var s) ? s : null;
                        break;
                    case "exitcode" or "exit" when v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var x): exit = x; break;
                }
            }
            if (string.IsNullOrEmpty(id)) return null;
            return new Outcome(id, ended, state is { } st && Passed(st, exit), group, HasSummary: true);
        }
        catch (JsonException) { return null; }
    }

    /// <summary>
    /// Rewrites the index without what it no longer needs: lines that do not parse (a crash's torn line),
    /// every line for an id but its last, lines past <see cref="RetentionPolicy.RetainSummary"/>, and then,
    /// over <see cref="RetentionPolicy.IndexCapBytes"/>, the oldest. A line whose full record is still in
    /// the archive is never dropped for age or size. Staged (<see cref="Staged.Replace"/>) under the archive
    /// lock, which every appender holds; an index that changed size while it was read is not replaced.
    /// Run only when due: the index is over its cap, or its oldest line is past the window by a seventh of
    /// it (a day of a 7-day window), so a busy host rewrites it about once a day, not every pass;
    /// <paramref name="force"/> always reads it, and rewrites it when anything is to go. True when the index was rewritten.
    /// </summary>
    internal static bool CompactIndex(RetentionPolicy p, DateTime at, PruneReport report, bool force)
    {
        var path = IndexPath;
        long length;
        try { length = new FileInfo(path) is { Exists: true } f ? f.Length : -1; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
        if (length <= 0) return false;

        // forced (`tman clean`), it always looks: duplicates and torn lines are not visible from the first line
        var slack = TimeSpan.FromTicks(Math.Max(TimeSpan.FromHours(1).Ticks, p.RetainSummary.Ticks / 7));
        if (!force && length <= p.IndexCapBytes && !OldestLinePast(path, at - p.RetainSummary - slack)) return false;

        var inArchive = Directory.Exists(ArchiveDir)
            ? Directory.EnumerateFiles(ArchiveDir, "*.json").Select(Path.GetFileNameWithoutExtension).ToHashSet(StringComparer.Ordinal)
            : [];
        var lines = new List<(string? Id, DateTime Ended, int Bytes)>();
        var last = new Dictionary<string, int>(StringComparer.Ordinal);
        using (var reader = new StreamReader(Store.OpenForRead(path), Encoding.UTF8))
            while (reader.ReadLine() is { } line)
            {
                var o = ReadIndexLine(line);
                if (o is { } ok) last[ok.Id] = lines.Count;
                lines.Add((o?.Id, o?.Ended ?? default, Encoding.UTF8.GetByteCount(line) + 1));
            }

        var keep = new bool[lines.Count];
        long kept = 0;
        for (var i = 0; i < lines.Count; i++)
        {
            var (id, ended, bytes) = lines[i];
            if (id is null || last[id] != i) continue;
            if (at - ended > p.RetainSummary && !inArchive.Contains(id)) continue;
            keep[i] = true;
            kept += bytes;
        }
        if (kept > p.IndexCapBytes)
            foreach (var i in Enumerable.Range(0, lines.Count).Where(i => keep[i] && !inArchive.Contains(lines[i].Id!))
                         .OrderBy(i => lines[i].Ended).ToList())
            {
                if (kept <= p.IndexCapBytes) break;
                keep[i] = false;
                kept -= lines[i].Bytes;
                report.Evicted++;
            }
        var dropped = keep.Count(k => !k);
        if (dropped == 0) return false;

        var replaced = Staged.Replace(path, kept, into =>
        {
            using var source = Store.OpenForRead(path);
            if (source.Length != length) throw new IOException("the index changed while it was being compacted");
            using var reader = new StreamReader(source, Encoding.UTF8);
            var newline = "\n"u8.ToArray();
            for (var i = 0; reader.ReadLine() is { } line; i++)
            {
                if (i >= keep.Length) throw new IOException("the index grew while it was being compacted");
                if (!keep[i]) continue;
                into.Write(Encoding.UTF8.GetBytes(line));
                into.Write(newline);
            }
            DuringIndexCompactionForTest?.Invoke();
        }, "compacting the run summary index");
        if (replaced) report.Add(PruneReport.RunSummaries, dropped, length - kept);
        return replaced;
    }

    /// <summary>True when the index's first line that parses ended before <paramref name="cutoff"/>. Lines are appended as runs end, so it is about the oldest.</summary>
    static bool OldestLinePast(string path, DateTime cutoff)
    {
        using var reader = new StreamReader(Store.OpenForRead(path), Encoding.UTF8);
        for (var n = 0; n < 16 && reader.ReadLine() is { } line; n++)
            if (ReadIndexLine(line) is { } o) return o.Ended < cutoff;
        return true;
    }

    // ── append-only logs ────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Caps an append-only line log (<c>ceiling-overrides.jsonl</c>) at <paramref name="cap"/>: past it the
    /// log is rewritten to its newest half, starting on a whole line. Under <paramref name="lockPath"/>, which
    /// appenders take too; a lock held elsewhere leaves it to the next call. Returns the bytes freed.
    /// </summary>
    internal static long CapAppendLog(string path, string lockPath, long cap)
    {
        if (Length(path) <= cap) return 0;
        using var held = Store.TryClaimLock(lockPath);
        return held is null ? 0 : CapAppendLogHeld(path, cap);
    }

    /// <summary><see cref="CapAppendLog"/> for a caller already holding the log's lock.</summary>
    internal static long CapAppendLogHeld(string path, long cap)
    {
        var length = Length(path);
        if (length <= cap) return 0;
        var start = Staged.TailStart(path, length, cap / 2);
        var keep = length - start;
        return Staged.Replace(path, keep, into => CopyRange(path, start, keep, [], into),
            $"capping {Path.GetFileName(path)}")
            ? length - keep
            : 0;
    }

    /// <summary>Writes <paramref name="header"/>, then exactly <paramref name="count"/> bytes of <paramref name="source"/> from <paramref name="from"/>.</summary>
    internal static void CopyRange(string source, long from, long count, byte[] header, Stream into)
    {
        into.Write(header);
        using var read = Store.OpenForRead(source);
        read.Seek(from, SeekOrigin.Begin);
        var buffer = new byte[81920];
        var left = count;
        while (left > 0)
        {
            var n = read.Read(buffer, 0, (int)Math.Min(buffer.Length, left));
            if (n <= 0) throw new IOException($"{source} ended {left} bytes short");
            into.Write(buffer, 0, n);
            left -= n;
        }
    }

    // ── run logs ────────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Cuts a run log to its last <paramref name="tailBytes"/> (from a whole line), with a header line saying
    /// so, staged through a temp file. Returns the bytes freed; 0 when it was short enough already or the
    /// rewrite was refused (which leaves it whole).
    /// </summary>
    internal static long CutLogToTail(string logPath, long tailBytes, string why)
    {
        var length = Length(logPath);
        if (length <= tailBytes) return 0;
        byte[] Header(long kept) => Encoding.UTF8.GetBytes(
            $"── tman: {why}; kept the last {Bytes(kept)} of {Bytes(length)} ──{Environment.NewLine}");
        // the header counts against the tail, so a cut log is within the bound and the next sweep leaves it be
        var start = Staged.TailStart(logPath, length, Math.Max(0, tailBytes - Header(tailBytes).Length - 16));
        var header = Header(length - start);
        var keep = header.Length + (length - start);
        if (keep >= length) return 0;
        return Staged.Replace(logPath, keep, into => CopyRange(logPath, start, length - start, header, into),
            $"trimming {Path.GetFileName(logPath)}")
            ? length - keep
            : 0;
    }

    /// <summary>Test seam, of the test's own flow only: a slug has been judged and its lock is not yet claimed.</summary>
    internal static readonly AsyncLocal<Action<string>?> JudgedForTest = new();

    /// <summary>
    /// Keeps a project's <c>.tman/</c> run logs to the policy, every slug but <paramref name="ownSlug"/>
    /// (the run calling this holds it): a slug untouched for <see cref="RetentionPolicy.SlugUnusedAfter"/>
    /// goes with its digest and its lock; a passing run's log over the tail is cut to it; a failing log
    /// that no pass superseded within <see cref="RetentionPolicy.FailedLogTailAfter"/> is cut to its tail
    /// (its digest stays); and past <see cref="RetentionPolicy.ProjectLogCapBytes"/> across <c>*.log</c>,
    /// passing logs go, oldest first, then failing logs (keeping their digests), oldest first. Each slug is
    /// touched only under its own lock, so a run of it never sees its log change underneath it.
    /// </summary>
    internal static PruneReport SweepProjectLogs(string dir, string? ownSlug, RetentionPolicy p, DateTime at)
    {
        var report = new PruneReport { At = at };
        if (!Directory.Exists(dir)) return report;
        foreach (var tmp in Directory.EnumerateFiles(dir, "*.tmp").ToList())
            if (at - File.GetLastWriteTimeUtc(tmp) > p.TempAge) Remove(tmp, PruneReport.TempFiles, report);

        var slugs = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var f in Directory.EnumerateFiles(dir))
        {
            var name = Path.GetFileName(f);
            if (name.EndsWith(RunLog.DigestSuffix, StringComparison.Ordinal)) slugs.Add(name[..^RunLog.DigestSuffix.Length]);
            else if (name.EndsWith(RunLog.LogSuffix, StringComparison.Ordinal)) slugs.Add(name[..^RunLog.LogSuffix.Length]);
            else if (name.EndsWith(RunLog.LockSuffix, StringComparison.Ordinal)) slugs.Add(name[..^RunLog.LockSuffix.Length]);
        }
        slugs.Remove(ownSlug ?? "");

        string LogOf(string slug) => Path.Combine(dir, slug + RunLog.LogSuffix);
        string DigestOf(string slug) => Path.Combine(dir, slug + RunLog.DigestSuffix);
        string LockOf(string slug) => Path.Combine(dir, slug + RunLog.LockSuffix);

        // what is to be done with a slug, on its files as they are now. The lock's own time is the caller's: a claim stamps it
        (bool Unused, bool FailingStale, bool PassingLong) Judge(string slug, DateTime lockTouched)
        {
            var log = new FileInfo(LogOf(slug));
            var digest = new FileInfo(DigestOf(slug));
            var touched = new[] { log, digest }.Where(f => f.Exists).Select(f => f.LastWriteTimeUtc).Append(lockTouched).Max();
            var isLong = log.Exists && log.Length > p.LogTailBytes;
            return (at - touched > p.SlugUnusedAfter,
                isLong && digest.Exists && at - log.LastWriteTimeUtc > p.FailedLogTailAfter,
                isLong && !digest.Exists);
        }

        foreach (var slug in slugs)
        {
            var log = new FileInfo(LogOf(slug));
            var digest = new FileInfo(DigestOf(slug));
            var lockFile = new FileInfo(LockOf(slug));
            var lockTouched = lockFile.Exists ? lockFile.LastWriteTimeUtc : DateTime.MinValue;
            if (Judge(slug, lockTouched) == default) continue;

            JudgedForTest.Value?.Invoke(slug);
            using var held = Store.TryClaimLock(lockFile.FullName);
            // a run of this slug is writing it now
            if (held is null) continue;
            // judged again: a run that was writing it above has ended since, and may have failed, which its log alone did not say
            var (unused, failingStale, passingLong) = Judge(slug, lockTouched);
            if (!unused && !failingStale && !passingLong) continue;
            if (unused)
            {
                Remove(log.FullName, PruneReport.RunLogs, report);
                Remove(digest.FullName, PruneReport.RunLogs, report);
                // the lock goes last, with its slug: a lock outside the store is never claimed by a sweep.
                // POSIX unlinks a held file; Windows refuses one opened exclusive, so it is let go first
                if (!OperatingSystem.IsWindows()) Remove(lockFile.FullName, PruneReport.RunLogs, report);
                held.Dispose();
                if (OperatingSystem.IsWindows()) Remove(lockFile.FullName, PruneReport.RunLogs, report);
                continue;
            }
            var freed = CutLogToTail(log.FullName, p.LogTailBytes,
                passingLong ? "the run passed" : $"the failure was not superseded within {Canon.Duration(p.FailedLogTailAfter)}");
            if (freed > 0) report.Add(PruneReport.RunLogs, 0, freed);
        }

        var logs = Directory.EnumerateFiles(dir, "*" + RunLog.LogSuffix).Select(f => new FileInfo(f)).ToList();
        var total = logs.Sum(f => f.Length);
        if (total <= p.ProjectLogCapBytes) return report;
        var candidates = logs
            .Where(f => !f.Name.EndsWith(RunLog.DigestSuffix, StringComparison.Ordinal))
            .Select(f => (File: f, Slug: f.Name[..^RunLog.LogSuffix.Length]))
            .Where(c => c.Slug != ownSlug)
            .Select(c => (c.File, c.Slug, Written: c.File.LastWriteTimeUtc, Failed: File.Exists(DigestOf(c.Slug))))
            .OrderBy(c => c.Failed ? 1 : 0)
            .ThenBy(c => c.Written)
            .ToList();
        foreach (var (file, slug, written, failed) in candidates)
        {
            if (total <= p.ProjectLogCapBytes) break;
            JudgedForTest.Value?.Invoke(slug);
            using var held = Store.TryClaimLock(LockOf(slug));
            if (held is null) continue;
            // a run has written it since it was put in this order: its place in it was another log's
            if (File.GetLastWriteTimeUtc(file.FullName) != written || File.Exists(DigestOf(slug)) != failed)
            {
                total -= file.Length;
                file.Refresh();
                if (file.Exists) total += file.Length;
                continue;
            }
            if (Remove(file.FullName, PruneReport.RunLogs, report))
            {
                total -= file.Length;
                report.Evicted++;
            }
        }
        return report;
    }

    // ── the stamp ───────────────────────────────────────────────────────────────────────────────

    static void WriteStamp(PruneReport report, TimeSpan took, DateTime? indexCompacted)
    {
        // the previous stamp's compaction time carries over a pass that did not compact
        indexCompacted ??= ReadStamp()?.IndexCompactedUtc;
        var json = JsonReport.Document(w =>
        {
            JsonReport.Time(w, "at", report.At);
            w.WriteNumber("tookMs", Math.Round(took.TotalMilliseconds));
            w.WriteBoolean("forced", report.Forced);
            w.WriteNumber("files", report.Files);
            w.WriteNumber("bytes", report.Bytes);
            w.WriteNumber("compacted", report.Compacted);
            w.WriteNumber("evicted", report.Evicted);
            JsonReport.Time(w, "indexCompactedUtc", indexCompacted);
            w.WriteStartArray("kinds");
            foreach (var (kind, (files, bytes)) in report.Freed)
            {
                w.WriteStartObject();
                w.WriteString("kind", kind);
                w.WriteNumber("files", files);
                w.WriteNumber("bytes", bytes);
                w.WriteEndObject();
            }
            w.WriteEndArray();
        });
        var bytes = Encoding.UTF8.GetBytes(json + "\n");
        if (Staged.Replace(StampPath, bytes.Length, s => s.Write(bytes), "recording the last prune"))
            File.SetLastWriteTimeUtc(StampPath, report.At);
    }

    /// <summary>The last pass as its stamp recorded it.</summary>
    public sealed record Stamp(DateTime At, double TookMs, bool Forced, int Files, long Bytes, int Compacted, int Evicted,
        DateTime? IndexCompactedUtc, IReadOnlyList<(string Kind, int Files, long Bytes)> Kinds);

    /// <summary>The last pass's stamp, or null when there is none or it cannot be read (a pass claimed but not yet recorded).</summary>
    public static Stamp? ReadStamp()
    {
        try
        {
            if (!File.Exists(StampPath)) return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(StampPath));
            var root = doc.RootElement;
            DateTime? Time(string name) =>
                root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.TryGetDateTime(out var t)
                    ? DateTime.SpecifyKind(t.ToUniversalTime(), DateTimeKind.Utc)
                    : null;
            long Number(string name) => root.TryGetProperty(name, out var v) && v.TryGetInt64(out var n) ? n : 0;
            var kinds = new List<(string, int, long)>();
            if (root.TryGetProperty("kinds", out var list) && list.ValueKind == JsonValueKind.Array)
                foreach (var k in list.EnumerateArray())
                    kinds.Add((k.GetProperty("kind").GetString() ?? "", k.GetProperty("files").GetInt32(), k.GetProperty("bytes").GetInt64()));
            return Time("at") is { } at
                ? new Stamp(at, Number("tookMs"), root.TryGetProperty("forced", out var f) && f.ValueKind == JsonValueKind.True,
                    (int)Number("files"), Number("bytes"), (int)Number("compacted"), (int)Number("evicted"), Time("indexCompactedUtc"), kinds)
                : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException
                                  or KeyNotFoundException or FormatException) { return null; }
    }

    /// <summary>A byte count at human scale: B, KB, MB, GB.</summary>
    public static string Bytes(long n) => n switch
    {
        < 1024 => $"{n} B",
        < 1024 * 1024 => string.Create(CultureInfo.InvariantCulture, $"{n / 1024.0:0.#} KB"),
        < 1024L * 1024 * 1024 => string.Create(CultureInfo.InvariantCulture, $"{n / (1024.0 * 1024):0.#} MB"),
        _ => string.Create(CultureInfo.InvariantCulture, $"{n / (1024.0 * 1024 * 1024):0.#} GB"),
    };
}
