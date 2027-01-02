using System.Globalization;
using System.Text.Json.Nodes;

namespace Tman;

/// <summary>
/// The room a side really has, measured, beside the room its bookings leave. A booking is what a run MIGHT use, held for its
/// whole life; on build3 (2026-12-19) 25 GB was booked while 9 GB was in use, and ten runs waited on an idle machine. Measured
/// admission (`scheduler { measured "observe" }`) judges a waiter by what the machine has in use now, plus what its admitted work
/// is predicted to add before it ends, plus a margin:
/// <code>
/// free memory = budget − in use − Σ still to come − margin × budget
/// free cores  = budget − busy cores − Σ cores of runs too new to show
/// </code>
/// <para>
/// STILL TO COME is per admitted run: a run younger than <see cref="Warmup"/>, or with no sample, may still take all of its booking;
/// a warm run may grow for a minute at its present rate (<see cref="GrowthMb"/>), and may still reach the rest of its predicted peak — from its history's
/// memory curve (<see cref="History.Prediction.RestPeakMb"/>, the p90 peak of what is left of runs of the same work at the same point)
/// when there is one, else its whole predicted peak until it has run 1.5 × its median duration. A run with no prediction may still
/// take its booking until it has run 5 minutes, then 2.5 times the most it has needed so far, if that is less (<see cref="ShownCharge"/>). A hold of running work is in use already; one older than <see cref="HoldSettle"/> may grow by a quarter of what it
/// booked over what it was measured to use, and one whose memory has been level for <see cref="HoldUsage.LevelAfter"/> by nothing. A CI job's
/// hold is taken at what that job's past holds used (<see cref="History.PredictJob"/>), not at its booking. A run that was asked for
/// its room (<see cref="TakeBack"/>) may still take all it held then, until it holds it again.
/// </para>
/// <para>
/// IT NEVER OUTRANKS TROUBLE. With no fresh judgement of the machine (<see cref="PressureState"/>), while the machine is struggling for
/// memory or CPU, or while the memory floor is not open, it admits nothing a booking would not. Where the host is not measured (macOS,
/// Windows' own surface) it admits nothing either. It changes no booking: a run it admits is booked as any other, so every reader of
/// bookings (`tman queue`, fleet-run, a reservation) sees the same as before.
/// </para>
/// <para>
/// OBSERVE logs, to <c>measured.jsonl</c>, each waiter the bookings kept waiting that it would have started, once, and when each such
/// waiter is admitted, how much sooner that was. <c>on</c> admits them.
/// </para>
/// </summary>
public static class Measured
{
    internal static readonly TimeSpan Warmup = TimeSpan.FromSeconds(60);
    internal static readonly TimeSpan HoldSettle = TimeSpan.FromMinutes(10);
    /// <summary>The share of the budget kept free beyond the prediction, when the machine config does not say (`measured-margin`).</summary>
    public const double DefaultMargin = 0.10;
    public const double MinMargin = 0.02, MaxMargin = 0.5;
    /// <summary>
    /// The least margin beside a shared growth reserve. It was 15% while pauses were to begin at 85% of a machine's memory; the memory floor
    /// holds runs from 95% on. In five hours of one runner of 29 GB (2026-12-30, 1713 looks) 5.3 GB or more was available throughout, while
    /// 15% kept a run of 4.2 GB waiting beside two free cores in 36% of the looks.
    /// </summary>
    public const double SharedGrowthMargin = 0.10;
    /// <summary>
    /// The part of what runs in their first minute may still take that is kept for them together where runs can be held still. Few reach
    /// all of it, and not at once: on one runner (2026-12-29, 321 looks) they added 30% of it (median), 71% at the 95th percentile.
    /// </summary>
    public const double StartingShare = 0.75;
    /// <summary>
    /// A run starts by measure with this share of the cores it needs free. Cores are not memory: a run that lacks a tenth of them ends a little
    /// later, while one that waits for the last 0.02 of 4 cores at the head of the line keeps everybody behind it waiting too (2027-01-02).
    /// </summary>
    internal const double EnoughCores = 0.9;
    /// <summary>
    /// The same for a run that yields: what it lacks slows only it and others like it, and on a small machine the cores that lie idle beside one
    /// of them were mostly just short of the next (2027-01-02: 77 to 89 % of them, on 6 cores).
    /// </summary>
    internal const double EnoughCoresYielding = 0.75;
    internal static double EnoughFor(RunRecord r) => Yielding.Is(r) ? EnoughCoresYielding : EnoughCores;
    /// <param name="free">Null, not known, is not enough.</param>
    internal static bool CoresSuffice(double need, double? free, double enough = EnoughCores) => need * enough <= free + 1e-9;

    /// <summary>A run past this many times its median duration is past its predicted peak: it is charged its growth alone.</summary>
    public const double PastPeakAfter = 1.5;
    public const string LogName = "measured.jsonl";
    public const long LogCapBytes = 1024 * 1024;
    static string LogPath => Path.Combine(Store.Root, LogName);

    /// <summary>From this share of what a run is expected to reach on, its growth is taken as it is: it may be one of those that need more.</summary>
    internal const double NearItsPeak = 0.9;

    /// <summary>
    /// What <paramref name="r"/> adds in <paramref name="ahead"/> (<see cref="Watcher.Ahead"/> when not given) at its present growth, MB: no further than it is expected to reach, the largest of its
    /// booking, its predicted peak and what it has needed already, until it is near that (<see cref="NearItsPeak"/>). Work grows fast for seconds as it starts, and carried on for
    /// the whole minute that shut the memory floor with half the memory free. In a week of one runner (to 2026-12-29) the fastest growth of 762 of 2753
    /// runs led past all they were expected to reach, and 52 needed more than that.
    /// </summary>
    internal static long GrowthMb(RunRecord r, TimeSpan? ahead = null)
    {
        var growth = (long)(Math.Max(0, r.MemGrowthNowMbPerMin ?? 0) * (ahead ?? Watcher.Ahead).TotalMinutes);
        var (need, reach) = (r.MemNeedNowMb ?? r.CurrentMemMb ?? 0, Math.Max(r.MemNeedMb ?? 0, Math.Max(r.AdmittedMemMb ?? 0, r.Prediction?.MemMb ?? 0)));
        return need >= NearItsPeak * reach ? growth : Math.Min(growth, reach - need);
    }

    /// <summary>What memory an admitted run may still add to what the host has in use, MB.</summary>
    internal static long ToComeMb(RunRecord r, DateTime now)
    {
        var booked = r.AdmittedMemMb ?? 0;
        var age = WorkedFor(r, now);
        if (r.Hold)
        {
            // a virtual machine by what it has now, not by its peak: started again, it takes the same memory a second time
            var seen = Admission.VmOf(r) is null ? HoldUsage.Reported(r).PeakMemMb : HoldUsage.VmMemMb(r, now) ?? 0;
            // a hold of work already running is in use already; a new one may not have started its work yet, and takes what its job has taken before
            var claim = r.Prediction is { Source: "job", MemMb: > 0 } job ? Math.Min(booked, job.MemMb) : booked;
            var rest = HoldUsage.Level(r, now) ? 0 : Math.Max(0, claim - seen);
            // what its containers gave back since the peak is not in use: all of it may be taken again
            return Math.Min(claim, (Settled(r, age) ? rest / 4 : rest) + HoldUsage.GoneMb(r));
        }
        var need = r.MemNeedNowMb ?? r.CurrentMemMb;
        if (need is not { } n || age < Warmup) return Math.Max(0, FreshClaim(r) - (need ?? 0));
        var growth = n + GrowthMb(r);
        // never past its booking, as FreshClaim: a booking sized from what the work needs lies below the predicted peak, which counts shared
        // memory once per process. Of 408 such runs on one runner (to 2026-12-25) 11 outgrew the booking, no more often than any other run
        var peak = RestPeak(r, age) is { } ahead ? Math.Min(ahead, booked > 0 ? booked : ahead) : ShownCharge(r, age, n) ?? booked;
        return Math.Max(0, Math.Max(Math.Max(growth, peak), KeptMb(r, now)) - n);
    }

