using System.Text;
using System.Text.Json;

namespace Tman;

/// <summary>
/// `tman offer`: when this machine would finish a run that joined a queue now. A placer asks several machines and
/// compares (README "Offers"); nothing is booked and nothing is promised.
/// <para>
/// The run is put at the end of a copy of the line, and the copy is played forward by the rules that decide the real
/// one (<see cref="Admission.Admits"/>), on a clock of its own. How long each run goes on is drawn from what the same
/// work took before, so the line is played <see cref="Draws"/> times: the middle of the answers is the likely time
/// and the 85th percentile the late one. Every figure is a time from now; two machines' clocks never meet.
/// </para>
/// </summary>
public static class Offer
{
    public const int Draws = 50;
    /// <summary>What has not started by then is offered as this long: a hold it waits for may never end.</summary>
    public static readonly TimeSpan Horizon = TimeSpan.FromHours(24);

    public readonly record struct Range(double Likely, double Late);

    /// <param name="Fits">False when the run is larger than the queue can ever hold: it starts only alone, if at all.</param>
    /// <param name="RunsKnown">Earlier runs of the same work its duration was drawn from; 0: taken from whatever ran here.</param>
    public sealed record Answer(bool Fits, Range Start, Range Run, Range Finish, int RunsKnown,
        double CoresShareBefore, double MemShareBefore, double CoresShareAfter, double MemShareAfter);

    /// <summary>One pass over a copy of a line, as <see cref="Arbiter"/> walks the real one; returns what it admitted.</summary>
    internal static List<RunRecord> Pass(NamedQueue queue, List<RunRecord> live, Admission.AdmissionCost? outside, DateTime now)
    {
        var started = new List<RunRecord>();
        var admitted = Admission.AdmittedRuns(queue.Name, live);
        if (Admission.ReservationHolder(queue.Name, live, now) is { ReservedUtc: null } holder) holder.ReservedUtc = now;
        foreach (var w in live.Where(r => r.Queue == queue.Name && r.AdmittedUtc is null)
                     .OrderBy(r => r.QueuedUtc).ThenBy(r => r.Id, StringComparer.Ordinal).ToList())
        {
            if (!Admission.Admits(w, queue, Admission.CostOf(w), w.Exclusive, live, admitted, outside)) continue;
            w.AdmittedUtc = now;
            w.State = RunState.Running;
            admitted.Add(w);
            started.Add(w);
        }
        return started;
    }

    /// <param name="live">The line and what is admitted; copied, never changed.</param>
    /// <param name="walls">How long each run may take in all, in seconds, from earlier runs; empty for one that never ends.</param>
    internal static Answer Of(RunRecord run, NamedQueue queue, IReadOnlyList<RunRecord> live, Admission.AdmissionCost? outside,
        Func<RunRecord, IReadOnlyList<double>> walls, int runsKnown, DateTime now, int seed = 1)
    {
        var mine = walls(run);
        var spreads = live.ToDictionary(r => r.Id, walls);
        var random = new Random(seed);
        var (starts, runs, finishes) = (new List<double>(), new List<double>(), new List<double>());
        var (before, after) = (new List<(double C, double M)>(), new List<(double C, double M)>());
        for (var i = 0; i < Draws; i++)
        {
            var (start, shareBefore, shareAfter) = Play(run, queue, live, outside, spreads, now, random);
            var wall = mine.Count == 0 ? 0 : mine[random.Next(mine.Count)];
            starts.Add(start.TotalSeconds);
            runs.Add(wall);
            finishes.Add(start.TotalSeconds + wall);
            before.Add(shareBefore);
            after.Add(shareAfter);
        }
        var cost = Admission.CostOf(run);
        return new Answer(cost.Cores <= queue.Cores && cost.MemMb <= queue.MemMb, RangeOf(starts), RangeOf(runs), RangeOf(finishes), runsKnown,
            Middle(before.Select(s => s.C)), Middle(before.Select(s => s.M)), Middle(after.Select(s => s.C)), Middle(after.Select(s => s.M)));
    }

