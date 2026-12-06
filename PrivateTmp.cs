using System.Globalization;

namespace Tman;

/// <summary>
/// A run's own temp directory. The child of `tman run` (and of an alias) gets TMPDIR, TMP and TEMP
/// pointing at <c>&lt;inherited temp root&gt;/tman-XXXXXX/t</c>, with an <see cref="OwnerFile"/>
/// beside it naming the supervising tman by pid and start, and the directory goes when the child
/// has exited and its output has drained. Whatever the child, its descendants or a test framework
/// left in temp — Chromium profiles, mkdtemp dirs nobody removed — goes with it. A tman killed
/// outright cannot remove it, so <see cref="Sweep"/>, run with every store sweep, removes a
/// directory whose owner is no longer the process it names.
/// <para>
/// The root is the inherited one, so a run inside another tool's private temp (fleet-run's
/// <c>/tmp/fr.XXXXXX/t</c>, a worktrack run's <c>runs/&lt;id&gt;/tmp</c>, or an outer tman run's)
/// nests inside it and goes when that does. <c>TMAN_PRIVATE_TMPDIR=0</c> hands the child the
/// caller's temp unchanged.
/// </para>
/// <para>
/// Windows keeps the caller's TEMP: a file a process still has open cannot be deleted there, so a
/// removal racing a lingering child would leave half a directory behind and report nothing useful.
/// </para>
/// Added 2026-12-06: agnt's engine tests left agnt-audio-*, mm-*, ready-waits-* and Chromium's
/// playwright_chromiumdev_profile-* in build3's /tmp on every run.
/// </summary>
static class PrivateTmp
{
    public const string OptOutEnvVar = "TMAN_PRIVATE_TMPDIR";
    public const string Prefix = "tman-";
    public const string OwnerFile = "owner";

    /// <summary>
    /// A directory with no owner file is young enough to be mid-creation for this long; past it, it
    /// is a leftover of a tman that died between making the directory and writing the owner.
    /// </summary>
    static readonly TimeSpan OwnerlessGrace = TimeSpan.FromHours(1);

    public static bool Enabled =>
        !OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable(OptOutEnvVar) != "0";

    /// <summary>
    /// Makes the run's temp directory and returns (the directory to remove, the TMPDIR to hand the
    /// child), or null when disabled or the root refuses: a run is never failed for its temp dir,
    /// it then keeps the caller's.
    /// </summary>
    public static (string Dir, string Tmp)? Create(string runId)
    {
        if (!Enabled) return null;
        string? dir = null;
        try
        {
            // Path.GetTempPath reads TMPDIR: the inherited root, so a private one nests
            dir = Directory.CreateTempSubdirectory(Prefix).FullName;
            var tmp = Directory.CreateDirectory(Path.Combine(dir, "t")).FullName;
            var own = ProcUtil.OwnStart();
            File.WriteAllText(Path.Combine(dir, OwnerFile),
                $"pid={Environment.ProcessId}\n" +
                $"startUtc={own.Utc.ToString("O", CultureInfo.InvariantCulture)}\n" +
                (own.Ticks is { } t ? $"startTicks={t}\n" : "") +
                $"run={runId}\n");
            return (dir, tmp);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            if (dir is not null) Remove(dir);
            return null;
        }
    }

    /// <summary>Points <paramref name="env"/>'s TMPDIR, TMP and TEMP at <paramref name="tmp"/>.</summary>
    public static void Apply(IDictionary<string, string?> env, string tmp)
    {
        env["TMPDIR"] = tmp;
        env["TMP"] = tmp;
        env["TEMP"] = tmp;
    }

    /// <summary>Removes <paramref name="dir"/> and everything under it; a failure leaves it to the sweep.</summary>
    public static void Remove(string dir)
    {
        try { Directory.Delete(dir, recursive: true); }
        catch (DirectoryNotFoundException) { }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"tman: could not remove the run's temp dir {dir}: {e.Message}");
        }
    }

    /// <summary>
    /// Removes the tman-XXXXXX directories directly under <paramref name="root"/> (the temp root by
    /// default) whose owner is gone or another process now. Returns how many went. A symlink is never
    /// a candidate, and an owner file this user cannot read (another user's run: the directory is
    /// 0700) keeps the dir; the shared root's sticky bit refuses the rest of another user's.
    /// </summary>
    public static int Sweep(string? root = null, DateTime? now = null)
    {
        if (OperatingSystem.IsWindows()) return 0;
        root ??= Path.GetTempPath();
        var at = now ?? DateTime.UtcNow;
        var removed = 0;
        IEnumerable<string> dirs;
        // one directory's entries, never a tree walk
        try { dirs = Directory.EnumerateDirectories(root, Prefix + "*", SearchOption.TopDirectoryOnly).ToList(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return 0; }
        foreach (var dir in dirs)
        {
            try
            {
                var info = new DirectoryInfo(dir);
                if (info.LinkTarget is not null) continue;
                var ownerPath = Path.Combine(dir, OwnerFile);
                if (!File.Exists(ownerPath))
                {
                    if (at - info.LastWriteTimeUtc < OwnerlessGrace) continue;
                }
                else
                {
                    if (ReadOwner(ownerPath) is not { } owner) continue;
                    if (ProcUtil.Identify(owner.Pid, owner.StartUtc, owner.StartTicks) == ProcessIdentity.Mine) continue;
                }
                Directory.Delete(dir, recursive: true);
                removed++;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return removed;
    }

    static (int Pid, DateTime? StartUtc, long? StartTicks)? ReadOwner(string path)
    {
        int? pid = null;
        DateTime? utc = null;
        long? ticks = null;
        foreach (var line in File.ReadAllLines(path))
        {
            var eq = line.IndexOf('=');
            if (eq < 0) continue;
            var (k, v) = (line[..eq], line[(eq + 1)..]);
            switch (k)
            {
                case "pid" when int.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out var p) && p > 0:
                    pid = p; break;
                case "startUtc" when DateTime.TryParse(v, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var u):
                    utc = u.ToUniversalTime(); break;
                case "startTicks" when long.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out var t):
                    ticks = t; break;
            }
        }
        return pid is { } id ? (id, utc, ticks) : null;
    }
}
