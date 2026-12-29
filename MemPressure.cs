using System.Globalization;

namespace Tman;

/// <summary>
/// Whether the kernel is holding a run at its memory.high: the reclaim that keeps a cgroup under it stalls
/// every task in it, so such a run reads as running while it barely moves. On build3 (2026-12-06) a run held
/// at a 12G MemoryHigh with no swap left used 395 CPU-seconds in 8,187 s of wall time, listed as running,
/// while 17 runs queued behind it.
/// <para>
/// Read from the cgroup the run's root process is in, and only when that cgroup is not tman's own: a
/// wrapper's scope (fleet-run's `systemd-run --scope -p MemoryHigh=…`, or tman's own --max-mem scope) holds
/// the run alone, while tman's cgroup is shared with everything else tman's caller runs. The run is held
/// when memory.events' <c>high</c> count rose since the last tick or memory.pressure's <c>full avg10</c> is
/// at least <see cref="FullAvg10Threshold"/> (TMAN_MEM_PRESSURE_FULL, percent of the last 10 s that every
/// task waited on memory). Linux with cgroup v2 only; null anywhere else.
/// </para>
/// </summary>
sealed class MemPressure
{
    public static double FullAvg10Threshold =>
        double.TryParse(Environment.GetEnvironmentVariable("TMAN_MEM_PRESSURE_FULL"), NumberStyles.Float,
            CultureInfo.InvariantCulture, out var v) && v > 0 ? v : 10;

    /// <summary>One reading: memory.high events since the run started, the full avg10, and whether it is held now.</summary>
    public readonly record struct Reading(long HighEvents, double FullAvg10, bool Held);

    string? _dir;
    long? _base, _last;

    /// <summary>Reads the run's cgroup; null where there is none of its own to read.</summary>
    public Reading? Sample(int pid)
    {
        if (!OperatingSystem.IsLinux() || pid <= 0) return null;
        try
        {
            _dir ??= OwnCgroupOf(pid);
            if (_dir is null) return null;
            var high = ParseHighEvents(File.ReadAllText(Path.Combine(_dir, "memory.events")));
            var full = ParseFullAvg10(File.ReadAllText(Path.Combine(_dir, "memory.pressure")));
            if (high is null) return null;
            _base ??= high;
            var rose = _last is { } last && high > last;
            _last = high;
            return new Reading(high.Value - _base.Value, full ?? 0, rose || (full ?? 0) >= FullAvg10Threshold);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>The cgroup directory of <paramref name="pid"/> when it differs from tman's own; else null.</summary>
    internal static string? OwnCgroupOf(int pid)
    {
        var mine = V2Path(File.ReadAllLines("/proc/self/cgroup"));
        var its = CgroupOf(pid);
        if (its is null || mine is null || its == mine) return null;
        var dir = "/sys/fs/cgroup" + its.TrimEnd('/');
        return File.Exists(Path.Combine(dir, "memory.events")) ? dir : null;
    }

    /// <summary>The cgroup v2 path of <paramref name="pid"/> below the mount; null where it has none.</summary>
    internal static string? CgroupOf(int pid) => V2Path(File.ReadAllLines($"/proc/{pid}/cgroup"));

    static string? V2Path(string[] lines) => lines.FirstOrDefault(l => l.StartsWith("0::", StringComparison.Ordinal))?[3..];

    /// <summary>memory.events' <c>high</c> count; null when the body has none.</summary>
    internal static long? ParseHighEvents(string body)
    {
        foreach (var line in body.Split('\n'))
        {
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 2 && parts[0] == "high" && long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var n))
                return n;
        }
        return null;
    }

    /// <summary>memory.pressure's <c>full avg10</c>; null when the body has no full line.</summary>
    internal static double? ParseFullAvg10(string body)
    {
        foreach (var line in body.Split('\n'))
        {
            if (!line.StartsWith("full ", StringComparison.Ordinal)) continue;
            foreach (var field in line.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                if (field.StartsWith("avg10=", StringComparison.Ordinal)
                    && double.TryParse(field[6..], NumberStyles.Float, CultureInfo.InvariantCulture, out var v))
                    return v;
        }
        return null;
    }
}
