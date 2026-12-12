namespace Tman;

/// <summary>
/// The one way retention rewrites a file it keeps: staged to a temp file beside it, flushed to disk,
/// verified, then renamed over the original. A failure at any step leaves the original as it was,
/// deletes its own temp file, and is said on stderr once per process per kind of write. A crash
/// between the write and the rename leaves a temp file that <see cref="Retention"/> reaps by age.
/// See docs/storage-and-retention.md, "Space checks and failure handling".
/// </summary>
static class Staged
{
    /// <summary>Below this much free space on the target's volume an optional write is skipped.</summary>
    public const long FloorBytes = 64L * 1024 * 1024;

    /// <summary>...or below this share of the volume, whichever is larger.</summary>
    public const double FloorFraction = 0.01;

    /// <summary>
    /// Test seam: the free and total bytes of the volume holding a directory. A full disk cannot be
    /// produced on demand, so a test answers for it. Null answers from the filesystem.
    /// </summary>
    internal static Func<string, (long Free, long Total)?>? VolumeForTest;

    /// <summary>Test seam: called with the temp path after it is written and verified, before the rename.</summary>
    internal static Action<string>? BeforeRenameForTest;

    static readonly HashSet<string> Said = new(StringComparer.Ordinal);

    /// <summary>Test seam: forgets what was said, so a test can see its own once-per-process message.</summary>
    internal static void ResetSaidForTest()
    {
        lock (Said) Said.Clear();
    }

    /// <summary>The free and total bytes of the volume holding <paramref name="dir"/>, or null when it cannot be read.</summary>
    internal static (long Free, long Total)? Volume(string dir)
    {
        if (VolumeForTest is { } seam) return seam(dir);
        try
        {
            // DriveInfo on Unix is statvfs(2) on the path given, so a path inside the volume is enough
            var probe = Directory.Exists(dir) ? dir : Path.GetDirectoryName(dir) ?? dir;
            var drive = new DriveInfo(Path.GetFullPath(probe));
            return (drive.AvailableFreeSpace, drive.TotalSize);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    /// <summary>
    /// The space below which an optional write is skipped on a volume of <paramref name="total"/> bytes:
    /// <see cref="FloorBytes"/> or <see cref="FloorFraction"/> of it, whichever is larger.
    /// </summary>
    internal static long Floor(long total) => Math.Max(FloorBytes, (long)(total * FloorFraction));

    /// <summary>
    /// True when <paramref name="bytes"/> can be written into <paramref name="dir"/> and still leave the
    /// floor free. A volume that cannot be read is not reported as full: an unknown is not a refusal, and
    /// every write this guards is staged anyway. False is said on stderr once per <paramref name="what"/>.
    /// </summary>
    public static bool HasRoom(string dir, long bytes, string what)
    {
        if (Volume(dir) is not { } v) return true;
        if (v.Free - Math.Max(0, bytes) >= Floor(v.Total)) return true;
        SayOnce(what, $"tman: skipped {what}: {Retention.Bytes(v.Free)} free on the volume of {dir}, " +
                      $"below the {Retention.Bytes(Floor(v.Total))} tman leaves free; nothing was changed");
        return false;
    }

    /// <summary>Says <paramref name="message"/> on stderr unless something of the kind <paramref name="key"/> was said already.</summary>
    internal static void SayOnce(string key, string message)
    {
        lock (Said)
            if (!Said.Add(key)) return;
        Console.Error.WriteLine(message);
    }

    /// <summary>The temp name a staged write of <paramref name="path"/> uses: per process and thread, like the store's.</summary>
    internal static string TempFor(string path) =>
        $"{path}.{Environment.ProcessId}-{Environment.CurrentManagedThreadId}.tmp";

    /// <summary>
    /// Replaces <paramref name="path"/> with what <paramref name="write"/> puts in a temp file, which must
    /// come to exactly <paramref name="expectedBytes"/> bytes (the verify step). Skipped when the volume
    /// lacks room for it (<see cref="HasRoom"/>). True when the new file is in place; false when anything
    /// refused, in which case the original is untouched and no temp file is left.
    /// </summary>
    public static bool Replace(string path, long expectedBytes, Action<Stream> write, string what)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(path))!;
        if (!HasRoom(dir, expectedBytes, what)) return false;
        var tmp = TempFor(path);
        try
        {
            using (var stream = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                write(stream);
                stream.Flush(flushToDisk: true);
                if (stream.Length != expectedBytes)
                    throw new IOException($"wrote {stream.Length} bytes where {expectedBytes} were expected");
            }
            BeforeRenameForTest?.Invoke(tmp);
            StoreRename.Replace(tmp, path);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            SayOnce(what + ":failed", $"tman: {what} failed, {path} is unchanged: {e.Message}");
            return false;
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// The offset to keep a file of <paramref name="length"/> bytes from so that at most
    /// <paramref name="keep"/> bytes stay, moved forward past the next newline so the kept part starts
    /// on a whole line. A tail with no newline in it is kept from the raw offset.
    /// </summary>
    internal static long TailStart(string path, long length, long keep)
    {
        var start = Math.Max(0, length - keep);
        if (start == 0) return 0;
        using var read = Store.OpenForRead(path);
        read.Seek(start - 1, SeekOrigin.Begin);
        // the byte before the cut is a newline: the cut is already on a line boundary
        if (read.ReadByte() == '\n') return start;
        var buffer = new byte[8192];
        var at = start;
        int n;
        while ((n = read.Read(buffer, 0, buffer.Length)) > 0)
        {
            var nl = Array.IndexOf(buffer, (byte)'\n', 0, n);
            if (nl >= 0) return at + nl + 1;
            at += n;
        }
        return start;
    }
}
