using System.ComponentModel;
using System.Diagnostics;

namespace Tman;

/// <summary>What a recorded pid names now, measured against the process tman recorded under it.</summary>
public enum ProcessIdentity
{
    /// <summary>The pid still names the process tman recorded.</summary>
    Mine,
    /// <summary>No process holds the pid any more.</summary>
    Gone,
    /// <summary>
    /// Another process holds the pid: the OS handed it out again, or (Linux, macOS) it names a process whose start
    /// this user may not read. On Windows a process this user may not open can still be tman's: an elevated run, seen by
    /// a tman that is not elevated. It is told by its start, which is read without opening it (<see cref="WithoutOpening"/>).
    /// </summary>
    NotMine,
}

public static class ProcUtil
{
    /// <summary>
    /// How far a re-read wall-clock start may sit from the recorded one and still name the same
    /// process. Linux recomputes a start from boot time on every read, so it moves with the clock.
    /// </summary>
    static readonly TimeSpan WallClockTolerance = TimeSpan.FromSeconds(2);

    /// <summary>Linux process state: a zombie has exited and waits only for its parent to reap it.</summary>
    const char Zombie = 'Z';

    /// <summary>
    /// The one question every sweep asks of a recorded pid: is it still the process tman recorded?
    /// Liveness and identity are one check, because a pid the OS reused is alive and still not ours.
    /// </summary>
    /// <param name="recordedStartUtc">Null when the process exited before its start could be read.</param>
    /// <param name="recordedStartTicks">
    /// Linux: the recorded start in clock ticks after boot, compared exactly — the wall-clock start is
    /// recomputed from boot time on every read, so a clock step moves it. Null off Linux, and on
    /// records written before tman recorded ticks, which fall back to the wall clock.
    /// </param>
    public static ProcessIdentity Identify(int pid, DateTime? recordedStartUtc, long? recordedStartTicks)
    {
        using var mine = OpenIfMine(pid, recordedStartUtc, recordedStartTicks, out var identity);
        return identity;
    }

    /// <summary>
    /// The identity question for a caller that recorded a pid of its own, not a tman run record: it
    /// has no wall-clock start to offer, so liveness is read straight from the process. With
    /// <paramref name="startTicks"/> (Linux only) a pid the OS reused reads as
    /// <see cref="ProcessIdentity.NotMine"/>; without them a live pid is taken to be the caller's.
    /// Read-only — it never signals or kills.
    /// </summary>
    public static ProcessIdentity Probe(int pid, long? startTicks)
    {
        if (pid <= 0) return ProcessIdentity.Gone;
        try
        {
            if (OperatingSystem.IsLinux())
                return VerdictFromStat(ReadStat(pid), startTicks) ?? ProcessIdentity.Mine;
            using var p = Process.GetProcessById(pid);
            if (OperatingSystem.IsWindows())
            {
                try { if (!Pin(p)) return ProcessIdentity.Gone; }
                catch (Win32Exception) { return WithoutOpening(pid, null); }
            }
            return p.HasExited ? ProcessIdentity.Gone : ProcessIdentity.Mine;
        }
        catch (Exception e) when (VerdictFor(e) is { } verdict) { return verdict; }
    }

    /// <summary>
    /// Opens the pid and identifies it through that same object, which is returned only when it is
    /// <see cref="ProcessIdentity.Mine"/>, for the caller to act on and dispose. On Windows the object
    /// holds a handle taken before the check, and Windows never hands a pid out again while a handle
    /// to it is open, so the process checked is the process acted on. Linux and macOS signal by pid,
    /// so there the gap between check and kill is only as safe as the kernel's reluctance to reuse.
    /// </summary>
    static Process? OpenIfMine(int pid, DateTime? recordedStartUtc, long? recordedStartTicks, out ProcessIdentity identity)
    {
        identity = ProcessIdentity.Gone;
        if (pid <= 0 || recordedStartUtc is null) return null;
        Process? p = null;
        try
        {
            var byStat = OperatingSystem.IsLinux() ? VerdictFromStat(ReadStat(pid), recordedStartTicks) : null;
            if (byStat is { } settled && settled != ProcessIdentity.Mine) { identity = settled; return null; }
            p = Process.GetProcessById(pid);
            if (OperatingSystem.IsWindows())
            {
                try { if (!Pin(p)) return null; }
                catch (Win32Exception) { identity = WithoutOpening(pid, recordedStartUtc.Value); return null; }
            }
            identity = byStat ?? ByWallClock(p, recordedStartUtc.Value);
            if (identity != ProcessIdentity.Mine) return null;
            var mine = p;
            p = null;
            return mine;
        }
        catch (Exception e) when (VerdictFor(e) is { } verdict) { identity = verdict; return null; }
        finally { p?.Dispose(); }
    }

