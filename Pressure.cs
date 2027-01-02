using System.Globalization;
using System.Runtime.InteropServices;

namespace Tman;

/// <summary>
/// Cumulative counters of one side (a Linux machine, a WSL distro, a Windows install) at one instant. Rates come from the
/// difference of two, so a sampler that ran late, on the machine that is struggling, misses nothing.
/// </summary>
/// <param name="MemStallSeconds">Linux: time some task waited on memory (PSI <c>some</c>). Null on Windows.</param>
/// <param name="Reclaimed">Linux: pages the kernel took back because the whole side was short, never because one run met its own limit.</param>
/// <param name="PageReads">Windows: reads made to satisfy hard page faults. Null on Linux.</param>
/// <param name="Queue">Threads waiting for a CPU now; on Linux the running ones are included.</param>
public sealed record PressureSample(double AtSeconds, double? MemStallSeconds, double Reclaimed, double? PageReads,
    double? Queue, double Switches, double BusyCpuSeconds);

/// <summary>What the samples of a stretch of time say.</summary>
public sealed record PressureReading(double? MemStallPct, double ReclaimedPerSec, double? PageReadsPerSec, double? QueuePerCpu,
    double? SwitchesPerBusyCpuSecond, double BusyCpus)
{
    public string Describe() => string.Join(", ", new[]
    {
        MemStallPct is { } m ? string.Create(CultureInfo.InvariantCulture, $"memory stall {m:0.#}%") : null,
        PageReadsPerSec is { } p ? string.Create(CultureInfo.InvariantCulture, $"{p:0} page reads/s") : null,
        QueuePerCpu is { } q ? string.Create(CultureInfo.InvariantCulture, $"{q:0.#} queued per cpu") : null,
        SwitchesPerBusyCpuSecond is { } s ? string.Create(CultureInfo.InvariantCulture, $"{s:0} switches per busy cpu-second") : null,
    }.OfType<string>());
}

/// <summary>
/// What is usual for one figure on this side, learned from samples taken while nothing was wrong: counts in steps of about
/// 9%, so weeks of samples are a few hundred bytes. It says nothing until it has seen <see cref="Enough"/>.
/// </summary>
public sealed class Usual
{
    /// <summary>An hour of samples at one every five seconds.</summary>
    public const int Enough = 720;
    /// <summary>About two weeks of samples; past it every count is halved, so what was usual last month fades.</summary>
    const long Most = 240_000;

    public SortedDictionary<int, long> Counts { get; set; } = [];

    public void Add(double value)
    {
        var step = (int)Math.Round(8 * Math.Log2(1 + Math.Max(0, value)));
        Counts[step] = Counts.GetValueOrDefault(step) + 1;
        if (Counts.Values.Sum() <= Most) return;
        foreach (var k in Counts.Keys.ToList())
            if ((Counts[k] /= 2) == 0) Counts.Remove(k);
    }

    /// <summary>The value a share of the samples stay at or under; null before there are enough.</summary>
    public double? At(double share)
    {
        var all = Counts.Values.Sum();
        if (all < Enough) return null;
        long seen = 0;
        foreach (var (step, n) in Counts)
            if ((seen += n) >= share * all) return Math.Pow(2, step / 8.0) - 1;
        return null;
    }
}

/// <summary>A condition that has to last before it counts, and to be well gone before it stops counting.</summary>
public sealed class Lasting(TimeSpan leaveAfter)
{
    double? _quietSince;
    public bool On { get; private set; }

    /// <param name="over">Past the entry level, judged over a whole window already.</param>
    /// <param name="quiet">Under a third of it.</param>
    public bool See(double at, bool over, bool quiet)
    {
        if (over) (On, _quietSince) = (true, null);
        else if (!quiet) _quietSince = null;
        else if (On && at - (_quietSince ??= at) >= leaveAfter.TotalSeconds) (On, _quietSince) = (false, null);
        return On;
    }

    public void Resume(bool on) => On = on;
}