    /// <summary>How long an admitted run has run, without the time it was asked to hold nothing (<see cref="RoomFile"/>): it got no further then.</summary>
    internal static TimeSpan WorkedFor(RunRecord r, DateTime now) =>
        ServiceKeeper.AtWorkSince(r) is { } at ? now - at - TimeSpan.FromSeconds(r.RoomWaitedSeconds ?? 0) : TimeSpan.Zero;

    /// <summary>What is kept for a run that was asked for its room, MB: all it held then, until it holds that again or <see cref="RoomFile.Rest"/> is over.</summary>
    static long KeptMb(RunRecord r, DateTime now) =>
        r.RoomHeldMb is { } held && !(now - r.RoomBackUtc >= RoomFile.Rest) ? held : 0;

    /// <summary>
    /// What a run nothing predicts may still reach, once it has run <see cref="YoungChargeSettings.After"/> (scheduling.md §13 E5a):
    /// <see cref="YoungChargeSettings.K"/> times the most it has needed so far, never more than its booking. Null before then, when
    /// the switch is off, or with nothing measured: it is charged its booking. Two runs on build3 (2026-12-21) booked 3 GB each, used
    /// 200 MB and held 5 GB of the queue's room for their whole lives. N and k are fitted from recorded need curves: of the runs still
    /// going at 5 minutes, 0.9% (build3) and 0% (beagle-ab) outgrew 2.5 times what they had needed by then.
    /// </summary>
    internal static long? ShownCharge(RunRecord r, TimeSpan age, long needNow)
    {
        var yc = YoungCharge();
        // a nested run is its parent's work, as the floor reads it (Watcher); and with no sampler (samples "off") there is no "most it
        // has needed so far", only its use now, which a run between two phases can have dropped far below its peak: both keep the booking
        if (yc.Mode != Config.Switch.On || age < yc.After || r.ParentId is not null || r.MemNeedMb is not { } shown) return null;
        var seen = Math.Max(shown, needNow);
        return seen > 0 ? Math.Min(r.AdmittedMemMb ?? 0, Charged(seen, yc.K)) : null;
    }

    static long Charged(long seen, double k) => (long)Math.Ceiling(k * seen);

    /// <summary>`young-charge "off"`, `young-charge-after 5m`, `young-charge-k 2.5` (scheduling.md §13 E5a).</summary>
    /// <param name="Mode">On charges it; observe only logs (<see cref="LogYoungCharge"/>) what it would have charged.</param>
    internal readonly record struct YoungChargeSettings(Config.Switch Mode, TimeSpan After, double K);

    public static readonly TimeSpan DefaultYoungChargeAfter = TimeSpan.FromMinutes(5);
    public const double DefaultYoungChargeK = 2.5, MinYoungChargeK = 1.0, MaxYoungChargeK = 10.0;

    internal static YoungChargeSettings YoungCharge()
    {
        try
        {
            var s = Config.MachineSwitches();
            return new(s.YoungCharge, s.YoungChargeAfter ?? DefaultYoungChargeAfter, s.YoungChargeK ?? DefaultYoungChargeK);
        }
        catch (Exception e) when (e is FormatException or IOException or UnauthorizedAccessException)
        {
            return new(Config.Switch.On, DefaultYoungChargeAfter, DefaultYoungChargeK);
        }
    }

    /// <summary>
    /// At a run's end, one <c>young-charge</c> line in <c>measured.jsonl</c> for each run E5a charged: what it had needed at
    /// <see cref="YoungChargeSettings.After"/>, k times that (what it was charged then), its final need, and whether it outgrew it. The
    /// fit said 0.9%; these lines are how often it really happens, for the weekly review beside shedding's record mode.
    /// </summary>
    internal static void LogYoungCharge(RunRecord r, DateTime now)
    {
        if (r.Hold || r.ParentId is not null || r.MemNeedAtChargeMb is not { } atN || atN <= 0 || RestPeak(r, TimeSpan.Zero) is not null) return;
        var yc = YoungCharge();
        // with measured admission off nothing was charged by what the run had shown: a line would read as a charge that never was
        if (yc.Mode == Config.Switch.Off || Settings().Mode == Config.Switch.Off) return;
        var charged = Charged(atN, yc.K);
        var booked = r.AdmittedMemMb ?? 0;
        if (booked <= 0 || charged >= booked) return;   // its booking was the smaller figure: E5a never charged it
        var final = r.MemNeedMb ?? atN;
        Log("young-charge", r, yc.Mode, null, now, line =>
        {
            line["needAtChargeMb"] = atN;
            line["k"] = yc.K;
            line["chargedMb"] = charged;
            line["finalNeedMb"] = final;
            line["outgrown"] = final > charged;
        });
    }

    /// <summary>
    /// True when a hold's booking is no longer work about to start. A container's never was: container-holds books it from what that container
    /// has used for days, and books it anew whenever it restarts or its size moves, so each new hold read as 10 minutes of growth to come.
    /// On build3 (2026-12-20) containers that used 1.6 GB kept up to 5 GB of it from fourteen minutes of waiting runs.
    /// </summary>
    static bool Settled(RunRecord r, TimeSpan age) =>
        r.HeldRunning && (age >= HoldSettle || Admission.IsContainer(r));

    /// <summary>
    /// What a run too new to have shown its use may still take: its booking, cut to its history's predicted peak where it has one. A
    /// fleet-run floor booked over the prediction is a claim, not a need: on build3 (2026-12-19) three runs admitted in one minute
    /// booked 15 GB and used 4.5, and the memory floor read the machine as full for that minute.
    /// </summary>
    internal static long FreshClaim(RunRecord r) =>
        r.Prediction is { MemMb: > 0 } p ? Math.Min(r.AdmittedMemMb ?? 0, p.MemMb) : r.AdmittedMemMb ?? 0;

    /// <summary>The most the run is predicted to hold from <paramref name="age"/> on; null when nothing predicts it.</summary>
    internal static long? RestPeak(RunRecord r, TimeSpan age)
    {
        if (r.Prediction is not { } p) return null;
        // a run held to fewer cores than predicted goes through its curve that much slower (Admission.Stretch)
        var median = (p.MedianWallSeconds > 0 ? p.MedianWallSeconds : p.WallSeconds) * Admission.Stretch(r);
        if (median > 0 && age.TotalSeconds >= PastPeakAfter * median) return 0;
        if (p.RestPeakMb is { Length: > 0 } curve && median > 0)
        {
            var d = Math.Clamp((int)(age.TotalSeconds / median * curve.Length), 0, curve.Length - 1);
            return curve[d];
        }
        return p.MemMb > 0 ? p.MemMb : null;
    }

