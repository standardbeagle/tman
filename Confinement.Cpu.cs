using System.Globalization;

namespace Tman;

/// <summary>How a run's max-cpu is held: what the kernel does about it, or that tman culls on samples.</summary>
public enum CpuHold
{
    /// <summary>No max-cpu.</summary>
    None,
    /// <summary>tman samples the tree and culls it above max-cpu: `max-cpu-action kill`, and only that.</summary>
    Sampled,
    /// <summary>
    /// max-cpu as a limit (the default) where no quota can be set here: said once, and the run goes on without it. Never culled — a
    /// limit is a promise to throttle, and culling work tman could not throttle broke builds (beagle-ab2, 2026-12-22: a nested run in
    /// fleet-run's memory scope, max-cpu 98%, culled at exit 126). Only `max-cpu-action kill` culls.
    /// </summary>
    Unheld,
    /// <summary>max-cpu is the whole machine or more: nothing to hold, nothing to cull.</summary>
    Machine,
    /// <summary>CPUQuota on the run's own systemd user scope.</summary>
    Scope,
    /// <summary>cpu.max on the run's own leaf in the machine config's delegated cgroup.</summary>
    Cgroup,
    /// <summary>A cgroup the run is already inside holds it to max-cpu or less.</summary>
    Enclosing,
    /// <summary>A Windows Job Object CPU rate hard cap.</summary>
    Job,
}

/// <summary>A cgroup's cpu.stat throttle counters.</summary>
public readonly record struct CpuStat(long NrThrottled, long ThrottledUsec);

/// <summary>What the cgroups a process is in hold it to, the tightest of each along the path up to the root.</summary>
public readonly record struct EnclosingLimits(double? Cpus, string? CpuDir, long? MemBytes);

/// <summary>One look at how hard the kernel is holding the tree: totals since the run started.</summary>
public readonly record struct Throttle(long? Periods, double? Seconds, bool Now, bool OwnCgroup);

public sealed partial class Confinement
{
    /// <summary>The cgroup v2 default CPU period; quotas tman writes itself are per this period.</summary>
    internal const long CpuPeriodMicros = 100_000;

    /// <summary>
    /// Whether the kernel (or the machine's size) holds max-cpu. False for <c>max-cpu-action kill</c>, which tman culls on, and where
    /// no quota could be set (<see cref="CpuHold.Unheld"/>), which goes on without one.
    /// </summary>
    public bool HoldsCpu => _cpuHold is CpuHold.Machine or CpuHold.Scope or CpuHold.Cgroup or CpuHold.Enclosing or CpuHold.Job;

    public CpuHold CpuHolding => _cpuHold;

    /// <summary>A quota of <paramref name="cores"/> per <see cref="CpuPeriodMicros"/>, never below the kernel's 1 ms floor.</summary>
    internal static long QuotaMicros(double cores) =>
        Math.Max(1000, (long)Math.Ceiling(Math.Round(cores * CpuPeriodMicros, 1)));

    /// <summary>
    /// systemd's CPUQuota= is a percentage of ONE CPU, whole; rounded up so a share is never cut below what was asked. The rounding up
    /// is of a share, not of the noise in it: `--max-cpu` is a percentage of the MACHINE, written with a handful of decimals, so a fifth of a
    /// core on a 12-CPU machine is 1.666667% and reads back as 0.20000004 cores. Rounded at the sixth decimal of a percent that was 21%, not
    /// 20% (beagle-ab, ConfinementRunTests); at the fourth it is 20, and a share asked for past that is still rounded up.
    /// </summary>
    internal static long ScopeQuotaPercent(double cores) => Math.Max(1, (long)Math.Ceiling(Math.Round(cores * 100, 4)));

    /// <summary>A cpu.max line, "quota period" or "max period", as cores; null for no quota or a line tman cannot read.</summary>
    internal static double? ParseCpuMax(string text)
    {
        var f = text.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (f.Length != 2 || f[0] == "max") return null;
        return long.TryParse(f[0], NumberStyles.None, CultureInfo.InvariantCulture, out var quota)
               && long.TryParse(f[1], NumberStyles.None, CultureInfo.InvariantCulture, out var period) && period > 0
            ? (double)quota / period
            : null;
    }

