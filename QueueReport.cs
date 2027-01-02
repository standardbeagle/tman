using System.Text;
using System.Text.Json;

namespace Tman;

/// <summary>
/// `tman queue`: each machine queue as admission sees it — its budget, what is admitted and what
/// that books, the host load no admitted run accounts for, who waits and in what order, and whether
/// a run of a given cost would be admitted now. The verdict is <see cref="Admission.Admits"/>
/// itself, asked about a run that has not arrived, so a scheduler reading it never re-derives the
/// queue's rules from the numbers and drifts from them.
/// </summary>
public static class QueueReport
{
    /// <summary>One queue at one instant.</summary>
    /// <param name="Admitted">Every live admission, in admission order; the totals are over these.</param>
    /// <param name="Waiting">Every live waiter, in line order.</param>
    /// <param name="Unattributed">Host load no admitted run accounts for; null where it cannot be measured.</param>
    /// <param name="Free">
    /// Budget less what is booked — admissions, and the unattributed load while anything is admitted,
    /// as admission books it. Negative when the queue is oversubscribed.
    /// </param>
    /// <param name="Probe">The cost the verdict was asked for.</param>
    /// <param name="AdmitsProbe">Whether a finite run costing <paramref name="Probe"/>, arriving now, is admitted at once.</param>
    /// <param name="MachineAlone">Why the other surface does not keep the account this one admits by, or null.</param>
    /// <param name="Machine">The memory account Windows and WSL share (<see cref="MachineMemory"/>); it decides only when <paramref name="MachineMode"/> is on.</param>
    public sealed record Snapshot(
        NamedQueue Queue,
        List<RunRecord> Admitted,
        List<RunRecord> Waiting,
        Admission.AdmissionCost Booked,
        Admission.AdmissionCost? Unattributed,
        Admission.AdmissionCost Free,
        bool ExclusiveHeld,
        Admission.AdmissionCost Probe,
        bool AdmitsProbe,
        NamedQueue Declared,
        Admission.ReservationInfo? Reservation = null,
        (RunRecord Run, bool Reserved)? DrainingFor = null,
        Measured.Room? Room = null,
        bool MeasuredAdmitsProbe = false,
        bool BookedAdmitsProbe = false,
        Config.Switch MeasuredMode = Config.Switch.Off,
        DateTime? ProbeStart = null,
        double? CappedProbeCores = null,
        HostAccount? Machine = null,
        Config.Switch MachineMode = Config.Switch.Off,
        string? MachineAlone = null,
        string? ProbeStartUnknown = null,
        (long MemMb, IReadOnlyList<string> Repos)? Lends = null);

