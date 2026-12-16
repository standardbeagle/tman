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

    /// <summary>Samples the detached holds of <paramref name="live"/> that are due, oldest reading first.</summary>
    internal static void SampleDetached(IEnumerable<RunRecord> live)
    {
        var now = DateTime.UtcNow;
        try
        {
            if (File.Exists(Marker) && now - File.GetLastWriteTimeUtc(Marker) < SweepGap) return;
            var due = live.Where(r => r is { Hold: true, Detached: true, IsFinished: false, OwnerPid: not null } && Due(r, now))
                .OrderBy(r => r.UsageAtUtc ?? DateTime.MinValue).Take(PerSweep).ToList();
            if (due.Count == 0) return;
            File.WriteAllBytes(Marker, []);
            foreach (var r in due)
            {
                // re-read: a release or a sweep elsewhere may have ended it since the list was made
                if (Store.Load(r.Id) is not { IsFinished: false } fresh) continue;
                if (Sample(fresh, now)) Store.Save(fresh);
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
