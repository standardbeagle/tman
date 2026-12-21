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
/// ahead of a non-member (no head-of-line blocking). Every pass finds those waiters over the whole line before it judges any, joint
/// members its own pass leaves to the joint pass included.</item>
/// <item>Within its class a member keeps its room once it has waited past the queue's backfill-until: a later member, in any queue, waits
/// when taking its need would leave that member no room (have + need(it) + need(later) > ceiling), so a large member is not passed for ever
/// by small ones, nor by another queue's members while its own queue's pass has yet to come.</item>
/// <item>A run another admitted run books (<see cref="BookedBy"/>: its parent, the hold of the same work, or a member hold whose labels it
/// inherited) needs nothing of the class and is charged nothing in it: its memory is that run's, which waits on it. So is a run that
/// books no memory (a nested run's slot of another queue). Neither is held by the ceiling or the drain.</item>
/// <item>Members are counted across every queue; a pass whose line holds a member judges it under the machine-wide class lock, so two
/// queues' passes cannot each admit into the same room. A member's end wakes every queue (<see cref="WakeOnMemberEnd"/>), so a member
/// waiting in another queue is judged at once, not on its backstop.</item>
/// </list>
/// </para>
/// </summary>
public sealed record RunClass(string Name, IReadOnlyDictionary<string, string> MatchLabels, long CeilingMb)
{
    /// <summary>True when <paramref name="r"/> belongs to the class: its labels carry every match-label pair.</summary>
    public bool Member(RunRecord r) => Labels.Match(r.Labels, MatchLabels);

    /// <summary>
    /// What an admitted member is charged in the class: what admission charges it, never more than the whole ceiling; nothing when
    /// another admitted run books it (<see cref="BookedBy"/>): its memory is in that run's charge already.
    /// </summary>
    public long ChargeMb(RunRecord admitted, IEnumerable<RunRecord> all) =>
        BookedBy(admitted, all) is not null ? 0 : Math.Min(Admission.ChargeOf(admitted).MemMb, CeilingMb);

    /// <summary>What a waiting member needs of the class: its booking, never more than the whole ceiling; nothing when an admitted run books it.</summary>
    public long NeedMb(RunRecord waiter, IEnumerable<RunRecord> all) =>
        BookedBy(waiter, all) is not null ? 0 : Math.Min(Admission.CostOf(waiter).MemMb, CeilingMb);

    /// <summary>What the class's admitted members are charged now, in every queue.</summary>
    public long HeldMb(IEnumerable<RunRecord> all)
    {
        var records = all as IReadOnlyCollection<RunRecord> ?? all.ToList();
        return records.Where(r => IsAdmitted(r) && Member(r)).Sum(r => ChargeMb(r, records));
    }

    /// <summary>
    /// The admitted run whose booking already covers <paramref name="r"/>, or null. Its parent (TMAN_RUN_ID: a nested run, in its
    /// parent's tree and scope); the admitted hold of the same work (<see cref="Admission.HoldOfSameWork"/>'s task, step and run labels);
    /// or an admitted member hold of this class whose every label <paramref name="r"/> carries, when the hold's labels name more than the
    /// class does: a CI job's own `tman run` inherits its hold's labels (TMAN_LABELS) and queues as an ordinary member, with no parent
    /// id. Such a run is the hold's work, booked by the hold: charging it again counts its memory twice, and holding it (by the ceiling
    /// or by the drain for a past-B member) holds the hold, which waits on it, for ever. A hold labelled with the class's labels alone
    /// names no work, and books nothing but itself.
    /// </summary>
    internal RunRecord? BookedBy(RunRecord r, IEnumerable<RunRecord> all)
    {
        if (r.ParentId is { Length: > 0 } parent && all.FirstOrDefault(o => o.Id == parent && IsAdmitted(o)) is { } p) return p;
        if (r.Labels is not { Count: > 0 } labels) return null;
        if (Admission.HoldOfSameWork(r.Queue ?? "", labels, all) is { } same) return same;
        // a hold is never another hold's work: a second hold of the same job (a retry) books its own room
        if (r.Hold) return null;
        return all.FirstOrDefault(h => h.Id != r.Id && h is { Hold: true } && IsAdmitted(h) && Member(h) && IsWorkOf(labels, h.Labels!));
    }

    bool IsWorkOf(IReadOnlyDictionary<string, string> labels, IReadOnlyDictionary<string, string> held)
    {
        var own = held.Where(kv => kv.Key != RunRecord.AlsoLabel && kv.Key != History.SizeLearnedLabel).ToList();
        return own.Any(kv => !MatchLabels.ContainsKey(kv.Key))
               && own.All(kv => labels.TryGetValue(kv.Key, out var v) && v == kv.Value);
    }

    internal static bool IsAdmitted(RunRecord r) => r.AdmittedUtc is not null && !r.IsFinished;

    static bool IsWaiting(RunRecord r) => r is { State: RunState.Queued, AdmittedUtc: null, QueuedUtc: not null };