    /// <param name="probeCores">Cores to ask the verdict for; null for the queue's default cost.</param>
    /// <param name="surface">What this surface may book; null reads it from the machine config.</param>
    /// <param name="probeLabels">The labels of the run asked about, where the answer turns on them: what gives way for memory is judged by them.</param>
    public static Snapshot Take(NamedQueue declared, List<RunRecord> all, double? probeCores, long? probeMemMb, DateTime now,
        int? probeSlots = null, Capacity.Surface? surface = null, SortedDictionary<string, string>? probeLabels = null)
    {
        surface ??= Capacity.Current();
        // the budget admission judges by: declared, cut to what the surface may book (see Capacity)
        var queue = Capacity.Effective(declared, surface);
        var admitted = Admission.AdmittedRuns(queue.Name, all).OrderBy(r => r.AdmittedUtc).ThenBy(r => r.Id, StringComparer.Ordinal).ToList();
        // the line's own order (Admission.Position): join time, then id; a waiter whose tman died holds no place
        // a run that waits in another queue for a slot here is in this line as well, behind the waiters of this queue by its own join time
        var waiting = all
            .Where(r => r is { State: RunState.Queued, AdmittedUtc: null, QueuedUtc: not null }
                        && (r.Queue == queue.Name || r.AlsoQueues?.Any(a => a.Name == queue.Name) == true)
                        && Look.Alive(r))
            .OrderBy(r => Admission.LineTime(r)).ThenBy(r => r.Id, StringComparer.Ordinal)
            .ToList();
        var booked = new Admission.AdmissionCost(
            admitted.Sum(r => r.AdmittedCores ?? 0), admitted.Sum(r => r.AdmittedMemMb ?? 0), admitted.Sum(r => r.AdmittedSlots ?? 0));
        // what admission charges the admitted runs: each at the larger of its booking and its use now
        var charged = new Admission.AdmissionCost(
            admitted.Sum(r => Admission.ChargeOf(r).Cores), admitted.Sum(r => Admission.ChargeOf(r).MemMb), booked.Slots);
        var host = Admission.MeasureHost();
        var unattributed = Admission.UnattributedLoad(admitted, host);
        // what admission books beside the admitted runs: the user's load beyond their reserve
        var outside = Capacity.BeyondReserve(unattributed, surface);
        // where the machine keeps its own account, work on the other surface takes the machine's memory and none of this queue's (Admission.MemFits)
        var elsewhereMb = queue.Machine is null ? 0 : Admission.Booked.Of(admitted.Select(Admission.ChargeOf)).PeerMemMb;
        var free = new Admission.AdmissionCost(
            queue.Cores - charged.Cores - (outside?.Cores ?? 0), queue.MemMb - (charged.MemMb - elsewhereMb) - (outside?.MemMb ?? 0),
            (queue.Slots ?? 0) - booked.Slots);

        var probe = new Admission.AdmissionCost(probeCores ?? queue.DefaultCores, probeMemMb ?? queue.DefaultMemMb,
            probeSlots ?? queue.DefaultSlots);
        // a run that has not arrived: it joins the line now, behind every waiter, as an ordinary
        // finite run — the "~" id sorts after every real id, so an equal join time puts it last too
        var arrival = new RunRecord
        {
            Id = "~arrival", Command = "", Args = [], State = RunState.Queued, Queue = queue.Name, QueuedUtc = now, Labels = probeLabels, TellsItYields = true,
        };
        // the room the machine really has (Measured): what a pass would judge a waiter by, beside its bookings
        var pressure = PressureState.Current(now);
        var (mode, margin) = Measured.Settings();
        var capsCpu = Confinement.CanHoldCpuQuota && Arbiter.CpuCapping(mode) == Config.Switch.On;
        Yielding.Mark([.. all, arrival], mode, pressure);
        queue = queue with { CapsCpu = capsCpu, NeverCapped = Arbiter.NeverCapped(), Slowed = pressure?.Slowed == true };
        var room = Measured.RoomOf(queue, admitted, pressure, host, margin, now, Admission.ReserveLoad(unattributed, surface));
        // as a pass judges it: without it a starved CI hold that starts past the cores keeps no place here, where such a hold drains for runs (S1)
        queue = Arbiter.KnowingFreeMemory(queue, declared, surface, room);
        var account = Arbiter.MachineAccount(queue, declared, surface);
        (arrival.AdmittedCores, arrival.AdmittedMemMb, arrival.AdmittedSlots) = (probe.Cores, probe.MemMb, probe.Slots);
        Func<RunRecord, RunRecord?, DateTime?> startOf = (head, beside) => Measured.StartEta(room, head, beside, admitted, queue, now);
        // the line as a pass sees it: a run that only waits for another queue's slot, or for its class, keeps nobody here from starting
        var line = Admission.LineOnly(all);
        // the part of the margin a pass lends to the longest waiter there is no memory for (Arbiter.Pass): to a run that arrives when nobody waits so.
        // Who asks does not say what runs like it needed, so the answer holds for one whose need is known (Measured.NeedIsKnown)
        bool GivesWay(RunRecord r) => pressure is { KeepsOut: not null } && r is not { Hold: true, HeldRunning: true } && pressure.Reaches(r);
        var lends = room.MayLend && !line.Any(w => w is { State: RunState.Queued, AdmittedUtc: null, QueuedUtc: not null } && w.Queue == queue.Name && Look.Alive(w)
            && GivesWay(w) && !room.HasMemoryFor(Measured.CandidateCost(w, Admission.CostOf(w))));
        if (lends && GivesWay(arrival)) room.Lend(probe);
        var noRoom = GivesWay(arrival) && pressure!.GrowthReserve is not null && !room.HasMemoryFor(probe)
            && admitted.Any(r => !Admission.Undrainable(r) && !Admission.IdleRun(r, now));
        var view = new LineView(queue, line, admitted, outside)
        {
            Room = room, RoomAdmits = mode == Config.Switch.On, StartInRoom = startOf,
            // a start by the room also fits the machine itself (A10), asked as the pass asks it
            FreeOnTheMachine = (c, beside) => MachineMemory.HoldsUnbooked(c, account, known: true, 0, beside),
        };
        var (booked0, byRoom) = (view.ByBookings(arrival, probe), view.ByRoom(arrival, probe));
        // either door lets it in, as in the pass
        var admits = booked0 || mode == Config.Switch.On && byRoom;
        // the reservation, judged as admission judges it: the effective budget, beside outside load
        var reservation = Admission.ReservationOf(queue, line, admitted, outside, now);
        // nor while the machine's state keeps new work out (Arbiter.Pass), so a scheduler asking is told so
        var refused = pressure?.Refusing(probe, all, now) is not null || MachineMemory.Block(probe, queue.Machine, 0) is not null || noRoom;
        admits &= !refused;
        // not admitted at what it asks for: the cores a pass would admit it at, held to them (Admission.CoreCapped), as the arbiter judges it
        double? capped = null;
        if (!admits && !refused && capsCpu && view.Decide(arrival, probe, fewerCores: true) is { Door: Door.FewerCores } fewer)
            capped = fewer.Cost.Cores;
        var probeStart = Measured.ExpectedStart(room, arrival, waiting.TakeWhile(w => Admission.LineTime(w) <= now).Where(w => (w.Queue != queue.Name || line.Contains(w)) && !Yielding.LetsPass(w, arrival)),
            admitted, queue, now, out var startUnknown, (c, ahead) => MachineMemory.HoldsUnbooked(c, account, known: true, ahead));
        return new Snapshot(queue, admitted, waiting, booked, unattributed, free,
            Admission.ExclusiveHeld(queue.Name, all), probe, admits, declared, reservation, Admission.DrainingFor(queue, all, admitted, outside, now),
            room, byRoom && !refused, booked0 && !refused, mode, probeStart, capped,
            surface.Machine is { } m ? MachineMemory.Account(m, queue.Name, now) : null, surface.Machine?.Setting.Mode ?? Config.Switch.Off,
            MachineAlone(surface), startUnknown, lends && pressure?.KeepsOut is { } repos ? (room.LendableMb, repos) : null);
    }

