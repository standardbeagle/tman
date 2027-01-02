namespace Tman;

/// <summary>By which door a waiter enters the queue: none is open, its booking fits, the room really measured fits it, or it starts at fewer cores.</summary>
internal enum Door { None, Bookings, Room, FewerCores }

/// <summary>
/// One machine as the admission decision reads it: its budget, the room it really has, the runs admitted on it and the line. The decision
/// (<see cref="Decide"/>) reads no store and writes none, so <see cref="Arbiter.Pass"/>, `tman queue` and the replays ask the same question.
/// Beside this state it reads the clock, the rule's own settings, and of each waiter whether its tman still lives on THIS host
/// (<see cref="Reaper.RunnerAlive"/>): a caller with records of another machine answers that itself first, as the replays do. What keeps a waiter
/// out before any room is asked for (the gates, a class's ceiling, another queue's slot) and what passes the line (the light lane, start-now) is the pass's own.
/// </summary>
/// <param name="Queue">The budget, cut to what this surface may book now.</param>
/// <param name="Line">The records of the queue as the waiter sees them: those running, and those waiting that it may stand behind.</param>
/// <param name="Admitted">The runs admitted in the queue.</param>
/// <param name="Outside">The load no admitted run accounts for; null where nothing is admitted or it cannot be measured.</param>
internal sealed record LineView(NamedQueue Queue, List<RunRecord> Line, List<RunRecord> Admitted, Admission.AdmissionCost? Outside = null)
{
    /// <summary>The room the machine really has (<see cref="Measured"/>); null where it is not measured.</summary>
    public Measured.Room? Room { get; init; }
    /// <summary>Whether the measured room admits (`measured "on"`), or only says what it would have admitted.</summary>
    public bool RoomAdmits { get; init; }
    /// <summary>When a waiter ahead would fit the measured room, with another run beside it (<see cref="Measured.StartEta"/>).</summary>
    public Func<RunRecord, RunRecord?, DateTime?>? StartInRoom { get; init; }
    /// <summary>Whether memory nobody booked is free on the machine itself, for a run and one more beside it (scheduling.md §7, A10).</summary>
    public Func<Admission.AdmissionCost, Admission.AdmissionCost?, bool> FreeOnTheMachine { get; init; } = (_, _) => true;
    /// <summary>The room another line of this machine keeps for an earlier waiter; null when none is kept.</summary>
    public KeptRoom? Kept { get; init; }

    /// <summary>Room kept for a waiter of another line (<see cref="MachineGate"/>).</summary>
    /// <param name="Beyond">The queue without that room.</param>
    /// <param name="Cores">The cores of it.</param>
    /// <param name="Leaves">Whether a run leaves the kept memory alone.</param>
    /// <param name="Line">The line for the judgement in the FULL queue, without the waiters that only kept room holds: they would hold everyone behind
    /// them, however small. In <paramref name="Beyond"/> they do not fit, and the whole <see cref="LineView.Line"/> is judged.</param>
    internal sealed record KeptRoom(NamedQueue Beyond, double Cores, Func<Admission.AdmissionCost, bool> Leaves, List<RunRecord> Line);

    /// <summary>What was decided for one waiter.</summary>
    /// <param name="Door">How it enters.</param>
    /// <param name="Cost">What it books: fewer cores than it asked for by <see cref="Door.FewerCores"/>.</param>
    /// <param name="Takes">What it is taken to need of the measured room (<see cref="Measured.CandidateCost"/>).</param>
    /// <param name="RoomWould">The bookings keep it waiting and the measured room, which only watches here, would not.</param>
    internal readonly record struct Decision(Door Door, Admission.AdmissionCost Cost, Admission.AdmissionCost Takes, bool RoomWould = false);

    /// <summary>
    /// Whether <paramref name="w"/> starts now at <paramref name="cost"/>, and by which door. Why it passed the waiters before it is left for
    /// <see cref="Admission.PassWhy"/> and <see cref="Admission.TakePassNote"/>, so nothing else is judged between this and reading them.
    /// </summary>
    /// <param name="fewerCores">Whether it may be started at fewer cores than it asked for (<see cref="Admission.CoreCapped(RunRecord, NamedQueue, Admission.AdmissionCost, List{RunRecord}, List{RunRecord}, Admission.AdmissionCost?, Admission.MeasuredRoom?, Func{RunRecord, RunRecord?, DateTime?}?)"/>).</param>
    public Decision Decide(RunRecord w, Admission.AdmissionCost cost, bool fewerCores = false)
    {
        var takes = Measured.CandidateCost(w, cost);
        if (ByBookings(w, cost)) return new(Door.Bookings, cost, takes);
        var room = ByRoom(w, cost);
        if (room && RoomAdmits) return new(Door.Room, cost, takes);
        if (fewerCores && AtFewerCores(w, cost) is { } cap) return new(Door.FewerCores, cap.Cost, Measured.CandidateCost(cap.Candidate, cap.Cost), room);
        return new(Door.None, cost, takes, room);
    }

