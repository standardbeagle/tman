using System.Text.Json.Nodes;

namespace Tman;

/// <summary>What the watcher has worked out for the shortage that is going on now.</summary>
public sealed class Shortage
{
    public DateTime SinceUtc { get; set; }
    /// <summary>When a run was last named, or found missing; the next is named <see cref="TakeBack.AnswerTime"/> later at the earliest.</summary>
    public DateTime? LastUtc { get; set; }
    /// <summary>The runs named so far, also those that have ended since.</summary>
    public List<string> Named { get; set; } = [];
    /// <summary>Those that were asked and gave nothing in <see cref="TakeBack.PieceTime"/>: they are not waited for any more.</summary>
    public List<string> Silent { get; set; } = [];
    /// <summary>Those that could not be paused, and it was said.</summary>
    public Dictionary<string, DateTime> NotPaused { get; set; } = [];
    /// <summary>When a run was last stopped; the next is <see cref="TakeBack.AnswerTime"/> later at the earliest.</summary>
    public DateTime? StoppedUtc { get; set; }
}

/// <summary>
/// Whose room is taken back when this side is short of memory (docs/design/scheduling.md §20, T2). Observing, it only names the run, in
/// <c>pressure.jsonl</c>: nothing is asked. The record is to show, before anything acts on it, how often that would happen, whom it
/// would meet and what would be lost. With `take-back "ask"` a run that follows its <see cref="RoomFile"/> is asked for its room, and
/// gets it again in the look that finds the shortage over, before anything new is let in. With `take-back "pause"` a run that still grows is
/// held still first (<see cref="Pause"/>). With `take-back "stop"` one that gave no answer
/// is stopped and goes on later (<see cref="StopOrder"/>), but only while jobs here wait on memory or it is almost full: a closed floor is a forecast.
/// <para>
/// Only a test run an agent started may be named: it can be run again. Never a hold, a service, a run its owner reserved room for or
/// that the user started now, an exclusive run, one nested in another, or one whose kind of work is not known.
/// </para>
/// </summary>
static class TakeBack
{
    /// <summary>A run that grows by less is not what makes memory short: holding it still brings nothing.</summary>
    internal const double GrowsMbPerMin = 50;
    /// <summary>The time a named run has to give its room before the next would be named.</summary>
    internal static readonly TimeSpan AnswerTime = TimeSpan.FromSeconds(30);
    /// <summary>The share of <see cref="PressureState.LimitMb"/> to come down to, below where the floor closes.</summary>
    internal const double DownTo = 0.9;
    /// <summary>The least a shortage is taken for: jobs can wait on memory though the sum still fits.</summary>
    internal const long LeastMb = 512;
    /// <summary>A run that holds less than this gives nothing worth stopping it for.</summary>
    internal const long WorthMb = 128;

    /// <summary>The share of this side's memory that, once in use, is too full to ask and wait: a run is stopped at once.</summary>
    internal const double StopLine = 0.96;

    /// <summary>How far the memory in use is over <see cref="StopLine"/>, MB; null where it is not, or not known.</summary>
    internal static long? OverStopLine(long? usedMb, long hostMb) => usedMb - (long)(hostMb * StopLine) is > 0 and var over ? over : null;

    /// <summary>The time a run that was asked has to end the pieces it is in; after it, one that still holds most of what it held gave no answer.</summary>
    internal static readonly TimeSpan PieceTime = TimeSpan.FromMinutes(2);

    /// <summary>A run that would give way: what it holds, and whether it would be asked for its room or, since it keeps a counted slot from others, stopped.</summary>
    internal readonly record struct Choice(RunRecord Run, long HeldMb, bool Stop);

