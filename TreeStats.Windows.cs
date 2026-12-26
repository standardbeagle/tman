using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Tman;

public static partial class TreeStats
{
    /// <summary>
    /// Windows: parent pids from one Toolhelp snapshot of every process, then cpu, working set and
    /// io for each process in the root's tree. Windows keeps a dead parent's pid in its children's
    /// entries and hands that pid out again, so a process counts as a child only if it started
    /// after the parent it names — otherwise it is some older process whose parent's pid was reused.
    /// </summary>
    [SupportedOSPlatform("windows")]
    static bool TrySampleWindows(int rootPid, out TreeSample sample)
    {
        sample = default;
        var childrenOf = new Dictionary<int, List<int>>();
        foreach (var (pid, ppid) in WindowsProcessTable())
        {
            if (pid == ppid) continue;
            if (!childrenOf.TryGetValue(ppid, out var list)) childrenOf[ppid] = list = [];
            list.Add(pid);
        }

        if (!TryMeasureWindows(rootPid, out var root)) return false;
        long cpuTicks = root.CpuTicks, io = root.IoBytes, rss = root.RssBytes, commit = root.CommitBytes;
        var procs = 1;
        var walk = new Stack<(int Pid, DateTime Started)>();
        walk.Push((rootPid, root.Started));
        while (walk.Count > 0)
        {
            var (parent, parentStarted) = walk.Pop();
            if (!childrenOf.TryGetValue(parent, out var children)) continue;
            foreach (var child in children)
            {
                if (!TryMeasureWindows(child, out var m) || m.Started < parentStarted) continue;
                cpuTicks += m.CpuTicks;
                io += m.IoBytes;
                rss += m.RssBytes;
                commit += m.CommitBytes;
                procs++;
                walk.Push((child, m.Started));
            }
        }
        s_lastCommit = (rootPid, commit);
        sample = new TreeSample(cpuTicks / TimeSpanTicksPerJiffy, io, rss / (1024 * 1024), procs, "");
        return true;
    }

    /// <summary>Adds the processes below <paramref name="tree"/>'s roots; as in the sample's walk, a child started after the parent it names.</summary>
    [SupportedOSPlatform("windows")]
    static void AddWindowsTree(List<int> tree)
    {
        var byParent = WindowsProcessTable().Where(p => p.Pid != p.Ppid).ToLookup(p => p.Ppid, p => p.Pid);
        // nothing is taken for the child of a root that is gone
        var started = tree.Select(pid => TryMeasureWindows(pid, out var m) ? m.Started : DateTime.MaxValue).ToList();
        for (var i = 0; i < tree.Count; i++)
            foreach (var child in byParent[tree[i]])
            {
                if (tree.Contains(child) || !TryMeasureWindows(child, out var m) || m.Started < started[i]) continue;
                tree.Add(child);
                started.Add(m.Started);
            }
    }

    /// <summary>The commit found by the latest walk: the tick that samples cpu has just made one, and a second would double its cost.</summary>
    static (int Root, long Bytes)? s_lastCommit;

    /// <summary>Private committed memory of the tree as the last sample of <paramref name="root"/> saw it, in MB; null before one.</summary>
    internal static long? WindowsTreeCommitMb(int root) =>
        s_lastCommit is { } c && c.Root == root ? c.Bytes / (1024 * 1024) : null;

    readonly record struct WindowsMeasure(DateTime Started, long CpuTicks, long IoBytes, long RssBytes, long CommitBytes);

    /// <summary>
    /// One process's counters, or false when it is gone, exits under the read, or belongs to
    /// someone else — none of which is part of this run's tree.
    /// </summary>
    [SupportedOSPlatform("windows")]
    static bool TryMeasureWindows(int pid, out WindowsMeasure measure)
    {
        measure = default;
        try
        {
            using var p = Process.GetProcessById(pid);
            if (!GetProcessIoCounters(p.Handle, out var io)) throw new Win32Exception(Marshal.GetLastPInvokeError());
            measure = new WindowsMeasure(
                p.StartTime.ToUniversalTime(),
                p.TotalProcessorTime.Ticks,
                (long)(io.ReadTransferCount + io.WriteTransferCount),
                p.WorkingSet64,
                p.PrivateMemorySize64);
            return true;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or Win32Exception) { return false; }
    }

