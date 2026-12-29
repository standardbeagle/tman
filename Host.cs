using System.Globalization;
using System.Runtime.InteropServices;

namespace Tman;

/// <summary>
/// The resources a machine queue may budget. A queue declares its budget as an absolute figure or
/// a fraction of the host (for example "80%"), and the fraction has to be resolved against the
/// machine it runs on; this is the one place that knows how big the host is.
/// </summary>
public static class Host
{
    /// <summary>CPU and memory in use on the whole host, by every process, tman's or not.</summary>
    public readonly record struct Usage(double Cores, long MemMb);

    /// <summary>
    /// What the host is using now: busy cores, and memory in use (MemTotal − MemAvailable). Null
    /// where tman cannot measure it — anywhere but Linux today — which admission reads as no load
    /// outside its runs. Read only when someone asks (an admission attempt, `tman status`); no
    /// thread samples the host in the background.
    /// </summary>
    public static Usage? MeasureUsage()
    {
        if (!OperatingSystem.IsLinux()) return null;
        if (BusyCores() is not { } cores
            || LinuxMeminfoMb("MemTotal:") is not { } total
            || LinuxMeminfoMb("MemAvailable:") is not { } available) return null;
        return new Usage(cores, Math.Max(0, total - available));
    }

    /// <summary>
    /// <c>TMAN_HOST_LOAD=off</c>: tman measures no host load, so outside load counts as none and no
    /// reading is published — as on a platform it cannot measure. For a machine whose own background
    /// should never hold a queue, and for a test suite whose child tmans must not judge by whatever
    /// else the machine running it is doing.
    /// </summary>
    public const string LoadEnvVar = "TMAN_HOST_LOAD";

