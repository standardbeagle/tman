namespace Tman;

/// <summary>
/// Why a waiting run does not start now, in one plain sentence: `tman queue`, `waitReason` in its `--json`, and the "still queued" line. It is
/// worked out from the report's own numbers when somebody asks. What a pass writes of a waiter (<see cref="Arbiter.WaitNote"/>) holds only what it
/// decided: with numbers that move in it, every pass would write every waiter. The waiter itself saves the sentence it says each minute
/// (<see cref="RunRecord.WaitReason"/>).
/// </summary>
internal static class WaitReason
{
    /// <summary>How long a run waits before its "still queued" line carries the reason: most waits are over by then, and it costs a look at the queue.</summary>
    internal static TimeSpan SaidAfter = TimeSpan.FromMinutes(5);

    /// <summary>The reason for <paramref name="r"/>, one of <paramref name="q"/>'s waiters. An explanation for people: nothing is decided by it.</summary>
    /// <param name="drain">Whether to name the run the queue drains for; false where the line has already said so.</param>
    internal static string Of(QueueReport.Snapshot q, RunRecord r, Capacity.Surface? surface, DateTime now, bool drain = true)
    {
        if (r.Waiting?.Gate is { } gate) return gate;
        // a run of another queue that also books a slot here waits here for the slot alone
        var here = r.Queue == q.Queue.Name;
        if (here && r.Waiting?.AlsoQueue is { } also) return $"waits for a slot in '{also}'";
        // a hold may start beside an exclusive run
        if (!r.Hold && q.Admitted.FirstOrDefault(a => a.Exclusive) is { } alone) return $"{Admission.Who(alone)} runs alone here (--exclusive){EndsIn(alone, now)}";
        // an exclusive run waits for the runs that end, and past the starvation bound for none of them; room is nothing to it
        var alongside = here && r.Exclusive;
        if (alongside && !Admission.Starving(r) && q.Admitted.Count(a => !Admission.Undrainable(a)) is > 0 and var ending)
            return $"it runs alone (--exclusive), so it waits for the {Count(ending, "run")} admitted here to end";

        var cost = here ? Admission.CostOf(r) : new Admission.AdmissionCost(0, 0, r.AlsoQueues?.FirstOrDefault(a => a.Name == q.Queue.Name)?.Slots ?? 0);
        // a pass starts what the bookings allow or, where measured admission decides, what the measured room does: it is short only if it fits neither
        List<string> reasons = !alongside ? Short(q, r, cost, null, surface, now) : Slots(q, cost) is { } few ? [few] : [];   // room is nothing to it, slots are
        if (reasons.Count > 0 && !alongside && q.MeasuredMode == Config.Switch.On && q.Room is { } room)
        {
            if (room.Closed is { } closed) reasons.Add($"and nothing starts past the bookings now: {closed}");
            else
            {
                reasons = Short(q, r, Measured.CandidateCost(r, cost), room?.For(r), surface, now);
                // and it has to fit the machine both surfaces share, whose memory this room does not show (LineView.FreeOnTheMachine, A10)
                if (MachineMemory.BlockUnbooked(cost, q.Machine, 0) is { } machine) reasons.Add(machine);
            }
        }
        // past the starvation bound a run starts beside work that never ends whatever that books, but not beside the other side's
        if (reasons.Count > 0 && here && !r.Hold && q.Queue.PeerBusy && Admission.Starving(r) && q.Admitted.All(Admission.Undrainable))
            reasons.Add("it has waited long enough to start past the budget, once the other side of the machine is idle");

        var ahead = q.Waiting.TakeWhile(o => o.Id != r.Id).ToList();
        if (drain && q.DrainingFor is { } head && ahead.Any(o => o.Id == head.Run.Id))
            reasons.Add($"the queue is kept free for {Admission.Who(head.Run)}, ahead of it in line, so it starts first only if it ends before that run could start, or does not delay it");
        if (reasons.Count > 0) return string.Join("; ", reasons);
        return ahead.Count > 0 ? $"there is room for it now, and {Count(ahead.Count, "run")} ahead of it in line" : "there is room for it now";
    }

    /// <summary>The reason as a waiter says it itself; null when it cannot be read now, which is no reason to stop waiting.</summary>
    internal static string? Now(RunRecord record, NamedQueue queue)
    {
        try
        {
            var (now, all, surface) = (Clock.UtcNow, Store.LoadLive(), Capacity.Current());
            var q = QueueReport.Take(queue, all, null, null, now, surface: surface);
            return q.Waiting.FirstOrDefault(w => w.Id == record.Id) is { } self ? Of(q, self, surface, now, drain: self.Waiting?.Reservation is null) : null;
        }
        // whatever went wrong, an explanation never ends a wait
        catch (Exception e)
        {
            Measured.Fault("wait-reason", e, Clock.UtcNow);
            return null;
        }
    }