    /// <summary>Plays the line forward once. When the run started, and the shares of the queue booked just before and after.</summary>
    static (TimeSpan Start, (double C, double M) Before, (double C, double M) After) Play(RunRecord run, NamedQueue queue,
        IReadOnlyList<RunRecord> live, Admission.AdmissionCost? outside, Dictionary<string, IReadOnlyList<double>> spreads, DateTime now, Random random)
    {
        var line = live.Select(r => r.Copy()).ToList();
        var me = run.Copy();
        (me.Queue, me.State, me.QueuedUtc, me.AdmittedUtc) = (queue.Name, RunState.Queued, now, null);
        line.Add(me);
        // alive to the rules that ask, without asking the OS about each one at every step
        foreach (var r in line) r.RunnerPid = Environment.ProcessId;

        var ends = new PriorityQueue<RunRecord, DateTime>();
        var looks = new PriorityQueue<int, DateTime>();   // moments a rule's clock runs out with nothing else happening
        void Ends(RunRecord r, DateTime at)
        {
            var spread = spreads.TryGetValue(r.Id, out var s) ? s : [];
            if (spread.Count > 0 && r.Id != me.Id) ends.Enqueue(r, at + Remaining(spread, at - (r.AdmittedUtc ?? at), random));
        }
        foreach (var r in line.Where(r => r.AdmittedUtc is not null)) Ends(r, now);
        foreach (var r in line.Where(r => r is { AdmittedUtc: null, QueuedUtc: not null }))
        {
            looks.Enqueue(0, r.QueuedUtc!.Value + Admission.StarvationBound);
            if (r.Reserve) looks.Enqueue(0, (r.ReservedUtc ?? now) + Admission.MaxReservationWait);
        }

        (double, double) Share()
        {
            var booked = line.Where(r => r.AdmittedUtc is not null && r.Queue == queue.Name).ToList();
            return (booked.Sum(r => r.AdmittedCores ?? 0) / Math.Max(queue.Cores, 1e-9), booked.Sum(r => r.AdmittedMemMb ?? 0) / Math.Max(queue.MemMb, 1e-9));
        }
        var source = Clock.Source;
        var at = now;
        Clock.Source = () => at;
        try
        {
            while (at - now < Horizon)
            {
                var before = Share();
                foreach (var r in Pass(queue, line, outside, at))
                {
                    if (r.Id == me.Id)
                    {
                        // a pass may admit others too; the run's own share is what it adds
                        var full = Share();
                        var (c, m) = ((me.AdmittedCores ?? 0) / Math.Max(queue.Cores, 1e-9), (me.AdmittedMemMb ?? 0) / Math.Max(queue.MemMb, 1e-9));
                        return (at - now, (full.Item1 - c, full.Item2 - m), full);
                    }
                    Ends(r, at);
                }
                // passes that only a running clock brings about
                while (looks.TryPeek(out _, out var look) && look <= at) looks.Dequeue();
                DateTime? next = looks.TryPeek(out _, out var l) ? l : null;
                if (ends.TryPeek(out _, out var e) && (next is null || e <= next)) next = e;
                if (next is not { } then) return (Horizon, before, before);
                at = then > at ? then : at;
                while (ends.TryPeek(out var done, out var end) && end <= at) { ends.Dequeue(); line.Remove(done); }
            }
            return (Horizon, Share(), Share());
        }
        finally { Clock.Source = source; }
    }

    /// <summary>
    /// How much longer a run goes on that has gone on for <paramref name="elapsed"/>: one of the earlier runs that took
    /// longer than that. One that outlasted them all is given half as long again; nothing says it is about to end.
    /// </summary>
    internal static TimeSpan Remaining(IReadOnlyList<double> walls, TimeSpan elapsed, Random random)
    {
        var longer = walls.Where(w => w > elapsed.TotalSeconds).ToList();
        return longer.Count == 0 ? elapsed / 2 : TimeSpan.FromSeconds(longer[random.Next(longer.Count)]) - elapsed;
    }

    static double At(List<double> sorted, double p) => sorted[Math.Clamp((int)Math.Ceiling(p * sorted.Count) - 1, 0, sorted.Count - 1)];
    static Range RangeOf(List<double> values) { var s = values.Order().ToList(); return new Range(Math.Round(At(s, 0.5)), Math.Round(At(s, 0.85))); }
    static double Middle(IEnumerable<double> values) => Math.Round(At(values.Order().ToList(), 0.5), 3);

