#if TMAN_STATEWALK_SEAMS
namespace Tman;

/// <summary>
/// Pause points for the statewalk driver, which forces one interleaving of several tman processes at a time
/// (tests/Statewalk/README.md, "Race models"). This file and every call into it are compiled only when
/// TMAN_STATEWALK_SEAMS is defined, which only the models tier's build does (`-p:TmanStatewalkSeams=true`):
/// a normal build, a release and the unit tests' build contain no seam at all, not even a check that one is
/// off. SeamsCompiledOutTests reads the Release assembly to hold that.
/// <para>
/// The driver names a directory in TMAN_SEAMS_DIR and arms a point by creating <c>&lt;point&gt;.arm</c> in
/// it. The first process to reach an armed point takes the arm (a rename, so exactly one does), leaves
/// <c>&lt;point&gt;.&lt;pid&gt;.hit</c> and waits until the driver creates <c>&lt;point&gt;.&lt;pid&gt;.go</c>.
/// An unarmed point costs a failed rename. A point waits two minutes at most, then goes on, so a driver that
/// died never wedges a store.
/// </para>
/// </summary>
static class Seams
{
    const string DirEnvVar = "TMAN_SEAMS_DIR";
    static readonly TimeSpan MaxPause = TimeSpan.FromMinutes(2);

    static string? Dir => Environment.GetEnvironmentVariable(DirEnvVar) is { Length: > 0 } d ? d : null;

    /// <summary>Waits here for the driver, when it armed <paramref name="point"/>.</summary>
    internal static void Pause(string point)
    {
        if (Dir is not { } dir) return;
        var pid = Environment.ProcessId;
        var hit = Path.Combine(dir, $"{point}.{pid}.hit");
        try { File.Move(Path.Combine(dir, point + ".arm"), hit); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return; }
        var go = Path.Combine(dir, $"{point}.{pid}.go");
        var until = DateTime.UtcNow + MaxPause;
        while (!File.Exists(go) && DateTime.UtcNow < until) Thread.Sleep(10);
        try { File.Delete(go); File.Delete(hit); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>True while the driver has switched <paramref name="point"/> off (<c>&lt;point&gt;.off</c> exists).</summary>
    internal static bool Off(string point) => Dir is { } dir && File.Exists(Path.Combine(dir, point + ".off"));
}
#endif
