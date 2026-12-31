using System.Diagnostics;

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
        // a runner that died between marking its start and saving its record left a mark nothing takes back: a child naming
        // it would wait out ParentStartDeadline for a record that is not coming, and a release of its hold would see it for good
        // (the command it had started, if it got that far, is ended with it)
        Store.SweepStartingMarks(quiet);
        // and a release killed mid-scan left its mark: once its releaser is gone it stops no run, and goes
        Store.SweepReleasingMarks();
        History.Sweep();
        // the temp dirs of runs whose tman died before it could remove them
        PrivateTmp.Sweep();
        // after the reap: a run whose runner died is finished by it, and its containers go in this same sweep.
        // Live records: a run whose containers are owed is never archived (Store.Archivable)
        var records = Store.LoadLive();
        // what the work a hold stands for is using: a hold has no child of its own to measure, so this is where it is read
        HoldUsage.SampleDetached(records);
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
        var seen = Store.LoadLive();
#if TMAN_STATEWALK_SEAMS
        // the store is read and every judgement below is still to come: the window a stale copy lives in
        Seams.Pause("reap.loaded");
#endif
        return ReapOrphans(seen, quiet);
    }

    /// <summary>
    /// Ends the runs among <paramref name="seen"/> whose runner is gone. <paramref name="seen"/> is what this
    /// sweep read, and may be stale by the time a runner is found gone: the runner may have written the outcome
    /// and exited in between, or another sweep ended the run already. So nothing is decided on it beyond "worth a
    /// look": each end is judged and written on the record as it is now (<see cref="Store.ChangeIfStill"/>).
    /// </summary>
    internal static List<RunRecord> ReapOrphans(IEnumerable<RunRecord> seen, bool quiet)
    {
        var reaped = new List<RunRecord>();
        foreach (var was in seen)
        {
            if (was.IsFinished) continue;
            // a live runner owns its record, outcome included: it saves the copy it holds every
            // tick, so an outcome written here would be lost to its next save
            if (RunnerAlive(was)) continue;
            // that runner is gone, so what the record says now is the last it wrote: a run read while it was queued may
            // have started its command since, which the copy does not name
            if (!Store.TryLoad(was.Id, out var last) || last is not { IsFinished: false } r || RunnerAlive(r)) continue;

            if (r.Detached)
            {
                // a detached hold's "runner" is its owner: the owner is gone, so the booking is
                // given back. Nothing was started for it, so there is nothing to kill
                EndIfOwnerGone(r);
                continue;
            }

            // a child still running under a dead runner is killed first, outside the record lock: a kill
            // is not a record write, and a tree slow to die must not hold every other writer up
            // a queued record names no child, but its runner may have died between the child's start and the save that says so:
            // the starting mark names it then (Store.MarkStarted)
            Store.StartingMark? mark = null;
            // a mark that is there and cannot be read may name a command: the next sweep looks again
            // and so for a service between two starts, whose record names none either
            var namesNoChild = r.State == RunState.Queued || r is { Supervised: not null, Pid: 0 };
            if (namesNoChild && !Store.TryReadStarting(r.Id, out mark)) continue;
            var (childPid, childStartUtc, childStartTicks) = !namesNoChild ? (r.Pid, r.ChildStartUtc, r.ChildStartTicks)
                : (mark?.ChildPid ?? 0, mark?.ChildStartUtc, mark?.ChildStartTicks);
            var started = !namesNoChild || childPid > 0;
            var rootAlive = started && ProcUtil.Identify(childPid, childStartUtc, childStartTicks) == ProcessIdentity.Mine;
            // a runner that died while it stopped its command: the root may have left, and others not
            var childAlive = rootAlive || PoliteStop.AnyLives(r);
            // its tman died while it stood still: what left its tree is not reached by the kill, and would stay held
            if (Pause.Since(r.Id) is not null) Pause.End(r);
            if (childAlive)
            {
                if (!quiet)
                    Console.Error.WriteLine($"tman: reaping orphan pid {childPid} ({r.Command}, id {r.Id})");
                // part of the tree survived and said why on stderr: the record stays running, so the
                // next sweep finds whatever is left rather than a run marked reaped that is not
                if (rootAlive && !ProcUtil.KillTree(childPid, childStartUtc, childStartTicks)) continue;
                if (!PoliteStop.KillAsked(r)) continue;
            }

            var ended = Store.ChangeIfStill(r.Id, now =>
            {
                // judged again on the record as it is: a transfer or a new runner can have made it live
                if (now.Detached || RunnerAlive(now)) return false;
                if (started && now.Pid == 0)
                {
                    // the save its runner died before: this run was no longer waiting, and its end is a started run's
                    now.State = RunState.Running;
                    (now.Pid, now.ChildStartUtc, now.ChildStartTicks) = (childPid, childStartUtc, childStartTicks);
                    if (childStartUtc is { } at) now.StartedUtc = at;
                }
                if (now.State == RunState.Queued)
                {
                    // a waiter has no child: nothing to kill, only an outcome nobody else will write
                    if (Store.ReadKillRequest(now.Id) is { } requested) now.EndOnKillRequest(requested);
                    else now.EndCancelled("runner died while queued");
                }
                else if (childAlive)
                {
                    now.State = RunState.Reaped;
                    now.KillReason = "runner died; orphan reaped";
                }
                // the child is gone and its runner never wrote the outcome: nobody read the exit
                // status, so this is the same unknown the Runner reports, not a finished run —
                // unless someone killed it on purpose and said why
                else if (Store.ReadKillRequest(now.Id) is { } requested) now.EndOnKillRequest(requested);
                else
                {
                    now.State = RunState.Killed;
                    now.KillReason = Runner.ExitStatusUnknownReason;
                }
                PoliteStop.EndFor(now, killed: childAlive);
                now.HeartbeatUtc = DateTime.UtcNow;
                return true;
            });
            // the mark has said what it was for: the command it names is over, and the record says so
            if (ended is not null) Store.ClearStarting(ended.Id);
            if (ended is { State: RunState.Reaped }) reaped.Add(ended);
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
        return EndDetachedHold(seen.Id, TimeSpan.FromMilliseconds(500), r =>
        {
            if (RunnerAlive(r)) return false;
            r.State = RunState.Exited;
            r.ExitCode = 0;
            r.KillReason = $"owner pid {r.RunnerPid} exited";
            return true;
        }) == HoldEnd.Ended;
    }

    /// <summary>Whether the run's own tman lives, asked now: what every step that ends a run, or waits for one to end, must know.</summary>
    internal static bool RunnerAlive(RunRecord r)
    {
        if (r.RunnerPid == Environment.ProcessId) return true;
        LifeCheckForTest.Value?.Invoke(r);
        return ProcUtil.Identify(r.RunnerPid, r.RunnerStartUtc, r.RunnerStartTicks) == ProcessIdentity.Mine;
    }

    /// <summary>
    /// <see cref="RunnerAlive"/> for code that only reads the line: within <see cref="OneLook"/> each run is asked about once, however many
    /// of its readers want to know. A place in line asks about every run ahead of it, so a look at a line cost its square in process reads:
    /// 60 waiting runs took `tman queue --json` 0.9 s, and three watches over a core for as long as they ran (2026-12-31). Outside a look it
    /// asks now.
    /// </summary>
    internal static bool SeenAlive(RunRecord r)
    {
        if (t_look is not { } look) return RunnerAlive(r);
        if (!look.TryGetValue(r.Id, out var alive)) look[r.Id] = alive = RunnerAlive(r);
        return alive;
    }

    /// <summary>
    /// One look at the runs, until disposed, on this thread: no await within it. A look within a look is part of the outer one.
    /// </summary>
    internal static Look OneLook()
    {
        if (t_look is not null) return default;
        t_look = new(StringComparer.Ordinal);
        return new Look(true);
    }

    internal readonly struct Look(bool mine) : IDisposable
    {
        public void Dispose() { if (mine) t_look = null; }
    }

    [ThreadStatic] static Dictionary<string, bool>? t_look;

    /// <summary>Told of every process asked about, for the tests that count them.</summary>
    internal static readonly AsyncLocal<Action<RunRecord>?> LifeCheckForTest = new();

    /// <summary>
    /// Kills a run's tree and has it recorded as killed for <paramref name="reason"/>. The request is
    /// left before the kill, so a live runner that sees its child die already knows why and writes
    /// the outcome itself; only a run whose runner is gone is finished here. False when part of the
    /// tree could not be killed, which is said on stderr.
    /// </summary>
    /// <param name="now">Kill the tree at once, without the grace its tman would give it (<see cref="PoliteStop"/>).</param>
    /// <param name="askedAt">The run was asked already, then (a <see cref="Stopwatch"/> stamp): its grace has run since.</param>
    public static bool KillRun(RunRecord r, string reason, bool now = false, long? askedAt = null)
    {
        if (r.Hold) return EndHold(r, reason, end => end.EndOnKillRequest(reason));
        if (askedAt is null) AskToEnd(r, reason, now);
        // an elevated run this tman may not end: its own runner, elevated too, reads the request on its next tick and ends it
        if (RunnerAlive(r) && ProcUtil.IsMineButClosed(r.Pid, r.ChildStartUtc, r.ChildStartTicks))
        {
            Console.Error.WriteLine($"tman: run {r.Id} runs elevated, so its own tman was asked to end it");
            return true;
        }
        // its own tman asks the command, waits and kills it; only a tman that does not get there is overtaken here
        if (!now && r is { State: RunState.Running, StopGraceSeconds: > 0 and { } grace } && WaitForEnd(r, askedAt ?? Stopwatch.GetTimestamp(), grace)) return true;
        var lived = ProcUtil.Identify(r.Pid, r.ChildStartUtc, r.ChildStartTicks) == ProcessIdentity.Mine;
        // its tman died while it stood still: what left its tree is not reached by the kill, and would stay held
        if (Pause.Since(r.Id) is not null) Pause.End(r);
        var rootKilled = ProcUtil.KillTree(r.Pid, r.ChildStartUtc, r.ChildStartTicks);
        // read now: whom its tman asked is written after r was read, and the root may have left them behind
        var asked = Store.TryLoad(r.Id, out var saved) && saved is not null ? saved : r;
        lived |= PoliteStop.AnyLives(asked);
        if (!PoliteStop.KillAsked(asked) || !rootKilled) return false;
        if (RunnerAlive(r)) return true;
        if (!KillStartedSince(r, ref lived)) return false;
        // r was read before the kill: its runner may have ended it since (a child that exited 0 just before the
        // request is a run that succeeded), so the outcome is written only on a record still unfinished now
        Store.ChangeIfStill(r.Id, last =>
        {
            if (RunnerAlive(last)) return false;
            last.EndOnKillRequest(reason);
            PoliteStop.EndFor(last, lived);
            last.HeartbeatUtc = DateTime.UtcNow;
            return true;
        });
        return true;
    }

    /// <summary>
    /// The runner of <paramref name="r"/> is gone, and may have started a command after <paramref name="r"/> was read: a service starts one more than
    /// once. The record names it now, or the starting mark does where the runner went before it saved that. False when part of it could not be killed.
    /// </summary>
    static bool KillStartedSince(RunRecord r, ref bool lived)
    {
        if (!Store.TryLoad(r.Id, out var last) || last is not { IsFinished: false }) return true;
        var (pid, startUtc, startTicks) = (last.Pid, last.ChildStartUtc, last.ChildStartTicks);
        if (pid == 0 && Store.ReadStarting(r.Id) is { } mark) (pid, startUtc, startTicks) = (mark.ChildPid, mark.ChildStartUtc, mark.ChildStartTicks);
        if (pid == 0 || (pid == r.Pid && startTicks == r.ChildStartTicks && startUtc == r.ChildStartUtc)) return true;
        lived |= ProcUtil.Identify(pid, startUtc, startTicks) == ProcessIdentity.Mine;
        return ProcUtil.KillTree(pid, startUtc, startTicks);
    }

    /// <summary>Kills several runs as <see cref="KillRun"/> does, asked together: their graces run at the same time. Whether each was killed, in order.</summary>
    internal static List<bool> KillRuns(IReadOnlyList<RunRecord> runs, string reason, bool now)
    {
        var askedAt = Stopwatch.GetTimestamp();
        foreach (var r in runs.Where(r => !r.Hold)) AskToEnd(r, reason, now);
        return runs.Select(r => KillRun(r, reason, now, r.Hold ? null : askedAt)).ToList();
    }

    /// <summary>Waits until the run's tman has ended it: false when its time is over, or that tman has gone and left the command.</summary>
    static bool WaitForEnd(RunRecord r, long askedAt, double graceSeconds)
    {
        var most = TimeSpan.FromSeconds(graceSeconds) + PoliteStop.AskerSlack;
        while (Stopwatch.GetElapsedTime(askedAt) < most && RunnerAlive(r))
        {
            if (Store.TryLoad(r.Id, out var last) && last is not { IsFinished: false }) return true;
            Thread.Sleep(50);
        }
        return Store.TryLoad(r.Id, out var left) && left is not { IsFinished: false };
    }

    /// <summary>
    /// Leaves the kill request and wakes whoever reads it. A queued waiter parks on its queue's event file, so
    /// the request alone reaches a running child's runner but never a waiter: the queue is touched so the waiter
    /// wakes now rather than at the backstop.
    /// </summary>
    static void AskToEnd(RunRecord r, string reason, bool now = false)
    {
        Store.RequestKill(r.Id, reason, now);
        if (r.Queue is { } queue) Store.TouchQueue(Admission.QueueKey(queue));
        foreach (var also in r.AlsoQueues ?? []) Store.TouchQueue(Admission.QueueKey(also.Name));
    }

    /// <summary>
    /// How long a hold a tman process keeps is given to end itself before that process is killed. One still waiting in
    /// line gets three times that: it sees the request when it wakes, at its backstop (10 s) if the wake was missed.
    /// </summary>
    internal static TimeSpan HoldGrace = TimeSpan.FromSeconds(5);

    /// <summary>How long a killed process is waited for: it is gone a moment later, or the kernel is still at it.</summary>
    static readonly TimeSpan GoneWait = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Ends a hold for `tman release` and `tman kill`: true once it has ended, false when it still lives, which is
    /// said on stderr. A hold with a tman process is asked first, and given <see cref="HoldGrace"/>: that process
    /// writes the outcome, tells its caller (`hold --json`'s <c>ended</c> line) and exits with tman's own code, none
    /// of which it can do once killed. <paramref name="seen"/> only says which hold is meant. A `hold --wait` that
    /// is being admitted detaches and exits without looking at the request, so what the hold is — kept or detached —
    /// is read again until it has ended: a detached one is ended here, by <paramref name="endDetached"/>. A record that
    /// cannot be read is no news: the hold counts as what it last was.
    /// </summary>
    internal static bool EndHold(RunRecord seen, string reason, Action<RunRecord> endDetached)
    {
        if (!seen.Detached)
        {
            AskToEnd(seen, reason);
            var kept = seen;
            var since = Stopwatch.GetTimestamp();
            while (StillKept() && RunnerAlive(kept) && Stopwatch.GetElapsedTime(since) < (kept.State == RunState.Queued ? 3 * HoldGrace : HoldGrace))
                Thread.Sleep(50);
            if (StillKept())
            {
                if (!ProcUtil.KillTree(kept.Pid, kept.ChildStartUtc, kept.ChildStartTicks)) return false;
                // from the moment it is gone the record is what it last wrote
                since = Stopwatch.GetTimestamp();
                while (RunnerAlive(kept) && Stopwatch.GetElapsedTime(since) < GoneWait) Thread.Sleep(10);
            }

            bool StillKept()
            {
                if (Store.TryLoad(seen.Id, out var now))
                {
                    if (now is not { IsFinished: false, Detached: false }) return false;
                    kept = now;
                }
                return true;
            }
        }
        var end = EndDetachedHold(seen.Id, HoldTransfer.LockWait, now => { endDetached(now); return true; });
        if (end is HoldEnd.Ended or HoldEnd.AlreadyEnded) return true;
        // kept to the last by a process that is gone and wrote no outcome
        if (end is HoldEnd.Left && Store.ChangeIfStill(seen.Id, now =>
            {
                if (now.Detached || RunnerAlive(now)) return false;
                now.EndOnKillRequest(reason);
                now.HeartbeatUtc = DateTime.UtcNow;
                return true;
            }) is not null) return true;
        if (Store.TryLoad(seen.Id, out var left) && left is not { IsFinished: false }) return true;
        Console.Error.WriteLine($"tman: hold {seen.Id} has not ended: {NotLookedAt(end) ?? "its record could not be changed; try again"}");
        return false;
    }

    /// <summary>What became of an attempt to end a detached hold (<see cref="EndDetachedHold"/>).</summary>
    internal enum HoldEnd
    {
        /// <summary>Ended here, with the outcome the caller wrote.</summary>
        Ended,
        /// <summary>It had ended already: whoever did it wrote the outcome, and it stands.</summary>
        AlreadyEnded,
        /// <summary>Live, and left so: not detached, or the caller declined it on the record as it is now.</summary>
        Left,
        /// <summary>The owner lock stayed held; nothing was read or written.</summary>
        Busy,
        /// <summary>Its record is there and could not be read; it may well be live.</summary>
        Unreadable,
    }

    /// <summary>Why an attempt to end a hold could not say what became of it, for the user; null when it could.</summary>
    internal static string? NotLookedAt(HoldEnd end) => end switch
    {
        HoldEnd.Busy => HoldTransfer.LockBusy,
        HoldEnd.Unreadable => "its record could not be read; try again",
        _ => null,
    };

    /// <summary>
    /// Ends the detached hold <paramref name="id"/>. No runner writes its record — the hold has none — so
    /// whoever ends it does: the sweep when the owner is gone, `tman kill`, `tman release`. They and
    /// `tman hold transfer` can meet on one hold, so each judges and writes the record as it is NOW, under the
    /// hold-owner lock (<see cref="HoldTransfer"/>). A copy read earlier is a guess: saved over a transfer it
    /// put the old owner back, saved over another end it replaced that outcome, and saved while a transfer held
    /// the record it was itself replaced, so a hold reported released was booked again under the new owner.
    /// <paramref name="end"/> writes the outcome on the fresh record, or returns false to leave the hold live.
    /// Saving a finished queue member touches the queue, which wakes its waiters.
    /// </summary>
    internal static HoldEnd EndDetachedHold(string id, TimeSpan wait, Func<RunRecord, bool> end)
    {
#if TMAN_STATEWALK_SEAMS
        // the hold was found, and possibly read, before this; nothing is locked or read again yet
        Seams.Pause("hold.end");
#endif
        using var held = HoldTransfer.ClaimOwnerLock(wait);
        if (held is null) return HoldEnd.Busy;
        if (!Store.TryLoad(id, out var now)) return HoldEnd.Unreadable;
        if (now is not { IsFinished: false } r) return HoldEnd.AlreadyEnded;
        if (!r.Detached || !end(r)) return HoldEnd.Left;
        r.HeartbeatUtc = DateTime.UtcNow;
        Store.Save(r);
        return HoldEnd.Ended;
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
                // between two starts too, and while its tman still judges how the last one ended
                RunState.Running when r.Supervised is not null && RunnerAlive(r) => true,
                RunState.Running => ProcUtil.Identify(r.Pid, r.ChildStartUtc, r.ChildStartTicks) == ProcessIdentity.Mine || PoliteStop.AnyLives(r),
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
