using System.Globalization;

namespace Tman;

/// <summary>
/// A key whose runs are two kinds of work: tiny filtered runs and full suites under one key, where a p90 over both books every run as a
/// full suite. When a key's own peaks (or
/// durations) form two well-separated clusters (<see cref="Clusters"/>), and a feature of the runs tells which cluster a run is in
/// (<see cref="Separates"/>), the run's memory is predicted from its cluster's highest peak, so it is never booked under what a recent run
/// of its kind needed, and its time and cores from the runs that share its value, or its cluster's when those are too few.
/// When no feature tells them apart the key keeps its p90 over both, so a run of unknown kind is booked as the larger:
/// <c>agnt|figma-n|bash_.figma-n.sh|32c</c>, whose recorded runs peaked at 0.2G and 1.4G under one same command, is such a key.
/// <para>
/// The feature is the run's argument detail (<see cref="WorkIdentity.FiledDetail"/>, hashed): a filter or a selection is in the arguments. Whether
/// it separates a key is decided from the key's own runs each time; there is no list of keys or commands. The others recorded of each run
/// (argument shape, and the change labels fleet-run sends: docs-only, test projects, files and lines changed) were replayed over four
/// runners' histories and changed nothing beyond the detail, or let more runs outgrow their memory, so they are known
/// (<see cref="Known"/>) but not tried.
/// </para>
/// </summary>
public static class HistorySplit
{
    /// <summary>The smallest gap, as a ratio, between two clusters' nearest runs for the key to count as two kinds of work.</summary>
    public const double Gap = 2.0;
    /// <summary>Runs on each side of the gap: one run alone is an outlier, not a kind of work.</summary>
    public const int MinCluster = 2;
    /// <summary>Runs whose cluster a feature must have guessed (each from the others with its value) before it is trusted.</summary>
    public const int MinGuessed = 4;
    public const double MinAccuracy = 0.9;

    /// <summary>The features tried, in order: the most specific first. The replay narrows it (tests/Tman.Replay).</summary>
    internal static string[] Features = ["args"];

    /// <summary>Every feature <see cref="ValueOf"/> knows; the replay tries each (<see cref="Features"/> is the one that measurably helped).</summary>
    internal static readonly string[] Known = ["args", "shape", "docs", "tests", "files", "lines"];

    /// <summary>The measures a key may be split on; the replay narrows it.</summary>
    internal static string[] Dimensions = ["memory", "duration"];

    /// <summary>One run's value of a feature; null when the run did not record it.</summary>
    internal static string? ValueOf(string feature, History.Entry e) => feature switch
    {
        "args" => e.ArgDetail,
        "shape" => e.ArgShape,
        // a run recorded before the change labels were kept, or sent without them, has no docs value
        "docs" => e.Files is null ? null : e.Docs ? "1" : "0",
        "tests" => e.Tests?.ToString(CultureInfo.InvariantCulture),
        "files" => Bucket(e.Files),
        "lines" => Bucket(e.Lines),
        _ => null,
    };

    /// <summary>A count's order of magnitude in powers of two: 0, 1, 2-3, 4-7, ...</summary>
    internal static string? Bucket(int? n) => n is { } v and >= 0 ? ((int)Math.Floor(Math.Log2(v + 1))).ToString(CultureInfo.InvariantCulture) : null;

    /// <summary>How a key was split for one run.</summary>
    /// <param name="Dimension">"memory" (the cluster predicts memory) or "duration" (memory stays the key's); either way the subset predicts time and cores.</param>
    /// <param name="Cluster">Every run of this run's cluster.</param>
    /// <param name="Subset">The cluster's runs with this run's value, or all of it when those are under <see cref="History.MinRuns"/>.</param>
    public sealed record Result(string Dimension, string Feature, IReadOnlyList<History.Entry> Cluster, IReadOnlyList<History.Entry> Subset, bool Upper, double Threshold)
    {
        /// <summary>The first word of the argument detail in which this run differs from every run of the other cluster; null when no one word does.</summary>
        public int? Word { get; init; }
        /// <summary>What the key was split by, in words that show nothing of an argument's value.</summary>
        public string By { get; init; } = Feature == "args" ? "its arguments" : Feature;
    }

