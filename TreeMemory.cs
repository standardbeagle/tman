using System.Globalization;

namespace Tman;

/// <summary>
/// Whether a run's tree is really above its max-mem. The sample adds up what each process maps, so memory two processes share is in it
/// twice, and a child just forked shares all of its parent's: a test host of 4 GB read as 8.2 GB for the second a process it started had
/// not run its program yet, and a run whose cgroup never held more than 5.3 GB was culled at 8 GB (build runner, 2026-12-25; five of seven
/// culls in three days were like it). So the sum only raises the question, and one of these answers it, each counting a page once:
/// <list type="bullet">
/// <item>the kernel's own figure for the cgroup the whole tree is in. It answers for a cgroup that is the run's own; for a wider one, as a
/// nested run has, it is an upper bound: at or under the limit there, the run is under it too;</item>
/// <item>else, on Linux, each process's proportional share (<c>Pss</c>). A child that has not run its program yet may still be in its
/// parent's address space, and then has the parent's share as well, so this must hold at two looks in a row;</item>
/// <item>else the sum itself, at two looks in a row. A child that stays forked for longer is counted twice there (macOS).</item>
/// </list>
/// Never stricter than the sum: a run whose sum is within the limit is not looked at. File pages the run maps but another cgroup read
/// first are charged there and missing from the kernel's figure; the kernel takes them back when it needs the room.
/// </summary>
sealed class TreeMemory(Func<int, long, TreeMemory.Held?>? read = null)
{
    /// <param name="Mb">what the tree holds with every page counted once, as far as this machine can say</param>
    /// <param name="Settles">a single look is enough: the kernel counted it for this run alone</param>
    internal readonly record struct Held(long Mb, bool Settles);

    /// <summary>
    /// The kernel walks every mapped page for a process's share (12-45 ms a GB, 2026-12-25), so a run found within its limit by its
    /// shares is asked again only after this many samples, or once its sum has grown by <see cref="Grown"/>.
    /// </summary>
    const int SamplesBetweenShares = 5;
    const double Grown = 1.1;

    readonly Func<int, long, Held?> _read = read ?? Read;
    bool _over;
    int _wait;
    long _sumThen;
    /// <summary>What the last look that found the run within its limit read, where the sum was over.</summary>
    internal long? Spared { get; private set; }

    /// <summary>Called at every sample. The figure the run is culled on, or null while it goes on.</summary>
    /// <param name="wholeTree">false where the tree could not be sampled and <paramref name="sumMb"/> is the root's alone: within the limit it says nothing</param>
    public long? Above(int root, long sumMb, long limitMb, bool wholeTree = true)
    {
        Spared = null;
        if (sumMb <= limitMb)
        {
            // the pause runs on: a sum that hovers around the limit is not a reason to read the shares each time it is over
            if (_wait > 0) _wait--;
            if (wholeTree) _over = false;
            return null;
        }
        if (_wait > 0 && sumMb < _sumThen * Grown) { _wait--; return null; }
        var held = _read(root, limitMb) ?? new Held(sumMb, false);
        // the share and the sum are read at different moments; the run is judged on the lower
        var mb = Math.Min(held.Mb, sumMb);
        if (mb <= limitMb)
        {
            (_over, _sumThen, _wait) = (false, sumMb, held.Settles ? 0 : SamplesBetweenShares - 1);
            Spared = mb;
            return null;
        }
        // the next look is the next sample's: a pause left from a look that spared the run would put it off
        if (!held.Settles && !_over) { (_over, _wait) = (true, 0); return null; }
        return mb;
    }

    internal static Held? Read(int root, long limitMb)
    {
        if (!OperatingSystem.IsLinux()) return null;
        try
        {
            var tree = TreeStats.LinuxTreePids(root);
            var (inCgroup, own) = InCgroup(root, tree);
            // at or under the limit there, the run is under it, whoever else is in it: no need of the shares
            if (inCgroup is { } mb && (own || mb <= limitMb)) return new Held(mb, true);
            var shares = Shares(tree);
            return new Held(Math.Min(shares, inCgroup ?? long.MaxValue), false);
        }
        // the run ended under the read
        catch (Exception e) when (e is IOException || ProcUtil.VerdictFor(e) is not null) { return null; }
    }

    /// <summary>The mapped memory of the cgroup all of the tree is in, and whether that cgroup is the run's own; no figure where the tree is
    /// in several, or in none that counts memory.</summary>
    static (long? Mb, bool Own) InCgroup(int root, List<int> tree)
    {
        if (MemPressure.CgroupOf(root) is not { } path) return (null, false);
        foreach (var pid in tree)
        {
            string? its;
            try { its = MemPressure.CgroupOf(pid); }
            catch (Exception e) when (e is IOException || ProcUtil.VerdictFor(e) is not null) { continue; }
            if (its is null || its != path && !its.StartsWith(path.TrimEnd('/') + "/", StringComparison.Ordinal)) return (null, false);
        }
        var stat = "/sys/fs/cgroup" + path.TrimEnd('/') + "/memory.stat";
        if (!File.Exists(stat) || ParseMappedMb(File.ReadLines(stat)) is not { } mb) return (null, false);
        return (mb, MemPressure.OwnCgroupOf(root) is not null);
    }

    /// <summary>memory.stat: what the processes of a cgroup map, each page once: anonymous, and the file and shared pages charged to it.</summary>
    internal static long? ParseMappedMb(IEnumerable<string> lines)
    {
        long bytes = 0;
        var anon = false;
        foreach (var line in lines)
        {
            var at = line.IndexOf(' ');
            if (at < 0 || line[..at] is not ("anon" or "file_mapped")
                || !long.TryParse(line.AsSpan(at + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var v)) continue;
            bytes += v;
            anon |= line.StartsWith("anon ", StringComparison.Ordinal);
        }
        return anon ? bytes / (1024 * 1024) : null;
    }

    static long Shares(List<int> tree)
    {
        long kb = 0;
        foreach (var pid in tree)
        {
            kb += ShareKb(pid, $"/proc/{pid}/smaps_rollup");
        }
        return kb / 1024;
    }

    /// <summary>What <paramref name="pid"/> counts for: its share, or all it maps where the file does not give one.</summary>
    internal static long ShareKb(int pid, string rollup) => PssKb(rollup) ?? RssKb(pid);

    /// <summary>The share the file gives; null where it cannot be read (another user's process, a kernel without the file) or has none: such a
    /// process counts in full, and one that ended holds nothing either way.</summary>
    internal static long? PssKb(string file)
    {
        try { return ParsePssKb(File.ReadLines(file)); }
        catch (Exception e) when (e is IOException || ProcUtil.VerdictFor(e) is not null) { return null; }
    }

    static long RssKb(int pid)
    {
        try { return TreeStats.TryParseStat(File.ReadAllText($"/proc/{pid}/stat"), out var st) ? st.RssPages * Environment.SystemPageSize / 1024 : 0; }
        catch (Exception e) when (e is IOException || ProcUtil.VerdictFor(e) is not null) { return 0; }
    }

    /// <summary>/proc/&lt;pid&gt;/smaps_rollup: the process's proportional share of what it maps, in kB; null when the body has none.</summary>
    internal static long? ParsePssKb(IEnumerable<string> lines)
    {
        foreach (var line in lines)
        {
            if (!line.StartsWith("Pss:", StringComparison.Ordinal)) continue;
            var f = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            return f.Length > 1 && long.TryParse(f[1], NumberStyles.None, CultureInfo.InvariantCulture, out var v) ? v : null;
        }
        return null;
    }
}
