using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Tman;

/// <summary>
/// How a run under way is asked for its room, and gets it again (docs/design/scheduling.md §20, "ask only"; §21.4): the file
/// <c>runs/&lt;id&gt;.room</c>, which the run finds in <see cref="Variable"/>. <c>{"cores":0,"memMb":0,"now":false}</c> asks it to end the pieces
/// it is in and hold nothing; a file without those fields, or none, is no limit.
/// <para>
/// The file is the only record of the asking, so a watcher that takes over, or the run's own tman, can end it without having begun it.
/// A runner that follows the file says so beside it, in <c>runs/&lt;id&gt;.follows</c>: its pid and that process's start.
/// </para>
/// </summary>
static class RoomFile
{
    /// <summary>The repositories whose agents' runs this machine may make give way (`take-back-repos`).</summary>
    internal static IReadOnlySet<string>? ReposHere() => MachineSwitches().TakeBackRepos;

    internal static Config.Switches MachineSwitches()
    {
        // the run does not depend on this: a config that cannot be read asks nobody
        try { return Config.MachineSwitches(); }
        catch (Exception e) when (e is FormatException or IOException or UnauthorizedAccessException) { return new Config.Switches(); }
    }

    internal const string Variable = "TMAN_ROOM_FILE";
    internal const string Extension = ".room", FollowsExtension = ".follows";

    /// <summary>The longest a run is left without room: its own tman gives it back then, whoever watches the machine.</summary>
    internal static TimeSpan Longest = TimeSpan.FromMinutes(10);
    /// <summary>How long a run that got its room back is not asked again.</summary>
    internal static readonly TimeSpan Rest = TimeSpan.FromMinutes(10);

    /// <summary>What the file says: asked since <paramref name="AskedUtc"/>, holding <paramref name="HeldMb"/> then, or given its room back at <paramref name="GivenUtc"/>.</summary>
    internal sealed record Word(DateTime? AskedUtc, DateTime? GivenUtc, long HeldMb);

    internal static string PathFor(string id) => Store.MarkerPath(id + Extension);
    static string FollowsPathFor(string id) => Store.MarkerPath(id + FollowsExtension);

    internal static void Ask(string id, long heldMb, DateTime now) => Store.WriteMark(PathFor(id),
        new JsonObject { ["cores"] = 0, ["memMb"] = 0, ["now"] = false, ["askedAt"] = Stamp(now), ["heldMb"] = heldMb }.ToJsonString());

    internal static void GiveBack(string id, DateTime now) => Store.WriteMark(PathFor(id), new JsonObject { ["givenAt"] = Stamp(now) }.ToJsonString());

    /// <summary>The run is over: nobody is asked here any more.</summary>
    internal static void Forget(string id)
    {
        Store.Delete(PathFor(id));
        Store.Delete(FollowsPathFor(id));
    }

    internal static Word? Read(string id) => ReadAt(PathFor(id));

    /// <summary>What the file at <paramref name="path"/> says; null when there is none, or it cannot be read just now.</summary>
    internal static Word? ReadAt(string path)
    {
        if (Parse(path) is not { } o) return null;
        return new Word(Time(o, "askedAt"), Time(o, "givenAt"), o["heldMb"] is JsonValue v && v.TryGetValue<long>(out var held) ? held : 0);
    }

    /// <summary>
    /// Whether a process of this run follows its file now. The word of one that was killed stays behind, and a run may go on with
    /// a command that reads no file, so it counts only while that very process lives and descends from the run's own.
    /// </summary>
    internal static bool Follows(RunRecord r)
    {
        if (r.Pid <= 0 || Parse(FollowsPathFor(r.Id)) is not { } o) return false;
        if (o["pid"] is not JsonValue p || !p.TryGetValue<int>(out var pid) || o["startTicks"] is not JsonValue t || !t.TryGetValue<long>(out var ticks)) return false;
        if (ProcUtil.Probe(pid, ticks) != ProcessIdentity.Mine) return false;
        // bounded: a chain that changes under the walk must not go round
        for (int? at = pid, steps = 0; at > 1 && steps < 64; at = ProcUtil.ParentOf(at.Value), steps++)
            if (at == r.Pid) return true;
        return false;
    }

    static JsonObject? Parse(string path)
    {
        try { return File.Exists(path) ? JsonNode.Parse(Store.ReadShared(path)) as JsonObject : null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    static string Stamp(DateTime at) => at.ToString("o", CultureInfo.InvariantCulture);

    static DateTime? Time(JsonObject o, string name) =>
        o[name] is JsonValue v && v.TryGetValue<string>(out var s)
        && DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at) ? at : null;
}

/// <summary>
/// The run's own tman, looking at the room file each tick. While the run is asked it does nothing on purpose, so that time is no
/// stall and does not count toward its max-time; and after <see cref="RoomFile.Longest"/> it gets its room back from here, so that no
/// watcher that died, or an older one that knows nothing of it, can leave it waiting.
/// </summary>
/// <param name="own">The run whose file it is; null for a nested run, which follows the file of the run that booked for it and leaves the giving back to it.</param>
sealed class RoomWatch(string path, RunRecord? own)
{
    /// <summary>A look that comes this much later than the one before: this tman stood still itself, inside a run that was paused.</summary>
    static readonly TimeSpan StoodStill = TimeSpan.FromSeconds(15);

