using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Tman;

/// <summary>
/// One reason admission may be closed, and how it opens again: not all at once, since the whole line would start together
/// and bring the trouble back, but one job, then two, then four, <see cref="Step"/> apart, and only then freely.
/// </summary>
public sealed class Gate
{
    public enum Phase { Open, Closed, Reopening }

    /// <summary>The time between one step of reopening and the next.</summary>
    public static readonly TimeSpan Step = TimeSpan.FromSeconds(30);
    /// <summary>How long a gate closed for the CPU waits before it tries one small job, so it cannot stay closed for nothing.</summary>
    public static readonly TimeSpan TryAfter = TimeSpan.FromMinutes(10);
    /// <summary>The most a job tried that way may be booked at.</summary>
    internal static readonly Admission.AdmissionCost Small = new(1, 1024);

    public Phase State { get; set; }
    /// <summary>Whether a pass acts on it; false while its switch only observes.</summary>
    public bool Enforced { get; set; }
    public string? Why { get; set; }
    /// <summary>It is closed for the CPU alone, where a job may be tried.</summary>
    public bool MayTry { get; set; }
    /// <summary>When it last closed from open; null while open.</summary>
    public DateTime? SinceUtc { get; set; }
    /// <summary>When the present step, or the latest try, began: admissions are counted from here.</summary>
    public DateTime? StepUtc { get; set; }
    /// <summary>Jobs the present step of reopening admits.</summary>
    public int Allow { get; set; }

    /// <summary>Moves the gate on; true when it closed, opened or took a step. <paramref name="why"/> is null when nothing is wrong.</summary>
    public bool See(string? why, bool mayTry, DateTime now)
    {
        if (why is not null)
        {
            (Why, MayTry) = (why, mayTry);
            if (State == Phase.Closed)
            {
                if (mayTry && now - StepUtc >= TryAfter) StepUtc = now;
                return false;
            }
            (State, StepUtc, Allow) = (Phase.Closed, now, 0);
            SinceUtc ??= now;
            return true;
        }
        if (State == Phase.Open || State == Phase.Reopening && now - StepUtc < Step) return false;
        (State, Allow) = State == Phase.Closed ? (Phase.Reopening, 1) : Allow < 4 ? (Phase.Reopening, Allow * 2) : (Phase.Open, 0);
        StepUtc = now;
        if (State == Phase.Open) (Why, SinceUtc, StepUtc) = (null, null, null);
        return true;
    }

    /// <summary>Whether a run costing <paramref name="cost"/> may start now, given what has started since the present step began.</summary>
    internal bool Admits(Admission.AdmissionCost cost, IEnumerable<RunRecord> all, DateTime now)
    {
        if (State == Phase.Open) return true;
        // a hold of work already running took no turn: it was there whether it was admitted or not
        var started = all.Count(r => r.AdmittedUtc >= StepUtc && !r.HeldRunning);
        if (State == Phase.Reopening) return started < Allow;
        // closed this long ago or longer, and See has just moved the step: one small job, to see whether it still hurts
        return MayTry && SinceUtc is { } since && now - since >= TryAfter && started == 0
            && cost.Cores <= Small.Cores && cost.MemMb <= Small.MemMb;
    }

    internal string Describe() => State == Phase.Reopening ? $"admitting again slowly, {Allow} more every {Canon.Duration(Step)}, after {Why}" : Why ?? "";
}

/// <summary>
/// What the watcher last judged of this side (<c>pressure.json</c> in its store). One process writes it; everyone else
/// believes it only while it is <see cref="Fresh"/>, so a watcher that dies closes nothing.
/// </summary>
public sealed class PressureState
{
    /// <summary>A stretch in which an enforced gate was not open; still going while <see cref="ToUtc"/> is null.</summary>
    public sealed record Span(DateTime FromUtc, DateTime? ToUtc);