    /// <summary>The pid <paramref name="pid"/> was created under, or null when it is not in the table.</summary>
    [SupportedOSPlatform("windows")]
    internal static int? WindowsParentPid(int pid)
    {
        foreach (var (p, ppid) in WindowsProcessTable())
            if (p == pid) return ppid;
        return null;
    }

    /// <summary>
    /// When <paramref name="pid"/> was created, by the system's process table, which needs no handle to the process and so answers for one this
    /// user may not open. Null in <paramref name="startedUtc"/> when no process has the pid; false when the table could not be read.
    /// </summary>
    [SupportedOSPlatform("windows")]
    internal static bool TryWindowsStart(int pid, out DateTime? startedUtc)
    {
        startedUtc = null;
        // the table grows while it is asked for: the size it names, and room for more
        for (var size = 1 << 20; size <= 1 << 28; size *= 2)
        {
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                var status = NtQuerySystemInformation(SystemProcessInformation, buffer, size, out _);
                if (status == StatusInfoLengthMismatch) continue;
                if (status != 0) return false;
                // SYSTEM_PROCESS_INFORMATION, 64-bit: NextEntryOffset at 0, NumberOfThreads at 4, CreateTime at 32, UniqueProcessId at 80
                for (var at = 0; ;)
                {
                    if (Marshal.ReadInt64(buffer, at + 80) == pid)
                    {
                        // no threads: it has exited, and only a handle somebody holds keeps its entry
                        if (Marshal.ReadInt32(buffer, at + 4) == 0) return true;
                        startedUtc = DateTime.FromFileTimeUtc(Marshal.ReadInt64(buffer, at + 32));
                        return true;
                    }
                    var next = Marshal.ReadInt32(buffer, at);
                    if (next == 0) return true;
                    at += next;
                }
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
        return false;
    }

    const int SystemProcessInformation = 5;
    const int StatusInfoLengthMismatch = unchecked((int)0xC0000004);

    [DllImport("ntdll.dll")]
    static extern int NtQuerySystemInformation(int infoClass, IntPtr buffer, int length, out int needed);

    /// <summary>Every process's pid and the parent pid it was created under, from one snapshot.</summary>
    [SupportedOSPlatform("windows")]
    static List<(int Pid, int Ppid)> WindowsProcessTable()
    {
        var snapshot = CreateToolhelp32Snapshot(SnapProcess, 0);
        if (snapshot == InvalidHandle) throw new Win32Exception(Marshal.GetLastPInvokeError());
        try
        {
            var table = new List<(int, int)>();
            var entry = new ProcessEntry32 { Size = (uint)Marshal.SizeOf<ProcessEntry32>() };
            if (!Process32FirstW(snapshot, ref entry)) throw new Win32Exception(Marshal.GetLastPInvokeError());
            do table.Add(((int)entry.ProcessId, (int)entry.ParentProcessId));
            while (Process32NextW(snapshot, ref entry));
            var last = Marshal.GetLastPInvokeError();
            if (last != ErrorNoMoreFiles) throw new Win32Exception(last);
            return table;
        }
        finally
        {
            CloseHandle(snapshot);
        }
    }

    const uint SnapProcess = 0x2;
    const int ErrorNoMoreFiles = 18;
    static readonly IntPtr InvalidHandle = new(-1);

    /// <summary>
    /// PROCESSENTRY32W, up to the field tman reads; <c>Size</c> pads it to the 568 bytes the API
    /// checks on 64-bit Windows, the only Windows tman ships for. The trailing executable name is
    /// never read.
    /// </summary>
    [StructLayout(LayoutKind.Sequential, Size = 568)]
    internal struct ProcessEntry32
    {
        public uint Size;
        public uint Usage;
        public uint ProcessId;
        public nuint DefaultHeapId;
        public uint ModuleId;
        public uint Threads;
        public uint ParentProcessId;
        public int PriorityClassBase;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool Process32FirstW(IntPtr snapshot, ref ProcessEntry32 entry);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool Process32NextW(IntPtr snapshot, ref ProcessEntry32 entry);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetProcessIoCounters(IntPtr process, out IoCounters counters);
}