/// <summary>
/// Whether a side is in trouble, by what it loses and never by how full it is. High CPU use, full swap, or many context
/// switches are each normal on a healthy machine (2026-12-15: swap 8.1 of 8 GB used with the memory stall near 0;
/// 14,000-20,000 switches per busy CPU-second on a machine with 2 of 32 CPUs busy, and 2,000 on a crowded one).
/// <list type="bullet">
/// <item>MEMORY, Linux: some task waited on memory for over <see cref="MemStallEnter"/>% of 30 s while the side itself was
/// reclaiming. Without the reclaim the wait is one run's at its own limit, which is that run's affair.</item>
/// <item>MEMORY, Windows: page reads over <see cref="PageReadsTimes"/> times what this side's clean samples stay under 99% of the time.</item>
/// <item>CPU: over <see cref="QueueEnter"/> threads queued per CPU, and over <see cref="SwitchesTimes"/> times the switches per busy
/// CPU-second that are usual here under load, while over <see cref="BusyEnter"/> of the CPUs are busy: light work that talks a
/// lot also switches a lot (2026-12-29: four slowdowns on a side of 6 CPUs, all at 56-61% busy), and so does one run with
/// many threads inside a small quota, which slows only itself (2027-01-02: two browsers, 14 times the usual switches, 15 of 32
/// CPUs busy). In 17 h of two sides no such moment had over 80% busy. Under
/// <see cref="BusyLeave"/> it is over, and under <see cref="SwitchesLeave"/> times the usual switches: usual is a
/// median, so ordinary load is above it half of the time and would keep the side closed.</item>
/// </list>
/// Each ends once it has been under that for a minute, and where nothing is said under a third of its entry level. A figure that is missing, or whose usual level
/// is not known yet, starts nothing.
/// </summary>
public sealed class PressureJudge(int cpus, Usual switches, Usual pageReads)
{
    public static readonly TimeSpan Window = TimeSpan.FromSeconds(30);
    static readonly TimeSpan Recent = TimeSpan.FromSeconds(10), Leave = TimeSpan.FromSeconds(60);
    /// <summary>Samples further apart say nothing of the time between: the machine slept, or nobody sampled.</summary>
    static readonly TimeSpan Gap = TimeSpan.FromSeconds(60);

    public const double MemStallEnter = 10, PageReadsTimes = 5, QueueEnter = 2, SwitchesTimes = 3, SwitchesLeave = 2, BusyEnter = 0.9, BusyLeave = 0.7;
    /// <summary>Page reads a second below which a disk is not busy with them, whatever is usual: a quiet side's 99th percentile is near 0.</summary>
    public const double PageReadsFloor = 50;

    readonly List<PressureSample> _samples = [];
    readonly Lasting _memory = new(Leave), _cpu = new(Leave);

    public bool Memory => _memory.On;
    public bool Cpu => _cpu.On;
    public PressureReading? Last { get; private set; }

    /// <summary>Continues what another process was judging.</summary>
    public void Resume(bool memory, bool cpu) { _memory.Resume(memory); _cpu.Resume(cpu); }

    /// <summary>Takes one sample; false while there is not yet a whole window to judge.</summary>
    public bool Add(PressureSample s)
    {
        if (_samples.Count > 0 && (s.AtSeconds - _samples[^1].AtSeconds > Gap.TotalSeconds || s.AtSeconds <= _samples[^1].AtSeconds)) _samples.Clear();
        _samples.Add(s);
        while (_samples.Count > 2 && s.AtSeconds - _samples[1].AtSeconds >= Window.TotalSeconds) _samples.RemoveAt(0);
        if (s.AtSeconds - _samples[0].AtSeconds < Window.TotalSeconds) return false;
        var window = Last = Between(0);
        var now = Between(Math.Max(0, _samples.FindLastIndex(o => s.AtSeconds - o.AtSeconds >= Recent.TotalSeconds)));

        var reads = Math.Max(PageReadsFloor, PageReadsTimes * (pageReads.At(0.99) ?? double.PositiveInfinity));
        _memory.See(s.AtSeconds,
            window.MemStallPct > MemStallEnter && window.ReclaimedPerSec > 0 || window.PageReadsPerSec > reads,
            !(now.MemStallPct >= MemStallEnter / 3) && !(now.PageReadsPerSec >= reads / 3));

        var much = SwitchesTimes * (switches.At(0.5) ?? double.PositiveInfinity);
        _cpu.See(s.AtSeconds,
            window.QueuePerCpu > QueueEnter && window.SwitchesPerBusyCpuSecond > much && window.BusyCpus > cpus * BusyEnter,
            !(now.QueuePerCpu >= QueueEnter / 3 && now.SwitchesPerBusyCpuSecond >= much * SwitchesLeave / SwitchesTimes && now.BusyCpus >= cpus * BusyLeave));

        // what is usual is learned only while nothing is wrong; the switches only under load, where they are compared
        if (!Memory && !Cpu)
        {
            if (now.PageReadsPerSec is { } r) pageReads.Add(r);
            if (now.BusyCpus >= cpus / 2.0 && now.SwitchesPerBusyCpuSecond is { } sw) switches.Add(sw);
        }
        return true;
    }

    PressureReading Between(int first)
    {
        var (a, b) = (_samples[first], _samples[^1]);
        var dt = b.AtSeconds - a.AtSeconds;
        double? Rate(double? x, double? y) => x is { } p && y is { } q ? Math.Max(0, q - p) / dt : null;
        var busy = Rate(a.BusyCpuSeconds, b.BusyCpuSeconds) ?? 0;
        var queue = _samples.Skip(first).Where(x => x.Queue is not null).Select(x => x.Queue!.Value).ToList();
        return new PressureReading(
            Rate(a.MemStallSeconds, b.MemStallSeconds) is { } m ? Math.Min(100, m * 100) : null, Rate(a.Reclaimed, b.Reclaimed) ?? 0,
            Rate(a.PageReads, b.PageReads), queue.Count > 0 ? queue.Average() / cpus : null,
            busy > 0 ? Rate(a.Switches, b.Switches) / busy : null, busy);
    }
}