    /// <summary>Whether its booking fits, with the kept room left alone.</summary>
    public bool ByBookings(RunRecord w, Admission.AdmissionCost cost) =>
        BooksHere(w, cost) && (Kept is not { } k || k.Leaves(cost) && Admission.Admits(w, k.Beyond, cost, w.Exclusive, Line, Admitted, Outside, null, BookedStart));

    /// <summary>Whether the room really measured fits it, with the kept room left alone.</summary>
    public bool ByRoom(RunRecord w, Admission.AdmissionCost cost) =>
        FitsHere(w, cost) && (Kept is not { } k || k.Leaves(cost) && Admission.Admits(w, k.Beyond, cost, w.Exclusive, Line, Admitted, Outside, FitsRoom(w, cost, k.Cores), StartOnTheMachine));

    /// <summary>Whether nothing but room kept for another line holds a waiter that is not admitted.</summary>
    public bool OnlyKeptRoomHolds(RunRecord w, Admission.AdmissionCost cost) => Kept is not null && (BooksHere(w, cost) || RoomAdmits && FitsHere(w, cost));

    bool BooksHere(RunRecord w, Admission.AdmissionCost cost) => Admission.Admits(w, Queue, cost, w.Exclusive, Kept?.Line ?? Line, Admitted, Outside, null, BookedStart);

    bool FitsHere(RunRecord w, Admission.AdmissionCost cost) =>
        Room is not null && Admission.Admits(w, Queue, cost, w.Exclusive, Kept?.Line ?? Line, Admitted, Outside, FitsRoom(w, cost, 0), StartOnTheMachine);

    (RunRecord Candidate, Admission.AdmissionCost Cost)? AtFewerCores(RunRecord w, Admission.AdmissionCost cost)
    {
        var keptCores = Kept?.Cores ?? 0;
        var measured = RoomAdmits && Room?.For(w) is { } room
            ? new Admission.MeasuredRoom(room.Closed is null ? room.LastingCores - keptCores : null,
                (cand, c, past) => Measured.CandidateCost(cand, c) is var asked && room.Fits(asked with { Cores = asked.Cores + keptCores }, past) && FreeOnTheMachine(c, null),
                StartOnTheMachine)
            : (Admission.MeasuredRoom?)null;
        return Admission.CoreCapped(w, Kept?.Beyond ?? Queue, cost, Line, Admitted, Outside, measured, BookedStart) is { } cap && (Kept?.Leaves(cap.Cost) ?? true) ? cap : null;
    }

    // the waiter itself is judged at what it is taken to need, any other run at its booking. Of the kept room only the cores are taken off here:
    // its memory is the machine's, which the queue without it (KeptRoom.Beyond) has reduced
    Func<Admission.AdmissionCost, bool, bool> FitsRoom(RunRecord w, Admission.AdmissionCost cost, double keptCores)
    {
        var takes = Measured.CandidateCost(w, cost);
        var room = Room!.For(w);
        return (c, past) => (c == cost ? takes : c) is var asked && room.Fits(keptCores > 0 ? asked with { Cores = asked.Cores + keptCores } : asked, past) && FreeOnTheMachine(c, null);
    }

    // for a start the bookings allow, a waiter ahead starts by the room only where the room admits
    Func<RunRecord, RunRecord?, DateTime?>? BookedStart => RoomAdmits ? StartInRoom : null;

    // when the machine's own memory comes back nothing says, so a waiter ahead that it does not hold now has no start by the room. Only for a start
    // by the room (A10): a start the bookings allow goes by the projection above
    Func<RunRecord, RunRecord?, DateTime?>? StartOnTheMachine => StartInRoom is not { } start ? null : (head, beside) =>
        FreeOnTheMachine(Admission.CostOf(head), beside is null ? null : Admission.CostOf(beside)) ? start(head, beside) : null;
}
