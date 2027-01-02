using System.Diagnostics;
using System.Globalization;

namespace Tman;

/// <summary>
/// Holds a run still without ending it (docs/design/scheduling.md §23, rule 2): the kernel's freezer, <c>cgroup.freeze</c>, on every group the
/// run's processes sit in. All of them or none, for half a run would wait on the other half. The kernel keeps the state, so a tman that dies
/// changes nothing and the next one reads it there.
/// <para>
/// Its memory stays where it is: a pause ends growth, it gives nothing back. SIGKILL ends a paused process; SIGTERM waits until it goes on.
/// </para>
/// </summary>
static class Pause
{
    /// <summary>
    /// The mark <c>runs/&lt;id&gt;.paused</c>: the time, then each group held, a line each. There from just before the first group is held until
    /// after the last one goes on, so no group is held that no mark names. The run's process cannot stand in for it: when that is killed, what
    /// left its tree is still held and is found through nothing else.
    /// </summary>
    internal const string Extension = ".paused";
    /// <summary>The longest a run stands still (INV-T2). Then its own tman stops it to go on later, or lets it go on.</summary>
    internal static TimeSpan Longest = TimeSpan.FromMinutes(5);

    static string MarkFor(string id) => Store.MarkerPath(id + Extension);

    /// <summary>Since when the run is paused; null when it is not.</summary>
    internal static DateTime? Since(string id)
    {
        try
        {
            return File.Exists(MarkFor(id)) && DateTime.TryParse(Store.ReadShared(MarkFor(id)).Split('\n')[0], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at) ? at : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Marks the run and pauses it. Null when it stands still; else why not, and then it runs on unmarked.</summary>
    /// <param name="held">For tests: called when it stands still, before it is looked at again.</param>
    internal static string? Begin(RunRecord r, DateTime now, Action? held = null)
    {
        if (NotNow(r.Id) is { } not) return not;
        // before the first is held: a run held without a mark would be held for good if this process ended here
        var why = Begin(r.Id, r.Pid, groups => Store.WriteMark(MarkFor(r.Id), string.Join('\n', [now.ToString("o", CultureInfo.InvariantCulture), .. groups])));
        // asked again now that it stands still: one that ended while it was being held may have looked for its mark before that was there. (A
        // watcher that dies between the two leaves held what had left such a run's tree: milliseconds wide, and not closed.)
        if (why is null) held?.Invoke();
        why ??= NotNow(r.Id);
        if (why is not null) End(r);
        return why;
    }

    /// <summary>
    /// Why this is no run to hold, as its record on disk and its process are now, or null. The caller's copy may be a look old: the run may have
    /// ended and its pid be another's; whoever is to save its work before it is killed cannot do that held; and its own tman ends the pause.
    /// </summary>
    static string? NotNow(string id)
    {
        if (!Store.TryLoad(id, out var r) || r is not { State: RunState.Running }) return "it runs no more";
        if (r is { StopAskedUtc: not null, StopOutcome: null } || Store.ReadKillRequest(id) is not null || StopOrder.Read(id) is not null) return "it is being ended";
        if (!Reaper.RunnerAlive(r)) return "its tman is gone";
        return ProcUtil.Identify(r.Pid, r.ChildStartUtc, r.ChildStartTicks) == ProcessIdentity.Mine ? null : "its process is gone";
    }

    /// <summary>
    /// Lets go what the marks of runs that are over still hold: their own tman was killed, or an older one ended them, which knows no marks.
    /// </summary>
    /// <param name="live">The runs that are not over.</param>
    internal static void LetLooseGo(IReadOnlyCollection<RunRecord> live)
    {
        foreach (var f in Directory.EnumerateFiles(Retention.RunsDir, "*" + Extension))
            if (Path.GetFileNameWithoutExtension(f) is var id && !live.Any(r => r.Id == id && !r.IsFinished)) Forget(id);
    }

    /// <summary>Lets a paused run go on and takes its mark away; the mark stays when the run could not be told, so that somebody tries again.</summary>
    internal static bool End(RunRecord r)
    {
        if (!End(r.Pid)) return false;
        return Forget(r.Id);
    }

    /// <summary>
    /// The run's process is over: lets go whatever of the run is still held and takes the mark away. False, and the mark stays, when a group
    /// could not be told.
    /// </summary>
    internal static bool Forget(string id)
    {
        if (!File.Exists(MarkFor(id))) return true;
        try
        {
            if (!End(Store.ReadShared(MarkFor(id)).Split('\n').Skip(1).Where(g => g.Length > 0))) return false;
        }
        // somebody else ended it meanwhile
        catch (FileNotFoundException) { return true; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
        Store.Delete(MarkFor(id));
        return true;
    }

    internal const string CgroupRoot = "/sys/fs/cgroup";
    /// <summary>How long the kernel gets to hold every process. One in an uninterruptible wait can take longer: then the run goes on.</summary>
    static readonly TimeSpan HoldTimeout = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Pauses the run whose command is <paramref name="pid"/>. Null when all of it stands still; else why it was left running, as it was.
    /// </summary>
    /// <param name="before">Told the groups before the first of them is held.</param>
    internal static string? Begin(string runId, int pid, Action<IEnumerable<string>>? before = null)
    {
        if (!OperatingSystem.IsLinux()) return "only Linux can hold a run still";
        try
        {
            var groups = GroupsOf(pid);
            // held itself, it could end nothing
            if (groups.Values.Any(members => members.Contains(Environment.ProcessId))) return "this tman runs in it";
            if (NotItsOwn(runId, groups, p => IsOf(p, pid)) is { } shared) return shared;
            // first, so that a run this holds for is not stopped and started at every look
            if (KeepsOthersWaiting(pid, groups) is { } others) return others;
            before?.Invoke(groups.Keys);
            string? why;
            try
            {
                foreach (var g in groups.Keys) File.WriteAllText(Path.Combine(CgroupRoot + g, "cgroup.freeze"), "1");
                why = Await(groups.Keys) ? null : $"the kernel did not hold all of it within {HoldTimeout.TotalSeconds:0} s";
                // looked at again now that it cannot change: a process may have gone to a new group before its old one was held
                var now = GroupsOf(pid);
                why ??= now.Keys.Except(groups.Keys).Any() ? "it started work in another group meanwhile" : null;
                why ??= KeepsOthersWaiting(pid, now);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { why = e.Message; }
            if (why is not null) End(groups.Keys);
            return why;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return e.Message; }
    }

    /// <summary>Why somebody outside would wait for the held run, or null. All that would be held is asked, what left the run's tree too.</summary>
    static string? KeepsOthersWaiting(int pid, Dictionary<string, List<int>> groups)
    {
        var held = Tree(pid);
        foreach (var members in groups.Values) held.UnionWith(members);
        // a nested tman held inside the store's lock would hold up every start on this machine
        if (held.Any(HoldsAStoreLock)) return "one of its processes holds a lock of tman's store";
        return held.Select(NameOf).FirstOrDefault(Elsewhere.Contains) is { } far ? $"{far} runs in it, and its other end would go on" : null;
    }

    /// <summary>Lets the run go on. False when a group of it could not be told; the caller tries again.</summary>
    internal static bool End(int pid)
    {
        if (!OperatingSystem.IsLinux()) return true;
        try { return End(GroupsOf(pid).Keys); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>Whether any of the run is held now, as the kernel says.</summary>
    internal static bool IsOn(int pid)
    {
        if (!OperatingSystem.IsLinux()) return false;
        try { return GroupsOf(pid).Keys.Any(g => File.ReadAllText(Path.Combine(CgroupRoot + g, "cgroup.freeze")).Trim() == "1"); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    static bool End(IEnumerable<string> groups)
    {
        var all = true;
        foreach (var g in groups)
            try { File.WriteAllText(Path.Combine(CgroupRoot + g, "cgroup.freeze"), "0"); }
            // a group that is gone holds nobody
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { all = false; }
        return all;
    }

    /// <summary>
    /// Why these groups may not be held for the run, or null: each must be the one tman made for it, or hold nobody but its processes.
    /// </summary>
    /// <param name="groups">Each group with every process in it and below it.</param>
    /// <param name="isOf">Whether a process is the run's command or descends from it, asked now.</param>
    internal static string? NotItsOwn(string runId, IReadOnlyDictionary<string, List<int>> groups, Func<int, bool> isOf)
    {
        if (groups.Count == 0) return "it has no process left";
        foreach (var (group, members) in groups)
        {
            var name = group[(group.LastIndexOf('/') + 1)..];
            // what left the tree (setsid) is still the run's in here
            if (name == $"tman-{runId}.scope" || name == $"tman-{runId}") continue;
            if (members.FirstOrDefault(p => !isOf(p)) is var other and > 0) return $"its group {name} also holds process {other}, which is not its own";
        }
        return null;
    }

    /// <summary>The groups the run's processes sit in, each with every process in it and below it.</summary>
    static Dictionary<string, List<int>> GroupsOf(int pid)
    {
        var groups = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        foreach (var p in Tree(pid))
            if (GroupOf(p) is { } g && !groups.ContainsKey(g)) groups[g] = Members(CgroupRoot + g);
        return groups;
    }

    /// <summary>The groups each of <paramref name="runs"/>'s processes sit in, by run id, from one look at the process table.</summary>
    internal static Dictionary<string, HashSet<string>> GroupsOf(IReadOnlyCollection<RunRecord> runs)
    {
        var found = runs.ToDictionary(r => r.Id, _ => new HashSet<string>(StringComparer.Ordinal), StringComparer.Ordinal);
        if (!OperatingSystem.IsLinux() || runs.Count == 0) return found;
        var children = Children();
        foreach (var r in runs)
            foreach (var p in Tree(r.Pid, children))
                if (GroupOf(p) is { } g) found[r.Id].Add(g);
        return found;
    }

    static string? GroupOf(int pid)
    {
        try { return File.ReadLines($"/proc/{pid}/cgroup").FirstOrDefault(l => l.StartsWith("0::", StringComparison.Ordinal))?[3..].TrimEnd('/'); }
        // it ended meanwhile
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    static List<int> Members(string dir) =>
        [.. Directory.EnumerateFiles(dir, "cgroup.procs", SearchOption.AllDirectories).SelectMany(File.ReadLines)
            .Select(l => int.Parse(l, CultureInfo.InvariantCulture))];

    /// <summary>
    /// Whether <paramref name="p"/> descends from <paramref name="pid"/>, or is gone. Asked of the process itself and not of a list read before
    /// or after: a shell starts and ends processes all the time, and one that is in one list and not in the other is nobody else's for that.
    /// </summary>
    static bool IsOf(int p, int pid)
    {
        for (int? at = p, steps = 0; at > 1 && steps < 256; steps++)
        {
            if (at == pid) return true;
            at = ProcUtil.ParentOf(at.Value);
            // one above it ended while this walked: asked again from the start, it has another parent now or is gone itself
            if (at is null) at = ProcUtil.ParentOf(p) is { } parent ? parent : pid;
        }
        return false;
    }

    /// <summary><paramref name="pid"/> and all that descends from it.</summary>
    static HashSet<int> Tree(int pid) => Tree(pid, Children());

    static Dictionary<int, List<int>> Children()
    {
        var children = new Dictionary<int, List<int>>();
        foreach (var dir in Directory.EnumerateDirectories("/proc"))
            if (int.TryParse(Path.GetFileName(dir), NumberStyles.None, CultureInfo.InvariantCulture, out var p) && ProcUtil.ParentOf(p) is { } parent)
                (children.TryGetValue(parent, out var list) ? list : children[parent] = []).Add(p);
        return children;
    }

    static HashSet<int> Tree(int pid, Dictionary<int, List<int>> children)
    {
        var tree = new HashSet<int>();
        var next = new Stack<int>([pid]);
        while (next.TryPop(out var p))
            if (tree.Add(p) && children.TryGetValue(p, out var below))
                foreach (var c in below) next.Push(c);
        return tree;
    }

    /// <summary>Programs whose work, or whose other end, is not in the run: that would not stand still with it.</summary>
    static readonly HashSet<string> Elsewhere = new(StringComparer.Ordinal) { "docker", "docker-compose", "podman", "kubectl", "ssh", "scp", "sftp", "rsync" };

    static string NameOf(int pid)
    {
        try { return File.ReadAllText($"/proc/{pid}/comm").Trim(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return ""; }
    }

    static bool Await(IEnumerable<string> groups)
    {
        var since = Stopwatch.GetTimestamp();
        foreach (var g in groups)
            while (!File.ReadLines(Path.Combine(CgroupRoot + g, "cgroup.events")).Contains("frozen 1"))
            {
                if (Stopwatch.GetElapsedTime(since) >= HoldTimeout) return false;
                Thread.Sleep(2);
            }
        return true;
    }

    /// <summary>
    /// Whether <paramref name="pid"/> has a file of tman's store open under a lock. Asked of the open file (<c>fdinfo</c>), not of
    /// <c>/proc/locks</c>: that names who took the lock, which may have ended and left it to a child. Not a run's name or slot
    /// (<see cref="Store.IsForARunsLife"/>): a nested run has those until it ends, held or not.
    /// </summary>
    static bool HoldsAStoreLock(int pid)
    {
        var root = Path.GetFullPath(Store.Root) + "/";
        string[] open;
        try { open = Directory.GetFileSystemEntries($"/proc/{pid}/fd"); }
        // it ended just before its group was held, and its parent is held too and cannot collect it: the kernel shows its files to root only,
        // and it has none. One that still ends gets a moment; a live one that may not be read stays an answer nobody has, and is thrown
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            if (SpinWait.SpinUntil(() => ProcUtil.HasEnded(pid), TimeSpan.FromMilliseconds(100))) return false;
            throw;
        }
        foreach (var fd in open)
            try
            {
                if (new FileInfo(fd).LinkTarget is { } to && to.StartsWith(root, StringComparison.Ordinal) && !Store.IsForARunsLife(to)
                    && File.ReadLines($"/proc/{pid}/fdinfo/{Path.GetFileName(fd)}").Any(l => l.StartsWith("lock:", StringComparison.Ordinal))) return true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return false;
    }
}