    /// <summary>One look of the watcher: names, or asks, the next run while the shortage lasts and those named do not cover it; and gives the room back after it.</summary>
    internal static void See(PressureState s, IReadOnlyCollection<RunRecord> all, Config.Switches switches, DateTime now)
    {
        var (on, over) = (switches.TakeBack, !s.Memory && s.Floor.State != Gate.Phase.Closed);
        // read from the files, not from what this watcher remembers: another one may have asked
        if (over || on != Config.Switch.On) GiveAllBack(all, s, over ? "memory is enough again" : "take-back no longer asks", now);
        if (switches.TakeBackPauses) Pause.LetLooseGo(all);
        var paused = !over && switches.TakeBackPauses && PauseOne(s, all, switches, now);
        s.Paused = [.. all.Where(r => r.State == RunState.Running && Pause.Since(r.Id) is not null).Select(r => r.Id)];
        if (on == Config.Switch.Off || over)
        {
            s.Shortage = null;
            return;
        }
        if (on == Config.Switch.On)
        {
            // one just paused takes no more: the next look tells whether that was enough
            if (!paused && StopOne(s, all, switches, now)) return;
            // a paused run is this shortage's answer; it cannot end its pieces, and takes nothing more meanwhile
            if (s.Paused.Count == 0) Ask(s, all, switches, now);
            return;
        }
        var shortage = s.Shortage ??= new Shortage { SinceUtc = now };
        var left = ShortMb(s) - StillHeldMb(all, shortage.Named);
        if (left <= 0 || now - shortage.LastUtc < AnswerTime) return;
        var first = shortage.LastUtc is null;
        shortage.LastUtc = now;
        if (Choose(all, shortage.Named, left) is not { } c)
        {
            if (first) Nobody("no test run of an agent holds memory here", false, s, all, left, now);
            return;
        }
        shortage.Named.Add(c.Run.Id);
        Watcher.Log("take-back", c.Stop ? "would stop" : "would ask", s.Memory ? "jobs here are waiting on memory" : "memory in use and still growing would soon not fit",
            false, s, now, c.Run, l => Describe(l, c, left, now));
    }

    /// <summary>How long a run that could not be held is left alone: the kernel may have tried for a second, in which the run stood still.</summary>
    static readonly TimeSpan AskAgain = TimeSpan.FromMinutes(1);

    /// <summary>Whether a run started within <paramref name="r"/>, at any depth, holds a counted slot: held with it, it would keep that from others.</summary>
    static bool SomethingInItKeepsASlot(RunRecord r, IReadOnlyCollection<RunRecord> all) =>
        all.Any(n =>
        {
            if (n.IsFinished || !KeepsASlot(n)) return false;
            var outer = n;
            for (var depth = 0; depth < 16 && outer is not null; depth++)
            {
                var id = outer.ParentId ?? outer.OuterId ?? outer.ProvenWithin;
                if (id == r.Id) return true;
                outer = id is null ? null : all.FirstOrDefault(o => o.Id == id);
            }
            return false;
        });

    /// <summary>
    /// Holds one run still that takes more memory: an agent's own before one of a merge batch, and of those the one that has worked least. One
    /// a look, so that the next look sees what it brought. Growth alone is ended by it, so a run that does not grow is asked instead.
    /// </summary>
    static bool PauseOne(PressureState s, IReadOnlyCollection<RunRecord> all, Config.Switches switches, DateTime now)
    {
        foreach (var r in all.Where(r => MayEverBePaused(r, switches) && StandsStillUnharmed(r) && !KeepsASlot(r) && !OwnerWaits(r.OuterId, all) && !OwnerWaits(r.ProvenWithin, all)
                     && r.MemGrowthNowMbPerMin >= GrowsMbPerMin && Pause.Since(r.Id) is null && StopOrder.Read(r.Id) is null && RoomFile.Read(r.Id) is not { AskedUtc: not null }
                     && !(now - r.PauseEndedUtc < RoomFile.Rest)
                     && !(s.Shortage?.NotPaused.TryGetValue(r.Id, out var refused) == true && now - refused < AskAgain) && !SomethingInItKeepsASlot(r, all))
                     .OrderBy(r => Label(r, "kind") == "ci").ThenBy(r => r.CpuSeconds).ThenBy(r => r.Id, StringComparer.Ordinal))
        {
            if (Pause.Begin(r, now) is { } why)
            {
                // said once
                var shortage = s.Shortage ??= new Shortage { SinceUtc = now };
                if (!shortage.NotPaused.ContainsKey(r.Id)) Watcher.Log("take-back", "not paused", why, true, s, now, r);
                shortage.NotPaused[r.Id] = now;
                continue;
            }
            Watcher.Log("take-back", "paused", s.Memory ? "jobs here are waiting on memory" : "memory in use and still growing would soon not fit", true, s, now, r,
                l => (l["heldMb"], l["growthMbPerMin"]) = (HeldMb(r), r.MemGrowthNowMbPerMin));
            return true;
        }
        return false;
    }