    /// <summary>
    /// A waiter a pass may hold for its class: waiting, its runner alive, and not a hold of work already running (a pass admits that as
    /// its queue does, its work being there already).
    /// </summary>
    internal static bool Judged(RunRecord r) => IsWaiting(r) && r is not { Hold: true, HeldRunning: true } && Reaper.RunnerAlive(r);

    /// <summary>
    /// The waiters <paramref name="all"/> holds for their classes now, in every queue: what each pass leaves out of the line it judges
    /// the others by, found before it judges any (a waiter its own pass skips, a joint member, still counts).
    /// </summary>
    internal static HashSet<string> HeldWaiters(IReadOnlyList<RunClass> classes, IReadOnlyList<RunRecord> all, Func<RunClass, long> held,
        DateTime now, TimeSpan drainAfter)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        if (classes.Count == 0) return ids;
        foreach (var r in all)
            if (Judged(r) && classes.Any(c => c.Member(r)) && Blocker(r, classes, all, held, now, drainAfter) is not null)
                ids.Add(r.Id);
        return ids;
    }

    /// <summary>
    /// Wakes every queue when a member of a class ends, so a member waiting in another queue for the room it held is judged now; its own
    /// queue is woken by its end already. Nothing for a non-member, or a machine that declares no class.
    /// </summary>
    internal static void WakeOnMemberEnd(RunRecord ended)
    {
        if (ended.Labels is not { Count: > 0 }) return;
        IReadOnlyList<NamedQueue> queues;
        try
        {
            if (!Config.MachineClasses().Any(c => c.Member(ended))) return;
            queues = Config.MachineQueues();
        }
        catch (Exception e) when (e is FormatException or IOException or UnauthorizedAccessException) { return; }
        foreach (var q in queues)
            if (q.Name != ended.Queue) Store.TouchQueue(Admission.QueueKey(q.Name));
    }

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
            var need = c.NeedMb(waiter, all);
            // a member that needs nothing of the class (another admitted run books it, or it books a slot and no memory) is not held:
            // holding it frees nothing, and what books it waits on it. Held by the ceiling check (have + 0 > ceiling, the class over
            // it by growth), two nested slot runs each held their parent for ever
            if (need == 0) continue;
            if (have + need > c.CeilingMb)
                return (c, $"class '{c.Name}' is at its memory ceiling: {Canon.Mem(have)} of {Canon.Mem(c.CeilingMb)} held, " +
                           $"and this needs {Canon.Mem(need)}; it waits whatever room the host has");
            // A member that has waited past the bound keeps its room among the class: a later member that would leave it none waits,
            // whether the drained-for member fits now or not, and in whichever queue either waits. Counted only while it does not fit, it
            // was passed by the next member of another queue each time room came back, before its own queue's pass came (and in its own
            // queue by a member the queue's projection let past it). A waiter an admitted run books needs nothing and was let go above:
            // held here, it held what books it, the room the drained-for member waits on, for ever
            var drainer = all
                .Where(o => o.Id != waiter.Id && Judged(o) && c.Member(o) && Before(o, waiter)
                            && Admission.InLine(o, now) >= drainAfter && c.NeedMb(o, all) is var dn && dn > 0 && have + dn + need > c.CeilingMb)
                .OrderBy(Admission.LineTime).ThenBy(o => o.Id, StringComparer.Ordinal)
                .FirstOrDefault();
            if (drainer is not null)
                return (c, $"class '{c.Name}' is held for {Admission.Who(drainer)}, which has waited past {Canon.Duration(drainAfter)} for " +
                           $"{Canon.Mem(c.NeedMb(drainer, all))} of its {Canon.Mem(c.CeilingMb)} ceiling ({Canon.Mem(have)} held, and this needs {Canon.Mem(need)})");
        }
        return null;
    }

    static bool Before(RunRecord a, RunRecord b) =>
        Admission.LineTime(a) < Admission.LineTime(b) || (Admission.LineTime(a) == Admission.LineTime(b) && string.CompareOrdinal(a.Id, b.Id) < 0);

    /// <summary>One class as `tman queue` reports it: its ceiling, what its admitted members are charged, and how many members wait on it.</summary>
    public sealed record Snapshot(string Name, long CeilingMb, long HeldMb, int Waiting);

    /// <summary>
    /// Each class now, judged as a pass judges it: <see cref="Snapshot.Waiting"/> counts the live waiting members that
    /// <see cref="Blocker"/> holds, with the class's charge as it stands; a hold of running work, which no pass holds, is not one.
    /// </summary>
    internal static List<Snapshot> Report(IReadOnlyList<RunClass> classes, IReadOnlyList<RunRecord> all, DateTime now, TimeSpan drainAfter)
    {
        var result = new List<Snapshot>();
        foreach (var c in classes)
        {
            var held = c.HeldMb(all);
            var waiting = all.Count(r => Judged(r) && c.Member(r) && Blocker(r, [c], all, _ => held, now, drainAfter) is not null);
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
