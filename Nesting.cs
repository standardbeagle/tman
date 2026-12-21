namespace Tman;

/// <summary>
/// What a run's <c>TMAN_RUN_ID</c> buys it (design §8 I1, gaps 9 and 12). A nested run books nothing of
/// its own: no queue, no project slot, no ceiling, because its parent's booking already covers it. That is
/// only true when the parent is a live run that books cost. Before this, any value nested, so a made-up id
/// (the CI hook's old <c>ci-&lt;runner&gt;</c>, or anyone's) skipped every queue, booking and the ceiling.
/// <list type="bullet">
/// <item><see cref="Kind.UnderBooking"/>: the parent (or the run it nests under, up the chain) is live and
/// books cores or memory; or it is a run tman started un-nested with no booking (no queue) whose tree is
/// inside its own memory scope (<see cref="Confinement.MemScopeEnvVar"/> names it), which a nested run never
/// leaves, so the whole tree stays under that run's ceiling. Nested as before.</item>
/// <item><see cref="Kind.UnboundedParent"/>: the parent is such an unbooked run with no scope of its own (no
/// limit, no systemd user session, Windows): nothing bounds its tree, so the run books as its own
/// (<c>parent-unbounded</c>).</item>
/// <item><see cref="Kind.UnderSlotsHold"/>: the parent is a live hold that books no cores and no memory,
/// only a slot (BeagleTerm's agent holds). The run books its own cores and memory and keeps the ceiling;
/// it skips only the slot of its hold's queue, which the hold already has.</item>
/// <item><see cref="Kind.ParentNotAdmitted"/>: the parent still waits in its queue and books nothing yet.
/// The run books as its own.</item>
/// <item><see cref="Kind.UnknownParent"/>: no live record has the id (made up, ended, archived). The run
/// books as its own, and says <c>unknown-parent</c>.</item>
/// </list>
/// </summary>
internal static class Nesting
{
    internal enum Kind { None, UnderBooking, UnderSlotsHold, ParentNotAdmitted, UnknownParent, UnboundedParent }

    /// <summary>The verdict, and the record it rests on: the booking parent, or the slots-only hold.</summary>
    internal sealed record Verdict(Kind Kind, RunRecord? Parent, bool OnPeer = false)
    {
        /// <summary>True when the run books nothing of its own and keeps its parent's scope.</summary>
        public bool Nested => Kind == Kind.UnderBooking;

        /// <summary>
        /// The queues whose slots the runs this one is part of hold (<see cref="HeldAlong"/>): a peer's prefixed with
        /// <see cref="PeerPrefix"/>. The run never books one of them again, and never waits for another while any is held.
        /// </summary>
        public IReadOnlyList<string> Held { get; init; } = [];
    }

    /// <summary>How far up a chain of nested runs the walk goes before it gives up and calls the parent unknown.</summary>
    internal const int MaxDepth = 16;

    /// <summary>
    /// Decides from the claimed parent id, a reader of live records (null for an id no live record has) and
    /// the memory scope this process is in (<see cref="Confinement.MemScopeEnvVar"/>, or null). A nested run
    /// books nothing, so its booking is its parent's: the walk goes up through nested runs to the first that
    /// books, or to a hold, or to a run tman started un-nested, which covers its tree only from inside its own scope.
    /// </summary>
    /// <remarks>
    /// <c>peer:&lt;id&gt;</c> names a record of the physical-host peer surface (<see cref="PhysicalHost.Peer"/>): a Windows
    /// runner's CI hold is booked in the WSL surface's tman, while the job's steps run on the Windows surface. That
    /// record is read through <paramref name="loadPeer"/> (the peer's store, within <see cref="Capacity.PeerTimeout"/>),
    /// and the walk stays on the peer from there. No peer reader, or a peer that cannot be read: the parent is unknown.
    /// A peer's unbooked run is never this surface's scope, so it covers nothing here.
    /// </remarks>
    public static Verdict Decide(string? parentId, Func<string, RunRecord?> load, string? memScope = null,
        Func<string, RunRecord?>? loadPeer = null)
    {
        var v = DecideKind(parentId, load, memScope, loadPeer);
        return v.Kind is Kind.UnderBooking or Kind.UnderSlotsHold or Kind.UnboundedParent
            ? v with { Held = HeldAlong(parentId, load, loadPeer) }
            : v;
    }