    public DateTime AtUtc { get; set; }
    /// <summary>This side waits on memory, or is switching instead of working (<see cref="PressureJudge"/>).</summary>
    public bool Memory { get; set; }
    public bool Cpu { get; set; }
    /// <summary>It is switching instead of working, also where that keeps nothing out (<see cref="Measured.SwitchingHolds"/>) and <see cref="Cpu"/> says no.</summary>
    public bool Switching { get; set; }
    /// <summary>The share of its time the median run here stood still for want of a CPU in the last half minute (<see cref="LostTime"/>); null where nobody looks.</summary>
    public double? Lost { get; set; }
    /// <summary>Up to how many cores of expected use work starts here; null where the machine's cores are the limit.</summary>
    public CoreTarget? CoreTarget { get; set; }
    /// <summary>The target where it is only recorded (<see cref="Measured.CoreTargeted"/> "observe"), for it has to be told from one that counts.</summary>
    public CoreTarget? CoreTargetSeen { get; set; }
    /// <summary>The yielding runs that stand still most of their time, by id (<see cref="Yielding.See"/>).</summary>
    public Dictionary<string, Standing> StandsStill { get; set; } = [];
    /// <summary>Since when a run has stood still, and whether that is so long that it counts as any run (<see cref="Yielding.StarvedAfter"/>).</summary>
    public sealed class Standing
    {
        public DateTime SinceUtc { get; set; }
        public bool Starved { get; set; }
    }

    /// <summary>Closed for pressure, here or where it is shared with the other side of this computer.</summary>
    public Gate Pressure { get; set; } = new();
    /// <summary>Closed because memory in use would soon not fit (<see cref="Watcher.Expected"/>).</summary>
    public Gate Floor { get; set; } = new();
    public PressureReading? Reading { get; set; }
    /// <summary>Memory in use with every run's coming growth added (<see cref="Watcher.Expected"/>), and what it may reach; MB.</summary>
    public long? ExpectedMb { get; set; }
    public long? LimitMb { get; set; }
    /// <summary>How far the memory in use now is over <see cref="TakeBack.StopLine"/>, MB; null where it is not.</summary>
    public long? OverStopLineMb { get; set; }
    /// <summary>What every admission books, beside <see cref="LimitMb"/>. A reading only: bookings above the limit close nothing.</summary>
    public long? BookedMb { get; set; }
    public List<Span> Holds { get; set; } = [];
    /// <summary>What <see cref="TakeBack"/> has worked out for the shortage of memory going on now; null when there is none.</summary>
    public Shortage? Shortage { get; set; }
    /// <summary>The runs that stand still now (<see cref="Pause"/>), read anew at each look. While there is one nothing starts by measured room (INV-T1).</summary>
    public List<string> Paused { get; set; } = [];

    /// <summary>
    /// The share of the budget that is enough for the growth of all running work, because this watcher holds a run still when memory gets short
    /// (`growth-reserve`); null where it does not. Said by whoever would do it: an older watcher, or none, leaves it out, and then the whole
    /// growth is kept.
    /// </summary>
    public double? GrowthReserve { get; set; }

    /// <summary>
    /// The repositories whose agents' runs the gates keep out, where the machine takes room back from those only (`take-back-repos`): what may
    /// not be asked, held still or stopped is not made to wait for memory either, and starts by the bookings as without the gates. Null: everybody waits.
    /// </summary>
    public List<string>? KeepsOut { get; set; }

    /// <summary>
    /// Whether the gates may keep <paramref name="r"/> waiting (<see cref="KeepsOut"/>): of those repositories the work that gives way too, so
    /// no release and no service, nor what an admitted run waits for, which may be a CI job's.
    /// </summary>
    internal bool Reaches(RunRecord r) => KeepsOut is null || !r.Service && r.WithinRun is null && TakeBack.GivesWay(r, KeepsOut);

    /// <summary>
    /// The cores that were busy, as one reading said, and those the other surface's unbooked load took off the room then
    /// (<see cref="Capacity.OutsideOf"/>); null where that is not known. And those of them that yielding runs used; null where nobody looked, and none then.
    /// </summary>
    public sealed record BusyAt(DateTime AtUtc, double Cores, double? Outside = null, double? Yielding = null);

    /// <summary>
    /// The readings of the last <see cref="Recent"/>, and the one just before them, oldest first: how busy this side has
    /// been, not only how busy it is (docs/design/scheduling.md, A9).
    /// </summary>
    public List<BusyAt> Busy { get; set; } = [];

    /// <summary>How far back <see cref="BusyLately"/> looks. A quiet moment between two busy phases is shorter.</summary>
    public static readonly TimeSpan Recent = TimeSpan.FromSeconds(75);

