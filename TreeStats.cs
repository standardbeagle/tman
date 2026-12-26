using System.ComponentModel;
using System.Diagnostics;

namespace Tman;

public readonly record struct TreeSample(long CpuJiffies, long IoBytes, long RssMb, int Procs, string States);

/// <param name="StartTicks">
/// Field 22: start time in clock ticks after boot. Null only on a line cut short before it.
/// </param>
internal readonly record struct ProcStat(int Ppid, char State, long CpuJiffies, long RssPages, long? StartTicks);

/// <summary>
/// One sample of a run's whole process tree — the root and every descendant still parented under
/// it — on each supported platform: /proc on Linux, libproc on macOS, a Toolhelp snapshot on
/// Windows. A descendant that has left the tree (reparented to init or launchd, or orphaned on
/// Windows) is no longer counted; that is the edge of "tree" on every platform alike.
/// </summary>
public static partial class TreeStats
{
    /// <summary>Linux process state: uninterruptible sleep, i.e. blocked inside a kernel io wait.</summary>
    const char UninterruptibleSleep = 'D';

    /// <summary>Whether some process of the tree is blocked inside a kernel io wait (state <c>D</c>, read on Linux only).</summary>
    internal static bool InKernelIoWait(TreeSample sample) => sample.States.Contains(UninterruptibleSleep);

    /// <summary>
    /// Samples <paramref name="rootPid"/>'s tree. False when the root itself is gone. Process states,
    /// and with them the <c>D</c> clause of <see cref="TreeActivity"/>, are read on Linux only;
    /// elsewhere <see cref="TreeSample.States"/> is empty and the counters carry the verdict.
    /// </summary>
    public static bool TrySample(int rootPid, out TreeSample sample)
    {
        if (OperatingSystem.IsLinux()) return TrySampleLinux(rootPid, out sample);
        if (OperatingSystem.IsMacOS()) return TrySampleMacOS(rootPid, out sample);
        if (OperatingSystem.IsWindows()) return TrySampleWindows(rootPid, out sample);
        throw new PlatformNotSupportedException("tman samples process trees on Linux, macOS and Windows only");
    }

    /// <summary>
    /// <see cref="TreeSample.CpuJiffies"/> are hundredths of a second on every platform, as Linux
    /// USER_HZ is; the other samplers convert into them.
    /// </summary>
    const long TimeSpanTicksPerJiffy = TimeSpan.TicksPerSecond / 100;

    static bool TrySampleLinux(int rootPid, out TreeSample sample)
    {
        sample = default;
        var sawRoot = false;
        long cpu = 0, io = 0, rssPages = 0;
        var count = 0;
        var states = new List<char>();
        foreach (var pid in LinuxTreePids(rootPid))
        {
            ProcStat st;
            try { if (!TryParseStat(File.ReadAllText($"/proc/{pid}/stat"), out st)) continue; }
            // gone since the walk, or not ours to read
            catch (Exception e) when (ProcUtil.VerdictFor(e) is not null) { continue; }
            count++;
            cpu += st.CpuJiffies;
            rssPages += st.RssPages;
            if (!states.Contains(st.State)) states.Add(st.State);
            io += ReadIoBytes(pid);
            sawRoot |= pid == rootPid;
        }
        if (!sawRoot) return false;

        states.Sort();
        var rssMb = rssPages * Environment.SystemPageSize / (1024 * 1024);
        sample = new TreeSample(cpu, io, rssMb, count, new string(states.ToArray()));
        return true;
    }

    /// <summary>Whether this kernel lists a thread's children (<c>CONFIG_PROC_CHILDREN</c>). A process's main thread has its pid.</summary>
    static readonly bool s_listsChildren = File.Exists($"/proc/{Environment.ProcessId}/task/{Environment.ProcessId}/children");

    /// <summary>
    /// The root and every live descendant of it. Every <c>tman run</c> asks once a second, so it reads the run's own processes
    /// and not the whole machine's, where the kernel lists children.
    /// </summary>
    internal static List<int> LinuxTreePids(int root) => LinuxTreePids([root]);
    static List<int> LinuxTreePids(int[] roots) => s_listsChildren ? LinuxTreeByChildren(roots) : LinuxTreeByScan(roots);

