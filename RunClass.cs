namespace Tman;

/// <summary>
/// A class of runs with a memory ceiling of its own: <c>class "ci" { match-label "kind" "ci"; mem-ceiling "24g" }</c> in the machine
/// config (or a drop-in of it). A run or hold is a member when its labels carry every <c>match-label</c> pair; no member is admitted that
/// would take the memory charged for the class past <c>mem-ceiling</c>, whatever room the host has. Work a member books is
/// the one exception: it is admitted whatever the charge (holding it would hold its booker for ever), and charged with its booker.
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
/// <item>A run a member books (<see cref="BookedBy"/>: its parent, admitted or running, whose tree the class charges; the admitted hold
/// of the same work; or an admitted member hold whose labels it inherited) is never held, since its booker waits on it, and is charged with
/// its booker: a tree is charged the larger of its parent's measure and what its nested runs are charged, and a hold the larger of its
/// booking and what its work takes. A hold is never booked. A member that books no memory is held like
/// any other.</item>
/// <item>Members are counted across every queue; a pass whose line holds a member judges it under the machine-wide class lock, so two
/// queues' passes cannot each admit into the same room. A member's end wakes every queue (<see cref="WakeOnMemberEnd"/>), so a member
/// waiting in another queue is judged at once, not on its backstop.</item>
/// </list>
/// </para>
/// </summary>
public sealed record RunClass(string Name, IReadOnlyDictionary<string, string> MatchLabels, long CeilingMb, string? Source = null)
{
    /// <summary>True when <paramref name="r"/> belongs to the class: its labels carry every match-label pair.</summary>
    public bool Member(RunRecord r) => Labels.Match(r.Labels, MatchLabels);

    /// <summary>
    /// True when <paramref name="r"/> is a member, or work a member books (<see cref="BookedBy"/>): a pass that admits either changes what the class
    /// is charged, so it takes the class lock (Arbiter).
    /// </summary>
    internal bool Concerns(RunRecord r, IEnumerable<RunRecord> all) => Member(r) || BookedBy(r, all) is not null;

    /// <summary>What a waiting member needs of the class: its booking, never more than the whole ceiling; nothing when a run books it (<see cref="BookedBy"/>).</summary>
    public long NeedMb(RunRecord waiter, IEnumerable<RunRecord> all) =>
        BookedBy(waiter, all) is not null ? 0 : Math.Min(Admission.CostOf(waiter).MemMb, CeilingMb);

    /// <summary>
    /// What the class's members are charged now, admitted or running, in every queue. A member nothing books is charged what admission
    /// charges it (its booking or its measured use, the larger) or what its nested runs are charged, the larger, never more than the whole
    /// ceiling. Work a run books (<see cref="BookedBy"/>) is charged with its booker. A run's nested runs are in its own tree, so its
    /// measure counts them, but a measure can lag (a run not sampled yet, a tree sampler that failed) and work started on a booking has
    /// no booking of its own: a tree is charged the larger of its parent's charge and the sum of its nested runs' (charged its parent's
    /// measure alone, a nested run measured at its full size under an unsampled parent counted nowhere, the re-review of #113 at
    /// 62c4c18). A hold's work runs outside the hold (its own process does nothing), so a hold is charged the larger of its booking and
    /// what its work charges, together. Charging the work nothing, and the hold its booking, counted a job's run grown past its hold's
    /// booking nowhere (the re-review of #113).
    /// </summary>
    public long HeldMb(IEnumerable<RunRecord> all)
    {
        var records = all as IReadOnlyCollection<RunRecord> ?? all.ToList();
        var look = new Lookup(records);
        var work = new Dictionary<string, long>(StringComparer.Ordinal);
        var charged = new List<RunRecord>();
        // admitted, or running without an admission: a run of an admitted hold's task, step and run (Admission.HoldOfSameWork) and a nested
        // run start on their booker's booking with no pass, so they are never admitted; counting only admitted work charged them to nobody
        var live = records.Where(Takes).ToList();
        var bookers = new Dictionary<string, RunRecord?>(StringComparer.Ordinal);
        foreach (var r in live) bookers.TryAdd(r.Id, BookedBy(r, look));
        // the nested runs each run's tree holds: those its parent books (a hold's go to its work instead)
        var nested = new Dictionary<string, List<RunRecord>>(StringComparer.Ordinal);
        foreach (var r in live)
            if (bookers.GetValueOrDefault(r.Id) is { Hold: false } p && p.Id == r.ParentId)
                (nested.TryGetValue(p.Id, out var list) ? list : nested[p.Id] = []).Add(r);
        var trees = new Dictionary<string, long>(StringComparer.Ordinal);
        var path = new HashSet<string>(StringComparer.Ordinal);
        long Tree(RunRecord r)
        {
            if (trees.TryGetValue(r.Id, out var known)) return known;
            if (!path.Add(r.Id)) return 0;   // unreachable: a chain that loops books nothing by its parent (BookedBy)
            var children = nested.TryGetValue(r.Id, out var c) ? c.Sum(Tree) : 0;
            path.Remove(r.Id);
            return trees[r.Id] = Math.Max(Admission.ChargeOf(r).MemMb, children);
        }
        foreach (var r in live)
        {
            var booker = bookers.GetValueOrDefault(r.Id);
            if (booker is null) { if (Member(r)) charged.Add(r); }
            else if (booker.Hold) work[booker.Id] = work.GetValueOrDefault(booker.Id) + Tree(r);
        }
        return charged.Sum(m => Math.Min(Math.Max(Tree(m), work.GetValueOrDefault(m.Id)), CeilingMb));
    }

