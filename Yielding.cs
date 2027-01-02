namespace Tman;

/// <summary>
/// Runs that yield (docs/design/scheduling.md §25): started at a small CPU weight beside all others, so the kernel gives the others their cores.
/// What such a run uses is therefore not in use for a run that does not yield. Its memory is taken as any run's.
/// </summary>
/// <remarks>
/// Who starts the work gives it the weight and says so by the label; tman decides whether that counts. It decides once, at admission
/// (<see cref="RunRecord.Yields"/>): a later `tman prio` changes no weight. And only for a run whose own tman is known to tell the command
/// (<see cref="RunRecord.TellsItYields"/>): one that is not told runs at the ordinary weight, and its cores are in use.
/// </remarks>
internal static class Yielding
{
    /// <summary>`--label cpu-weight=follows`: the command sets its CPU weight by <see cref="EnvVar"/>. Without it nothing yields.</summary>
    internal const string WeightLabel = "cpu-weight", Follows = "follows";
    /// <summary>1 in the environment of a run that yields, and of what runs inside it.</summary>
    internal const string EnvVar = "TMAN_CPU_YIELDS";

    /// <summary>A run that stood still for more than <see cref="StoodStill"/> of its time, for this long, counts again as any run: others took all it had.</summary>
    internal static readonly TimeSpan StarvedAfter = TimeSpan.FromMinutes(5);
    internal const double StoodStill = 0.8;

    /// <summary>
    /// Says of each of <paramref name="runs"/> whether it would yield if it were admitted now, and of the admitted ones whether the watcher calls
    /// them starved. Once per reading of the store: the rules ask for every pair of waiters. What nobody has marked does not yield.
    /// </summary>
    /// <param name="measured">What a yielding run uses is known only where the room is measured, and it counts only where that decides.</param>
    internal static void Mark(IEnumerable<RunRecord> runs, Config.Switch measured, PressureState? pressure)
    {
        foreach (var r in runs)
        {
            r.WouldYield = OperatingSystem.IsLinux() && measured == Config.Switch.On && r.AdmittedUtc is null && MayYield(r);
            r.Starved = r.Yields == true && pressure?.StandsStill.GetValueOrDefault(r.Id)?.Starved == true;
        }
    }

    /// <summary>A hold and a service have no weight of their own here, others wait for a counted slot, and a nested run has its outer run's weight. An exclusive run wants nothing beside it.</summary>
    internal static bool MayYield(RunRecord r) =>
        r.TellsItYields == true && Admission.PriorityOf(r) < 0 && !r.Exclusive && !r.Hold && !r.Service && !r.IsNested && !TakeBack.KeepsASlot(r) && !Capacity.RunsOnPeer(r)
        && r.Labels is { } l && l.TryGetValue(WeightLabel, out var weight) && weight == Follows;

    /// <summary>Whether <paramref name="r"/> yields: an admitted run as it was decided then, a waiter as it would be now.</summary>
    internal static bool Is(RunRecord r) => r.AdmittedUtc is null ? r.WouldYield : r.Yields == true;

    /// <summary>Whether <paramref name="r"/> takes no cores from <paramref name="waiter"/>: it yields and is not starved, and the waiter does not yield.</summary>
    internal static bool To(RunRecord waiter, RunRecord r) => Is(r) && !r.Starved && !Is(waiter);

    /// <summary>
    /// Whether <paramref name="waiting"/> keeps no place in line before <paramref name="r"/>: it yields and the other does not. However long it has
    /// waited and whatever it reserved, no cores and no memory are kept for it then. Among runs that yield the line is as any line.
    /// </summary>
    internal static bool LetsPass(RunRecord waiting, RunRecord r) => Is(waiting) && !Is(r);

    /// <summary>
    /// The cores the yielding runs may still be expected to take, <see cref="CoreTarget.DefaultMost"/> times the machine's for all of them
    /// together. It limits their starts only: a run that does not yield is judged as if they used none.
    /// </summary>
    internal static double Left(IEnumerable<RunRecord> admitted) =>
        CoreTarget.DefaultMost * Host.MachineCpus - admitted.Where(r => r.Yields == true).Sum(CoreTarget.Of);

    /// <summary>
    /// Takes one look: <paramref name="stood"/> is the share of its time each yielding run stood still in the last half minute
    /// (<see cref="LostTime.Stood"/>). Returns the runs that are starved from now on, and those that no longer are.
    /// </summary>
    internal static (List<string> Starved, List<string> Recovered) See(Dictionary<string, PressureState.Standing> standing, IReadOnlyDictionary<string, double> stood, DateTime now)
    {
        var (starved, recovered) = (new List<string>(), new List<string>());
        foreach (var (id, s) in standing.ToList())
            if (!(stood.GetValueOrDefault(id) > StoodStill))
            {
                standing.Remove(id);
                if (s.Starved) recovered.Add(id);
            }
            else if (!s.Starved && now - s.SinceUtc >= StarvedAfter)
            {
                s.Starved = true;
                starved.Add(id);
            }
        foreach (var (id, share) in stood)
            if (share > StoodStill) standing.TryAdd(id, new() { SinceUtc = now });
        return (starved, recovered);
    }
}
