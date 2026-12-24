namespace Tman;

/// <summary>
/// `tman hold transfer`: hands an admitted hold from one owner process to another without giving
/// its booking back. A supervisor that is replaced by a successor while the work it booked keeps
/// running (a daemon's live upgrade hands its terminals to the new daemon) used to release the hold
/// and book it again under the new pid, and in between another waiter in the queue took the slot.
/// A transfer rewrites the hold's owner in place: its admission, its place in the admitted set and
/// its cost are untouched, so nothing in the queue ever sees the booking free.
/// <para>
/// Only a detached hold (`hold --wait`) can move: its record is the whole hold, and its owner is a
/// field of that record. A hold a tman process keeps lasts for that process, and a waiting hold has
/// no admission to hand over.
/// </para>
/// <para>
/// The owner is rewritten under <see cref="Store.HoldOwnerLockPath"/>, and whatever ends a detached hold —
/// the sweep whose owner is gone, `tman release`, `tman kill` — does it under the same lock, re-reading the
/// record first (<see cref="Reaper.EndDetachedHold"/>). So a sweep that read the record before the transfer
/// can never end it on the old owner's exit: either it ends the hold before the transfer (which then
/// finds it ended and refuses), or it sees the new owner. A release or a kill that meets a transfer comes
/// wholly before it or wholly after: the hold ends either way, and a transfer never brings an ended one back.
/// </para>
/// </summary>
public static class HoldTransfer
{
    public enum Outcome
    {
        Moved,
        AlreadyOwned,
        NotFound,
        NotAHold,
        Waiting,
        NotDetached,
        NotFromOwner,
        TargetGone,
        Busy,
    }

    /// <summary>How long a transfer, a release or a kill waits for the owner lock before it reports the store busy.</summary>
    internal static TimeSpan LockWait = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Moves hold <paramref name="id"/> (an exact id) to <paramref name="toPid"/>, identified by
    /// <paramref name="toStart"/>. With <paramref name="fromPid"/>, the hold must be owned by that
    /// pid now — a compare-and-swap, so a caller never takes a hold someone else already moved.
    /// </summary>
    public static (Outcome Outcome, RunRecord? Record) Transfer(string id, int? fromPid, int toPid, (DateTime Utc, long? Ticks) toStart)
    {
        using var held = ClaimOwnerLock(LockWait);
        if (held is null) return (Outcome.Busy, null);
        var r = Store.Load(id);
#if TMAN_STATEWALK_SEAMS
        // the hold is read and the lock held; its new owner is still to be written
        Seams.Pause("transfer.loaded");
#endif
        if (r is null || r.IsFinished) return (Outcome.NotFound, r);
        if (!r.Hold) return (Outcome.NotAHold, r);
        if (r.State == RunState.Queued || r.AdmittedUtc is null) return (Outcome.Waiting, r);
        if (!r.Detached) return (Outcome.NotDetached, r);
        // the target must be the process the caller named, and alive: a hold handed to a gone
        // process would be given back by the next sweep, which is a release, not a transfer
        if (ProcUtil.Identify(toPid, toStart.Utc, toStart.Ticks) != ProcessIdentity.Mine) return (Outcome.TargetGone, r);
        // already where it is asked to go — whoever moved it — is success, so donor and successor can
        // both ask without the slower one failing (and then giving the booking back)
        if (r.OwnerPid == toPid && r.RunnerPid == toPid
            && ProcUtil.Identify(r.RunnerPid, r.RunnerStartUtc, r.RunnerStartTicks) == ProcessIdentity.Mine)
            return (Outcome.AlreadyOwned, r);
        if (fromPid is { } from && r.OwnerPid != from) return (Outcome.NotFromOwner, r);

        r.TransferredFromPid = r.OwnerPid;
        r.TransferredUtc = DateTime.UtcNow;
        r.OwnerPid = toPid;
        r.OwnerStartUtc = toStart.Utc;
        r.OwnerStartTicks = toStart.Ticks;
        // a detached hold's runner IS its owner: the sweep and every liveness check read these
        r.RunnerPid = toPid;
        r.RunnerStartUtc = toStart.Utc;
        r.RunnerStartTicks = toStart.Ticks;
        r.Args = [$"--pid={toPid}"];
        r.HeartbeatUtc = DateTime.UtcNow;
        Store.Save(r);
        return (Outcome.Moved, r);
    }

    /// <summary>The store-wide lock a detached hold's owner is changed, and the hold ended, under.</summary>
    internal static FileStream? ClaimOwnerLock(TimeSpan wait)
    {
        Store.EnsureDirs();
        var deadline = DateTime.UtcNow + wait;
        for (;;)
        {
            var held = Store.Writing(() => Store.TryClaimLock(Store.HoldOwnerLockPath));
            if (held is not null) return held;
            if (DateTime.UtcNow >= deadline) return null;
            Thread.Sleep(5);
        }
    }