    /// <summary>
    /// The cores that were busy on average over the last <see cref="Recent"/>, each reading counted until the next; null while the readings do not
    /// cover it. Not the busiest of them: on a machine of 32 with many runs that left room for 3 cores in 36 of 300
    /// looks where they were free on average, and stayed so, in 131 (2026-12-29). With a
    /// <paramref name="budget"/>, each reading is judged by the budget of its moment: what the other surface's load left less of then counts as
    /// busy, so a quiet moment there is no more room than one here. Without <paramref name="yielding"/>, what runs that yield used is left out.
    /// </summary>
    internal double? BusyLately(DateTime now, NamedQueue? budget = null, bool yielding = true)
    {
        var seen = Busy.Where(b => b.AtUtc <= now).ToList();
        if (seen.Count == 0 || seen[0].AtUtc > now - Recent || Busy[^1].AtUtc < now - Fresh) return null;
        double coreSeconds = 0;
        for (var i = 0; i < seen.Count; i++)
        {
            var (from, to) = (seen[i].AtUtc > now - Recent ? seen[i].AtUtc : now - Recent, i + 1 < seen.Count ? seen[i + 1].AtUtc : now);
            if (to > from) coreSeconds += (to - from).TotalSeconds * (seen[i].Cores - (yielding ? 0 : seen[i].Yielding ?? 0) + (budget is null ? 0 : budget.Cores - budget.CoresBeside(seen[i].Outside)));
        }
        return coreSeconds / Recent.TotalSeconds;
    }

    /// <summary>Keeps <paramref name="cores"/> as the reading of now, and drops what is no longer needed.</summary>
    internal void SawBusy(double cores, DateTime now, double? outside = null, double? yielding = null)
    {
        Busy.RemoveAll(b => b.AtUtc >= now);
        // nobody looked in between; but a watcher that takes over reads for a judge's window before its first word, and that
        // empties nothing: with short runs handing the watch on, no room past the bookings would ever last
        if (Busy.Count > 0 && Busy[^1].AtUtc < now - Fresh - PressureJudge.Window) Busy.Clear();
        Busy.Add(new(now, cores, outside, yielding is > 0 and var y ? Math.Min(y, cores) : null));
        var before = Busy.FindLastIndex(b => b.AtUtc <= now - Recent);
        if (before > 0) Busy.RemoveRange(0, before);
    }

    /// <summary>
    /// The pressure gate calls this side slowed, whether or not it holds the line for it: no start takes the booked cores
    /// past the limit meanwhile (A9).
    /// </summary>
    [JsonIgnore] public bool Slowed => Cpu || Pressure.State == Gate.Phase.Closed;

    public const string FileName = "pressure.json";
    static string FilePath => Path.Combine(Store.Root, FileName);

    /// <summary>The watcher writes every few seconds; another takes over within ten.</summary>
    public static readonly TimeSpan Fresh = TimeSpan.FromSeconds(30);

    public bool IsFresh(DateTime now) => (now - AtUtc).Duration() <= Fresh;

    internal static PressureState? Read() => Json.Read(FilePath, PressureJson.Default.PressureState);

    /// <summary>The state while it is to be believed; null when there is none, or nobody is watching.</summary>
    public static PressureState? Current(DateTime now) => Read() is { } s && s.IsFresh(now) ? s.ByTheSetting(Measured.SwitchingHolds()) : null;

    /// <summary>
    /// What a closure for switching between threads is worth here: nothing, where the setting says so (<see cref="Measured.SwitchingHolds"/>). Judged
    /// by whoever reads it, for the watcher may be an older program that does not know the setting (build3, 2027-01-01: one shut the
    /// machine for 35 minutes, 18 cores free). Closed for memory, it stays closed.
    /// </summary>
    internal PressureState ByTheSetting(bool switchingHolds)
    {
        if (switchingHolds) return this;
        (Switching, Cpu) = (Switching || Cpu, false);
        // MayTry: for the CPU alone
        if (!Memory && Pressure is { MayTry: true, State: not Gate.Phase.Open }) Pressure = new Gate { Enforced = Pressure.Enforced };
        return this;
    }

    internal static void Write(PressureState s)
    {
        Json.Write(FilePath, s, PressureJson.Default.PressureState);
        s_lately = default;
    }

    static (string Path, long At, PressureState? State) s_lately;

    /// <summary>
    /// The state as it was at most a quarter of a second ago. One pass asks how long each waiter has been in line once for
    /// every other waiter, with the queue's gate held; it reads the file once for all of them.
    /// </summary>
    internal static PressureState? Lately()
    {
        var (path, at, state) = s_lately;
        if (path == FilePath && System.Diagnostics.Stopwatch.GetElapsedTime(at) < TimeSpan.FromMilliseconds(250)) return state;
        state = Read();
        s_lately = (FilePath, System.Diagnostics.Stopwatch.GetTimestamp(), state);
        return state;
    }

