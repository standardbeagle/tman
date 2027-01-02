using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Tman;

/// <summary>
/// What finished runs of the same work used, and what the next one is predicted to use. The design is
/// README's "Sizing and charging a run". Run records cannot serve as the history, because they are pruned
/// after <c>retain</c> (24h). Each key gets a file in <c>&lt;store&gt;/history/</c> instead: one JSON line per
/// finished run, the last <see cref="Depth"/> kept. A key unused for <see cref="KeyTtl"/> is removed, and at
/// most <see cref="MaxKeys"/> are kept, oldest first out (<see cref="Sweep"/>, at most once an hour).
/// <para>
/// The key comes from labels the caller supplies: the repository (<c>repo</c>), the run's name family
/// (<see cref="FamilyLabel"/>) and the work it runs (<see cref="ShapeLabel"/>), plus this machine's
/// class (its CPU count). fleet-run sets those labels. A run without them is keyed by its bucket, which
/// for an alias is the alias in its project.
/// </para>
/// <para>
/// The change labels (<see cref="ChangeTests"/>, <see cref="ChangeDocs"/>, ...) describe the code
/// change the run tests. They are recorded with the run, and they scale the prediction
/// (<see cref="Predict"/>).
/// </para>
/// </summary>
public static class History
{
    public const string RepoLabel = "repo";
    public const string FamilyLabel = "size.family";
    public const string ShapeLabel = "size.shape";
    /// <summary>
    /// "filtered" for a test run that names its tests (a filter: <c>--filter</c>, <c>FullyQualifiedName~</c>, <c>-k</c>, <c>--grep</c>), "full" for one
    /// that runs them all (fleet-run sets it on test and e2e runs). Its predictions learn only from runs alike (<see cref="FocusOf"/>).
    /// </summary>
    public const string FocusLabel = "size.focus";
    /// <summary>
    /// A word of the project's own, any, for a change after which its work needs less memory. The project sets it on its runs in the same commit
    /// as the change, so a checkout from before does not have it. See <see cref="SinceTheChange"/>.
    /// </summary>
    public const string SinceLabel = "size.since";
    /// <summary>Test projects (or test packages) the change touches.</summary>
    public const string ChangeTests = "chg.tests";
    /// <summary>"1" when the change touches nothing but documentation.</summary>
    public const string ChangeDocs = "chg.docs";
    public const string ChangeFiles = "chg.files";
    public const string ChangeLines = "chg.lines";
    public const string ChangeTestFiles = "chg.testfiles";
    public const string ChangeNewTests = "chg.newtests";

    public const int Depth = 32;
    public const int MaxKeys = 2000;
    /// <summary>Runs with one <see cref="SinceLabel"/> that ended well before those with it alone size the next.</summary>
    public const int SinceRuns = 5;
    public static readonly TimeSpan KeyTtl = TimeSpan.FromDays(30);
    /// <summary>Runs a key needs before its own history predicts; below that, the repository's pooled runs do.</summary>
    public const int MinRuns = 3;
    /// <summary>
    /// Runs of its own a command needs to be sized from them when it has under <see cref="MinRuns"/> and no pool (source "few"). Not one:
    /// replayed over build3's and beagle-ab's histories (2026-12-07 to 20), one past run books 15% of the next ones under what they need,
    /// against 7% at the default that was booked then; two book 10% under, against 13%, with 18% less memory.
    /// </summary>
    public const int FewRuns = 2;
    /// <summary>Headroom over the highest peak and the highest mean cores of so few runs: two say little about the next one.</summary>
    public const double FewHeadroom = 1.25;
    /// <summary>A run its CPU cap slowed for more than this share of its time, in percent, does not say what cores so few runs need.</summary>
    public const double FewThrottledPct = 20;
    /// <summary>
    /// Headroom over the p90 peak: a run that outgrows its booking is slowed by reclaim. 1.25 over the highest peak until
    /// 2026-12-17: build3 then booked 4.9× the core-hours its runs used and ran out of memory with 14 cores idle. 1.25 over the p90 was
    /// played over the fleet's recorded days (2026-12-20, tests/Tman.Replay sim): runs waited 14 to 40% longer than with 1.1 and the
    /// machines were no less full.
    /// </summary>
    public const double MemHeadroom = 1.1;
    public const double FactorMin = 0.5, FactorMax = 2.0;
    /// <summary>A docs-only change runs the same suites faster: compile and test caches stay warm.</summary>
    public const double DocsOnlyTimeFactor = 0.3;

    static readonly TimeSpan SweepEvery = TimeSpan.FromHours(1);

    internal static string Dir => Path.Combine(Store.Root, "history");

    /// <summary>One finished run, as its key's file keeps it.</summary>
    public sealed class Entry
    {
        public string Key { get; set; } = "";
        /// <summary>The run it was filed for, where a run can be filed more than once (a peer CI hold, <see cref="RecordJob"/>); null otherwise.</summary>
        public string? RunId { get; set; }
        public DateTime EndedUtc { get; set; }
        public long PeakMemMb { get; set; }
        /// <summary>
        /// What sizes the next run: the most its processes held, or what the kernel says it could not give back where that is more. What a run writes
        /// to a /tmp in memory is in no process, and the machine has as much less all the same (one that showed 8.3 GB needed 13.9, 2026-12-29).
        /// </summary>
        [JsonIgnore] public long NeededMb => Math.Max(PeakMemMb, MemNeedMb ?? 0);
        public double MeanCores { get; set; }
        public double PeakCores { get; set; }
        public double CpuSeconds { get; set; }
        public double WallSeconds { get; set; }
        /// <summary>The kernel held it at its memory.high, or culled it for memory: its peak is a floor.</summary>
        public bool Held { get; set; }
        public int? Tests { get; set; }
        public bool Docs { get; set; }
        public int? ExitCode { get; set; }
        /// <summary>What it needed and the conditions it ran under, as <see cref="RunRecord"/> has them. Only the need is used (<see cref="NeededMb"/>).</summary>
        public long? MemNeedMb { get; set; }
        public long? ActiveCacheMb { get; set; }
        public long? MemPeakMb { get; set; }
        public double? MemGrowthMbPerMin { get; set; }
        public double? MemStallSeconds { get; set; }
        public double? CpuStallSeconds { get; set; }
        public double? CpuThrottledPct { get; set; }
        public double? PressureSeconds { get; set; }
        public long? MemLimitMb { get; set; }
        public string? ConditionsFrom { get; set; }
        public bool? MemClean { get; set; }
        public bool? CpuClean { get; set; }
        /// <summary>The most it needed in each tenth of its life (<see cref="RunRecord.MemNeedCurve"/>).</summary>
        public long[]? MemNeedCurve { get; set; }
        /// <summary>The mean cores in each tenth of its life (<see cref="RunRecord.CpuCurve"/>); null for a capped run, whose curve is its grant.</summary>
        public double[]? CpuCurve { get; set; }
        /// <summary>What it booked, and what its history predicted when it joined: the prediction's error is measured against these.</summary>
        public long? BookedMemMb { get; set; }
        public long? PredictedMemMb { get; set; }
        public double? PredictedWallSeconds { get; set; }
        public string? PredictedSource { get; set; }
        /// <summary>The command and its arguments reduced to their shape, as filed (<see cref="WorkIdentity.FiledShape"/>); null before it was kept.</summary>
        public string? ArgShape { get; set; }
        /// <summary>A bucket-keyed run's repository (<see cref="WorkIdentity.RepoOf"/>); null for a labelled run, and when none was found.</summary>
        public string? Repo { get; set; }
        /// <summary>True when it ran a filtered part of a suite, false when it ran all of it (<see cref="FocusOf"/>); null when not known (filed before 0.28).</summary>
        public bool? Focused { get; set; }
        /// <summary>Its <see cref="SinceLabel"/>; null without one.</summary>
        public string? Since { get; set; }