    TimeSpan _thisTime;
    bool _paused;

    /// <summary>How long the run has been without room, all times together.</summary>
    internal TimeSpan Waited { get; private set; }
    internal bool Asked { get; private set; }

    /// <summary>The watch for this run, or null where nobody may ask it.</summary>
    internal static RoomWatch? For(RunRecord record)
    {
        if (record.IsNested)
            return Environment.GetEnvironmentVariable(RoomFile.Variable) is { Length: > 0 } outer ? new RoomWatch(outer, null) : null;
        var on = RoomFile.MachineSwitches();
        record.EndsAPause = TakeBack.MayEverBePaused(record, on) ? true : null;
        return record.EndsAPause == true || TakeBack.MayEverBeAsked(record, on) ? new RoomWatch(RoomFile.PathFor(record.Id), record) : null;
    }

    /// <summary>One look, <paramref name="sinceLast"/> after the one before: true while the run is without room. <paramref name="say"/> gets a line at each change.</summary>
    internal bool See(TimeSpan sinceLast, DateTime now, Action<string> say)
    {
        // not both at once in the count: a run that is asked is not paused (TakeBack)
        if (own is null ? sinceLast >= StoodStill : SeePause(own, sinceLast, now, say))
        {
            Waited += sinceLast;
            if (own is not null) own.RoomWaitedSeconds = Math.Round(Waited.TotalSeconds, 1);
            return true;
        }
        var word = RoomFile.ReadAt(path);
        var asked = word is { AskedUtc: not null };
        if (asked && Asked)
        {
            Waited += sinceLast;
            _thisTime += sinceLast;
            if (own is not null && _thisTime >= RoomFile.Longest && GaveBack(own, now)) asked = false;
        }
        if (asked != Asked)
        {
            if (own is not null)
                say(asked ? "tman: memory is short here: the run is asked to end the tests it is in and wait; it goes on when there is room"
                    : $"tman: the run has its room back after {Canon.Duration(_thisTime)}");
            if (!asked) _thisTime = TimeSpan.Zero;
        }
        if (own is not null) Note(own, asked, word?.HeldMb ?? 0, now);
        return Asked = asked;
    }

    /// <summary>
    /// Puts on the run's record what admission has to know (<see cref="Measured.ToComeMb"/>): what it held stays its own while it waits and
    /// until it holds that much again, so that nothing starts into the room it is given back. No longer than <see cref="RoomFile.Rest"/>:
    /// what it has not taken by then it may never take.
    /// </summary>
    void Note(RunRecord run, bool asked, long heldMb, DateTime now)
    {
        if (Waited > TimeSpan.Zero) run.RoomWaitedSeconds = Math.Round(Waited.TotalSeconds, 1);
        if (asked)
        {
            if (!Asked) (run.RoomHeldMb, run.RoomBackUtc) = (heldMb, null);
            return;
        }
        if (Asked) run.RoomBackUtc = now;
        if (run.RoomHeldMb is { } held && ((run.MemNeedNowMb ?? run.CurrentMemMb ?? 0) >= held || now - run.RoomBackUtc >= RoomFile.Rest))
            (run.RoomHeldMb, run.RoomBackUtc) = (null, null);
    }

    /// <summary>
    /// Whether the run stands still (<see cref="Pause"/>), and the end of that after <see cref="Pause.Longest"/>: it is stopped to go on later
    /// where that keeps what it did, else it goes on here.
    /// </summary>
    bool SeePause(RunRecord run, TimeSpan sinceLast, DateTime now, Action<string> say)
    {
        var since = Pause.Since(run.Id);
        if (since is not null && !_paused) say($"tman: memory is short here: the run stands still, {Canon.Duration(Pause.Longest)} at most");
        if (since is null && _paused)
        {
            run.PauseEndedUtc = now;
            say("tman: the run goes on");
        }
        _paused = since is not null;
        if (since is not { } at || now - at < Pause.Longest || StopOrder.Read(run.Id) is not null) return _paused;
        // whatever keeps it from being stopped, it does not stand still any longer
        if (!StoppedInstead(run, now)) Pause.End(run);
        return true;
    }

    static bool StoppedInstead(RunRecord run, DateTime now)
    {
        if (run.CanGoOnLater != true || (run.Stops ?? 0) >= StopOrder.Most || !RoomFile.Follows(run)
            || PressureState.Read() is not { } s || !TakeBack.StopsNow(s, RoomFile.MachineSwitches())) return false;
        const string why = "memory was still short after it had stood still as long as a run may";
        if (!StopOrder.Note(run, "stopping", why, now)) return false;
        try { StopOrder.Give(run.Id, why); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            StopOrder.Note(run, "not stopped", e.Message, now);
            return false;
        }
        return true;
    }

    bool GaveBack(RunRecord run, DateTime now)
    {
        try { RoomFile.GiveBack(run.Id, now); }
        // the next tick tries again
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
        Watcher.Log("take-back", "room back", "it waited as long as a run may", true, PressureState.Read() ?? new PressureState(), now, run,
            l => l["askedSeconds"] = Math.Round(_thisTime.TotalSeconds, 1));
        return true;
    }
}
