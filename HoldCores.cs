namespace Tman;

/// <summary>
/// The cores of what runs inside a hold (`scheduler { hold-cores "on" }`). A hold books cores for an agent's work, and a run nested in it books
/// nothing, so nothing held that run to them: a test run in a hold of 2 cores had 30 threads at work and took a machine of 12 to a load of 51
/// (2026-12-29). Model: tests/Statewalk/models/hold-cores.kdl. While cores are free such a run takes what it finds; while the machine is short of them it is held to <see cref="Limit"/>.
/// </summary>
internal static class HoldCores
{
    /// <summary>Threads that run or wait to, per CPU: from here on cores are short, and below the second they are not.</summary>
    internal const double ShortFrom = 1.5, FreeBelow = 1.0;

    /// <summary>
    /// How long a run stays held at least. Held threads do not queue, so the queue falls BECAUSE of the limit: letting go at once would bring
    /// it back in the next look.
    /// </summary>
    internal static readonly TimeSpan HeldAtLeast = TimeSpan.FromMinutes(1);

    /// <summary>What the runs of a hold of <paramref name="holdCores"/> cores are each held to while cores are short.</summary>
    internal static double Limit(double holdCores) => Math.Max(2, 1.5 * holdCores);

    /// <summary>
    /// The limit for <paramref name="record"/>, or null when it has none: only a run started directly in a hold that books cores here. One
    /// deeper down is in that run's scope already. CI's holds are left out: their steps are what others wait for.
    /// </summary>
    internal static double? For(RunRecord record, Func<string, RunRecord?> load) =>
        record.ParentId is { } id && load(id) is { Hold: true, IsFinished: false, AdmittedCores: > 0 and var cores } hold
            && !(hold.Labels is { } l && l.TryGetValue("kind", out var kind) && kind == "ci")
            ? Limit(cores.Value) : null;

    /// <summary>
    /// Whether the run is held now. <paramref name="since"/> is when it was last held (null: it is not), <paramref name="queuedPerCpu"/> the
    /// machine's figure, or null when nobody has judged it lately: then nothing says cores are short, and nothing is held.
    /// </summary>
    internal static bool Holds(DateTime? since, double? queuedPerCpu, DateTime now) =>
        queuedPerCpu is { } q && (q >= ShortFrom || since is { } s && (q >= FreeBelow || now - s < HeldAtLeast));

    /// <summary>The machine config's `hold-cores`; off when the file cannot be read, which never keeps a run from starting.</summary>
    internal static bool On()
    {
        try { return Config.MachineSwitches().HoldCores; }
        catch (Exception e) when (e is FormatException or IOException or UnauthorizedAccessException) { return false; }
    }
}
