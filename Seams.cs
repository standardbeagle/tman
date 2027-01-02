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
/// <para>
/// One more stand-in, for the admission model: <c>host.usage</c> in the same directory is what the host has in use
/// (<see cref="ReplayHostUsage"/>), <c>&lt;name&gt;.cores</c> what a run uses (<see cref="CoresOf"/>), and <c>clock.ahead</c> is how far the clock admission judges by runs ahead (<see cref="RunAhead"/>).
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

    /// <summary>
    /// A lock whose holder is paused is held for as long as the driver pauses it, so what waits for it waits as long:
    /// the usual five seconds would turn a slow machine into a release that gave up.
    /// </summary>
    [System.Runtime.CompilerServices.ModuleInitializer]
    internal static void WaitOutAPausedHolder()
    {
        if (Dir is null) return;
        HoldTransfer.LockWait = MaxPause;
        Reaper.HoldGrace = MaxPause;   // the same for a hold that is asked to end while the driver pauses it
    }

    /// <summary>True while the driver has switched <paramref name="point"/> off (<c>&lt;point&gt;.off</c> exists).</summary>
    internal static bool Off(string point) => Dir is { } dir && File.Exists(Path.Combine(dir, point + ".off"));

    /// <summary>
    /// What the host has in use, as the driver says it: <c>host.usage</c> in the seams directory holds "&lt;busy cores&gt;
    /// &lt;memory in use, MB&gt;" (the admission model replays recorded moments through it, tests/Statewalk/models/admission.kdl).
    /// Read on every measurement, so a step that rewrites it is seen by the next pass. Without the file, the host is
    /// measured as it would be (with TMAN_HOST_LOAD=off, which the driver sets, not at all).
    /// </summary>
    [System.Runtime.CompilerServices.ModuleInitializer]
    internal static void ReplayHostUsage()
    {
        var measured = Admission.MeasureHost;
        Admission.MeasureHost = () =>
        {
            if (Dir is not { } dir) return measured();
            string text;
            try { text = File.ReadAllText(Path.Combine(dir, "host.usage")); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return measured(); }
            var f = text.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            return f.Length == 2 && double.TryParse(f[0], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var cores)
                   && long.TryParse(f[1], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var mem)
                ? new Host.Usage(cores, mem) : measured();
        };
    }

    /// <summary>The cores the run named <paramref name="run"/> uses, as the driver says it in <c>&lt;name&gt;.cores</c>; null where it says nothing and the run is measured.</summary>
    internal static double? CoresOf(string? run)
    {
        if (Dir is not { } dir || run is null) return null;
        try
        {
            return double.TryParse(File.ReadAllText(Path.Combine(dir, run + ".cores")), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var cores) ? cores : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// The clock admission judges by (<see cref="Clock"/>), as many seconds ahead as <c>clock.ahead</c> in the seams directory says: a model whose
    /// rule counts in minutes moves on in no time. Read each time, so all of the scenario's processes move together.
    /// </summary>
    [System.Runtime.CompilerServices.ModuleInitializer]
    internal static void RunAhead()
    {
        if (Dir is not { } dir) return;
        var file = Path.Combine(dir, "clock.ahead");
        var real = Clock.Source;
        Clock.Source = () =>
        {
            try { return File.Exists(file) ? real().AddSeconds(int.Parse(File.ReadAllText(file), System.Globalization.CultureInfo.InvariantCulture)) : real(); }
            catch (IOException) { return real(); }
        };
    }
}
#endif
