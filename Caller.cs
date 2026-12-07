using System.Runtime.InteropServices;

namespace Tman;

/// <summary>
/// Whether the process that asked for a queued run is still there to receive it. A run waiting in line holds
/// its place for someone; when that someone is gone the place is held for nobody, and the run would start
/// later and spend the machine on output nobody reads. On beagle-ab (2026-12-07) one such run, left by a
/// killed `fleet-run` whose ssh session had closed, held the head of the queue for 1h16m until an agent
/// ran `tman kill` on it by hand.
/// <para>
/// The sign is the caller's end of tman's output: stdout or stderr a pipe or socket whose reader has
/// closed. ssh closes a session's pipes when the client goes, however it went (Ctrl+C, SIGKILL, a dropped
/// connection once the server notices), and so does any supervisor that reads a run's output. A file,
/// /dev/null or a terminal that is still open says nothing, so a run started detached with its output
/// redirected is never judged gone. Reparenting is deliberately not a sign: `setsid -f tman run ... &`
/// is a supported way to start a run that outlives its shell.
/// </para>
/// Only a waiter asks: once admitted, a run whose reader went away is the child's business (it gets
/// SIGPIPE on its next write, as it would without tman).
/// </summary>
public static class Caller
{
    /// <summary>
    /// Why the caller is gone, or null while it is (or may be) there. Settable so a test can stand in a
    /// caller that leaves; production never changes it.
    /// </summary>
    internal static Func<string?> Gone = Probe;

    static string? Probe()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) return null;
        foreach (var (fd, name) in new[] { (1, "stdout"), (2, "stderr") })
            if (ReaderGone(fd))
                return $"its caller is gone (nobody reads its {name})";
        return null;
    }

    /// <summary>
    /// True when <paramref name="fd"/> is a pipe, FIFO or socket and poll(2) reports its far end closed:
    /// POLLERR (Linux) or POLLHUP (macOS) on a pipe whose read end has no holder, POLLHUP on a socket whose
    /// peer shut down. POLLOUT is asked for: Linux reports the closed end whatever is asked, but macOS's
    /// poll registers only the events asked for, so asking none never saw a reader go there (the 0.12.1
    /// PR's macOS CI). A writable fd answers POLLOUT at once, which is ignored; the timeout is 0, so the
    /// call never blocks.
    /// </summary>
    static bool ReaderGone(int fd)
    {
        // lseek fails with ESPIPE on a pipe, FIFO or socket (and a tty), and succeeds on a file or /dev/null
        if (lseek(fd, 0, 1) != -1 || Marshal.GetLastPInvokeError() != 29) return false;
        var p = new PollFd { Fd = fd, Events = PollOut };
        if (poll(ref p, 1, 0) <= 0) return false;
        return (p.Revents & (PollErr | PollHup)) != 0 && (p.Revents & PollNval) == 0;
    }

    // the same values on Linux and macOS
    const short PollOut = 0x004, PollErr = 0x008, PollHup = 0x010, PollNval = 0x020;

    [StructLayout(LayoutKind.Sequential)]
    struct PollFd
    {
        public int Fd;
        public short Events;
        public short Revents;
    }

    [DllImport("libc", SetLastError = true)]
    static extern int poll(ref PollFd fds, uint nfds, int timeout);

    [DllImport("libc", SetLastError = true)]
    static extern long lseek(int fd, long offset, int whence);
}
