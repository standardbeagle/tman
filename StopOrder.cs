namespace Tman;

/// <summary>
/// The order to stop a run now and let it go on later (docs/design/scheduling.md §20, "Then, stop"): the file <c>runs/&lt;id&gt;.stop</c> with the
/// reason in it. It is not the kill's: a kill ends the run for good and wins over this whenever it comes. The run's own tman reads it,
/// stops the command's tree, uses the order up and takes the run's old place in line again (<see cref="GoesOnLater"/>).
/// Nothing in tman gives this order yet.
/// </summary>
static class StopOrder
{
    internal const string Extension = ".stop";
    /// <summary>Set for the command of a run that was stopped before: a runner that kept its results goes on from them.</summary>
    internal const string RestartVariable = "TMAN_RESTART";
    /// <summary>What a stopped run books when it comes back, over the most it had needed: else it starts with the same wrong size and is stopped again.</summary>
    internal const double Raise = 1.25;

    static string PathFor(string id) => Store.MarkerPath(id + Extension);

    internal static void Give(string id, string reason) => Store.WriteMark(PathFor(id), reason);

    /// <summary>Why the run is to stop; null when nobody asks, or it cannot be read just now (the next tick looks again).</summary>
    internal static string? Read(string id)
    {
        try { return File.Exists(PathFor(id)) ? Store.ReadShared(PathFor(id)) : null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    internal static void Forget(string id) => Store.Delete(PathFor(id));

    /// <summary>
    /// Puts a run whose command was stopped back in line, on disk in one save: queued, never ended in between, or whoever waits for the
    /// run would take it for over. It keeps <see cref="RunRecord.QueuedUtc"/>, its place. It is in no queue until it joins one again
    /// (<see cref="Admission.ClaimAdmission"/>): while it waits for its project's slot no pass may admit it.
    /// </summary>
    internal static void GoesOnLater(RunRecord r, TimeSpan ranThisTime, DateTime now)
    {
        var (queue, also) = (r.Queue, r.AlsoQueues);
        r.FirstStartUtc ??= r.StartedUtc;
        r.Stops = (r.Stops ?? 0) + 1;
        r.RanBeforeSeconds = Math.Round((r.RanBeforeSeconds ?? 0) + ranThisTime.TotalSeconds, 1);
        r.AdmittedMemMb = Math.Max(r.AdmittedMemMb ?? 0, (long)Math.Ceiling((r.MemNeedMb ?? r.PeakMemMb) * Raise));
        // what the line gave it goes back; a capped run asks for what it wanted at first
        r.AdmittedCores = r.CappedFromCores ?? r.AdmittedCores;
        (r.CappedFromCores, r.CappedAtCores, r.OnLightLane) = (null, null, null);
        (r.AdmittedUtc, r.QueuedSeconds, r.Waiting, r.WaitingForOutside, r.MeasuredSinceUtc) = (null, null, null, null, null);
        (r.Passed, r.ProjectedStartUtc) = (null, null);
        // a start-now was for the start it got, not for this one
        (r.StartNowUtc, r.StartNowBy, r.StartNowGranted) = (null, null, null);
        // nothing of the stopped command: no process, and no room it holds
        (r.Pid, r.ChildStartUtc, r.ChildStartTicks) = (0, null, null);
        (r.CurrentMemMb, r.CurrentCores, r.MemNeedNowMb, r.MemGrowthNowMbPerMin) = (null, null, null, null);
        (r.RoomHeldMb, r.RoomBackUtc, r.RoomWaitedSeconds, r.ActiveUtc) = (null, null, null, null);
        (r.ThrottledNow, r.MemThrottledNow) = (false, false);
        r.Queue = null;
        r.State = RunState.Queued;
        r.HeartbeatUtc = now;
        // used up before the record says queued: left behind, it would stop the next start at once
        Forget(r.Id);
        RoomFile.Forget(r.Id);
        Store.Delete(Store.ExitHintPathFor(r.Id));
        Store.Save(r);
        // only the save of an ended run wakes the line, and this one gave its room back too
        if (queue is not null) Store.TouchQueue(Admission.QueueKey(queue));
        foreach (var a in also ?? []) Store.TouchQueue(Admission.QueueKey(a.Name));
    }
}