    /// <summary>
    /// The tree walked down from the root. A child is listed under the thread that started it, so every thread is asked. Like a
    /// scan, a walk can miss a process that is started or changes parent under it; the next sample has it.
    /// </summary>
    internal static List<int> LinuxTreeByChildren(params int[] roots)
    {
        var tree = roots.ToList();
        var seen = roots.ToHashSet();
        for (var i = 0; i < tree.Count; i++)
        {
            try
            {
                foreach (var thread in Directory.EnumerateDirectories($"/proc/{tree[i]}/task"))
                {
                    string listed;
                    try { listed = File.ReadAllText(Path.Combine(thread, "children")); }
                    // the thread ended; its process may go on
                    catch (Exception e) when (ProcUtil.VerdictFor(e) is not null) { continue; }
                    foreach (var child in listed.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                        if (int.TryParse(child, out var pid) && seen.Add(pid)) tree.Add(pid);
                }
            }
            catch (Exception e) when (ProcUtil.VerdictFor(e) is not null) { }
        }
        return tree;
    }

    /// <summary>The pids of the trees below <paramref name="roots"/>, the roots first and each pid once.</summary>
    internal static List<int> TreePids(IReadOnlyCollection<int> roots)
    {
        if (OperatingSystem.IsLinux()) return LinuxTreePids([.. roots]);
        var tree = roots.ToList();
        if (OperatingSystem.IsMacOS())
            for (var i = 0; i < tree.Count; i++)
                foreach (var child in ChildPidsMacOS(tree[i]))
                    if (!tree.Contains(child)) tree.Add(child);
        if (OperatingSystem.IsWindows()) AddWindowsTree(tree);
        return tree;
    }

    /// <summary>The same tree from one pass over all of /proc, for a kernel that does not list children.</summary>
    internal static List<int> LinuxTreeByScan(params int[] roots)
    {
        var children = new Dictionary<int, List<int>>();
        foreach (var dir in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(dir), out var pid)) continue;
            try
            {
                if (!TryParseStat(File.ReadAllText(Path.Combine(dir, "stat")), out var st)) continue;
                (children.TryGetValue(st.Ppid, out var list) ? list : children[st.Ppid] = []).Add(pid);
            }
            catch (Exception e) when (ProcUtil.VerdictFor(e) is not null) { }
        }
        var tree = roots.ToList();
        var seen = roots.ToHashSet();
        for (var i = 0; i < tree.Count; i++)
            if (children.TryGetValue(tree[i], out var kids)) tree.AddRange(kids.Where(seen.Add));
        return tree;
    }

    static long ReadIoBytes(int pid)
    {
        try
        {
            long total = 0;
            foreach (var line in File.ReadLines($"/proc/{pid}/io"))
                if (line.StartsWith("rchar:", StringComparison.Ordinal) ||
                    line.StartsWith("wchar:", StringComparison.Ordinal))
                    total += long.Parse(line.AsSpan(6));
            return total;
        }
        // gone mid-sample, or io counters readable only by the process's owner
        catch (Exception e) when (ProcUtil.VerdictFor(e) is not null) { return 0; }
    }

    internal static bool TryParseStat(string text, out ProcStat stat)
    {
        stat = default;
        var close = text.LastIndexOf(')');
        if (close < 0) return false;
        var rest = text[(close + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (rest.Length < 15) return false;
        if (!int.TryParse(rest[1], out var ppid)) return false;
        if (!long.TryParse(rest[11], out var utime)) return false;
        if (!long.TryParse(rest[12], out var stime)) return false;
        long.TryParse(rest[13], out var cutime);
        long.TryParse(rest[14], out var cstime);
        // field 24 (rss, in pages) — absent on truncated /proc reads, so treat as zero rather than fail
        long rssPages = 0;
        if (rest.Length > 21) long.TryParse(rest[21], out rssPages);
        long? startTicks = rest.Length > 19 && long.TryParse(rest[19], out var st) ? st : null;
        var state = rest[0].Length > 0 ? rest[0][0] : '?';
        stat = new ProcStat(ppid, state, utime + stime + cutime + cstime, rssPages, startTicks);
        return true;
    }
}
