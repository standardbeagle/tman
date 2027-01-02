using System.Globalization;

namespace Tman;

/// <summary>
/// What the runs here lose because other work has the CPUs (docs/design/scheduling.md §24): the share of its time in which a run had a thread
/// ready and none of the CPUs free, from the kernel's <c>cpu.pressure</c> of the groups its processes sit in. A run held at a limit of its own
/// (<c>cpu.stat</c>, nr_throttled) is left out: it waits for its limit, not for the others. The machine's own run queue cannot tell the two apart.
/// </summary>
public sealed class LostTime
{
    /// <summary>One look at a group: time some thread of it waited, time it worked, and how many of its periods ended at its limit.</summary>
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

    /// <summary>
    /// Takes one look and says the share lost over the last half minute, each run weighted by the cores it used; 0 where no run is at work, null
    /// until there are two looks to compare.
    /// </summary>
    internal double? See(IEnumerable<RunRecord> live, double atSeconds, DateTime now)
    {
        var runs = live.Where(r => r.AdmittedUtc is not null && !r.IsFinished && !r.Hold && r.ParentId is null && r.Pid > 0).ToList();
        if (now - _found >= FindEvery || runs.Any(r => !_groups.ContainsKey(r.Id)))
        {
            _groups = Pause.GroupsOf(runs);
            _found = now;
        }
        return Add(atSeconds, _groups.Values.SelectMany(g => g).Distinct(StringComparer.Ordinal)
            .Select(g => (g, Read(g))).Where(x => x.Item2 is not null).ToDictionary(x => x.g, x => x.Item2!.Value, StringComparer.Ordinal));
    }

    internal double? Add(double atSeconds, Dictionary<string, Count> counts)
    {
        _looks.Enqueue((atSeconds, counts));
        while (_looks.Count > 2 && atSeconds - _looks.ElementAt(1).At >= Window.TotalSeconds) _looks.Dequeue();
        return _looks.Count < 2 ? null : Share(_looks.Peek(), _looks.Last());
    }

    static double Share((double At, Dictionary<string, Count> Counts) from, (double At, Dictionary<string, Count> Counts) to)
    {
        double lost = 0, used = 0;
        var usec = (to.At - from.At) * 1e6;
        foreach (var (group, b) in to.Counts)
        {
            if (usec <= 0 || !from.Counts.TryGetValue(group, out var a)) continue;
            var (cores, periods) = ((b.UsedUsec - a.UsedUsec) / usec, b.Periods - a.Periods);
            if (cores < AtWork || periods > 0 && b.Throttled - a.Throttled >= AtItsLimit * periods) continue;
            (lost, used) = (lost + cores * Math.Clamp((b.WaitedUsec - a.WaitedUsec) / usec, 0, 1), used + cores);
        }
        return used > 0 ? lost / used : 0;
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
        var some = pressure.Split('\n').FirstOrDefault(l => l.StartsWith("some ", StringComparison.Ordinal)) ?? throw new FormatException("no pressure");
        return new Count(long.Parse(some[(some.LastIndexOf('=') + 1)..], CultureInfo.InvariantCulture), Of("usage_usec"), Of("nr_periods"), Of("nr_throttled"));
    }
}