        /// <summary>
        /// The cores it was held to, and those it was predicted at, when it was admitted at fewer (<see cref="Admission.CoreCapped"/>); null
        /// otherwise. A run that used its whole grant says only that it needed at least that much: its cores are then read as its prediction.
        /// </summary>
        public double? CappedCores { get; set; }
        public double? CappedFromCores { get; set; }

        /// <summary>The cores this run says the work needs: its mean, or, for a run that used all of a capped grant, what it was predicted at.</summary>
        internal double NeededCores =>
            CappedCores is { } cap && CappedFromCores is { } from && MeanCores >= CapUsedShare * cap ? Math.Max(MeanCores, from) : MeanCores;
    }

    /// <summary>The share of a capped grant a run must use to count as held by it (<see cref="Entry.NeededCores"/>).</summary>
    internal const double CapUsedShare = 0.9;

    /// <summary>
    /// Whether a run runs a filtered part of its tests: its <see cref="FocusLabel"/>, else what its command line says
    /// (<see cref="WorkIdentity.Filtered"/>), else unknown (null). A filtered run and the full suite are one command and one
    /// shape, and pooled into one history a 674 MB focused run was booked 5.2 GB, the p90 of the repository's full suites
    /// (beagle-ab, 2026-12-20). So a prediction learns only from runs alike: a filtered run from filtered runs, any other from
    /// runs not known to be filtered (<see cref="Alike"/>).
    /// </summary>
    public static bool? FocusOf(IReadOnlyDictionary<string, string>? labels, RunRecord? run)
    {
        if (labels is not null && labels.TryGetValue(FocusLabel, out var f))
            return f switch { "filtered" => true, "full" => false, _ => null };
        return run is null ? null : WorkIdentity.Filtered(run.Command, run.Args);
    }

    /// <summary>Off, a prediction pools filtered runs with full ones, as before 0.28. For the replay's comparison.</summary>
    public static bool FocusRule { get; set; } = true;

    /// <summary>Off, a command with too few runs of its own falls straight to its repository's runs of the same program, as before 0.28. For the replay.</summary>
    public static bool StemRule { get; set; } = true;

    /// <summary>
    /// A key's shape cut to its program and first word ("go_vet_./internal/mocks" is "go_vet", and so is "go_vet"): the commands a new one is
    /// most like. Null for a bucket key or a shape of one word.
    /// </summary>
    internal static string? StemOf(string key)
    {
        if (ShapeTextOf(key) is not { } shape) return null;
        var first = shape.IndexOfAny([' ', '_']);
        if (first <= 0) return null;
        var second = shape.IndexOfAny([' ', '_'], first + 1);
        return second > 0 ? shape[..second] : shape;
    }

    static string? ShapeTextOf(string key)
    {
        if (PoolOf(key) is null) return null;
        var p = key.Split('|');
        return p.Length < 4 ? null : string.Join('|', p[2..^1]);
    }

    /// <summary>
    /// The entries a run of this focus learns from: a filtered run from filtered runs, any other from runs not known to be filtered.
    /// With <paramref name="sameShape"/> (the run's own key or shape: the same command), a filtered run with fewer than
    /// <see cref="MinRuns"/> filtered runs also counts the runs whose focus is unknown, the ones filed before 0.28: there an unknown is
    /// most likely this very command run filtered, and leaving it out booked fleet-run's 1 core and 1G for `tman testf` runs of
    /// beagle-term that build before they filter and peak at 3.3G with ~5.6 cores busy (beagle-ab, 2026-12-21). A stem or a pool
    /// stays strict: there an unknown is any other command, and the repository's full suites sized a one-file pytest.
    /// </summary>
    static List<Entry> Alike(List<Entry> entries, bool? focus, bool sameShape = false)
    {
        if (!FocusRule || focus is not { } f) return entries;
        var alike = entries.Where(e => f ? e.Focused == true : e.Focused != true).ToList();
        return f && sameShape && alike.Count < MinRuns ? entries.Where(e => e.Focused != false).ToList() : alike;
    }

    /// <summary>
    /// Of the runs of one command, those a run with this <see cref="SinceLabel"/> learns from: the ones with the same word once
    /// <see cref="SinceRuns"/> of them ended well (a run that failed may have stopped long before its peak), and every one until then. Otherwise the
    /// peaks from before a fix size the work until newer runs have pushed them out. A run without a word is from before the change, or of a project
    /// that names none: it learns from runs without one, or the smaller new ones would size a branch that does not have the fix (<see cref="Predict"/>
    /// says what it does where too few are left).
    /// </summary>
    internal static List<Entry> SinceTheChange(List<Entry> entries, IReadOnlyDictionary<string, string>? labels)
    {
        var since = SinceOf(labels);
        var same = entries.Where(e => e.Since == since).ToList();
        return since is null || same.Count(e => e.ExitCode == 0) >= SinceRuns ? same : entries;
    }

    /// <summary>
    /// The prediction of an unlabelled run from the runs since its <see cref="SinceLabel"/>'s change in every checkout of its repository, under its own
    /// name and of its own focus. A project that gives each task a checkout gives each a key, and none has <see cref="SinceRuns"/> soon: on one runner
    /// (2026-12-29) they all kept booking the 8.5 GB of before for runs that peak at 4.9. By name and not by argument shape: a script that names
    /// what it runs has another shape each time. Null where that does not serve: no word, no name (its key is its program's, which runs unlike work), a
    /// labelled run (its key names no checkout), enough such runs under its own key,
    /// or too few that ended well in all. One name can cover small and large work: what the runs with the word needed in this checkout, and those of this
    /// very command anywhere, stay floors (<see cref="PeakOf"/>), or twenty small selections would size a full suite.
    /// </summary>
    static Prediction? SinceInEveryCheckout(IReadOnlyDictionary<string, string>? labels, string? group, RunRecord? run)
    {
        var key = KeyFor(labels, group);
        if (SinceOf(labels) is not { } word || run?.Name is not { } name || !IsNamed(key, name)) return null;
        var focus = FocusOf(labels, run);
        var here = Alike(KeyRuns(key), focus).Where(e => e.Since == word).ToList();
        if (here.Count(e => e.ExitCode == 0) >= SinceRuns) return null;
        if (!Directory.Exists(Dir) || WorkIdentity.RepoOf(WorkIdentity.ScopeOf(run)) is not { } repo) return null;
        var runs = Alike(ReadGlob(RepoPoolOf(repo) + "-*.jsonl", e => e.Since == word && IsNamed(e.Key, name)), focus);
        if (runs.Count(e => e.ExitCode == 0) < SinceRuns) return null;
        var shape = WorkIdentity.FiledShape(WorkIdentity.ArgShape(run.Command, run.Args, WorkIdentity.ScopeOf(run)));
        var floor = Math.Max(PeakOf(here), PeakOf(runs.Where(e => shape is not null && e.ArgShape == shape).ToList()));
        return From(key, "work", runs, IntLabel(labels, ChangeTests), labels!.TryGetValue(ChangeDocs, out var d) && d == "1",
            floorMb: floor, these: $"{runs.Count} runs named {name} in this repository in any checkout");
    }

