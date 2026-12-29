using System.Globalization;
using System.Text.Json;

namespace Tman.Replay;

/// <summary>
/// tman-replay queue-now &lt;store-copy&gt; &lt;queue.json&gt; [queue]: one live moment of a queue (`tman queue --json` and a copy of that machine's
/// history), replayed with this tree's predictions. Every waiting and young run is predicted again; its booking and its memory still to come are
/// recomputed (Measured.ToComeMb); then the waiters are taken in line order and each that fits the measured room starts and takes its claim.
/// Reports how many start, against the same model fed the predictions the runs were admitted with. Holds keep their reported figures.
/// </summary>
static class QueueNow
{
    static readonly Dictionary<string, string> SizedNote = new(StringComparer.Ordinal);

    sealed record Item(RunRecord R, long ReportedToCome, long? Pred27Mb, double Cores, string Name);

    public static int Run(string[] args)
    {
        if (args.Length < 2) { Console.Error.WriteLine("usage: tman-replay queue-now <store-copy> <queue.json> [queue] [--host-class 32c]"); return 2; }
        Environment.SetEnvironmentVariable("TMAN_HOME", Path.GetFullPath(args[0]));
        var queueName = args.Length > 2 && !args[2].StartsWith("--", StringComparison.Ordinal) ? args[2] : "default";
        var hc = Array.IndexOf(args, "--host-class");
        History.HostClassOverride = hc >= 0 ? args[hc + 1] : "32c";
        var text = File.ReadAllText(args[1]);
        using var doc = JsonDocument.Parse(text[text.IndexOf('{')..]);
        var q = doc.RootElement.GetProperty("queues").EnumerateArray().First(x => x.GetProperty("name").GetString() == queueName);
        var m = q.GetProperty("measured");
        var now = DateTime.UtcNow;
        if (doc.RootElement.TryGetProperty("now", out var nw) && nw.ValueKind == JsonValueKind.String) now = nw.GetDateTime();
        double inUse = m.GetProperty("inUseMb").GetDouble(), margin = m.GetProperty("marginMb").GetDouble();
        double toCome = m.GetProperty("toComeMb").GetDouble(), freeMem = m.GetProperty("freeMemMb").GetDouble();
        double freeCores = m.GetProperty("freeCores").GetDouble();
        if (m.TryGetProperty("growthIsShared", out var shared) && shared.GetBoolean())
            throw new FormatException("this queue keeps one reserve for the growth of all (growth-reserve); this comparison adds up what each run may still take");
        var budgetMem = freeMem + inUse + toCome + margin;

        Item Read(JsonElement e, bool admitted)
        {
            var labels = e.TryGetProperty("labels", out var l) && l.ValueKind == JsonValueKind.Object
                ? new SortedDictionary<string, string>(l.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString() ?? ""), StringComparer.Ordinal) : null;
            long? Long(string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt64() : null;
            var r = new RunRecord
            {
                Id = e.GetProperty("id").GetString()!, Command = "x", Args = [], Labels = labels, Hold = e.GetProperty("hold").GetBoolean(),
                AdmittedMemMb = Long("memMb"), AdmittedCores = e.GetProperty("cores").GetDouble(), CurrentMemMb = Long("currentMemMb"),
                AdmittedUtc = admitted && e.TryGetProperty("admittedAt", out var at) && at.ValueKind == JsonValueKind.String ? at.GetDateTime() : null,
            };
            long? p27 = e.TryGetProperty("predicted", out var p) && p.ValueKind == JsonValueKind.Object ? p.GetProperty("memMb").GetInt64() : null;
            var name = labels is not null && labels.TryGetValue("agent", out var a) ? a : r.Id;
            return new Item(r, Long("toComeMb") ?? 0, p27, r.AdmittedCores ?? 0, name);
        }

        var admittedRuns = q.GetProperty("admitted").EnumerateArray().Select(e => Read(e, true)).ToList();
        var waiting = q.GetProperty("waiting").EnumerateArray().Select(e => Read(e, false)).ToList();

        // this tree's prediction, and the booking fleet-run would have asked for: it books the prediction when that is over its floor, so a booking
        // that was the old prediction follows the new one, and a booking over it (a floor) stays
        (long Booked, History.Prediction? P) Again(Item x)
        {
            var p = x.R.Labels is null ? null : History.Predict(x.R.Labels, null);
            var booked = x.R.AdmittedMemMb ?? 0;
            if (p is { MemMb: > 0 } && x.Pred27Mb is { } old && booked <= old + 64) booked = p.MemMb;
            // `sizes`: an over-asking command with enough clean runs books its past use plus 25% (this tree's rule), as the machine's config says
            if (!x.R.Hold && booked > 0)
            {
                var probe = new RunRecord { Id = x.R.Id, Command = "x", Args = [], Labels = x.R.Labels };
                var sized = Sizing.Apply(probe, new Admission.AdmissionCost(x.Cores, booked), null).MemMb;
                if (sized < booked) { SizedNote[x.R.Id] = $"sized {booked} -> {sized}"; booked = sized; }
            }
            return (booked, p);
        }

        long newToCome = 0;
        Console.WriteLine($"queue '{queueName}': budget {budgetMem / 1024:0.0} GB, in use {inUse / 1024:0.0}, still to come {toCome / 1024:0.0}, margin {margin / 1024:0.0}, free {freeMem / 1024:0.0} GB / {freeCores:0.0} cores");
        Console.WriteLine("admitted runs whose memory to come changes:");
        foreach (var x in admittedRuns)
        {
            if (x.R.Hold) { newToCome += x.ReportedToCome; continue; }
            var (booked, p) = Again(x);
            var r = x.R;
            var again = new RunRecord
            {
                Id = r.Id, Command = "x", Args = [], Labels = r.Labels, AdmittedUtc = r.AdmittedUtc, AdmittedMemMb = booked, CurrentMemMb = r.CurrentMemMb,
                Prediction = p,
            };
            var t = Measured.ToComeMb(again, now);
            newToCome += t;
            if (t != x.ReportedToCome)
                Console.WriteLine($"  {x.Name,-40} booked {r.AdmittedMemMb,6} -> {booked,6} MB, to come {x.ReportedToCome,6} -> {t,6} MB ({p?.Source ?? "no prediction"}{(SizedNote.TryGetValue(r.Id, out var n) ? "; " + n : "")})");
        }
        Console.WriteLine($"still to come: {toCome / 1024:0.0} -> {newToCome / 1024.0:0.0} GB");

        int Starts(double freeM, double freeC, Func<Item, (long Mem, double Cores)> claim, bool say)
        {
            var started = 0;
            foreach (var w in waiting)
            {
                var (mem, cores) = claim(w);
                var fits = mem <= freeM && cores <= freeC;
                if (fits) { freeM -= mem; freeC -= cores; started++; }
                if (say) Console.WriteLine($"  {(fits ? "starts" : "waits "),-6} {w.Name,-40} {mem,6} MB {cores,4:0.0} cores {(SizedNote.TryGetValue(w.R.Id, out var n) ? n : "")}");
            }
            return started;
        }

        var before = Starts(freeMem, freeCores, w => (w.Pred27Mb is { } o and > 0 ? Math.Min(w.R.AdmittedMemMb ?? 0, o) : w.R.AdmittedMemMb ?? 0, w.Cores), say: false);
        var freeNew = budgetMem - inUse - newToCome - margin;
        Console.WriteLine($"free memory: {freeMem / 1024:0.0} -> {freeNew / 1024:0.0} GB; waiters in line order:");
        var after = Starts(freeNew, freeCores, w =>
        {
            var (booked, p) = Again(w);
            var claim = p is { MemMb: > 0 } ? Math.Min(booked, p.MemMb) : booked;
            return (claim, w.Cores);
        }, say: true);
        Console.WriteLine($"of {waiting.Count} waiting: {before} start on the predictions they were admitted with, {after} with this tree's");
        return 0;
    }
}