    /// <summary>A memory.max line as bytes; null for "max" or a line tman cannot read.</summary>
    internal static long? ParseMemoryMax(string text) =>
        long.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var bytes) ? bytes : null;

    /// <summary>A cpu.stat body's throttle counters; null when it carries none (no cpu controller there).</summary>
    internal static CpuStat? ParseCpuStat(string text)
    {
        long? nr = null, usec = null;
        foreach (var line in text.Split('\n'))
        {
            var f = line.Split(' ');
            if (f.Length != 2 || !long.TryParse(f[1], NumberStyles.None, CultureInfo.InvariantCulture, out var v)) continue;
            if (f[0] == "nr_throttled") nr = v;
            else if (f[0] == "throttled_usec") usec = v;
        }
        return nr is { } n && usec is { } u ? new CpuStat(n, u) : null;
    }

    /// <summary>
    /// CPU seconds the kernel has counted in the scope run <paramref name="id"/> made for its tree, since the scope was made and with the CPU of
    /// processes that ended; null when <paramref name="pid"/> is not in that scope (none was made, or not Linux).
    /// </summary>
    internal static double? ScopeCpuSeconds(int pid, string id)
    {
        if (!OperatingSystem.IsLinux() || ScopeDirOf(pid, $"tman-{id}.scope") is not { } dir) return null;
        try { return ParseUsageSeconds(File.ReadAllText(Path.Combine(dir, "cpu.stat"))); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>A cpu.stat body's <c>usage_usec</c> in seconds; null when it carries none.</summary>
    internal static double? ParseUsageSeconds(string text)
    {
        foreach (var line in text.Split('\n'))
            if (line.Split(' ') is ["usage_usec", var v] && long.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out var usec))
                return usec / 1e6;
        return null;
    }

    static CpuStat? ReadCpuStat(string dir)
    {
        try { return ParseCpuStat(File.ReadAllText(Path.Combine(dir, "cpu.stat"))); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// The tightest CPU quota and memory ceiling on <paramref name="ownCgroup"/> and every cgroup
    /// above it, up to (not including) <paramref name="root"/>, whose files are the machine's. A
    /// quota on a cgroup whose parent has a tighter one is not the binding one; the tightest is.
    /// </summary>
    internal static EnclosingLimits ReadEnclosing(string root, string ownCgroup)
    {
        double? cpus = null;
        string? cpuDir = null;
        long? mem = null;
        // '/' on a cgroup path; the platform's separator too, so a test's fake tree walks the same on Windows
        char[] seps = Path.DirectorySeparatorChar == '/' ? ['/'] : ['/', Path.DirectorySeparatorChar];
        root = root.TrimEnd(seps);
        for (var dir = ownCgroup.TrimEnd(seps);
             dir.Length > root.Length && dir.StartsWith(root, StringComparison.Ordinal) && Array.IndexOf(seps, dir[root.Length]) >= 0;
             dir = dir[..dir.LastIndexOfAny(seps)])
        {
            if (Read(Path.Combine(dir, "cpu.max")) is { } cpuMax && ParseCpuMax(cpuMax) is { } c && (cpus is null || c < cpus))
                (cpus, cpuDir) = (c, dir);
            if (Read(Path.Combine(dir, "memory.max")) is { } memMax && ParseMemoryMax(memMax) is { } m)
                mem = Min(mem, m);
        }
        return new EnclosingLimits(cpus, cpuDir, mem);

        static string? Read(string file)
        {
            try { return File.Exists(file) ? File.ReadAllText(file) : null; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
        }
    }

    /// <summary>What tman's own cgroup and those above it hold it to; nothing on a machine without cgroup v2.</summary>
    internal static EnclosingLimits ReadEnclosing()
    {
        try { return ReadEnclosing("/sys/fs/cgroup", OwnCgroupDir()); }
        // no cgroup v2 line in /proc/self/cgroup (a v1 host): no quota tman can read is no quota it can escape
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return default;
        }
    }

    /// <summary>
    /// How hard the kernel has held the tree since the run started, read once per tick: the limiting
    /// cgroup's cpu.stat against its value at start. A scope's cgroup is found from the child once
    /// systemd-run has put it there. Null when max-cpu is not held by a cgroup, or before the first read.
    /// </summary>
    public Throttle? SampleThrottle(int pid)
    {
        if (_cpuHold is not (CpuHold.Scope or CpuHold.Cgroup or CpuHold.Enclosing)) return null;
        if (_cpuStatDir is null && _cpuHold == CpuHold.Scope) _cpuStatDir = ScopeDirOf(pid, _scope!);
        if (_cpuStatDir is null || ReadCpuStat(_cpuStatDir) is not { } now) return null;
        _cpuStatBase ??= now;
        var advanced = _cpuStatLast is { } last && now.NrThrottled > last.NrThrottled;
        _cpuStatLast = now;
        var b = _cpuStatBase.Value;
        return new Throttle(now.NrThrottled - b.NrThrottled, (now.ThrottledUsec - b.ThrottledUsec) / 1e6, advanced,
            OwnCgroup: _cpuHold != CpuHold.Enclosing);
    }

    /// <summary>The cgroup directory of <paramref name="pid"/> once it is in <paramref name="unit"/>; null until then.</summary>
    static string? ScopeDirOf(int pid, string unit)
    {
        try
        {
            foreach (var line in File.ReadLines($"/proc/{pid}/cgroup"))
                if (line.StartsWith("0::", StringComparison.Ordinal) && line.TrimEnd('/').EndsWith("/" + unit, StringComparison.Ordinal))
                    return "/sys/fs/cgroup" + line[3..].TrimEnd('/');
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return null;
    }
}