    /// <summary>
    /// The run whose booking covers <paramref name="r"/> (a member of this class, or work one books), or null: its parent, admitted or
    /// running (TMAN_RUN_ID: a nested run, in its parent's tree), when the class charges the parent's tree, at any depth; the admitted hold
    /// of the same work (<see cref="Admission.HoldOfSameWork"/>'s task, step and run labels); or an admitted member
    /// hold whose every label <paramref name="r"/> carries, when the hold's labels name more than the class does (a CI job's own `tman
    /// run` inherits its hold's labels through TMAN_LABELS and queues as an ordinary member, with no parent id). Such a run is its
    /// booker's work: it is charged with its booker (<see cref="HeldMb"/>) and never held, since its booker waits on it. A hold is never
    /// booked, not even by the hold of its own work: an admitted hold is that hold itself, and a retry of it books its own room (taken
    /// as booked, every hold of a job was charged nothing, the re-review of #113). A hold labelled with the class's labels alone names no
    /// work. Labels are the caller's word, so a run of the same user that sets a hold's labels is taken as its work: it skips the class's
    /// wait, and is charged within the hold's booking until the hold's work takes more than that; never the host's room
    /// (docs/design/scheduling.md §6.1, C8).
    /// </summary>
    internal RunRecord? BookedBy(RunRecord r, IEnumerable<RunRecord> all) =>
        BookedBy(r, new Lookup(all as IReadOnlyCollection<RunRecord> ?? all.ToList()));

    RunRecord? BookedBy(RunRecord r, Lookup look)
    {
        if (r.Hold) return null;
        // its parent, admitted or running (a run started on its booker's booking is running and never admitted), when the parent's tree
        // is charged to this class: the parent is a member, or work a member books. Its memory is in that tree's measure; matched by its
        // labels instead, it was charged a second time beside it (the re-review of #113 at 33a9f98)
        // A chain of parents that loops (a corrupt store) books nothing by its parent: each of its runs is charged as if unbooked, so the
        // class over-counts rather than charging the loop to nobody (each run's booker the other, neither charged: the re-review at 32449b0)
        if (look.Parent(r) is { } p && !Loops(r, look) && ChargedHere(p, look)) return p;
        return BookedByLabels(r, look.All);
    }

    /// <summary>The live records of one reading, indexed by id, with what the parent walks found (each run's answer is its chain's, so it is kept).</summary>
    sealed class Lookup
    {
        public readonly IReadOnlyCollection<RunRecord> All;
        readonly Dictionary<string, RunRecord> _live = new(StringComparer.Ordinal);
        public readonly Dictionary<string, bool> Charged = new(StringComparer.Ordinal);
        public readonly Dictionary<string, bool> Looping = new(StringComparer.Ordinal);

        public Lookup(IReadOnlyCollection<RunRecord> all)
        {
            All = all;
            foreach (var r in all) if (Takes(r)) _live.TryAdd(r.Id, r);
        }

        /// <summary><paramref name="r"/>'s parent (TMAN_RUN_ID) when it is admitted or running, else null.</summary>
        public RunRecord? Parent(RunRecord r) => r.ParentId is { Length: > 0 } id && _live.TryGetValue(id, out var p) ? p : null;
    }

    /// <summary>True when following <paramref name="r"/>'s live parents comes back to a run already passed: a corrupt store.</summary>
    static bool Loops(RunRecord r, Lookup look)
    {
        var path = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        bool loops;
        for (RunRecord? x = r; ; x = look.Parent(x))
        {
            if (x is null) { loops = false; break; }
            if (look.Looping.TryGetValue(x.Id, out loops)) break;
            if (!seen.Add(x.Id)) { loops = true; break; }
            path.Add(x.Id);
        }
        foreach (var id in path) look.Looping[id] = loops;
        return loops;
    }

    /// <summary>The admitted member hold whose work <paramref name="r"/> is by its labels: the hold of the same work, or one whose labels it inherited.</summary>
    RunRecord? BookedByLabels(RunRecord r, IEnumerable<RunRecord> all)
    {
        if (r.Labels is not { Count: > 0 } labels) return null;
        if (Admission.HoldOfSameWork(r.Queue ?? "", labels, all.Where(o => o.Id != r.Id)) is { } same && Member(same)) return same;
        return all.FirstOrDefault(h => h.Id != r.Id && h is { Hold: true } && IsAdmitted(h) && Member(h) && IsWorkOf(labels, h.Labels!));
    }

