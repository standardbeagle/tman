using System.Globalization;
using System.Text;
using System.Text.Json;
using Tman;

namespace Tman.Replay;

/// <summary>
/// Plays recorded work of all runners together through the admission rules tman runs (<see cref="Admission.Admits"/>), on a simulated clock,
/// under many settings, and scores each: the way to choose a setting before a machine has it. Run as
/// <c>tman-replay sim &lt;name&gt;:&lt;cores&gt;:&lt;mem MB&gt;:&lt;host MB&gt;:&lt;index.jsonl&gt;... [--from T] [--to T] [--work w,..] [--set name=value,..]... [--jobs n]</c>.
/// Each <c>--set</c> is one setting (<see cref="Setting.Parse"/>); every setting is played on every workload (<see cref="Workloads"/>).
/// <para>
/// From the record: who joined, when, what each booked, how long it ran, what it needed at its peak, what its history predicted, and who left
/// the line unserved. Decided here: every admission, and, with a placement other than "recorded", the machine.
/// </para>
/// <para>
/// Not known: how much slower a job runs beside more work, and how its memory rose to its peak (it counts as at its peak from its first minute,
/// so "over the host" is an index that is too high, alike under every setting).
/// </para>
/// </summary>
static class FleetSim
{
    public sealed record Machine(string Name, double Cores, long MemMb, long HostMb, IReadOnlyList<RunRecord> Runs);

    /// <summary>One configuration of the scheduler.</summary>
    public sealed record Setting(string Name)
    {
        /// <summary>What measured admission expects of a run, over its p90 peak; 0 = its booking's headroom.</summary>
        public double Judge;
        /// <summary>recorded (as tman's Sizing cut it) | asked (no cut) | past25 (after 5 runs: their highest need x 1.25, never over what was asked).</summary>
        public string Sizes = "recorded";
        /// <summary>Promises beside the line's own rules, not instead of them.</summary>
        public bool Both;
        /// <summary>How many times as long a job takes on a machine other than the first one named (which is the fastest).</summary>
        public double Slow = 1;
        /// <summary>A run past its p90, or with none, is expected to take this part of its age again (0: for ever).</summary>
        public double Again;
        /// <summary>Over 0: a promise is kept by the line itself. This long before its moment the run goes to the front, ahead of all but earlier promises.</summary>
        public TimeSpan Lead;
        /// <summary>With Lead: from the moment of the promise no run starts that would put the promised one's projected start past its moment.</summary>
        public bool Guard;
        /// <summary>The machines named take other machines' jobs only between these hours, UTC (a person works on them): `lent=name/5/14+other/0/0`.</summary>
        public (string Name, int From, int Until)[] Lent;
        /// <summary>`unknown=old`: a run with no history, or past its p90, has no end (the rule before 0.27.1).</summary>
        public string Unknown = "age";
        /// <summary>Where a CI job's hold learns how long the job lasts: holds (its past holds, as tman's job history files them), ndjson (fleet-ci-holds'
        /// own records of each job, given with --ci; holds where a job has none), none (no duration: a CI hold is never projected to end).</summary>
        public string CiWall = "holds";
        /// <summary>
        /// What part of a hold's recorded peak it is charged while it runs. The peak is the most a hold used in its whole life (days, for a container
        /// or an agent); what it uses at any moment is less. Charging the whole peak, the sim judged build3 1.5 times as full as its own measured
        /// admission did (measured.jsonl, 2026-12-20: 32 GB against 19 GB at a median admission) and played its waits at 2.3 times the recorded.
        /// 1 = the whole peak (before the calibration).
        /// </summary>
        public double HoldPeak = 0.4;
        /// <summary>How long a CI job waits before it is owed the first start there is (only with promises).</summary>
        public TimeSpan CiOwed = TimeSpan.FromDays(9);
        public double Headroom = 1.25, Margin = 0.10, Budget = 1;
        public TimeSpan Backfill = TimeSpan.FromMinutes(15), CiHeadStart = TimeSpan.FromMinutes(10);
        public bool Factor, Beside = true, Jobs = true, Measured = true;
        /// <summary>A run that books this share of the machine's memory or cores is promised a start within <see cref="Within"/>; 0 = no promises.</summary>
        public double Big;
        public TimeSpan Within = TimeSpan.FromMinutes(20);
        /// <summary>
        /// Runs beside more work than the cores carry take longer (<see cref="Lost"/>). Off, a run takes as long as it was recorded to, which
        /// flatters every setting that starts more at once.
        /// </summary>
        public bool Crowd;
        /// <summary>Over 0: starts follow a <see cref="CoreTarget"/> up to this many times the machine's cores.</summary>
        public double Target;
        /// <summary>recorded | any (the first machine that admits it, waiting on all) | earliest (the earliest projected start, no move).</summary>
        public string Place = "recorded";

        public static Setting Parse(string s)
        {
            var r = new Setting(s);
            foreach (var kv in s.Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                var (k, v) = kv.Split('=', 2) is [var a, var b] ? (a, b) : (kv, "1");
                double D() => double.Parse(v, CultureInfo.InvariantCulture);
                bool B() => v is "1" or "on" or "true";
                switch (k)
                {
                    case "old": (r.Headroom, r.Factor, r.Beside, r.Jobs) = (1.1, true, false, false); break;   // 0.26.1
                    case "headroom": r.Headroom = D(); break;
                    case "judge": r.Judge = D(); break;
                    case "sizes": r.Sizes = v; break;
                    case "both": r.Both = B(); break;
                    case "slow": r.Slow = D(); break;
                    case "again": r.Again = D(); break;
                    case "unknown": r.Unknown = v; break;
                    case "ciwall": r.CiWall = v; break;
                    case "holdpeak": r.HoldPeak = D(); break;
                    case "lent": r.Lent = [.. v.Split('+').Select(x => x.Split('/')).Select(q => (q[0], int.Parse(q[1], CultureInfo.InvariantCulture), int.Parse(q[2], CultureInfo.InvariantCulture)))]; break;
                    case "guard": r.Guard = B(); break;
                    case "lead": r.Lead = TimeSpan.FromMinutes(D()); break;
                    case "ciowed": r.CiOwed = TimeSpan.FromMinutes(D()); break;
                    case "margin": r.Margin = D(); break;
                    case "budget": r.Budget = D(); break;
                    case "backfill": r.Backfill = TimeSpan.FromMinutes(D()); break;
                    case "ci": r.CiHeadStart = TimeSpan.FromMinutes(D()); break;
                    case "factor": r.Factor = B(); break;
                    case "beside": r.Beside = B(); break;
                    case "jobs": r.Jobs = B(); break;
                    case "measured": r.Measured = B(); break;
                    case "big": r.Big = D(); break;
                    case "within": r.Within = TimeSpan.FromMinutes(D()); break;
                    case "place": r.Place = v; break;
                    case "crowd": r.Crowd = B(); break;
                    case "target": r.Target = D(); break;
                    case "now": break;
                    default: throw new FormatException($"no setting '{k}'");
                }
            }
            return r;
        }
    }

    /// <summary>One piece of work: what joined, where it may run, how long it ran and what it needed.</summary>
    sealed class Job
    {
        public required RunRecord R;
        public required int Home;
        public required bool Movable;
        public required DateTime Arrives;
        public required TimeSpan Ran;
        public DateTime Joined;
        public required long NeedMb;
        public required double UseCores;
        /// <summary>Left the line unserved after this long; null = it was served.</summary>
        public TimeSpan? Left;
        public bool Running, Real = true;
        public TimeSpan Recorded;
        public readonly List<(Job Next, TimeSpan Gap)> Followers = [];
        // one play
        public RunRecord? Live;
        public int On;
        public DateTime? PromisedBy;
        public bool Owed;
        /// <summary>With `crowd`: what is left of it at full speed, its speed since <see cref="Since"/>, and which of its planned ends counts.</summary>
        public TimeSpan Rest;
        public DateTime Since;
        public double Speed;
        public int Plan;
    }

