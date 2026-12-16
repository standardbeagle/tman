namespace Tman;

/// <summary>
/// What the work behind a hold uses. A hold books a size for a process it did not start (a container's main process, a CI job's worker, a
/// step's shell): it has no child to measure, so its record said peak 0 and cpu 0 for as long as tman has had holds, and everything that learns
/// from records (the audit, a size, a replay) was blind to them. A hold made with an owner pid (`--pid`, `--wait`) is measured by sampling
/// that process's tree, the way a run's own tree is: peak memory, peak cores and CPU seconds, and nothing else.
/// <para>
/// It touches only <see cref="RunRecord.PeakMemMb"/>, <see cref="RunRecord.PeakCores"/> and <see cref="RunRecord.CpuSeconds"/>:
/// <see cref="RunRecord.CurrentCores"/> and <see cref="RunRecord.CurrentMemMb"/> stay empty, because admission charges the larger of a run's
/// booking and its current use, and a hold must keep being charged what it booked.
/// </para>
/// <para>
/// A detached hold has no tman process of its own, so the sweep every tman command makes reads it, at most <see cref="PerSweep"/> holds
/// and at most every <see cref="MinGap"/> per hold, and not more often than <see cref="SweepGap"/> overall (a /proc scan per hold is not free).
/// A foreground hold reads its own owner in its loop. Coverage is as dense as tman is called, which on a fleet machine is many times a minute.
/// </para>
/// </summary>
internal static class HoldUsage
{
    internal static readonly TimeSpan MinGap = TimeSpan.FromSeconds(10);
    internal static readonly TimeSpan SweepGap = TimeSpan.FromSeconds(5);
    internal const int PerSweep = 8;

    /// <summary>Replaced by a test: the sampler of an owner's tree.</summary>
    internal static Func<int, TreeSample?> Sampler = pid => TreeStats.TrySample(pid, out var s) ? s : null;

    static string Marker => Store.MarkerPath("hold-usage.swept");

    /// <summary>
    /// What a detached hold has used, kept BESIDE its record, never in it: the record of a hold is rewritten whole by whoever releases, transfers or
    /// ends it, and a sweep that read-modified-saved it (the first version did) can put back an owner a transfer had just replaced, which
    /// ended the hold and admitted the waiter behind it. A side file is the sweep's alone.
    /// </summary>
    static string SideFile(string id) => Store.MarkerPath($"hold-usage.{id}.use");

    static RunRecord? ReadSide(string id)
    {
        try
        {
            var d = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(SideFile(id))).RootElement;
            return new RunRecord
            {
                Id = id, Command = "hold", Args = [],
                PeakMemMb = d.GetProperty("peakMemMb").GetInt64(), PeakCores = d.GetProperty("peakCores").GetDouble(),
                CpuSeconds = d.GetProperty("cpuSeconds").GetDouble(),
                UsageJiffies = d.TryGetProperty("jiffies", out var j) && j.ValueKind == System.Text.Json.JsonValueKind.Number ? j.GetInt64() : null,
                UsageAtUtc = d.TryGetProperty("at", out var at) && at.TryGetDateTime(out var t) ? t : null,
            };
        }
        catch (Exception e) when (e is IOException or System.Text.Json.JsonException or KeyNotFoundException or InvalidOperationException or UnauthorizedAccessException) { return null; }
    }

    static void WriteSide(RunRecord u)
    {
        var path = SideFile(u.Id);
        var tmp = $"{path}.{Environment.ProcessId}.tmp";
        // written by hand: tman is published native AOT, where reflection-based serialization is off
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        File.WriteAllText(tmp, string.Create(inv,
            $"{{\"peakMemMb\":{u.PeakMemMb},\"peakCores\":{u.PeakCores},\"cpuSeconds\":{u.CpuSeconds},\"jiffies\":{(u.UsageJiffies is { } j ? j.ToString(inv) : "null")},\"at\":\"{(u.UsageAtUtc ?? DateTime.UtcNow).ToString("o", inv)}\"}}"));
        StoreRename.Replace(tmp, path);
    }

    /// <summary>What a report says a hold used: its own record's figures, else its side file's (a detached hold's).</summary>
    internal static (long PeakMemMb, double PeakCores, double CpuSeconds) Reported(RunRecord r)
    {
        if (!r.Hold || r.PeakMemMb > 0 || r.CpuSeconds > 0 || ReadSide(r.Id) is not { } u) return (r.PeakMemMb, r.PeakCores, r.CpuSeconds);
        return (u.PeakMemMb, u.PeakCores, u.CpuSeconds);
    }

    /// <summary>Samples the detached holds of <paramref name="live"/> that are due, oldest reading first; folds a finished hold's side file into its record.</summary>
    internal static void SampleDetached(IEnumerable<RunRecord> live)
    {
        var now = DateTime.UtcNow;
        try
        {
            var all = live.Where(r => r.Hold).ToList();
            foreach (var done in all.Where(r => r.IsFinished && File.Exists(SideFile(r.Id))))
            {
                if (ReadSide(done.Id) is { } u && done.PeakMemMb == 0 && done.CpuSeconds == 0)
                {
                    done.PeakMemMb = u.PeakMemMb; done.PeakCores = u.PeakCores; done.CpuSeconds = u.CpuSeconds;
                    Store.Save(done);
                }
                try { File.Delete(SideFile(done.Id)); } catch (IOException) { }
            }
            if (File.Exists(Marker) && now - File.GetLastWriteTimeUtc(Marker) < SweepGap) return;
            var due = all.Where(r => r is { Detached: true, IsFinished: false, OwnerPid: not null }).Select(r => (r, side: ReadSide(r.Id)))
                .Where(x => x.side is null || Due(x.side, now)).OrderBy(x => x.side?.UsageAtUtc ?? DateTime.MinValue).Take(PerSweep).ToList();
            if (due.Count == 0) return;
            File.WriteAllBytes(Marker, []);
            foreach (var (hold, side) in due)
            {
                var u = side ?? new RunRecord { Id = hold.Id, Command = "hold", Args = [] };
                u.OwnerPid = hold.OwnerPid;
                if (Sample(u, now)) WriteSide(u);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or KnownError) { /* a reading that cannot be stored is lost, never fatal */ }
    }

    /// <summary>A foreground hold reads its own owner, at the same pace.</summary>
    internal static void SampleOwn(RunRecord hold)
    {
        var now = DateTime.UtcNow;
        if (hold.OwnerPid is not null && Due(hold, now)) Sample(hold, now);
    }

    static bool Due(RunRecord r, DateTime now) => r.UsageAtUtc is not { } at || now - at >= MinGap;

    /// <summary>Folds one reading of the owner's tree into <paramref name="r"/>; false when the owner is gone or unreadable.</summary>
    internal static bool Sample(RunRecord r, DateTime now)
    {
        if (r.OwnerPid is not { } pid || Sampler(pid) is not { } s) return false;
        if (s.RssMb > r.PeakMemMb) r.PeakMemMb = s.RssMb;
        if (r.UsageJiffies is { } before && r.UsageAtUtc is { } at)
        {
            // an interval where the sum went down says nothing (a process of the tree ended: its CPU left the sum)
            if (Runner.CoresBetween(before, s.CpuJiffies, (now - at).TotalSeconds, 100) is { } cores)
            {
                if (cores > r.PeakCores) r.PeakCores = cores;
                r.CpuSeconds += (s.CpuJiffies - before) / 100.0;
            }
        }
        r.UsageJiffies = s.CpuJiffies;
        r.UsageAtUtc = now;
        return true;
    }
}
