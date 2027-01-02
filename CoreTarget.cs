namespace Tman;

/// <summary>
/// How many cores' worth of expected use this machine starts work up to (docs/design/scheduling.md §24). The watcher moves it: up in small steps
/// while somebody waits and the runs here are not slowed, down at once when they are. Too few cores slow a run and never end it, so what runs
/// lose decides, not how busy the machine is or how much it switches between threads.
/// </summary>
/// <remarks>
/// Compared with what runs are expected to use (<see cref="Expected"/>), never with the cores in use: those cannot pass the machine's, so a target
/// above them would limit nothing on a full machine.
/// </remarks>
public sealed class CoreTarget
{
    /// <summary>
    /// Under <see cref="CalmUnder"/> of its time lost by the median run the target may grow, over <see cref="SlowedOver"/> it falls: a run that stands
    /// still for a fifth of its time takes 1.25 times as long.
    /// </summary>
    internal const double CalmUnder = 0.07, SlowedOver = 0.20;
    /// <summary>It moves only on the word of this many runs: of one or two, the median is a single run's own trouble.</summary>
    internal const int Witnesses = 3;
    /// <summary>
    /// So long without a verdict, and it goes back to the machine's cores step by step: from above, for nobody could say that it is too much; from
    /// below, for a low target itself keeps the runs too few to judge by. A small machine may be there always, and has its cores as ever.
    /// </summary>
    internal static readonly TimeSpan Unjudged = TimeSpan.FromMinutes(1);
    /// <summary>One step up, as a share of the machine's cores, and what is left of the use when it falls.</summary>
    internal const double StepShare = 1.0 / 16, CutTo = 0.85;
    /// <summary>The bounds, as shares of the machine's cores.</summary>
    internal const double Least = 0.75, DefaultMost = 1.5;
    internal static readonly TimeSpan StepEvery = TimeSpan.FromSeconds(15), Rest = TimeSpan.FromMinutes(2);

    public double Cores { get; set; }
    public DateTime StepUtc { get; set; }
    /// <summary>When it last fell; it does not grow for <see cref="Rest"/> after that, so it cannot go to and fro.</summary>
    public DateTime? CutUtc { get; set; }
    /// <summary>When there last were <see cref="Witnesses"/> runs to judge the machine by.</summary>
    public DateTime JudgedUtc { get; set; }

    internal static CoreTarget At(double cpus, DateTime now) => new() { Cores = cpus, StepUtc = now, JudgedUtc = now };

    /// <summary>One look at the <paramref name="live"/> runs of this machine, of whose CPUs <paramref name="busyCores"/> are at work.</summary>
    internal bool See(LostTime.Loss? lost, IReadOnlyCollection<RunRecord> live, double busyCores, double cpus, double most, DateTime now) =>
        See(lost, live.Any(r => r.AdmittedUtc is null && !r.IsFinished),
            ExpectedBesideYielding([.. live.Where(r => r.AdmittedUtc is not null && !r.IsFinished)], busyCores), cpus, most, now);

    /// <summary>
    /// Moves the target after one look; true when it let more in than before. <paramref name="lost"/> is what the median run stood still
    /// for want of a CPU over the last half minute (<see cref="LostTime"/>); null, where nothing could be read, leaves it where it is.
    /// </summary>
    internal bool See(LostTime.Loss? lost, bool waiting, double expected, double cpus, double most, DateTime now)
    {
        Cores = Math.Clamp(Cores, Least * cpus, most * cpus);
        if (lost is not { Runs: >= Witnesses, Share: var share })
        {
            if (now - JudgedUtc < Unjudged || now - StepUtc < StepEvery || now - CutUtc < Rest || Cores == cpus) return false;
            var from = Cores;
            Cores = Cores > cpus ? Math.Max(cpus, Cores - StepShare * cpus) : Math.Min(cpus, Cores + StepShare * cpus);
            StepUtc = now;
            return Cores > from;
        }
        JudgedUtc = now;
        if (share > SlowedOver && !(now - CutUtc < Rest))
        {
            // from the lower of both: work past the target (a start by the bookings) would else leave it where it is, however slowed the runs are
            Cores = Math.Clamp(CutTo * Math.Min(Cores, expected), Least * cpus, most * cpus);
            (CutUtc, StepUtc) = (now, now);
            return false;
        }
        if (share >= CalmUnder || !waiting || now - StepUtc < StepEvery || now - CutUtc < Rest) return false;
        // room nobody has filled yet proves nothing: it grows from what is in use, not from an old target
        if (expected < Cores - 2 * StepShare * cpus) return false;
        var before = Cores;
        Cores = Math.Min(most * cpus, Cores + StepShare * cpus);
        StepUtc = now;
        return Cores > before;
    }

    /// <summary>
    /// What the admitted work is expected to use here, cores: each run what its history says it uses, or its booking, or what it uses now when that is
    /// more; a hold what it uses; and the load that is no run of tman's.
    /// </summary>
    internal static double Expected(IEnumerable<RunRecord> admitted, double busyCores)
    {
        var mine = admitted.Where(r => !Capacity.RunsOnPeer(r)).ToList();
        var outside = Math.Max(0, busyCores - mine.Sum(r => r.CurrentCores ?? 0));
        return outside + mine.Sum(Of);
    }

    /// <summary>
    /// <see cref="Expected"/> of the work that does not yield, which is what the target is for and what a start of such work is held against
    /// (<see cref="Measured.Room.BesideYielding"/>). Counted with the yielding runs, they would fill a target and so raise it, and the next
    /// burst of other work would find all that room at once, unproven.
    /// </summary>
    internal static double ExpectedBesideYielding(IReadOnlyCollection<RunRecord> admitted, double busyCores)
    {
        var yielding = admitted.Where(r => r.Yields == true && !r.Starved).ToList();
        return Expected(admitted.Except(yielding), Math.Max(0, busyCores - yielding.Sum(r => r.CurrentCores ?? 0)));
    }

    /// <summary>
    /// The cores free for a start. A target above the machine's cores adds room: what is left of it beside all expected use, never less than what
    /// is free by the cores in use (<paramref name="free"/>). One below takes as much away.
    /// </summary>
    internal static double Free(double free, double over, double budget, double expected) => over < 0 ? free + over : Math.Max(free, budget + over - expected);

    /// <summary>What one admitted run is expected to use, and gives back when it ends.</summary>
    internal static double Of(RunRecord r)
    {
        var now = r.CurrentCores ?? 0;
        return r.Hold ? now : Math.Max(now, Measured.CandidateCost(r, new Admission.AdmissionCost(r.AdmittedCores ?? 0, 0)).Cores);
    }
}
