namespace Tman;

/// <summary>
/// A nested run (one started inside a tman run, or the work of a hold) books nothing of its own: it runs on what its parent holds, inside the
/// parent's limits. One that asks for more than that is told so as it starts, since it will get less than it asked and nothing says it waits.
/// </summary>
static class NestedAsk
{
    /// <summary>How many parents up a nested run looks for the one that booked: a run nested in a nested run books nothing either.</summary>
    const int Depth = 8;

    /// <summary>
    /// The run of <paramref name="parent"/>'s chain that holds a booking: the parent itself, or the first of its own parents that booked.
    /// Null when none of them is known or booked anything.
    /// </summary>
    internal static RunRecord? BookedAncestor(RunRecord? parent, Func<string, RunRecord?> load)
    {
        for (var i = 0; parent is not null && i < Depth; i++)
        {
            if (parent.AdmittedCores is not null || parent.AdmittedMemMb is not null) return parent;
            parent = parent.ParentId is { Length: > 0 } up ? load(up) : null;
        }
        return null;
    }

    /// <summary>
    /// The warning for a nested run that asked for <paramref name="cores"/> / <paramref name="memMb"/> (null: not asked), when either is more than
    /// <paramref name="holder"/> holds; null when it fits or nothing is known of the holder.
    /// </summary>
    internal static string? Warning(RunRecord? holder, double? cores, long? memMb)
    {
        if (holder is null) return null;
        var over = new List<string>();
        if (cores is { } c && holder.AdmittedCores is { } hc && c > hc + 1e-9) over.Add($"{c:0.#} cores (it holds {hc:0.#})");
        if (memMb is { } m && holder.AdmittedMemMb is { } hm && m > hm) over.Add($"{Canon.Mem(m)} (it holds {Canon.Mem(hm)})");
        if (over.Count == 0) return null;
        return $"tman: this run is part of run {holder.Id} and asks for {string.Join(" and ", over)}: a nested run books nothing of its own and runs " +
            "within what its parent holds, so it gets no more than that. Ask the parent for more, or this run for less.";
    }
}
