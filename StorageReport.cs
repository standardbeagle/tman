using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Tman;

/// <summary>
/// `tman storage`: what the store keeps, per kind — files, bytes, cap and how long it is kept — this
/// project's run logs, and what the last retention pass did (docs/storage-and-retention.md). Reads sizes
/// from the directory listings and counts the index's lines by bytes; it parses no record.
/// </summary>
public static class StorageReport
{
    /// <summary>One kind of data: <paramref name="Key"/> is its name in the JSON form.</summary>
    public sealed record Row(string Key, string Label, int Files, long Bytes, long? CapBytes, string Policy);

    public sealed record Report(string Root, IReadOnlyList<Row> Rows, string? ProjectDir, RetentionPolicy Policy,
        (long Free, long Total)? Volume, Retention.Stamp? LastPrune);

    public static Report Measure(RetentionPolicy p, string? projectDir)
    {
        var root = Store.Root;
        var rows = new List<Row>();
        var counted = new HashSet<string>(StringComparer.Ordinal);

        Row Files(string key, string label, string dir, string pattern, long? cap, string policy, bool recurse = false)
        {
            var (files, bytes) = (0, 0L);
            foreach (var f in List(dir, pattern, recurse))
            {
                if (!counted.Add(f.FullName)) continue;
                files++;
                bytes += f.Length;
            }
            return new Row(key, label, files, bytes, cap, policy);
        }

        rows.Add(Files("live-records", "live records", Retention.RunsDir, "*.json", null, "while queued or running"));
        rows.Add(Files("archived-records", "archived records", Retention.ArchiveDir, "*.json", p.ArchiveCapBytes,
            $"failures {Short(p.Retain)}, successes {Short(p.RetainSuccess)}"));
        var index = new FileInfo(Retention.IndexPath);
        if (index.Exists) counted.Add(index.FullName);
        rows.Add(new Row("run-summaries", "run summaries", index.Exists ? CountLines(index.FullName) : 0,
            index.Exists ? index.Length : 0, p.IndexCapBytes, Short(p.RetainSummary)));
        rows.Add(Files("history-keys", "history keys", History.Dir, "*.jsonl", p.HistoryCapBytes,
            $"{Short(History.KeyTtl)} unused, {History.MaxKeys} keys"));
        rows.Add(Files("locks", "locks", Retention.RunsDir, "*.lock", null, $"unclaimed {Short(p.Retain)}"));
        rows.Add(Files("kill-requests", "kill requests", Retention.RunsDir, "*.kill", null, "until the run ends"));
        rows.Add(Files("temp-files", "temp files", root, "*.tmp", null, $"reaped after {Short(p.TempAge)}", recurse: true));
        rows.Add(Files("ceiling-overrides", "ceiling overrides", root, Path.GetFileName(RunCeiling.OverrideLogPath),
            p.OverridesCapBytes, "newest half kept past the cap"));
        rows.Add(Files("pressure-log", "pressure log", root, Watcher.LogName, Watcher.LogCapBytes, "newest half kept past the cap"));
        rows.Add(Files("stop-log", "stop log", root, StopOrder.LogName, StopOrder.LogCapBytes, "newest half kept past the cap"));
        rows.Add(Files("other", "other", root, "*", null, "stamps, host readings, config", recurse: true));

        if (projectDir is not null)
        {
            var logs = Path.Combine(projectDir, RunLog.DirName);
            rows.Add(Files("run-logs", "run logs (this project)", logs, "*", p.ProjectLogCapBytes,
                $"pass: {Retention.Bytes(p.LogTailBytes)} tail; failure: kept until passed, tail after {Short(p.FailedLogTailAfter)}; " +
                $"{Short(p.SlugUnusedAfter)} unused"));
        }
        return new Report(root, rows, projectDir, p, Staged.Volume(root), Retention.ReadStamp());
    }