/// <summary>Where pressure samples come from on each platform.</summary>
public static partial class PressureSource
{
    /// <summary>
    /// Takes one sample of this side, or null where pressure cannot be measured: macOS (it offers swap counts but no
    /// stall figure, so tman does not guess), a kernel without PSI, and wherever <c>TMAN_HOST_LOAD=off</c> says this
    /// machine's load is nobody's business. Settable so a test can fake it.
    /// </summary>
    internal static Func<PressureSample?> Take = () =>
    {
        if (!Host.LoadMeasured) return null;
        try
        {
            return OperatingSystem.IsLinux() ? Machine()
                : OperatingSystem.IsWindows() ? Windows()
                : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException) { return null; }
    };

    static double Now() => System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency;

    static PressureSample? Machine()
    {
        if (StallSeconds("/proc/pressure/memory") is not { } mem) return null;
        var vm = Counters("/proc/vmstat", ' ');
        double cpu = 0, switches = 0, runnable = 0;
        foreach (var line in File.ReadLines("/proc/stat"))
        {
            var f = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (f.Length < 2) continue;
            // user, nice, system, irq, softirq; steal and the guest copies are left out
            if (f[0] == "cpu") cpu = new[] { 1, 2, 3, 6, 7 }.Where(i => i < f.Length).Sum(i => Parse(f[i])) / 100.0;
            else if (f[0] == "ctxt") switches = Parse(f[1]);
            else if (f[0] == "procs_running") runnable = Parse(f[1]);
        }
        return new PressureSample(Now(), mem, vm.GetValueOrDefault("pgsteal_kswapd") + vm.GetValueOrDefault("pgsteal_direct"), null, runnable, switches, cpu);
    }

    static double Parse(string s) => double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 0;

    static Dictionary<string, double> Counters(string path, char separator)
    {
        var all = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var line in File.ReadLines(path))
            if (line.Split(separator) is [var name, var value]) all[name] = Parse(value);
        return all;
    }

    /// <summary>A PSI file's <c>some</c> total, in seconds; null when the kernel has no PSI.</summary>
    static double? StallSeconds(string path) => File.Exists(path) ? RunSampler.ParseSome(File.ReadAllText(path)) : null;

    // ---- Windows: the documented performance counters, through PDH ----

    static IntPtr s_query;
    static readonly IntPtr[] s_counters = new IntPtr[4];
    static PressureSample? s_lastWindows;

    static readonly string[] WindowsCounters =
    [
        @"\Memory\Page Reads/sec", @"\System\Processor Queue Length", @"\System\Context Switches/sec", @"\Processor(_Total)\% Processor Time",
    ];

    /// <summary>
    /// PDH gives rates over the time since the previous collection, so each is added up into the cumulative form the
    /// judge reads. One process samples, one sample at a time (<see cref="Watcher"/>).
    /// </summary>
    static PressureSample? Windows()
    {
        if (s_query == IntPtr.Zero)
        {
            if (PdhOpenQueryW(null, IntPtr.Zero, out s_query) != 0) return null;
            for (var i = 0; i < WindowsCounters.Length; i++)
                if (PdhAddEnglishCounterW(s_query, WindowsCounters[i], IntPtr.Zero, out s_counters[i]) != 0) s_counters[i] = IntPtr.Zero;
            _ = PdhCollectQueryData(s_query);
            return s_lastWindows = new PressureSample(Now(), null, 0, 0, null, 0, 0);
        }
        if (PdhCollectQueryData(s_query) != 0 || s_lastWindows is not { } last) return null;
        double? Value(int i) =>
            s_counters[i] != IntPtr.Zero && PdhGetFormattedCounterValue(s_counters[i], 0x200, IntPtr.Zero, out var v) == 0 && v.Status is 0 or 1
                ? v.Value : null;
        // a counter that did not answer is a missing signal, not a quiet machine
        if (Value(0) is not { } reads || Value(1) is not { } queue || Value(2) is not { } switches || Value(3) is not { } cpu) return null;
        var now = Now();
        var dt = now - last.AtSeconds;
        return s_lastWindows = new PressureSample(now, null, 0, last.PageReads + reads * dt,
            // the queue leaves out the threads that are running
            queue, last.Switches + switches * dt, last.BusyCpuSeconds + cpu / 100 * Host.MachineCpus * dt);
    }

    [StructLayout(LayoutKind.Explicit, Size = 16)]
    struct PdhValue
    {
        [FieldOffset(0)] public uint Status;
        [FieldOffset(8)] public double Value;
    }

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    static extern uint PdhOpenQueryW(string? source, IntPtr user, out IntPtr query);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    static extern uint PdhAddEnglishCounterW(IntPtr query, string path, IntPtr user, out IntPtr counter);

    [DllImport("pdh.dll")]
    static extern uint PdhCollectQueryData(IntPtr query);

    [DllImport("pdh.dll")]
    static extern uint PdhGetFormattedCounterValue(IntPtr counter, uint format, IntPtr type, out PdhValue value);
}
