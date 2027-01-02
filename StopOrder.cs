using System.Globalization;
using System.Text.Json.Nodes;

namespace Tman;

/// <summary>
/// The order to stop a run now and let it go on later (docs/design/scheduling.md §20, "Then, stop"): the file <c>runs/&lt;id&gt;.stop</c> with the
/// reason in it. It is not the kill's: a kill ends the run for good and wins over this whenever it comes. The run's own tman reads it,
/// stops the command's tree, uses the order up and takes the run's old place in line again (<see cref="GoesOnLater"/>).
/// The watcher gives it (<see cref="TakeBack"/>, `take-back "stop"`).
/// </summary>
static class StopOrder
{
    internal const string Extension = ".stop";
    /// <summary>Set for the command of a run that was stopped before: a runner that kept its results goes on from them.</summary>
    internal const string RestartVariable = "TMAN_RESTART";
    /// <summary>What a stopped run books when it comes back, over the most it had needed: else it starts with the same wrong size and is stopped again.</summary>
    internal const double Raise = 1.25;
    /// <summary>How often one run is stopped at most: then it stays, whatever memory does, so that it ends some day.</summary>
    internal const int Most = 2;

    /// <summary>Why a run that was stopped to go on later ended instead: tman's own doing, not a failure of the command.</summary>
    internal const string StillLivesReason = "stopped to give its room back, but part of its command could not be ended, so it does not start again";

    /// <summary>One line before each stop and one with what came of it, both with the run's id: the first alone means a stop that was meant and never told of.</summary>
    internal const string LogName = "stops.jsonl";
    internal const long LogCapBytes = 1024 * 1024;
    static string LogPath => Path.Combine(Store.Root, LogName);

    /// <summary>Whether the line is on disk: a stop nobody can read of afterwards is not ordered.</summary>
    internal static bool Note(RunRecord r, string what, string why, DateTime now, bool cap = false)
    {
        var line = new JsonObject
        {
            ["at"] = now.ToString("o", CultureInfo.InvariantCulture), ["event"] = what, ["run"] = r.Id, ["name"] = r.Name, ["by"] = "tman take-back", ["reason"] = why,
            ["repo"] = r.Labels?.GetValueOrDefault("repo"), ["heldMb"] = r.MemNeedNowMb ?? r.CurrentMemMb, ["cpuSeconds"] = Math.Round(r.CpuSeconds, 1), ["stops"] = r.Stops ?? 0,
        };
        try
        {
            File.AppendAllText(LogPath, line.ToJsonString() + "\n");
            // only the watcher cuts it, and there is one
            if (cap) Retention.CapAppendLogHeld(LogPath, LogCapBytes);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    static string PathFor(string id) => Store.MarkerPath(id + Extension);

    internal static void Give(string id, string reason) => Store.WriteMark(PathFor(id), reason);

    /// <summary>Why the run is to stop; null when nobody asks, or it cannot be read just now (the next tick looks again).</summary>
    internal static string? Read(string id)
    {
        try { return File.Exists(PathFor(id)) ? Store.ReadShared(PathFor(id)) : null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    internal static void Forget(string id) => Store.Delete(PathFor(id));

    /// <summary>The run ended for good; an order that did not get to stop it is told of and goes with it.</summary>
    internal static void EndedFirst(RunRecord r, DateTime now)
    {
        if (!File.Exists(PathFor(r.Id))) return;
        Note(r, "ended first", r.KillReason ?? $"the command ended by itself with exit code {r.ExitCode}", now);
        Forget(r.Id);
    }

    /// <summary>
    /// Puts a run whose command was stopped back in line, on disk in one save: queued, never ended in between, or whoever waits for the
    /// run would take it for over. It keeps <see cref="RunRecord.QueuedUtc"/>, its place. It is in no queue until it joins one again
    /// (<see cref="Admission.ClaimAdmission"/>): while what its command left up is removed no pass may admit it.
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
        (r.CappedFromCores, r.CappedAtCores, r.OnLightLane, r.Yields) = (null, null, null, null);
        (r.AdmittedUtc, r.QueuedSeconds, r.Waiting, r.WaitingForOutside, r.MeasuredSinceUtc) = (null, null, null, null, null);
        // the cutoff goes with the projected start it was made from: it is stamped once, and this one would be long past
        (r.Passed, r.ProjectedStartUtc, r.CutoffSeconds, r.CutoffHeldUtc) = (null, null, null, null);
        // a start-now was for the start it got, not for this one
        (r.StartNowUtc, r.StartNowBy, r.StartNowGranted) = (null, null, null);
        // nothing of the stopped command: no process, and no room it holds
        (r.Pid, r.ChildStartUtc, r.ChildStartTicks) = (0, null, null);
        (r.CurrentMemMb, r.CurrentCores, r.MemNeedNowMb, r.MemGrowthNowMbPerMin) = (null, null, null, null);
        (r.RoomHeldMb, r.RoomBackUtc, r.RoomWaitedSeconds, r.ActiveUtc, r.EndsAPause, r.PauseEndedUtc) = (null, null, null, null, null, null);
        (r.ThrottledNow, r.MemThrottledNow) = (false, false);
        r.Queue = null;
        r.State = RunState.Queued;
        r.HeartbeatUtc = now;
        // used up before the record says queued: left behind, it would stop the next start at once
        Forget(r.Id);
        RoomFile.Forget(r.Id);
        Pause.Forget(r.Id);
        Store.Delete(Store.ExitHintPathFor(r.Id));
        Store.Save(r);
        // only the save of an ended run wakes the line, and this one gave its room back too
        if (queue is not null) Store.TouchQueue(Admission.QueueKey(queue));
        foreach (var a in also ?? []) Store.TouchQueue(Admission.QueueKey(a.Name));
    }
}
