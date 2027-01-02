namespace Tman;

/// <summary>
/// The light lane: tiny control work starts at once, past the line and the bookings, a few runs at a time.
/// <para>
/// BeagleTerm runs every command an operation starts under <c>tman run</c>, so a <c>beaglectl notice post</c> from the hub's review
/// timer waited in the hub's two-core queue behind builds and holds: a test notice was still queued after two minutes, and the
/// alerts it carried arrived after the trouble they described (2026-12-19). Work that costs nothing does not need a booking to be
/// safe, and making it wait for one only makes it late.
/// </para>
/// <para>
/// A waiter is light when it is plain work (no hold, no exclusive run, no reservation, no slots, no other queue) and either its
/// program is in the machine config's <c>scheduler { light "…" }</c> list, or its own history (<see cref="History.Prediction"/>
/// of source "key", at least <see cref="History.MinRuns"/> runs) says it is tiny: at most <see cref="MaxMemMb"/>, <see cref="MaxCores"/>
/// and <see cref="MaxWallSeconds"/>. The pool of a repository or a command under any run name never qualifies: it is other work.
/// A service stays, so the lengths of its earlier runs say nothing; it is light when it books no more than <see cref="MaxMemMb"/> and <see cref="MaxCores"/> and
/// no earlier run is known to have needed more memory. On a hub whose books the holds of resting agents overfill, a folder's web server of 64 MB never started (2027-01-02).
/// The decision is the arbiter's, from the machine config and the history; a run cannot declare itself light.
/// </para>
/// <para>
/// Bounds: at most <see cref="MaxConcurrent"/> light runs admitted per queue at once, and <see cref="MaxServices"/> services beside them, which would
/// keep those seats for good; each is booked at no more than the lane's
/// size, so it holds back almost nothing behind it; the guard still stands (the pressure watcher and the memory floor refuse
/// it as they refuse any new work); and it waits for an admitted exclusive run, which holds the queue until it exits.
/// </para>
/// </summary>
public static class LightLane
{
    public const long MaxMemMb = 256;
    public const double MaxCores = 0.25;
    public const double MaxWallSeconds = 30;
    public const int MaxConcurrent = 4;
    public const int MaxServices = 8;

    /// <summary>Why <paramref name="w"/> is light ("config", "history" or "service"), or null when it is not.</summary>
    public static string? Why(RunRecord w, IReadOnlySet<string>? programs)
    {
        if (w.Hold || w.Exclusive || w.Reserve || (w.AdmittedSlots ?? 0) > 0 || w.AlsoQueues is { Count: > 0 }) return null;
        if (programs is not null && programs.Contains(Canon.CommandLabel(w.Command))) return "config";
        if (w.Service)
            return w is { AdmittedMemMb: <= MaxMemMb, AdmittedCores: <= MaxCores } && !(w.Prediction?.MemMb > MaxMemMb) ? "service" : null;
        if (w.Prediction is { Source: "key" } p && p.Runs >= History.MinRuns
            && p.MemMb > 0 && p.MemMb <= MaxMemMb && p.Cores <= MaxCores && p.WallSeconds > 0 && p.WallSeconds <= MaxWallSeconds)
            return "history";
        return null;
    }

    /// <summary>
    /// Whether <paramref name="run"/> claims no bucket slot (`max-parallel`) before it joins <paramref name="join"/>: work of a
    /// program the machine config names. A bucket slot is held while its run waits in line, so two notices waiting there kept a
    /// third out of the queue, where the lane could not see it, for as long as they waited, up to its queue timeout (2026-12-20). The lane's
    /// own limit takes the slot's place. Only the config's list: a run's history is not read yet here.
    /// </summary>
    internal static bool SkipsBucket(RunRecord run, Program.QueueJoin? join)
    {
        if (join is null or { Exclusive: true } or { Reserve: true } or { Slots: > 0 } or { Also.Count: > 0 }) return false;
        return Why(run, Arbiter.LightPrograms()) == "config";
    }

    /// <summary>Whether a seat is free for <paramref name="w"/>, by the runs of its sort that the lane has admitted in this queue and that are still live.</summary>
    public static bool HasSeat(RunRecord w, IEnumerable<RunRecord> admitted) =>
        admitted.Count(r => r.OnLightLane == true && !r.IsFinished && r.Service == w.Service) < (w.Service ? MaxServices : MaxConcurrent);

    /// <summary>What a light run is booked at: its own cost, never more than the lane's size.</summary>
    public static Admission.AdmissionCost Cost(Admission.AdmissionCost cost) =>
        new(Math.Min(cost.Cores, MaxCores), Math.Min(cost.MemMb, MaxMemMb), 0);
}