    /// <summary>
    /// Cores an admitted run may still add. A run in its first minute: half its booking, less what it is seen to use, for the host's busy cores hold
    /// that already (a runner, 2026-12-25: a 6-core build using 5 read as 11 of 6 cores taken for its first minute). A hold, which is never sampled for its current
    /// cores: half of what it booked over the most it was seen to use, in its first minute too. Then none: the host's busy cores show what it takes, also of a
    /// job in a container that is never seen in its hold (build3, 2026-12-31: a quarter kept from then on held 7 of 32 cores while 11 were idle and runs
    /// waited 12 minutes). Half and none: in 88 moments of that day the use of the next 3 minutes never averaged 4 cores over it, and on three
    /// smaller runners in at most 1.5% of them. Work that begins later in a hold (beagle-ab, 2026-12-20: five holds counted none, and a load of
    /// 32 on 12 cores) is met by the pressure gate and by the cores that last (<see cref="Room.LastingCores"/>). Cores can be
    /// shared for a moment, memory cannot: that stays kept in full until <see cref="HoldSettle"/>.
    /// </summary>
    internal static double ToComeCores(RunRecord r, DateTime now)
    {
        var booked = r.AdmittedCores ?? 0;
        var age = WorkedFor(r, now);
        if (r.Hold)
        {
            var rest = Math.Max(0, booked - HoldUsage.Reported(r).PeakCores);
            return HoldUsage.IdleSince(r, now) is not null || age >= Warmup || Settled(r, age) ? 0 : rest / 2;
        }
        // one that was asked for its room comes back to its cores too
        if (KeptMb(r, now) > 0) return Math.Max(0, booked - (r.CurrentCores ?? 0));
        return Starting(r, now) ? Math.Max(0, booked / 2 - CountedCores(r, now)) : 0;
    }

    /// <summary>True while a run, or a service since it was last started again, is too new, or not yet sampled, for the host's busy cores to show what it takes.</summary>
    static bool Starting(RunRecord r, DateTime now) =>
        !r.Hold && (r.CurrentCores is null || WorkedFor(r, now) < Warmup);

    /// <summary>The part of a starting run's booking its own samples already show in use.</summary>
    static double CountedCores(RunRecord r, DateTime now) =>
        Starting(r, now) ? Math.Clamp(r.CurrentCores ?? 0, 0, r.AdmittedCores ?? 0) : 0;

    /// <summary>
    /// What a waiter is judged at: its booking, cut to its history's prediction where it has one — a flag or floor booked over
    /// what the work has needed is a claim, not a need. Slots are counted by the bookings alone.
    /// </summary>
    internal static Admission.AdmissionCost CandidateCost(RunRecord w, Admission.AdmissionCost booked) =>
        w.Prediction is { MemMb: > 0 } p && (!w.Hold || p.Source == "job")
            ? booked with { MemMb = Math.Min(booked.MemMb, p.MemMb), Cores = p.Cores > 0 ? Math.Min(booked.Cores, p.Cores) : booked.Cores }
            : booked;

    /// <summary>
    /// Whether runs like <paramref name="w"/> have shown that it needs no more memory than the <paramref name="judged"/> cost it starts at. The
    /// margin is for what nobody foresaw, and only such a run may take of it: what one without a history needs is itself not foreseen (a
    /// runner, 2026-12-29: one that booked 6 GB unproven started on the margin, used 8.3 GB and left the machine 2.2 GB).
    /// </summary>
    internal static bool NeedIsKnown(RunRecord w, Admission.AdmissionCost judged) =>
        w.Prediction is { MemMb: > 0, Source: not "few" } p && p.MemMb <= judged.MemMb;

    /// <summary>The room a pass judges by. Never null: a room that is closed says why.</summary>
    /// <param name="reserve">The host load the user's reserve covers (<see cref="Admission.ReserveLoad(List{RunRecord}, Capacity.Surface, Host.Usage?)"/>):
    /// the budget already leaves the reserve out, so this load is not the queue's. Charged as in use, it counted the user's own work twice: on the
    /// hub (2026-12-21), whose default queue is 2 of 8 cores once the user's 6 are reserved, the agents' 2.9 busy cores made the room
    /// -1.5 cores free while the queue's own runs used 0.6.</param>
    internal static Room RoomOf(NamedQueue budget, IEnumerable<RunRecord> admitted, PressureState? pressure, Host.Usage? host, double margin, DateTime now,
        Admission.AdmissionCost? reserve = null)
    {
        var room = new Room { BudgetCores = budget.Cores, BudgetMemMb = budget.MemMb };
        // a queue may be told to book more than the machine has, which the whole growth kept for every run made up for; one reserve does not
        if (pressure is { GrowthReserve: not null, LimitMb: { } most } && most < room.BudgetMemMb) room.BudgetMemMb = most;
        // work booked here that runs on the peer surface (Capacity.RunsOnPeer: a WSL hold for a Windows CI job or E2E run) is in neither this
        // host's use nor, by design, the peer's outside load: it is charged at its whole booking, never measured as nothing
        var mine = admitted.Where(r => !Capacity.RunsOnPeer(r)).ToList();
        var peers = admitted.Where(Capacity.RunsOnPeer).ToList();
        // with a machine account (MachineMemory) its memory is judged there, in the machine it lives in, and takes nothing of this kernel's
        room.PeerMemApart = budget.Machine is not null;
        var ofPeers = room.PeerMemApart ? 0 : peers.Sum(r => r.AdmittedMemMb ?? 0);
        room.ToComeMb = mine.Sum(r => ToComeMb(r, now)) + ofPeers;
        room.ToComeCores = Math.Round(mine.Sum(r => ToComeCores(r, now)) + peers.Sum(r => r.AdmittedCores ?? 0), 2);
        room.StartingCores = Math.Round(mine.Where(r => Starting(r, now)).Sum(r => ToComeCores(r, now)), 2);
        (room.Margin, room.MarginMb) = (margin, (long)(margin * room.BudgetMemMb));
        room.InUseIsKnown = host is not null;
        if (host is { } h)
        {
            (room.ReserveMb, room.ReserveCores) = (reserve?.MemMb ?? 0, Math.Round(reserve?.Cores ?? 0, 2));
            (room.InUseMb, room.BusyCores) = (Math.Max(0, h.MemMb - room.ReserveMb), Math.Round(Math.Max(0, h.Cores - room.ReserveCores), 2));
            // the host's sample may be older than the runs' own: what starting runs use and it does not show yet is still to come, not free. All
            // our runs' use is held against it, what a run takes over its booking too, or that hides another's; load that is not ours still can
            static double Unseen(List<RunRecord> of, double busy, DateTime now) =>
                Math.Round(Math.Clamp(of.Where(r => !r.Hold).Sum(r => r.CurrentCores ?? 0) - busy, 0, of.Sum(r => CountedCores(r, now))), 2);
            var (shown, unseen) = (room.ToComeCores, Unseen(mine, room.BusyCores, now));
            (room.ToComeCores, room.StartingCores) = (Math.Round(room.ToComeCores + unseen, 2), Math.Round(room.StartingCores + unseen, 2));
            room.FreeMemMb = room.BudgetMemMb - room.InUseMb - room.ToComeMb - room.MarginMb;
            room.SharesGrowth = pressure?.GrowthReserve is not null;
            if (pressure?.GrowthReserve is { } share) room.ShareGrowth(SharedGrowthMb(mine, (long)(share * room.BudgetMemMb), now) + ofPeers, Math.Max(margin, SharedGrowthMargin));
            var beyond = pressure?.CoreTarget is { } target ? target.Cores - Host.MachineCpus : 0;
            double? lately = null;
            if (pressure is null) room.NotLasting = "nobody watches this machine";
            else if (pressure.Slowed) (room.Slowed, room.NotLasting) = (true, "the pressure gate calls this machine slowed");
            else if ((lately = pressure.BusyLately(now, budget)) is null) room.NotLasting = $"not watched for {PressureState.Recent.TotalSeconds:0} seconds yet";
            if (lately is { } past) room.BusyLatelyCores = Lately(past, h.Cores);
            double Lately(double mean, double busy) => Math.Round(Math.Max(0, Math.Max(busy, mean) - room.ReserveCores), 2);
            // one that hardly runs counts as it would run
            var starved = Math.Round(mine.Where(r => r.Starved).Sum(r => Math.Max(0, CoreTarget.Of(r) - (r.CurrentCores ?? 0) - ToComeCores(r, now))), 2);
            // the cores free beside some of the runs here, by what the host uses now and by what it used lately
            CoresFree Beside(List<RunRecord> of, double toCome, double busy, double? busyLately)
            {
                var expected = CoreTarget.Expected(of, busy) + peers.Sum(r => r.AdmittedCores ?? 0);
                double Free(double byUse) => Math.Round(pressure?.CoreTarget is null ? byUse : CoreTarget.Free(byUse, beyond, budget.Cores, expected), 2);
                double Added(double byUse) => beyond > 0 ? Math.Round(Free(byUse) - byUse, 2) : 0;
                double ByUse(double used) => budget.Cores - used - toCome - Unseen(of, used, now) - starved;
                return busyLately is { } last ? new(Free(ByUse(busy)), Added(ByUse(busy)), Free(ByUse(last)), Added(ByUse(last)))
                    : new(Free(ByUse(busy)), Added(ByUse(busy)), null, 0);
            }
            (room.FreeCores, room.AddedCores, room.LastingCores, room.AddedLastingCores) = Beside(mine, shown, room.BusyCores, room.BusyLatelyCores);
            room.YieldingMayTake = Yielding.Left(mine);
            // what yields is not in use for a run that does not: for those the same without it
            var yielding = mine.Where(r => r.Yields == true && !r.Starved).ToList();
            if (yielding.Count > 0)
            {
                var use = yielding.Sum(r => r.CurrentCores ?? 0);
                room.YieldingCores = Math.Round(Math.Min(use, room.BusyCores), 2);
                room.BesideYielding = Beside([.. mine.Except(yielding)], Math.Round(shown - yielding.Sum(r => ToComeCores(r, now)), 2), Math.Round(room.BusyCores - room.YieldingCores, 2),
                    lately is null ? null : Lately(pressure!.BusyLately(now, budget, yielding: false)!.Value, h.Cores - Math.Min(use, h.Cores)));
            }
        }
        room.Closed = host is null ? "this host's use is not measured here"
            : pressure is null ? "no fresh judgement of this machine's pressure (no watcher, or pressure and floor are off)"
            : pressure.Memory ? "jobs here are waiting on memory"
            : pressure.Cpu ? "this machine is switching between threads more than it works"
            : pressure.KeepsOut is null ? ShortOfMemory(pressure, pressure.Floor.State != Gate.Phase.Open)
            : null;
        // a reopening gate lets them in a few at a time, each into memory that is there
        room.ClosedToGiving = pressure is { KeepsOut: not null } ? ShortOfMemory(pressure, pressure.Floor.State == Gate.Phase.Closed) : null;
        return room;

        static string? ShortOfMemory(PressureState s, bool floorShut) =>
            floorShut ? "the memory floor is not open"
            : s.Paused.Count > 0 ? "a run stands still here until there is memory for it"
            : null;
    }