    /// <summary>The peak runs of one work say the next will reach: their p90, or the latest one's when that is higher; 0 for none.</summary>
    static long PeakOf(IReadOnlyList<Entry> runs) =>
        runs.Count == 0 ? 0 : Math.Max((long)P90(runs.Select(e => (double)e.NeededMb)), runs.MaxBy(e => e.EndedUtc)!.NeededMb);

    /// <summary>Whether a key is the bucket (<see cref="RunKey.For"/>) of runs named <paramref name="name"/>, in any checkout.</summary>
    static bool IsNamed(string key, string name)
    {
        var bucket = $"bucket|{name}@";
        return key.StartsWith(bucket, StringComparison.Ordinal) && Path.IsPathFullyQualified(key[bucket.Length..]);
    }

    static string? SinceOf(IReadOnlyDictionary<string, string>? labels) =>
        labels is not null && labels.TryGetValue(SinceLabel, out var s) && s.Length > 0 ? s : null;

    /// <summary>A run's predicted cost and where it came from.</summary>
    public sealed class Prediction
    {
        public string Key { get; set; } = "";
        /// <summary>
        /// "key" (this work's own runs), "shape" (the same command under any run name), "work" (an unlabelled run's command and
        /// argument shape in the same repository, under any run name or clone; or a named run's name there, see <see cref="SinceInEveryCheckout"/>), "stem" (the repository's runs of the same program and first
        /// word, for a command of more words: "go vet" for "go vet ./internal/mocks"), "pooled" (the repository's runs of the same program on
        /// this machine class), "few" (this command's own two runs, with no pool; <see cref="Cores"/> is 0 where one of them cannot say them), "job" (a CI job's hold, from that
        /// job's past holds: memory only).
        /// </summary>
        public string Source { get; set; } = "";
        public int Runs { get; set; }
        /// <summary>This change's test projects over the median of the runs learned from (see <see cref="From"/>): reported, and scales nothing.</summary>
        public double Factor { get; set; } = 1;
        public long MemMb { get; set; }
        public double Cores { get; set; }
        public double WallSeconds { get; set; }
        /// <summary>A prediction of duration alone (a CI job's hold on the peer surface: its use is the peer's): <see cref="Cores"/> and <see cref="MemMb"/> say nothing.</summary>
        public bool WallOnly { get; set; }
        /// <summary>
        /// The median duration × the time factor: a run's typical length, which a reservation's ETA
        /// projects admitted runs to end by (0 in a record from before it was kept: unknown).
        /// </summary>
        public double MedianWallSeconds { get; set; }
        public double CpuSeconds { get; set; }
        /// <summary>
        /// For each tenth of a typical run's life, the most memory still to come from there to the end: the p90 over runs of the work
        /// whose curve was recorded, × <see cref="CurveHeadroom"/>, in MB. Null under <see cref="MinRuns"/> such runs (<see cref="Measured.RestPeak"/>).
        /// </summary>
        public long[]? RestPeakMb { get; set; }
        /// <summary>
        /// For each tenth of a typical run's life, the cores it uses: the p90 over uncapped runs of the work whose curve was recorded. Null
        /// under <see cref="MinRuns"/> such runs, and for a pool. A capped run's stretch is read from it (<see cref="Admission.Stretch"/>).
        /// </summary>
        public double[]? CpuCurve { get; set; }
        /// <summary>The p90 of the work's peak cores; 0 for a pool. A capped run without a <see cref="CpuCurve"/> is stretched by it.</summary>
        public double PeakCores { get; set; }
        public string Why { get; set; } = "";
    }

    public static string HostClass => HostClassOverride ?? $"{Host.MachineCpus}c";

    /// <summary>The replay's machine class, which is the recorded machine's rather than the one replaying (tests/Tman.Replay).</summary>
    internal static string? HostClassOverride;

    /// <summary>
    /// Whether the change factor scales a prediction's cores. It does not: a run's mean cores is CPU-seconds over its wall time, and a
    /// change with more test projects runs more tests one after another, so its CPU-seconds and its wall time grow together. On one runner
    /// (2026-12-20) a test gate (p90 mean 3.5 cores, each run's own build included) was booked 4.7 cores at 4 test projects and
    /// 7.1 at 6 for a test phase measured at 0.77 cores. Replayed over two runners' runs (10038, 566 of them with a factor
    /// other than 1), the p90 of used over booked cores of those 566 went from 1.78 to 1.14. On only in a replay of the old rule
    /// (tests/Tman.Replay predict).
    /// </summary>
    internal static bool FactorOnCores;

    /// <summary>
    /// Whether the change factor scales a prediction's duration and core-seconds. It does not: in the same replay it predicted duration
    /// worse than the runs' own p90 did (median |ln(used / predicted)| 1.16 with it, 0.94 without, over the 566; 1.22 against 0.82 over
    /// the 60 gate runs with a factor), since how many test projects a change touches says little about how long its tests run.
    /// A docs-only change keeps its time factor (<see cref="DocsOnlyTimeFactor"/>). On only in a replay of the old rule.
    /// </summary>
    internal static bool FactorOnTime;

    /// <summary>The key <paramref name="labels"/> name; the bucket's when the caller supplied no shape.</summary>
    public static string KeyFor(IReadOnlyDictionary<string, string>? labels, string? group)
    {
        if (labels is not null && labels.TryGetValue(ShapeLabel, out var shape) && shape.Length > 0)
        {
            labels.TryGetValue(RepoLabel, out var repo);
            labels.TryGetValue(FamilyLabel, out var family);
            return $"{repo ?? "-"}|{family ?? "-"}|{shape}|{HostClass}";
        }
        return $"bucket|{group ?? "-"}|{HostClass}";
    }

    /// <summary>The pool a key falls back on: the repository's runs on this machine class; null for a bucket key.</summary>
    static string? PoolOf(string key)
    {
        if (key.StartsWith("bucket|", StringComparison.Ordinal)) return null;
        var repo = key[..key.IndexOf('|')];
        return repo == "-" ? null : repo + "|" + HostClass;
    }

