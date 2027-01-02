using System.Globalization;

namespace Tman;

/// <summary>
/// What the runs here lose because other work has the CPUs (docs/design/scheduling.md §24): the share of its time in which a run had threads ready and
/// none of them running, from the kernel's <c>cpu.pressure</c> ("full") of the groups its processes sit in. The median over the runs, each counted
/// once: a run with far more threads than cores waits on any busy machine, and is no witness for the others (build3, 2027-01-01: two browsers
/// of 2.4 cores each read as a machine that lost 60%, while the other runs lost 3 to 15%). A run held at a limit of its own (<c>cpu.stat</c>,
/// nr_throttled) is left out, and so is one that yields (<see cref="Yielding"/>): it is there to wait.
/// </summary>
public sealed class LostTime
{
    /// <summary>The median share lost, and of how many runs.</summary>
    internal readonly record struct Loss(double Share, int Runs);

    /// <summary>One look at a run: time it stood still for want of a CPU, time it worked, and how many of its periods ended at its limit.</summary>
    internal readonly record struct Count(long WaitedUsec, long UsedUsec, long Periods, long Throttled);

    /// <summary>From this share of its periods on, a run is at a limit of its own.</summary>
    internal const double AtItsLimit = 0.5;
    /// <summary>Under this many cores a run is at no work that could be slowed.</summary>
    internal const double AtWork = 0.05;
    /// <summary>How long a look counts: the mean over this much decides.</summary>
    internal static readonly TimeSpan Window = TimeSpan.FromSeconds(30);
    static readonly TimeSpan FindEvery = TimeSpan.FromMinutes(1);

    readonly Queue<(double At, Dictionary<string, Count> Counts)> _looks = new();
    Dictionary<string, HashSet<string>> _groups = new(StringComparer.Ordinal);
    DateTime _found;

    /// <summary>The share of its time each yielding run stood still over the last half minute, however little it works; one at a limit of its own is not in it. Null
    /// until there are two looks to compare.</summary>
    internal Dictionary<string, double>? Stood { get; private set; }

    /// <summary>
    /// Takes one look and says what the median run lost over the last half minute; nothing lost by no runs where none is at work, null until there
    /// are two looks to compare.
    /// </summary>
    internal Loss? See(IEnumerable<RunRecord> live, double atSeconds, DateTime now)
    {
        var runs = live.Where(r => r.AdmittedUtc is not null && !r.IsFinished && !r.Hold && r.ParentId is null && r.Pid > 0).ToList();
        if (now - _found >= FindEvery || runs.Any(r => !_groups.ContainsKey(r.Id)))
        {
            _groups = Pause.GroupsOf(runs);
            _found = now;
        }
        var counts = new Dictionary<string, Count>(StringComparer.Ordinal);
        foreach (var r in runs)
            if (_groups.GetValueOrDefault(r.Id) is { } groups && Main(groups) is { } count) counts[r.Id] = count;
        return Add(atSeconds, counts, [.. runs.Where(r => r.Yields == true).Select(r => r.Id)]);
    }

    /// <summary>A run that sits in several groups is judged by the one that worked most.</summary>
    static Count? Main(IEnumerable<string> groups) =>
        groups.Select(Read).Where(c => c is not null).OrderByDescending(c => c!.Value.UsedUsec).FirstOrDefault();

    internal Loss? Add(double atSeconds, Dictionary<string, Count> counts, HashSet<string>? yielding = null)
    {
        _looks.Enqueue((atSeconds, counts));
        while (_looks.Count > 2 && atSeconds - _looks.ElementAt(1).At >= Window.TotalSeconds) _looks.Dequeue();
        Stood = null;
        return _looks.Count < 2 ? null : Share(_looks.Peek(), _looks.Last(), yielding ?? []);
    }

    Loss Share((double At, Dictionary<string, Count> Counts) from, (double At, Dictionary<string, Count> Counts) to, HashSet<string> yielding)
    {
        var stood = new Dictionary<string, double>(StringComparer.Ordinal);
        var lost = new List<double>();
        var usec = (to.At - from.At) * 1e6;
        foreach (var (run, b) in to.Counts)
        {
            if (usec <= 0 || !from.Counts.TryGetValue(run, out var a)) continue;
            var (cores, periods) = ((b.UsedUsec - a.UsedUsec) / usec, b.Periods - a.Periods);
            if (periods > 0 && b.Throttled - a.Throttled >= AtItsLimit * periods) continue;
            var share = Math.Clamp((b.WaitedUsec - a.WaitedUsec) / usec, 0, 1);
            if (yielding.Contains(run)) stood[run] = share;
            else if (cores >= AtWork) lost.Add(share);
        }
        Stood = stood;
        if (lost.Count == 0) return new Loss(0, 0);
        lost.Sort();
        var mid = lost.Count / 2;
        return new Loss(lost.Count % 2 == 1 ? lost[mid] : (lost[mid - 1] + lost[mid]) / 2, lost.Count);
    }

    static Count? Read(string group)
    {
        try { return Parse(File.ReadAllText($"{Pause.CgroupRoot}{group}/cpu.stat"), File.ReadAllText($"{Pause.CgroupRoot}{group}/cpu.pressure")); }
        // the run ended, or this kernel keeps no such account
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException) { return null; }
    }

    internal static Count Parse(string stat, string pressure)
    {
        long Of(string name) => stat.Split('\n').Select(l => l.Split(' ')).FirstOrDefault(w => w.Length == 2 && w[0] == name) is { } w
            ? long.Parse(w[1], CultureInfo.InvariantCulture) : 0;
        var full = pressure.Split('\n').FirstOrDefault(l => l.StartsWith("full ", StringComparison.Ordinal)) ?? throw new FormatException("no pressure");
        return new Count(long.Parse(full[(full.LastIndexOf('=') + 1)..], CultureInfo.InvariantCulture), Of("usage_usec"), Of("nr_periods"), Of("nr_throttled"));
    }
}