    /// <summary>
    /// What is kept for the growth of all running work where the watcher holds a run still when memory gets short: that ends a growth at its next
    /// look, so what all of them grow until then is enough. Runs that have just started count at <see cref="StartingShare"/> of what they may
    /// still take, and never less than the largest of them alone, holds whole, or a line of them would start into the same room; one that gave its room
    /// back for a while has that kept (scheduling.md §23.1, rule 1).
    /// </summary>
    static long SharedGrowthMb(List<RunRecord> mine, long reserveMb, DateTime now)
    {
        var starting = mine.Where(r => WorkedFor(r, now) < Warmup).ToList();
        var kept = mine.Except(starting).Sum(r => Math.Max(0, KeptMb(r, now) - (r.MemNeedNowMb ?? r.CurrentMemMb ?? 0)));
        // a hold cannot be held still, and a run that gave its room back was promised all of it
        var inPart = starting.Where(r => !r.Hold && KeptMb(r, now) == 0).ToList();
        var claims = inPart.Select(r => ToComeMb(r, now)).ToList();
        var whole = starting.Except(inPart).Sum(r => ToComeMb(r, now));
        return kept + Math.Max(whole + Math.Max((long)(StartingShare * claims.Sum()), claims.DefaultIfEmpty().Max()), reserveMb);
    }

    /// <summary>
    /// When <paramref name="head"/> would fit the room the machine really has, with <paramref name="beside"/> admitted and never ending: the
    /// admitted finite runs end in predicted order and give back what they use and may still take. Null when the room is closed, or a run it
    /// must wait for has no predicted end, or only idle runs are left that the starvation rule starts it beside (<see cref="Admission.StartsBesideIdle"/>):
    /// their end, days away, is not when it starts. As <see cref="Admission.StartEta"/> by the bookings. While it would take the booked cores
    /// past the limit it is judged by the cores that last (<see cref="Room.LastingCores"/>), as the start itself is, but only for as long as a
    /// peak is remembered (<see cref="PressureState.Recent"/>): carried further, a minute's peak would put the head behind the longest run, and
    /// a later one let past on that would delay it once the peak is forgotten (INV-S2).
    /// </summary>
    internal static DateTime? StartEta(Room room, RunRecord head, RunRecord? beside, IEnumerable<RunRecord> admitted, NamedQueue queue, DateTime now)
    {
        if (room.Closed is not null) return null;
        room = room.For(head);
        var need = CandidateCost(head, Admission.CostOf(head));
        var (cores, lasting, mem) = (room.FreeCores, room.LastingCores, room.LaterMemMb);
        if (beside is not null)
        {
            var b = CandidateCost(beside, Admission.CostOf(beside));
            var takes = Yielding.To(head, beside) ? 0 : b.Cores;
            (cores, lasting, mem) = (cores - takes, lasting - takes, mem - room.MemOf(b));
        }
        var at = now;
        var remaining = admitted.ToList();
        var finite = remaining.Where(r => Admission.EndsFor(head, r, now) && !Admission.PassedIt(r, head, queue, now))
            .Select(r => (Run: r, End: Admission.PredictedEnd(r, now), Idle: Admission.IdleRun(r, now)))
            .OrderBy(e => e.Idle).ThenBy(e => e.End ?? DateTime.MaxValue).ToList();
        if (beside is not null) remaining.Add(beside);
        // the machine both surfaces share must hold it too, by the bookings: the room says nothing of memory outside this kernel
        bool Fits() => room.MemOf(need) <= mem && CoresSuffice(need.Cores, cores, room.Enough)
                       && Admission.MachineMemFits(need, Admission.Booked.Of(remaining.Select(Admission.ChargeOf)), queue);
        bool Lasts() => !PastTheCores(head, remaining, queue) || CoresSuffice(need.Cores, lasting, room.Enough);
        var forgotten = now + PressureState.Recent;
        DateTime? once = null; // when it starts at the latest, once it fits all but the peak
        foreach (var (run, end, idle) in finite)
        {
            if (once <= at) return once;
            if (Fits() && Lasts()) return at;
            if (Fits()) once ??= at > forgotten ? at : forgotten;
            if (once <= at) return once;
            if (idle && Admission.StartsBesideIdle(head, remaining, queue)) return once;
            if (end is not { } e) return once;
            mem += room.GivesBackMb(run, now);
            var back = GivesBackCores(head, run, now);
            (cores, lasting) = (cores + back, lasting + back);
            remaining.Remove(run);
            if (e > at) at = e;
        }
        if (once <= at) return once;
        return !Fits() ? once : Lasts() || at > forgotten ? at : forgotten;
    }