    /// <summary>
    /// Whether this machine holds runs still when memory gets short: set to, with the gates that keep new work out meanwhile, a repository whose
    /// runs it may hold, and samples to see which of them grows. Whether a single run can be held shows only when it is tried.
    /// </summary>
    internal static bool HoldsRuns(Config.Switches on) =>
        OperatingSystem.IsLinux() && on is { TakeBack: Config.Switch.On, TakeBackPauses: true, Pressure: Config.Switch.On, Floor: Config.Switch.On, TakeBackRepos.Count: > 0 }
        && on.Samples != Config.Switch.Off;

    /// <summary>Whether this machine may ever pause this run: it pauses, and the run is an agent's of a listed repository, as for the asking, also a build's or a lint's.</summary>
    internal static bool MayEverBePaused(RunRecord r, Config.Switches on) =>
        on is { TakeBack: Config.Switch.On, TakeBackPauses: true } && !r.IsNested && on.TakeBackRepos is { } repos && GivesWay(r, repos);

    /// <summary>Whether an agent started the run, for one of <paramref name="repos"/>: the only work that is ever made to give way for memory.</summary>
    internal static bool IsAgentsOf(RunRecord r, IEnumerable<string> repos) =>
        !r.Hold && Label(r, "by") == "agent" && Label(r, "repo") is { } repo && repos.Contains(repo);

    /// <summary>
    /// Whether a run may start into what a <see cref="CoreTarget"/> above the machine's cores adds: one that yields, and an agent's run of a listed repository. Never a
    /// service, and never one that takes a counted slot: others wait for that, so it must not be slowed by a full machine.
    /// </summary>
    internal static bool StartsPastTheCores(RunRecord r, IReadOnlySet<string>? repos) => 
        Yielding.Is(r) || repos is not null && !r.Service && !KeepsASlot(r) && IsAgentsOf(r, repos);

    /// <summary>The kinds of that work that can be held still, asked or stopped.</summary>
    internal static bool GivesWay(RunRecord r, IEnumerable<string> repos) => Label(r, "kind") is "test" or "ci" or "build" or "lint" && IsAgentsOf(r, repos);

    /// <summary>
    /// A compiler has no clock. A test has: what overlapped a pause may fail by its own time limit, so only a run whose runner follows the room
    /// file, and so knows of pauses, is held. Its tman must be one that ends a pause.
    /// </summary>
    static bool StandsStillUnharmed(RunRecord r) => r.EndsAPause == true && MayBeTakenBack(r) && (Label(r, "kind") is "build" or "lint" || RoomFile.Follows(r));

    static void Describe(JsonObject l, Choice c, long shortMb, DateTime now)
    {
        (l["shortMb"], l["heldMb"], l["cpuSeconds"]) = (shortMb, c.HeldMb, Math.Round(c.Run.CpuSeconds, 1));
        l["ranSeconds"] = Math.Round((now - c.Run.AdmittedUtc!.Value).TotalSeconds, 1);
        (l["kind"], l["repo"]) = (Label(c.Run, "kind"), Label(c.Run, "repo"));
    }

    /// <summary>Says once per shortage that nobody can give way, and what kind of work holds the memory; a nested run's is in its outer run's.</summary>
    static void Nobody(string why, bool enforced, PressureState s, IEnumerable<RunRecord> all, long shortMb, DateTime now) =>
        Watcher.Log("take-back", "nobody", why, enforced, s, now, more: l =>
        {
            l["shortMb"] = shortMb;
            var held = new JsonObject();
            foreach (var g in all.Where(r => r.State == RunState.Running && !r.IsNested && !Capacity.RunsOnPeer(r))
                         .GroupBy(r => r.Hold ? "hold" : r.Service ? "service" : Label(r, "kind") ?? "unknown").OrderByDescending(g => g.Sum(HeldMb)))
                held[g.Key] = g.Sum(HeldMb);
            l["heldByKind"] = held;
        });

