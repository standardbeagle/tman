namespace Tman;

/// <summary>
/// How far the projections backfill relied on were off (docs/design/scheduling.md §13, E4). A run that passed a draining
/// waiter recorded the projection it was admitted on (<see cref="RunRecord.Passed"/>); a drainer recorded the start it was
/// projected to have the first time it was passed (<see cref="RunRecord.ProjectedStartUtc"/>). Once they have run, the
/// difference is the error: a pass that ran late took time from the head it passed, and a drainer that started late paid it.
/// The cutoff's slip budget (§6, H4) is set from these figures, so they ship before it.
/// </summary>
static class ProjectionErrors
{
    /// <summary>Lateness in seconds (positive: later than projected), with its count, median, p90 and share late.</summary>
    internal sealed record Lateness(int Runs, double P50Seconds, double P90Seconds, double LateShare, double WorstSeconds)
    {
        internal static Lateness? Of(List<double> late)
        {
            if (late.Count == 0) return null;
            late.Sort();
            double At(double q) => late[Math.Min(late.Count - 1, (int)Math.Ceiling(q * late.Count) - 1)];
            return new Lateness(late.Count, At(0.5), At(0.9), late.Count(x => x > 0) / (double)late.Count, late[^1]);
        }
    }

    internal sealed record Report(Lateness? EndsFirst, int Beside, Lateness? DrainerStart);

    /// <summary>Over finished runs admitted since <paramref name="since"/>.</summary>
    internal static Report Of(IEnumerable<RunRecord> runs, DateTime since)
    {
        var ends = new List<double>();
        var starts = new List<double>();
        var beside = 0;
        foreach (var r in runs)
        {
            if (r.AdmittedUtc is not { } at || at < since) continue;
            if (r.Passed is { } p)
            {
                if (p.Rule == "beside") beside++;
                else if (p.EndUtc is { } projected && r.WallSeconds is { } wall)
                    ends.Add((at + TimeSpan.FromSeconds(wall) - projected).TotalSeconds);
            }
            if (r.ProjectedStartUtc is { } projectedStart) starts.Add((at - projectedStart).TotalSeconds);
        }
        return new Report(Lateness.Of(ends), beside, Lateness.Of(starts));
    }

    internal static void WriteJson(System.Text.Json.Utf8JsonWriter w, Report r)
    {
        static void L(System.Text.Json.Utf8JsonWriter w, string name, Lateness? l)
        {
            if (l is null) { w.WriteNull(name); return; }
            w.WriteStartObject(name);
            w.WriteNumber("runs", l.Runs);
            w.WriteNumber("lateP50Seconds", Math.Round(l.P50Seconds, 1));
            w.WriteNumber("lateP90Seconds", Math.Round(l.P90Seconds, 1));
            w.WriteNumber("lateShare", Math.Round(l.LateShare, 3));
            w.WriteNumber("worstLateSeconds", Math.Round(l.WorstSeconds, 1));
            w.WriteEndObject();
        }
        w.WriteStartObject("projection");
        L(w, "passEnds", r.EndsFirst);
        w.WriteNumber("passedBeside", r.Beside);
        L(w, "drainerStarts", r.DrainerStart);
        w.WriteEndObject();
    }

    internal static IEnumerable<string> Lines(Report r)
    {
        static string L(Lateness l) =>
            $"{l.Runs} runs, late by p50 {Canon.Duration(TimeSpan.FromSeconds(Math.Max(0, l.P50Seconds)))}" +
            $" p90 {Canon.Duration(TimeSpan.FromSeconds(Math.Max(0, l.P90Seconds)))}, {l.LateShare:P0} late, worst {Canon.Duration(TimeSpan.FromSeconds(Math.Max(0, l.WorstSeconds)))}";
        yield return r.EndsFirst is { } e ? $"runs that passed a drainer to end first: {L(e)}" : "no run passed a drainer to end first";
        if (r.Beside > 0) yield return $"runs that passed beside a drainer (assumed never to end): {r.Beside}";
        yield return r.DrainerStart is { } d ? $"drainers, against the start projected when first passed: {L(d)}" : "no drainer that was passed has started";
    }
}