    /// <summary>The cores that come free for <paramref name="waiter"/> when <paramref name="r"/> ends: what the room holds taken for it.</summary>
    static double GivesBackCores(RunRecord waiter, RunRecord r, DateTime now) =>
        Yielding.To(waiter, r) ? 0 : (r.CurrentCores ?? 0) + ToComeCores(r, now) is var takes && r.Starved ? Math.Max(takes, CoreTarget.Of(r)) : takes;

    /// <summary>Whether <paramref name="run"/> takes the booked cores past the limit beside <paramref name="standing"/>, outside load aside (A9).</summary>
    internal static bool PastTheCores(RunRecord run, IEnumerable<RunRecord> standing, NamedQueue queue) =>
        !Admission.CoresFit(Admission.CostOf(run), Admission.Booked.Of(standing.Select(r => Admission.ChargeFor(run, r))), queue);

    /// <summary>
    /// When <paramref name="run"/> is expected to start here: the first moment it fits beside what is predicted to stand then, each admitted run
    /// until its p90 (stretched when it is capped) and each waiter of <paramref name="ahead"/>, those before it in the line, from its turn on: the moment
    /// it fits, and not before the one ahead of it. Counted as all started now, 46 waiters were over in the time of one, and the last was told the
    /// same start as the first (2 January 2027): runs went on joining that line.
    /// Waiters behind it are left out: they start after it, or pass it only where that does not delay it. What a scheduler over several machines
    /// compares, an estimate and never a promise: the line's own rules decide who starts. An admitted run past its p90, or with no history, is expected
    /// to take its age again, a waiter with no history <see cref="UnknownWaiterTakes"/>. Null when the room is closed or a hold, a service or an idle run
    /// the starvation rule starts it beside stands in its way for good; a CI job's hold ends as its job has (<see cref="Admission.Projected"/>).
    /// A start past the bookings also has to fit the memory the machine itself has free (A10), and nothing says when more of that comes back:
    /// a run it does not hold is expected only once the bookings let it in.
    /// </summary>
    /// <param name="onTheMachine">Whether the machine's own free memory holds the run beside those ahead; null where the machine keeps no account.</param>
    internal static DateTime? ExpectedStart(Room room, RunRecord run, IEnumerable<RunRecord> ahead, IEnumerable<RunRecord> admitted, NamedQueue queue, DateTime now,
        Func<Admission.AdmissionCost, long, bool>? onTheMachine = null) =>
        ExpectedStart(room, run, ahead, admitted, queue, now, out _, onTheMachine);

    /// <summary>The same, and why there is no time when there is none (<paramref name="unknown"/>, null beside a time): what stands in its way for good.</summary>
    internal static DateTime? ExpectedStart(Room room, RunRecord run, IEnumerable<RunRecord> ahead, IEnumerable<RunRecord> admitted, NamedQueue queue, DateTime now,
        out string? unknown, Func<Admission.AdmissionCost, long, bool>? onTheMachine = null)
    {
        unknown = room.Closed is { } closed ? $"nothing starts here now: {closed}" : null;
        if (unknown is not null) return null;
        room = room.For(run);
        var need = CandidateCost(run, Admission.CostOf(run));
        var (cores, lasting, mem) = (room.FreeCores, room.LastingCores, room.LaterMemMb);
        var ends = new List<(DateTime At, double Cores, long MemMb, RunRecord Run)>();
        var here = admitted.ToList();
        var standing = here.ToList();
        var aheadMb = 0L;
        var pastIdle = Admission.StartsBesideIdle(run, here.Where(r => Admission.IdleRun(r, now) || !Admission.EndsFor(run, r, now)), queue);
        foreach (var r in here.Where(r => Admission.EndsFor(run, r, now) && !(pastIdle && Admission.IdleRun(r, now))))
            ends.Add((EndOf(r, now), GivesBackCores(run, r, now), room.GivesBackMb(r, now), r));
        ends.Sort((x, y) => x.At.CompareTo(y.At));
        var clock = now;
        foreach (var w in ahead)
        {
            var c = Takes(w);
            var starts = InItsTurn(w, c);
            (cores, lasting, mem) = (cores - c.Cores, lasting - c.Cores, mem - room.MemOf(c));
            standing.Add(w);
            aheadMb += Admission.CostOf(w).MemMb;
            if (!Admission.Projected(w)) continue;
            var takes = w.Prediction is { WallSeconds: > 0 } p ? TimeSpan.FromSeconds(p.WallSeconds * Admission.Stretch(w)) : UnknownWaiterTakes;
            var end = starts + takes;
            var i = ends.FindIndex(e => e.At > end);
            ends.Insert(i < 0 ? ends.Count : i, (end, c.Cores, room.MemOf(c), w));
        }
        // a peak counts for as long as it is remembered, as in StartEta; nobody knows how long a machine stays slowed, so there a start past
        // the bookings has no time to give, or a scheduler would prefer this machine to one that is free in three minutes
        var forgotten = room.Slowed ? DateTime.MaxValue : now + PressureState.Recent;
        DateTime? once = null;
        Admission.AdmissionCost Takes(RunRecord w) => CandidateCost(w, Admission.CostOf(w)) is var c && Yielding.To(run, w) ? c with { Cores = 0 } : c;
        var held = onTheMachine?.Invoke(Admission.CostOf(run), aheadMb) != false;
        bool Fits() => room.MemOf(need) <= mem && CoresSuffice(need.Cores, cores, room.Enough) && (held || ByBookings());
        bool ByBookings() => Admission.Fits(Admission.CostOf(run), standing.Select(r => Admission.ChargeFor(run, r)), queue);
        bool Lasts() => !PastTheCores(run, standing, queue) || CoresSuffice(need.Cores, lasting, room.Enough);
        var onlyNow = clock == now ? room.OnlyNowMb : 0;
        mem += onlyNow;
        if (Fits() && (Lasts() || clock >= forgotten)) return clock;
        mem -= onlyNow;
        if (Fits() && !room.Slowed) once = forgotten;
        while (ends.Count > 0)
        {
            var at = NextEnds();
            if (once <= at) return once;
            if (Fits() && (Lasts() || at >= forgotten)) return at;
            if (Fits() && !room.Slowed) once ??= forgotten;
        }
        if (once is null) unknown = Unknown();
        return once;

        // the next end: what it held is free again
        DateTime NextEnds()
        {
            var (at, c, m, ended) = ends[0];
            ends.RemoveAt(0);
            (cores, lasting, mem) = (cores + c, lasting + c, mem + m);
            standing.Remove(ended);
            if (!here.Contains(ended)) aheadMb -= Admission.CostOf(ended).MemMb;
            return at;
        }

        // when a waiter before it starts: no sooner than the one before that, and once it fits. One that nothing here makes room for holds its
        // share from the start, so that no run behind it is told a time that is only free of it
        DateTime InItsTurn(RunRecord w, Admission.AdmissionCost c)
        {
            var before = (cores, lasting, mem, aheadMb, clock, standing.ToList(), ends.ToList());
            while (!(room.MemOf(c) <= mem && CoresSuffice(c.Cores, cores, EnoughFor(w)) && (!room.Slowed || !PastTheCores(w, standing, queue))
                && (onTheMachine?.Invoke(Admission.CostOf(w), aheadMb) != false || Admission.Fits(Admission.CostOf(w), standing.Select(r => Admission.ChargeFor(w, r)), queue))))
            {
                if (ends.Count == 0)
                {
                    (cores, lasting, mem, aheadMb, clock, standing, ends) = before;
                    return now;
                }
                clock = NextEnds();
            }
            return clock;
        }

        // asked once everything with an end has ended: standing holds what stays
        string Unknown()
        {
            if (Fits()) return "the machine is slowed, and nobody knows for how long";
            if (!held) return "this machine's memory does not hold it now, and nothing says when more comes free";
            foreach (var r in standing)
            {
                var waits = !here.Contains(r);
                var c = waits ? Takes(r) : default;
                (cores, mem) = (cores + (waits ? c.Cores : GivesBackCores(run, r, now)), mem + (waits ? room.MemOf(c) : room.GivesBackMb(r, now)));
            }
            if (standing.Count == 0 || !Fits()) return "it does not fit beside the load that is no run of tman's";
            var named = standing.Take(3).Select(r => $"{(here.Contains(r) ? "" : "waiting ")}{(r.Service ? "service" : r.Hold ? "hold" : "idle run")} {r.Id}");
            return $"no known end: {string.Join(", ", named)}{(standing.Count > 3 ? $" and {standing.Count - 3} more" : "")}";
        }
    }