    /// <summary>
    /// Whose a live pid is that Windows refuses to open for this user (an elevated process, to a tman that is not): judged by its creation
    /// time in the system's own process table, which anyone may read. Refused used to mean "not ours", so a sweep by a tman that was not
    /// elevated ended elevated runs that were alive, and took a waiting one out of its queue (bt-e2e's backend on beagle-ab2, 2026-12-22).
    /// A table that cannot be read proves nothing, and a process nothing is known of is never called dead.
    /// </summary>
    /// <param name="recordedStartUtc">Null when the caller has no start to compare: the pid is then taken to be its own.</param>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    static ProcessIdentity WithoutOpening(int pid, DateTime? recordedStartUtc)
    {
        if (!TreeStats.TryWindowsStart(pid, out var started)) return ProcessIdentity.Mine;
        if (started is not { } at) return ProcessIdentity.Gone;
        return recordedStartUtc is not { } recorded || MatchesWallClock(at, recorded) ? ProcessIdentity.Mine : ProcessIdentity.NotMine;
    }

    /// <summary>
    /// Makes the object hold its own handle, which every later call on it then goes through. False
    /// when the process has exited: OpenProcess found it gone, or found its exit code already set.
    /// A handle this user may not have throws <see cref="Win32Exception"/>: <see cref="WithoutOpening"/> then says whose it is.
    /// </summary>
    static bool Pin(Process p)
    {
        try { _ = p.SafeHandle; return true; }
        catch (InvalidOperationException) { return false; }
    }

    /// <summary>Windows and macOS, and Linux records from before tman recorded start ticks.</summary>
    static ProcessIdentity ByWallClock(Process p, DateTime recordedStartUtc)
    {
        if (p.HasExited) return ProcessIdentity.Gone;
        DateTime started;
        // a process that exits between HasExited and StartTime throws "the process has exited" (macOS CI: `tman kill` died on it in
        // KillFlagsTests). It is gone, which is what the check above would have said a moment later
        try { started = p.StartTime; }
        catch (InvalidOperationException) { return ProcessIdentity.Gone; }
        return MatchesWallClock(started.ToUniversalTime(), recordedStartUtc)
            ? ProcessIdentity.Mine
            : ProcessIdentity.NotMine;
    }

    /// <summary>True when the pid still names the recorded process and Windows does not let this user open it, so nothing here can end it: it runs elevated.</summary>
    internal static bool IsMineButClosed(int pid, DateTime? recordedStartUtc, long? recordedStartTicks)
    {
        using var mine = OpenIfMine(pid, recordedStartUtc, recordedStartTicks, out var identity);
        return mine is null && identity == ProcessIdentity.Mine;
    }

    /// <summary>
    /// Kills the recorded process's tree, if the pid still names it. False when part of the tree
    /// could not be killed; each such failure is written to stderr. A pid that no longer names the
    /// recorded process is left alone, and said so when it now names someone else's.
    /// </summary>
    public static bool KillTree(int pid, DateTime? recordedStartUtc, long? recordedStartTicks)
    {
        using var mine = OpenIfMine(pid, recordedStartUtc, recordedStartTicks, out var identity);
        if (mine is not null) return KillTree(mine);
        if (identity == ProcessIdentity.Mine)
        {
            Console.Error.WriteLine($"tman: pid {pid} is the recorded run, and Windows does not let this user end it (it runs elevated); end it from an elevated shell");
            return false;
        }
        if (identity == ProcessIdentity.NotMine)
            Console.Error.WriteLine($"tman: pid {pid} no longer names the recorded run; not killing it");
        return true;
    }

