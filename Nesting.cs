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
        if (parentId is null) return new(Kind.None, null);
        var onPeer = parentId.StartsWith(PeerPrefix, StringComparison.Ordinal);
        var id = onPeer ? parentId[PeerPrefix.Length..] : parentId;
        var read = onPeer ? loadPeer : load;
        if (read is null || (onPeer && !IsRecordId(id))) return new(Kind.UnknownParent, null, onPeer);
        for (var depth = 0; depth < MaxDepth; depth++)
        {
            var r = id.Length == 0 ? null : read(id);
            if (r is null || r.IsFinished) return new(Kind.UnknownParent, null, onPeer);
            if (r.State == RunState.Queued) return new(Kind.ParentNotAdmitted, r, onPeer);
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
        if (!IsRecordId(id) || Config.MachinePhysicalHost()?.Peer is not { } store) return null;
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
            if (!read.Wait(Capacity.PeerTimeout) || read.Result is not { } r) return null;
            if (r.Schema != RunRecord.CurrentSchema || r.IsFinished) return null;
            if (!r.Hold && Clock.UtcNow - r.HeartbeatUtc > Capacity.PeerStale) return null;
            return r;
        }
        catch (AggregateException) { return null; }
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
            "(no physical-host peer, no answer in time, or no such live run); this run books as its own",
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
    /// The slots this run books in <paramref name="queue"/>: none in its slots-only hold's own queue, which
    /// the hold already has; else what it asked for.
    /// </summary>
    public static int SlotsFor(Verdict v, string queue, int asked) =>
        v.Kind == Kind.UnderSlotsHold && !v.OnPeer && v.Parent?.Queue == queue ? 0 : asked;

    /// <summary>
    /// The refusal for a slots-only hold's work that needs a slot its hold lacks (design §8 D5); null when it may wait.
    /// It books its own cores and memory, and may wait for them: no slot holder waits for those. But a slot of another queue
    /// would be waited for while the hold keeps its own, and two holds, each holding the slot the other's work waits for,
    /// would wait for ever (neither ends before its work does). So, as for a nested run, that wait is refused.
    /// </summary>
    public static KnownError? SlotRefusal(Verdict v, string queue, int slots, IReadOnlyList<AlsoQueue>? also)
    {
        if (v.Kind != Kind.UnderSlotsHold || v.Parent is not { } hold) return null;
        var held = new List<string>();
        if ((hold.AdmittedSlots ?? 0) > 0 && hold.Queue is { } q) held.Add(q);
        held.AddRange(hold.AlsoQueues?.Select(a => a.Name) ?? []);
        if (held.Count == 0) return null;
        // a peer hold's slots are the peer surface's queues: a queue of the same name here is another queue
        if (v.OnPeer) held = held.Select(h => PeerPrefix + h).ToList();
        var wanted = new List<string>();
        if (SlotsFor(v, queue, slots) > 0) wanted.Add(queue);
        wanted.AddRange(also?.Where(a => a.Slots > 0).Select(a => a.Name) ?? []);
        var missing = wanted.Where(n => !held.Contains(n)).Distinct().ToList();
        if (missing.Count == 0) return null;
        var lacks = string.Join(", ", missing.Select(m => $"'{m}'"));
        var has = string.Join(", ", held.Select(h => $"'{h}'"));
        return new KnownError(
            $"nested-needs-slot: this run is the work of hold {(v.OnPeer ? PeerPrefix : "")}{hold.Id}, which holds a slot of {has} but none of {lacks}; it may not " +
            "wait for a slot while its hold keeps one, or two such holds could wait on each other for ever",
            [
                $"Have the hold book {lacks} too (--also-queue on the hold), so this run need not wait for it.",
                "Or run this one outside the hold's work: env -u TMAN_RUN_ID tman run ...",
            ],
            Runner.ExitRefused);
    }
}