    /// <summary>
    /// A record the arbiter has admitted. Admission stamps <see cref="RunRecord.AdmittedUtc"/> and leaves the state Queued; the
    /// runner saves Running only once it has started the child, so a child that re-enters tman at once reads that shape.
    /// </summary>
    internal static bool IsAdmitted(RunRecord r) => r.State != RunState.Queued || r.AdmittedUtc is not null;

    static Verdict DecideKind(string? parentId, Func<string, RunRecord?> load, string? memScope, Func<string, RunRecord?>? loadPeer)
    {
        if (parentId is null) return new(Kind.None, null);
        var onPeer = parentId.StartsWith(PeerPrefix, StringComparison.Ordinal);
        var id = onPeer ? parentId[PeerPrefix.Length..] : parentId;
        var read = onPeer ? loadPeer : load;
        if (read is null || (onPeer && !IsRecordId(id))) return new(Kind.UnknownParent, null, onPeer);
        for (var depth = 0; depth < MaxDepth; depth++)
        {
            var r = id.Length == 0 ? null : read(id);
            if (r is null || r.IsFinished) return new(Kind.UnknownParent, null, onPeer);
            if (!IsAdmitted(r)) return new(Kind.ParentNotAdmitted, r, onPeer);
            if ((r.AdmittedCores ?? 0) > 0 || (r.AdmittedMemMb ?? 0) > 0) return new(Kind.UnderBooking, r, onPeer);
            if (r.Hold) return new(Kind.UnderSlotsHold, r, onPeer);
            if (r.ParentId is not { } up)
                return !onPeer && InScopeOf(memScope, r.Id) ? new(Kind.UnderBooking, r) : new(Kind.UnboundedParent, r, onPeer);
            id = up;
        }
        return new(Kind.UnknownParent, null, onPeer);
    }

    /// <summary>The prefix of a parent id that lives in the physical-host peer surface's tman.</summary>
    internal const string PeerPrefix = "peer:";

    /// <summary>A record id as tman mints them (hex), so a peer id can never be a path.</summary>
    internal static bool IsRecordId(string id) => id.Length is > 0 and <= 64 && id.All(Uri.IsHexDigit);

    /// <summary>
    /// The live record <paramref name="id"/> in the physical-host peer's store, or null: no peer configured, no answer
    /// within <see cref="Capacity.PeerTimeout"/> (a stopped distro), no such record, a finished one, or a run whose
    /// heartbeat is older than <see cref="Capacity.PeerStale"/>. Null is never proof the parent ended, only that it
    /// cannot be shown live, and an unproven parent covers nothing.
    /// </summary>
    public static RunRecord? LoadPeer(string id)
    {
        PeerMiss = null;
        var r = ReadPeer(id, out var miss);
        PeerMiss = miss;
        return r;
    }

    /// <summary>Why the last <see cref="LoadPeer"/> showed nothing, in words for the note; null when it showed a record.</summary>
    [ThreadStatic] internal static string? PeerMiss;

