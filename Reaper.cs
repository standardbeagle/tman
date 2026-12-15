namespace Tman;

public static class Reaper
{
    public static readonly TimeSpan DefaultRetain = TimeSpan.FromHours(24);

    /// <summary>What one sweep did.</summary>
    public sealed record SweepReport(List<RunRecord> Reaped, int Pruned, IReadOnlyList<LabelledContainer> RemovedContainers);

    /// <summary>
    /// The full housekeeping pass every tman command performs: kill orphans, remove the containers
    /// ended runs labelled, drop expired and unreadable records. Old data is never left for a
    /// `tman clean` that may never be run. Lock files are not part of it — see the ownership
    /// invariant in <see cref="Store"/> for why one is never removed once created.
    /// </summary>
    /// <param name="containersNow">
    /// Ask docker now, whatever its gates say (`tman clean`); otherwise only when an ended run is
    /// waiting on it or the hourly look is due (see <see cref="Containers.Sweep"/>).
    /// </param>
    public static SweepReport Sweep(TimeSpan retain, bool quiet = false, bool containersNow = false)
    {
        // first, so every read below is of live records only: the one-time move of a store from
        // before the archive, and after it whatever an older tman left finished in the live directory
        Store.ArchiveFinished();
        var reaped = ReapOrphans(quiet);
        History.Sweep();
        // the temp dirs of runs whose tman died before it could remove them
        PrivateTmp.Sweep();
        // after the reap: a run whose runner died is finished by it, and its containers go in this same sweep.
        // Live records: a run whose containers are owed is never archived (Store.Archivable)
        var records = Store.LoadLive();
        IReadOnlyList<LabelledContainer> removed;
        try { removed = Containers.Sweep(records, containersNow, quiet); }
        // a store that cannot take the swept mark is reported by whatever writes it next; the
        // command this sweep runs ahead of is not failed for it
        catch (KnownError) { removed = []; }
        var byId = records.ToDictionary(r => r.Id, StringComparer.Ordinal);
        var pruned = Store.Prune(retain, keep: r => Containers.HeldForAnOuterRun(r, byId));
        // after the age prune, which owns `retain`: retention trims successes to their summaries and
        // holds every kind to its cap (at most every 15 minutes; `tman clean` forces it)
        Retention.Sweep(retain, force: containersNow);
        return new SweepReport(reaped, pruned, removed);
    }

    public static List<RunRecord> ReapOrphans(bool quiet = false)
    {
        var reaped = new List<RunRecord>();
        foreach (var r in Store.LoadLive())
        {
            if (r.IsFinished) continue;
            // a live runner owns its record, outcome included: it saves the copy it holds every
            // tick, so an outcome written here would be lost to its next save
            if (RunnerAlive(r)) continue;

            if (r.Detached)
            {
                // a detached hold's "runner" is its owner: the owner is gone, so the booking is
                // given back. Nothing was started for it, so there is nothing to kill
                EndIfOwnerGone(r);
                continue;
            }

            if (r.State == RunState.Queued)
            {
                // a waiter has no child: nothing to kill, only an outcome nobody else will write
                if (Store.ReadKillRequest(r.Id) is { } requested) r.EndOnKillRequest(requested);
                else
                {
                    r.State = RunState.Killed;
                    r.KillReason = "runner died while queued";
                }
                r.HeartbeatUtc = DateTime.UtcNow;
                Store.Save(r);
                continue;
            }

            if (ProcUtil.Identify(r.Pid, r.ChildStartUtc, r.ChildStartTicks) != ProcessIdentity.Mine)
            {
                // the child is gone and its runner never wrote the outcome: nobody read the exit
                // status, so this is the same unknown the Runner reports, not a finished run —
                // unless someone killed it on purpose and said why
                if (Store.ReadKillRequest(r.Id) is { } requested) r.EndOnKillRequest(requested);
                else
                {
                    r.State = RunState.Killed;
                    r.KillReason = Runner.ExitStatusUnknownReason;
                }
                r.HeartbeatUtc = DateTime.UtcNow;
                Store.Save(r);
                continue;
            }

            if (!quiet)
                Console.Error.WriteLine($"tman: reaping orphan pid {r.Pid} ({r.Command}, id {r.Id})");
            // part of the tree survived and said why on stderr: the record stays running, so the
            // next sweep finds whatever is left rather than a run marked reaped that is not
            if (!ProcUtil.KillTree(r.Pid, r.ChildStartUtc, r.ChildStartTicks)) continue;
            r.State = RunState.Reaped;
            r.KillReason = "runner died; orphan reaped";
            r.HeartbeatUtc = DateTime.UtcNow;
            Store.Save(r);
            reaped.Add(r);
        }
        return reaped;
    }