    /// <summary>
    /// The share of its time a run stands still where the work on a machine wants <paramref name="wanted"/> of its cores (1 = all of them). Fitted to
    /// 2027-01-01, 30 minutes of four machines every 10 s, the median run's <c>cpu.pressure</c> "full": 1 to 4% at 50-85% busy, 5 to 15% at 85-95%.
    /// Over 1 the cores are shared out.
    /// </summary>
    internal static double Lost(double wanted) => wanted <= 1 ? 0.12 * Math.Pow(wanted, 5) : 1 - 0.88 / wanted;

    public sealed record Score(string Setting, string Work, int Small, double SmallP50, double SmallP90, double SmallMax, double SmallHours,
        int Big, double BigP50, double BigP90, double BigMax, double BigHours, int Promises, int Kept, double WorstLateMin,
        double OverHostHours, int OverHostTimes, double IdleGbHours, double IdleCoreHours, double CiHours, int Unserved, Dictionary<string, (double Rec, double Sim, int N)> PerHost)
    {
        /// <summary>Hours jobs ran longer (or, below zero, shorter) than recorded for having moved.</summary>
        public double LongerHours { get; init; }
        /// <summary>With `crowd`: how many times its recorded length a run took.</summary>
        public double StretchP50 { get; init; }
        public double StretchP90 { get; init; }
        /// <summary>Minutes past their moments, all broken promises together.</summary>
        public double LateMinutes { get; init; }
        /// <summary>Short runs (not CI, a predicted median of 3 minutes or less): how many, their p90 wait in minutes, and the share that started within a minute.</summary>
        public int Short { get; init; }
        public double ShortP90 { get; init; }
        public double ShortWithinMinute { get; init; }
        /// <summary>
        /// The worst moment of summed real peaks against the host's physical memory, in percent, on any machine: each admitted run at its recorded
        /// peak, a hold at <see cref="Settings.HoldPeak"/> of it (Full: at its whole lifetime peak, an upper bound no moment reached), plus the
        /// baseline. FloorHours: machine-hours above the earlyoom floor (90% of physical), calibrated.
        /// </summary>
        public double WorstHostPct { get; init; }
        public double WorstHostPctFull { get; init; }
        public double FloorHours { get; init; }
        /// <summary>Each job's wait in minutes, recorded and played, by its recorded machine and cohort (<see cref="CohortOf"/>), for E3's calibration check.</summary>
        public Dictionary<string, List<(double Rec, double Sim)>> Waits { get; init; } = [];
    }

    /// <summary>
    /// docs/design/scheduling.md §13 E3: a sim result counts on a machine only where the played waits match the recorded ones, per cohort, on
    /// three figures: total hours within 20%, p90 within 25%, longest within 50%. One line per machine and cohort; "match" only when all three hold.
    /// </summary>
    internal static IEnumerable<string> Calibration(Score s)
    {
        double P(IEnumerable<double> v, double p) { var l = v.OrderBy(x => x).ToList(); return l.Count == 0 ? 0 : l[Math.Clamp((int)Math.Ceiling(p * l.Count) - 1, 0, l.Count - 1)]; }
        static bool Within(double rec, double sim, double by) => rec == 0 ? sim == 0 : Math.Abs(sim - rec) <= by * rec;
        foreach (var (key, w) in s.Waits.OrderBy(k => k.Key, StringComparer.Ordinal))
        {
            double rh = w.Sum(x => x.Rec) / 60, sh = w.Sum(x => x.Sim) / 60;
            double rp = P(w.Select(x => x.Rec), .9), sp = P(w.Select(x => x.Sim), .9);
            double rm = w.Max(x => x.Rec), sm = w.Max(x => x.Sim);
            bool h = Within(rh, sh, .20), p = Within(rp, sp, .25), m = Within(rm, sm, .50);
            yield return $"{key,-22} n {w.Count,5}  hours {rh,6:0.0} -> {sh,6:0.0} {(h ? "ok" : "off"),-3}  p90 {rp,6:0.0} -> {sp,6:0.0} min {(p ? "ok" : "off"),-3}" +
                $"  longest {rm,6:0} -> {sm,6:0} min {(m ? "ok" : "off"),-3}  {(h && p && m ? "match" : "NO MATCH")}";
        }
    }

    /// <summary>The cohorts E3 calibrates: ci (holds), big (as <c>IsBig</c>), short (predicted median of 3 minutes or less), small (the rest).</summary>
    internal static string CohortOf(bool hold, bool big, double? medianWallSeconds) =>
        hold ? "ci" : big ? "big" : medianWallSeconds is > 0 and <= 180 ? "short" : "small";

    [ThreadStatic] static DateTime t_now;