    /// <summary>What a run of this cost is short of: by the measured room where one is given, else by the bookings. Empty where it fits.</summary>
    static List<string> Short(QueueReport.Snapshot q, RunRecord r, Admission.AdmissionCost cost, Measured.Room? room, Capacity.Surface? surface, DateTime now)
    {
        var reasons = new List<string>();
        if (Cores(q, r, cost, room) is { } cores) reasons.Add(cores + OtherSide(surface, memory: false) + MostHeld(q, now, a => Admission.ChargeFor(r, a).Cores, c => $"{c:0.#} cores"));
        if (Memory(q, cost, room) is { } memory) reasons.Add(memory + OtherSide(surface, memory: true) + MostHeld(q, now, a => Admission.ChargeOf(a).MemMb, m => Canon.Mem((long)m)));
        if (Slots(q, cost) is { } few) reasons.Add(few);
        return reasons;
    }

    static string? Slots(QueueReport.Snapshot q, Admission.AdmissionCost cost) =>
        q.Queue.Slots is { } slots && cost.Slots > q.Free.Slots ? $"short of slots: needs {cost.Slots}, {Math.Max(0, q.Free.Slots)} of {slots} free" : null;

    static string? Cores(QueueReport.Snapshot q, RunRecord r, Admission.AdmissionCost cost, Measured.Room? room)
    {
        // what yields takes no cores from a run that does not
        var free = q.Free.Cores + q.Admitted.Where(a => Yielding.To(r, a)).Sum(a => Admission.ChargeOf(a).Cores);
        if (room is not null)
        {
            // past the booked cores only the cores that stayed free lately count (A9)
            if (cost.Cores > free && room.LastingCores is null && room.NotLasting is { } not)
                return $"short of cores: needs {cost.Cores:0.#}, {Free(free)}, and none may start past the booked cores now: {not}";
            free = cost.Cores > free ? Math.Min(room.FreeCores, room.LastingCores ?? room.FreeCores) : room.FreeCores;
        }
        var enough = room is not null ? Measured.CoresSuffice(cost.Cores, free, room.Enough) : cost.Cores <= free + 1e-9;
        return !enough ? $"short of cores: needs {cost.Cores:0.#}, {Free(free)}{(MoreThanThereAre(cost, q.Queue) is { } more ? $"; {more}" : "")}" : null;

        string Free(double cores) => $"{Math.Max(0, cores):0.#} of {q.Queue.Cores:0.#} free";
    }

    /// <summary>
    /// What a booking above all the cores <paramref name="queue"/> may give out now is told; null for any other. That budget follows what the other
    /// side of the machine uses and comes back, so the booking is not refused, but until then no run's end alone makes room for it.
    /// </summary>
    internal static string? MoreThanThereAre(Admission.AdmissionCost cost, NamedQueue queue) => queue.Cores > 0 && cost.Cores > queue.Cores + 1e-9
        ? $"that is more than the {queue.Cores:0.#} cores there are here now, so it waits for the budget to grow or for the other work to end"
        : null;

    static string? Memory(QueueReport.Snapshot q, Admission.AdmissionCost cost, Measured.Room? room)
    {
        // work on the other surface is judged by the machine's account where there is one, and by none of this queue's figures (Admission.MemFits)
        var elsewhere = cost.OnPeer && q.Queue.Machine is not null;
        var free = elsewhere ? q.Machine?.FreeMb ?? long.MaxValue : room?.FreeMemMb ?? q.Free.MemMb;
        // more taken than there is: that much has to end before any of it is free
        var over = !elsewhere && room is null && free < 0 ? $", {Canon.Mem(q.Queue.MemMb - free)} taken" : "";
        return cost.MemMb > Math.Max(0, free)
            ? $"short of memory: needs {Canon.Mem(cost.MemMb)}, " + (free > 0 ? $"{Canon.Mem(free)} free" : "none free") + (elsewhere ? " on this machine" : $" of {Canon.Mem(q.Queue.MemMb)}") + over
            : null;
    }

    /// <summary>What the other side of the machine uses that no run there booked: it comes off what this side may give out.</summary>
    static string OtherSide(Capacity.Surface? surface, bool memory)
    {
        if (surface is not { Physical: { } machine, Peer: { Outside: { } outside } peer }) return "";
        var side = peer.Load?.Os switch { "windows" => "Windows", "linux" => "WSL", _ => "the other side" };
        return memory
            ? outside.MemMb >= 1024 ? $"; {side} uses {Canon.Mem(outside.MemMb)} of {Canon.Mem(machine.MemMb)} outside bookings" : ""
            : outside.Cores >= 1 ? $"; {side} uses {outside.Cores:0.#} of {machine.Cores:0.#} cores outside bookings" : "";
    }

    static string MostHeld(QueueReport.Snapshot q, DateTime now, Func<RunRecord, double> holds, Func<double, string> say) =>
        q.Admitted.MaxBy(holds) is { } most && holds(most) is > 0 and var much ? $"; {Admission.Who(most)} holds the most, {say(much)}{EndsIn(most, now)}" : "";

    static string EndsIn(RunRecord r, DateTime now) =>
        Admission.PredictedEnd(r, now) is not { } end ? ", with no predicted end" : $", and should end in {(end - now < TimeSpan.FromMinutes(1) ? "under a minute" : Admission.DescribeEta(end, now))}";

    static string Count(int n, string what) => n == 1 ? $"1 {what}" : $"{n} {what}s";
}