    [JsonIgnore] public IEnumerable<Gate> Gates => [Pressure, Floor];

    /// <summary>The enforced gate that keeps a run costing <paramref name="cost"/> out now; null when none does.</summary>
    internal Gate? Refusing(Admission.AdmissionCost cost, IReadOnlyCollection<RunRecord> all, DateTime now, bool enforced = true) =>
        Gates.FirstOrDefault(g => g.Enforced == enforced && !g.Admits(cost, KeepsOut is null ? all : all.Where(Reaches), now));   // the others take no turn of theirs

    /// <summary>
    /// How much of the time since <paramref name="from"/> a gate held the line. A waiter's starvation clock leaves it
    /// out: the line did not pass it over, and a whole line that "starved" together would drain the queue one by one.
    /// </summary>
    public TimeSpan HeldSince(DateTime from, DateTime now)
    {
        var held = TimeSpan.Zero;
        foreach (var span in Holds)
        {
            var to = span.ToUtc ?? (IsFresh(now) ? now : AtUtc);
            if (to > now) to = now;
            var start = span.FromUtc > from ? span.FromUtc : from;
            if (to > start) held += to - start;
        }
        return held;
    }
}

/// <summary>What is usual on this side (<c>pressure-usual.json</c>), which outlives every watcher.</summary>
public sealed class UsualHere
{
    public Usual Switches { get; set; } = new();
    public Usual PageReads { get; set; } = new();

    static string FilePath => Path.Combine(Store.Root, "pressure-usual.json");
    internal static UsualHere Load() => Json.Read(FilePath, PressureJson.Default.UsualHere) ?? new();
    internal void Save() => Json.Write(FilePath, this, PressureJson.Default.UsualHere);
}