    /// <summary>
    /// Asks the next run for its room while those asked would not cover the shortage. What a run still holds after <see cref="PieceTime"/>
    /// is not coming any more, whether it gave the rest or gave no answer; it keeps its room file until the shortage ends, and another is asked.
    /// </summary>
    static void Ask(PressureState s, IReadOnlyCollection<RunRecord> all, Config.Switches switches, DateTime now)
    {
        var shortage = s.Shortage ??= new Shortage { SinceUtc = now };
        // one that has its room again, or was stopped, is counted and asked like any other
        shortage.Silent.RemoveAll(id => RoomFile.Read(id)?.AskedUtc is null);
        long coming = 0;
        foreach (var r in all.Where(r => r.State == RunState.Running && !r.IsNested && !shortage.Silent.Contains(r.Id)))
        {
            if (RoomFile.Read(r.Id) is not { AskedUtc: { } asked } word) continue;
            if (now - asked < PieceTime) { coming += HeldMb(r); continue; }
            if (HeldMb(r) <= word.HeldMb / 2) continue;
            shortage.Silent.Add(r.Id);
            Watcher.Log("take-back", "no answer", $"still holds most of its room after {Canon.Duration(PieceTime)}", true, s, now, r,
                l => (l["heldMb"], l["heldThenMb"]) = (HeldMb(r), word.HeldMb));
        }
        var left = ShortMb(s) - coming;
        if (left <= 0 || now - shortage.LastUtc < AnswerTime) return;
        var first = shortage.LastUtc is null;
        shortage.LastUtc = now;
        // before another is asked: that one would need its two minutes too, and memory has been short for as long already
        if (Choose(all.Where(r => MayBeStopped(r, all, s, shortage, switches)), [], left) is { } last && Stop(s, last, "memory is short here, and it did not give its room when asked", left, now)) return;
        if (Choose(all.Where(r => MayBeAsked(r, all, switches, now)), [], left) is not { } c)
        {
            if (first) Nobody("no run here may be asked for its room, or none follows its room file", true, s, all, left, now);
            return;
        }
        // one that cannot be written now is tried again after AnswerTime: this look's judgement is still to be saved
        try { RoomFile.Ask(c.Run.Id, c.HeldMb, now); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return; }
        shortage.Named.Add(c.Run.Id);
        Watcher.Log("take-back", "asked", s.Memory ? "jobs here are waiting on memory" : "memory in use and still growing would soon not fit",
            true, s, now, c.Run, l => Describe(l, c, left, now));
    }

    /// <summary>Orders the stop, the line in the stop log first. False when that line or the order could not be written: then nothing is stopped.</summary>
    static bool Stop(PressureState s, Choice c, string why, long shortMb, DateTime now)
    {
        if (!StopOrder.Note(c.Run, "stopping", why, now, cap: true)) return false;
        try { StopOrder.Give(c.Run.Id, why); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            StopOrder.Note(c.Run, "not stopped", "the order could not be written", now);
            return false;
        }
        // nobody is asked or stopped before this one's room can have shown
        s.Shortage!.StoppedUtc = s.Shortage.LastUtc = now;
        Watcher.Log("take-back", "stopped", why, true, s, now, c.Run, l => Describe(l, c, shortMb, now));
        return true;
    }

