namespace Tman;

/// <summary>
/// Whether a run that prints nothing is alive, decided from the samples of its process tree. One per run, asked once a tick.
/// Any one of these is progress:
/// <list type="bullet">
/// <item>the tree used at least <see cref="CoresFloor"/> of a core, or moved at least <see cref="IoBytesPerSecondFloor"/>, over a
/// <see cref="Span"/>;</item>
/// <item>a process ended or left the tree: there are fewer, or a counter fell, because one that nobody has waited for yet takes its share of
/// the sums with it. The count is needed beside the sums: a parent that waits for its child takes the child's counters over;</item>
/// <item>some process sits in <c>D</c>, where the kernel is servicing an io request on its behalf (Linux only).</item>
/// </list>
/// <para>
/// The counters are held to a floor because an idle runtime is not still. A hung .NET test host, measured on Linux with its runner over three
/// minutes, used a jiffy about every six seconds from its timers (0.2% of a core) and moved 22 to 66 bytes about every nine (3 bytes a
/// second), so "the counter moved" kept a hung suite alive for good. Both floors are about five times that. The rise is summed over a span,
/// because one jiffy in a one-second tick already is 1% of a core.
/// </para>
/// <para>
/// The <c>D</c> clause is level-triggered: the state alone suffices, every tick, forever. So a process wedged permanently in <c>D</c> (a dead
/// NFS server, a failing disk) is a genuine hang that <c>--stall</c> can never kill, and <c>--max-time</c> is the only bound on it.
/// </para>
/// <para>
/// <c>S</c> is deliberately not a signal: `sleep 120` and a socket parked in recv() are both <c>S</c>, so reading it as activity would retire
/// stall detection rather than sharpen it. <c>R</c> needs no clause of its own: a runnable process moves the cpu counter.
/// </para>
/// </summary>
internal sealed class TreeActivity(TimeSpan? stall)
{
    /// <summary>Share of one core a silent tree has to use to count as working.</summary>
    internal const double CoresFloor = 0.01;
    /// <summary>Bytes a second a silent tree has to move to count as working.</summary>
    internal const double IoBytesPerSecondFloor = 16;
    static readonly TimeSpan LongestSpan = TimeSpan.FromMinutes(1);

    double _elapsed;
    long _jiffies, _ioBytes;

    /// <summary>What the floors are measured over: a minute, or half of a shorter stall window, so a tree at the floor is seen in time.</summary>
    internal TimeSpan Span { get; } = stall / 2 is { } half && half < LongestSpan ? half : LongestSpan;

    /// <summary>Takes the sample <paramref name="now"/>, <paramref name="seconds"/> after <paramref name="prev"/>; true when it shows progress.</summary>
    internal bool Observe(TreeSample prev, TreeSample now, double seconds)
    {
        _elapsed += seconds;
        _jiffies += Math.Max(0, now.CpuJiffies - prev.CpuJiffies);
        _ioBytes += Math.Max(0, now.IoBytes - prev.IoBytes);

        var progressed = now.Procs < prev.Procs || now.CpuJiffies < prev.CpuJiffies || now.IoBytes < prev.IoBytes
            || TreeStats.InKernelIoWait(now)
            || _jiffies >= Math.Max(1, CoresFloor * Runner.JiffiesPerSecond * Span.TotalSeconds)
            || _ioBytes >= Math.Max(1, IoBytesPerSecondFloor * Span.TotalSeconds);
        if (progressed || _elapsed >= Span.TotalSeconds) (_elapsed, _jiffies, _ioBytes) = (0, 0, 0);
        return progressed;
    }
}