    /// <summary>
    /// Kills <paramref name="p"/> and its descendants through the object the caller already holds.
    /// A tree already gone is not a failure. A caller inside the tree is a tman defect, so the
    /// runtime's refusal of that propagates.
    /// </summary>
    public static bool KillTree(Process p)
    {
        try
        {
            p.Kill(entireProcessTree: true);
            return true;
        }
        catch (AggregateException e)
        {
            foreach (var inner in e.InnerExceptions)
                Console.Error.WriteLine($"tman: could not kill part of pid {p.Id}'s tree: {inner.Message}");
            return false;
        }
    }

    /// <summary>
    /// What a Linux stat line settles on its own: a zombie is gone, and recorded ticks either match
    /// or name another process. Null when there are no recorded ticks — a legacy record, left to the
    /// wall clock.
    /// </summary>
    internal static ProcessIdentity? VerdictFromStat(ProcStat stat, long? recordedStartTicks)
    {
        if (stat.State == Zombie) return ProcessIdentity.Gone;
        if (recordedStartTicks is not { } recorded) return null;
        var actual = stat.StartTicks ?? throw new InvalidDataException("/proc stat line has no starttime field");
        return actual == recorded ? ProcessIdentity.Mine : ProcessIdentity.NotMine;
    }

    internal static bool MatchesWallClock(DateTime actualUtc, DateTime recordedUtc) =>
        (actualUtc - recordedUtc).Duration() < WallClockTolerance;

    /// <summary>ESRCH: the process went away while its /proc entry was being read.</summary>
    const int NoSuchProcess = 3;

    /// <summary>
    /// The verdict an exception raised while inspecting a pid carries, or null when it carries none
    /// and must propagate. Only failures the runtime documents for a missing or foreign process map.
    /// </summary>
    internal static ProcessIdentity? VerdictFor(Exception e) => e switch
    {
        // GetProcessById: no process holds the pid
        ArgumentException => ProcessIdentity.Gone,
        // Linux/macOS: the start time is unreadable — another user's process, hidepid, or another pid namespace. (Windows, a
        // process this user may not open: WithoutOpening has answered before this)
        Win32Exception => ProcessIdentity.NotMine,
        // /proc/<pid>: the entry is gone, or went while it was read
        FileNotFoundException or DirectoryNotFoundException => ProcessIdentity.Gone,
        IOException { HResult: NoSuchProcess } when OperatingSystem.IsLinux() => ProcessIdentity.Gone,
        // /proc/<pid>: readable only by its owner
        UnauthorizedAccessException => ProcessIdentity.NotMine,
        _ => null,
    };

    /// <summary>
    /// The start tman records for a process it spawned: the wall clock everywhere, plus on Linux the
    /// boot-relative ticks <see cref="Identify"/> compares there. Throws when the process is gone.
    /// </summary>
    public static (DateTime Utc, long? Ticks) StartStamp(Process p)
    {
        long? ticks = OperatingSystem.IsLinux()
            ? ReadStat(p.Id).StartTicks ?? throw new InvalidDataException($"/proc/{p.Id}/stat has no starttime field")
            : null;
        return (p.StartTime.ToUniversalTime(), ticks);
    }

