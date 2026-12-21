namespace Tman;

/// <summary>
/// A class of runs with a memory ceiling of its own: <c>class "ci" { match-label "kind" "ci"; mem-ceiling "24g" }</c> in the machine
/// config (or a drop-in of it). A run or hold is a member when its labels carry every <c>match-label</c> pair; the memory charged for the
/// class's admitted members never goes past <c>mem-ceiling</c> by an admission, whatever room the host has.
/// <para>
/// WHY. A CI runner's jobs run inside a systemd slice whose MemoryMax is the slice's, and their holds were admitted against the whole
/// host's budget: tman admitted more CI holds than the slice could hold, and the slice, not tman, decided which job lost (build3: booked
/// CI-hold memory p50 6.0 GB, p90 10.5 GB, p99 21 GB, max 27.8 GB).
/// </para>
/// <para>
/// THE RULES, decided here and in <see cref="Arbiter"/>'s pass:
/// <list type="bullet">
/// <item>What a member holds is what admission charges it (<see cref="Admission.ChargeOf"/>): the larger of its booking and what its tree
/// uses now, cut to the ceiling. What a waiter needs is its booking, cut to the ceiling: a member larger than the whole ceiling starts
/// alone, charged as all of it, as a run larger than its queue does (the lone-run rule).</item>
/// <item>A member that would take the class past its ceiling waits, saying which class and ceiling, even when the host has room. A member
/// of a running hold (<c>--running</c>) is admitted as the queue admits it (its work is there already) and counts.</item>
/// <item>A waiter held by its class is ahead of nobody outside it: it does not drain the queue, hold its reservation, or keep its place
/// ahead of a non-member (no head-of-line blocking). Within its class it keeps its place once it has waited past the queue's
/// backfill-until: later members then wait behind it, so a large member is not passed for ever by small ones.</item>
/// <item>Members are counted across every queue; a pass judges a member under the machine-wide class lock, so two queues' passes cannot
/// each admit into the same room.</item>
/// </list>
/// </para>
/// </summary>
public sealed record RunClass(string Name, IReadOnlyDictionary<string, string> MatchLabels, long CeilingMb)
{
    /// <summary>True when <paramref name="r"/> belongs to the class: its labels carry every match-label pair.</summary>
    public bool Member(RunRecord r) => Labels.Match(r.Labels, MatchLabels);

    /// <summary>What an admitted member is charged in the class: what admission charges it, never more than the whole ceiling.</summary>
    public long ChargeMb(RunRecord admitted) => Math.Min(Admission.ChargeOf(admitted).MemMb, CeilingMb);

    /// <summary>What a waiting member needs of the class: its booking, never more than the whole ceiling.</summary>
    public long NeedMb(RunRecord waiter) => Math.Min(Admission.CostOf(waiter).MemMb, CeilingMb);

    /// <summary>What the class's admitted members are charged now, in every queue.</summary>
    public long HeldMb(IEnumerable<RunRecord> all) => all.Where(r => IsAdmitted(r) && Member(r)).Sum(ChargeMb);

    internal static bool IsAdmitted(RunRecord r) => r.AdmittedUtc is not null && !r.IsFinished;

    static bool IsWaiting(RunRecord r) => r is { State: RunState.Queued, AdmittedUtc: null, QueuedUtc: not null };

