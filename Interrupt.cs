using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Tman;

/// <summary>
/// Ctrl+C, answered by tman for the rest of the process once a run has listened for it. .NET
/// dispatches a SIGINT on a thread of its own, with the handlers registered when the signal arrived,
/// and a dispatch that no handler cancels ends the process by the signal's default: exit 130,
/// nothing on stderr, and a run record that may never be made final. A run's handler leaves when the
/// run ends, but a dispatch can land after that — the signal arrived as the run ended, or its thread
/// ran late on a loaded host — so the first listener also subscribes <see cref="Absorb"/>, which
/// never leaves. A Ctrl+C no run is listening for is cancelled and said, and the run's recorded
/// outcome stands.
/// <para>
/// Because that thread can run late, a handler alone cannot say whether a SIGINT arrived before a
/// child's exit was read: a child that exits 0 on the same Ctrl+C read as a finished run. So every
/// listen also counts SIGINTs in signal context (<c>native/tman_sigint.c</c>), and
/// <see cref="Received"/> answers synchronously. The kernel delivers the SIGINT before the SIGCHLD of
/// a child that exits on it, so the count has moved by the time the exit is seen. The counter is C,
/// not an [UnmanagedCallersOnly] method: a signal lands on whatever thread is running, a reverse
/// P/Invoke entered on a thread already in managed code fails fast, and attaching an unknown thread
/// allocates — neither is safe in a signal handler.
/// </para>
/// <para>
/// SIGTERM and SIGHUP are the other ways a run's caller stops it: fleet-run's lifeline ends a queued
/// `tman run` with SIGTERM when its caller goes, an agent's tool kills tman the same way, and a closed
/// terminal sends SIGHUP. Their default ends the process where it stands, so a queued run's record
/// stayed open until a sweep wrote "runner died while queued" — a lost run, for what was a caller
/// stopping its own work. A listener that passes <c>onStop</c> answers them as Ctrl+C is answered:
/// the signal is cancelled, <see cref="StopWords"/> says which one came, and the run ends with a
/// record saying so (<see cref="Reason"/>). With no such listener the default stands; after a run
/// has ended its outcome is already written, and nothing is lost by the process ending.
/// </para>
/// </summary>
internal static class Interrupt
{
    static int s_absorbing;
    static int s_listening;
    static int s_registered;
    static string? s_stopWords;
    static readonly List<Action> s_onStop = [];
    static readonly List<PosixSignalRegistration> s_registrations = [];

    /// <summary>
    /// Subscribes <paramref name="handler"/> to Ctrl+C until <see cref="Unlisten"/>, and
    /// <paramref name="onStop"/>, when given, to SIGTERM and SIGHUP for the same span.
    /// </summary>
    public static void Listen(ConsoleCancelEventHandler handler, Action? onStop = null)
    {
        if (Interlocked.Exchange(ref s_absorbing, 1) == 0) Console.CancelKeyPress += Absorb;
        if (Interlocked.Increment(ref s_listening) == 1) Volatile.Write(ref s_stopWords, null);
        Console.CancelKeyPress += handler;
        if (onStop is not null)
        {
            lock (s_onStop) s_onStop.Add(onStop);
            // registered once and held for the life of the process (a registration that is collected
            // unregisters): with no onStop listener left, its handler leaves the signal to the default
            if (!OperatingSystem.IsWindows() && Interlocked.Exchange(ref s_registered, 1) == 0)
            {
                s_registrations.Add(PosixSignalRegistration.Create(PosixSignal.SIGTERM, OnStopSignal));
                s_registrations.Add(PosixSignalRegistration.Create(PosixSignal.SIGHUP, OnStopSignal));
            }
        }
        // after the subscription, which installs the runtime's handler: the counter chains in front
        // of it. Every listen re-checks, so a disposition replaced since is counted again
        if (!OperatingSystem.IsWindows() && tman_sigint_install() != 0)
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "tman: cannot count SIGINTs");
    }

    /// <summary>Unsubscribes what <see cref="Listen"/> subscribed; Ctrl+C stays tman's.</summary>
    public static void Unlisten(ConsoleCancelEventHandler handler, Action? onStop = null)
    {
        Console.CancelKeyPress -= handler;
        if (onStop is not null) lock (s_onStop) s_onStop.Remove(onStop);
        Interlocked.Decrement(ref s_listening);
    }

    /// <summary>
    /// The words for the SIGTERM or SIGHUP that stopped the run this process listens for — "terminated",
    /// "its terminal closed" — or null when none did (a Ctrl+C, or nothing at all).
    /// </summary>
    public static string? StopWords => Volatile.Read(ref s_stopWords);

    /// <summary>
    /// <paramref name="cancelled"/>, followed by the stop signal's words when one stopped the run:
    /// "cancelled while queued: terminated". Read where a stop ends a run, so its record says which.
    /// </summary>
    public static string Reason(string cancelled) => StopWords is { } words ? $"{cancelled}: {words}" : cancelled;

    static void OnStopSignal(PosixSignalContext ctx) => ctx.Cancel = Deliver(ctx.Signal);

    /// <summary>
    /// Answers a SIGTERM or SIGHUP: true, with every <c>onStop</c> listener told, when a run listens for
    /// it; false otherwise, and the signal's default ends the process. Pinned out of process
    /// (QueuedRunTests, LeanWaiterTests): delivered in the test host it would stop every run listening there.
    /// </summary>
    static bool Deliver(PosixSignal signal)
    {
        Action[] listeners;
        lock (s_onStop) listeners = [.. s_onStop];
        if (listeners.Length == 0) return false;
        // the first signal names the stop: a SIGHUP after a SIGTERM does not rename it
        Interlocked.CompareExchange(ref s_stopWords, WordsFor(signal), null);
        foreach (var stop in listeners) stop();
        return true;
    }

    /// <summary>What a run's record says of a SIGTERM, and of a SIGHUP (<see cref="RunOutcome"/> reads both as the owner's cancel).</summary>
    internal const string TerminatedWords = "terminated", HangupWords = "its terminal closed";

    /// <summary>What a run's record says of a stop signal.</summary>
    internal static string WordsFor(PosixSignal signal) => signal == PosixSignal.SIGHUP ? HangupWords : TerminatedWords;

    /// <summary>
    /// SIGINTs this process has received since it first listened, counted as each arrived. Windows
    /// has no SIGINT, and reads 0.
    /// </summary>
    public static long Received => OperatingSystem.IsWindows() ? 0 : tman_sigint_received();

    static void Absorb(object? sender, ConsoleCancelEventArgs e)
    {
        e.Cancel = true;
        if (Volatile.Read(ref s_listening) == 0)
            Console.Error.WriteLine("tman: interrupted after the run ended; its outcome stands");
    }

    [DllImport("tman_sigint", SetLastError = true)]
    static extern int tman_sigint_install();

    [DllImport("tman_sigint")]
    static extern long tman_sigint_received();
}
