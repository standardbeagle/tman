using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Tman;

/// <summary>
/// The place in line of a run whose queue-timeout ran out, kept for its next try. A caller that may only wait for so long (an agent whose tool
/// call is stopped after two minutes) gives up and asks again: without this each try began at the end of the line, so a full queue served it
/// last however long it had really waited. On one runner (28 to 30 Dec 2026) 108 runs got in after 1 to 3 tries given up: they had waited
/// 427 s (median) and their last try 84. Three in four were back within 71 s, nine in ten within 253.
/// <para>
/// The place is that of the same run (its group: name, or program, and project) from the same directory in the same queue, for <see cref="For"/> after it gave up. It goes to the
/// first that asks, once, and is worth what a place from another machine is (<see cref="Admission.PlaceSince"/>): never ahead of a start
/// already promised. So giving up and coming back gains nothing over having stayed.
/// </para>
/// </summary>
static class KeptPlace
{
    internal const string Extension = ".place";

    /// <summary>How long after it gave up a run finds its place again.</summary>
    internal static readonly TimeSpan For = TimeSpan.FromMinutes(5);

    /// <summary>Whether <paramref name="r"/> is one that asks again: not a hold, whose caller waits as long as it takes, and not a run that wants the machine alone.</summary>
    static bool Applies(RunRecord r) => r is { Hold: false, Exclusive: false, Queue: not null } && r.Cwd is { Length: > 0 };

    static string PathFor(RunRecord r) => Store.MarkerPath(
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{r.Queue}\n{r.Cwd}\n{r.Group}")))[..16].ToLowerInvariant() + Extension);

    /// <summary>Keeps the place of a run that has just given up waiting. A mark that cannot be written costs the place, never the run's end.</summary>
    internal static void Keep(RunRecord r, DateTime now)
    {
        if (!Applies(r) || r.QueuedUtc is not { } since) return;
        try
        {
            foreach (var old in Directory.EnumerateFiles(Path.GetDirectoryName(PathFor(r))!, "*" + Extension))
                if (now - File.GetLastWriteTimeUtc(old) > For) Store.Delete(old);
            Store.WriteMark(PathFor(r), $"{Stamp(since)}\n{Stamp(now)}");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Since when <paramref name="r"/>, which joins now, has really been waiting; null when no place is kept for it. The place is then taken.</summary>
    internal static DateTime? Take(RunRecord r, DateTime now)
    {
        if (!Applies(r)) return null;
        var path = PathFor(r);
        if (!File.Exists(path)) return null;
        try
        {
            // under a lock, so that of two that ask at once one gets it. Not by a rename: Windows renames the file a handle is open on, whatever
            // its name is by then, so the second of two renames takes the file from the first
            using var alone = Alone();
            if (alone is null || !File.Exists(path)) return null;
            var lines = Store.ReadShared(path).Split('\n');
            Store.Delete(path);
            return lines.Length == 2 && Time(lines[0]) is { } since && Time(lines[1]) is { } gaveUp && gaveUp <= now && now - gaveUp <= For ? since : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Held for one read and one delete. Null when it is not free within a second: the run then begins at the end of the line.</summary>
    static FileStream? Alone()
    {
        for (var i = 0; ; i++)
        {
            if (Store.TryClaimLock(Store.MarkerPath("place.lock")) is { } held) return held;
            if (i == 100) return null;
            Thread.Sleep(10);
        }
    }

    static string Stamp(DateTime at) => at.ToString("o", CultureInfo.InvariantCulture);

    static DateTime? Time(string s) => DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at) ? at : null;
}