/// <summary>A small JSON file one process writes and others read: replaced whole, and absent when it cannot be read.</summary>
static class Json
{
    internal static T? Read<T>(string path, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type) where T : class
    {
        try
        {
            using var reader = new StreamReader(Store.OpenForRead(path));
            return JsonSerializer.Deserialize(reader.ReadToEnd(), type);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    internal static void Write<T>(string path, T value, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type)
    {
        var tmp = $"{path}.{Environment.ProcessId}-{Environment.CurrentManagedThreadId}.tmp";
        try
        {
            File.WriteAllText(tmp, JsonSerializer.Serialize(value, type));
            StoreRename.Replace(tmp, path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            try { File.Delete(tmp); } catch (Exception d) when (d is IOException or UnauthorizedAccessException) { }
        }
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(PressureState))]
[JsonSerializable(typeof(UsualHere))]
internal partial class PressureJson : JsonSerializerContext;

/// <summary>
/// Watches one side of one computer for trouble, so that nothing new is started into it. There is no daemon: every `tman
/// run`, while it waits and while it runs, and every `tman watch` offers to be the watcher; one holds a lock, and the
/// kernel hands it on when that one dies. It samples every <see cref="Every"/> and writes <see cref="PressureState"/>, which
/// each admission pass reads. It ends nothing and changes no booking or size; with `take-back "ask"` it asks a run for its room (<see cref="TakeBack"/>).
/// <para>
/// WHOSE TROUBLE. Memory is split between Windows and WSL, so a WSL distro short of memory closes only itself. Windows short
/// of memory closes both sides, because the distro's memory comes out of the same machine. The CPU is shared, so trouble
/// there closes both, whichever side saw it. Each side publishes what it sees in <see cref="HostLoad"/>.
/// </para>
/// <para>
/// THE FLOOR needs no stall to have happened: it closes when the memory in use, with a minute of every run's present
/// growth added, half a minute where a run can be held still (<see cref="Measured.GrowthMb"/>), would pass what the side may reach. A run admitted less than a minute ago counts at its booking if
/// that is more, as it has not had time to take it. Everything else counts at what it uses, bookings included: a hold
/// that books 12 GB for a job using 2 is 2.
/// </para>
/// </summary>
public sealed class Watcher : IDisposable
{
    internal static readonly TimeSpan Every = TimeSpan.FromSeconds(5);
    static readonly TimeSpan ConfigEvery = TimeSpan.FromSeconds(15), SaveUsualEvery = TimeSpan.FromMinutes(5);
    /// <summary>How far ahead the floor looks, and how long a new run is counted at its booking.</summary>
    internal static readonly TimeSpan Ahead = TimeSpan.FromSeconds(60);

    /// <summary>
    /// The same where one reserve is kept for the growth of all: a growth is ended there within seconds by holding a run still. In 73 minutes of
    /// one runner (2026-12-29) a minute ahead shut the floor three times and never rightly, half a minute not once.
    /// </summary>
    internal static readonly TimeSpan AheadWhereRunsAreHeld = TimeSpan.FromSeconds(30);
    /// <summary>The share of a side's memory its use may reach when no larger user reserve is declared.</summary>
    internal const double LimitShare = 0.95;
    const int SpansKept = 64;

    public const string LogName = "pressure.jsonl";
    public const long LogCapBytes = 1024 * 1024;
    static string LogPath => Path.Combine(Store.Root, LogName);
    static string LockPath => Store.MarkerPath("pressure-watcher.lock");

    readonly CancellationTokenSource _stop = new();
    readonly Task _loop;

    Watcher() => _loop = Task.Run(Loop);

    /// <summary>Offers this process as the watcher while it lives. Null where there is nothing to watch, or it is switched off.</summary>
    public static Watcher? Offer()
    {
        // a nested run ends with the run that started it, which has offered already
        if (Environment.GetEnvironmentVariable(Runner.ParentIdEnvVar) is { Length: > 0 }) return null;
        try { if (!Wanted(Config.MachineSwitches())) return null; }
        catch (Exception e) when (e is FormatException or IOException or UnauthorizedAccessException) { return null; }
        return PressureSource.Take() is null ? null : new Watcher();
    }

    static bool Wanted(Config.Switches s) => s.Pressure != Config.Switch.Off || s.Floor != Config.Switch.Off;

    public void Dispose()
    {
        _stop.Cancel();
        // a step stuck on a hung store must not hold up the exit of the run this process is for
        try { if (_loop.Wait(TimeSpan.FromSeconds(2))) _stop.Dispose(); }
        catch (AggregateException) { }
    }

    async Task Loop()
    {
        FileStream? held = null;
        var switches = new Config.Switches();
        var usual = new UsualHere();
        var state = new PressureState();
        PressureJudge? judge = null;
        var lasting = new Lasting(Gate.Step);
        var lostTime = new LostTime();
        long readConfig = 0, savedUsual = 0;
        var said = false;
        var turn = new WatchTurn(WatchTurn.ProgramInPlace);
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                try
                {
                    if (readConfig == 0 || System.Diagnostics.Stopwatch.GetElapsedTime(readConfig) >= ConfigEvery)
                    {
                        // an edit half written keeps the last whole one
                        try { switches = Config.MachineSwitches(); } catch (FormatException) { }
                        readConfig = System.Diagnostics.Stopwatch.GetTimestamp();
                    }
                    if (held is not null && turn.LetsGo(Clock.UtcNow))
                    {
                        usual.Save();
                        held.Dispose();
                        held = null;
                    }
                    if (held is null && Wanted(switches) && turn.MayClaim(Clock.UtcNow, () => PressureState.Read()?.IsFresh(Clock.UtcNow) == true) && (held = Store.TryClaimLock(LockPath)) is not null)
                    {
                        usual = UsualHere.Load();
                        judge = new PressureJudge(Host.MachineCpus, usual.Switches, usual.PageReads);
                        state = PressureState.Read() ?? new PressureState();
                        if (!state.IsFresh(Clock.UtcNow)) state = Afresh(state);
                        judge.Resume(state.Memory, state.Cpu || state.Switching);
                        lasting.Resume(state.Floor.State == Gate.Phase.Closed);
                        savedUsual = System.Diagnostics.Stopwatch.GetTimestamp();
                    }
                    if (held is not null && !Wanted(switches))
                    {
                        TakeBack.GiveAllBack(Store.LoadLive(), state, "this machine's memory is no longer watched", Clock.UtcNow);
                        PressureState.Write(new PressureState { AtUtc = Clock.UtcNow, Holds = Close(state.Holds, Clock.UtcNow) });
                        Wake();
                        held.Dispose();
                        held = null;
                    }
                    if (held is not null && PressureSource.Take() is { } sample && judge!.Add(sample))
                    {
                        var now = Clock.UtcNow;
                        var live = Store.LoadLive();
                        var (used, expected, limit, booked) = MemoryAhead(live, now, SharesGrowth(switches));
                        var opened = Decide(state, judge, HostLoad.PeerPressure(now), expected, limit, booked, lasting, sample.AtSeconds, switches, now,
                            // on Windows no room is measured (Host.MeasureUsage), so nothing asks for the moments of WSL's load
                            !OperatingSystem.IsWindows() && judge.Last is { } last ? Capacity.OutsideCores(last.BusyCpus) : null, Measured.SwitchingHolds(),
                            live.Where(r => r.Yields == true && !r.IsFinished).Sum(r => r.CurrentCores ?? 0));
                        state.OverStopLineMb = TakeBack.OverStopLine(used, Host.MemMb);
                        opened |= Aim(state, lostTime, live, sample.AtSeconds, now);
                        TakeBack.See(state, live, switches, now);
                        PressureState.Write(state);
                        HostLoad.PublishPressure(state);
                        if (opened) Wake();
                        if (System.Diagnostics.Stopwatch.GetElapsedTime(savedUsual) >= SaveUsualEvery)
                        {
                            usual.Save();
                            savedUsual = System.Diagnostics.Stopwatch.GetTimestamp();
                        }
                    }
                }
                // the run this process supervises matters more than watching the machine for it
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or KnownError or FormatException or InvalidOperationException)
                {
                    if (!said) Console.Error.WriteLine($"tman: cannot watch this machine's pressure now ({e.Message}); trying again");
                    said = true;
                }
                try { await Task.Delay(Every, _stop.Token); }
                catch (OperationCanceledException) { break; }
            }
        }
        finally
        {
            if (held is not null) usual.Save();
            held?.Dispose();
        }
    }

