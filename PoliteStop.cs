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
    /// such a one no longer hears Ctrl+C; so there it is for services (<see cref="Program.GatedRun"/> names theirs) and for runs that name a
    /// grace, and any other is killed at once.
    /// </summary>
    internal static TimeSpan GraceOf(RunRecord r) => r.Caps.StopGrace ?? (OperatingSystem.IsWindows() ? TimeSpan.Zero : DefaultGrace);

    /// <summary>Whether a process of the run that was asked to end still lives: its first one may have left at once and left the others to save.</summary>
    internal static bool AnyLives(RunRecord r) => r.StopAsked?.Any(p => p.Lives) == true;

    /// <summary>Kills what still lives of the processes that were asked. False when part of it could not be killed, which is said on stderr.</summary>
    internal static bool KillAsked(RunRecord? r)
    {
        var all = true;
        foreach (var p in r?.StopAsked ?? []) if (p.Lives) all &= ProcUtil.KillTree(p.Pid, p.StartUtc, p.StartTicks);
        return all;
    }

    /// <summary>
    /// How a stop went whose own tman died before it could say so, for whoever finishes the record: <paramref name="killed"/> when something
    /// of the run was still there to kill.
    /// </summary>
    internal static void EndFor(RunRecord r, bool killed)
    {
        if (r.StopAskedUtc is not null) r.StopOutcome ??= killed || Store.KillsNow(r.Id) ? "killed" : "ended";
        r.StopAsked = null;
    }

    /// <summary>
    /// The processes of one stop. Every process is asked and not only the root: a shell between tman and the program dies of the signal and
    /// passes nothing on, and then the program is nobody's child and only this names it. So they are in the record (<paramref name="save"/>)
    /// before the first is asked, for whoever has to end the run should this tman die. What a tman inside the tree runs is left to that tman,
    /// which asks it with that run's own grace: a program told twice may take the second for "at once".
    /// </summary>
    internal sealed class Asking(Process root, RunRecord record, Action save)
    {
        readonly List<AskedProcess> _living = [];
        bool _asked;

        /// <summary>The command could not be asked (Windows: no console to send Ctrl+Break through), and still runs.</summary>
        internal bool Refused { get; private set; }

        internal bool Over { get { _living.RemoveAll(p => !p.Lives); return _living.Count == 0; } }
        internal IEnumerable<int> Living => _living.Select(p => p.Pid);

        /// <summary>
        /// The first look finds the tree and asks it. The later ones find what it has started since, which is waited for and goes with the rest
        /// after the grace, but is not asked: it may be the very program that saves (<c>trap 'pg_dump … ; exit' TERM</c>). A process whose parent
        /// left before a look saw it is missed.
        /// </summary>
        internal void Look()
        {
            _living.RemoveAll(p => !p.Lives);
            // again until a walk finds nothing new, so that nothing slow lies between the last walk and the signals
            for (var walks = 0; walks < 5; walks++)
            {
                var known = Living.ToHashSet();
                var found = TreeStats.TreePids(_asked || known.Count > 0 ? known : [root.Id]).Where(pid => !known.Contains(pid))
                    .Select(pid => ProcUtil.Start(pid) is { } at ? new AskedProcess(pid, at.Utc, at.Ticks) : null)
                    .OfType<AskedProcess>().Where(p => p.Lives).ToList();
                if (found.Count == 0) break;
                _living.AddRange(found);
                record.StopAsked = [.. _living];
                save();
            }
            if (_asked) return;
            _asked = true;
            if (OperatingSystem.IsWindows())
            {
                // it goes to the whole group
                if (!GenerateConsoleCtrlEvent(CtrlBreak, (uint)root.Id)) { Refused = true; _living.Clear(); }
                return;
            }
            var others = OfOtherTmans(Living.ToHashSet());
            foreach (var p in _living)
                if (!others.Contains(p.Pid) && p.Lives) _ = kill(p.Pid, SigTerm);
        }

        static HashSet<int> OfOtherTmans(HashSet<int> tree)
        {
            try
            {
                return Store.LoadLive()
                    .Where(r => r is { State: RunState.Running, StopGraceSeconds: not null } && r.RunnerPid != Environment.ProcessId && tree.Contains(r.RunnerPid)
                        && Reaper.RunnerAlive(r))
                    .SelectMany(r => TreeStats.TreePids([r.RunnerPid]).Where(pid => pid != r.RunnerPid)).ToHashSet();
            }
            // a store that cannot be read names no other tman; the stop goes on
            catch (Exception e) when (e is KnownError or IOException or UnauthorizedAccessException) { return []; }
        }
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

/// <summary>A process that was asked to end, and the start that tells it from a later one with its pid.</summary>
public sealed record AskedProcess(int Pid, DateTime StartUtc, long? StartTicks)
{
    internal bool Lives => ProcUtil.Identify(Pid, StartUtc, StartTicks) == ProcessIdentity.Mine;
}
