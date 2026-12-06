using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace Tman;

/// <summary>
/// Removes the store's abandoned lock files without breaking the lock ownership invariant in
/// <see cref="Store"/>. That invariant forbids an unlink because a claim is two steps — open the
/// name, then flock it — and an unlink between another claimant's two steps leaves that claimant
/// holding a file with no name while the next arrival creates a fresh one. So the sweep closes the
/// window instead of racing it: every claim of a store lock holds one store-wide guard file
/// (<see cref="GuardName"/>, never deleted) shared across its open and its flock, and the sweep
/// holds the guard exclusively while it unlinks. Under the exclusive guard no claimant is between
/// its two steps, so a lock file the sweep can itself flock exclusively is held by nobody and
/// opened by nobody who will lock it later; unlinking it is safe, and the next claim creates the
/// name afresh.
///
/// Both sides take the guard with flock(2) directly, on a descriptor opened through libc. .NET
/// cannot be used for it: on Unix it maps <see cref="FileShare.None"/> to LOCK_EX and every other
/// share mode to LOCK_SH, but always with LOCK_NB, it takes no LOCK_SH on a file opened for
/// writing on NFS, SMB or CIFS, and DOTNET_SYSTEM_IO_DISABLEFILELOCKING turns locking off
/// altogether — a guard that may silently not be held guards nothing. A claimant blocks for its
/// shared hold, which the sweep keeps short (<see cref="Budget"/>); the sweep never waits, and
/// skips its round when anybody is mid-claim.
///
/// Windows does nothing here. Its share modes make an open the lock, so there is no two-step
/// window, but a file another process has open cannot be deleted and a delete pending refuses the
/// next open as access denied, which a claim would report as a store fault. Lock files are left in
/// place there, as before. Unix systems other than Linux and macOS are left alone the same way,
/// because the open flags below are only known for those two.
/// </summary>
static class LockSweep
{
    /// <summary>The guard file's name in the runs directory. Not a `.lock`, so no sweep takes it.</summary>
    public const string GuardName = "lockfiles.gc";

    /// <summary>
    /// Longest the sweep holds the guard in one round. A claimant waits for the guard while it is
    /// held, so a store with years of locks is cleared over several sweeps rather than stalling
    /// every claim on the machine for the length of one.
    /// </summary>
    static readonly TimeSpan Budget = TimeSpan.FromMilliseconds(250);

    const int LOCK_SH = 1, LOCK_EX = 2, LOCK_NB = 4;
    const int EINTR = 4;

    /// <summary>O_RDONLY | O_CLOEXEC, or null where the platform's value is not known.</summary>
    static int? OpenFlags =>
        OperatingSystem.IsLinux() ? 0x80000
        : OperatingSystem.IsMacOS() ? 0x1000000
        : null;

    static readonly Regex BucketSuffix = new(@"-(slot\d+|gate)$", RegexOptions.CultureInvariant);

    /// <summary>
    /// Holds the guard shared until disposed, blocking while a sweep holds it. Null where the sweep
    /// never runs (see the type summary), and null when the guard cannot be opened or locked at all
    /// — a filesystem that refuses the claimant refuses the sweep the same way, so it removes nothing.
    /// </summary>
    public static IDisposable? Share(string guardPath)
    {
        if (OpenFlags is null) return null;
        int fd;
        try { fd = OpenGuard(guardPath); }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { return null; }
        if (fd < 0) return null;
        if (Flock(fd, LOCK_SH) != 0)
        {
            close(fd);
            return null;
        }
        return new Held(fd);
    }

    /// <summary>
    /// Unlinks the lock files in <paramref name="runsDir"/> last written before
    /// <paramref name="cutoff"/> that nobody holds, sparing any whose bucket stem is in
    /// <paramref name="spared"/>. Returns how many went; 0 when another tman is mid-claim, in which
    /// case the next sweep takes them.
    /// </summary>
    /// <param name="spared">
    /// Stems of live runs' buckets. A courtesy, not the safety: a live run holds its lock, and a
    /// held lock is never removed whatever is spared. Sparing them keeps a waiting run's lock name
    /// in place between its retries.
    /// </param>
    public static int Sweep(string runsDir, string guardPath, DateTime cutoff, IReadOnlySet<string> spared)
    {
        if (OpenFlags is null) return 0;
        int guard;
        try { guard = OpenGuard(guardPath); }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { return 0; }
        if (guard < 0) return 0;
        try
        {
            if (Flock(guard, LOCK_EX | LOCK_NB) != 0) return 0;
            var flags = OpenFlags!.Value;
            var clock = Stopwatch.StartNew();
            var removed = 0;
            foreach (var path in Directory.EnumerateFiles(runsDir, "*.lock"))
            {
                if (clock.Elapsed > Budget) break;
                var stem = Path.GetFileNameWithoutExtension(path);
                if (spared.Contains(stem) || spared.Contains(BucketSuffix.Replace(stem, ""))) continue;
                if (!WrittenBefore(path, cutoff)) continue;
                var fd = open(path, flags);
                if (fd < 0) continue;
                try
                {
                    // held by a run: leave it. A claimant cannot be between its open and its lock
                    // while this sweep holds the guard, so a lock taken here is held by nobody
                    if (Flock(fd, LOCK_EX | LOCK_NB) != 0) continue;
                    // a run may have claimed and released it since the age was read
                    if (!WrittenBefore(path, cutoff)) continue;
                    File.Delete(path);
                    removed++;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                finally { close(fd); }
            }
            return removed;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return 0; }
        finally { close(guard); }
    }

    static bool WrittenBefore(string path, DateTime cutoff)
    {
        try { return File.GetLastWriteTimeUtc(path) < cutoff; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>
    /// Opens the guard read-only through libc, creating it first when absent. The create goes
    /// through .NET because open(2) with O_CREAT is variadic, which a P/Invoke cannot call portably;
    /// .NET's own non-blocking flock on that open is let fail, since it fails only when the file is
    /// already there.
    /// </summary>
    static int OpenGuard(string guardPath)
    {
        if (OpenFlags is not { } flags) return -1;
        var fd = open(guardPath, flags);
        if (fd >= 0) return fd;
        try { using (new FileStream(guardPath, FileMode.OpenOrCreate, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) { } }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return open(guardPath, flags);
    }

    static int Flock(int fd, int operation)
    {
        int rc;
        while ((rc = flock(fd, operation)) != 0 && Marshal.GetLastPInvokeError() == EINTR) { }
        return rc;
    }

    sealed class Held(int fd) : IDisposable
    {
        int _fd = fd;

        public void Dispose()
        {
            var fd = Interlocked.Exchange(ref _fd, -1);
            if (fd >= 0) close(fd);
        }
    }

    [DllImport("libc", SetLastError = true)]
    static extern int open(string path, int flags);

    [DllImport("libc", SetLastError = true)]
    static extern int flock(int fd, int operation);

    [DllImport("libc")]
    static extern int close(int fd);
}