    public static int Run(string[] args)
    {
        DateTime from = DateTime.MinValue, to = DateTime.MaxValue;
        var machines = new List<Machine>(); var settings = new List<Setting>(); var works = new List<string> { "recorded" };
        var jobs = Environment.ProcessorCount; var json = false;
        var ciFiles = new List<string>();
        DateTime Time(string s) => DateTime.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);
        for (var i = 0; i < args.Length; i++)
            switch (args[i])
            {
                case "--from": from = Time(args[++i]); break;
                case "--to": to = Time(args[++i]); break;
                case "--work": works = [.. args[++i].Split(',')]; break;
                case "--set": settings.Add(Setting.Parse(args[++i])); break;
                case "--jobs": jobs = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
                case "--json": json = true; break;
                case "--ci": ciFiles.Add(args[++i]); break;
                case "--trace": Trace.Add(args[++i]); break;
                default:
                    var p = args[i].Split(':', 5);
                    if (p.Length != 5) { Console.Error.WriteLine("usage: tman-replay sim <name>:<cores>:<mem MB>:<host MB>:<index.jsonl>... [--from T] [--to T] [--work w,..] [--set k=v,..]... [--jobs n] [--json]"); return 2; }
                    machines.Add(new Machine(p[0], double.Parse(p[1], CultureInfo.InvariantCulture), long.Parse(p[2], CultureInfo.InvariantCulture), long.Parse(p[3], CultureInfo.InvariantCulture), Load(p[4])));
                    break;
            }
        if (settings.Count == 0) settings.Add(Setting.Parse("now"));
        CiWalls = LoadCi(ciFiles);
        // a replay reads nothing of the machine it runs on: no gate, no config, no store
        Environment.SetEnvironmentVariable("TMAN_HOME", Directory.CreateTempSubdirectory("tman-sim").FullName);
        Clock.Source = () => t_now;
        var plays = (from w in works from s in settings select (w, s)).ToList();
        var scores = new Score[plays.Count];
        // the rule before 0.27 is a process-wide switch, so the settings with it are played apart from those without
        foreach (var group in Enumerable.Range(0, plays.Count).GroupBy(i => (plays[i].s.Beside, plays[i].s.Unknown)))
        {
            Admission.PassBeside = group.Key.Item1; Admission.UnknownTakesItsAge = group.Key.Item2 != "old"; Admission.JobHoldsEnd = !group.Key.Item2.Contains("runs");
            Admission.AgainAtLeast = TimeSpan.FromMinutes(group.Key.Item2.Contains("10") ? 10 : 2);
            Parallel.ForEach(group, new ParallelOptions { MaxDegreeOfParallelism = jobs }, i =>
            {
                var clock = System.Diagnostics.Stopwatch.StartNew();
                scores[i] = Play(machines, plays[i].s, plays[i].w, from, to);
                var r = scores[i];
                Console.Error.WriteLine($"played {r.Work} {r.Setting} in {clock.Elapsed.TotalSeconds:0} s: small p50 {r.SmallP50:0.0} p90 {r.SmallP90:0.0} {r.SmallHours:0.0} h | "
                    + $"big {r.Big} p50 {r.BigP50:0.0} p90 {r.BigP90:0.0} max {r.BigMax:0} {r.BigHours:0.0} h | CI {r.CiHours:0.0} h | short within a minute {r.ShortWithinMinute * 100:0}% | "
                    + $"length x{r.StretchP50:0.00} p90 x{r.StretchP90:0.00}, {r.LongerHours:0.0} h longer | over memory {r.OverHostHours:0.00} h, worst {r.WorstHostPct:0}% | unserved {r.Unserved}");
            });
        }
        if (json) { foreach (var s in scores) Console.WriteLine(JsonSerializer.Serialize(s, new JsonSerializerOptions { IncludeFields = true })); return 0; }
        var shaken = works.Where(w => w.StartsWith("shake", StringComparison.Ordinal)).ToHashSet();
        foreach (var same in shaken.GroupBy(w => w.Contains('x') ? w[w.IndexOf('x')..] : "").Where(g => g.Count() > 1))
        {
            Console.WriteLine($"\n## mean of {same.Count()} shaken plays {same.Key}, +- the standard error (hours waited in all; minutes)");
            Console.WriteLine($"{"setting",-46} {"small h",13} {"big h",13} {"CI h",13} {"ran longer h",13} {"p90 small",11} {"p90 big",11} {"max big",11} {"over h",12} {"kept",12} {"late max",8} {"late min",8}");
            foreach (var g in scores.Where(s => same.Contains(s.Work)).GroupBy(s => s.Setting))
            {
                string M(Func<Score, double> f) { var v = g.Select(f).ToList(); var m = v.Average(); return $"{m:0.0}+-{Math.Sqrt(v.Sum(x => (x - m) * (x - m)) / (v.Count - 1) / v.Count):0.0}"; }
                Console.WriteLine($"{g.Key,-46} {M(s => s.SmallHours),13} {M(s => s.BigHours),13} {M(s => s.CiHours),13} {M(s => s.LongerHours),13} {M(s => s.SmallP90),11} {M(s => s.BigP90),11} {M(s => s.BigMax),11} {M(s => s.OverHostHours),12} {(g.Sum(s => s.Promises) is var n and > 0 ? $"{g.Sum(s => s.Kept)}/{n}" : "-"),12} {g.Max(s => s.WorstLateMin),8:0} {g.Sum(s => s.LateMinutes),8:0}   short p90 {M(s => s.ShortP90)} min, within 1 min {M(s => s.ShortWithinMinute * 100)}% (n {g.Average(s => s.Short):0})   worst peaks {g.Max(s => s.WorstHostPct):0}% of physical (whole hold peaks {g.Max(s => s.WorstHostPctFull):0}%), over the earlyoom floor {M(s => s.FloorHours)} h");
            }
        }
        if (settings.Any(s => s.Crowd))
            foreach (var s in scores.Where(s => s.StretchP50 > 0))
                Console.WriteLine($"crowd {s.Work,-12} {s.Setting,-34} runs took {s.StretchP50:0.00} (p50) {s.StretchP90:0.00} (p90) of their time, {s.LongerHours:0.0} h longer in all; short ones started within a minute: {s.ShortWithinMinute * 100:0}%");
        foreach (var w in works.Where(w => !shaken.Contains(w)))
        {
            Console.WriteLine($"\n## {w}   (waits in minutes; small | big = 5 GB or 8 cores and more)");
            Console.WriteLine($"{"setting",-46} {"n",5} {"p50",5} {"p90",6} {"max",5} {"hours",6} | {"n",4} {"p50",5} {"p90",6} {"max",5} {"hours",6} | {"kept",9} {"late",5} | {"over h",6} {"times",5} | {"idle GBh",8} {"idle ch",7} | {"ci h",5} {"left",4}");
            foreach (var s in scores.Where(s => s.Work == w))
                Console.WriteLine($"{s.Setting,-46} {s.Small,5} {s.SmallP50,5:0.0} {s.SmallP90,6:0.0} {s.SmallMax,5:0} {s.SmallHours,6:0.0} | {s.Big,4} {s.BigP50,5:0.0} {s.BigP90,6:0.0} {s.BigMax,5:0} {s.BigHours,6:0.0} | {(s.Promises == 0 ? "-" : $"{s.Kept}/{s.Promises}"),9} {s.WorstLateMin,5:0} | {s.OverHostHours,6:0.00} {s.OverHostTimes,5} | {s.IdleGbHours,8:0} {s.IdleCoreHours,7:0} | {s.CiHours,5:0.0} {s.Unserved,4}");
            if (w == "recorded")
                foreach (var s in scores.Where(s => s.Work == w))
                {
                    Console.WriteLine($"   {s.Setting}: hours waited, recorded -> played: " + string.Join("  ", s.PerHost.Select(h => $"{h.Key} {h.Value.Rec:0.0}->{h.Value.Sim:0.0} (n {h.Value.N})")));
                    Console.WriteLine($"   calibration (scheduling.md §13 E3; recorded -> played):");
                    foreach (var line in Calibration(s)) Console.WriteLine("     " + line);
                }
        }
        return 0;
    }

    static List<RunRecord> Load(string path)
    {
        var runs = new Dictionary<string, RunRecord>(StringComparer.Ordinal);
        foreach (var l in File.ReadLines(path))
            try { if (l.Length > 0 && JsonSerializer.Deserialize<RunSummary>(l) is { } s) runs[s.Id] = s.ToRecord(); }
            catch (JsonException) { }
        return [.. runs.Values];
    }

    /// <summary>fleet-ci-holds' record of each CI job that ran (repository:workflow/job → when it ended, how long it ran), from --ci files.</summary>
    static Dictionary<string, List<(DateTime Ended, double Wall)>> CiWalls = [];
    /// <summary>Runs (id prefix or `agent=` label) whose replayed wait is printed, one line per play.</summary>
    static readonly List<string> Trace = [];

    static Dictionary<string, List<(DateTime Ended, double Wall)>> LoadCi(List<string> files)
    {
        var all = new Dictionary<string, List<(DateTime, double)>>(StringComparer.Ordinal);
        foreach (var f in files)
            foreach (var l in File.ReadLines(f))
                try
                {
                    using var d = JsonDocument.Parse(l);
                    var e = d.RootElement;
                    if (!e.TryGetProperty("job", out var job) || !e.TryGetProperty("start", out var start) || !e.TryGetProperty("wall", out var wall)) continue;
                    var w = wall.GetDouble();
                    if (w <= 0) continue;
                    var key = job.GetString()!;
                    (all.TryGetValue(key, out var x) ? x : all[key] = []).Add((DateTime.UnixEpoch.AddSeconds(start.GetDouble() + w), w));
                }
                catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException) { }
        foreach (var x in all.Values) x.Sort((a, b) => a.Item1.CompareTo(b.Item1));
        return all;
    }

    static string? LabelOf(RunRecord r, string key) => r.Labels is { } l && l.TryGetValue(key, out var v) ? v : null;
    static DateTime EndOf(RunRecord r) => r.IsFinished ? r.HeartbeatUtc : DateTime.MaxValue;

    /// <summary>The recorded work of every machine as jobs; a fleet-run job that waited on one machine and moved is one job, at its first arrival.</summary>
    static List<Job> Recorded(IReadOnlyList<Machine> machines, DateTime from, DateTime to)
    {
        var all = new List<Job>();
        for (var m = 0; m < machines.Count; m++)
            foreach (var r in machines[m].Runs)
            {
                if (r.QueuedUtc is not { } q || q >= to || r.ParentId is not null || r.Queue is not (null or "default")) continue;
                if (r.AdmittedUtc is null && (!r.IsFinished || q < from)) continue;
                if (r.AdmittedUtc is { } && (EndOf(r) <= from || EndOf(r) < r.AdmittedUtc)) continue;
                var before = r.AdmittedUtc <= from;
                var wall = r.WallSeconds ?? 0;
                all.Add(new Job
                {
                    R = r, Home = m, Movable = LabelOf(r, "frun") is not null && LabelOf(r, "pin") is null && !r.Hold,
                    Arrives = before ? r.AdmittedUtc!.Value : q, Running = before || (r.Hold && (r.HeldRunning || (r.Detached && r.AdmittedUtc - q < TimeSpan.FromSeconds(1)))),
                    Ran = r.AdmittedUtc is { } a ? r.IsFinished ? r.HeartbeatUtc - a : TimeSpan.FromDays(365) : TimeSpan.Zero,
                    NeedMb = r.MemNeedMb ?? (r.PeakMemMb > 0 ? r.PeakMemMb : 0),
                    UseCores = wall > 0 && r.CpuSeconds > 0 ? r.CpuSeconds / wall : 0,
                    Left = r.AdmittedUtc is null ? r.HeartbeatUtc - q : null,
                    Recorded = r.AdmittedUtc is { } ad ? ad - q : TimeSpan.Zero,
                    Real = !before,
                });
            }
        return all;
    }

    /// <summary>With a placement that moves jobs, a fleet-run's waits on several machines are one wait for one job.</summary>
    static List<Job> Merged(List<Job> all)
    {
        var byRun = all.Where(j => j.Movable && !j.Running).GroupBy(j => LabelOf(j.R, "frun") + "|" + LabelOf(j.R, "agent")).Where(g => g.Count() > 1);
        var gone = new HashSet<Job>();
        foreach (var g in byRun)
        {
            var served = g.Where(j => j.Left is null).OrderBy(j => j.Arrives).ToList();
            foreach (var left in g.Where(j => j.Left is not null))
            {
                var next = served.FirstOrDefault(s => s.Arrives >= left.Arrives - TimeSpan.FromMinutes(1));
                if (next is null) continue;
                if (left.Arrives < next.Arrives) { next.Recorded += next.Arrives - left.Arrives; next.Arrives = left.Arrives; }
                gone.Add(left);
            }
        }
        return [.. all.Where(j => !gone.Contains(j))];
    }

    /// <summary>
    /// recorded | dense1.5 | dense2 (arrivals that much closer, work as long) | burst30 (30 recorded tests at once, in each day's busiest hour) |
    /// bigsmall (a 12 GB, 16 core job every 2 hours in a steady stream of small ones; nothing recorded) | over1.5 (work takes 1.5 times the
    /// memory and time, predictions unchanged) | away (the first machine takes nothing for 2 hours each day, its movable work goes elsewhere).
    /// </summary>
    static List<Job> Workloads(string work, List<Job> jobs, IReadOnlyList<Machine> machines, DateTime from)
    {
        var rnd = new Random(20261220);
        if (work.StartsWith("dense", StringComparison.Ordinal))
        {
            var k = double.Parse(work[5..], CultureInfo.InvariantCulture);
            foreach (var j in jobs.Where(j => j.Real)) j.Arrives = from + (j.Arrives - from) / k;
        }
        // the same work, each arrival moved by up to a minute: how much of a difference between two settings is chance
        if (work.StartsWith("shake", StringComparison.Ordinal))
        {
            var parts = work[5..].Split('x');
            var dice = new Random(int.Parse(parts[0], CultureInfo.InvariantCulture));
            foreach (var j in jobs.Where(j => j.Real)) j.Arrives += TimeSpan.FromSeconds(dice.NextDouble() * 60);
            // "shake3x1.5": and every run takes 1.5 times as long as its history says
            if (parts.Length > 1)
            {
                var k = double.Parse(parts[1], CultureInfo.InvariantCulture);
                foreach (var j in jobs.Where(j => j.Real && !j.R.Hold)) j.Ran *= k;
            }
        }
        if (work.StartsWith("over", StringComparison.Ordinal))
        {
            var k = double.Parse(work[4..], CultureInfo.InvariantCulture);
            foreach (var j in jobs.Where(j => j.Real && !j.R.Hold)) { j.NeedMb = (long)(j.NeedMb * k); j.Ran *= k; }
        }
        if (work == "burst30")
        {
            var pool = jobs.Where(j => j.Real && !j.R.Hold && j.Left is null && j.Ran < TimeSpan.FromMinutes(40) && LabelOf(j.R, "kind") is "test").ToList();
            foreach (var day in jobs.Where(j => j.Real).GroupBy(j => j.Arrives.Date).Where(d => d.Count() > 200).ToList())
            {
                var at = day.GroupBy(j => j.Arrives.Hour).MaxBy(h => h.Count())!.Key;
                for (var i = 0; i < 30 && pool.Count > 0; i++) jobs.Add(Copy(pool[rnd.Next(pool.Count)], day.Key.AddHours(at).AddSeconds(i), $"b{day.Key:dd}{i:00}"));
            }
        }
        if (work == "bigsmall")
        {
            var keep = jobs.Where(j => j.R.Hold && LabelOf(j.R, "kind") == "container" && !j.Real).ToList();
            var start = from;
            Job Make(string id, DateTime at, double cores, long mem, double minutes) => new()
            {
                Home = 0, Movable = true, Arrives = at, Ran = TimeSpan.FromMinutes(minutes), NeedMb = (long)(mem * 0.8), UseCores = cores,
                R = new RunRecord
                {
                    Id = id, Command = "x", Args = [], AdmittedCores = cores, AdmittedMemMb = mem, Labels = new SortedDictionary<string, string> { ["kind"] = "test", ["frun"] = id },
                    Prediction = new History.Prediction { MemMb = mem, Cores = cores, MedianWallSeconds = minutes * 60, WallSeconds = minutes * 75 },
                },
            };
            for (var i = 0; i < 24 * 40; i++) keep.Add(Make($"s{i:0000}", start.AddMinutes(1.5 * i + rnd.NextDouble()), 1 + rnd.Next(4), 1024 + 256 * rnd.Next(9), 4 + rnd.NextDouble() * 16));
            for (var i = 0; i < 12; i++) keep.Add(Make($"g{i:00}", start.AddMinutes(30 + 120 * i), 16, 12 * 1024, 20));
            return keep;
        }
        return jobs;
    }

    static Job Copy(Job j, DateTime at, string id)
    {
        var r = JsonSerializer.Deserialize<RunSummary>(JsonSerializer.Serialize(RunSummary.From(j.R)))!.ToRecord();
        r.Id = id + r.Id;
        if (r.Labels is { } l) { l["frun"] = id; l.Remove("session"); l.Remove("btproc"); }
        return new Job { R = r, Home = j.Home, Movable = j.Movable, Arrives = at, Ran = j.Ran, NeedMb = j.NeedMb, UseCores = j.UseCores, Recorded = j.Recorded };
    }

    static readonly string[] ChainLabels = ["session", "btproc", "task"];

    /// <summary>One agent's jobs follow one another: submitted the same gap after the one before it ended (see <see cref="Simulator"/>).</summary>
    static List<Job> Chain(List<Job> jobs)
    {
        var first = new List<Job>();
        var chains = new Dictionary<string, List<Job>>(StringComparer.Ordinal);
        DateTime End(Job j) => j.Arrives + (j.Left ?? j.Recorded + j.Ran);
        foreach (var j in jobs.OrderBy(j => j.Arrives).ThenBy(j => j.R.Id, StringComparer.Ordinal))
        {
            var label = ChainLabels.FirstOrDefault(l => LabelOf(j.R, l) is not null);
            if (j.Running || j.R.Hold || label is null) { first.Add(j); continue; }
            var key = label + "=" + LabelOf(j.R, label);
            if (!chains.TryGetValue(key, out var before)) chains[key] = before = [];
            var previous = before.Where(b => End(b) <= j.Arrives).MaxBy(End);
            if (previous is null) first.Add(j); else previous.Followers.Add((j, j.Arrives - End(previous)));
            before.Add(j);
        }
        return first;
    }

    static string KeyOf(RunRecord r) => LabelOf(r, "size.shape") is { } shape ? $"{LabelOf(r, "repo")}|{shape}" : r.Group ?? r.Command;

    static long Ceil256(double mb) => (long)Math.Ceiling(mb / 256) * 256;

    /// <summary>The booking and the prediction a job has under a setting, from the ones it was recorded with (× 1.1, and the change factor).</summary>
    static (double Cores, long MemMb, History.Prediction? Prediction) Booking(Job j, Setting s, Dictionary<string, List<(DateTime Ended, long Peak)>> past, Dictionary<string, List<(DateTime Ended, long Peak)>> needs,
        Dictionary<string, List<(DateTime Ended, double Wall)>> walls)
    {
        var (cores, mem, p) = (j.R.AdmittedCores ?? 1, j.R.AdmittedMemMb ?? 1024, j.R.Prediction);
        if (j.R.Hold)
        {
            if (!s.Jobs || LabelOf(j.R, "kind") != "ci" || LabelOf(j.R, "agent")?.Split(':', 3) is not ["ci", _, var job]) return (cores, mem, null);
            var known = past.TryGetValue(job, out var l) ? l.Where(x => x.Ended <= j.Arrives).Select(x => (double)x.Peak).TakeLast(History.Depth).Order().ToList() : [];
            // History.PredictJob: the p90 and median of how long the job lasted, beside its memory
            var lasted = walls.TryGetValue(job, out var w) ? w.Where(x => x.Ended <= j.Arrives).Select(x => x.Wall).TakeLast(History.Depth).Order().ToList() : [];
            return (cores, mem, known.Count < History.MinRuns ? null : new History.Prediction
            {
                Source = "job", Runs = known.Count, MemMb = Math.Max((long)Math.Ceiling(known[(int)Math.Ceiling(0.9 * known.Count) - 1] * 1.25), mem / 4),
                WallSeconds = lasted.Count == 0 ? 0 : Math.Round(lasted[(int)Math.Ceiling(0.9 * lasted.Count) - 1]),
                MedianWallSeconds = lasted.Count == 0 ? 0 : Math.Round(lasted[(lasted.Count - 1) / 2]),
            });
        }
        if (s.Sizes != "recorded" && j.R.AskedMemMb is { } asked && asked > 0)
        {
            mem = asked;
            if (s.Sizes == "past25" && needs.TryGetValue(KeyOf(j.R), out var n) && n.Where(x => x.Ended <= j.Arrives).TakeLast(History.Depth).Select(x => x.Peak).ToList() is { Count: >= 5 } last)
                mem = Math.Min(asked, Ceil256(last.Max() * 1.25));
        }
        if (p is not { MemMb: > 0 }) return (cores, mem, p);
        if (p.Source == "few" || j.R.Id.Length < 8) return (cores, mem, p);
        var scale = s.Headroom / 1.1 / (s.Factor ? 1 : Math.Max(1, p.Factor));
        var predicted = Ceil256(p.MemMb * scale);
        var booked = mem == p.MemMb ? predicted : mem > p.MemMb ? Math.Max(predicted, mem) : Math.Min(mem, predicted);
        return (cores, booked, new History.Prediction
        {
            Source = p.Source, Runs = p.Runs, Cores = p.Cores, MedianWallSeconds = p.MedianWallSeconds, WallSeconds = p.WallSeconds, Factor = p.Factor,
            MemMb = s.Judge > 0 ? Ceil256(p.MemMb * scale / s.Headroom * s.Judge) : predicted, RestPeakMb = p.RestPeakMb?.Select(x => (long)(x * (s.Factor ? 1 : 1 / Math.Max(1, p.Factor)))).ToArray(),
        });
    }

    enum Kind { End, Away, Arrive, Leave, Pass }

    sealed class Side
    {
        public required Machine M;
        public required NamedQueue Queue;
        public readonly List<Job> Live = [];
        public DateTime PassDue, AwayUntil;
        public bool Over;
        public double FreeMem, FreeCores;
        public CoreTarget? Target;
        public double LostNow;
    }

    static Score Play(IReadOnlyList<Machine> machines, Setting s, string work, DateTime from, DateTime to)
    {
        var moves = s.Place != "recorded";
        var jobs = Recorded(machines, from, to);
        if (moves) jobs = Merged(jobs);
        jobs = Workloads(work, jobs, machines, from);
        var past = new Dictionary<string, List<(DateTime, long)>>(StringComparer.Ordinal);
        foreach (var r in machines.SelectMany(m => m.Runs).Where(r => r.Hold && r.IsFinished && r.PeakMemMb > 0 && LabelOf(r, "kind") == "ci").OrderBy(r => r.HeartbeatUtc))
            if (LabelOf(r, "agent")?.Split(':', 3) is ["ci", _, var job])
                (past.TryGetValue(job, out var l) ? l : past[job] = []).Add((r.HeartbeatUtc, r.PeakMemMb));

        // how long each CI job's holds lasted, as tman's job history files them (History.RecordJob: admitted to ended)
        var walls = new Dictionary<string, List<(DateTime Ended, double Wall)>>(StringComparer.Ordinal);
        if (s.CiWall != "none")
            foreach (var r in machines.SelectMany(m => m.Runs).Where(r => r.Hold && r.IsFinished && r.AdmittedUtc is not null && r.PeakMemMb > 0 && LabelOf(r, "kind") == "ci").OrderBy(r => r.HeartbeatUtc))
                if (LabelOf(r, "agent")?.Split(':', 3) is ["ci", _, var job] && !(s.CiWall == "ndjson" && CiWalls.ContainsKey(job)))
                    (walls.TryGetValue(job, out var l) ? l : walls[job] = []).Add((r.HeartbeatUtc, (r.HeartbeatUtc - r.AdmittedUtc!.Value).TotalSeconds));
        if (s.CiWall == "ndjson")
            foreach (var (job, l) in CiWalls) walls[job] = l;

        var needs = new Dictionary<string, List<(DateTime, long)>>(StringComparer.Ordinal);
        foreach (var r in machines.SelectMany(m => m.Runs).Where(r => !r.Hold && r.IsFinished && r.AdmittedUtc is not null && (r.MemNeedMb ?? r.PeakMemMb) > 0).OrderBy(r => r.HeartbeatUtc))
            (needs.TryGetValue(KeyOf(r), out var l) ? l : needs[KeyOf(r)] = []).Add((r.HeartbeatUtc, r.MemNeedMb ?? r.PeakMemMb));

        var sides = machines.Select(m => new Side
        {
            M = m, Queue = new NamedQueue("q", m.Cores, (long)(m.MemMb * s.Budget), TimeSpan.FromDays(1), 1, 1024) { BackfillUntil = s.Backfill },
        }).ToList();
        var events = new PriorityQueue<(Kind Kind, Job? Job, int Side), (DateTime At, int Order, int Seq)>();
        var seq = 0;
        var stretch = new List<double>();
        void At(DateTime at, Kind kind, Job? j, int side = -1) => events.Enqueue((kind, j, side), (at, (int)kind, seq++));
        foreach (var j in Chain(jobs)) At(j.Arrives, Kind.Arrive, j);
        var horizon = jobs.Where(j => j.Real).Select(j => j.Arrives).DefaultIfEmpty(from).Max() + TimeSpan.FromHours(12);
        if (work == "away") for (var d = from.Date; d < horizon; d = d.AddDays(1)) if (d.AddHours(18) > from) At(d.AddHours(18), Kind.Away, null, 0);

        var small = new List<double>(); var big = new List<double>(); var shortRuns = new List<double>(); var ci = 0.0; var perHost = machines.ToDictionary(m => m.Name, _ => (Rec: 0.0, Sim: 0.0, N: 0));
        var waits = new Dictionary<string, List<(double Rec, double Sim)>>(StringComparer.Ordinal);
        int promises = 0, kept = 0, times = 0, unserved = 0; double longer = 0, lateSum = 0; double late = 0, over = 0, idleGb = 0, idleCores = 0;
        double worstPct = 0, worstPctFull = 0, floorHours = 0;
        var priority = s.CiHeadStart > TimeSpan.Zero ? new QueuePriority("ci", s.CiHeadStart) : null;
        using var pass = Admission.UsePassPriority(priority);
        DateTime now = default;
        var changed = false;
        t_now = default;
        while (events.TryDequeue(out var e, out var key) && key.At <= horizon)
        {
            if (now != default && key.At > now && now >= from)
            {
                var h = (key.At - now).TotalHours;
                foreach (var side in sides)
                {
                    var held = Simulator.MeasuredBaselineMb + side.Live.Where(j => j.Live!.AdmittedUtc is not null).Sum(j => j.NeedMb);
                    if (held > side.M.HostMb) { over += h; if (!side.Over) times++; }
                    side.Over = held > side.M.HostMb;
                    var admittedNow = side.Live.Where(j => j.Live!.AdmittedUtc is not null).ToList();
                    var real = Simulator.MeasuredBaselineMb + admittedNow.Sum(j => j.Live!.Hold ? (long)(j.NeedMb * Math.Min(1, s.HoldPeak)) : j.NeedMb);
                    worstPct = Math.Max(worstPct, 100.0 * real / side.M.HostMb);
                    worstPctFull = Math.Max(worstPctFull, 100.0 * held / side.M.HostMb);
                    if (real > 0.9 * side.M.HostMb) floorHours += h;
                    if (now < to && side.Live.Any(j => j.Live!.AdmittedUtc is null)) { idleGb += h * Math.Max(0, side.FreeMem) / 1024; idleCores += h * Math.Max(0, side.FreeCores); }
                }
            }
            t_now = now = key.At;
            // a planned end that no longer counts changes nothing, so no machine looks at its line for it
            var stale = e.Kind == Kind.End && s.Crowd && e.Side != e.Job!.Plan;
            changed |= !stale;
            switch (e.Kind)
            {
                case Kind.End when stale: break;
                case Kind.End:
                    if (s.Crowd && e.Job!.Real && e.Job.Arrives >= from && !e.Job.Running)
                    {
                        var took = now - e.Job.Live!.AdmittedUtc!.Value;
                        longer += (took - e.Job.Ran).TotalHours;
                        if (!e.Job.R.Hold && e.Job.Ran > TimeSpan.FromSeconds(10)) stretch.Add(took / e.Job.Ran);
                    }
                    sides[e.Job!.On].Live.Remove(e.Job);
                    foreach (var (next, gap) in e.Job.Followers) At(now + gap, Kind.Arrive, next);
                    break;
                case Kind.Away: sides[0].AwayUntil = now + TimeSpan.FromHours(2); At(sides[0].AwayUntil, Kind.Pass, null, 0); break;
                case Kind.Leave when e.Job!.Live!.AdmittedUtc is null:
                    sides[e.Job.On].Live.Remove(e.Job); unserved++;
                    foreach (var (next, gap) in e.Job.Followers) At(now + gap, Kind.Arrive, next);
                    break;
                case Kind.Arrive:
                    Arrive(e.Job!);
                    break;
            }
            if (events.TryPeek(out _, out var upcoming) && upcoming.At == now || !changed) continue;
            changed = false;
            for (var i = 0; i < sides.Count; i++)
            {
                var side = sides[i];
                if (now < side.AwayUntil) continue;
                if (s.Crowd) Share(side);
                var begun = PassOver(side);
                foreach (var j in begun)
                {
                    if (s.Crowd) (j.Rest, j.Since, j.Speed) = (Takes(j), now, 0);
                    else At(now + Takes(j), Kind.End, j);
                    if (!s.Crowd && j.Real && j.Arrives >= from) longer += (Takes(j) - j.Ran).TotalHours;
                    if (j.Running || !j.Real || j.Arrives < from) continue;
                    var waited = (now - j.Joined).TotalMinutes;
                    if (Trace.Count > 0 && Trace.Any(t => j.R.Id.StartsWith(t, StringComparison.Ordinal) || t == "agent=" + LabelOf(j.R, "agent")))
                        lock (Trace) Console.Error.WriteLine($"trace {s.Name} {work} {j.R.Id} {LabelOf(j.R, "agent")} on {machines[j.On].Name}: waited {waited:0.0} min (recorded {j.Recorded.TotalMinutes:0.0} on {machines[j.Home].Name})");
                    if (j.PromisedBy is { } by && !j.Owed)
                    {
                        promises++;
                        if (now <= by + Simulator.PassEvery) kept++; else { late = Math.Max(late, (now - by).TotalMinutes); lateSum += (now - by).TotalMinutes; }
                    }
                    var cohort = $"{machines[j.Home].Name} {CohortOf(j.R.Hold, !j.R.Hold && IsBig(j), j.Live!.Prediction?.MedianWallSeconds)}";
                    if (!waits.TryGetValue(cohort, out var cw)) waits[cohort] = cw = [];
                    cw.Add((j.Recorded.TotalMinutes, waited));
                    if (j.R.Hold) { ci += waited / 60; continue; }
                    (IsBig(j) ? big : small).Add(waited);
                    if (j.Live!.Prediction is { MedianWallSeconds: > 0 and <= 180 }) shortRuns.Add(waited);
                    var h = perHost[machines[j.Home].Name];
                    perHost[machines[j.Home].Name] = (h.Rec + j.Recorded.TotalHours, h.Sim + waited / 60, h.N + 1);
                }
                if (s.Crowd && begun.Count > 0) Share(side);
                if (side.PassDue <= now && side.Live.Any(j => j.Live!.AdmittedUtc is null)) { side.PassDue = now + Simulator.PassEvery; At(side.PassDue, Kind.Pass, null, i); }
            }
        }
        unserved += sides.Sum(x => x.Live.Count(j => j.Live!.AdmittedUtc is null && !j.R.Hold && j.Left is null));
        double P(List<double> l, double p) { if (l.Count == 0) return 0; l.Sort(); return l[Math.Clamp((int)Math.Ceiling(p * l.Count) - 1, 0, l.Count - 1)]; }
        return new Score(s.Name, work, small.Count, P(small, .5), P(small, .9), P(small, 1), small.Sum() / 60, big.Count, P(big, .5), P(big, .9), P(big, 1), big.Sum() / 60,
            promises, kept, late, over, times, idleGb, idleCores, ci, unserved, perHost) { LongerHours = longer, LateMinutes = lateSum, StretchP50 = P(stretch, .5), StretchP90 = P(stretch, .9),
              Short = shortRuns.Count, ShortP90 = P(shortRuns, .9), ShortWithinMinute = shortRuns.Count == 0 ? 0 : shortRuns.Count(w => w <= 1) / (double)shortRuns.Count,
              WorstHostPct = worstPct, WorstHostPctFull = worstPctFull, FloorHours = floorHours, Waits = waits };

        // by what it was recorded to book, so that a setting that books it smaller does not move it to the other class
        static bool IsBig(Job j) => (j.R.AdmittedMemMb ?? 0) >= 5120 || (j.R.AdmittedCores ?? 0) >= 8;

        void Arrive(Job j)
        {
            var (cores, mem, prediction) = Booking(j, s, past, needs, walls);
            j.Live = new RunRecord
            {
                Id = j.R.Id, Command = j.R.Command, Args = [], Queue = "q", State = RunState.Queued, Group = j.R.Group, Labels = j.R.Labels, Hold = j.R.Hold,
                HeldRunning = j.Running, Service = j.R.Service, Exclusive = j.R.Exclusive, Reserve = j.R.Reserve, Prediction = prediction,
                AdmittedCores = cores, AdmittedMemMb = mem, RunnerPid = Environment.ProcessId, QueuedUtc = now, StartedUtc = now,
            };
            j.Joined = now;
            j.On = moves && j.Movable ? Choose(j) : j.Home;
            var side = sides[j.On];
            side.Live.Add(j);
            if (!j.Real || j.Arrives < from && j.Running) 
            {
                j.Live.AdmittedUtc = now; j.Live.State = RunState.Running;
                if (s.Crowd) (j.Rest, j.Since, j.Speed) = (j.Ran, now, 0); else At(now + j.Ran, Kind.End, j);
            }
            else
            {
                At(now + Admission.StarvationBound, Kind.Pass, null, j.On);
                if (j.Left is { } left && !(moves && j.Movable)) At(now + left, Kind.Leave, j);
            }
            if (s.Big > 0 && !j.Running && !j.R.Hold && (mem >= s.Big * side.M.MemMb || cores >= s.Big * side.M.Cores))
            {
                var earliest = Promises.Earliest(Claim(j), Standing(side, null), Room(side), now);
                var by = now + s.Within;
                j.PromisedBy = earliest is { } x && x > by ? x : earliest is null ? null : by;
            }
        }

        // what a job really wants of the cores: not its booking and not what anyone predicts
        double Wants(Job j) => j.UseCores > 0 ? j.UseCores : Math.Min(j.R.AdmittedCores ?? 0, j.R.PeakCores) * (j.R.Hold ? s.HoldPeak : 1);

        // shares the machine's cores out among what runs now, and plans each end anew where that changes its speed
        void Share(Side side)
        {
            var on = side.Live.Where(j => j.Live!.AdmittedUtc is not null).ToList();
            side.LostNow = Lost(on.Sum(Wants) / side.M.Cores);
            foreach (var j in on)
            {
                // a service or an agent's hold lasts as long as it is wanted, however slow
                var speed = j.R.Hold && LabelOf(j.R, "kind") != "ci" ? 1 : 1 - side.LostNow;
                if (j.Speed > 0 && Math.Abs(speed - j.Speed) < 0.005) continue;
                j.Rest -= (now - j.Since) * j.Speed;
                if (j.Rest < TimeSpan.Zero) j.Rest = TimeSpan.Zero;
                (j.Since, j.Speed) = (now, speed);
                At(now + j.Rest / speed, Kind.End, j, ++j.Plan);
            }
        }

        int Choose(Job j)
        {
            // where it starts now, else where it is projected to start first ("finish": to end first); its recorded machine wins a tie
            var best = j.Home; DateTime? at = null;
            foreach (var i in Enumerable.Range(0, sides.Count).OrderBy(i => i == j.Home ? 0 : 1))
            {
                var side = sides[i];
                if (now < side.AwayUntil || i != j.Home && InUse(i) || (j.Live!.AdmittedMemMb ?? 0) > side.M.MemMb * 0.8 || (j.Live.AdmittedCores ?? 0) > side.M.Cores) continue;
                var t = Promises.Earliest(Claim(j), Standing(side, j, waiting: true), Room(side), now);
                if (t is { } y && y + (s.Place.StartsWith("finish", StringComparison.Ordinal) ? Lasts(j, i) : default) is var x && (at is null || x < at)) (best, at) = (i, x);
            }
            return best;
        }

        bool InUse(int machine) => s.Lent is { } all && all.Any(l => l.Name == sides[machine].M.Name && !(now.Hour >= l.From && now.Hour < l.Until));
        double Speed(int machine) => machine == 0 ? 1 : s.Slow;
        // what fleet-run would know: the median its history gives, as long as it took here
        TimeSpan Lasts(Job j, int on) => TimeSpan.FromSeconds(j.Live!.Prediction?.MedianWallSeconds is > 0 and var w ? w : 300) * (Speed(on) / Speed(j.Home));
        TimeSpan Takes(Job j) => j.Ran * (Speed(j.On) / Speed(j.Home));
        // a waiting job another machine would end sooner, by more than a minute, than the one it waits on
        bool Sooner(Job j, int there) => s.Place == "any" || Promises.Earliest(Claim(j), Standing(sides[j.On], j, waiting: true), Room(sides[j.On]), now) is var at
            && (at is not { } x || now + Lasts(j, there) + TimeSpan.FromMinutes(1) < x + Lasts(j, j.On));

        Promises.Claim Claim(Job j)
        {
            var c = Tman.Measured.CandidateCost(j.Live!, Admission.CostOf(j.Live!));
            var p90 = j.Live!.Prediction?.WallSeconds is > 0 and var w ? TimeSpan.FromSeconds(w) : (TimeSpan?)null;
            return new Promises.Claim(j.Live.Id, c.Cores, c.MemMb, c.Slots, p90, j.PromisedBy);
        }

        Promises.Room Room(Side side) => new(side.Queue.Cores, side.Queue.MemMb - Simulator.MeasuredBaselineMb - (long)(s.Margin * side.Queue.MemMb), null);

        // what stands on a machine now, each with the moment it is predicted to be gone
        List<Promises.Standing> Standing(Side side, Job? but, bool waiting = false)
        {
            var l = new List<Promises.Standing>();
            foreach (var j in side.Live.Where(j => j != but && j.Live!.AdmittedUtc is not null))
            {
                var (c, m) = Charge(j, now);
                l.Add(new(j.Live!.Id, c, m, 0, Admission.Undrainable(j.Live) ? null : EndP90(j)));
            }
            if (waiting)
                foreach (var j in side.Live.Where(j => j != but && j.Live!.AdmittedUtc is null))
                {
                    var c = Claim(j);
                    l.Add(new(j.Live!.Id, c.Cores, c.MemMb, 0, c.P90 is { } d ? now + d : null));
                }
            return l;
        }

        // each promised run's projected start, with the newcomer in place, is no later than its moment; one whose moment is lost already is not moved further
        bool LeavesThePromises(Job j, List<Promises.Claim> promised, List<Promises.Standing> standing, Promises.Room room)
        {
            var c = Claim(j);
            var with = new List<Promises.Standing>(standing) { new(c.Id, c.Cores, c.MemMb, 0, !j.Live!.Hold && c.P90 is { } d ? now + d : null) };
            foreach (var p in promised)
            {
                if (p.Id == c.Id || c.By is { } own && own <= p.By) continue;
                var at = Promises.Earliest(p, with, room, now);
                if (at is { } x && x <= p.By) continue;
                if (Promises.Earliest(p, standing, room, now) is not { } was || was <= p.By || at is null || at > was) return false;
            }
            return true;
        }

        DateTime? EndP90(Job j) => j.Live!.Prediction?.WallSeconds is > 0 and var w && j.Live.AdmittedUtc!.Value.AddSeconds(w) is var end && end > now ? end
            : s.Again > 0 && !j.Live.Hold ? now + TimeSpan.FromMinutes(Math.Max(2, s.Again * (now - j.Live.AdmittedUtc!.Value).TotalMinutes)) : null;

        (double Cores, long MemMb) Charge(Job j, DateTime at)
        {
            var r = j.Live!;
            var age = at - r.AdmittedUtc!.Value;
            var booked = (r.AdmittedCores ?? 0, r.AdmittedMemMb ?? 0);
            if (!s.Measured) return booked;
            var cores = j.UseCores > 0 ? j.UseCores : Math.Min(booked.Item1, Math.Max(0.1, j.R.PeakCores));
            if (r.Hold)
            {
                // a hold nobody has sampled yet is charged as tman charges it (Measured.ToComeMb): what its work may still take, a quarter of it
                // once settled; before the calibration it was charged its whole booking for its whole life
                if (j.NeedMb <= 0 && s.HoldPeak >= 1) return booked;
                var expected = r.Prediction is { Source: "job" } p ? Math.Min(booked.Item2, p.MemMb) : booked.Item2;
                var container = LabelOf(r, "kind") == "container";
                var rest = Math.Max(0, expected - j.NeedMb);
                var settled = (s.Jobs && container) || age >= Tman.Measured.HoldSettle;
                if (settled && s.Jobs && age >= HoldUsage.LevelAfter) rest = 0;
                return (Math.Min(booked.Item1, j.R.PeakCores + (settled ? 0.25 : 1) * Math.Max(0, booked.Item1 - j.R.PeakCores)), (long)(j.NeedMb * Math.Min(1, s.HoldPeak)) + (settled ? rest / 4 : rest));
            }
            if (age < Tman.Measured.Warmup) return (booked.Item1, Tman.Measured.FreshClaim(r));
            return (cores, Math.Max(j.NeedMb, Tman.Measured.RestPeak(r, age) ?? booked.Item2));
        }

        List<Job> PassOver(Side side)
        {
            var started = new List<Job>();
            var waiting = side.Live.Where(j => j.Live!.AdmittedUtc is null).ToList();
            if (moves && s.Place is "any" or "finish+" && !InUse(sides.IndexOf(side)))
                foreach (var other in sides.Where(x => x != side && now >= side.AwayUntil))
                    waiting.AddRange(other.Live.Where(j => j.Movable && j.Live!.AdmittedUtc is null && (j.Live.AdmittedMemMb ?? 0) <= side.M.MemMb * 0.8 && (j.Live.AdmittedCores ?? 0) <= side.M.Cores && Sooner(j, sides.IndexOf(side))));
            if (waiting.Count == 0) { side.FreeMem = side.FreeCores = 0; return started; }
            var queue = side.Queue;
            var byId = side.Live.ToDictionary(j => j.Live!.Id);
            var live = side.Live.Select(j => j.Live!).ToList();
            var admitted = Admission.AdmittedRuns("q", live);
            if (Admission.ReservationHolder("q", live, now) is { ReservedUtc: null } holder) holder.ReservedUtc = now;
            var freeMem = queue.MemMb - Simulator.MeasuredBaselineMb - (long)(s.Margin * queue.MemMb);
            var freeCores = queue.Cores;
            foreach (var a in admitted) { var (c, mem) = Charge(byId[a.Id], now); freeCores -= c; freeMem -= mem; }
            if (s.Target > 0)
            {
                var expected = admitted.Sum(a => byId[a.Id].R.Hold ? Wants(byId[a.Id]) : Math.Max(Wants(byId[a.Id]), Tman.Measured.CandidateCost(a, Admission.CostOf(a)).Cores));
                side.Target ??= CoreTarget.At(queue.Cores, now);
                side.Target.See(new LostTime.Loss(side.LostNow, admitted.Count(a => !a.Hold)), waiting: true, expected, queue.Cores, s.Target, now);
                freeCores = CoreTarget.Free(freeCores, side.Target.Cores - queue.Cores, queue.Cores, expected);
            }
            // a run that was promised nothing and waited past backfill-until is owed the first start there is: nothing starves
            if (s.Lead > TimeSpan.Zero)
                foreach (var j in waiting.Where(j => j.PromisedBy is { } by && now >= by - s.Lead)) j.Live!.QueuedUtc = j.PromisedBy!.Value.AddDays(-2);
            if (s.Big > 0 && !s.Both && s.Lead == TimeSpan.Zero)
                foreach (var j in waiting.Where(j => j.PromisedBy is null && (!j.R.Hold ? now - j.Live!.QueuedUtc!.Value >= s.Backfill : LabelOf(j.R, "kind") == "ci" && now - j.Live!.QueuedUtc!.Value >= s.CiOwed))) (j.PromisedBy, j.Owed) = (now, true);
            var promised = waiting.Where(j => j.PromisedBy is not null && j.On == sides.IndexOf(side)).OrderBy(j => j.PromisedBy).Select(Claim).ToList();
            var standing = promised.Count > 0 ? Standing(side, null) : null;
            if (s.Big == 0)
                Admission.StampCutoffs(waiting.Where(j => j.On == sides.IndexOf(side)).Select(j => j.Live!).OrderBy(r => Admission.LineTime(r)).ThenBy(r => r.Id, StringComparer.Ordinal), null, admitted, null, queue, now);
            foreach (var j in waiting.OrderBy(j => Admission.LineTime(j.Live!)).ThenBy(j => j.Live!.Id, StringComparer.Ordinal))
            {
                var w = j.Live!;
                var guest = j.On != sides.IndexOf(side);
                if (guest) live.Add(w);
                var cost = Admission.CostOf(w);
                var real = Tman.Measured.CandidateCost(w, cost);
                Func<RunRecord, Admission.AdmissionCost, bool, bool>? fits = !s.Measured ? null : (r, c, _) => (r.Id == w.Id ? real : c) is var x && x.MemMb <= freeMem && x.Cores <= freeCores + 1e-9;
                Func<RunRecord, RunRecord?, DateTime?>? starts = !s.Measured ? null : (head, beside) =>
                {
                    var need = Tman.Measured.CandidateCost(head, Admission.CostOf(head));
                    var taken = beside is null ? default : Tman.Measured.CandidateCost(beside, Admission.CostOf(beside));
                    var (c0, m0, at) = (freeCores - taken.Cores, freeMem - taken.MemMb, now);
                    foreach (var (run, end) in admitted.Where(r => Admission.Projected(r) && !Admission.PassedIt(r, head, queue, now)).Select(r => (r, Admission.PredictedEnd(r, now))).OrderBy(x => x.Item2 ?? DateTime.MaxValue))
                    {
                        if (need.MemMb <= m0 && need.Cores <= c0 + 1e-9) return at;
                        if (end is not { } x) return null;
                        var (c, mem) = Charge(byId[run.Id], now);
                        (c0, m0, at) = (c0 + c, m0 + mem, x);
                    }
                    return need.MemMb <= m0 && need.Cores <= c0 + 1e-9 ? at : null;
                };
                var view = new LineView(queue, live, admitted)
                {
                    Room = !s.Measured ? null : new() { FreeCores = freeCores, LastingCores = freeCores, FreeMemMb = freeMem },
                    RoomAdmits = s.Measured, StartInRoom = starts,
                };
                bool ok;
                if (s.Big > 0 && s.Both)
                    ok = Promises.Keeps(Claim(j), promised, standing ?? Standing(side, null), Room(side), now)
                        && view.Decide(w, cost).Door != Door.None;
                else if (s.Big > 0 && s.Lead == TimeSpan.Zero)
                {
                    // promises replace the line's drain: a waiter starts when it fits and no promise is in its way
                    ok = (Admission.Fits(cost, admitted.Select(Admission.ChargeOf), queue) || fits?.Invoke(cost, false) == true)
                        && Promises.Keeps(Claim(j), promised, standing ?? Standing(side, null), Room(side), now);
                }
                else ok = view.Decide(w, cost).Door != Door.None
                    && (!s.Guard || standing is null || LeavesThePromises(j, promised, standing, Room(side)));
                if (!ok) { if (guest) live.Remove(w); continue; }
                if (guest) { sides[j.On].Live.Remove(j); j.On = sides.IndexOf(side); side.Live.Add(j); w.CutoffSeconds = null; }
                byId[w.Id] = j;
                (freeCores, freeMem) = (freeCores - real.Cores, freeMem - real.MemMb);
                w.AdmittedUtc = now; w.State = RunState.Running;
                admitted.Add(w); started.Add(j);
                promised.RemoveAll(p => p.Id == w.Id);
                standing?.Add(new(w.Id, real.Cores, real.MemMb, 0, Admission.Undrainable(w) ? null : EndP90(j)));
            }
            (side.FreeMem, side.FreeCores) = (freeMem, freeCores);
            return started;
        }
    }
}