    /// <summary>
    /// Stops one run at once where memory in use is over <see cref="StopLine"/>, also when nobody grows and so nobody was paused: the two minutes an
    /// asked run has are more than the kernel may leave. One that stands still and frees enough goes first, for it gets nothing done meanwhile.
    /// </summary>
    static bool StopOne(PressureState s, IReadOnlyCollection<RunRecord> all, Config.Switches switches, DateTime now)
    {
        if (s.OverStopLineMb is not { } overMb || !StopsNow(s, switches)) return false;
        var shortage = s.Shortage ??= new Shortage { SinceUtc = now };
        if (now - shortage.StoppedUtc < AnswerTime) return false;
        var may = all.Where(r => GoesOnWhereItWas(r, all, switches)).ToList();
        // well below the line, not just under it: a small run would be stopped for nothing, and the next one after it
        var left = Math.Max(overMb, ShortMb(s));
        return (Choose(may.Where(r => s.Paused.Contains(r.Id) && HeldMb(r) >= left), [], left) ?? Choose(may, [], left)) is { } c && Stop(s, c, "memory here is almost full", left, now);
    }

    /// <summary>
    /// Whether it may be stopped now: it was asked in this shortage and gave no answer, and a process of it follows its room file still, for only
    /// such a command is known to go on where it was. Its tman can take it back into line, and it was stopped less than
    /// <see cref="StopOrder.Most"/> times. Only where shortage keeps the line shut (`pressure "on"`, `floor "on"`): else it comes back at once,
    /// into the same shortage. And only while jobs wait on memory, or it is almost full: a floor that closed foresees a minute of growth that mostly does not come, which is
    /// reason enough to ask and to start nothing, not to undo work.
    /// </summary>
    static bool MayBeStopped(RunRecord r, IReadOnlyCollection<RunRecord> all, PressureState s, Shortage shortage, Config.Switches on) =>
        StopsNow(s, on) && shortage.Silent.Contains(r.Id) && GoesOnWhereItWas(r, all, on);

    /// <summary>Whether a stop would cost it little and nobody else anything (<see cref="MayBeStopped"/> says why each).</summary>
    static bool GoesOnWhereItWas(RunRecord r, IReadOnlyCollection<RunRecord> all, Config.Switches on) =>
        MayEverBeAsked(r, on) && MayGiveWay(r) && !KeepsASlot(r) && !OwnerWaits(r.OuterId, all) && !OwnerWaits(r.ProvenWithin, all)
        && r.CanGoOnLater == true && (r.Stops ?? 0) < StopOrder.Most && StopOrder.Read(r.Id) is null && RoomFile.Follows(r);

    /// <summary>Whether memory is short enough, and this machine set, to stop a run for it (<see cref="MayBeStopped"/> says why). A pause that is over asks it too.</summary>
    internal static bool StopsNow(PressureState s, Config.Switches on) =>
        (s.Memory || s.OverStopLineMb is not null) && on is { TakeBackStops: true, Pressure: Config.Switch.On, Floor: Config.Switch.On };