    public static bool LoadMeasured =>
        !string.Equals(Environment.GetEnvironmentVariable(LoadEnvVar), "off", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Memory in use alone, for a reader that comes every few seconds. <see cref="MeasureUsage"/> would also take the CPU
    /// sample admission measures its window from, and cut that window to the reader's own pace. Null where it is not measured.
    /// </summary>
    internal static long? MemoryInUseMb()
    {
        if (!LoadMeasured) return null;
        if (OperatingSystem.IsLinux())
            return LinuxMeminfoMb("MemTotal:") is { } total && LinuxMeminfoMb("MemAvailable:") is { } available ? Math.Max(0, total - available) : null;
        if (!OperatingSystem.IsWindows()) return null;
        var m = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
        return GlobalMemoryStatusEx(ref m) ? (long)((m.TotalPhys - m.AvailPhys) / (1024 * 1024)) : null;
    }

    /// <summary>Windows: the machine's physical memory and how much of it is free, MB; null elsewhere or when the call fails.</summary>
    internal static (long TotalMb, long FreeMb)? WindowsMemory()
    {
        if (!OperatingSystem.IsWindows()) return null;
        var m = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
        return GlobalMemoryStatusEx(ref m) ? ((long)(m.TotalPhys / (1024 * 1024)), (long)(m.AvailPhys / (1024 * 1024))) : null;
    }

    /// <summary>
    /// Windows: what the host is using, measured the cheap way — busy cores from GetSystemTimes over
    /// the same shared sample window Linux uses, memory in use from GlobalMemoryStatusEx. It is read
    /// to publish this surface's load for a WSL peer (<see cref="HostLoad"/>), not for Windows'
    /// own admission: the Windows figures include the WSL VM, whose work the WSL surface books.
    /// Null elsewhere or when either call fails.
    /// </summary>
    public static Usage? MeasureWindowsUsage()
    {
        if (!OperatingSystem.IsWindows()) return null;
        var status = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
        if (!GlobalMemoryStatusEx(ref status)) return null;
        if (BusyCores() is not { } cores) return null;
        return new Usage(cores, (long)((status.TotalPhys - status.AvailPhys) / (1024 * 1024)));
    }

    /// <summary>
    /// Linux: memory that is not free — in use plus page cache. In a WSL distro this is what the VM
    /// holds of the Windows host, cache included, which the WSL surface takes off the Windows host's
    /// published use so the VM is not charged back to itself as Windows load.
    /// </summary>
    public static long? MemNotFreeMb() =>
        OperatingSystem.IsLinux() && LinuxMeminfoMb("MemTotal:") is { } total && LinuxMeminfoMb("MemFree:") is { } free
            ? Math.Max(0, total - free)
            : null;

    /// <summary>
    /// CPUs the host offers every tman on it: the online CPUs, or fewer where a container's cpuset gives fewer. A queue
    /// is one for the whole machine, and any waiter's pass admits for all of them, so every tman must read the same number here. Never what
    /// the caller alone is held to: not <see cref="Environment.ProcessorCount"/>, which a cgroup CPU quota and <c>DOTNET_PROCESSOR_COUNT</c>
    /// narrow (build queues of 31 cores read as 4, 2026-12-05), and not its affinity mask, which a run under <c>limit-cpus</c> hands down
    /// to every tman started in it: held to 2 CPUs of 8 with 6 reserved for the user, such a tman read a budget of 0 cores and started
    /// nobody (2026-12-25). Whoever wants a smaller budget declares it: a queue's <c>cores</c>, or <c>user-reserve</c>.
    /// </summary>
    public static double Cores => cores.Value;
    static readonly Lazy<int> cores = new(() => Math.Min(MachineCpus, SystemCpus(ReadOrNull("/proc/1/status"), ReadOrNull("/sys/fs/cgroup/cpuset.cpus.effective")) ?? MachineCpus));

    static string? ReadOrNull(string path)
    {
        try { return OperatingSystem.IsLinux() ? File.ReadAllText(path) : null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// The CPUs this system may use, the same for every tman beside it: those both PID 1's status and the cgroup root's effective cpuset
    /// name. Each covers most of what the other misses. PID 1 has a container's cpuset on cgroup v1 or in the host's cgroup namespace, and leaves
    /// isolated CPUs out; the root has it where PID 1 is the host's, and leaves offline CPUs out. Neither is this process's own, which a
    /// run's <c>limit-cpus</c> or a service's AllowedCPUs narrows. A container that shares both with its host, or its PID namespace on cgroup v1,
    /// still reads the host's. Null where neither can be read.
    /// </summary>
    internal static int? SystemCpus(string? pid1Status, string? cgroupRoot)
    {
        const string key = "Cpus_allowed_list:";
        var line = pid1Status?.Split('\n').FirstOrDefault(l => l.StartsWith(key, StringComparison.Ordinal));
        var allowed = line is null ? null : CpuList(line[key.Length..]);
        var root = cgroupRoot is null ? null : CpuList(cgroupRoot);
        if (allowed is null || root is null) return (allowed ?? root)?.Count;
        allowed.IntersectWith(root);
        return allowed.Count > 0 ? allowed.Count : null;
    }

    /// <summary>The CPUs a kernel list such as <c>0-3,8</c> names; null when it names none or cannot be read.</summary>
    internal static HashSet<int>? CpuList(string list)
    {
        var cpus = new HashSet<int>();
        foreach (var part in list.Trim().Split(','))
        {
            var ends = part.Split('-');
            if (ends.Length > 2 || !int.TryParse(ends[0], out var from) || !int.TryParse(ends[^1], out var to) || to < from) return null;
            for (var cpu = from; cpu <= to; cpu++) cpus.Add(cpu);
        }
        return cpus;
    }

    /// <summary>
    /// The machine's online CPUs, whatever this process is held to. <see cref="Environment.ProcessorCount"/>
    /// is narrowed by a cgroup CPU quota and by <c>DOTNET_PROCESSOR_COUNT</c>, so inside a run capped to
    /// four cores (fleet-run's systemd scope) it reads 4, and a `max-cpu 98` judged against it culled every
    /// build that used the cores it had booked. max-cpu is a share of the MACHINE: a tree held to a quota
    /// cannot reach a share it is not allowed, which is the cap doing its job, not a runaway.
    /// </summary>
    public static int MachineCpus => machineCpus.Value;
    static readonly Lazy<int> machineCpus = new(() =>
    {
        try { if (OperatingSystem.IsLinux()) return CountProcStatCpus(File.ReadAllText("/proc/stat")) ?? Environment.ProcessorCount; }
        catch (IOException) { } catch (UnauthorizedAccessException) { }
        // ProcessorCount is what this process's affinity (a limit-cpus job's) leaves it
        if (OperatingSystem.IsWindows() && GetActiveProcessorCount(AllProcessorGroups) is > 0 and var active) return active;
        // macOS has no affinity, but DOTNET_PROCESSOR_COUNT narrows ProcessorCount there too
        if (OperatingSystem.IsMacOS() && MacCpus() is { } mac) return mac;
        return Environment.ProcessorCount;
    });

    const ushort AllProcessorGroups = 0xFFFF;

    [DllImport("kernel32.dll")]
    static extern int GetActiveProcessorCount(ushort groupNumber);

    static int? MacCpus()
    {
        nuint size = sizeof(int);
        return sysctlbyname("hw.logicalcpu", out var cpus, ref size, IntPtr.Zero, 0) == 0 && size == sizeof(int) && cpus > 0 ? cpus : null;
    }

    [DllImport("/usr/lib/libSystem.dylib")]
    static extern int sysctlbyname([MarshalAs(UnmanagedType.LPUTF8Str)] string name, out int value, ref nuint size, IntPtr newValue, nuint newSize);

    /// <summary>The per-CPU lines (<c>cpu0</c>, <c>cpu1</c>, …) of /proc/stat: one per online CPU.</summary>
    internal static int? CountProcStatCpus(string procStat)
    {
        var n = 0;
        foreach (var line in procStat.Split('\n'))
            if (line.Length > 3 && line.StartsWith("cpu", StringComparison.Ordinal) && char.IsAsciiDigit(line[3])) n++;
        return n > 0 ? n : null;
    }

    /// <summary>
    /// Physical memory in MiB, read from the OS. A budget is sized against the whole machine, so
    /// this is total memory, not available: a queue that budgeted what is free would grow and shrink
    /// with every other process. Falls back to the runtime's view when the OS cannot be read.
    /// </summary>
    public static long MemMb
    {
        get
        {
            if (OperatingSystem.IsLinux() && LinuxMeminfoMb("MemTotal:") is { } linux) return linux;
            // the runtime's view is a run's own under limit-mem: its job object's limit, not the machine's memory
            if (OperatingSystem.IsWindows() && WindowsMemory() is { } windows) return windows.TotalMb;
            return Math.Max(1, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / (1024 * 1024));
        }
    }

    static long? LinuxMeminfoMb(string key)
    {
        try
        {
            foreach (var line in File.ReadLines("/proc/meminfo"))
                if (line.StartsWith(key, StringComparison.Ordinal))
                {
                    var kb = line.AsSpan(key.Length).Trim();
                    var space = kb.IndexOf(' ');
                    if (space > 0) kb = kb[..space];
                    return long.TryParse(kb, out var value) ? value / 1024 : null;
                }
        }
        catch (IOException) { }
        return null;
    }

    /// <summary>
    /// GetSystemTimes as <see cref="CpuJiffies"/>: its kernel time includes idle time, so busy is
    /// kernel + user − idle out of kernel + user. Units are 100 ns, not jiffies; the window divides
    /// one by the other, so only the ratio matters.
    /// </summary>
    static CpuJiffies? ReadWindowsCpuTimes()
    {
        if (!GetSystemTimes(out var idle, out var kernel, out var user)) return null;
        var total = kernel + user;
        return new CpuJiffies(total - idle, total, MachineCpus);   // the times are the whole machine's, so its CPUs too
    }

    [StructLayout(LayoutKind.Sequential)]
    struct MemoryStatusEx
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetSystemTimes(out long idle, out long kernel, out long user);

    /// <summary>A reading shorter than this is noise; the last reading stands for it.</summary>
    static readonly TimeSpan MinWindow = TimeSpan.FromSeconds(1);

    /// <summary>A sample older than this no longer says what the host is doing now.</summary>
    static readonly TimeSpan MaxWindow = TimeSpan.FromSeconds(30);

    /// <summary>The window measured on the spot when no recent sample spans one.</summary>
    static readonly TimeSpan FreshWindow = TimeSpan.FromMilliseconds(250);

    readonly record struct CpuJiffies(long Busy, long Total, int Cpus);

    /// <summary>
    /// Busy cores over the window since the previous reading any tman on this machine took, kept in
    /// one sample file beside the run store, so the span between two admission attempts is the
    /// measuring window and nobody has to sample in between. Each reading is averaged with the one
    /// before it while that one is recent, so one burst does not swing admission. With no sample in
    /// the last 30 s, a 250 ms window is measured on the spot.
    /// </summary>
    static double? BusyCores()
    {
        if (ReadCpuJiffies() is not { } now) return null;
        var path = Path.Combine(Store.Root, "host-cpu");
        var at = DateTime.UtcNow;
        var prev = ReadCpuSample(path);
        var age = prev is { } p ? at - p.At : TimeSpan.MaxValue;
        if (age >= TimeSpan.Zero && age < MinWindow) return prev!.Value.Cores;

        CpuJiffies from;
        double? before = null;
        if (age >= TimeSpan.Zero && age <= MaxWindow) (from, before) = (prev!.Value.Jiffies, prev.Value.Cores);
        else
        {
            from = now;
            Thread.Sleep(FreshWindow);
            if (ReadCpuJiffies() is not { } again) return null;
            (now, at) = (again, DateTime.UtcNow);
        }
        var total = now.Total - from.Total;
        // a counter that went backwards is a reboot since the sample: read it fresh next time
        if (total <= 0) return before ?? 0;
        var cores = (double)(now.Busy - from.Busy) / total * now.Cpus;
        if (before is { } b) cores = (cores + b) / 2;
        try
        {
            // rename on write: a reader never sees half a sample
            var tmp = path + "." + Environment.ProcessId + ".tmp";
            File.WriteAllText(tmp, string.Create(CultureInfo.InvariantCulture,
                $"{at.Ticks} {now.Busy} {now.Total} {now.Cpus} {cores}"));
            File.Move(tmp, path, overwrite: true);
        }
        // an unwritable store costs the next reading its window, not this one
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return cores;
    }

    static (DateTime At, CpuJiffies Jiffies, double Cores)? ReadCpuSample(string path)
    {
        try
        {
            var f = File.ReadAllText(path).Split(' ');
            var inv = CultureInfo.InvariantCulture;
            if (f.Length == 5 && long.TryParse(f[0], inv, out var ticks) && long.TryParse(f[1], inv, out var busy)
                && long.TryParse(f[2], inv, out var total) && int.TryParse(f[3], inv, out var cpus)
                && double.TryParse(f[4], inv, out var cores))
                return (new DateTime(ticks, DateTimeKind.Utc), new CpuJiffies(busy, total, cpus), cores);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return null;
    }

    /// <summary>
    /// The host's aggregate `cpu` line of /proc/stat — user nice system idle iowait irq softirq
    /// steal; guest time is already inside user — and how many CPUs it sums. Idle and iowait are
    /// not busy.
    /// </summary>
    static CpuJiffies? ReadCpuJiffies()
    {
        if (OperatingSystem.IsWindows()) return ReadWindowsCpuTimes();
        try
        {
            long busy = 0, total = 0;
            var cpus = 0;
            var seen = false;
            foreach (var line in File.ReadLines("/proc/stat"))
            {
                if (line.StartsWith("cpu ", StringComparison.Ordinal))
                {
                    var f = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    for (var i = 1; i <= 8 && i < f.Length; i++)
                    {
                        var v = long.Parse(f[i], CultureInfo.InvariantCulture);
                        total += v;
                        if (i is not (4 or 5)) busy += v;
                    }
                    seen = true;
                }
                else if (line.StartsWith("cpu", StringComparison.Ordinal)) cpus++;
                else if (seen) break;
            }
            return seen && cpus > 0 ? new CpuJiffies(busy, total, cpus) : null;
        }
        catch (IOException) { return null; }
    }
}