    /// <summary>
    /// True when <paramref name="r"/>'s tree is charged to this class: it, or a live ancestor whose tree holds it, is a member or work
    /// a member's labels book. Walked to the top of the chain, so a member nested at any depth is booked (a walk 16 deep judged a member
    /// below that as a newcomer, held while its ancestors waited on it). Every run the walk passes gets the same answer, kept in
    /// <paramref name="look"/>, so a reading label-checks each run once. A chain that loops is never asked (<see cref="Loops"/>); the
    /// walk still stops where one repeats.
    /// </summary>
    bool ChargedHere(RunRecord r, Lookup look)
    {
        var path = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var charged = false;
        for (RunRecord? x = r; x is not null && seen.Add(x.Id); x = look.Parent(x))
        {
            if (look.Charged.TryGetValue(x.Id, out charged)) break;
            path.Add(x.Id);
            if (Member(x)) { charged = true; break; }
            if (x.Hold) { charged = false; break; }   // a hold is never booked, so a tree under a hold of another class is not this class's
            if (BookedByLabels(x, look.All) is not null) { charged = true; break; }
        }
        foreach (var id in path) look.Charged[id] = charged;
        return charged;
    }

    /// <summary>Admitted, or running without an admission (work started on its booker's booking): what takes memory now.</summary>
    static bool Takes(RunRecord r) => IsAdmitted(r) || r is { State: RunState.Running, AdmittedUtc: null };

    bool IsWorkOf(IReadOnlyDictionary<string, string> labels, IReadOnlyDictionary<string, string> held)
    {
        var own = held.Where(kv => kv.Key is not (RunRecord.AlsoLabel or History.SizeLearnedLabel or History.SinceLabel)).ToList();
        return own.Any(kv => !MatchLabels.ContainsKey(kv.Key))
               && own.All(kv => labels.TryGetValue(kv.Key, out var v) && v == kv.Value);
    }

    internal static bool IsAdmitted(RunRecord r) => r.AdmittedUtc is not null && !r.IsFinished;

    static bool IsWaiting(RunRecord r) => r is { State: RunState.Queued, AdmittedUtc: null, QueuedUtc: not null };

    /// <summary>
    /// A waiter a pass may hold for its class: waiting, its runner alive, and not a hold of work already running (a pass admits that as
    /// its queue does, its work being there already).
    /// </summary>
    internal static bool Judged(RunRecord r) => IsWaiting(r) && r is not { Hold: true, HeldRunning: true } && Look.Alive(r);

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
            // work a member books is never held: what books it waits on it. Held by the ceiling check (have + 0 > ceiling,
            // the class over it by growth), two nested slot runs each held their parent for ever; held for a past-B member, a job's run
            // held its hold. It is charged with its booker once admitted (HeldMb). A member that books no memory and that nothing
            // books is held like any other: need 0 is not a pass (the re-review of #113)
            if (c.BookedBy(waiter, all) is not null) continue;
            var have = held(c);
            var need = c.NeedMb(waiter, all);
            // a member that needs nothing is held by a class at its ceiling too: a charge is cut to the ceiling, so a class over it reads
            // exactly at it, and have + 0 > ceiling let such a member pass every time (its memory is real, only its booking is 0)
            if (have + need > c.CeilingMb || (need == 0 && have >= c.CeilingMb))
                return (c, $"class '{c.Name}' is at its memory ceiling: {Canon.Mem(have)} of {Canon.Mem(c.CeilingMb)} held, " +
                           $"and this needs {Canon.Mem(need)}; it waits whatever room the host has");
            // A member that has waited past the bound keeps its room among the class: a later member that would leave it none waits,
            // whether the drained-for member fits now or not, and in whichever queue either waits. Counted only while it does not fit, it
            // was passed by the next member of another queue each time room came back, before its own queue's pass came (and in its own
            // queue by a member the queue's projection let past it). A waiter an admitted run books needs nothing and was let go above:
            // held here, it held what books it, the room the drained-for member waits on, for ever
            var drainer = all
                .Where(o => o.Id != waiter.Id && Judged(o) && c.Member(o) && Before(o, waiter) && !Yielding.LetsPass(o, waiter)
                            && Admission.InLine(o, now) >= drainAfter && c.BookedBy(o, all) is null && have + c.NeedMb(o, all) + need > c.CeilingMb)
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
    public sealed record Snapshot(string Name, long CeilingMb, long HeldMb, int Waiting, string? Source = null);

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
            result.Add(new Snapshot(c.Name, c.CeilingMb, held, waiting, c.Source));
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
        return new RunClass(name, match, ceiling.Value, path);
    }
}
