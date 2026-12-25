using System.Text.Json;

namespace Tman;

/// <summary>
/// Why a waiting run does not start now, in one plain sentence: `tman queue`, `waitReason` in its `--json`, and the "still queued" line. It is
/// worked out from the report's own numbers when somebody asks. The waiter's record keeps only what a pass decided
/// (<see cref="Arbiter.WaitNote"/>): with numbers that move in it, every pass would write every waiter.
/// </summary>
internal static class WaitReason
{
    /// <summary>How long a run waits before its "still queued" line carries the reason: most waits are over by then, and it costs a look at the queue.</summary>
    internal static readonly TimeSpan SaidAfter = TimeSpan.FromMinutes(5);

    /// <summary>The reason for <paramref name="r"/>, one of <paramref name="q"/>'s waiters. An explanation for people: nothing is decided by it.</summary>
    /// <param name="drain">Whether to name the run the queue drains for; false where the line has already said so.</param>
    internal static string Of(QueueReport.Snapshot q, RunRecord r, Capacity.Surface? surface, DateTime now, bool drain = true)
    {
        if (r.Waiting?.Gate is { } gate) return gate;
        // a run of another queue that also books a slot here waits here for the slot alone
        var here = r.Queue == q.Queue.Name;
        if (here && r.Waiting?.AlsoQueue is { } also) return $"waits for a slot in '{also}'";
        if (q.Admitted.FirstOrDefault(a => a.Exclusive) is { } alone) return $"{Admission.Who(alone)} runs alone here (--exclusive){EndsIn(alone, now)}";
        if (here && r.Exclusive && q.Admitted.Count > 0)
            return $"it runs alone (--exclusive), so it waits for the {Count(q.Admitted.Count, "run")} admitted here to end";

        var cost = here ? Admission.CostOf(r) : new Admission.AdmissionCost(0, 0, r.AlsoQueues?.FirstOrDefault(a => a.Name == q.Queue.Name)?.Slots ?? 0);
        // the room a pass judges by: the measured one where that decides, else the bookings
        var room = q.MeasuredMode == Config.Switch.On ? q.Room : null;
        if (room?.Closed is { } closed) return $"nothing new starts here now: {closed}";
        var reasons = new List<string>();
        if (Cores(q, cost, room) is { } cores) reasons.Add(cores + OtherSide(surface, memory: false) + MostHeld(q, now, a => Admission.ChargeOf(a).Cores, c => $"{c:0.#} cores"));
        if (Memory(q, cost, room) is { } memory) reasons.Add(memory + OtherSide(surface, memory: true) + MostHeld(q, now, a => Admission.ChargeOf(a).MemMb, m => Canon.Mem((long)m)));
        if (q.Queue.Slots is { } slots && cost.Slots > q.Free.Slots) reasons.Add($"short of slots: needs {cost.Slots}, {Math.Max(0, q.Free.Slots)} of {slots} free");

        var ahead = q.Waiting.TakeWhile(o => o.Id != r.Id).ToList();
        if (drain && q.DrainingFor is { } head && ahead.Any(o => o.Id == head.Run.Id))
            reasons.Add($"the queue is kept free for {Admission.Who(head.Run)}, ahead of it in line, so it starts first only if it would end before that run could start");
        if (reasons.Count > 0) return string.Join("; ", reasons);
        return ahead.Count > 0 ? $"there is room for it now, and {Count(ahead.Count, "run")} ahead of it in line" : "there is room for it now: it starts at the next look";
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
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or FormatException) { return null; }
    }

    static string? Cores(QueueReport.Snapshot q, Admission.AdmissionCost cost, Measured.Room? room)
    {
        var free = q.Free.Cores;
        if (room is not null)
        {
            // past the booked cores only the cores that stayed free lately count (A9)
            if (cost.Cores > free && room.LastingCores is null && room.NotLasting is { } not)
                return $"short of cores: needs {cost.Cores:0.#}, {Free(free)}, and none may start past the booked cores now: {not}";
            free = cost.Cores > free ? Math.Min(room.FreeCores, room.LastingCores ?? room.FreeCores) : room.FreeCores;
        }
        return cost.Cores > free + 1e-9 ? $"short of cores: needs {cost.Cores:0.#}, {Free(free)}" : null;

        string Free(double cores) => $"{Math.Max(0, cores):0.#} of {q.Queue.Cores:0.#} free";
    }

    static string? Memory(QueueReport.Snapshot q, Admission.AdmissionCost cost, Measured.Room? room)
    {
        // work on the other surface is judged by the machine's account where there is one, and by none of this queue's figures (Admission.MemFits)
        var elsewhere = cost.OnPeer && q.Queue.Machine is not null;
        var free = elsewhere ? q.Machine?.FreeMb ?? long.MaxValue : room?.FreeMemMb ?? q.Free.MemMb;
        return cost.MemMb > Math.Max(0, free)
            ? $"short of memory: needs {Canon.Mem(cost.MemMb)}, " + (free > 0 ? $"{Canon.Mem(free)} free" : "none free") + (elsewhere ? " on this machine" : $" of {Canon.Mem(q.Queue.MemMb)}")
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