    /// <summary>
    /// The process that started this tman, with its start stamp: the owner a `tman hold --wait` lasts
    /// for when no `--pid` names one. Null when it cannot be read, or when the pid now names a process
    /// that started after this one — the parent exited and Windows handed its pid out again.
    /// </summary>
    public static (int Pid, DateTime Utc, long? Ticks)? Parent()
    {
        try
        {
            int? ppid = OperatingSystem.IsLinux() ? ReadStat(Environment.ProcessId).Ppid
                : OperatingSystem.IsWindows() ? TreeStats.WindowsParentPid(Environment.ProcessId)
                : getppid();
            if (ppid is not { } pid || pid <= 1) return null;
            var stamp = Start(pid);
            if (stamp is not { } s || s.Utc > OwnStart().Utc + WallClockTolerance) return null;
            return (pid, s.Utc, s.Ticks);
        }
        catch (Exception e) when (e is IOException or InvalidDataException or Win32Exception or InvalidOperationException
                                     or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    /// <summary>The start stamp of <paramref name="pid"/>, or null when no such process can be read.</summary>
    public static (DateTime Utc, long? Ticks)? Start(int pid)
    {
        if (pid <= 0) return null;
        try
        {
            using var p = Process.GetProcessById(pid);
            return StartStamp(p);
        }
        catch (Exception e) when (e is IOException or InvalidDataException or Win32Exception or InvalidOperationException
                                     or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    [System.Runtime.InteropServices.DllImport("libc")]
    static extern int getppid();

    /// <summary>This tman's own start stamp. Its own process is always readable, so this never falls back.</summary>
    public static (DateTime Utc, long? Ticks) OwnStart()
    {
        using var self = Process.GetCurrentProcess();
        return StartStamp(self);
    }

    /// <summary>The parent of <paramref name="pid"/>, on Linux; null elsewhere, and for a process that is gone.</summary>
    internal static int? ParentOf(int pid)
    {
        if (!OperatingSystem.IsLinux()) return null;
        try { return ParentIn(ReadStat(pid)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { return null; }
    }

    /// <summary>
    /// The parent a stat line names, or null when its process is gone: for one that is being collected at this moment the kernel still gives a
    /// line, with parent 0 (1108 of 731,028 reads of short processes, each ended, each gone when asked again). A live one has 0 only as the
    /// first process there is, or when its parent is outside this container.
    /// </summary>
    internal static int? ParentIn(ProcStat stat) => stat is { Ppid: 0, State: 'Z' or 'X' } ? null : stat.Ppid;

    /// <summary>Linux: whether <paramref name="pid"/> is gone, or has ended and only waits for its parent to collect it.</summary>
    internal static bool HasEnded(int pid)
    {
        try { return ReadStat(pid).State is 'Z' or 'X'; }
        catch (Exception e) when (VerdictFor(e) is ProcessIdentity.Gone) { return true; }
    }

    static ProcStat ReadStat(int pid) =>
        TreeStats.TryParseStat(File.ReadAllText($"/proc/{pid}/stat"), out var stat)
            ? stat
            : throw new InvalidDataException($"/proc/{pid}/stat is not a stat line");

    /// <summary>
    /// Linux: the kernel's name for the pipe behind each stream, `pipe:[inode]` — the link text
    /// /proc/&lt;pid&gt;/fd shows in every process holding either end of it.
    /// </summary>
    public static string[] PipeIds(params Stream[] streams) =>
        streams.Select(stream =>
        {
            var fd = stream is System.IO.Pipes.PipeStream pipe
                ? pipe.SafePipeHandle.DangerousGetHandle()
                : throw new InvalidOperationException($"redirected output is a {stream.GetType().Name}, not a pipe");
            return new FileInfo($"/proc/self/fd/{fd}").LinkTarget
                   ?? throw new InvalidDataException($"/proc/self/fd/{fd} is not a link");
        }).ToArray();

    /// <summary>
    /// Linux: every other process holding one of <paramref name="pipeIds"/> open. Only tman holds
    /// the read ends, so the rest are writers — the root's tree, and whatever left it while keeping
    /// its stdout. A process this user may not inspect is not one tman started, and is skipped.
    /// </summary>
    public static List<int> PipeHolders(string[] pipeIds)
    {
        var holders = new List<int>();
        foreach (var dir in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(dir), out var pid) || pid == Environment.ProcessId) continue;
            string[] fds;
            try { fds = Directory.GetFileSystemEntries(Path.Combine(dir, "fd")); }
            catch (Exception e) when (VerdictFor(e) is not null) { continue; }
            if (fds.Any(fd => pipeIds.Contains(LinkTargetOrNull(fd)))) holders.Add(pid);
        }
        return holders;
    }

    /// <summary>A /proc fd link's target, or null for one closed or exited since it was listed.</summary>
    static string? LinkTargetOrNull(string fdLink)
    {
        try { return new FileInfo(fdLink).LinkTarget; }
        catch (Exception e) when (VerdictFor(e) is not null) { return null; }
    }
}
