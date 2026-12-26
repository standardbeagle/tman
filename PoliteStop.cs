using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Tman;

/// <summary>
/// Asking a command to end before it is killed: SIGTERM to its tree (Windows: Ctrl+Break to its process group), <c>stop-grace</c> for it to
/// save and leave, then the kill as before. The run's own tman does it, in one place (<see cref="Runner.Supervise"/>), for a kill request,
/// max-time, stall and a stop signal to tman itself. A run that is over its memory is killed at once: it has no room to be polite in.
/// </summary>
static class PoliteStop
{
    internal static readonly TimeSpan DefaultGrace = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How long whoever asked a run's tman to end it waits past the grace: that tman looks once a second, and the end of the output is read
    /// after the kill. Past it the asker kills the tree itself.
    /// </summary>
    internal static readonly TimeSpan AskerSlack = TimeSpan.FromSeconds(5);

    /// <summary>
    /// The run's grace. On Windows a command can only be asked when it was started in a process group of its own, and everything started below
    /// such a one no longer hears Ctrl+C; so there it is for services and for runs that name a grace, and any other is killed at once.
    /// </summary>
    internal static TimeSpan GraceOf(RunRecord r) =>
        r.Caps.StopGrace ?? (OperatingSystem.IsWindows() && !r.Service ? TimeSpan.Zero : DefaultGrace);

    /// <summary>A process that was asked, and the start that tells it from a later one with its pid.</summary>
    internal readonly record struct Asked(int Pid, DateTime StartUtc, long? StartTicks)
    {
        internal bool Lives => ProcUtil.Identify(Pid, StartUtc, StartTicks) == ProcessIdentity.Mine;
    }

    /// <summary>
    /// Asks <paramref name="root"/>'s tree to end and returns who is waited for; empty when nobody could be asked. Every process is asked and
    /// not the root alone: a shell dies of SIGTERM and passes nothing on, so the program under it would never hear of it. What a tman inside
    /// the tree runs is left to that tman, which asks it with that run's own grace: a program told twice may take the second for "at once".
    /// </summary>
    internal static List<Asked> Ask(Process root)
    {
        var tree = new List<Asked>();
        foreach (var pid in TreeStats.TreePids(root.Id))
            if (ProcUtil.Start(pid) is { } at) tree.Add(new Asked(pid, at.Utc, at.Ticks));
        if (OperatingSystem.IsWindows()) return GenerateConsoleCtrlEvent(CtrlBreak, (uint)root.Id) ? tree : [];
        var pids = tree.Select(p => p.Pid).ToHashSet();
        var others = Store.LoadLive()
            .Where(r => r is { State: RunState.Running, StopGraceSeconds: not null } && r.RunnerPid != Environment.ProcessId && pids.Contains(r.RunnerPid))
            .SelectMany(r => TreeStats.TreePids(r.RunnerPid).Skip(1)).ToHashSet();
        foreach (var p in tree)
            if (!others.Contains(p.Pid) && p.Lives) _ = kill(p.Pid, SigTerm);
        return tree;
    }

    const int SigTerm = 15;
    const uint CtrlBreak = 1;

    [DllImport("libc", SetLastError = true)]
    static extern int kill(int pid, int signal);

    [SupportedOSPlatform("windows")]
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GenerateConsoleCtrlEvent(uint ctrlEvent, uint processGroup);
}
