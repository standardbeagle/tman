namespace Tman;

/// <summary>
/// A nested run that needs a slot its parent lacks (docs/design/scheduling.md §8, D5). It books that slot itself and waits for it while the
/// parent keeps its booking. That is safe while the parent holds no slot: every holder of a slot was admitted in all its queues at once and
/// waits for nothing. A parent that holds a slot would hold it while its child waits, and two such parents holding slots A and B, each with
/// a child waiting for the other's, wait for ever. So that wait is refused: no slot holder waits, and no circular wait can form.
/// Model: tests/Statewalk/models/nested-slot.kdl.
/// </summary>
static class NestedSlot
{
    /// <summary>
    /// The queues whose slot <paramref name="parent"/> holds: its main queue when it booked slots there (an agent hold, `tman hold --queue
    /// agents --slots 1`, books its slot so, with no also-queue), and each also-queue.
    /// </summary>
    internal static IReadOnlyList<string> HeldBy(RunRecord? parent)
    {
        if (parent is null) return [];
        var held = new List<string>();
        if (parent.AdmittedSlots is > 0 && parent.Queue is { } main) held.Add(main);
        foreach (var a in parent.AlsoQueues ?? []) if (!held.Contains(a.Name)) held.Add(a.Name);
        return held;
    }

    /// <summary>The refusal for a nested run whose parent holds a slot and that needs <paramref name="missing"/>; null when it may wait.</summary>
    internal static KnownError? Refusal(RunRecord? parent, IReadOnlyList<AlsoQueue> missing, string prefix = "") =>
        Refusal(parent, HeldBy(parent).Select(h => prefix + h).ToList(), missing, prefix);

    /// <summary>
    /// The refusal for a run that needs <paramref name="missing"/> while the runs it is part of hold <paramref name="held"/> (Nesting.HeldAlong:
    /// its parent's slots and those of what that parent is part of); null when nothing is held or nothing is missing. <paramref name="prefix"/>
    /// marks a parent read from another surface (Nesting.PeerPrefix); <paramref name="held"/> carries its own prefixes.
    /// </summary>
    internal static KnownError? Refusal(RunRecord? parent, IReadOnlyList<string> held, IReadOnlyList<AlsoQueue> missing, string prefix = "")
    {
        if (parent is null || held.Count == 0 || missing.Count == 0) return null;
        var lacks = string.Join(", ", missing.Select(m => $"'{m.Name}'"));
        var has = string.Join(", ", held.Select(h => $"'{h}'"));
        return new KnownError(
            $"nested-needs-slot: this run is part of run {prefix}{parent.Id}, which holds a slot of {has} but none of {lacks}; a nested run may not " +
            "wait for a slot while its parent holds one, or two such parents could wait on each other for ever",
            [
                $"Have the parent book {lacks} too (--also-queue on the parent, or its alias's also-queue), so this run inherits it.",
                "Or run this one as a run of its own, outside its parent's booking: env -u TMAN_RUN_ID tman run ...",
            ],
            Runner.ExitRefused);
    }
}