    /// <summary>
    /// Why <paramref name="waiter"/> may not be admitted now for its classes' sake, or null when none of them holds it:
    /// it would take a class past its ceiling, or a member that joined before it waits past <paramref name="drainAfter"/> and does not fit
    /// (the class drains for it). <paramref name="held"/> is each class's charge as the pass has it, admissions it made included.
    /// </summary>
    internal static (RunClass Class, string Why)? Blocker(RunRecord waiter, IReadOnlyList<RunClass> classes, IEnumerable<RunRecord> all,
        Func<RunClass, long> held, DateTime now, TimeSpan drainAfter)
    {
        foreach (var c in classes)
        {
            if (!c.Member(waiter)) continue;
            var have = held(c);
            var need = c.NeedMb(waiter);
            if (have + need > c.CeilingMb)
                return (c, $"class '{c.Name}' is at its memory ceiling: {Canon.Mem(have)} of {Canon.Mem(c.CeilingMb)} held, " +
                           $"and this needs {Canon.Mem(need)}; it waits whatever room the host has");
            // a member that has waited past the bound and does not fit keeps its place among the class
            var drainer = all
                .Where(o => o.Id != waiter.Id && IsWaiting(o) && c.Member(o) && Reaper.RunnerAlive(o) && Before(o, waiter)
                            && Admission.InLine(o, now) >= drainAfter && have + c.NeedMb(o) > c.CeilingMb)
                .OrderBy(Admission.LineTime).ThenBy(o => o.Id, StringComparer.Ordinal)
                .FirstOrDefault();
            if (drainer is not null)
                return (c, $"class '{c.Name}' is held for {Admission.Who(drainer)}, which has waited past {Canon.Duration(drainAfter)} for " +
                           $"{Canon.Mem(c.NeedMb(drainer))} of its {Canon.Mem(c.CeilingMb)} ceiling ({Canon.Mem(have)} held)");
        }
        return null;
    }

    static bool Before(RunRecord a, RunRecord b) =>
        Admission.LineTime(a) < Admission.LineTime(b) || (Admission.LineTime(a) == Admission.LineTime(b) && string.CompareOrdinal(a.Id, b.Id) < 0);

    /// <summary>One class as `tman queue` reports it: its ceiling, what its admitted members are charged, and how many members wait on it.</summary>
    public sealed record Snapshot(string Name, long CeilingMb, long HeldMb, int Waiting);

    /// <summary>
    /// Each class now, judged as a pass judges it: <see cref="Snapshot.Waiting"/> counts the live waiting members that
    /// <see cref="Blocker"/> holds, with the class's charge as it stands.
    /// </summary>
    internal static List<Snapshot> Report(IReadOnlyList<RunClass> classes, IReadOnlyList<RunRecord> all, DateTime now, TimeSpan drainAfter)
    {
        var result = new List<Snapshot>();
        foreach (var c in classes)
        {
            var held = c.HeldMb(all);
            var waiting = all.Count(r => IsWaiting(r) && c.Member(r) && Reaper.RunnerAlive(r)
                                         && Blocker(r, [c], all, _ => held, now, drainAfter) is not null);
            result.Add(new Snapshot(c.Name, c.CeilingMb, held, waiting));
        }
        return result;
    }

    /// <summary>`class "ci" { match-label "kind" "ci"; mem-ceiling "24g" }`: one or more match-label pairs and a ceiling, both required.</summary>
    internal static RunClass Read(KdlNode n, string path, Func<KdlNode, string, long> parseMem)
    {
        const string Example = "class \"ci\" { match-label \"kind\" \"ci\"; mem-ceiling \"24g\" }";
        if (n.Args.Count != 1 || n.Arg(0) is not { Length: > 0 } name)
            throw new FormatException($"{path}: class takes exactly one name, as in {Example}");
        var where = $"{path}, class \"{name}\"";
        var match = new SortedDictionary<string, string>(StringComparer.Ordinal);
        long? ceiling = null;
        foreach (var c in n.Children)
        {
            switch (c.Name)
            {
                case "match-label":
                    if (c.Children.Count > 0 || c.Args.Count != 2 || c.Arg(0) is not { Length: > 0 } key || c.Arg(1) is not { Length: > 0 } value)
                        throw new FormatException($"{where}: match-label takes a label's key and value, as in match-label \"kind\" \"ci\"");
                    if (!match.TryAdd(key, value)) throw new FormatException($"{where}: match-label \"{key}\" is given twice");
                    break;
                case "mem-ceiling":
                    if (ceiling is not null) throw new FormatException($"{where}: mem-ceiling is set twice");
                    // the same forms as a queue's mem: a size, or a share of the host
                    ceiling = parseMem(c, where + ", mem-ceiling");
                    break;
                default:
                    throw new FormatException($"{where}: unknown setting \"{c.Name}\" (expected match-label or mem-ceiling)");
            }
        }
        if (match.Count == 0) throw new FormatException($"{where}: needs at least one match-label, or every run would be a member, as in {Example}");
        if (ceiling is null) throw new FormatException($"{where}: needs mem-ceiling, as in {Example}");
        return new RunClass(name, match, ceiling.Value);
    }
}