    /// <summary>Moves the core target after one look (<see cref="CoreTarget.See"/>); true when it lets more in than before.</summary>
    static bool Aim(PressureState s, LostTime lostTime, List<RunRecord> live, double atSeconds, DateTime now)
    {
        var mode = OperatingSystem.IsLinux() ? Measured.CoreTargeted() : Config.Switch.Off;
        var looks = mode != Config.Switch.Off || live.Any(r => r.Yields == true && !r.IsFinished);
        var lost = looks ? lostTime.See(live, atSeconds, now) : null;
        var recovered = Starve(s, looks ? lostTime.Stood : [], live, now);
        if (mode == Config.Switch.Off)
        {
            var was = s.CoreTarget is { } t && t.Cores < Host.MachineCpus;
            (s.Lost, s.CoreTarget, s.CoreTargetSeen) = (null, null, null);
            return was || recovered;
        }
        s.Lost = lost?.Share;
        var target = s.CoreTarget ?? s.CoreTargetSeen ?? CoreTarget.At(Host.MachineCpus, now);
        var admitted = live.Where(r => r.AdmittedUtc is not null && !r.IsFinished).ToList();
        var before = target.Cores;
        var more = target.See(lost, live.Any(r => r.AdmittedUtc is null && !r.IsFinished), CoreTarget.Expected(admitted, s.Reading?.BusyCpus ?? 0),
            Host.MachineCpus, CoreTarget.DefaultMost, now);
        s.CoreTarget = mode == Config.Switch.On ? target : null;
        s.CoreTargetSeen = mode == Config.Switch.On ? null : target;
        if (target.Cores != before)
            Log("cores", target.Cores > before ? "more" : "fewer", $"the median of {lost?.Runs ?? 0} runs stands still for a CPU {(s.Lost ?? 0) * 100:0}% of its time", mode == Config.Switch.On, s, now,
                more: line => (line["target"], line["was"]) = (Math.Round(target.Cores, 1), Math.Round(before, 1)));
        return recovered || more && mode == Config.Switch.On;
    }

    /// <summary>Keeps which yielding runs are starved (<see cref="Yielding.See"/>), one line for each change; true when one no longer is, for its cores are free again.</summary>
    static bool Starve(PressureState s, Dictionary<string, double>? stood, List<RunRecord> live, DateTime now)
    {
        // a watcher that has just taken over knows nothing yet, and leaves what the last one saw
        if (stood is null) return false;
        var (starved, recovered) = Yielding.See(s.StandsStill, stood, now);
        void Say(string what, string why, string id) => Log("yielding", what, why, true, s, now, live.FirstOrDefault(r => r.Id == id));
        foreach (var id in starved) Say("starved", $"it stood still over {Yielding.StoodStill * 100:0}% of its time for {Canon.Duration(Yielding.StarvedAfter)}, so its cores count as taken", id);
        foreach (var id in recovered) Say("yields again", "it runs again, or has ended", id);
        return recovered.Count > 0;
    }