    /// <summary>The offer for a run with these labels and this cost, read from this machine's store.</summary>
    public static Answer Take(NamedQueue declared, IReadOnlyDictionary<string, string>? labels, Admission.AdmissionCost cost)
    {
        var now = Clock.UtcNow;
        var surface = Capacity.Current();
        var queue = Capacity.Effective(declared, surface);
        var live = Store.LoadLive().Where(r => r.Queue == queue.Name && !r.IsFinished
            && (r.AdmittedUtc is not null || (r is { State: RunState.Queued, QueuedUtc: not null } && Reaper.RunnerAlive(r)))).ToList();
        var outside = Admission.OutsideLoad(live.Where(r => r.AdmittedUtc is not null).ToList(), surface);
        // what runs and holds took here lately, for work with no history of its own
        var recent = Store.LoadHistory(r => r is { AdmittedUtc: not null, ParentId: null } && r.HeartbeatUtc > r.AdmittedUtc, newest: 400)
            .Where(r => r.IsFinished).ToList();
        List<double> Took(bool hold) => recent.Where(r => r.Hold == hold).Select(r => (r.HeartbeatUtc - r.AdmittedUtc!.Value).TotalSeconds).ToList();
        var (runsTook, holdsTook) = (Took(false), Took(true));
        IReadOnlyList<double> Walls(RunRecord r)
        {
            // a service and a container's hold are projected never to end, as admission projects them
            if (r.Service || (r.Hold && r.Labels is not null && r.Labels.TryGetValue("kind", out var kind) && kind == "container")) return [];
            if (r.Hold) return holdsTook;
            var own = History.WallsOf(r.Labels, r.Group);
            return own.Count >= History.MinRuns ? own : runsTook.Count > 0 ? runsTook : [600];
        }
        var run = new RunRecord
        {
            Id = "~offer", Command = "", Args = [], Queue = queue.Name, State = RunState.Queued,
            Labels = labels is null ? null : new SortedDictionary<string, string>(labels.ToDictionary(), StringComparer.Ordinal),
            AdmittedCores = cost.Cores, AdmittedMemMb = cost.MemMb, AdmittedSlots = cost.Slots,
            Prediction = History.Predict(labels, null),
        };
        var known = History.WallsOf(labels, null).Count;
        return Of(run, queue, live, outside, Walls, known >= History.MinRuns ? known : 0, now);
    }

    public static string Json(string queue, Answer a)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            void Write(string name, Range r)
            {
                w.WriteStartObject(name);
                w.WriteNumber("likely", r.Likely);
                w.WriteNumber("late", r.Late);
                w.WriteEndObject();
            }
            w.WriteStartObject();
            w.WriteNumber("schema", 1);
            w.WriteString("queue", queue);
            w.WriteBoolean("fits", a.Fits);
            Write("startSeconds", a.Start);
            Write("runSeconds", a.Run);
            Write("finishSeconds", a.Finish);
            w.WriteNumber("runsKnown", a.RunsKnown);
            w.WriteStartObject("booked");
            w.WriteNumber("coresBefore", a.CoresShareBefore);
            w.WriteNumber("memBefore", a.MemShareBefore);
            w.WriteNumber("coresAfter", a.CoresShareAfter);
            w.WriteNumber("memAfter", a.MemShareAfter);
            w.WriteEndObject();
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    public static string Text(Answer a)
    {
        static string D(double s) => Canon.Duration(TimeSpan.FromSeconds(s));
        return $"starts in {D(a.Start.Likely)} (by {D(a.Start.Late)}), runs {D(a.Run.Likely)} (up to {D(a.Run.Late)}), "
            + $"done in {D(a.Finish.Likely)} (by {D(a.Finish.Late)}); "
            + (a.RunsKnown > 0 ? $"from {a.RunsKnown} runs of this work" : "no history of this work, so its duration is a guess")
            + (a.Fits ? "" : "; larger than the queue, so only alone");
    }
}