    /// <summary>
    /// How long a waiter with no history is taken to run by <see cref="ExpectedStart"/>. Counted as never ending, one such waiter left every run
    /// behind it without a time. 2 and 5 minutes did equally well against 2,401 recorded waits' looks (2026-12-26); the longer one errs late.
    /// </summary>
    internal static readonly TimeSpan UnknownWaiterTakes = TimeSpan.FromMinutes(5);

    internal static DateTime EndOf(RunRecord r, DateTime now)
    {
        var age = WorkedFor(r, now);
        // a capped run is slowed by its cap: its p90 stretches as every other projected end does (Admission.Stretch)
        if (r.Prediction is { WallSeconds: > 0 } p && (now - age).AddSeconds(p.WallSeconds * Admission.Stretch(r)) is var end && end > now) return end;
        return now + TimeSpan.FromMinutes(Math.Max(2, age.TotalMinutes));
    }

    /// <summary>Cores free by what is in use now and by what was lately (<see cref="Room.LastingCores"/>), each with what of it only a <see cref="CoreTarget"/> adds.</summary>
    internal readonly record struct CoresFree(double Free, double Added, double? Lasting, double AddedLasting);

    /// <summary>The room measured admission judges by in one pass, taken from as the pass admits.</summary>
    public sealed class Room
    {
        public double BudgetCores { get; set; }
        public long BudgetMemMb { get; set; }
        /// <summary>What the host uses and how busy it is, less what the user's reserve covers.</summary>
        public long InUseMb { get; set; }
        public double BusyCores { get; set; }
        /// <summary>The host load the user's reserve covers, left out of <see cref="InUseMb"/> and <see cref="BusyCores"/>.</summary>
        public long ReserveMb { get; set; }
        public double ReserveCores { get; set; }
        public long ToComeMb { get; set; }
        public double ToComeCores { get; set; }
        /// <summary>The part of <see cref="ToComeCores"/> kept for runs in their first minute, whose use the host does not show yet.</summary>
        public double StartingCores { get; set; }
        public long MarginMb { get; set; }
        public double Margin { get; set; }
        public long FreeMemMb { get; set; }
        public double FreeCores { get; set; }
        /// <summary>The cores that were busy on average lately (<see cref="PressureState.Recent"/>), or are now if those are more, less the reserve's; null when not known.</summary>
        public double? BusyLatelyCores { get; set; }
        /// <summary>
        /// The cores free judged by <see cref="BusyLatelyCores"/>: what a start that takes the booked cores past the limit has to fit, for a
        /// quiet moment is not free room (A9). Null when there are none to give: see <see cref="NotLasting"/>.
        /// </summary>
        public double? LastingCores { get; set; }
        /// <summary>The pressure gate calls this machine slowed, enforced or not (<see cref="PressureState.Slowed"/>).</summary>
        public bool Slowed { get; set; }
        /// <summary>Why nothing starts past the booked cores now; null when <see cref="LastingCores"/> says how much may.</summary>
        public string? NotLasting { get; set; }
        /// <summary>Why it admits nothing now; null when it is open.</summary>
        public string? Closed { get; set; }

        /// <summary>Whether work on the other surface is judged for memory by the machine's account, so it is in none of these figures.</summary>
        public bool PeerMemApart { get; set; }

        /// <summary>What <paramref name="c"/> takes of this kernel's memory.</summary>
        internal long MemOf(Admission.AdmissionCost c) => PeerMemApart && c.OnPeer ? 0 : c.MemMb;

        /// <summary>
        /// The part of <see cref="FreeMemMb"/> that is there for a start now and for no forecast: the growth of running work it is taken from
        /// comes, only not before a run can be held for it. 0 where the whole growth is kept.
        /// </summary>
        public long OnlyNowMb { get; private set; }
        /// <summary>What is free with the whole growth of all running work kept: what a start to come is reckoned from (INV-S2).</summary>
        internal long LaterMemMb => FreeMemMb - OnlyNowMb;
        /// <summary>Whether <see cref="ToComeMb"/> is one reserve for the growth of all, not the sum of what each may still take.</summary>
        public bool GrowthIsShared => OnlyNowMb > 0;

        /// <summary>Judges starts by one reserve for the growth of all, where that leaves more room than the whole growth does.</summary>
        internal void ShareGrowth(long toComeMb, double margin)
        {
            var marginMb = (long)(margin * BudgetMemMb);
            var more = ToComeMb + MarginMb - toComeMb - marginMb;
            if (more <= 0) return;
            (FreeMemMb, OnlyNowMb, ToComeMb, Margin, MarginMb) = (FreeMemMb + more, more, toComeMb, margin, marginMb);
        }

        /// <summary>
        /// The part of the margin the run being judged may take: half of it at most, and only the longest waiter there is no memory for
        /// (Arbiter.Pass). A machine that holds a job still when memory gets short has the margin for what nobody foresaw; kept whole against the
        /// head of the line, it left that one waiting beside free memory (2026-12-29, build3: 18 minutes of an hour, at 15.5 GB in use of 30).
        /// </summary>
        public long LentMb { get; private set; }

        /// <summary>Lends <paramref name="c"/> half the margin when it lacks memory without it and does not with it.</summary>
        internal bool Lend(Admission.AdmissionCost c)
        {
            if (!MayLend || HasMemoryFor(c) || MemOf(c) > FreeMemMb + LendableMb) return false;
            LentMb = LendableMb;
            return true;
        }

        internal void EndLoan() => LentMb = 0;

        internal bool MayLend => SharesGrowth && InUseIsKnown && Closed is null && ClosedToGiving is null;

        internal long LendableMb => MarginMb / 2;

        /// <summary>Whether this machine keeps one reserve for the growth of all (`growth-reserve`): it can hold a run whose start was too much.</summary>
        internal bool SharesGrowth { get; set; }

        /// <summary>What <paramref name="r"/> gives back of this kernel's memory when it ends.</summary>
        internal long GivesBackMb(RunRecord r, DateTime now) =>
            PeerMemApart && Capacity.RunsOnPeer(r) ? 0 : (r.MemNeedNowMb ?? r.CurrentMemMb ?? 0) + Measured.ToComeMb(r, now);

        public bool Fits(Admission.AdmissionCost c) => Fits(c, past: false);

