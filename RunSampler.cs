using System.Globalization;
using System.Runtime.InteropServices;

namespace Tman;

/// <summary>
/// What a run needed and the conditions it ran under, sampled once a second by its own tman. A run's resident peak
/// answers neither: it counts file cache, which fills whatever it is given, and a crowded machine makes any run look
/// slower and sometimes larger than it is. Nothing decides by these figures yet. They are kept in the run's record,
/// its summary and its history sample, for sizing and for replaying past queues.
/// <para>
/// MEMORY NEED is what the kernel could not simply drop: anonymous and shared memory, what of it was swapped out, and
/// kernel memory that cannot be reclaimed. On Windows it is the tree's commit. macOS offers neither, and is not measured.
/// </para>
/// <para>
/// WHERE IT IS READ. From the run's own cgroup when it has one (<c>cgroup</c>): the figures are then the run's alone.
/// Otherwise memory is added up over its process tree, and the stall is the whole machine's (<c>host</c>). A quiet
/// machine proves the run was not held up; a busy one proves only that it may have been, so it is not called clean.
/// </para>
/// </summary>
internal sealed class RunSampler
{
    /// <summary>One look at a run.</summary>
    /// <param name="NeedMb">Memory that cannot be dropped, now.</param>
    /// <param name="ActiveCacheMb">File cache in use, now; null where it cannot be told apart.</param>
    /// <param name="KernelPeakMb">The kernel's own peak, cache included; null without a cgroup.</param>
    /// <param name="MemStallSeconds">Cumulative time some task waited on memory; null where it is not measured.</param>
    /// <param name="LimitMb">The tightest memory limit on the run's own cgroup; null for none.</param>
    /// <param name="ThrottledShare">Of the quota periods the run's own cgroup was active in, the share it was held back in; null without a cgroup.</param>
    /// <param name="From"><c>cgroup</c> or <c>host</c>; null when no stall is measured here.</param>
    internal readonly record struct Look(long? NeedMb, long? ActiveCacheMb = null, long? KernelPeakMb = null,
        double? MemStallSeconds = null, double? CpuStallSeconds = null, long? LimitMb = null, string? From = null, double? ThrottledShare = null);

    /// <summary>A run that waited on memory for this share of its life or more was short of it.</summary>
    public const double MemStallShare = 0.01;
    /// <summary>A run that needed more than this share of its limit was shaped by the limit.</summary>
    public const double LimitShare = 0.95;
    /// <summary>A run that waited for a CPU for this share of its life or more ran slower than it could.</summary>
    public const double CpuStallShare = 0.10;
    /// <summary>A run its quota held back in more than this share of its periods shows the quota, not the work.</summary>
    public const double HeldBackShare = 0.05;

    /// <summary>The time constant of the smoothed growth: long enough that one allocation is not a trend.</summary>
    const double SmoothSeconds = 15;
    /// <summary>Below this, growth over a single tick is the sampler's noise.</summary>
    const double MinElapsedSeconds = 0.1;
    /// <summary>How often a run asks whether the machine is struggling: as often as that is judged.</summary>
    const double AskEverySeconds = 5;

    readonly Func<int, Look?> _look;
    // a histogram of active cache in 16 MB steps: the median of a run of any length in bounded memory
    readonly SortedDictionary<long, int> _cache = [];
    const long CacheStepMb = 16;
    int _cacheCount;
    Look? _first, _last;
    readonly Func<bool> _struggling;
    double _lastAt, _growth;

    public RunSampler(Func<int, Look?>? look = null, Func<bool>? struggling = null) =>
        (_look, _struggling) = (look ?? new Reader().Take, struggling ?? (() => PressureState.Current(Clock.UtcNow) is { } s && (s.Memory || s.Cpu)));

    double _begun = double.NaN, _asked;
    // E5a: the most a run had needed by this many seconds in is what its charge is k times (Measured.ShownCharge)
    readonly double _chargeAfter = Measured.YoungCharge().After.TotalSeconds;