    /// <summary>What a command says when it could not take the owner lock in <see cref="LockWait"/>.</summary>
    internal const string LockBusy = "the run store's hold-owner lock stayed busy; try again";

    const string Usage = "usage: tman hold transfer <hold-id>... --to <pid> [--from <pid>]  |  tman hold transfer --from <pid> --to <pid> [--label K=V]...";

    /// <summary>`tman hold transfer ...`.</summary>
    internal static int Cmd(string[] argv)
    {
        int? from = null, to = null;
        var ids = new List<string>();
        var filter = new SortedDictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < argv.Length; i++)
        {
            string Next() => ++i < argv.Length ? argv[i] : throw new FormatException(Usage);
            switch (argv[i])
            {
                case "--to": to = int.TryParse(Next(), out var t) && t > 0 ? t : throw new FormatException(Usage); break;
                case "--from": from = int.TryParse(Next(), out var f) && f > 0 ? f : throw new FormatException(Usage); break;
                case "--label": Labels.AddFlag(filter, Next()); break;
                default:
                    if (argv[i].StartsWith('-')) throw new FormatException($"unknown flag {argv[i]} for 'hold transfer'; {Usage}");
                    ids.Add(argv[i]);
                    break;
            }
        }
        if (to is not { } toPid) throw new FormatException(Usage);
        if (ids.Count == 0 && from is null) throw new FormatException(Usage);
        if (ids.Count > 0 && filter.Count > 0) throw new FormatException("--label selects holds by owner; with ids, name the holds alone");

        // the target is read once, so every hold moved in this call names the same process
        if (ProcUtil.Start(toPid) is not { } toStart)
        {
            Console.Error.WriteLine($"tman: pid {toPid} is not a running process; a hold cannot be handed to it");
            return 1;
        }

        // no sweep first: one that found the old owner gone would give the booking back, and the
        // caller may be handing it on exactly because that owner is going
        var live = Store.LoadLive().Where(r => !r.IsFinished).ToList();
        var targets = new List<RunRecord>();
        var failed = 0;
        if (ids.Count == 0)
        {
            targets = live.Where(r => r.Hold && r.OwnerPid == from && LabelsMatch(r, filter)).ToList();
            if (targets.Count == 0)
            {
                Console.Error.WriteLine($"tman: pid {from} owns no live hold" + (filter.Count > 0 ? " with those labels" : ""));
                return 1;
            }
        }
        else
        {
            foreach (var target in ids)
            {
                // ids only: every hold is named "hold"
                var matches = string.Equals(target, "hold", StringComparison.OrdinalIgnoreCase)
                    ? []
                    : live.Where(r => r.Hold && (string.Equals(r.Id, target, StringComparison.OrdinalIgnoreCase)
                        || (target.Length >= RunRecord.MinIdPrefix && r.Id.StartsWith(target, StringComparison.OrdinalIgnoreCase)))).ToList();
                if (matches.Count == 1) { targets.Add(matches[0]); continue; }
                Console.Error.WriteLine(matches.Count == 0
                    ? live.Any(r => !r.Hold && r.Matches(target))
                        ? $"tman: {target} is a run, not a hold; only a hold can be transferred"
                        : $"tman: no live hold '{target}'"
                    : $"tman: '{target}' names {matches.Count} holds; give more of the id");
                failed++;
            }
        }

        foreach (var r in targets)
        {
            var (outcome, now) = Transfer(r.Id, from, toPid, toStart);
            var was = now?.TransferredFromPid ?? r.OwnerPid;
            switch (outcome)
            {
                case Outcome.Moved:
                    Console.WriteLine($"tman: hold {r.Id} in queue '{r.Queue}' now held for pid {toPid} (was pid {was})");
                    break;
                case Outcome.AlreadyOwned:
                    Console.WriteLine($"tman: hold {r.Id} is already held for pid {toPid}");
                    break;
                default:
                    Console.Error.WriteLine($"tman: hold {r.Id} not transferred: {Why(outcome, now, from)}");
                    failed++;
                    break;
            }
        }
        return failed == 0 ? 0 : 1;
    }

    static bool LabelsMatch(RunRecord r, SortedDictionary<string, string> filter) =>
        filter.All(kv => r.Labels is { } l && l.TryGetValue(kv.Key, out var v) && v == kv.Value);

    static string Why(Outcome o, RunRecord? r, int? from) => o switch
    {
        Outcome.NotFound => "it has ended",
        Outcome.NotAHold => "it is a run, not a hold",
        Outcome.Waiting => "it is still waiting; only an admitted hold can be handed on",
        Outcome.NotDetached => "a tman process keeps it (book it with `tman hold --wait` to make it transferable)",
        Outcome.NotFromOwner => $"it is held for pid {r?.OwnerPid}, not pid {from}",
        Outcome.TargetGone => "the target process is gone",
        Outcome.Busy => LockBusy,
        _ => o.ToString(),
    };
}
