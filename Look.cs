namespace Tman;

/// <summary>
/// One look at the runs: what a line's readers ask the system over and over is asked once until it is disposed. A place in line, a start
/// estimate and a charge each ask about every run ahead of or beside them, for every waiter, so a look cost the line's square in reads: with 70
/// runs waiting one `tman queue --json` opened ten holds' side files 5,640 times and the machine config 1,464 times, and took 1.0 s (2026-12-31).
/// On this thread, with no await within it. A look within a look is part of the outer one. Only what reads the line uses its answers: what ends
/// a run, or waits for one to end, asks <see cref="Reaper.RunnerAlive"/>, which asks now.
/// </summary>
internal sealed class Look : IDisposable
{
    [ThreadStatic] static Look? t_open;

    readonly Dictionary<string, bool> _lives = new(StringComparer.Ordinal);
    readonly Dictionary<string, RunRecord?> _sides = new(StringComparer.Ordinal);
    IReadOnlyList<RunRecord>? _runs;
    IDisposable? _priority;

    Look() { }

    /// <summary>Opens a look, to be disposed; null, which `using` takes, within one that is open.</summary>
    /// <param name="runs">The live records this look goes by, for a report, which changes none of them; a pass that admits leaves it out.</param>
    internal static Look? Open(IReadOnlyList<RunRecord>? runs = null)
    {
        if (t_open is not null) return null;
        t_open = new Look { _runs = runs };
        t_open._priority = Admission.KeepPriority();
        return t_open;
    }

    public void Dispose()
    {
        t_open = null;
        _priority?.Dispose();
    }

    /// <summary>The live records the open look goes by; read now where it was given none, and outside a look.</summary>
    internal static IReadOnlyList<RunRecord> Runs() => t_open?._runs ?? Store.LoadLive();

    /// <summary>Whether the run's own tman lives, as this look first saw it; asked now outside a look.</summary>
    internal static bool Alive(RunRecord r) => Once(t_open?._lives, r.Id, () => Reaper.RunnerAlive(r));

    /// <summary>What <paramref name="read"/> says of a hold's side file, as this look first read it; read now outside a look.</summary>
    internal static RunRecord? Side(string id, Func<RunRecord?> read) => Once(t_open?._sides, id, read);

    /// <summary>This look wrote or removed the side file: its next reader reads it.</summary>
    internal static void SideChanged(string id) => t_open?._sides.Remove(id);

    static T Once<T>(Dictionary<string, T>? seen, string id, Func<T> ask)
    {
        if (seen is null) return ask();
        if (!seen.TryGetValue(id, out var answer)) seen[id] = answer = ask();
        return answer;
    }
}