    static string Hash(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s)))[..16].ToLowerInvariant();

    /// <summary>The work a key names in any family: repo|shape|host; null for a bucket key.</summary>
    static string? ShapeOf(string key)
    {
        if (PoolOf(key) is null) return null;
        var p = key.Split('|');
        return p.Length < 4 ? null : $"{p[0]}|{string.Join('|', p[2..^1])}|{p[^1]}";
    }

    /// <summary>
    /// The file of <paramref name="key"/>: its pool's hash, then its shape's, then its own, so the pool and the
    /// shape are each one glob. A bucket key's is its repository's hash (<see cref="RepoPoolOf"/>) and its own, so the repository's
    /// unlabelled runs are one glob too; <c>&lt;key hash&gt;.jsonl</c> without a repository, as every bucket key's was before.
    /// </summary>
    static string FileOf(string key, string? repo = null) =>
        Path.Combine(Dir, PoolOf(key) is { } pool ? $"{Hash(pool)}-{Hash(ShapeOf(key)!)}-{Hash(key)}.jsonl"
            : repo is not null ? $"{RepoPoolOf(repo)}-{Hash(key)}.jsonl" : $"{Hash(key)}.jsonl");

    /// <summary>The file-name prefix of a repository's unlabelled runs on this machine class.</summary>
    static string RepoPoolOf(string repo) => "r" + Hash(repo + "|" + HostClass);

    /// <summary>
    /// The kept runs of <paramref name="key"/>. A bucket key's may be in two files: the one named by its repository, and the
    /// <c>&lt;key hash&gt;.jsonl</c> written before the repository was part of the name (or with none found).
    /// </summary>
    static List<Entry> KeyRuns(string key)
    {
        if (!Directory.Exists(Dir)) return [];
        if (PoolOf(key) is not null) return Read(FileOf(key));
        var files = Directory.EnumerateFiles(Dir, "*" + Hash(key) + ".jsonl").ToList();
        if (files.Count == 1) return Read(files[0]);
        return files.SelectMany(Read).OrderBy(e => e.EndedUtc).TakeLast(Depth).ToList();
    }

    /// <summary>
    /// The kept runs of the work a key names, under any run name: agents name each run their own way, and a size
    /// takes the highest need of all of them. A bucket key's are its own. And where that work's size is kept.
    /// </summary>
    internal static (List<Entry> Runs, string SizePath) SizedBy(string key)
    {
        if (PoolOf(key) is not { } pool) return (KeyRuns(key), Path.ChangeExtension(FileOf(key), ".size"));
        var stem = $"{Hash(pool)}-{Hash(ShapeOf(key)!)}";
        return (Directory.Exists(Dir) ? ReadGlob(stem + "-*.jsonl") : [], Path.Combine(Dir, stem + ".size"));
    }

    static List<Entry> ReadGlob(string pattern, Func<Entry, bool>? keep = null) =>
        Directory.EnumerateFiles(Dir, pattern).SelectMany(Read).Where(keep ?? (_ => true))
            .OrderByDescending(e => e.EndedUtc).Take(Depth * 4).ToList();

    /// <summary>
    /// The program a key's shape runs: the shape's first word (fleet-run sends the shape with its spaces as
    /// <c>_</c>, so "dotnet test" arrives as "dotnet_test" and its program is "dotnet"). Null for a bucket key.
    /// A program whose own name holds an underscore is cut there too ("run_tests.sh" is "run"); the pool
    /// that serves is then a little wider, never another command's.
    /// </summary>
    internal static string? ProgramOf(string key)
    {
        if (PoolOf(key) is null) return null;
        var p = key.Split('|');
        if (p.Length < 4) return null;
        var shape = string.Join('|', p[2..^1]);
        var cut = shape.IndexOfAny([' ', '_']);
        return cut > 0 ? shape[..cut] : shape;
    }

    /// <summary>
    /// Files <paramref name="r"/> under its key, once it has finished in a way that says what the work
    /// uses: exited (with any status), or culled by a limit, whose peak is then a floor. A killed run
    /// stopped short, and a nested run is its parent's work, so neither is recorded. Never throws: a
    /// history that cannot be written loses one sample, never the run.
    /// </summary>
    public static void Record(RunRecord r)
    {
        if (r.ParentId is not null || r.Hold) return;
        if (r.State is not (RunState.Exited or RunState.Culled)) return;
        // what it takes to do the work: the time it stood still or waited for its room is this machine's shortage, not the work's length
        var wall = (r.WallSeconds ?? 0) - (r.RoomWaitedSeconds ?? 0);
        if (wall <= 0 || r.PeakMemMb <= 0) return;
        var key = KeyFor(r.Labels, r.Group);
        var scope = WorkIdentity.ScopeOf(r);
        var entry = new Entry
        {
            Key = key,
            EndedUtc = r.HeartbeatUtc,
            PeakMemMb = r.PeakMemMb,
            MeanCores = Math.Round(r.CpuSeconds > 0 ? r.CpuSeconds / wall : r.PeakCores, 2),
            PeakCores = r.PeakCores,
            CpuSeconds = Math.Round(r.CpuSeconds, 1),
            WallSeconds = Math.Round(wall, 1),
            Held = r.State == RunState.Culled || (r.MemHighEvents ?? 0) > 0,
            Tests = IntLabel(r.Labels, ChangeTests),
            Docs = r.Labels is not null && r.Labels.TryGetValue(ChangeDocs, out var d) && d == "1",
            ExitCode = r.ExitCode,
            MemNeedMb = r.MemNeedMb,
            ActiveCacheMb = r.ActiveCacheMb,
            MemPeakMb = r.MemPeakMb,
            MemGrowthMbPerMin = r.MemGrowthMbPerMin,
            MemStallSeconds = r.MemStallSeconds,
            CpuStallSeconds = r.CpuStallSeconds,
            // a cap outside the run's own cgroup is read as seconds alone
            CpuThrottledPct = r.CpuThrottledPct ?? (r.ThrottledSeconds is { } held ? Math.Round(100 * held / wall, 1) : null),
            PressureSeconds = r.PressureSeconds,
            MemLimitMb = r.MemLimitMb,
            ConditionsFrom = r.ConditionsFrom,
            MemClean = r.MemClean,
            CpuClean = r.CpuClean,
            MemNeedCurve = r.MemNeedCurve,
            // a capped run's curve is its quota, not what the work would take: it would make every stretch 1 (design §7 A4)
            CpuCurve = r.CappedFromCores is null ? r.CpuCurve : null,
            BookedMemMb = r.AdmittedMemMb,
            PredictedMemMb = r.Prediction?.MemMb,
            PredictedWallSeconds = r.Prediction?.WallSeconds,
            PredictedSource = r.Prediction?.Source,
            ArgShape = WorkIdentity.FiledShape(WorkIdentity.ArgShape(r.Command, r.Args, scope)),
            Repo = PoolOf(key) is null ? WorkIdentity.RepoOf(scope) : null,
            Focused = FocusOf(r.Labels, r),
            Since = SinceOf(r.Labels),
            CappedCores = r.CappedFromCores is null ? null : r.AdmittedCores,
            CappedFromCores = r.CappedFromCores,
        };
        try { Append(entry); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return; }
        Sizing.Ran(key, r);
    }

    /// <summary>Over the p90 peak of a job's past holds: their peaks are read every few seconds, not kept by the kernel.</summary>
    internal const double JobHeadroom = 1.25;

    /// <summary>
    /// The key a CI job's holds are filed under: its repository, workflow and job, on any runner (`agent` is "ci:runner:repository:workflow/job").
    /// Null for any other hold: one container's or agent's hold says nothing of the next. A hold whose job runs on the peer surface
    /// (<see cref="Capacity.RunsOnPeer"/>) has a key of its own, <c>|peer</c>: what this surface measures of it is its owner's tree here, not the
    /// job's use, which is in the peer's figures, so only its wall time is filed (<see cref="RecordJob"/>), and the two never stand in for
    /// each other.
    /// </summary>
    static string? JobKey(RunRecord r) =>
        r.Hold && r.Labels is { } l && l.TryGetValue("kind", out var kind) && kind == "ci" && l.TryGetValue("agent", out var agent)
        && agent.Split(':', 3) is ["ci", _, var job] ? $"bucket|ci:{job}|{HostClass}" + (Capacity.RunsOnPeer(r) ? "|peer" : "") : null;

    /// <summary>Files what an ended CI job's hold was measured to use. Never throws: it loses one sample.</summary>
    internal static void RecordJob(RunRecord r)
    {
        if (JobKey(r) is not { } key || r.AdmittedUtc is not { } at) return;
        // a peer job's wall time is real; its use is not measured here, so none is filed (JobKey)
        var wallOnly = Capacity.RunsOnPeer(r);
        if (!wallOnly && r.PeakMemMb <= 0) return;
        var wall = Math.Round((r.HeartbeatUtc - at).TotalSeconds, 1);
        // a peer job's hold ends by its job-completed hook's release; one that ended any other way (its owner gone, killed) did not last
        // its job, and each such end would pull the job's p90 down, the side that lets a hold pass a waiter it then holds back. Its record
        // is saved again by a release that reports figures, and the store files a finished peer hold on every save: once per run (Append)
        if (wallOnly && (wall <= 0 || !r.Released)) return;
        try
        {
            Append(new Entry
            {
                Key = key, RunId = wallOnly ? r.Id : null, EndedUtc = r.HeartbeatUtc, PeakMemMb = wallOnly ? 0 : r.PeakMemMb, PeakCores = wallOnly ? 0 : r.PeakCores,
                CpuSeconds = wallOnly ? 0 : Math.Round(r.CpuSeconds, 1), WallSeconds = wall, BookedMemMb = r.AdmittedMemMb,
            });
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>
    /// What a CI job's hold will need, from that job's past holds: their p90 peak × <see cref="JobHeadroom"/>, and never under a quarter of
    /// its booking, since a job's containers are dockerd's and its tree does not show them. It changes no booking: measured admission
    /// reads it. On build3 (2026-12-17..20) the jobs' bookings were twice this, and 32 of 933 holds went over it, by 839 MB at most.
    /// </summary>
    internal static Prediction? PredictJob(RunRecord r, long bookedMb)
    {
        if (JobKey(r) is not { } key) return null;
        var runs = KeyRuns(key);
        if (runs.Count < MinRuns) return null;
        // a peer job: its wall time only, so a hold waiting behind it can be projected to start and a short one can pass a waiter
        // safely (Admission.BackfillEndsFirst, Projected); no memory or cores, which measured admission would read as the job's use here
        if (Capacity.RunsOnPeer(r))
        {
            var peerWalls = runs.Where(e => e.WallSeconds > 0).Select(e => e.WallSeconds).ToList();
            if (peerWalls.Count < MinRuns) return null;
            return new Prediction { Key = key, Source = "job", Runs = peerWalls.Count, WallOnly = true, WallSeconds = Math.Round(P90(peerWalls)),
                MedianWallSeconds = Math.Round(Median(peerWalls)),
                Why = $"p90 wall time of {peerWalls.Count} runs of this CI job on the peer surface (its use is the peer's, not measured here)" };
        }
        // a hold whose caller sized it from its own history (`size.learned=1`, the CI hooks' hold-size.py) is taken at its booking: a
        // second learner under the first would cut what the first already learned. Its job's durations still project its end
        var learned = SizeLearned(r);
        var memMb = learned ? bookedMb : Math.Max((long)Math.Ceiling(P90(runs.Select(e => (double)e.PeakMemMb)) * JobHeadroom), bookedMb / 4);
        // how long the job has lasted, so that a run waiting behind its hold can be projected to start (Admission.ProjectedEnd)
        var walls = runs.Where(e => e.WallSeconds > 0).Select(e => e.WallSeconds).ToList();
        return new Prediction { Key = key, Source = "job", Runs = runs.Count, MemMb = memMb,
            WallSeconds = walls.Count > 0 ? Math.Round(P90(walls)) : 0, MedianWallSeconds = walls.Count > 0 ? Math.Round(Median(walls)) : 0,
            Why = learned ? $"its booking: its caller learned its size ({SizeLearnedLabel}=1); duration from {runs.Count} runs of this CI job"
                : $"p90 peak of {runs.Count} runs of this CI job × {JobHeadroom.ToString(CultureInfo.InvariantCulture)}" };
    }

    /// <summary>The label a hold's caller sets when it sized the hold from what the same work used before (the CI hooks' hold-size.py).</summary>
    public const string SizeLearnedLabel = "size.learned";

    /// <summary>True when <paramref name="r"/>'s caller says it learned its size (<see cref="SizeLearnedLabel"/>=1).</summary>
    internal static bool SizeLearned(RunRecord r) => r.Labels is { } l && l.TryGetValue(SizeLearnedLabel, out var v) && v == "1";

    /// <summary>
    /// The lock a key's file is read, added to and replaced under: without it two runs of the same work that ended together
    /// both read the file, and the second rename dropped the first run's line, its peak with it. One for every key; each
    /// holder reads and writes one small file.
    /// </summary>
    static string LockPath => Path.Combine(Retention.RunsDir, "history.lock");

    /// <summary>An append takes milliseconds; a run that ends does not wait longer than this for one that is stuck.</summary>
    static readonly TimeSpan LockWait = Store.RecordLockWait;

    /// <summary>Test seam, of the test's own flow only: runs once the key's file is read and before it is replaced.</summary>
    internal static readonly AsyncLocal<Action?> ReadForTest = new();

    /// <summary>True when an append is under way, so another has to wait for it. For <see cref="ReadForTest"/>.</summary>
    internal static bool Appending
    {
        get { using var held = Store.TryClaimLock(LockPath); return held is null; }
    }

    /// <summary>Adds <paramref name="entry"/> to its key's file, unless it names a run (<see cref="Entry.RunId"/>) the key has already.</summary>
    /// <exception cref="IOException">The sample is not filed: the file cannot be written, or the lock stayed held.</exception>
    internal static void Append(Entry entry)
    {
        Directory.CreateDirectory(Dir);
        Directory.CreateDirectory(Retention.RunsDir);
        using var held = Retention.ClaimLock(LockPath, LockWait) ?? throw new IOException("the run history is being written by another tman");
        if (entry.RunId is { } once && KeyRuns(entry.Key).Any(e => e.RunId == once)) return;
        var file = FileOf(entry.Key, entry.Repo);
        var lines = File.Exists(file) ? File.ReadAllLines(file).Where(l => l.Length > 0).ToList() : [];
        // a bucket key's runs from before its file was named by its repository move into it, so the repository's glob finds them
        var legacy = FileOf(entry.Key);
        if (legacy != file && File.Exists(legacy))
        {
            try { lines.InsertRange(0, File.ReadAllLines(legacy).Where(l => l.Length > 0)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { legacy = file; }
        }
        else legacy = file;
        ReadForTest.Value?.Invoke();
        lines.Add(JsonSerializer.Serialize(entry, HistoryJson.Default.Entry));
        if (lines.Count > Depth) lines = lines[^Depth..];
        var tmp = file + "." + Environment.ProcessId + ".tmp";
        File.WriteAllLines(tmp, lines);
        File.Move(tmp, file, overwrite: true);
        if (legacy != file)
            try { File.Delete(legacy); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    static List<Entry> Read(string file)
    {
        var entries = new List<Entry>();
        try
        {
            foreach (var line in File.ReadLines(file))
            {
                if (line.Length == 0) continue;
                try { if (JsonSerializer.Deserialize(line, HistoryJson.Default.Entry) is { } e) entries.Add(e); }
                catch (JsonException) { }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return entries;
    }

    /// <summary>
    /// What a run under <paramref name="labels"/> is predicted to use, or null when neither its key nor
    /// its pool has <see cref="MinRuns"/> runs. The figures:
    /// <list type="bullet">
    ///   <item>memory: the p90 peak, or the latest run's peak when that is higher, × <see cref="MemHeadroom"/>, rounded up to 256 MB.
    ///     Under 10 runs the p90 is the highest peak. The change factor does not scale it: more test projects run longer, not larger.
    ///     On build3's records (2026-12-07..20) runs with factor 2 peaked at a median 0.74 of their past p90, runs with factor 1 at 0.82;
    ///     the factor booked 55 GB-hours for work that peaked at 25.</item>
    ///   <item>cores: the p90 of each run's mean cores, capped at the highest peak. The change factor does not scale them either
    ///     (<see cref="FactorOnCores"/>).</item>
    ///   <item>duration and core-seconds: the p90, × <see cref="DocsOnlyTimeFactor"/> for a docs-only change; the change factor does not
    ///     scale them (<see cref="FactorOnTime"/>). These are for placement and ETA, not admission.</item>
    /// </list>
    /// The change factor is this change's test projects (<see cref="ChangeTests"/>) over the median of
    /// the runs learned from, bounded to [<see cref="FactorMin"/>, <see cref="FactorMax"/>]. It is 1 when
    /// either side is unknown, and 1 for a docs-only change. It is reported (<see cref="Prediction.Factor"/>) and scales nothing.
    /// </summary>
    /// <param name="run">
    /// The run, when there is one: an unlabelled run with too few runs of its bucket falls back on the runs of its repository
    /// (<see cref="WorkIdentity.RepoOf"/>) with the same command and argument shape, then on that repository's runs of the same
    /// program, as a labelled run falls back on its shape and its pool.
    /// </param>
    public static Prediction? Predict(IReadOnlyDictionary<string, string>? labels, string? group, RunRecord? run = null)
    {
        if (SinceInEveryCheckout(labels, group, run) is { } since) return since;
        var (passedOver, needed) = (false, 0L);
        var p = PredictFrom(labels, group, run, runs =>
        {
            var same = SinceTheChange(runs, labels);
            if (SinceOf(labels) is null && same.Count < runs.Count)
            {
                passedOver = true;
                needed = Math.Max(needed, same.Select(e => e.NeededMb).DefaultIfEmpty().Max());
            }
            return same;
        });
        if (!passedOver || p is { Source: "key" or "shape" or "work" }) return p;
        // a checkout from before the change, with under MinRuns of its own kind left: the runs since are smaller, but they are of this command, and
        // say more than other commands or none do. Where that is less than its own kind needed, the higher of the two answers stands
        var every = PredictFrom(labels, group, run, runs => runs);
        return every is null || p is not null && every.MemMb < needed * MemHeadroom && p.MemMb > every.MemMb ? p : every;
    }

    /// <param name="learnFrom">Of the runs of this command, the ones to learn from.</param>
    static Prediction? PredictFrom(IReadOnlyDictionary<string, string>? labels, string? group, RunRecord? run, Func<List<Entry>, List<Entry>> learnFrom)
    {
        var key = KeyFor(labels, group);
        var focus = FocusOf(labels, run);
        List<Entry> Same(List<Entry> runs) => learnFrom(Alike(runs, focus, sameShape: true));
        var entries = Same(KeyRuns(key));
        var source = "key";
        List<Entry> own = [];
        string? program = null;
        // too few runs of this key: the same work under any run name (an agent names each run its own way,
        // and `./test` is the same suite whoever runs it), then the repository's runs of any work
        if (entries.Count < MinRuns)
        {
            if (!Directory.Exists(Dir)) return null;
            if (PoolOf(key) is { } pool)
            {
                entries = Same(ReadGlob($"{Hash(pool)}-{Hash(ShapeOf(key)!)}-*.jsonl"));
                source = "shape";
                // a command new to this machine: the repository's runs of the same program and first word ("go vet" for
                // "go vet ./internal/mocks"), before all of its runs of that program (build3/beagle-ab, 2026-12-17..20: a new run name
                // that fell to the pool left a median 2.7 GB of its booking unused, one that found its shape 1.5 GB)
                if (entries.Count < MinRuns && StemRule && StemOf(key) is { } stem && stem != ShapeTextOf(key))
                {
                    var alike = Alike(ReadGlob(Hash(pool) + "-*.jsonl", e => StemOf(e.Key) == stem), focus);
                    if (alike.Count >= MinRuns) (own, entries, source, program) = (entries, alike, "stem", stem);
                }
                if (entries.Count < MinRuns)
                {
                    // the repository's runs of the same program only: a pool across commands sized `echo hi` by
                    // the repository's test suites (7.8G on beagle-ab, 2026-12-07), and a lint by its release tier
                    own = entries;
                    program = ProgramOf(key);
                    entries = Alike(ReadGlob(Hash(pool) + "-*.jsonl", e => ProgramOf(e.Key) == program), focus);
                    source = "pooled";
                }
            }
            else
            {
                // a bucket key is new whenever its name or its clone is: hardset gives every attempt both, so its keys never reached
                // MinRuns and every run booked the queue's default (1 core, 1G) while using up to 6.8 cores (build3, 2026-12-19)
                if (run is null || WorkIdentity.RepoOf(WorkIdentity.ScopeOf(run)) is not { } repo) return null;
                var shape = WorkIdentity.ArgShape(run.Command, run.Args, WorkIdentity.ScopeOf(run));
                program = WorkIdentity.ProgramOf(shape);
                var filed = WorkIdentity.FiledShape(shape);
                var programs = ReadGlob(RepoPoolOf(repo) + "-*.jsonl", e => e.ArgShape is { } s && WorkIdentity.ProgramOf(s) == program);
                var mine = Alike(programs, focus);
                own = entries;
                entries = Same(programs.Where(e => e.ArgShape == filed).ToList());
                source = "work";
                if (entries.Count < MinRuns)
                {
                    own = [.. own, .. entries];
                    entries = mine;
                    source = "pooled";
                }
            }
            if (entries.Count < MinRuns) return FromFew(key, own);
        }
        return From(key, source, entries, IntLabel(labels, ChangeTests),
            labels is not null && labels.TryGetValue(ChangeDocs, out var d) && d == "1", own, program);
    }

    /// <summary>
    /// A command with nothing to predict it but its own runs, when there are <see cref="FewRuns"/>: their highest peak ×
    /// <see cref="FewHeadroom"/>, never the median, so it is not booked under what it has needed. Cores likewise, their highest
    /// mean × the same, but only where every run says what it needed: one its CPU cap slowed (<see cref="FewThrottledPct"/>), or whose cores were
    /// not measured (no CPU-seconds, or no <see cref="Entry.CpuClean"/> either way), leaves them 0, as without a prediction. The verdict
    /// "not clean" alone does not, as it falls from a twentieth of the time on: how much is the share above.
    /// Model: tests/Statewalk/models/few-cores.kdl.
    /// </summary>
    static Prediction? FromFew(string key, IReadOnlyList<Entry> own)
    {
        // the bucket's runs and the same work's in this repository can be the same lines, read twice
        var runs = own.DistinctBy(e => (e.EndedUtc, e.PeakMemMb, e.WallSeconds)).ToList();
        if (runs.Count < FewRuns || runs.Max(e => e.NeededMb) is not (> 0 and var peak)) return null;
        var memMb = (long)Math.Ceiling(peak * FewHeadroom / 256.0) * 256;
        var says = runs.All(e => e is { CpuSeconds: > 0, CpuClean: not null } && !(e.CpuThrottledPct > FewThrottledPct));
        var mean = runs.Max(e => e.NeededCores);
        // rounded up: a caller books whole cores from it, and just over two are three. A mean that reads 0 is work that waits, and not none: 0 would say
        // that nothing is known, and book it the default
        var cores = says ? Math.Max(0.01, Math.Ceiling(mean * FewHeadroom * 100 - 1e-6) / 100) : 0;
        var wall = runs.Max(e => e.WallSeconds);
        var g = (long mb) => (mb / 1024.0).ToString("0.0", CultureInfo.InvariantCulture) + "G";
        var n = (double v) => v.ToString("0.0#", CultureInfo.InvariantCulture);
        return new Prediction
        {
            Key = key, Source = "few", Runs = runs.Count, MemMb = memMb, Cores = cores, WallSeconds = Math.Round(wall),
            MedianWallSeconds = Math.Round(Median(runs.Select(e => e.WallSeconds).ToList())), CpuSeconds = Math.Round(runs.Max(e => e.CpuSeconds)),
            Why = $"{g(memMb)}: highest peak {g(peak)} of this command's {runs.Count} runs × {FewHeadroom.ToString(CultureInfo.InvariantCulture)} (under {MinRuns}, and nothing like it here to pool); "
                + (says ? $"{n(cores)} cores (highest mean {n(mean)} × {n(FewHeadroom)}); " : "no cores: a run was slowed by its CPU cap, or its cores were not measured; ")
                + $"~{Canon.Duration(TimeSpan.FromSeconds(wall))}{(runs.Any(e => e.Held) ? "; one or more were held at their memory limit, so that peak is a floor" : "")}",
        };
    }

    /// <param name="own">
    /// For a pooled prediction, the one or two runs of this command there are. The pool's memory is its p90
    /// peak, not its highest: the repository's biggest suite would otherwise size its lint. But this command's
    /// own peaks, however few, are a floor under it (bifrost's release tier peaked at 13G in a pool whose p90
    /// is 5G).
    /// </param>
    /// <param name="program">The program a pooled prediction pooled; the key's when null.</param>
    /// <param name="floorMb">What runs closer to this one than all <paramref name="entries"/> needed; the prediction is not under it.</param>
    /// <param name="these">What <paramref name="entries"/> are, where <paramref name="source"/> does not say it.</param>
    internal static Prediction From(string key, string source, IReadOnlyList<Entry> entries, int? tests, bool docs,
        IReadOnlyList<Entry>? own = null, string? program = null, long floorMb = 0, string? these = null)
    {
        // the stem's runs are other commands too: like a pool's, their change factor and rest of peak say nothing of this one
        var pooled = source is "pooled" or "stem";
        // the change factor scales this work by how much of it the change touches, against the same work's
        // own runs. A pool is other commands: its median says nothing about this one, and scaling a pool's
        // peak by it doubled a 6G p90 to the 12.8G head that blocked build3's queue (2026-12-07)
        var known = pooled ? [] : entries.Where(e => e.Tests is not null).Select(e => (double)e.Tests!.Value).ToList();
        var median = known.Count > 0 ? Median(known) : (double?)null;
        var factor = !docs && tests is { } t && median is > 0 ? Math.Clamp(t / median.Value, FactorMin, FactorMax) : 1.0;
        var timeFactor = docs ? DocsOnlyTimeFactor : FactorOnTime ? factor : 1;

        // the p90 peak, not the highest: one outlier run no longer sizes every run after it. A pool is floored
        // by this command's own few peaks; a key or shape by its latest run's, so a run that has just grown
        // is never booked under what it last needed
        var ownPeak = own is { Count: > 0 } ? own.Max(e => e.NeededMb) : 0;
        var p90Peak = (long)P90(entries.Select(e => (double)e.NeededMb));
        var latestPeak = pooled ? 0 : entries.OrderBy(e => e.EndedUtc).Last().NeededMb;
        var peak = Math.Max(floorMb, Math.Max(p90Peak, pooled ? ownPeak : latestPeak));
        var memMb = (long)Math.Ceiling(peak * MemHeadroom / 256.0) * 256;
        var peakCores = entries.Max(e => e.PeakCores);
        // the change factor never scales cores: more test projects make a run longer, not wider (FactorOnCores); a run held
        // to a capped grant it used up is a floor, not a measure: it is read at what it was predicted at, or capping would
        // lower the next prediction to the grant, and the one after to its grant
        var cores = Math.Round(Math.Min(P90(entries.Select(e => e.NeededCores)) * (FactorOnCores ? factor : 1),
            peakCores > 0 ? Math.Max(peakCores, entries.Max(e => e.NeededCores)) : double.MaxValue), 1);
        var wall = Math.Round(P90(entries.Select(e => e.WallSeconds)) * timeFactor);
        var walls = entries.Select(e => e.WallSeconds).Where(v => v > 0).ToList();
        var medianWall = walls.Count > 0 ? Math.Round(Median(walls) * timeFactor) : 0;
        var cpu = Math.Round(P90(entries.Select(e => e.CpuSeconds)) * timeFactor);

        var g = (long mb) => (mb / 1024.0).ToString("0.0", CultureInfo.InvariantCulture) + "G";
        var held = (pooled ? own ?? [] : entries).Any(e => e.Held) ? "; one or more were held at their memory limit, so that peak is a floor" : "";
        var change = docs ? $"docs-only change, time × {DocsOnlyTimeFactor:0.0#}"
            : tests is { } tt && median is > 0
                ? FactorOnTime || FactorOnCores ? $"change × {factor:0.0#} ({tt} test projects vs median {median:0.#})" : $"{tt} test projects vs median {median:0.#}, which scales nothing"
            : "change × 1.0";
        var from = these ?? source switch
        {
            "key" => $"{entries.Count} runs of this work",
            "shape" => $"{entries.Count} runs of this command under any run name",
            "work" => $"{entries.Count} runs of this command in this repository under any run name or clone",
            "stem" => $"{entries.Count} runs of the repository's `{(program ?? "").Replace('_', ' ')}` commands (this command has under {MinRuns})",
            _ => $"{entries.Count} pooled runs of the repository's {program ?? ProgramOf(key)} commands (this command has under {MinRuns})",
        };
        if (!pooled && entries[0].Since is { } word && entries.All(e => e.Since == word)) from += $" since \"{word}\"";
        var peakIs = pooled && ownPeak > p90Peak ? $"highest peak {g(peak)} of this command's {own!.Count} runs (over the p90 of {from})"
            : floorMb > Math.Max(p90Peak, latestPeak) ? $"peak {g(peak)} of runs in this checkout or of this very command (over the p90 peak {g(p90Peak)} of {from})"
            : !pooled && latestPeak > p90Peak ? $"latest run's peak {g(peak)} (over the p90 peak {g(p90Peak)} of {from})"
            : $"p90 peak {g(peak)} of {from}";
        var why = $"{g(memMb)}: {peakIs} × {MemHeadroom}; " +
                  $"{cores:0.0} cores (p90 mean); ~{Canon.Duration(TimeSpan.FromSeconds(wall))}; {change}{held}";
        return new Prediction
        {
            Key = key, Source = source, Runs = entries.Count, Factor = Math.Round(factor, 2),
            MemMb = memMb, Cores = cores, WallSeconds = wall, MedianWallSeconds = medianWall, CpuSeconds = cpu, Why = why,
            RestPeakMb = pooled ? null : RestPeak(entries),
            CpuCurve = pooled ? null : CpuCurveOf(entries),
            PeakCores = pooled ? 0 : Math.Round(P90(entries.Select(e => e.PeakCores)), 1),
        };
    }

    /// <summary>How the predictions of one set of runs compared with what they used.</summary>
    public sealed record ErrorStats(int Runs, double MemRatioP50, double MemRatioP90, double UnderShare, double WallRatioP50, double WallRatioP90,
        long BookedMb, long PredictedMb, long UsedMb);

    /// <summary>One key's errors, for the keys worth a look.</summary>
    public sealed record KeyErrors(string Key, ErrorStats Stats);

    /// <summary>
    /// The prediction error of every run filed since <paramref name="since"/> that carried a prediction: its peak over the memory predicted
    /// (under 1 is room booked and not used, over 1 a run that outgrew it), and its duration over the duration predicted. Overall, by
    /// prediction source, and the keys furthest off. Reads every key file, so it is for a report, not an admission.
    /// </summary>
    public static (ErrorStats? All, Dictionary<string, ErrorStats> BySource, List<KeyErrors> Worst) Errors(DateTime since, int worst = 10)
    {
        var all = new List<Entry>();
        if (Directory.Exists(Dir))
            foreach (var f in Directory.EnumerateFiles(Dir, "*.jsonl"))
                all.AddRange(Read(f).Where(e => e.EndedUtc >= since && e.PredictedMemMb is > 0));
        var bySource = all.GroupBy(e => e.PredictedSource ?? "?").ToDictionary(g => g.Key, g => StatsOf(g.ToList())!, StringComparer.Ordinal);
        var keys = all.GroupBy(e => e.Key).Where(g => g.Count() >= 2).Select(g => new KeyErrors(g.Key, StatsOf(g.ToList())!))
            // furthest from 1 either way: a key booked at five times its use, or one that outgrows what it is given
            .OrderByDescending(k => Math.Abs(Math.Log(Math.Max(0.01, k.Stats.MemRatioP50)))).Take(worst).ToList();
        return (StatsOf(all), bySource, keys);
    }

    static ErrorStats? StatsOf(List<Entry> entries)
    {
        if (entries.Count == 0) return null;
        var mem = entries.Select(e => (double)e.PeakMemMb / e.PredictedMemMb!.Value).ToList();
        var wall = entries.Where(e => e.PredictedWallSeconds is > 0).Select(e => e.WallSeconds / e.PredictedWallSeconds!.Value).ToList();
        double Pct(List<double> v, double p)
        {
            if (v.Count == 0) return 0;
            var o = v.OrderBy(x => x).ToList();
            return Math.Round(o[Math.Clamp((int)Math.Ceiling(p * o.Count) - 1, 0, o.Count - 1)], 3);
        }
        return new ErrorStats(entries.Count, Pct(mem, 0.5), Pct(mem, 0.9), Math.Round(mem.Count(m => m > 1) / (double)mem.Count, 3),
            Pct(wall, 0.5), Pct(wall, 0.9), entries.Sum(e => e.BookedMemMb ?? 0), entries.Sum(e => e.PredictedMemMb ?? 0), entries.Sum(e => e.PeakMemMb));
    }

    /// <summary>Over the memory curve's p90, as over the peak's: a run that needs a little more than the last ones is not starved.</summary>
    public const double CurveHeadroom = 1.1;

    /// <summary>
    /// The p90, at each tenth of a run's life, of the most a run of this work still needed from there on (<see cref="Prediction.RestPeakMb"/>).
    /// A curve is of memory the kernel cannot drop; null with under <see cref="MinRuns"/> curves.
    /// </summary>
    internal static long[]? RestPeak(IReadOnlyList<Entry> entries)
    {
        var curves = entries.Select(e => e.MemNeedCurve).Where(c => c is { Length: RunSampler.CurveTenths }).Select(c => c!).ToList();
        if (curves.Count < MinRuns) return null;
        var rest = new long[RunSampler.CurveTenths];
        for (var d = 0; d < rest.Length; d++)
        {
            var at = d;
            var p90 = P90(curves.Select(c => (double)c.Skip(at).Max()));
            rest[d] = (long)Math.Ceiling(p90 * CurveHeadroom);
        }
        return rest;
    }

    /// <summary>The p90, at each tenth of a run's life, of the mean cores uncapped runs of this work used (<see cref="Prediction.CpuCurve"/>).</summary>
    internal static double[]? CpuCurveOf(IReadOnlyList<Entry> entries)
    {
        var curves = entries.Select(e => e.CpuCurve).Where(c => c is { Length: RunSampler.CurveTenths }).Select(c => c!).ToList();
        if (curves.Count < MinRuns) return null;
        var curve = new double[RunSampler.CurveTenths];
        for (var d = 0; d < curve.Length; d++)
        {
            var at = d;
            curve[d] = Math.Round(P90(curves.Select(c => c[at])), 2);
        }
        return curve;
    }

    static int? IntLabel(IReadOnlyDictionary<string, string>? labels, string key) =>
        labels is not null && labels.TryGetValue(key, out var v) && int.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : null;

    static double Median(List<double> values)
    {
        var s = values.OrderBy(v => v).ToList();
        return s.Count % 2 == 1 ? s[s.Count / 2] : (s[s.Count / 2 - 1] + s[s.Count / 2]) / 2;
    }

    /// <summary>Nearest-rank 90th percentile; 0 for no values.</summary>
    static double P90(IEnumerable<double> values)
    {
        var s = values.Where(v => v > 0).OrderBy(v => v).ToList();
        if (s.Count == 0) return 0;
        return s[Math.Clamp((int)Math.Ceiling(0.9 * s.Count) - 1, 0, s.Count - 1)];
    }

    /// <summary>
    /// Keeps the key files to <paramref name="cap"/> bytes, the most recently written first: once the newest
    /// files fill it, every older one goes. The count and age bounds (<see cref="Sweep"/>) hold it near
    /// 16 MB already; this is the bound that holds whatever a line grows to. Returns what went.
    /// </summary>
    internal static (int Files, long Bytes) CapBytes(long cap)
    {
        if (!Directory.Exists(Dir)) return (0, 0);
        var files = Directory.EnumerateFiles(Dir, "*.jsonl").Select(f => new FileInfo(f))
            .OrderByDescending(f => f.LastWriteTimeUtc).ToList();
        long kept = 0;
        var full = false;
        var (removed, freed) = (0, 0L);
        foreach (var f in files)
        {
            if (!full && kept + f.Length <= cap) { kept += f.Length; continue; }
            full = true;
            try
            {
                var bytes = f.Length;
                f.Delete();
                removed++;
                freed += bytes;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return (removed, freed);
    }

    /// <summary>
    /// Removes key files unused for <see cref="KeyTtl"/>, then the oldest past <see cref="MaxKeys"/>, at most
    /// once per <see cref="SweepEvery"/> (a marker file's mtime says when it last ran). Returns how many went.
    /// </summary>
    public static int Sweep(DateTime? now = null, bool force = false)
    {
        var at = now ?? DateTime.UtcNow;
        if (!Directory.Exists(Dir)) return 0;
        var marker = Path.Combine(Dir, ".swept");
        try
        {
            if (!force && File.Exists(marker) && at - File.GetLastWriteTimeUtc(marker) < SweepEvery) return 0;
            File.WriteAllText(marker, "");
            File.SetLastWriteTimeUtc(marker, at);
            var files = Directory.EnumerateFiles(Dir, "*.jsonl").Select(f => new FileInfo(f))
                .OrderByDescending(f => f.LastWriteTimeUtc).ToList();
            var removed = 0;
            for (var i = 0; i < files.Count; i++)
            {
                if (i < MaxKeys && at - files[i].LastWriteTimeUtc < KeyTtl) continue;
                try { files[i].Delete(); removed++; }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
            // a size outlives the runs it was learned from only until it has been unused as long as they were
            foreach (var size in Directory.EnumerateFiles(Dir, "*.size"))
                if (at - File.GetLastWriteTimeUtc(size) >= KeyTtl)
                    try { File.Delete(size); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            // a writer that died between its temp file and the rename
            foreach (var tmp in Directory.EnumerateFiles(Dir, "*.tmp"))
                if (at - File.GetLastWriteTimeUtc(tmp) > TimeSpan.FromHours(1))
                    try { File.Delete(tmp); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            return removed;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return 0; }
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(History.Entry))]
internal partial class HistoryJson : JsonSerializerContext;
