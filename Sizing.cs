using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Tman;

/// <summary>
/// What a run books in memory instead of what was asked for it, learned from what the same work needed before
/// (README "Sizes"). The asked figure is whatever tman would have booked without this: a flag, a prediction, a
/// queue's default. A size only ever lowers it:
/// <list type="bullet">
///   <item>from <see cref="CleanRuns"/> memory-clean runs on (<see cref="RunRecord.MemClean"/>), a run books the highest need of the kept
///     runs × <see cref="Room"/>, at once (the user's decision, 2026-12-20: past use plus 25%, never more than is asked);</item>
///   <item>a run that comes within 5% of its size gives the cut back: the work books what is asked until <see cref="CleanRuns"/> clean runs at
///     that figure have shown what it needs when nothing holds it.</item>
/// </list>
/// <para>
/// What a run needs does not depend on what it booked, so `sizes "observe"` runs all of this and books the asked
/// figure: each run's record says what it would have booked (<see cref="RunRecord.SizedMemMb"/>) beside what it needed.
/// </para>
/// <para>Cores are not sized here. A cut of cores shows only in time, and these keys hold work too unlike to tell.</para>
/// </summary>
public static class Sizing
{
    public const int CleanRuns = 5;
    public const double Room = 1.25, Near = 0.95;

    /// <summary>What one key's history cannot show. Kept beside it.</summary>
    public sealed class State
    {
        /// <summary>Clean runs still to book at the asked figure, since one came too near its size.</summary>
        public int Back { get; set; }
    }

    /// <summary>
    /// <paramref name="cost"/> with the memory this run's history says it needs, when the switch is on; what that is
    /// goes into the record either way. <paramref name="projectMemMb"/>, the `mem` a .tman.kdl declares, is never cut: a
    /// project declares what its runs use outside their own tree, which no history of the tree can show.
    /// </summary>
    internal static Admission.AdmissionCost Apply(RunRecord record, Admission.AdmissionCost cost, long? projectMemMb)
    {
        var mode = Config.MachineSizes();
        if (mode == Config.Switch.Off || cost.MemMb <= 0) return cost;
        var key = History.KeyFor(record.Labels, record.Group);
        var (runs, path) = History.SizedBy(key);
        if (Need(History.SinceTheChange(runs, record.Labels)) is not { } need) return cost;
        var size = (long)Math.Ceiling((Load(path).Back > 0 ? cost.MemMb : need) / 64.0) * 64;
        size = Math.Min(cost.MemMb, Math.Max(size, projectMemMb ?? 0));
        record.AskedMemMb = cost.MemMb;
        record.SizedMemMb = size;
        if (mode != Config.Switch.On || size >= cost.MemMb) return cost;
        // `sizes-kinds`: only the kinds named are booked at their size; every other run is observed, as under "observe"
        if (Config.MachineSizesKinds() is { } kinds && !(record.Labels is { } labels && labels.TryGetValue("kind", out var kind) && kinds.Contains(kind))) return cost;
        static string G(double mb) => (mb / 1024).ToString("0.0", CultureInfo.InvariantCulture) + "G";
        Console.Error.WriteLine($"tman: books {G(size)} of the {G(cost.MemMb)} asked: {(size > Math.Ceiling(need / 64) * 64 ? "the project's own figure" : $"the same work needed {G(need / Room)} at most, plus 25%")}");
        return cost with { MemMb = size };
    }

    /// <summary>The memory the kept runs say the work should book, in MB; null while too few clean ones are kept to say.</summary>
    internal static double? Need(IReadOnlyList<History.Entry> runs) =>
        runs.Count(e => e is { MemClean: true, MemNeedMb: > 0 }) < CleanRuns ? null
            : runs.Max(e => e.MemNeedMb ?? 0) * Room;   // a run that was not clean still needed what it held

    /// <summary>Moves a key's size on by one finished run, already filed in its history. Never throws, as the history never does.</summary>
    internal static void Ran(string key, RunRecord r)
    {
        // a run gets a size once its work has enough clean runs, so an unsized one has nothing to move
        if (r is not { SizedMemMb: { } size, AskedMemMb: { } asked, MemNeedMb: { } needed }) return;
        try
        {
            var path = History.SizedBy(key).SizePath;
            // two runs of one work that end together each read, move and write its state: without the lock the later
            // write would undo a cut just given back
            using var held = Lock();
            var s = Load(path);
            if (Advance(s, asked, size, needed, r.MemClean == true)) Save(path, s);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>True when the run changed the state. A run counts towards the way back only at the asked figure: one that was still running on a cut shows nothing new.</summary>
    internal static bool Advance(State s, long asked, long size, long needed, bool clean)
    {
        if (size < asked) { if (needed < Near * size) return false; s.Back = CleanRuns; return true; }
        if (s.Back == 0 || !clean) return false;
        s.Back--;
        return true;
    }

    internal static State Load(string path)
    {
        try
        {
            if (File.Exists(path) && JsonSerializer.Deserialize(File.ReadAllText(path), SizingJson.Default.State) is { } s
                && s.Back is >= 0 and <= CleanRuns) return s;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
        return new State();   // new, lost, or written by an older tman: the history says it all but a cut given back
    }

    /// <summary>One lock for every size: held for one small read and write. After 2 s the state is moved on without it.</summary>
    static FileStream? Lock()
    {
        for (var i = 0; i < 200; i++)
        {
            try { return new FileStream(Path.Combine(History.Dir, "sizes.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) { Thread.Sleep(10); }
        }
        return null;
    }

    static void Save(string path, State s)
    {
        var tmp = $"{path}.{Environment.ProcessId}.tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(s, SizingJson.Default.State));
        File.Move(tmp, path, overwrite: true);
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(Sizing.State))]
internal partial class SizingJson : JsonSerializerContext;