    // the lock and the kept room bind only a surface that takes part: said here, since the machine is oversubscribed without a trace otherwise
    static string? MachineAlone(Capacity.Surface surface) =>
        surface.Machine is { Setting.Mode: Config.Switch.On } && surface.Peer is { Reachable: true, Load: { } load } && load.MachineMemory is not "on"
            ? load.MachineMemory is { } other ? $"the other side has machine-memory \"{other}\"" : "the other side's tman is too old for machine-memory" : null;

    /// <summary>`tman queue --json`. Entries are filtered by <paramref name="filter"/>; the totals never are.</summary>
    /// <param name="classes">Each class of runs and its memory ceiling (<see cref="RunClass.Report"/>); none when null.</param>
    /// <param name="configErrors">Declarations the machine config refused without refusing the file (<see cref="Config.MachineConfigErrors"/>).</param>
    public static string Json(IReadOnlyList<Snapshot> queues, IReadOnlyDictionary<string, string> filter, DateTime now,
        Capacity.Surface? surface = null, IReadOnlyList<RunClass.Snapshot>? classes = null, IReadOnlyList<string>? configErrors = null) =>
        JsonReport.Document(w =>
        {
            // this machine's clock: every *At below is in it, and has an *InSeconds beside it relative to this (N5)
            JsonReport.Time(w, "now", now);
            JsonReport.Features(w);
            w.WriteStartObject("host");
            // the name a window's grant for a run here must carry (WindowGrant), and whether this machine can check one
            w.WriteString("name", Environment.MachineName);
            w.WriteBoolean("takesWindowGrants", WindowGrant.KeyInstalled());
            w.WriteNumber("cores", Host.Cores);
            w.WriteNumber("memMb", Host.MemMb);
            if (surface?.Reserve is { } reserve) Cost(w, "userReserve", reserve.Cores, reserve.MemMb);
            else w.WriteNull("userReserve");
            Physical(w, surface);
            Pressure(w, now);
            w.WriteEndObject();
            w.WriteStartArray("configErrors");
            foreach (var e in configErrors ?? []) w.WriteStringValue(e);
            w.WriteEndArray();
            // a class's ceiling counts its members in every queue, so it is the machine's, beside the queues
            w.WriteStartArray("classes");
            foreach (var c in classes ?? [])
            {
                w.WriteStartObject();
                w.WriteString("name", c.Name);
                w.WriteNumber("ceilingMb", c.CeilingMb);
                w.WriteNumber("heldMb", c.HeldMb);
                w.WriteNumber("waiting", c.Waiting);
                // two files may declare the class: each copy applies, and is told apart by the file it came from
                if (c.Source is not null) w.WriteString("source", c.Source);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteStartArray("queues");
            foreach (var q in queues)
            {
                w.WriteStartObject();
                w.WriteString("name", q.Queue.Name);
                SlotCost(w, "budget", q.Queue.Cores, q.Queue.MemMb, q.Queue.Slots);
                SlotCost(w, "declaredBudget", q.Declared.Cores, q.Declared.MemMb, q.Declared.Slots);
                SlotCost(w, "defaultCost", q.Queue.DefaultCores, q.Queue.DefaultMemMb, q.Queue.DefaultSlots);
                w.WriteNumber("timeoutSeconds", q.Queue.Timeout.TotalSeconds);
                w.WriteNumber("starvationBoundSeconds", Admission.StarvationBound.TotalSeconds);
                w.WriteNumber("backfillUntilSeconds", Admission.BackfillUntil(q.Queue).TotalSeconds);
                w.WriteNumber("maxReservationWaitSeconds", Admission.MaxReservationWait.TotalSeconds);
                SlotCost(w, "booked", q.Booked.Cores, q.Booked.MemMb, q.Booked.Slots);
                if (q.Unattributed is { } u) Cost(w, "unattributed", u);
                else w.WriteNull("unattributed");
                SlotCost(w, "free", q.Free.Cores, q.Free.MemMb, q.Queue.Slots is null ? null : q.Free.Slots);
                w.WriteBoolean("exclusiveHeld", q.ExclusiveHeld);
                // a run may start here at fewer cores than it asked for, with time limits as much longer; and the repositories whose runs never do.
                // What places a run on several machines reads both before it sends one here for such a start.
                w.WriteBoolean("capsCpu", q.Queue.CapsCpu);
                w.WriteStartArray("neverCapped");
                foreach (var repo in (q.Queue.NeverCapped ?? new HashSet<string>()).Order(StringComparer.Ordinal)) w.WriteStringValue(repo);
                w.WriteEndArray();
                // draining: a reservation, or a waiter past backfill-until, holds back later arrivals
                // unless they end before the run it drains for could start, or fit beside it
                w.WriteBoolean("draining", q.DrainingFor is not null);
                if (q.DrainingFor is { } head)
                {
                    w.WriteStartObject("drainingFor");
                    w.WriteString("id", head.Run.Id);
                    w.WriteString("name", head.Run.Name ?? Path.GetFileName(head.Run.Command));
                    w.WriteString("reason", DrainReason(head));
                    w.WriteNumber("inLineSeconds", Math.Floor(Admission.InLine(head.Run, now).TotalSeconds));
                    w.WriteEndObject();
                }
                else w.WriteNull("drainingFor");
                if (q.Reservation is { } reservation) JsonReport.ReservationBody(w, "reservation", reservation, self: null);
                else w.WriteNull("reservation");
                w.WriteNumber("admittedCount", q.Admitted.Count);
                w.WriteNumber("waitingCount", q.Waiting.Count);
                w.WriteStartObject("probe");
                w.WriteNumber("cores", q.Probe.Cores);
                w.WriteNumber("memMb", q.Probe.MemMb);
                w.WriteNumber("slots", q.Probe.Slots);
                w.WriteBoolean("admitsNow", q.AdmitsProbe);
                // the two verdicts apart: by bookings alone, and by the room the machine really has (whichever mode is set)
                w.WriteBoolean("bookedAdmitsNow", q.BookedAdmitsProbe);
                w.WriteBoolean("measuredAdmitsNow", q.MeasuredAdmitsProbe);
                // when such a run is expected to start here, at the end of the line (Measured.ExpectedStart): what a scheduler over several machines compares
                JsonReport.Time(w, "expectedStartAt", q.ProbeStart, now);
                JsonReport.String(w, "expectedStartUnknown", q.ProbeStartUnknown);
                // admitted now at fewer cores, held to them (cpu-capped); null when it is admitted in full, or would wait anyway
                if (q.CappedProbeCores is { } cc) w.WriteNumber("cappedAdmitsAtCores", cc); else w.WriteNull("cappedAdmitsAtCores");
                w.WriteEndObject();
                if (q.Room is { } room)
                {
                    w.WriteStartObject("measured");
                    w.WriteString("mode", q.MeasuredMode.ToString().ToLowerInvariant());
                    // memory beside `freeMemMb` that the next run without enough may take of the margin, for work of these repositories that gives way
                    if (q.Lends is { } lends)
                    {
                        w.WriteStartObject("lends");
                        w.WriteNumber("memMb", lends.MemMb);
                        w.WriteStartArray("repos");
                        foreach (var repo in lends.Repos) w.WriteStringValue(repo);
                        w.WriteEndArray();
                        w.WriteEndObject();
                    }
                    room.Write(w);
                    w.WriteEndObject();
                }
                else w.WriteNull("measured");
                if (q.Machine is { } machine)
                {
                    // the machine's own memory, which Windows and WSL share: what a run on the other surface (on=peer) is judged by
                    w.WriteStartObject("machine");
                    w.WriteString("mode", q.MachineMode.ToString().ToLowerInvariant());
                    w.WriteNumber("cores", machine.Cores);
                    w.WriteNumber("memMb", machine.MemMb);
                    w.WriteNumber("freeMemMb", machine.FreeMb);
                    w.WriteBoolean("countsAll", machine.CountsAll);
                    JsonReport.String(w, "unreadable", machine.Unreadable);
                    JsonReport.String(w, "alone", q.MachineAlone);
                    w.WriteEndObject();
                }
                else w.WriteNull("machine");

                w.WriteStartArray("admitted");
                foreach (var r in q.Admitted.Where(r => Labels.Match(r.Labels, filter)))
                {
                    w.WriteStartObject();
                    Identity(w, r);
                    w.WriteNumber("cores", r.AdmittedCores ?? 0);
                    w.WriteNumber("memMb", r.AdmittedMemMb ?? 0);
                    w.WriteNumber("slots", r.AdmittedSlots ?? 0);
                    JsonReport.Number(w, "currentCores", r.CurrentCores);
                    JsonReport.Number(w, "currentMemMb", r.CurrentMemMb);
                    w.WriteNumber("peakMemMb", r.PeakMemMb);
                    var charge = Admission.ChargeOf(r);
                    w.WriteStartObject("charged");
                    w.WriteNumber("cores", Math.Round(charge.Cores, 1));
                    w.WriteNumber("memMb", charge.MemMb);
                    w.WriteEndObject();
                    // it yields its cores to every run that does not, unless it gets hardly any CPU
                    w.WriteBoolean("yields", r.Yields == true);
                    w.WriteBoolean("starved", r.Starved);
                    // a run, or a hold's work, that has done nothing for hours: since when; its booked cores are charged to nobody
                    JsonReport.Time(w, "idleSince", HoldUsage.IdleSince(r, now));
                    // when it was last seen to do anything, however lately; null when tman cannot tell
                    JsonReport.Time(w, "activeAt", HoldUsage.ActiveAt(r, now));
                    if (Admission.OverBooking(r) is { } over)
                    {
                        w.WriteStartObject("overBooking");
                        w.WriteNumber("cores", over.Cores);
                        w.WriteNumber("memMb", over.MemMb);
                        w.WriteEndObject();
                    }
                    else w.WriteNull("overBooking");
                    // held by the kernel this tick: its cpu quota, or reclaim at its memory.high
                    w.WriteBoolean("throttled", r.ThrottledNow || r.MemThrottledNow);
                    w.WriteBoolean("memThrottled", r.MemThrottledNow);
                    JsonReport.Time(w, "queuedAt", r.QueuedUtc);
                    JsonReport.Time(w, "admittedAt", r.AdmittedUtc);
                    w.WriteNull("position");
                    JsonReport.Number(w, "queuedSeconds", r.QueuedSeconds);
                    // when its history says it ends, for an ETA; and what it may still add to the memory in use (Measured)
                    JsonReport.Time(w, "predictedEndAt", Admission.PredictedEnd(r, now), now);
                    w.WriteNumber("toComeMb", Measured.ToComeMb(r, now));
                    if (r.MemNeedCurve is not null || r.Prediction?.RestPeakMb is not null)
                        JsonReport.Number(w, "restPeakMb", Measured.RestPeak(r, Measured.WorkedFor(r, now)));
                    Kind(w, r);
                    JsonReport.WriteLabels(w, r.Labels);
                    w.WriteEndObject();
                }
                w.WriteEndArray();

                w.WriteStartArray("waiting");
                foreach (var (r, position) in Line(q, filter))
                {
                    w.WriteStartObject();
                    Identity(w, r);
                    w.WriteNumber("position", position);
                    JsonReport.Time(w, "queuedAt", r.QueuedUtc);
                    w.WriteNull("admittedAt");
                    w.WriteNumber("waitedSeconds", Math.Max(0, (now - r.QueuedUtc!.Value).TotalSeconds));
                    w.WriteNumber("cores", r.AdmittedCores ?? 0);
                    w.WriteNumber("memMb", r.AdmittedMemMb ?? 0);
                    w.WriteNumber("slots", r.AdmittedSlots ?? 0);
                    Kind(w, r);
                    w.WriteBoolean("starving", Admission.InLine(r, now) >= Admission.StarvationBound);
                    w.WriteBoolean("reserve", r.Reserve);
                    w.WriteBoolean("reservedBySize", r.ReservedBySize);
                    w.WriteBoolean("holdsReservation", q.Reservation?.Holder.Id == r.Id);
                    w.WriteBoolean("yields", Yielding.Is(r));
                    w.WriteBoolean("reservationLapsed", Admission.LapsedReserver(r, now));
                    // the time in line from which a later run that passes it by ending first is recorded; null until it drains the queue
                    if (r.CutoffSeconds is { } cutoff) w.WriteNumber("cutoffSeconds", cutoff); else w.WriteNull("cutoffSeconds");
                    JsonReport.WaitingForOutside(w, r);
                    // since when the room the machine really has would have started it (Measured), and how long that is
                    JsonReport.Time(w, "measuredSince", r.MeasuredSinceUtc);
                    // its place in line (tman prio) and an override asked for it (tman start-now)
                    // when it is predicted to start: when the admitted runs' predicted ends free room for it and for every waiter ahead of
                    // it together (an estimate for an ETA, never a promise; null when nothing ahead is predictable)
                    var ahead = q.Waiting.TakeWhile(o => o.Id != r.Id).Where(o => !Yielding.LetsPass(o, r)).ToList();
                    var withAhead = ahead.Select(Admission.CostOf)
                        .Aggregate(Admission.CostOf(r), (t, c) => new Admission.AdmissionCost(t.Cores + c.Cores, t.MemMb + c.MemMb, t.Slots + c.Slots));
                    JsonReport.Time(w, "predictedStartAt", Admission.StartEta(withAhead, q.Admitted, null, q.Queue, now, out _, out _, waiter: r), now);
                    string? startUnknown = null;
                    JsonReport.Time(w, "expectedStartAt", q.Room is { } here ? Measured.ExpectedStart(here, r, ahead, q.Admitted, q.Queue, now, out startUnknown,
                        (c, before) => MachineMemory.HoldsUnbooked(c, q.Machine, known: true, before)) : null, now);
                    JsonReport.String(w, "expectedStartUnknown", startUnknown);
                    JsonReport.Number(w, "predictedWallSeconds", r.Prediction?.MedianWallSeconds is > 0 ? r.Prediction.MedianWallSeconds : r.Prediction?.WallSeconds);
                    w.WriteNumber("priority", Admission.PriorityOf(r));
                    JsonReport.Time(w, "startNowAt", r.StartNowUtc);
                    JsonReport.String(w, "startNowBy", r.StartNowBy);
                    w.WriteBoolean("startNowGranted", r.StartNowGranted == true);
                    JsonReport.String(w, "startNowRefused", r.StartNowRefused);
                    JsonReport.String(w, "passedByUser", r.PassedByUser);
                    JsonReport.String(w, "waitingOn", r.Waiting?.Gate);
                    // the same for every waiter, room or line included, for people to read
                    w.WriteString("waitReason", WaitReason.Of(q, r, surface, now));
                    JsonReport.WriteLabels(w, r.Labels);
                    w.WriteEndObject();
                }
                w.WriteEndArray();
                w.WriteEndObject();
            }
            w.WriteEndArray();
        });

    /// <summary>`tman queue`: one block per queue, the totals line first.</summary>
    public static string Text(IReadOnlyList<Snapshot> queues, IReadOnlyDictionary<string, string> filter, DateTime now,
        IReadOnlyList<RunClass.Snapshot>? classes = null, IReadOnlyList<string>? configErrors = null, Capacity.Surface? surface = null)
    {
        var sb = new StringBuilder();
        foreach (var e in configErrors ?? []) sb.AppendLine($"config error: {e}");
        if (PressureState.Current(now) is { } pressure && GateLines(pressure) is { Length: > 0 } gates) sb.AppendLine(gates);
        foreach (var c in classes ?? [])
            sb.AppendLine($"class \"{c.Name}\": ceiling {Canon.Mem(c.CeilingMb)}; held {Canon.Mem(c.HeldMb)}; {c.Waiting} waiting on the ceiling");
        foreach (var q in queues)
        {
            if (sb.Length > 0) sb.AppendLine();
            sb.AppendLine(
                $"queue \"{q.Queue.Name}\": budget {Describe(q.Queue.Cores, q.Queue.MemMb)}; booked {Describe(q.Booked)}; " +
                (q.Unattributed is { } u ? $"unattributed {Describe(u)}; " : "unattributed not measured; ") +
                $"free {Describe(q.Free)}" +
                (q.Queue.Slots is { } slots ? $"; slots {q.Booked.Slots}/{slots} booked" : "") +
                (q.ExclusiveHeld ? "; held by an exclusive run" : ""));
            sb.AppendLine($"  a {Describe(q.Probe)} run arriving now: {(q.AdmitsProbe ? "admitted" : "waits")}");
            if (q.Room is { } room && q.MeasuredMode != Config.Switch.Off)
                sb.AppendLine($"  measured ({q.MeasuredMode.ToString().ToLowerInvariant()}): {room.Describe()}; " +
                              $"would {(q.MeasuredAdmitsProbe ? "admit" : "not admit")} it, " +
                              $"{q.Waiting.Count(r => r.MeasuredSinceUtc is not null)} of {q.Waiting.Count} waiting would have started");
            if (q.Machine is { } machine)
                sb.AppendLine($"  this machine's memory ({q.MachineMode.ToString().ToLowerInvariant()}): " + (machine.Unreadable is { } unreadable
                    ? $"not known: {unreadable}"
                    : $"{Canon.Mem(Math.Max(0, machine.FreeMb))} free for {(machine.CountsAll ? "work on either surface" : "work on the other surface")}, " +
                      $"{Describe(machine.Cores, Math.Max(0, machine.MemMb))} to book")
                    + (q.MachineAlone is { } alone ? $"; {alone}, so both may start into the same room" : ""));
            if (q.Reservation is { } res)
                sb.AppendLine(
                    $"  draining for a reservation by {Admission.Who(res.Holder)}: " +
                    (res.Behind is { } ahead ? $"it would fit now, and waits behind {Admission.Who(ahead)}"
                        : res.WaitingOn.Count == 0 ? "waiting for room beside holds and outside load"
                        : $"waiting on {string.Join(", ", res.WaitingOn.Select(Admission.Who))}") +
                    $"; {Admission.DescribeEta(res.Eta, now)}; later runs wait unless predicted to end first");
            if (q.DrainingFor is { Reserved: false } head)
                sb.AppendLine(
                    $"  draining for {Admission.Who(head.Run)}: in line for {Canon.Duration(Admission.InLine(head.Run, now))}, past " +
                    (head.Run.Exclusive ? $"the starvation bound ({Canon.Duration(Admission.StarvationBound)})" : $"backfill-until ({Canon.Duration(Admission.BackfillUntil(q.Queue))})") +
                    "; later runs start only if they end before it could, or fit beside it");
            var admitted = q.Admitted.Where(r => Labels.Match(r.Labels, filter)).ToList();
            var waiting = Line(q, filter).ToList();
            if (admitted.Count == 0 && waiting.Count == 0) continue;
            sb.AppendLine($"  {"",-4}{"ID",-18}{"NAME",-16}{"CORES",-7}{"MEM",-9}{"AGE",-8}COMMAND");
            foreach (var r in admitted)
            {
                Row(sb, "run", r, r.AdmittedUtc!.Value, now);
                PredictedLine(sb, r);
                if (Admission.OverBooking(r) is not null)
                    sb.AppendLine($"  {"",-4}over its booking: uses {Describe(Admission.ChargeOf(r))} of {Describe(Admission.CostOf(r))} booked, and is charged what it uses");
                if (r.Yields == true)
                    sb.AppendLine($"  {"",-4}yields{(r.Starved ? ", but hardly runs, so its cores count as taken until it does" : ": for runs that do not, its cores are free")}");
                if (HoldUsage.IdleSince(r, now) is { } idle)
                    sb.AppendLine($"  {"",-4}idle for {Canon.Duration(now - idle)}{IdleMeans(r)}");
                if (r.MemThrottledNow)
                    sb.AppendLine($"  {"",-4}throttled: held at its memory.high by reclaim, so it runs slowly");
            }
            foreach (var (r, position) in waiting)
            {
                Row(sb, $"#{position}", r, r.QueuedUtc!.Value, now);
                PredictedLine(sb, r);
                sb.AppendLine($"  {"",-4}{WaitReason.Of(q, r, surface, now)}");
                if (q.Reservation?.Holder.Id == r.Id)
                    sb.AppendLine($"  {"",-4}holds the queue's reservation{(r.ReservedBySize ? ", for its size" : "")}" +
                        (r.ReservedUtc is { } at ? $" (lapses in {Canon.Duration(at + Admission.MaxReservationWait - now)})" : ""));
                else if (Admission.LapsedReserver(r, now))
                    sb.AppendLine($"  {"",-4}its reservation lapsed after {Canon.Duration(Admission.MaxReservationWait)}: it waits in normal order, and drains past backfill-until as any waiter does");
            }
        }
        return sb.ToString().TrimEnd();
    }

    // an exclusive run waits for the queue to empty, not for room: it holds later runs back from the shorter bound (Admission.PastBackfill)
    static string DrainReason((RunRecord Run, bool Reserved) d) =>
        d.Reserved ? "reservation" : d.Run.Exclusive ? "past-starvation-bound" : "past-backfill-until";

    /// <summary>The waiters <paramref name="filter"/> keeps, each with its place in the whole line.</summary>
    static IEnumerable<(RunRecord Run, int Position)> Line(Snapshot q, IReadOnlyDictionary<string, string> filter) =>
        q.Waiting.Select((r, i) => (r, i + 1)).Where(e => Labels.Match(e.r.Labels, filter));

    static void Row(StringBuilder sb, string place, RunRecord r, DateTime since, DateTime now) =>
        sb.AppendLine(
            $"  {place,-4}{r.Id,-18}{Canon.Ellipsize(r.Name ?? "-", 15),-16}{r.AdmittedCores ?? 0,-7:0.#}" +
            $"{Canon.Mem(r.AdmittedMemMb ?? 0),-9}{Canon.Duration(now - since),-8}{Canon.CommandLine(r.Command, r.Args)}");

    static string Describe(Admission.AdmissionCost c) => Describe(c.Cores, c.MemMb);

    static string Describe(double cores, long memMb) =>
        $"{cores:0.#} cores, " + (memMb < 0 ? "-" + Canon.Mem(-memMb) : Canon.Mem(memMb));

    static void Identity(Utf8JsonWriter w, RunRecord r)
    {
        w.WriteString("id", r.Id);
        JsonReport.String(w, "name", r.Name);
        JsonReport.String(w, "alias", r.Alias);
        w.WriteString("command", Canon.CommandLine(r.Command, r.Args, full: true));
        w.WriteNumber("pid", r.Pid);
        w.WriteNumber("runnerPid", r.RunnerPid);
    }

    static void Kind(Utf8JsonWriter w, RunRecord r)
    {
        w.WriteBoolean("exclusive", r.Exclusive);
        w.WriteBoolean("hold", r.Hold);
        w.WriteBoolean("service", r.Service);
        w.WriteBoolean("detached", r.Detached);
        JsonReport.Owner(w, r);
        JsonReport.String(w, "agentSession", r.AgentSession);
        Predicted(w, r);
    }

    /// <summary>What the run's history predicted, beside what it booked ("cores"/"memMb"): the booking is the prediction raised to any declared floor.</summary>
    internal static void Predicted(Utf8JsonWriter w, RunRecord r) => Predicted(w, r.Prediction);

    internal static void Predicted(Utf8JsonWriter w, History.Prediction? prediction)
    {
        if (prediction is not { } p) { w.WriteNull("predicted"); return; }
        w.WriteStartObject("predicted");
        // a prediction of duration alone (a CI job's hold on the peer surface) says nothing of cores or memory: null, never 0
        if (p.WallOnly) { w.WriteNull("cores"); w.WriteNull("memMb"); }
        else { w.WriteNumber("cores", p.Cores); w.WriteNumber("memMb", p.MemMb); }
        w.WriteBoolean("wallOnly", p.WallOnly);
        w.WriteNumber("wallSeconds", p.WallSeconds);
        w.WriteNumber("medianWallSeconds", p.MedianWallSeconds);
        w.WriteNumber("cpuSeconds", p.CpuSeconds);
        w.WriteNumber("runs", p.Runs);
        w.WriteNumber("factor", p.Factor);
        w.WriteString("source", p.Source);
        w.WriteString("key", p.Key);
        w.WriteString("why", p.Why);
        w.WriteEndObject();
    }

    /// <summary>What an idle hold or run gives up, and to whom (<see cref="Admission.ChargeFor"/>); nothing where it booked no cores or nothing starts beside it.</summary>
    static string IdleMeans(RunRecord r) =>
        r.AdmittedCores is not > 0 || r.Exclusive ? ""
        : r.Hold ? ": its booked cores are free for others until it uses CPU again"
        : ": its booked cores are free for runs that end (not for holds or services) until it uses CPU again";

    static void PredictedLine(StringBuilder sb, RunRecord r)
    {
        if (r.Prediction is { } p)
            sb.AppendLine($"  {"",-4}{PredictionText(p)}, booked {Describe(Admission.CostOf(r))}: {p.Why}");
    }

    internal static string PredictionText(History.Prediction p) =>
        p.WallOnly ? $"predicted wall time {Canon.Duration(TimeSpan.FromSeconds(p.WallSeconds))} (its use is the peer's)" : $"predicted {Describe(p.Cores, p.MemMb)}";

    /// <summary>A line for each gate that is not open; empty when both are.</summary>
    internal static string GateLines(PressureState s) => string.Join(Environment.NewLine,
        s.Gates.Where(g => g.State != Gate.Phase.Open)
            .Select(g => (g.Enforced ? "nothing new starts here now: " : "would start nothing new here now (observing only): ") + g.Describe()));

    /// <summary>
    /// <c>host.pressure</c>: what the watcher last judged of this side, or null when nobody is watching (no tman is
    /// running, it is switched off, or this platform has no measure of it).
    /// </summary>
    internal static void Pressure(Utf8JsonWriter w, DateTime now)
    {
        if (PressureState.Current(now) is not { } s) { w.WriteNull("pressure"); return; }
        w.WriteStartObject("pressure");
        JsonReport.Time(w, "at", s.AtUtc);
        w.WriteBoolean("memory", s.Memory);
        w.WriteBoolean("cpu", s.Cpu);
        JsonReport.Number(w, "memExpectedMb", s.ExpectedMb);
        JsonReport.Number(w, "memLimitMb", s.LimitMb);
        JsonReport.Number(w, "memBookedMb", s.BookedMb);
        foreach (var (name, g) in new[] { ("pressureGate", s.Pressure), ("floorGate", s.Floor) })
        {
            w.WriteStartObject(name);
            w.WriteString("state", g.State.ToString().ToLowerInvariant());
            w.WriteBoolean("enforced", g.Enforced);
            JsonReport.String(w, "why", g.Why);
            JsonReport.Time(w, "since", g.SinceUtc);
            w.WriteEndObject();
        }
        w.WriteEndObject();
    }

    /// <summary>The physical host this surface shares, and what the peer surface was found to book; null when none is declared.</summary>
    static void Physical(Utf8JsonWriter w, Capacity.Surface? surface)
    {
        if (surface?.Physical is not { } p) { w.WriteNull("physical"); return; }
        w.WriteStartObject("physical");
        w.WriteString("name", p.Name);
        w.WriteNumber("cores", p.Cores);
        w.WriteNumber("memMb", p.MemMb);
        w.WriteNumber("share", p.Share);
        JsonReport.String(w, "peerStore", p.Peer);
        if (surface.Peer is { } peer)
        {
            w.WriteStartObject("peer");
            w.WriteBoolean("reachable", peer.Reachable);
            Cost(w, "booked", peer.Cores, peer.MemMb);
            JsonReport.Number(w, "vmMemMb", peer.VmMemMb);
            // the peer's unbooked load as charged here; null when its published reading is absent or stale
            if (peer.Outside is { } outside) Cost(w, "outside", outside);
            else w.WriteNull("outside");
            // what the peer booked for work that runs on this surface (on=peer), charged here as this surface's own
            if (peer.Here is { } here) Cost(w, "here", here);
            else w.WriteNull("here");
            JsonReport.Time(w, "loadAt", peer.Load?.At);
            // what the peer measured of its host: "fresh" is charged, "stale" and "missing" cap this side at its share
            var now = DateTime.UtcNow;
            w.WriteString("reading", peer.Load is not { } l ? "missing" : (now - l.At).Duration() > HostLoad.Fresh ? "stale" : "fresh");
            if (peer.Load is { } m)
            {
                w.WriteStartObject("measured");
                w.WriteString("os", m.Os);
                w.WriteNumber("hostCores", Math.Round(m.HostCores, 2));
                w.WriteNumber("hostMemMb", m.HostMemMb);
                // its machine-memory switch; null from a tman older than that switch
                JsonReport.String(w, "machineMemory", m.MachineMemory);
                w.WriteNumber("bookedCores", Math.Round(m.BookedCores, 2));
                w.WriteNumber("bookedMemMb", m.BookedMemMb);
                w.WriteNumber("forPeerCores", Math.Round(m.ForPeerCores, 2));
                w.WriteNumber("forPeerMemMb", m.ForPeerMemMb);
                if (m.SeesPeer is { } sees) w.WriteBoolean("seesPeer", sees); else w.WriteNull("seesPeer");
                JsonReport.Time(w, "at", m.At);
                w.WriteNumber("ageSeconds", Math.Round((now - m.At).TotalSeconds));
                w.WriteEndObject();
            }
            else w.WriteNull("measured");
            JsonReport.String(w, "error", peer.Error);
            w.WriteEndObject();
        }
        else w.WriteNull("peer");
        // what this surface measures of its own use now (in WSL: the VM), beside the peer's measured figures
        if (Host.LoadMeasured && Capacity.MeasureSelfAsGuest() is { } self) Cost(w, "measured", Math.Round(self.Cores, 2), self.MemMb);
        else w.WriteNull("measured");
        // what this surface's queues may book between them, before each queue's own declared cap
        Cost(w, "surface", surface.Cores ?? 0, surface.MemMb ?? 0);
        w.WriteEndObject();
    }

    static void Cost(Utf8JsonWriter w, string name, Admission.AdmissionCost c) => Cost(w, name, c.Cores, c.MemMb);

    static void Cost(Utf8JsonWriter w, string name, double cores, long memMb)
    {
        w.WriteStartObject(name);
        w.WriteNumber("cores", cores);
        w.WriteNumber("memMb", memMb);
        w.WriteEndObject();
    }

    /// <summary>A cost with its slots: null in a budget or free figure of a queue that counts none.</summary>
    static void SlotCost(Utf8JsonWriter w, string name, double cores, long memMb, int? slots)
    {
        w.WriteStartObject(name);
        w.WriteNumber("cores", cores);
        w.WriteNumber("memMb", memMb);
        JsonReport.Number(w, "slots", slots);
        w.WriteEndObject();
    }
}
