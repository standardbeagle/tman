using Tman;

namespace Tman.Replay;

/// <summary>
/// How long the runs of one window waited, by the starts a replay gave them. A wait ends at the start; for a run that left the line without
/// one (cancelled while it waited), at the moment it left; for a run still waiting, at the end of the window. A run that left never
/// counts as one that started, nor as waiting on to the end of the window.
/// </summary>
sealed class MomentWaits(IEnumerable<RunRecord> recorded, IReadOnlyDictionary<string, DateTime> ended, DateTime from, DateTime to)
{
    readonly List<RunRecord> _runs = [.. recorded.Where(r => !r.HeldRunning && !(r.AdmittedUtc < from))];

    /// <summary>
    /// The runs of <c>who</c> under two rules. <c>Shifts</c>: start under the new rule minus start under the old, in minutes, ascending, only for
    /// runs that started in the window under both. <c>Others</c>: the runs that did not, and by how much their waits together changed.
    /// </summary>
    public sealed record Compared(int Runs, IReadOnlyList<double> Shifts, int OnlyOld, int OnlyNew, int Neither, double OthersMinutes);

    /// <summary>The starts that really happened inside the window. One after its end is none here, as in a replay, which stops there.</summary>
    public Dictionary<string, DateTime> Recorded() => _runs.Where(r => r.AdmittedUtc < to).ToDictionary(r => r.Id, r => r.AdmittedUtc!.Value);

    public DateTime WaitEnd(IReadOnlyDictionary<string, DateTime> starts, RunRecord r) =>
        starts.TryGetValue(r.Id, out var x) ? x : r.AdmittedUtc is null && ended[r.Id] < to ? ended[r.Id] : to;

    /// <summary>Minutes waited inside the window by all of them.</summary>
    public double Total(IReadOnlyDictionary<string, DateTime> starts) =>
        _runs.Sum(r => (WaitEnd(starts, r) - (r.QueuedUtc > from ? r.QueuedUtc!.Value : from)).TotalMinutes);

    /// <summary>The longest wait of one run, from when it joined the line.</summary>
    public double Longest(IReadOnlyDictionary<string, DateTime> starts) =>
        _runs.Select(r => (WaitEnd(starts, r) - r.QueuedUtc!.Value).TotalMinutes).DefaultIfEmpty(0).Max();

    public Compared Compare(IReadOnlyDictionary<string, DateTime> old, IReadOnlyDictionary<string, DateTime> now, Func<RunRecord, bool> who)
    {
        var runs = _runs.Where(who).ToList();
        double Shift(RunRecord r) => (WaitEnd(now, r) - WaitEnd(old, r)).TotalMinutes;
        var others = runs.Where(r => !old.ContainsKey(r.Id) || !now.ContainsKey(r.Id)).ToList();
        return new(runs.Count, [.. runs.Except(others).Select(Shift).Order()], others.Count(r => old.ContainsKey(r.Id)), others.Count(r => now.ContainsKey(r.Id)),
            others.Count(r => !old.ContainsKey(r.Id) && !now.ContainsKey(r.Id)), others.Sum(Shift));
    }
}