    /// <summary>
    /// What nobody has watched for a while is judged afresh, not believed. The readings stay: <see cref="PressureState.SawBusy"/> drops them once
    /// the gap is too long, and a watcher that ended before its first word leaves one it still bridges.
    /// </summary>
    internal static PressureState Afresh(PressureState left) => new() { Holds = Close(left.Holds, left.AtUtc), Busy = left.Busy };

    /// <summary>
    /// One judgement, over plain values: moves both gates and logs what changed. True when a gate let more in than before,
    /// which the waiting line has to be told.
    /// </summary>
    internal static bool Decide(PressureState s, PressureJudge judge, HostPressure? peer, long? expectedMb, long? limitMb, long bookedMb,
        Lasting floor, double atSeconds, Config.Switches switches, DateTime now, double? outsideCores = null, bool switchingHolds = true, double? yieldingCores = null)
    {
        (s.AtUtc, s.Memory, s.Cpu, s.Reading) = (now, judge.Memory, judge.Cpu && switchingHolds, judge.Last);
        (s.ExpectedMb, s.LimitMb, s.BookedMb) = (expectedMb, limitMb, bookedMb);
        if (judge.Last is { } last) s.SawBusy(last.BusyCpus, now, outsideCores, yieldingCores);
        s.Pressure.Enforced = switches.Pressure == Config.Switch.On;
        s.Floor.Enforced = switches.Floor == Config.Switch.On;
        s.GrowthReserve = SharesGrowth(switches) ? switches.GrowthReserve : null;
        s.KeepsOut = switches is { TakeBack: Config.Switch.On, TakeBackRepos: { Count: > 0 } repos } ? [.. repos.Order(StringComparer.Ordinal)] : null;

        var memory = s.Memory ? "jobs here are waiting on memory" : peer is { Memory: true, Windows: true } ? "Windows, on the same computer, is short of memory" : null;
        var cpu = s.Cpu ? "this machine is switching between threads more than it works" : switchingHolds && peer is { Cpu: true } ? "the other side of this computer is switching between threads more than it works" : null;
        var over = floor.See(atSeconds, expectedMb > limitMb, !(expectedMb >= 0.95 * limitMb));

        if (!switchingHolds && judge.Cpu != s.Switching)
            Log("switching", judge.Cpu ? "would have closed" : "over", "this machine is switching between threads more than it works", false, s, now);
        s.Switching = judge.Cpu;

        var opened = false;
        void Move(Gate g, string name, string? why, bool mayTry, Config.Switch on)
        {
            if (on == Config.Switch.Off) { if (g.State != Gate.Phase.Open) { Reset(g); opened = true; } return; }
            var tried = g.StepUtc;
            var since = g.SinceUtc;
            // a gate that only observes lets nobody in, so it wakes nobody either
            if (!g.See(why, mayTry, now)) { opened |= g.Enforced && g.State == Gate.Phase.Closed && g.StepUtc != tried; return; }
            opened |= g.Enforced && g.State != Gate.Phase.Closed;
            var what = g.State switch { Gate.Phase.Closed => "closed", Gate.Phase.Reopening => $"reopening {g.Allow}", _ => "open" };
            Log(name, what, g.Why ?? $"after {Canon.Duration(now - (since ?? now))}", g.Enforced, s, now);
        }
        Move(s.Pressure, "pressure", memory ?? cpu, memory is null, switches.Pressure);
        Move(s.Floor, "floor", over ? "memory in use and still growing would soon not fit" : null, false, switches.Floor);

        var holding = s.Gates.Any(g => g.Enforced && g.State != Gate.Phase.Open);
        if (holding && s.Holds is not [.., { ToUtc: null }])
        {
            s.Holds.Add(new PressureState.Span(now, null));
            if (s.Holds.Count > SpansKept) s.Holds.RemoveAt(0);
        }
        else if (!holding) s.Holds = Close(s.Holds, now);
        return opened;
    }

    static void Reset(Gate g) => (g.State, g.Why, g.SinceUtc, g.StepUtc, g.Allow) = (Gate.Phase.Open, null, null, null, 0);

    static List<PressureState.Span> Close(List<PressureState.Span> holds, DateTime now) =>
        [.. holds.Select(h => h.ToUtc is null ? h with { ToUtc = now } : h)];