    /// <summary>
    /// The runs of <paramref name="entries"/> to predict this run from, when the key is two kinds of work and a feature says which
    /// kind this run is; null otherwise. <paramref name="run"/> is this run's value of each feature.
    /// </summary>
    public static Result? Find(IReadOnlyList<History.Entry> entries, IReadOnlyDictionary<string, string?> run)
    {
        if (entries.Count < 2 * MinCluster) return null;
        Func<History.Entry, string?> Valuer(string feature) => e => ValueOf(feature, e);
        return (Dimensions.Contains("memory") ? Find(entries, run, "memory", e => e.PeakMemMb, Valuer) : null)
            ?? (Dimensions.Contains("duration") ? Find(entries, run, "duration", e => e.WallSeconds, Valuer) : null);
    }

    static Result? Find(IReadOnlyList<History.Entry> entries, IReadOnlyDictionary<string, string?> run, string dimension, Func<History.Entry, double> measure,
        Func<string, Func<History.Entry, string?>> valuer)
    {
        if (Clusters(entries.Select(measure).ToList()) is not { } threshold) return null;
        bool Upper(History.Entry e) => measure(e) > threshold;
        foreach (var feature in Features)
        {
            if (!run.TryGetValue(feature, out var value) || value is null) continue;
            var valueOf = valuer(feature);
            if (!Separates(entries, valueOf, Upper)) continue;
            var same = entries.Where(e => valueOf(e) == value).ToList();
            // the run's own kind must be one cluster only: a value seen on both sides says nothing about this run
            if (same.Count < MinCluster || same.Select(Upper).Distinct().Count() != 1) continue;
            var upper = Upper(same[0]);
            var cluster = entries.Where(e => Upper(e) == upper).ToList();
            return new Result(dimension, feature, cluster, same.Count >= History.MinRuns ? same : cluster, upper, threshold)
            {
                Word = feature == "args" ? Differs(value, entries.Where(e => Upper(e) != upper).Select(valueOf)) : null,
            };
        }
        return null;
    }

    static int? Differs(string value, IEnumerable<string?> others)
    {
        var mine = value.Split(' ');
        var theirs = others.Where(o => o is not null).Select(o => o!.Split(' ')).ToList();
        for (var i = 0; i <= mine.Length; i++)
            if (theirs.All(t => (i < t.Length ? t[i] : null) != (i < mine.Length ? mine[i] : null))) return i;
        return null;
    }

    /// <summary>
    /// The value between two clusters of <paramref name="values"/>, or null when they are not two: the widest ratio between neighbours
    /// in sorted order with <see cref="MinCluster"/> on each side, when it is at least <see cref="Gap"/>.
    /// </summary>
    internal static double? Clusters(IReadOnlyList<double> values)
    {
        var s = values.Select(v => Math.Max(v, 1)).OrderBy(v => v).ToList();
        if (s.Count < 2 * MinCluster) return null;
        var (best, at) = (0.0, -1);
        for (var i = MinCluster; i <= s.Count - MinCluster; i++)
        {
            var ratio = s[i] / s[i - 1];
            if (ratio > best) (best, at) = (ratio, i);
        }
        return best >= Gap ? Math.Sqrt(s[at] * s[at - 1]) : null;
    }

    /// <summary>
    /// Whether a feature (<paramref name="valueOf"/>) tells the clusters apart, judged leave-one-out: each run's cluster is guessed from the majority of
    /// the other runs with its value (two at least), and the guesses must be right <see cref="MinAccuracy"/> of the time over at least
    /// <see cref="MinGuessed"/> runs, from both clusters. A feature unique to each run guesses nothing, so it is never trusted by chance.
    /// </summary>
    internal static bool Separates(IReadOnlyList<History.Entry> entries, Func<History.Entry, string?> valueOf, Func<History.Entry, bool> upper)
    {
        var groups = entries.Select(e => (Value: valueOf(e), Upper: upper(e))).Where(x => x.Value is not null)
            .GroupBy(x => x.Value!).ToDictionary(g => g.Key, g => (Up: g.Count(x => x.Upper), Down: g.Count(x => !x.Upper)));
        int guessed = 0, right = 0;
        bool sawUp = false, sawDown = false;
        foreach (var (_, (up, down)) in groups)
        {
            // each run of the group, guessed from the rest of it
            for (var k = 0; k < up + down; k++)
            {
                var isUp = k < up;
                var (u, d) = isUp ? (up - 1, down) : (up, down - 1);
                if (u + d < 2 || u == d) continue;
                guessed++;
                if (u > d == isUp) right++;
                if (isUp) sawUp = true; else sawDown = true;
            }
        }
        return guessed >= MinGuessed && sawUp && sawDown && right >= MinAccuracy * guessed;
    }
}