    /// <summary>
    /// Ends a detached hold whose owner is gone, judged on the record as it is NOW, under the
    /// hold-owner lock (<see cref="HoldTransfer"/>): <paramref name="seen"/> may have been read
    /// before a `tman hold transfer` handed the hold to a live process, and ending it on the old
    /// owner's exit would free the booking the transfer exists to keep. A lock that stays busy
    /// leaves the hold for the next sweep. True when the hold was ended here.
    /// </summary>
    internal static bool EndIfOwnerGone(RunRecord seen)
    {
        using var held = HoldTransfer.ClaimOwnerLock(TimeSpan.FromMilliseconds(500));
        if (held is null) return false;
        var r = Store.Load(seen.Id);
        if (r is null || r.IsFinished || !r.Detached || RunnerAlive(r)) return false;
        EndDetachedHold(r, RunState.Exited, $"owner pid {r.RunnerPid} exited", released: false);
        return true;
    }

    internal static bool RunnerAlive(RunRecord r) =>
        r.RunnerPid == Environment.ProcessId
        || ProcUtil.Identify(r.RunnerPid, r.RunnerStartUtc, r.RunnerStartTicks) == ProcessIdentity.Mine;

    /// <summary>
    /// Kills a run's tree and has it recorded as killed for <paramref name="reason"/>. The request is
    /// left before the kill, so a live runner that sees its child die already knows why and writes
    /// the outcome itself; only a run whose runner is gone is finished here. False when part of the
    /// tree could not be killed, which is said on stderr.
    /// </summary>
    public static bool KillRun(RunRecord r, string reason)
    {
        // a detached hold has no process of its own — Pid is 0, and its runner fields name the
        // owner, which a kill of the hold must never touch — so its record is ended here
        if (r.Detached)
        {
            EndDetachedHold(r, RunState.Killed, reason, released: false);
            return true;
        }
        Store.RequestKill(r.Id, reason);
        // a queued waiter parks on its queue's event file, so the request alone reaches a running
        // child's runner but never a waiter: touch the queue so the waiter wakes now rather than at
        // the backstop. Covers `tman kill <id|name|all>` and both --replace sites, which all kill
        // through here.
        if (r.Queue is { } queue) Store.TouchQueue(Admission.QueueKey(queue));
        foreach (var also in r.AlsoQueues ?? []) Store.TouchQueue(Admission.QueueKey(also.Name));
        if (!ProcUtil.KillTree(r.Pid, r.ChildStartUtc, r.ChildStartTicks)) return false;
        if (RunnerAlive(r)) return true;
        r.EndOnKillRequest(reason);
        r.HeartbeatUtc = DateTime.UtcNow;
        Store.Save(r);
        return true;
    }

    /// <summary>
    /// Ends a detached hold's record. No runner writes it — the hold has none — so whoever ends it
    /// writes the outcome: the sweep when the owner is gone, `tman kill`, `tman release`. Saving a
    /// finished queue member touches the queue, which wakes its waiters.
    /// </summary>
    internal static void EndDetachedHold(RunRecord r, RunState state, string reason, bool released)
    {
        r.State = state;
        r.KillReason = reason;
        r.KillRequested = state == RunState.Killed;
        r.Released = released;
        if (state == RunState.Exited) r.ExitCode = 0;
        r.HeartbeatUtc = DateTime.UtcNow;
        Store.Save(r);
    }

    /// <summary>Runs that are under way: a running child that is still the one recorded, or a waiter still waiting.</summary>
    public static List<RunRecord> LiveRuns()
    {
        var live = new List<RunRecord>();
        foreach (var r in Store.LoadLive())
        {
            var alive = r.State switch
            {
                RunState.Running when r.Detached => RunnerAlive(r),
                RunState.Running => ProcUtil.Identify(r.Pid, r.ChildStartUtc, r.ChildStartTicks) == ProcessIdentity.Mine,
                RunState.Queued => RunnerAlive(r),
                _ => false,
            };
            if (alive) live.Add(r);
        }
        return live;
    }

    public static RunRecord? FindLiveByNameOrId(string nameOrId) =>
        LiveRuns().FirstOrDefault(r => r.Matches(nameOrId));

    /// <summary>
    /// Resolves a name, id, or id prefix against every record, not just live ones — a run's detail is
    /// most often wanted right after it failed, when it is no longer live. Live runs win, then the
    /// most recent, so a name reused across runs resolves to the one the user means.
    /// </summary>
    public static RunRecord? Resolve(string nameOrId) =>
        Store.LoadHistory(r => r.Matches(nameOrId))
            .OrderByDescending(r => !r.IsFinished)
            .ThenByDescending(r => r.StartedUtc)
            .FirstOrDefault() is { } found
            // found through the archive's index: the whole record while retention still has it
            ? Store.Load(found.Id) ?? found
            : null;

    /// <summary>Live run holding a dedup/slot bucket. See <see cref="RunKey"/>.</summary>
    public static RunRecord? FindLiveInGroup(string group) =>
        LiveRuns().FirstOrDefault(r => r.Group == group);
}