    /// <summary>The sampler for a new run, or null where the machine config turns samples off.</summary>
    public static RunSampler? ForRun()
    {
        try { return Config.MachineSamples() ? new RunSampler() : null; }
        // a machine config that does not parse is reported by whatever needs it, never by a run already started
        catch (Exception e) when (e is FormatException or IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Takes one sample, <paramref name="atSeconds"/> into the run on its monotonic clock.</summary>
    public void Tick(RunRecord r, double atSeconds)
    {
        // whoever caused it: a reader of this sample can tell a run on a struggling machine from one on a calm one
        if (double.IsNaN(_begun)) _begun = _asked = atSeconds;
        else if (atSeconds - _asked >= AskEverySeconds)
        {
            if (_struggling()) r.PressureSeconds = Math.Round((r.PressureSeconds ?? 0) + atSeconds - _asked, 1);
            _asked = atSeconds;
        }
        CpuTick(atSeconds - _begun, r.CpuSeconds);
        if (_look(r.Pid) is not { } now) return;
        // a child that has not yet reached its own cgroup is read from the host; the figures of one place are
        // never subtracted from the other's
        if (_last is { } was && was.From != now.From)
        {
            _first = _last = null;
            _growth = 0;
        }
        if (now.NeedMb is { } need)
        {
            r.MemNeedMb = Math.Max(r.MemNeedMb ?? 0, need);
            r.MemNeedNowMb = need;
            if (_last?.NeedMb is { } before && atSeconds - _lastAt is var dt && dt >= MinElapsedSeconds)
            {
                var weight = 1 - Math.Exp(-dt / SmoothSeconds);
                _growth += weight * ((need - before) / dt - _growth);
                r.MemGrowthNowMbPerMin = Math.Round(_growth * 60, 1);
                r.MemGrowthMbPerMin = Math.Round(Math.Max(r.MemGrowthMbPerMin ?? 0, _growth * 60), 1);
            }
        }
        if (now.NeedMb is { } curveNeed) Curve(atSeconds - _begun, curveNeed);
        if (r.MemNeedAtChargeMb is null && atSeconds - _begun >= _chargeAfter && r.MemNeedMb is { } shown) r.MemNeedAtChargeMb = shown;
        if (now.ActiveCacheMb is { } cache)
        {
            var step = cache / CacheStepMb;
            _cache[step] = _cache.GetValueOrDefault(step) + 1;
            _cacheCount++;
        }
        if (now.KernelPeakMb is { } peak) r.MemPeakMb = Math.Max(r.MemPeakMb ?? 0, peak);
        if (now.LimitMb is { } limit) r.MemLimitMb = Math.Min(r.MemLimitMb ?? long.MaxValue, limit);
        r.ConditionsFrom = now.From;
        if (now.ThrottledShare is { } held) r.CpuThrottledPct = Math.Round(100 * held, 1);
        // a run's own cgroup is new, so all it counts is the run's; the host's counters began long before it
        _first ??= now.From == "cgroup" ? now with { MemStallSeconds = now.MemStallSeconds is null ? null : 0, CpuStallSeconds = now.CpuStallSeconds is null ? null : 0 } : now;
        r.MemStallSeconds = Since(_first?.MemStallSeconds, now.MemStallSeconds);
        r.CpuStallSeconds = Since(_first?.CpuStallSeconds, now.CpuStallSeconds);
        (_last, _lastAt) = (now, atSeconds);

        static double? Since(double? from, double? to) => from is { } a && to is { } b ? Math.Round(Math.Max(0, b - a), 2) : null;
    }

    /// <summary>Settles what needs the whole run: the median cache, and whether it ran in the clear.</summary>
    public void Finish(RunRecord r)
    {
        if (_cacheCount > 0)
        {
            var seen = 0;
            foreach (var (step, n) in _cache)
                if ((seen += n) * 2 >= _cacheCount) { r.ActiveCacheMb = step * CacheStepMb; break; }
        }
        (r.MemClean, r.CpuClean) = Clean(r);
        if (_bins.Count > 0) r.MemNeedCurve = Tenths(_bins, _binSeconds, r.WallSeconds ?? _bins.Count * _binSeconds);
        if (_cpuBins.Count > 0) r.CpuCurve = CpuTenths(_cpuBins, _cpuBinSeconds, r.WallSeconds ?? _cpuBins.Count * _cpuBinSeconds);
        (r.MemNeedNowMb, r.MemGrowthNowMbPerMin) = (null, null);
    }

    /// <summary>The memory curve has this many points, one per tenth of a run's life.</summary>
    public const int CurveTenths = 10;
    /// <summary>The curve is kept in at most this many bins while a run goes on; past it, pairs merge and a bin covers twice the time.</summary>
    const int MaxBins = 128;
    readonly List<long> _bins = [];
    long _lastNeed;
    double _binSeconds = 1;

    /// <summary>The most needed in each bin of time: bounded memory for a run of any length, a bin widening as the run grows.</summary>
    void Curve(double at, long need)
    {
        if (at < 0) return;
        var bin = (int)(at / _binSeconds);
        while (bin >= MaxBins)
        {
            var merged = new List<long>((_bins.Count + 1) / 2);
            for (var i = 0; i < _bins.Count; i += 2) merged.Add(i + 1 < _bins.Count ? Math.Max(_bins[i], _bins[i + 1]) : _bins[i]);
            _bins.Clear();
            _bins.AddRange(merged);
            _binSeconds *= 2;
            bin = (int)(at / _binSeconds);
        }
        // a bin with no sample (a gap in reading) takes the last need read: memory does not vanish for a tick nobody read. The bin of this
        // sample does not: it started from the one before it too, so no curve ever fell, and a run past its peak was charged it to its end
        while (_bins.Count < bin) _bins.Add(_lastNeed);
        if (_bins.Count == bin) _bins.Add(need);
        else _bins[bin] = Math.Max(_bins[bin], need);
        _lastNeed = need;
    }

    // the CPU-seconds the tree used in each bin of time; bins merge by adding, as the memory curve's merge by the most
    readonly List<double> _cpuBins = [];
    double _cpuBinSeconds = 1, _cpuLast = double.NaN;

    /// <summary>Files the CPU-seconds used since the last tick in the bin of <paramref name="at"/> (<see cref="RunRecord.CpuCurve"/>).</summary>
    void CpuTick(double at, double cpuSeconds)
    {
        if (at < 0) return;
        var used = double.IsNaN(_cpuLast) ? 0 : Math.Max(0, cpuSeconds - _cpuLast);
        _cpuLast = cpuSeconds;
        var bin = (int)(at / _cpuBinSeconds);
        while (bin >= MaxBins)
        {
            var merged = new List<double>((_cpuBins.Count + 1) / 2);
            for (var i = 0; i < _cpuBins.Count; i += 2) merged.Add(_cpuBins[i] + (i + 1 < _cpuBins.Count ? _cpuBins[i + 1] : 0));
            _cpuBins.Clear();
            _cpuBins.AddRange(merged);
            _cpuBinSeconds *= 2;
            bin = (int)(at / _cpuBinSeconds);
        }
        // what a tick reports was used over the second before it: filed in that second's bin, not the next; a
        // tick on a boundary opens no bin of its own, or the run's last tick would stretch the curve by an empty one
        var into = at > 0 && bin > 0 && at % _cpuBinSeconds == 0 ? bin - 1 : bin;
        while (_cpuBins.Count <= into) _cpuBins.Add(0);
        _cpuBins[into] += used;
    }

    /// <summary>The CPU bins as <see cref="CurveTenths"/> points over <paramref name="wall"/> seconds: the mean cores in each tenth.</summary>
    internal static double[] CpuTenths(IReadOnlyList<double> bins, double binSeconds, double wall)
    {
        var span = Math.Max(wall, bins.Count * binSeconds) / CurveTenths;
        var cpu = new double[CurveTenths];
        for (var i = 0; i < bins.Count; i++)
            cpu[(int)Math.Min(CurveTenths - 1, (i + 0.5) * binSeconds / span)] += bins[i];
        return cpu.Select(c => span > 0 ? Math.Round(c / span, 2) : 0).ToArray();
    }

    /// <summary>The bins as <see cref="CurveTenths"/> points over <paramref name="wall"/> seconds: the most in each tenth.</summary>
    internal static long[] Tenths(IReadOnlyList<long> bins, double binSeconds, double wall)
    {
        var (tenths, reached) = (new long[CurveTenths], new bool[CurveTenths]);
        var span = Math.Max(wall, bins.Count * binSeconds) / CurveTenths;
        for (var i = 0; i < bins.Count; i++)
        {
            var from = (int)Math.Min(CurveTenths - 1, i * binSeconds / span);
            var to = (int)Math.Min(CurveTenths - 1, ((i + 1) * binSeconds - 1e-9) / span);
            for (var d = from; d <= to; d++) (tenths[d], reached[d]) = (Math.Max(tenths[d], bins[i]), true);
        }
        // a tenth no bin reached (the run ended between samples) holds what the last one did
        for (var d = 1; d < CurveTenths; d++) if (!reached[d]) tenths[d] = tenths[d - 1];
        return tenths;
    }

    /// <summary>
    /// Whether a run's memory, and its CPU and duration, say what the work takes rather than what it was given. Judged
    /// apart, so a busy CPU does not stop memory being learned. Null where the stall was not measured: not known to be
    /// clean, and not known to be otherwise.
    /// </summary>
    internal static (bool? Mem, bool? Cpu) Clean(RunRecord r)
    {
        if (r.WallSeconds is not { } wall || wall <= 0) return (null, null);
        bool? mem = r.MemStallSeconds is { } m && r.MemNeedMb is { } need
            ? m < MemStallShare * wall && !(need > LimitShare * (r.MemLimitMb ?? double.MaxValue)) : null;
        bool? cpu = r.CpuStallSeconds is { } c
            ? c < CpuStallShare * wall
            // the stall alone misses part of it: a run held to 30% of a CPU waited 9 s of 12 and showed 3 (2026-12-15)
            && (r.CpuThrottledPct ?? 0) <= 100 * HeldBackShare && (r.ThrottledSeconds ?? 0) <= HeldBackShare * wall : null;
        return (mem, cpu);
    }

    /// <summary>Reads a run from the kernel.</summary>
    sealed class Reader
    {
        string? _dir;

        /// <summary>
        /// This kernel ages pages by generation (MGLRU), not on an active and an inactive list, and reports next to
        /// nothing as active whatever is in use: 2 of 59 MB on one runner, beside 362 of 885 on one without it
        /// (2026-12-15). There the active cache is not known, which is not the same as none.
        /// </summary>
        static readonly bool s_generational = OperatingSystem.IsLinux() && Generational();

        static bool Generational()
        {
            try { return ParseGenerational(File.ReadAllText("/sys/kernel/mm/lru_gen/enabled")); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
        }

        public Look? Take(int pid)
        {
            if (pid <= 0) return null;
            try
            {
                if (OperatingSystem.IsWindows()) return new Look(TreeStats.WindowsTreeCommitMb(pid));
                if (!OperatingSystem.IsLinux()) return null;
                _dir ??= MemPressure.OwnCgroupOf(pid);
                return _dir is { } dir ? Cgroup(dir) : Tree(pid);
            }
            // the run ended under the read, or this kernel lacks the file
            catch (Exception e) when (e is InvalidOperationException || ProcUtil.VerdictFor(e) is not null || e is IOException) { return null; }
        }

        static Look Cgroup(string dir)
        {
            string In(string file) => Path.Combine(dir, file);
            var (need, cache) = ParseStat(File.ReadLines(In("memory.stat")));
            return new Look(
                need + (Bytes(In("memory.swap.current")) ?? 0) / Mb, s_generational ? null : cache, Bytes(In("memory.peak")) / Mb,
                Stall(In("memory.pressure")), Stall(In("cpu.pressure")),
                Min(Bytes(In("memory.high")), Bytes(In("memory.max"))) / Mb, "cgroup",
                File.Exists(In("cpu.stat")) ? ParseThrottled(File.ReadLines(In("cpu.stat"))) : null);
        }

        static Look Tree(int root)
        {
            long kb = 0;
            foreach (var pid in TreeStats.LinuxTreePids(root))
            {
                try { kb += ParseStatusKb(File.ReadLines($"/proc/{pid}/status")); }
                catch (Exception e) when (ProcUtil.VerdictFor(e) is not null) { }
            }
            return new Look(kb / 1024, MemStallSeconds: Stall("/proc/pressure/memory"), CpuStallSeconds: Stall("/proc/pressure/cpu"), From: "host");
        }

        static long? Min(long? a, long? b) => a is null ? b : b is null ? a : Math.Min(a.Value, b.Value);

        /// <summary>A cgroup file holding one number; null when it is absent or says <c>max</c>.</summary>
        static long? Bytes(string path) =>
            File.Exists(path) && long.TryParse(File.ReadAllText(path).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var v) ? v : null;

        static double? Stall(string path) => File.Exists(path) ? ParseSome(File.ReadAllText(path)) : null;
    }

    const long Mb = 1024 * 1024;

    /// <summary>
    /// memory.stat in MB: what cannot be dropped, and the active file cache. <c>shmem</c> is counted by the kernel as
    /// file memory, though nothing on disk stands behind it.
    /// </summary>
    internal static (long NeedMb, long ActiveCacheMb) ParseStat(IEnumerable<string> lines)
    {
        long need = 0, cache = 0;
        foreach (var line in lines)
        {
            var at = line.IndexOf(' ');
            if (at < 0 || !long.TryParse(line.AsSpan(at + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var v)) continue;
            switch (line[..at])
            {
                case "anon" or "shmem" or "kernel_stack" or "pagetables" or "percpu" or "sock" or "slab_unreclaimable": need += v; break;
                case "active_file": cache = v; break;
            }
        }
        return (need / Mb, cache / Mb);
    }

    /// <summary>/proc/&lt;pid&gt;/status: private, shared and swapped memory, in kB. Shared memory is counted in every process that maps it.</summary>
    internal static long ParseStatusKb(IEnumerable<string> lines)
    {
        long kb = 0;
        foreach (var line in lines)
        {
            if (!(line.StartsWith("RssAnon:", StringComparison.Ordinal) || line.StartsWith("RssShmem:", StringComparison.Ordinal)
                  || line.StartsWith("VmSwap:", StringComparison.Ordinal))) continue;
            var f = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (f.Length > 1 && long.TryParse(f[1], NumberStyles.None, CultureInfo.InvariantCulture, out var v)) kb += v;
        }
        return kb;
    }

    /// <summary>lru_gen/enabled is a bit mask in hex; its lowest bit is the switch.</summary>
    internal static bool ParseGenerational(string body) =>
        int.TryParse(body.Trim().Replace("0x", ""), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var mask) && (mask & 1) != 0;

    /// <summary>cpu.stat: the share of quota periods that were throttled. 0 with no quota; null when the file does not say.</summary>
    internal static double? ParseThrottled(IEnumerable<string> lines)
    {
        long? periods = null, throttled = null;
        foreach (var line in lines)
        {
            if (line.Split(' ') is not [var name, var value] || !long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var v)) continue;
            if (name == "nr_periods") periods = v;
            else if (name == "nr_throttled") throttled = v;
        }
        return periods is { } p && throttled is { } t ? p > 0 ? (double)t / p : 0 : null;
    }

    /// <summary>A pressure file's <c>some</c> total, in seconds.</summary>
    internal static double? ParseSome(string body)
    {
        foreach (var line in body.Split('\n'))
            if (line.StartsWith("some ", StringComparison.Ordinal) && line.LastIndexOf("total=", StringComparison.Ordinal) is var at and >= 0
                && long.TryParse(line.AsSpan(at + 6), NumberStyles.None, CultureInfo.InvariantCulture, out var micros))
                return micros / 1e6;
        return null;
    }
}