    static RunRecord? ReadPeer(string id, out string? miss)
    {
        miss = null;
        if (!IsRecordId(id)) { miss = "not a record id"; return null; }
        if (Config.MachinePhysicalHost()?.Peer is not { } store) { miss = "no physical-host peer is configured"; return null; }
        var read = Task.Run(() =>
        {
            try
            {
                using var reader = new StreamReader(Store.OpenForRead(Path.Combine(store, "runs", id + ".json")));
                return System.Text.Json.JsonSerializer.Deserialize(reader.ReadToEnd(), RunRecordJsonContext.Default.RunRecord);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { return null; }
        });
        try
        {
            if (!read.Wait(Capacity.PeerTimeout)) { miss = $"the peer store did not answer within {Canon.Duration(Capacity.PeerTimeout)}"; return null; }
            if (read.Result is not { } r) { miss = "the peer store has no such record"; return null; }
            // a record another tman version wrote may mean something else by its fields: never read as proof, and said so
            // a joint waiter is saved as its own schema while it waits (Store), and it is a queued parent: read, and judged not admitted
            if (r.Schema is not (RunRecord.CurrentSchema or RunRecord.JointWaitingSchema))
            {
                miss = $"the peer's record is schema {r.Schema} and this tman reads {RunRecord.CurrentSchema} (run the same tman on both surfaces)";
                return null;
            }
            if (r.IsFinished) { miss = "the peer's run has ended"; return null; }
            if (!r.Hold && Clock.UtcNow - r.HeartbeatUtc > Capacity.PeerStale) { miss = "the peer's run has not beaten its heartbeat lately"; return null; }
            return r;
        }
        catch (AggregateException) { miss = "the peer store could not be read"; return null; }
    }

    /// <summary>
    /// True when <paramref name="memScope"/> is the memory scope run <paramref name="id"/> made for its tree: the systemd
    /// unit <c>tman-&lt;id&gt;.scope</c>, or a cgroup leaf whose last segment is <c>tman-&lt;id&gt;</c> (Confinement names both).
    /// </summary>
    internal static bool InScopeOf(string? memScope, string id)
    {
        if (memScope is not { Length: > 0 } s) return false;
        var name = $"tman-{id}";
        var last = s.TrimEnd('/');
        last = last[(last.LastIndexOf('/') + 1)..];
        return last == name || last == name + ".scope";
    }

    /// <summary>
    /// Every slot held by the runs a run started under <paramref name="parentId"/> is part of: its parent, and up from there
    /// through <see cref="RunRecord.ParentId"/> (a nested run's booking parent, or the hold whose same work it is) and
    /// <see cref="RunRecord.OuterId"/> (the hold or unbooked run whose work it is). Each of those ends only after this run does,
    /// so a slot any of them holds is one this run already has, and a slot it would wait for is waited for while they keep theirs.
    /// A peer's records are read from the peer and their queues prefixed; a record not yet admitted holds nothing.
    /// </summary>
    internal static List<string> HeldAlong(string? parentId, Func<string, RunRecord?> load, Func<string, RunRecord?>? loadPeer)
    {
        var held = new List<string>();
        var seen = new HashSet<string>();
        var todo = new Queue<string>();
        if (parentId is { Length: > 0 }) todo.Enqueue(parentId);
        while (todo.Count > 0 && seen.Count < MaxDepth)
        {
            var full = todo.Dequeue();
            if (!seen.Add(full)) continue;
            var onPeer = full.StartsWith(PeerPrefix, StringComparison.Ordinal);
            var id = onPeer ? full[PeerPrefix.Length..] : full;
            var read = onPeer ? loadPeer : load;
            if (read is null || id.Length == 0 || (onPeer && !IsRecordId(id))) continue;
            if (read(id) is not { } r || r.IsFinished || !IsAdmitted(r)) continue;
            var prefix = onPeer ? PeerPrefix : "";
            foreach (var h in NestedSlot.HeldBy(r))
                if (!held.Contains(prefix + h)) held.Add(prefix + h);
            foreach (var up in new[] { r.ParentId, r.OuterId })
            {
                if (up is not { Length: > 0 }) continue;
                // a peer record's ids are the peer's own; one that names a peer of the peer leaves both surfaces, and is not followed
                if (onPeer) { if (!up.StartsWith(PeerPrefix, StringComparison.Ordinal)) todo.Enqueue(PeerPrefix + up); }
                else todo.Enqueue(up);
            }
        }
        return held;
    }

    /// <summary>
    /// <paramref name="memScope"/> (<see cref="Confinement.MemScopeEnvVar"/>) when this process is in fact inside that scope, by
    /// <paramref name="ownCgroup"/> (the text of /proc/self/cgroup); else null. The variable is a string any caller can set, and
    /// a scope named but not entered would let a run skip its queue, booking and ceiling as if its parent's scope held it.
    /// </summary>
    internal static string? ProvenScope(string? memScope, string? ownCgroup)
    {
        if (memScope is not { Length: > 0 } || ownCgroup is null) return null;
        var name = memScope.TrimEnd('/');
        name = name[(name.LastIndexOf('/') + 1)..];
        if (name.Length == 0) return null;
        foreach (var line in ownCgroup.Split('\n'))
        {
            // hierarchy-id:controllers:path, and a path may itself hold ':'
            var parts = line.Split(':', 3);
            if (parts.Length == 3 && parts[2].Split('/').Contains(name)) return memScope;
        }
        return null;
    }

    /// <summary>/proc/self/cgroup, or null where there is none (not Linux) or it cannot be read.</summary>
    internal static string? OwnCgroup()
    {
        if (!OperatingSystem.IsLinux()) return null;
        try { return File.ReadAllText("/proc/self/cgroup"); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// How long a run waits for its parent's record to appear. An unqueued parent saves its record only once its child
    /// has started (the record carries the child's pid and start), so a child that re-enters tman at once can look before
    /// it is there: CI saw exactly that, and the run booked as its own beside a live parent.
    /// </summary>
    internal static readonly TimeSpan ParentSaveWait = TimeSpan.FromSeconds(2);

    /// <summary>
    /// The record with this id (an archived one is an ended run, which the walk reads as no parent), or null. An id this
    /// store issued with no record yet is waited for, up to <see cref="ParentSaveWait"/>: its run exists and is about to
    /// save. Any other id is answered at once, so a made-up or foreign one costs nothing.
    /// </summary>
    public static RunRecord? LoadLive(string id) => LoadLive(id, ParentSaveWait);

    internal static RunRecord? LoadLive(string id, TimeSpan wait)
    {
        // never a path component unless it is an id (the record's file name is the id): anything else is looked for among the records
        if (!IsRecordId(id)) return Store.LoadLive().FirstOrDefault(r => r.Id == id);
        var until = DateTime.UtcNow + wait;
        while (true)
        {
            if (Store.Load(id) is { } r) return r;
            if (!Store.Issued(id) || DateTime.UtcNow >= until) return null;
            Thread.Sleep(20);
        }
    }

    /// <summary>
    /// What tman says about a run that is not nested though it named a parent; null when there is nothing to say.
    /// </summary>
    public static string? Note(Verdict v, string? parentId) => v.Kind switch
    {
        Kind.UnknownParent when v.OnPeer =>
            $"tman: unknown-parent: {Runner.ParentIdEnvVar}={parentId} cannot be shown live on the peer surface " +
            $"({PeerMiss ?? "no physical-host peer, no answer in time, or no such live run"}); this run books as its own",
        Kind.UnknownParent =>
            $"tman: unknown-parent: {Runner.ParentIdEnvVar}={parentId} names no live run; this run books as its own",
        Kind.ParentNotAdmitted =>
            $"tman: parent-not-admitted: run {parentId} still waits in '{v.Parent?.Queue}'; this run books as its own",
        Kind.UnboundedParent =>
            $"tman: parent-unbounded: run {parentId} books nothing and has no memory scope of its own to hold its tree; this run books as its own",
        Kind.UnderSlotsHold =>
            $"tman: hold {v.Parent?.Id} books a slot of '{v.Parent?.Queue}' and no cores or memory: this run books its own cores and memory, not that slot",
        _ => null,
    };

    /// <summary>
    /// The slots this run books in <paramref name="queue"/>: none in a queue whose slot the runs it is part of hold
    /// (<see cref="Verdict.Held"/>), which it already has; else what it asked for.
    /// </summary>
    public static int SlotsFor(Verdict v, string queue, int asked) => v.Held.Contains(queue) ? 0 : asked;

    /// <summary>The also-queues this run books: those whose slot the runs it is part of do not hold already; null for none.</summary>
    public static IReadOnlyList<AlsoQueue>? AlsoFor(Verdict v, IReadOnlyList<AlsoQueue>? also) =>
        also?.Where(a => !v.Held.Contains(a.Name)).ToList() is { Count: > 0 } left ? left : null;

    /// <summary>
    /// The refusal for a run that books as its own under a live parent whose tree holds a slot (a slots-only hold, or a run that
    /// books nothing and has no scope of its own, or what they are part of) when it needs a slot none of them holds (design §8 D5);
    /// null when it may wait. It books its own cores and memory, and may wait for them: no slot holder waits for those. But a slot
    /// of another queue would be waited for while the parent keeps its own, and two parents, each holding the slot the other's
    /// child waits for, would wait for ever (neither ends before its child does). So, as for a nested run, that wait is refused.
    /// </summary>
    public static KnownError? SlotRefusal(Verdict v, string queue, int slots, IReadOnlyList<AlsoQueue>? also)
    {
        if (v.Kind is not (Kind.UnderSlotsHold or Kind.UnboundedParent) || v.Parent is not { } parent || v.Held.Count == 0) return null;
        var wanted = new List<string>();
        if (SlotsFor(v, queue, slots) > 0) wanted.Add(queue);
        wanted.AddRange(AlsoFor(v, also)?.Where(a => a.Slots > 0).Select(a => a.Name) ?? []);
        var missing = wanted.Distinct().Select(n => new AlsoQueue { Name = n }).ToList();
        return NestedSlot.Refusal(parent, v.Held, missing, v.OnPeer ? PeerPrefix : "");
    }
}
