using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Tman;

/// <summary>
/// What a run books in memory instead of what was asked for it, learned from what the same work needed before
/// (README "Sizes"). The asked figure is whatever tman would have booked without this: a flag, a prediction, a
/// queue's default. A size only ever lowers it, a fifth at a time, and gives the cut back at the first sign that
/// the work needs the room:
/// <list type="bullet">
///   <item>nothing is cut before <see cref="CleanRuns"/> memory-clean runs (<see cref="RunRecord.MemClean"/>), and each
///     further cut waits for as many at the size before it;</item>
///   <item>it stops at the highest need of the kept runs × <see cref="Room"/> plus a cache allowance;</item>
///   <item>one run that comes within 5% of its size takes the last cut back at once. The size then rests for
///     <see cref="Rest"/>, and is tried again at half the step.</item>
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
    public const double Step = 0.2, Room = 1.15, Near = 0.95;
    public static readonly TimeSpan Rest = TimeSpan.FromDays(7);
    /// <summary>The most file cache a size allows for; and what it allows where the kernel does not say how much is in use.</summary>
    public const long MostCacheMb = 1024, AssumedCacheMb = 512;

    /// <summary>Where one key's size stands: the part of the asked memory its runs book. Kept beside its history.</summary>
    public sealed class State
    {
        public double At { get; set; } = 1;
        /// <summary><see cref="At"/> before the last cut: what a run that came too near gives back.</summary>
        public double Before { get; set; } = 1;
        public double Step { get; set; } = Sizing.Step;
        /// <summary>Clean runs since <see cref="At"/> last changed.</summary>
        public int Runs { get; set; }
        public DateTime RestUntilUtc { get; set; }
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
        if (Need(runs) is not { } need) return cost;
        var size = (long)Math.Ceiling(Math.Max(need, cost.MemMb * Load(path).At) / 64.0) * 64;
        size = Math.Min(cost.MemMb, Math.Max(size, projectMemMb ?? 0));
        record.AskedMemMb = cost.MemMb;
        record.SizedMemMb = size;
        if (mode != Config.Switch.On || size >= cost.MemMb) return cost;
        // `sizes-kinds`: only the kinds named are booked at their size; every other run is observed, as under "observe"
        if (Config.MachineSizesKinds() is { } kinds && !(record.Labels is { } labels && labels.TryGetValue("kind", out var kind) && kinds.Contains(kind))) return cost;
        static string G(double mb) => (mb / 1024).ToString("0.0", CultureInfo.InvariantCulture) + "G";
        Console.Error.WriteLine($"tman: books {G(size)} of the {G(cost.MemMb)} asked: the same work needs {G(need)} at most" +
            (runs.Any(e => e is { MemClean: true, ActiveCacheMb: not null }) ? "" : $", {AssumedCacheMb} MB of it assumed for file cache"));
        return cost with { MemMb = size };
    }

    /// <summary>The memory the kept clean runs say the work needs, in MB; null while there are too few to say.</summary>
    internal static double? Need(IReadOnlyList<History.Entry> runs)
    {
        var clean = runs.Where(e => e is { MemClean: true, MemNeedMb: > 0 }).ToList();
        if (clean.Count < CleanRuns) return null;
        var caches = clean.Where(e => e.ActiveCacheMb is not null).Select(e => e.ActiveCacheMb!.Value).Order().ToList();
        var cache = caches.Count == 0 ? AssumedCacheMb : Math.Min(MostCacheMb, caches[caches.Count / 2]);
        // a run that was not clean still needed what it held
        return runs.Max(e => e.MemNeedMb ?? 0) * Room + cache;
    }

    /// <summary>Moves a key's size on by one finished run, already filed in its history. Never throws, as the history never does.</summary>
    internal static void Ran(string key, RunRecord r, DateTime now)
    {
        // a run gets a size once its work has enough clean runs, so an unsized one has nothing to move
        if (r is not { SizedMemMb: { } size, AskedMemMb: { } asked, MemNeedMb: { } needed }) return;
        try
        {
            var (runs, path) = History.SizedBy(key);
            // two runs of one work that end together each read, move and write its state: without the lock the later
            // write would undo a cut just given back
            using var held = Lock();
            var s = Load(path);
            Advance(s, asked, size, needed, r.MemClean == true, Need(runs) ?? asked, now);
            Save(path, s);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    internal static void Advance(State s, long asked, long size, long needed, bool clean, double need, DateTime now)
    {
        if (size < asked && needed >= Near * size)
        {
            (s.At, s.Step, s.Runs, s.RestUntilUtc) = (s.Before, s.Step / 2, 0, now + Rest);
            return;
        }
        if (clean) s.Runs++;
        if (s.Runs < CleanRuns || now < s.RestUntilUtc || asked * s.At <= need) return;
        (s.Before, s.At, s.Runs) = (s.At, s.At * (1 - s.Step), 0);
    }

    internal static State Load(string path)
    {
        try
        {
            if (File.Exists(path) && JsonSerializer.Deserialize(File.ReadAllText(path), SizingJson.Default.State) is { } s
                && s is { At: > 0 and <= 1, Before: > 0 and <= 1, Step: > 0 and < 1 }) return s;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
        // new, lost or unreadable: the asked figure, and the clean runs already kept count towards the first cut
        return new State { Runs = CleanRuns };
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