        /// <summary>Why the room is shut to the runs that give way for memory, and to them only (<see cref="PressureState.KeepsOut"/>); null when it is not.</summary>
        public string? ClosedToGiving { get; set; }

        /// <summary>
        /// Whether a run that gives way for memory may start by the bookings as well: only into memory that is there. The floor counts on that where
        /// one reserve is kept for the growth of all.
        /// </summary>
        internal bool HasMemoryFor(Admission.AdmissionCost c) => ClosedToGiving is null && (InUseIsKnown is false || MemOf(c) <= FreeMemMb + LentMb);

        /// <summary>Whether this host's use is measured at all: where it is not, <see cref="FreeMemMb"/> says nothing.</summary>
        internal bool InUseIsKnown { get; set; }

        /// <summary>What of <see cref="FreeCores"/> and <see cref="LastingCores"/> is there only because the <see cref="CoreTarget"/> is above the machine's cores.</summary>
        internal double AddedCores { get; set; }
        internal double AddedLastingCores { get; set; }

        /// <summary>What the runs that yield use of <see cref="BusyCores"/>: nothing that is in use for a run that does not (<see cref="Yielding"/>).</summary>
        public double YieldingCores { get; set; }
        /// <summary>The cores as they are for a run that does not yield; null where no admitted run does, and the room is the same for both.</summary>
        internal CoresFree? BesideYielding { get; set; }
        /// <summary>What the yielding runs may still be expected to take, all together (<see cref="Yielding.Left"/>).</summary>
        internal double YieldingMayTake { get; set; } = double.MaxValue;
        /// <summary>The share of its cores that has to be free for the run this room is for (<see cref="For"/>).</summary>
        internal double Enough { get; private set; } = EnoughCores;

        /// <summary>
        /// This room as it is for one run. What a target above the machine's cores adds is there only for work that yields or can be made to give way
        /// again (<see cref="TakeBack.StartsPastTheCores"/>); every other run starts by the cores the machine has. For a run that does not yield, what
        /// yielding runs take is free; those take no more than <see cref="YieldingMayTake"/> together, and go by the cores free now, not by those that lasted.
        /// </summary>
        internal Room For(RunRecord r, IReadOnlySet<string>? givingWay = null)
        {
            var yields = Yielding.Is(r);
            var c = !yields && BesideYielding is { } beside ? beside : new(FreeCores, AddedCores, LastingCores, AddedLastingCores);
            // one start too many slows only work that yields, so for that the cores need not have stayed free
            if (yields && c.Lasting is not null) c = c with { Lasting = c.Free, AddedLasting = c.Added };
            if ((c.Added > 0 || c.AddedLasting > 0) && !TakeBack.StartsPastTheCores(r, givingWay ?? RoomFile.ReposHere()))
                c = new(Math.Round(c.Free - c.Added, 2), 0, c.Lasting is { } l ? Math.Round(l - c.AddedLasting, 2) : null, 0);
            if (yields) c = c with { Free = Math.Min(c.Free, YieldingMayTake), Lasting = c.Lasting is { } l ? Math.Min(l, YieldingMayTake) : null };
            var enough = EnoughFor(r);
            if (enough == Enough && c == new CoresFree(FreeCores, AddedCores, LastingCores, AddedLastingCores)) return this;
            var own = (Room)MemberwiseClone();
            own.Enough = enough;
            (own.FreeCores, own.AddedCores, own.LastingCores, own.AddedLastingCores) = c;
            own.BesideYielding = null;
            return own;
        }

        /// <param name="past">The start takes the booked cores past the limit, so only cores that last count (<see cref="LastingCores"/>).</param>
        public bool Fits(Admission.AdmissionCost c, bool past) =>
            Closed is null && MemOf(c) <= FreeMemMb + LentMb && CoresSuffice(c.Cores, past ? LastingCores : FreeCores, Enough);

        /// <param name="yields">The run yields (<see cref="Yielding"/>), so for one that does not its cores stay free.</param>
        public void Take(Admission.AdmissionCost c, bool yields = false)
        {
            FreeMemMb -= MemOf(c);
            if (yields)
            {
                YieldingMayTake -= c.Cores;
                BesideYielding ??= new(FreeCores, AddedCores, LastingCores, AddedLastingCores);
            }
            else if (BesideYielding is { } b)
                BesideYielding = b with { Free = Math.Round(b.Free - c.Cores, 2), Lasting = b.Lasting is { } last ? Math.Round(last - c.Cores, 2) : null };
            FreeCores = Math.Round(FreeCores - c.Cores, 2);
            if (LastingCores is { } lasting) LastingCores = Math.Round(lasting - c.Cores, 2);
        }

