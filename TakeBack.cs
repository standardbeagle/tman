namespace Tman;

/// <summary>What the watcher has worked out for the shortage that is going on now.</summary>
public sealed class Shortage
{
    public DateTime SinceUtc { get; set; }
    /// <summary>When a run was last named, or found missing; the next is named <see cref="TakeBack.AnswerTime"/> later at the earliest.</summary>
    public DateTime? LastUtc { get; set; }
    /// <summary>The runs named so far, also those that have ended since.</summary>
    public List<string> Named { get; set; } = [];
}

/// <summary>
/// Whose room would be taken back when this side is short of memory (docs/design/scheduling.md §20, T2). It only names the run, in
/// <c>pressure.jsonl</c>: nothing is asked, frozen or stopped. The record is to show, before anything acts on it, how often that
/// would happen, whom it would meet and what would be lost.
/// <para>
/// Only a test run an agent started may be named: it can be run again. Never a hold, a service, a run its owner reserved room for or
/// that the user started now, an exclusive run, one nested in another, or one whose kind of work is not known.
/// </para>
/// </summary>
static class TakeBack
{
    /// <summary>The time a named run has to give its room before the next would be named.</summary>
    internal static readonly TimeSpan AnswerTime = TimeSpan.FromSeconds(30);
    /// <summary>The share of <see cref="PressureState.LimitMb"/> to come down to, below where the floor closes.</summary>
    internal const double DownTo = 0.9;
    /// <summary>The least a shortage is taken for: jobs can wait on memory though the sum still fits.</summary>
    internal const long LeastMb = 512;
    /// <summary>A run that holds less than this gives nothing worth stopping it for.</summary>
    internal const long WorthMb = 128;

    /// <summary>A run that would give way: what it holds, and whether it would be asked for its room or, since it keeps a counted slot from others, stopped.</summary>
    internal readonly record struct Choice(RunRecord Run, long HeldMb, bool Stop);

    /// <summary>One look of the watcher: names the next run while the shortage lasts and those named do not cover it.</summary>
    internal static void See(PressureState s, IReadOnlyCollection<RunRecord> all, Config.Switch on, DateTime now)
    {
        if (on == Config.Switch.Off || !s.Memory && s.Floor.State != Gate.Phase.Closed)
        {
            s.Shortage = null;
            return;
        }
        var shortage = s.Shortage ??= new Shortage { SinceUtc = now };
        var left = ShortMb(s) - StillHeldMb(all, shortage.Named);
        if (left <= 0 || now - shortage.LastUtc < AnswerTime) return;
        var first = shortage.LastUtc is null;
        shortage.LastUtc = now;
        if (Choose(all, shortage.Named, left) is not { } c)
        {
            if (first) Watcher.Log("take-back", "nobody", "no test run of an agent holds memory here", false, s, now, more: l => l["shortMb"] = left);
            return;
        }
        shortage.Named.Add(c.Run.Id);
        Watcher.Log("take-back", c.Stop ? "would stop" : "would ask", s.Memory ? "jobs here are waiting on memory" : "memory in use and still growing would not fit in a minute",
            false, s, now, c.Run, l =>
            {
                (l["shortMb"], l["heldMb"], l["cpuSeconds"]) = (left, c.HeldMb, Math.Round(c.Run.CpuSeconds, 1));
                l["ranSeconds"] = Math.Round((now - c.Run.AdmittedUtc!.Value).TotalSeconds, 1);
                (l["kind"], l["repo"]) = (Label(c.Run, "kind"), Label(c.Run, "repo"));
            });
    }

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

    internal static bool MayGiveWay(RunRecord r) =>
        r is { State: RunState.Running, AdmittedUtc: not null, Hold: false, Service: false, IsNested: false, Exclusive: false, Reserve: false, ReservedUtc: null,
            StartNowGranted: not true, KillRequested: false }
        && !Capacity.RunsOnPeer(r)
        && Label(r, "kind") is "test" or "ci"
        && (r.AgentSession is not null || Label(r, "agent") is not null);

    static bool KeepsASlot(RunRecord r) => r.AdmittedSlots > 0 || r.AlsoQueues is { Count: > 0 };

    static long HeldMb(RunRecord r) => r.MemNeedNowMb ?? r.CurrentMemMb ?? 0;

    static string? Label(RunRecord r, string name) => r.Labels is { } l && l.TryGetValue(name, out var v) && v.Length > 0 ? v : null;
}