    /// <summary>
    /// Whether one reserve stands for the growth of all here: set, where runs are held still when memory gets short, and where starts are judged by the
    /// memory there is, since the floor then leaves the first minute of a run to them.
    /// </summary>
    internal static bool SharesGrowth(Config.Switches on) =>
        on.GrowthReserve is not null && TakeBack.HoldsRuns(on) && Measured.Settings().Mode == Config.Switch.On;

    static (long? Used, long? Expected, long? Limit, long Booked) MemoryAhead(List<RunRecord> all, DateTime now, bool sharedGrowth)
    {
        var reserve = Config.MachineUserReserve()?.MemMb ?? 0;
        var limit = LimitOf(Host.MemMb, reserve);
        var used = Host.MemoryInUseMb();
        return (used, used is { } u ? Expected(u, all, now, sharedGrowth) : null, limit,
            all.Where(r => r.AdmittedUtc is not null && !r.IsFinished && !Capacity.RunsOnPeer(r)).Sum(r => r.AdmittedMemMb ?? 0));
    }

    /// <summary>
    /// The most memory that may be in use here. A virtual machine too small to hold the machine's reserve back (<see cref="Capacity.HoldsReserve"/>)
    /// leaves it to the other side, so there it is not taken off. Taking it off gave build4's 3.9 GB distro a limit of
    /// -2227 MB, a floor shut from the first minute with 3 GB free (2026-12-23), and would leave a VM just above the reserve next to nothing.
    /// </summary>
    internal static long LimitOf(long hostMb, long reserveMb)
    {
        var share = (long)(hostMb * LimitShare);
        return Capacity.HoldsReserve(hostMb, reserveMb) ? Math.Min(share, hostMb - reserveMb) : share;
    }

    /// <summary>What is in use, plus what the runs will have added <see cref="Ahead"/> from now (<see cref="AheadWhereRunsAreHeld"/> with a shared reserve) at their present growth (<see cref="Measured.GrowthMb"/>), or at their booking when they have just begun.</summary>
    /// <param name="sharedGrowth">
    /// One reserve is kept for the growth of all (`growth-reserve`): admission has kept the room of those that have just begun, and a growth is ended when
    /// it shows, so only growth that shows counts. Counted at their booking as well they shut the floor with half the memory free (build3, 2026-12-28).
    /// </param>
    internal static long Expected(long usedMb, IEnumerable<RunRecord> all, DateTime now, bool sharedGrowth = false)
    {
        double ahead = 0;
        foreach (var r in all)
        {
            if (ServiceKeeper.AtWorkSince(r) is not { } admitted || r.IsFinished || r.Hold || r.IsNested || Capacity.RunsOnPeer(r)) continue;
            var growth = Measured.GrowthMb(r, sharedGrowth ? AheadWhereRunsAreHeld : Ahead);
            // a new run may take what it is predicted to need (Measured.FreshClaim), not a floor booked over it
            var toCome = !sharedGrowth && now - admitted < Ahead ? Measured.FreshClaim(r) - (r.MemNeedNowMb ?? 0) : 0;
            ahead += Math.Max(growth, toCome);
        }
        return usedMb + (long)ahead;
    }

    /// <summary>A waiter parks on its queue's event file, so a gate that lets more in is announced there.</summary>
    static void Wake()
    {
        try { foreach (var q in Config.MachineQueues()) Store.TouchQueue(Admission.QueueKey(q.Name)); }
        catch (FormatException) { }
    }

    /// <summary>
    /// One line per change in <c>pressure.jsonl</c>, cut to its newest half past <see cref="LogCapBytes"/>. A pass adds a line
    /// for each run a gate that only observes would have kept waiting (<see cref="Arbiter.Pass"/>).
    /// </summary>
    internal static void Log(string gate, string what, string why, bool enforced, PressureState s, DateTime now, RunRecord? run = null,
        Action<JsonObject>? more = null)
    {
        var line = new JsonObject
        {
            ["at"] = now.ToString("o", CultureInfo.InvariantCulture), ["gate"] = gate, ["event"] = what, ["enforced"] = enforced, ["why"] = why,
            ["reading"] = s.Reading?.Describe(), ["expectedMb"] = s.ExpectedMb, ["limitMb"] = s.LimitMb, ["bookedMb"] = s.BookedMb,
        };
        if (run is not null) (line["run"], line["name"]) = (run.Id, run.Name);
        more?.Invoke(line);
        try
        {
            File.AppendAllText(LogPath, line.ToJsonString() + "\n");
            if (run is null) Retention.CapAppendLogHeld(LogPath, LogCapBytes);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
