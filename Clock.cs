namespace Tman;

/// <summary>
/// The wall clock admission judges by: a waiter's age, a reservation's lapse, a peer reading's freshness. It is
/// <see cref="DateTime.UtcNow"/>, except in a test or a replay that runs the admission rules over recorded
/// times. A comparison with a file's own write time stays on the real clock, which is what stamped the file.
/// </summary>
static class Clock
{
    /// <summary>Test seam: what <see cref="UtcNow"/> answers.</summary>
    internal static Func<DateTime> Source = () => DateTime.UtcNow;

    public static DateTime UtcNow => Source();
}