    static IEnumerable<FileInfo> List(string dir, string pattern, bool recurse)
    {
        if (!Directory.Exists(dir)) return [];
        try
        {
            return new DirectoryInfo(dir).EnumerateFiles(pattern, new EnumerationOptions
            {
                RecurseSubdirectories = recurse,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
            }).ToList();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }

    /// <summary>Lines in a file, counted as newline bytes in one streamed pass; a torn last line counts.</summary>
    static int CountLines(string path)
    {
        try
        {
            using var read = Store.OpenForRead(path);
            var buffer = new byte[81920];
            var (lines, last) = (0, (byte)'\n');
            int n;
            while ((n = read.Read(buffer, 0, buffer.Length)) > 0)
            {
                lines += buffer.AsSpan(0, n).Count((byte)'\n');
                last = buffer[n - 1];
            }
            return last == '\n' ? lines : lines + 1;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return 0; }
    }

    /// <summary>A window as people write it in `.tman.kdl`: 7d, 24h, 15m.</summary>
    public static string Short(TimeSpan d) =>
        d.TotalDays >= 2 && d.Ticks % TimeSpan.TicksPerDay == 0 ? $"{(long)d.TotalDays}d"
        : d.TotalHours >= 1 && d.Ticks % TimeSpan.TicksPerHour == 0 ? $"{(long)d.TotalHours}h"
        : d.TotalMinutes >= 1 && d.Ticks % TimeSpan.TicksPerMinute == 0 ? $"{(long)d.TotalMinutes}m"
        : Canon.Duration(d);

    public static string Text(Report r, DateTime now)
    {
        var sb = new StringBuilder();
        var labelWidth = Math.Max(16, r.Rows.Max(x => x.Label.Length));
        sb.AppendLine($"{"kind".PadRight(labelWidth)}  {"count",7}  {"size",9}  {"cap",8}  policy");
        foreach (var row in r.Rows)
            sb.AppendLine($"{row.Label.PadRight(labelWidth)}  {row.Files.ToString("N0", CultureInfo.InvariantCulture),7}  " +
                          $"{Retention.Bytes(row.Bytes),9}  {(row.CapBytes is { } c ? Retention.Bytes(c) : "-"),8}  {row.Policy}");
        var storeBytes = r.Rows.Where(x => x.Key != "run-logs").Sum(x => x.Bytes);
        sb.AppendLine($"{"total (store)".PadRight(labelWidth)}  {"",7}  {Retention.Bytes(storeBytes),9}  in {r.Root}");
        if (r.Volume is { } v)
            sb.AppendLine($"free: {Retention.Bytes(v.Free)} of {Retention.Bytes(v.Total)} on the store's volume; " +
                          $"optional writes are skipped below {Retention.Bytes(Staged.Floor(v.Total))}");
        sb.AppendLine(LastPrune(r.LastPrune, now));
        return sb.ToString().TrimEnd('\n', '\r');
    }

    static string LastPrune(Retention.Stamp? s, DateTime now)
    {
        if (s is null) return "last prune: none recorded yet";
        var line = new StringBuilder(
            $"last prune: {s.At.ToLocalTime():yyyy-MM-dd HH:mm:ss} ({Canon.Duration(now - s.At)} ago): " +
            $"{s.Files.ToString("N0", CultureInfo.InvariantCulture)} file(s), {Retention.Bytes(s.Bytes)} freed");
        if (s.Compacted > 0) line.Append($", {s.Compacted.ToString("N0", CultureInfo.InvariantCulture)} success record(s) compacted to their summary");
        if (s.Evicted > 0) line.Append($", {s.Evicted.ToString("N0", CultureInfo.InvariantCulture)} evicted over a cap");
        if (s.Kinds.Count > 0)
            line.Append(" (" + string.Join(", ", s.Kinds.Select(k => $"{k.Kind}: {k.Files} file(s), {Retention.Bytes(k.Bytes)}")) + ")");
        return line.ToString();
    }

    /// <summary>`tman clean`'s retention line: what the passes of this process freed.</summary>
    public static string Describe(PruneReport r)
    {
        if (!r.Ran) return "retention: no pass ran (another tman is running one, or the store cannot be stamped)";
        var sb = new StringBuilder($"retention freed {Retention.Bytes(r.Bytes)} in {r.Files.ToString("N0", CultureInfo.InvariantCulture)} file(s)");
        if (r.Compacted > 0) sb.Append($", compacted {r.Compacted.ToString("N0", CultureInfo.InvariantCulture)} success record(s) to their summary");
        if (r.Evicted > 0) sb.Append($", evicted {r.Evicted.ToString("N0", CultureInfo.InvariantCulture)} over a cap");
        if (r.Freed.Count > 0)
            sb.Append(" (" + string.Join(", ", r.Freed.Select(k => $"{k.Key}: {Retention.Bytes(k.Value.Bytes)}")) + ")");
        return sb.ToString();
    }

    public static string Json(Report r) => JsonReport.Document(w =>
    {
        w.WriteString("root", r.Root);
        if (r.ProjectDir is { } project) w.WriteString("project", project);
        else w.WriteNull("project");
        w.WriteStartArray("kinds");
        foreach (var row in r.Rows)
        {
            w.WriteStartObject();
            w.WriteString("kind", row.Key);
            w.WriteString("label", row.Label);
            w.WriteNumber("files", row.Files);
            w.WriteNumber("bytes", row.Bytes);
            if (row.CapBytes is { } cap) w.WriteNumber("capBytes", cap);
            else w.WriteNull("capBytes");
            w.WriteString("policy", row.Policy);
            w.WriteEndObject();
        }
        w.WriteEndArray();
        w.WriteNumber("storeBytes", r.Rows.Where(x => x.Key != "run-logs").Sum(x => x.Bytes));

        var p = r.Policy;
        w.WriteStartObject("policy");
        w.WriteNumber("retainSeconds", p.Retain.TotalSeconds);
        w.WriteNumber("retainSuccessSeconds", p.RetainSuccess.TotalSeconds);
        w.WriteNumber("retainSummarySeconds", p.RetainSummary.TotalSeconds);
        w.WriteNumber("archiveCapBytes", p.ArchiveCapBytes);
        w.WriteNumber("indexCapBytes", p.IndexCapBytes);
        w.WriteNumber("historyCapBytes", p.HistoryCapBytes);
        w.WriteNumber("overridesCapBytes", p.OverridesCapBytes);
        w.WriteNumber("tempAgeSeconds", p.TempAge.TotalSeconds);
        w.WriteNumber("logTailBytes", p.LogTailBytes);
        w.WriteNumber("projectLogCapBytes", p.ProjectLogCapBytes);
        w.WriteNumber("failedLogTailAfterSeconds", p.FailedLogTailAfter.TotalSeconds);
        w.WriteNumber("slugUnusedAfterSeconds", p.SlugUnusedAfter.TotalSeconds);
        w.WriteNumber("passEverySeconds", Retention.PassEvery.TotalSeconds);
        w.WriteEndObject();

        if (r.Volume is { } v)
        {
            w.WriteStartObject("volume");
            w.WriteNumber("freeBytes", v.Free);
            w.WriteNumber("totalBytes", v.Total);
            w.WriteNumber("floorBytes", Staged.Floor(v.Total));
            w.WriteEndObject();
        }
        else w.WriteNull("volume");

        if (r.LastPrune is { } s)
        {
            w.WriteStartObject("lastPrune");
            JsonReport.Time(w, "at", s.At);
            w.WriteNumber("tookMs", s.TookMs);
            w.WriteBoolean("forced", s.Forced);
            w.WriteNumber("files", s.Files);
            w.WriteNumber("bytes", s.Bytes);
            w.WriteNumber("compacted", s.Compacted);
            w.WriteNumber("evicted", s.Evicted);
            JsonReport.Time(w, "indexCompactedUtc", s.IndexCompactedUtc);
            w.WriteStartArray("kinds");
            foreach (var (kind, files, bytes) in s.Kinds)
            {
                w.WriteStartObject();
                w.WriteString("kind", kind);
                w.WriteNumber("files", files);
                w.WriteNumber("bytes", bytes);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }
        else w.WriteNull("lastPrune");
    });
}

public static partial class Program
{
    static int CmdStorage(string[] argv)
    {
        TakesOnly("storage", argv, ["--json"]);
        var retain = Retention();
        Reaper.Sweep(retain, quiet: true);
        string? project = null;
        try { project = Config.Load()?.Dir; }
        catch (Exception e) when (e is FormatException or KnownError or IOException or UnauthorizedAccessException) { }
        var report = StorageReport.Measure(RetentionPolicy.FromConfig(retain), project);
        Console.WriteLine(argv.Contains("--json") ? StorageReport.Json(report) : StorageReport.Text(report, DateTime.UtcNow));
        return 0;
    }
}
