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
/// <item><see cref="Kind.UnderUnqueued"/>: the parent is a live run that joined no queue and has no scope this run is in (no limit,
/// no systemd user session, Windows). The run joins no queue either and books nothing, which <c>--no-queue</c> would give it too, and
/// keeps its own limits and the ceiling. In 0.28.4 it queued for itself: bt-e2e's run on Windows joins no queue because its room is
/// reserved by a hold on the other surface, and its own servers then waited behind that reservation until the run gave up.</item>
/// <item><see cref="Kind.UnboundedParent"/>: the parent joined a queue but books no cores or memory there (a slot alone), or is
/// such an unbooked run on the peer: the run books as its own (<c>parent-unbounded</c>).</item>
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
    internal enum Kind { None, UnderBooking, UnderUnqueued, UnderSlotsHold, ParentNotAdmitted, UnknownParent, UnboundedParent }

    /// <summary>The verdict, and the record it rests on: the booking parent, or the slots-only hold.</summary>
    internal sealed record Verdict(Kind Kind, RunRecord? Parent, bool OnPeer = false)
    {
        /// <summary>True when the run joins no queue and books nothing of its own: it is its parent's work.</summary>
        public bool Nested => Kind is Kind.UnderBooking or Kind.UnderUnqueued;

        /// <summary>True when what its parent books, or its parent's scope, bounds the run too, so the machine's run-ceiling is not applied again.</summary>
        public bool Bounded => Kind == Kind.UnderBooking;

        /// <summary>
        /// The queues whose slots the runs this one is part of hold (<see cref="HeldAlong"/>): a peer's prefixed with
        /// <see cref="PeerPrefix"/>. The run never books one of them again, and never waits for another while any is held.
        /// </summary>
        public IReadOnlyList<string> Held { get; init; } = [];

        /// <summary>False when <see cref="HeldAlong"/> stopped at its bound with runs still above: what they hold is not known.</summary>
        public bool HeldComplete { get; init; } = true;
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
        if (v.Kind is not (Kind.UnderBooking or Kind.UnderUnqueued or Kind.UnderSlotsHold or Kind.UnboundedParent)) return v;
        var held = HeldAlong(parentId, load, loadPeer, out var complete);
        return v with { Held = held, HeldComplete = complete };
    }

    /// <summary>
    /// A record the arbiter has admitted. Admission stamps <see cref="RunRecord.AdmittedUtc"/> and leaves the state Queued; the
    /// runner saves Running only once it has started the child, so a child that re-enters tman at once reads that shape.
    /// </summary>
    internal static bool IsAdmitted(RunRecord r) => r.State != RunState.Queued || r.AdmittedUtc is not null;

    static Verdict DecideKind(string? parentId, Func<string, RunRecord?> load, string? memScope, Func<string, RunRecord?>? loadPeer)
    {
        if (parentId is null) return new(Kind.None, null);
        // each hop is read where its id says it lives: a step nested under `peer:<hold>` keeps that id as its ParentId, so its own
        // child's walk crosses to the peer at that hop. On the peer, ids are the peer's own; one naming a peer of the peer is not followed
        var onPeer = false;
        var next = parentId;
        RunRecord? unqueued = null;   // the nearest run on the walk, live on this surface, that joined no queue
        for (var depth = 0; depth < MaxDepth; depth++)
        {
            var crosses = next.StartsWith(PeerPrefix, StringComparison.Ordinal);
            if (crosses && onPeer) return new(Kind.UnknownParent, null, true);
            onPeer |= crosses;
            var id = crosses ? next[PeerPrefix.Length..] : next;
            var read = onPeer ? loadPeer : load;
            if (read is null || id.Length == 0 || (onPeer && !IsRecordId(id))) return new(Kind.UnknownParent, null, onPeer);
            PeerMissId = onPeer ? PeerPrefix + id : null;
            PeerUnanswered = false;
            var r = read(id);
            // a peer that did not answer has said nothing: asked again before its run is read as no parent, which would queue this one
            for (var asked = 1; r is null && onPeer && PeerUnanswered && asked < PeerAsks; asked++)
            {
                Thread.Sleep(PeerAskAgainAfter);
                PeerUnanswered = false;
                r = read(id);
            }
            if (r is null && PeerUnanswered)
            {
                // a run here that joined no queue nests its steps whatever stands above it: one that named its reservation on the peer
                // must not be worse off, while the peer is silent, than one that named nothing (bt-e2e's servers)
                if (unqueued is not null) return new(Kind.UnderUnqueued, unqueued);
                PeerMiss = $"{PeerMiss}, asked {PeerAsks} times";
            }
            if (r is null || r.IsFinished) return new(Kind.UnknownParent, null, onPeer);
            if (!IsAdmitted(r)) return new(Kind.ParentNotAdmitted, r, onPeer);
            if ((r.AdmittedCores ?? 0) > 0 || (r.AdmittedMemMb ?? 0) > 0) return new(Kind.UnderBooking, r, onPeer);
            if (r.Hold) return new(Kind.UnderSlotsHold, r, onPeer);
            if (!onPeer && r.Queue is null) unqueued ??= r;
            if (r.ParentId is not { } up)
                return onPeer ? new(Kind.UnboundedParent, r, true)
                    : InScopeOf(memScope, r.Id) ? new(Kind.UnderBooking, r)
                    : r.Queue is null ? new(Kind.UnderUnqueued, r) : new(Kind.UnboundedParent, r);
            next = up;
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

    /// <summary>True when the last <see cref="LoadPeer"/> got no answer (too slow, unreadable), which says nothing of the record; false when it did.</summary>
    [ThreadStatic] internal static bool PeerUnanswered;

    /// <summary>How often a peer that does not answer is asked in all, and the pause between: a busy or waking distro answers within seconds.</summary>
    internal const int PeerAsks = 3;
    internal static TimeSpan PeerAskAgainAfter = TimeSpan.FromSeconds(1);

    /// <summary>The peer id the walk last asked for, so the note names the record that could not be shown, an ancestor's included.</summary>
    [ThreadStatic] internal static string? PeerMissId;

    static RunRecord? ReadPeer(string id, out string? miss)
    {
        if (!IsRecordId(id)) { miss = "not a record id"; return null; }
        if (Config.MachinePhysicalHost()?.Peer is not { } store) { miss = "no physical-host peer is configured"; return null; }
        return ReadPeer(store, id, WslPeer.Read, out miss, out _);   // a release under way is judged where the run looks again (PeerParentGoing)
    }

    /// <summary>
    /// The record from <paramref name="store"/>, or through <paramref name="insideWsl"/> when the store's path gives no answer.
    /// <paramref name="releasing"/>: whether a release has just marked it, which only the read inside the distro says; null from the path.
    /// </summary>
    internal static RunRecord? ReadPeer(string store, string id, Func<string, string, WslPeer.Answer?> insideWsl, out string? miss, out bool? releasing)
    {
        releasing = null;
        var record = ReadPeerFile(store, id, out miss);
        // no answer from the path. A WSL store may still answer inside its distro (a scheduled task has no share)
        return miss is null ? LivePeer(record, out miss) : ReadPeerInside(store, id, insideWsl, miss, out miss, out releasing);
    }

    /// <summary>The record as <paramref name="insideWsl"/> reads it, where the store's path did not say enough (<paramref name="why"/>).</summary>
    static RunRecord? ReadPeerInside(string store, string id, Func<string, string, WslPeer.Answer?> insideWsl, string why, out string? miss, out bool? releasing)
    {
        releasing = null;
        var inside = insideWsl(store, id);
        if (inside is not { Miss: null })
        {
            PeerUnanswered = true;
            miss = inside is null ? why : $"{why}; {inside.Miss}";
            return null;
        }
        releasing = inside.Releasing;
        return LivePeer(inside.Record, out miss);
    }

    /// <summary><paramref name="record"/> when it shows a live run this tman can read; else null, and why.</summary>
    static RunRecord? LivePeer(RunRecord? record, out string? miss)
    {
        miss = null;
        if (record is not { } r) { miss = "the peer store has no such record"; return null; }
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

    /// <summary>The record's file, or null when the store answered that it has none; <paramref name="miss"/> when it did not answer.</summary>
    static RunRecord? ReadPeerFile(string store, string id, out string? miss)
    {
        miss = null;
        var read = Task.Run(() =>
        {
            try
            {
                using var reader = new StreamReader(Store.OpenForRead(Path.Combine(store, "runs", id + ".json")));
                return (Record: System.Text.Json.JsonSerializer.Deserialize(reader.ReadToEnd(), RunRecordJsonContext.Default.RunRecord), Answered: true);
            }
            catch (FileNotFoundException) { return (Record: null, Answered: true); }
            // a store that is not there (a stopped distro), a share that failed, or a record read while it was replaced: no answer
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { return (Record: null, Answered: false); }
        });
        try
        {
            if (!read.Wait(Capacity.PeerTimeout)) miss = $"the peer store did not answer within {Canon.Duration(Capacity.PeerTimeout)}";
            else if (!read.Result.Answered) miss = "the peer store could not be read";
            else return read.Result.Record;
        }
        catch (AggregateException) { miss = "the peer store could not be read"; }
        return null;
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
    internal static List<string> HeldAlong(string? parentId, Func<string, RunRecord?> load, Func<string, RunRecord?>? loadPeer) =>
        HeldAlong(parentId, load, loadPeer, out _);

    /// <inheritdoc cref="HeldAlong(string?, Func{string, RunRecord?}, Func{string, RunRecord?}?)"/>
    /// <param name="complete">False when the walk stopped at <see cref="MaxDepth"/> records with more above: the list may lack slots.</param>
    internal static List<string> HeldAlong(string? parentId, Func<string, RunRecord?> load, Func<string, RunRecord?>? loadPeer, out bool complete)
    {
        var outer = s_shortWaitsEnd;
        s_shortWaitsEnd ??= DateTime.UtcNow + ParentSaveWait;
        try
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
            complete = todo.All(seen.Contains);
            return held;
        }
        finally { s_shortWaitsEnd = outer; }
    }

    /// <summary>
    /// <paramref name="memScope"/> (<see cref="Confinement.MemScopeEnvVar"/>) when this process is in fact inside that scope, by
    /// <paramref name="ownCgroup"/> (the text of /proc/self/cgroup); else null. The variable is a string any caller can set, and
    /// a scope named but not entered would let a run skip its queue, booking and ceiling as if its parent's scope held it.
    /// Only the hierarchy that holds memory is read: the unified one (<c>0::</c>), or a v1 line whose controllers include
    /// <c>memory</c>, never a named one such as <c>name=systemd</c>, which any process can be moved in. Inside a cgroup namespace
    /// the path is the namespace's own (<c>/</c> at its root), which cannot show an outer scope: <paramref name="why"/> says so.
    /// The scope is matched whole: a leaf by its full path, a unit only where systemd puts one (below the user manager, in
    /// slices). A last segment alone matched any directory of that name this user could make, in another unit's delegated cgroup.
    /// </summary>
    internal static string? ProvenScope(string? memScope, string? ownCgroup, out string? why)
    {
        why = null;
        if (memScope is not { Length: > 0 } || ownCgroup is null) return null;
        var scope = memScope.TrimEnd('/');
        if (scope.Length == 0) return null;
        string? path = null;
        var v1 = false;
        foreach (var line in ownCgroup.Split('\n'))
        {
            // hierarchy-id:controllers:path, and a path may itself hold ':'
            var parts = line.TrimEnd('\r').Split(':', 3);
            if (parts.Length != 3) continue;
            if (parts[0] == "0" && parts[1].Length == 0) path ??= parts[2];
            else if (parts[1].Split(',').Contains("memory")) (path, v1) = (parts[2], true);
        }
        if (path is null) { why = "this process's memory cgroup could not be read"; return null; }
        var segments = path.TrimEnd('/').Split('/');
        if (scope.Contains('/'))
        {
            // a cgroup leaf (Confinement.WrapInMemLeaf): its whole path, never its last segment, which a directory made
            // anywhere this user may write could share
            var mount = v1 ? "/sys/fs/cgroup/memory" : "/sys/fs/cgroup";
            if (!scope.StartsWith(mount + "/", StringComparison.Ordinal)) return null;
            var rel = scope[mount.Length..];
            if (path == rel || path.StartsWith(rel + "/", StringComparison.Ordinal)) return memScope;
        }
        else
        {
            // a systemd scope unit (tman-<id>.scope): systemd places a scope in slices, under the user manager, so only slices and
            // that manager are above it. A directory of the same name made inside some other unit's delegated cgroup is not it
            var at = Array.IndexOf(segments, scope);
            if (at > 0 && segments[1..at].All(s => s.EndsWith(".slice", StringComparison.Ordinal) || IsUserManager(s))) return memScope;
        }
        if (path is "/" or "") why = "this process's cgroup path is '/', as inside a cgroup namespace, which cannot show the parent's scope";
        return null;
    }

    /// <summary>
    /// The run of <paramref name="live"/> this process works for, by what tman recorded and the kernel shows: it is in the memory scope that run
    /// made (<paramref name="provenScope"/>, from <see cref="ProvenScope(string?, string?)"/>), or below the command that run started or the
    /// process its hold is held for, each matched by pid and start. Null where neither shows it, whatever <c>TMAN_RUN_ID</c> says. Ancestry is read
    /// on Linux only, where a process whose parent is gone is handed on, so a reused pid is never taken for a parent.
    /// </summary>
    internal static string? ProvenOuter(string? provenScope, IReadOnlyCollection<RunRecord> live)
    {
        if (provenScope is not null && live.FirstOrDefault(r => !r.IsFinished && InScopeOf(provenScope, r.Id)) is { } scoped) return scoped.Id;
        // deep enough for any tree a build makes, and bounded whatever /proc says
        var pid = ProcUtil.ParentOf(Environment.ProcessId);
        for (var up = 0; up < 128 && pid is > 1; up++, pid = ProcUtil.ParentOf(pid.Value))
        {
            var at = pid.Value;
            if (live.FirstOrDefault(r => !r.IsFinished
                    && (r.Pid == at && ProcUtil.Identify(at, r.ChildStartUtc, r.ChildStartTicks) == ProcessIdentity.Mine
                        || r.Hold && r.OwnerPid == at && ProcUtil.Identify(at, r.OwnerStartUtc, r.OwnerStartTicks) == ProcessIdentity.Mine)) is { } outer) return outer.Id;
        }
        return null;
    }

    /// <summary><see cref="ProvenOuter(string?, IReadOnlyCollection{RunRecord})"/> for a process that says it is a run's work; null for any other.</summary>
    internal static string? ProvenOuter()
    {
        if (Environment.GetEnvironmentVariable(Runner.ParentIdEnvVar) is not { Length: > 0 }) return null;
        try { return ProvenOuter(ProvenScope(Environment.GetEnvironmentVariable(Confinement.MemScopeEnvVar), OwnCgroup()), Store.LoadLive()); }
        catch (Exception e)
        {
            // only a record of what a start-now would delay reads it (scheduling.md §3, S6): no proof, and the run starts all the same
            Measured.Fault("proven-outer", e, DateTime.UtcNow);
            return null;
        }
    }

    /// <summary>The cgroup of a systemd user manager, <c>user@&lt;uid&gt;.service</c>, where every scope it starts lives below.</summary>
    static bool IsUserManager(string segment) =>
        segment.StartsWith("user@", StringComparison.Ordinal) && segment.EndsWith(".service", StringComparison.Ordinal)
        && segment.Length > "user@.service".Length && segment[5..^8].All(char.IsAsciiDigit);

    /// <inheritdoc cref="ProvenScope(string?, string?, out string?)"/>
    internal static string? ProvenScope(string? memScope, string? ownCgroup) => ProvenScope(memScope, ownCgroup, out _);

    /// <summary>Why the scope TMAN_MEM_SCOPE named was not shown to hold this process, for the parent-unbounded note; null for no reason worth saying.</summary>
    [ThreadStatic] internal static string? ScopeMiss;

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
    /// <remarks>
    /// Inside <see cref="HeldAlong"/> the short waits of a whole walk end together, <see cref="ParentSaveWait"/> after it began: an
    /// ancestor that ended and was compacted leaves an issued id with no record, and each one paid the full wait. A start under way
    /// says so with its mark (<see cref="Store.IsStarting"/>), which is still waited for.
    /// </remarks>
    public static RunRecord? LoadLive(string id) =>
        LoadLive(id, s_shortWaitsEnd is { } end ? Max(TimeSpan.Zero, end - DateTime.UtcNow) : ParentSaveWait);

    static TimeSpan Max(TimeSpan a, TimeSpan b) => a > b ? a : b;

    /// <summary>When the short waits of the walk in progress on this thread end; null outside a walk.</summary>
    [ThreadStatic] static DateTime? s_shortWaitsEnd;

    internal static RunRecord? LoadLive(string id, TimeSpan wait) => LoadLive(id, wait, ParentStartDeadline);

    /// <summary>
    /// How long a run waits for a parent that has said it is starting (<see cref="Store.MarkStarting"/>) to save its record. A
    /// thread pool can stall a runner 8-20 s under load; past this the run stops as an infrastructure fault rather than book as
    /// its own beside a parent that exists, which would wait on that parent's own slot.
    /// </summary>
    internal static TimeSpan ParentStartDeadline = TimeSpan.FromSeconds(60);

    internal static RunRecord? LoadLive(string id, TimeSpan wait, TimeSpan startDeadline)
    {
        // never a path component unless it is an id (the record's file name is the id): anything else is looked for among the records
        if (!IsRecordId(id)) return Store.LoadLive().FirstOrDefault(r => r.Id == id);
        var start = DateTime.UtcNow;
        while (true)
        {
            if (Store.Load(id) is { } r) return r;
            if (!Store.Issued(id)) return null;
            var waited = DateTime.UtcNow - start;
            // an issued id with no record and no start under way is a run that ended and was compacted, or never started
            if (!Store.IsStarting(id) && waited >= wait) return null;
            if (Store.IsStarting(id) && waited >= startDeadline)
                throw new KnownError(
                    $"parent-unsaved: run {id} says it is starting but has not saved its record in {Canon.Duration(startDeadline)}; " +
                    "this run cannot tell what its parent books, and will not book beside it",
                    ["Run it again once the parent's record is there (tman ls), or as a run of its own: env -u TMAN_RUN_ID tman run ..."],
                    Runner.ExitStoppedByTman);
            Thread.Sleep(20);
        }
    }

    /// <summary>
    /// Closes the race between a release and a run about to nest under the hold (design §8 I1a): the run has written its starting
    /// mark naming <paramref name="parentId"/> (<see cref="Store.MarkStarting"/>), and now looks for a release under way. The
    /// release marks itself first and then looks for marks (<c>tman release</c>), so of two that cross, at least one sees the
    /// other: a release that sees the mark is refused, and a run that sees the release stops here as an infrastructure fault
    /// (exit 75), never running unpaid under a hold that has gone. A parent that has ended since the walk read it is the same.
    /// A <c>peer:</c> parent is looked at in the peer's store, where its release marks itself and then reads this store's marks
    /// (<see cref="PeerWorkUnder"/>): the same two writes and two reads across the surfaces. A peer that cannot be read now
    /// cannot show the hold still holds, and stops the run too.
    /// </summary>
    internal static void VerifyParentStillHolds(string? parentId)
    {
        if (parentId is not { Length: > 0 }) return;
        string? going;
        if (parentId.StartsWith(PeerPrefix, StringComparison.Ordinal)) going = PeerParentGoing(parentId[PeerPrefix.Length..]);
        else
        {
            // never a path component unless it is an id, or the name of a live record's own file
            var live = IsRecordId(parentId) ? Store.Load(parentId) : Store.LoadLive().FirstOrDefault(r => r.Id == parentId);
            going = live is not { IsFinished: false } ? "has ended"
                : Store.IsReleasing(live.Id) ? "was being released when this run looked (that release may yet be refused)" : null;
        }
        if (going is null) return;
        throw new KnownError(
            $"parent-released: run {parentId}, which this run would nest under, {going}; " +
            "this run will not run as its work with nothing paying for it",
            ["Run it again: under a live parent it nests, and with none it books as its own"],
            Runner.ExitStoppedByTman);
    }

    /// <summary>Why the peer's hold <paramref name="id"/> cannot be shown to still hold, or null when it does. A peer that does not answer is asked again.</summary>
    static string? PeerParentGoing(string id)
    {
        for (var asked = 1; ; asked++)
        {
            var going = PeerParentGoing(id, out var answered);
            if (answered || asked >= PeerAsks) return going;
            Thread.Sleep(PeerAskAgainAfter);
        }
    }

    static string? PeerParentGoing(string id, out bool answered)
    {
        answered = true;
        if (!IsRecordId(id)) return "is not a record id the peer can be asked about";
        if (Config.MachinePhysicalHost()?.Peer is not { } store) return "cannot be asked about: no physical-host peer is configured";
        return PeerParentGoing(store, id, WslPeer.Read, out answered);
    }

    /// <summary>
    /// The marks are read before the record, each within its own time: a share that hangs on the first must still leave the
    /// read inside the distro its turn, which looks at both. A record alone does not show the hold still holds.
    /// </summary>
    internal static string? PeerParentGoing(string store, string id, Func<string, string, WslPeer.Answer?> insideWsl, out bool answered)
    {
        answered = true;
        const string BeingReleased = "was being released when this run looked (that release may yet be refused)";
        var marked = PeerMarkedReleasing(store, id);
        if (marked is true) return BeingReleased;
        PeerUnanswered = false;
        var live = ReadPeer(store, id, insideWsl, out var miss, out var releasing);
        // the path gave the record and not its marks (one file reads faster than a directory lists): inside the distro both are read
        if (live is not null && (marked ?? releasing) is null)
            live = ReadPeerInside(store, id, insideWsl, "the peer store did not show whether it is being released", out miss, out releasing);
        if (live is null) { answered = !PeerUnanswered; return $"cannot be shown live on the peer ({miss})"; }
        return releasing is true ? BeingReleased : null;
    }

    /// <summary>
    /// Whether a release has just marked run <paramref name="id"/> in <paramref name="store"/>; null when its path gave no answer in time.
    /// The peer's releaser cannot be asked whether it lives: a fresh mark counts, as an unnamed one does here, so a release killed
    /// there mid-scan stops runs here for up to that long (each release writes a mark of its own: <see cref="Store.MarkReleasing"/>).
    /// </summary>
    static bool? PeerMarkedReleasing(string store, string id)
    {
        var read = Task.Run(() =>
        {
            var runs = Path.Combine(store, "runs");
            try
            {
                return !Directory.Exists(runs) ? (bool?)null
                    : Directory.EnumerateFiles(runs, id + ".*.releasing").Any(m => DateTime.UtcNow - File.GetLastWriteTimeUtc(m) < Store.UnnamedMarkLife);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
        });
        return read.Wait(Capacity.PeerTimeout) ? read.Result : null;
    }

    /// <summary>
    /// How long a release waits for the peer's store. Longer than a nesting decision's <see cref="Capacity.PeerTimeout"/>: a peer
    /// whose VM is stopped can take seconds to answer from the other side, and a refusal costs a person a retry.
    /// </summary>
    internal static TimeSpan ReleasePeerTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// The runs in the physical-host peer's store that are the work of hold <paramref name="holdId"/> here (their parent or outer
    /// run is <c>peer:&lt;holdId&gt;</c>): live records, and starting marks. Null, with <paramref name="miss"/> saying why, when
    /// the peer is configured and cannot be read within <see cref="ReleasePeerTimeout"/>; empty when no peer is configured, or
    /// its store has no runs directory (no tman has run there), which are surfaces no peer nests from.
    /// </summary>
    internal static List<string>? PeerWorkUnder(string holdId, out string? miss)
    {
        miss = null;
        if (Config.MachinePhysicalHost()?.Peer is not { } store) return [];
        var name = PeerPrefix + holdId;
        var read = Task.Run(() =>
        {
            var found = new List<string>();
            var runs = Path.Combine(store, "runs");
            if (!Directory.Exists(store)) return null;
            if (!Directory.Exists(runs)) return found;
            foreach (var path in Directory.EnumerateFiles(runs))
            {
                var file = Path.GetFileName(path);
                // a file that goes while it is read (a record archived, a mark taken back) is a run that ended or saved: gone
                try
                {
                    if (file.EndsWith(".json", StringComparison.Ordinal))
                    {
                        using var reader = new StreamReader(Store.OpenForRead(path));
                        var r = System.Text.Json.JsonSerializer.Deserialize(reader.ReadToEnd(), RunRecordJsonContext.Default.RunRecord);
                        if (r is { IsFinished: false } && (r.ParentId == name || r.OuterId == name)
                            && (r.Hold || Clock.UtcNow - r.HeartbeatUtc <= Capacity.PeerStale))
                            found.Add(PeerPrefix + r.Id);
                    }
                    // the peer's runner cannot be asked whether it lives: a fresh mark counts, as an unnamed one does here
                    else if (file.EndsWith(".starting", StringComparison.Ordinal)
                             && DateTime.UtcNow - File.GetLastWriteTimeUtc(path) < Store.UnnamedMarkLife
                             && Store.ReadShared(path).Split('\n').Any(l => l.TrimEnd('\r') is var t && (t == "parent=" + name || t == "outer=" + name)))
                        found.Add(PeerPrefix + Path.GetFileNameWithoutExtension(file));
                }
                catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException or System.Text.Json.JsonException) { }
            }
            return found;
        });
        try
        {
            if (!read.Wait(ReleasePeerTimeout)) { miss = $"the peer store did not answer within {Canon.Duration(ReleasePeerTimeout)}"; return null; }
            if (read.Result is not { } found) { miss = $"the peer store {store} is not there"; return null; }
            return found;
        }
        catch (AggregateException e) when (e.InnerException is IOException or UnauthorizedAccessException)
        {
            miss = $"the peer store cannot be read ({e.InnerException.Message})";
            return null;
        }
    }

    /// <summary><see cref="Note"/> as the run's record keeps it (<see cref="RunRecord.NotNested"/>), for a run whose stderr nobody sees; null for a
    /// run that nests, names no parent, or is the work of a hold that books a slot alone, as every run of an agent's session is.</summary>
    internal static string? WhyNotNested(Verdict v, string? parentId) =>
        v.Kind is Kind.UnknownParent or Kind.ParentNotAdmitted or Kind.UnboundedParent ? Note(v, parentId)?["tman: ".Length..] : null;

    /// <summary>
    /// What tman says about a run that is not nested though it named a parent; null when there is nothing to say.
    /// </summary>
    public static string? Note(Verdict v, string? parentId) => v.Kind switch
    {
        Kind.UnknownParent when v.OnPeer =>
            $"tman: unknown-parent: {Runner.ParentIdEnvVar}={parentId}: " +
            $"{(PeerMissId is { } missed && missed != parentId ? $"its run's parent {missed}" : "it")} cannot be shown live on the peer surface " +
            $"({PeerMiss ?? "no physical-host peer, no answer in time, or no such live run"}); this run books as its own",
        Kind.UnknownParent =>
            $"tman: unknown-parent: {Runner.ParentIdEnvVar}={parentId} names no live run; this run books as its own",
        Kind.ParentNotAdmitted =>
            $"tman: parent-not-admitted: run {Named(v)} still waits in {Queue(v, v.Parent?.Queue)}; this run books as its own",
        Kind.UnboundedParent =>
            $"tman: parent-unbounded: run {Named(v)} books no cores or memory" +
            $"{(ScopeMiss is { } why ? $" ({why})" : "")}; this run books as its own",
        Kind.UnderSlotsHold =>
            $"tman: hold {Named(v)} books no cores or memory: this run books its own" +
            (v.Held.Count > 0 ? $", and not the slots of {string.Join(", ", v.Held.Select(h => $"'{h}'"))}, which the hold's tree holds" : ""),
        _ => null,
    };

    static string Named(Verdict v) => (v.OnPeer ? PeerPrefix : "") + v.Parent?.Id;

    static string Queue(Verdict v, string? queue) => queue is null ? "its queue" : $"'{(v.OnPeer ? PeerPrefix : "")}{queue}'";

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
        if (v.Kind is not (Kind.UnderSlotsHold or Kind.UnboundedParent) || v.Parent is not { } parent) return null;
        var wanted = new List<string>();
        if (SlotsFor(v, queue, slots) > 0) wanted.Add(queue);
        wanted.AddRange(AlsoFor(v, also)?.Where(a => a.Slots > 0).Select(a => a.Name) ?? []);
        var missing = wanted.Distinct().Select(n => new AlsoQueue { Name = n }).ToList();
        if (!v.HeldComplete && missing.Count > 0) return TooDeep(parent, v.OnPeer ? PeerPrefix : "");
        if (v.Held.Count == 0) return null;
        return NestedSlot.Refusal(parent, v.Held, missing, v.OnPeer ? PeerPrefix : "");
    }

    /// <summary>
    /// The refusal for a run that asks for a slot when the runs above it are more than <see cref="MaxDepth"/>: what they hold is
    /// not known, and a slot waited for while one of them keeps another is the circular wait D5 refuses.
    /// </summary>
    internal static KnownError TooDeep(RunRecord parent, string prefix) => new(
        $"nested-needs-slot: this run is part of run {prefix}{parent.Id}, under more than {MaxDepth} runs; what slots they hold " +
        "cannot be read, so it may not wait for one",
        ["Run it as a run of its own, outside that tree: env -u TMAN_RUN_ID tman run ..."],
        Runner.ExitRefused);
}