    /// <summary>
    /// Gives every run that was asked its room again, whichever watcher asked it. A file that cannot be written now is found again
    /// at the next look, and the run's own tman ends the wait in any case (<see cref="RoomFile.Longest"/>).
    /// </summary>
    internal static void GiveAllBack(IEnumerable<RunRecord> all, PressureState s, string why, DateTime now)
    {
        foreach (var r in all.Where(r => r.State == RunState.Running && !r.IsNested))
        {
            if (Pause.Since(r.Id) is { } paused && Pause.End(r))
                Watcher.Log("take-back", "goes on", why, true, s, now, r, l => l["pausedSeconds"] = Math.Round((now - paused).TotalSeconds, 1));
            // an order its tman has not taken up yet: the stop would be for nothing now
            if (StopOrder.Read(r.Id) is not null)
            {
                StopOrder.Forget(r.Id);
                StopOrder.Note(r, "not stopped", why, now);
            }
            if (RoomFile.Read(r.Id) is not { AskedUtc: { } asked } word) continue;
            try { RoomFile.GiveBack(r.Id, now); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
            Watcher.Log("take-back", "room back", why, true, s, now, r, l =>
                (l["askedSeconds"], l["heldMb"], l["heldThenMb"]) = (Math.Round((now - asked).TotalSeconds, 1), HeldMb(r), word.HeldMb));
        }
    }

    /// <summary>Whether this machine may ever ask this run: it asks, the run is an agent's (<c>by=agent</c>), and its repository is on the list.</summary>
    internal static bool MayEverBeAsked(RunRecord r, Config.Switches on) =>
        on.TakeBack == Config.Switch.On && !r.IsNested && Label(r, "kind") is "test" or "ci" && on.TakeBackRepos is { } repos && IsAgentsOf(r, repos);

    /// <summary>
    /// Whether it may be asked now. Not one that keeps a counted slot, which it would keep from others while it waits; not one whose
    /// owner waits for it inside another booking; not one that got its room back a moment ago, or was asked already.
    /// </summary>
    static bool MayBeAsked(RunRecord r, IReadOnlyCollection<RunRecord> all, Config.Switches on, DateTime now) =>
        MayEverBeAsked(r, on) && MayGiveWay(r) && !KeepsASlot(r) && !OwnerWaits(r.OuterId, all) && !OwnerWaits(r.ProvenWithin, all)
        && RoomFile.Read(r.Id) is not { AskedUtc: not null } && !(RoomFile.Read(r.Id)?.GivenUtc is { } given && now - given < RoomFile.Rest)
        && RoomFile.Follows(r);

    /// <summary>A run on the machine's other side counts as live: this store cannot see it end.</summary>
    static bool OwnerWaits(string? id, IEnumerable<RunRecord> all) =>
        id is { Length: > 0 } && (id.StartsWith(Nesting.PeerPrefix, StringComparison.Ordinal) || all.Any(o => o.Id == id && !o.IsFinished));

    /// <summary>How much less memory should be in use.</summary>
    internal static long ShortMb(PressureState s) =>
        Math.Max(LeastMb, s is { ExpectedMb: { } expected, LimitMb: { } limit } ? expected - (long)(limit * DownTo) : 0);

    /// <summary>What the named runs could still give. One that has ended gives nothing more: the memory in use has fallen by its share already.</summary>
    static long StillHeldMb(IEnumerable<RunRecord> all, List<string> named) =>
        all.Where(r => r.State == RunState.Running && named.Contains(r.Id)).Sum(HeldMb);

    /// <summary>
    /// The run to name: an agent's own before one of a merge batch (<c>kind=ci</c>); of those, one that holds <paramref name="shortMb"/>
    /// alone, the one that has worked least; when none does, the one that holds most.
    /// </summary>
    internal static Choice? Choose(IEnumerable<RunRecord> all, IReadOnlyCollection<string> named, long shortMb)
    {
        var may = all.Where(r => MayGiveWay(r) && !named.Contains(r.Id)).Select(r => new Choice(r, HeldMb(r), KeepsASlot(r))).Where(c => c.HeldMb >= WorthMb).ToList();
        if (may.Count == 0) return null;
        var first = may.GroupBy(c => Label(c.Run, "kind") == "ci").MinBy(g => g.Key)!.ToList();
        var enough = first.Where(c => c.HeldMb >= shortMb).ToList();
        return enough.Count > 0
            ? enough.OrderBy(c => c.Run.CpuSeconds).ThenBy(c => c.Run.Id, StringComparer.Ordinal).First()
            : first.OrderByDescending(c => c.HeldMb).ThenBy(c => c.Run.Id, StringComparer.Ordinal).First();
    }

    internal static bool MayGiveWay(RunRecord r) => MayBeTakenBack(r) && Label(r, "kind") is "test" or "ci";

    static bool MayBeTakenBack(RunRecord r) =>
        r is { State: RunState.Running, AdmittedUtc: not null, Hold: false, Service: false, IsNested: false, Exclusive: false, Reserve: false, ReservedUtc: null,
            StartNowGranted: not true, KillRequested: false }
        && !Capacity.RunsOnPeer(r)
        && (r.AgentSession is not null || Label(r, "agent") is not null);

    internal static bool KeepsASlot(RunRecord r) => r.AdmittedSlots > 0 || r.AlsoQueues is { Count: > 0 };

    static long HeldMb(RunRecord r) => r.MemNeedNowMb ?? r.CurrentMemMb ?? 0;

    static string? Label(RunRecord r, string name) => r.Labels is { } l && l.TryGetValue(name, out var v) && v.Length > 0 ? v : null;
}