        public string Describe() => Closed is { } why ? $"closed: {why}"
            : $"free {FreeCores.ToString("0.#", CultureInfo.InvariantCulture)} cores, {Canon.Mem(FreeMemMb)} " +
              $"(in use {Canon.Mem(InUseMb)}, {BusyCores.ToString("0.#", CultureInfo.InvariantCulture)} cores busy" +
              (YieldingCores > 0 ? $", {YieldingCores.ToString("0.#", CultureInfo.InvariantCulture)} of them by runs that yield" : "") +
              (ReserveMb > 0 || ReserveCores > 0 ? $", beyond the user's {Canon.Mem(ReserveMb)}, {ReserveCores.ToString("0.#", CultureInfo.InvariantCulture)} cores in their reserve" : "") + "; " +
              $"still to come {Canon.Mem(ToComeMb)}{(GrowthIsShared ? " for all together" : "")}, {ToComeCores.ToString("0.#", CultureInfo.InvariantCulture)} cores" +
              (StartingCores > 0 ? $" ({StartingCores.ToString("0.#", CultureInfo.InvariantCulture)} for runs in their first minute)" : "") + $"; margin {Canon.Mem(MarginMb)})" +
              (NotLasting is { } not ? $"; none past the booked cores: {not}"
                  : LastingCores is { } lasting ? $"; past the booked cores {Math.Max(0, lasting).ToString("0.#", CultureInfo.InvariantCulture)}, for {(BusyLatelyCores ?? 0).ToString("0.#", CultureInfo.InvariantCulture)} were busy on average lately" : "");

        public void Write(System.Text.Json.Utf8JsonWriter w)
        {
            w.WriteNumber("freeCores", FreeCores);
            w.WriteNumber("freeMemMb", FreeMemMb);
            w.WriteNumber("inUseMb", InUseMb);
            w.WriteNumber("busyCores", BusyCores);
            w.WriteNumber("yieldingCores", YieldingCores);
            if (BusyLatelyCores is { } lately) w.WriteNumber("busyLatelyCores", lately); else w.WriteNull("busyLatelyCores");
            if (LastingCores is { } lasting) w.WriteNumber("lastingCores", lasting); else w.WriteNull("lastingCores");
            w.WriteNumber("reserveMb", ReserveMb);
            w.WriteNumber("reserveCores", ReserveCores);
            w.WriteNumber("toComeMb", ToComeMb);
            if (GrowthIsShared) w.WriteBoolean("growthIsShared", true);
            w.WriteNumber("toComeCores", ToComeCores);
            w.WriteNumber("startingCores", StartingCores);
            w.WriteNumber("marginMb", MarginMb);
            w.WriteNumber("margin", Margin);
            if (Closed is null) w.WriteNull("closed"); else w.WriteString("closed", Closed);
        }
    }

    /// <summary>One line per event in <c>measured.jsonl</c>, cut to its newest half past <see cref="LogCapBytes"/>.</summary>
    internal static void Log(string what, RunRecord run, Config.Switch mode, Room? room, DateTime now, Action<JsonObject>? more = null)
    {
        var line = new JsonObject
        {
            ["at"] = now.ToString("o", CultureInfo.InvariantCulture), ["event"] = what, ["mode"] = mode.ToString().ToLowerInvariant(),
            ["run"] = run.Id, ["name"] = run.Name, ["queue"] = run.Queue,
            ["kind"] = run.Labels is { } l && l.TryGetValue("kind", out var k) ? k : null,
            ["bookedCores"] = run.AdmittedCores, ["bookedMemMb"] = run.AdmittedMemMb,
            ["predictedMemMb"] = run.Prediction?.MemMb, ["predictedWallSeconds"] = run.Prediction?.WallSeconds,
        };
        if (room is not null) Put(line, room);
        more?.Invoke(line);
        Append(line);
    }

    static void Put(JsonObject line, Room room)
    {
        (line["freeMemMb"], line["freeCores"], line["inUseMb"], line["toComeMb"], line["closed"]) =
            (room.FreeMemMb, room.FreeCores, room.InUseMb, room.ToComeMb, room.Closed);
        (line["busyCores"], line["toComeCores"], line["startingCores"], line["budgetCores"]) = (room.BusyCores, room.ToComeCores, room.StartingCores, room.BudgetCores);
        (line["busyLatelyCores"], line["lastingCores"]) = (room.BusyLatelyCores, room.LastingCores);
        (line["reserveMb"], line["reserveCores"]) = (room.ReserveMb, room.ReserveCores);
        if (room.GrowthIsShared) (line["growthIsShared"], line["marginMb"]) = (true, room.MarginMb);
        if (room.LentMb > 0) line["lentMb"] = room.LentMb;
    }

    /// <summary>How often a queue with waiters logs a <c>sample</c> line.</summary>
    public static readonly TimeSpan SampleEvery = TimeSpan.FromMinutes(1);

    /// <summary>
    /// A <c>sample</c> line in <c>measured.jsonl</c>, at most once a <see cref="SampleEvery"/> per queue and only while runs wait: the room
    /// the machine had, busy cores included, and how many waited. Admission lines alone leave no trace of the stretches nothing is admitted
    /// in, which on a CPU-bound machine are the ones that matter: the fleet replay could not tell how busy beagle-ab's cores were while its
    /// runs waited, and played its waits at 38 h against 65 h recorded. Two passes that race on the marker
    /// write two lines, which is harmless.
    /// </summary>
    internal static void Sample(string queue, Room room, int waiting, DateTime now)
    {
        if (waiting == 0) return;
        try
        {
            var marker = Path.Combine(Store.Root, "measured-sample-" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(queue)))[..12]);
            if (File.Exists(marker) && now - File.GetLastWriteTimeUtc(marker) < SampleEvery) return;
            File.WriteAllText(marker, "");
            File.SetLastWriteTimeUtc(marker, now);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return; }
        var line = new JsonObject { ["at"] = now.ToString("o", CultureInfo.InvariantCulture), ["event"] = "sample", ["queue"] = queue, ["waiting"] = waiting };
        Put(line, room);
        Append(line);
    }

    /// <summary>
    /// A <c>fault</c> line in <c>measured.jsonl</c>: something that only advises admission failed, and the pass went on without it. At most
    /// one a <see cref="SampleEvery"/> per <paramref name="what"/>, since every pass may meet the same fault.
    /// </summary>
    internal static void Fault(string what, Exception e, DateTime now)
    {
        try
        {
            var marker = Path.Combine(Store.Root, "measured-fault-" + what);
            if (File.Exists(marker) && now - File.GetLastWriteTimeUtc(marker) < SampleEvery) return;
            File.WriteAllText(marker, "");
            File.SetLastWriteTimeUtc(marker, now);
        }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException) { return; }
        Append(new JsonObject
        {
            ["at"] = now.ToString("o", CultureInfo.InvariantCulture), ["event"] = "fault", ["what"] = what, ["error"] = e.ToString(),
        });
    }

    static void Append(JsonObject line)
    {
        try
        {
            File.AppendAllText(LogPath, line.ToJsonString() + "\n");
            Retention.CapAppendLogHeld(LogPath, LogCapBytes);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>
    /// <c>tuning.json</c> in the store: what an automated tuner (the fleet's periodic review) sets, within bounds, over the machine
    /// config. Today one figure, <c>{"measuredMargin": 0.12}</c>. A value outside [<see cref="MinMargin"/>, <see cref="MaxMargin"/>] or a
    /// file that does not parse is ignored, never an error: a tuner's slip must not change how a machine admits.
    /// </summary>
    public const string TuningName = "tuning.json";

    internal static double? TunedMargin()
    {
        try
        {
            var path = Path.Combine(Store.Root, TuningName);
            if (!File.Exists(path)) return null;
            var d = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(path)).RootElement;
            return d.TryGetProperty("measuredMargin", out var m) && m.ValueKind == System.Text.Json.JsonValueKind.Number
                   && m.GetDouble() is var v && v >= MinMargin && v <= MaxMargin ? v : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidOperationException) { return null; }
    }

    /// <summary>
    /// <c>{"measured": "on"}</c> in <see cref="TuningName"/>: a machine's "trust real use" switch, set without editing the shared machine config
    /// (`fleet-run trust`); "observe" and "off" likewise. Anything else is ignored.
    /// </summary>
    internal static Config.Switch? TunedMode() => TunedSwitch("measured");

    /// <summary>
    /// Whether much switching between threads keeps work out here: unless <see cref="TuningName"/> says <c>{"switching": "observe"}</c>, which only
    /// logs when it would have. For a machine whose runs switch a lot inside their own CPU limits: on one of 32 CPUs it held 18 runs back at 73%
    /// busy while the runs that were not at their own limit lost 2% of their time waiting for a CPU (2027-01-02).
    /// </summary>
    internal static bool SwitchingHolds() => CoreTargeted() != Config.Switch.On && TunedSwitch("switching") is (null or Config.Switch.On);

    /// <summary>
    /// <c>{"coreTarget": "on"}</c> in <see cref="TuningName"/>: this machine starts work up to a <see cref="CoreTarget"/> that follows what its runs lose,
    /// and the switching between threads, which that replaces, keeps nothing out. "observe" moves and records the target, and no start reads it.
    /// </summary>
    internal static Config.Switch CoreTargeted() => TunedSwitch("coreTarget") ?? Config.Switch.Off;

    static Config.Switch? TunedSwitch(string name)
    {
        try
        {
            var path = Path.Combine(Store.Root, TuningName);
            if (!File.Exists(path)) return null;
            var d = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(path)).RootElement;
            return d.TryGetProperty(name, out var m) && m.ValueKind == System.Text.Json.JsonValueKind.String
                ? m.GetString() switch { "on" => Config.Switch.On, "observe" => Config.Switch.Observe, "off" => Config.Switch.Off, _ => null }
                : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidOperationException) { return null; }
    }

    /// <summary>The measured switch (the tuning file's, else the machine config's) and the margin (the tuning file's, else the config's, else the default). Off where the file cannot be read.</summary>
    internal static (Config.Switch Mode, double Margin) Settings()
    {
        try
        {
            var s = Config.MachineSwitches();
            return (TunedMode() ?? s.Measured, TunedMargin() ?? s.MeasuredMargin ?? DefaultMargin);
        }
        catch (Exception e) when (e is FormatException or IOException or UnauthorizedAccessException) { return (Config.Switch.Off, DefaultMargin); }
    }
}
