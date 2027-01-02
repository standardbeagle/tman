namespace Tman;

/// <summary>
/// Whose turn it is to watch this machine (<see cref="Watcher"/>): a program that is no longer the one in place leaves the watch to those that are.
/// Without it the oldest run makes the rules for as long as it lives, after an update and after the way back alike (build3, 2027-01-01).
/// It takes the watch again only once nobody has watched for a while, and offers it again every <see cref="Again"/>: an old watcher is better than none.
/// </summary>
internal sealed class WatchTurn(Func<string?> programInPlace)
{
    internal static readonly TimeSpan Again = TimeSpan.FromMinutes(10);

    readonly string? _mine = programInPlace();
    DateTime? _letGo;

    bool Replaced => programInPlace() is { } now && now != _mine;

    /// <summary>Whether the watch it holds is to be let go now.</summary>
    internal bool LetsGo(DateTime now)
    {
        if (!Replaced || now - _letGo < Again) return false;
        _letGo = now;
        return true;
    }

    /// <summary>Whether it may ask for the watch: always as the program in place, else only while <paramref name="watched"/> says nobody does.</summary>
    internal bool MayClaim(DateTime now, Func<bool> watched) => !Replaced || !watched();

    static readonly string? s_path = Environment.ProcessPath;

    /// <summary>Which program file is installed where this process was started from: an exchange puts another file there. Null where it cannot be read.</summary>
    internal static string? ProgramInPlace()
    {
        try { return s_path is { } p && new FileInfo(p) is { Exists: true } f ? $"{f.LastWriteTimeUtc.Ticks}:{f.Length}" : null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }
}
