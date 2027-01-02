using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Tman;

/// <summary>
/// Where a run stands. Appended to, never reordered: records store the number, and a record
/// written before a state existed must keep reading as the state it was written as.
/// </summary>
public enum RunState
{
    Running, Exited, Killed, Reaped, TimedOut, Stalled, Culled,
    /// <summary>The program could not be started; the reason is in KillReason, and Pid is 0.</summary>
    StartFailed,
    /// <summary>Waiting for a slot. No child exists yet, so Pid is 0; the runner is the waiter.</summary>
    Queued,
}

public sealed class RunRecord
{
    /// <summary>
    /// Bumped whenever the on-disk shape changes incompatibly. Records from a newer tman are
    /// left alone rather than half-read; records from an older one are dropped by the reaper.
    /// </summary>
    public const int CurrentSchema = 2;

    /// <summary>
    /// What a run waiting in more than one queue is saved as, until it is admitted in all of them. A tman that predates
    /// <see cref="AlsoQueues"/> reads only <see cref="CurrentSchema"/> and leaves anything else alone (<see cref="Store"/>'s
    /// ReadFile), so it cannot admit such a waiter on its main queue alone, count it, reap it or show it. Admission saves it
    /// as <see cref="CurrentSchema"/> again, with every booking in place, so what an older tman counts of a running run is right.
    /// </summary>
    public const int JointWaitingSchema = 3;

    public int Schema { get; set; } = CurrentSchema;
    public required string Id { get; set; }
    public string? Name { get; set; }
    /// <summary>The .tman.kdl alias the run was started as; null for a bare `tman run -- cmd`.</summary>
    public string? Alias { get; set; }
    /// <summary>The scope its supervisor named, see <see cref="Tman.Labels"/>; null when it named none.</summary>
    public SortedDictionary<string, string>? Labels { get; set; }
    public int Pid { get; set; }
    public int RunnerPid { get; set; }
    public DateTime RunnerStartUtc { get; set; }
    /// <summary>See <see cref="ChildStartTicks"/>.</summary>
    public long? RunnerStartTicks { get; set; }
    /// <summary>Absolute path to the executable, resolved through PATH so one binary reads one way.</summary>
    public required string Command { get; set; }
    public required string[] Args { get; set; }
    public string? Cwd { get; set; }
    /// <summary>Scope the run was started under, see <see cref="Scope"/>. Null in records from before scopes.</summary>
    public string? ProjectRoot { get; set; }
    /// <summary>Agent session that started the run; null when none was identifiable.</summary>
    public string? AgentSession { get; set; }
    /// <summary>Dedup/slot bucket, see <see cref="RunKey"/>.</summary>
    public string? Group { get; set; }
    /// <summary>Id of the tman run that launched this one, when a supervised process re-enters tman.</summary>
    public string? ParentId { get; set; }
    /// <summary>
    /// Id of the tman run that wraps this one without nesting it: a wrapper that starts its real work
    /// as a run of its own (`env -u TMAN_RUN_ID tman run ...`, so the work queues for its own booking)
    /// names itself in <see cref="Runner.WrapperIdEnvVar"/>. Unlike <see cref="ParentId"/> it changes
    /// nothing about admission or booking; it only says the two records are one piece of work, so a
    /// reader counting runs counts it once. Recorded only on a run that is not nested.
    /// </summary>
    public string? WrapperId { get; set; }
    /// <summary>
    /// The live run this one's TMAN_RUN_ID named that does not book it (<see cref="Nesting"/>): a slots-only hold, or an
    /// unbooked run with no memory scope of its own. The run is that one's work but books its own cores and memory, so it is
    /// not nested: <see cref="ParentId"/> stays null and every reader of bookings counts it. Containers follow it as they
    /// follow <see cref="ParentId"/> (a container this run labels stays up until that outer run ends); nothing else does.
    /// A peer surface's run is written <c>peer:&lt;id&gt;</c>.
    /// </summary>
    public string? OuterId { get; set; }
    /// <summary>Why the run is not the work of the run its TMAN_RUN_ID named, though it named one (<see cref="Nesting.WhyNotNested"/>): what tman also
    /// said on stderr, which a run started in a hidden window shows to nobody. Null when it nests or named none.</summary>
    public string? NotNested { get; set; }
    /// <summary>When the child started; while <see cref="RunState.Queued"/>, when the wait began.</summary>
    public DateTime StartedUtc { get; set; }
    /// <summary>Null when the child had already exited before tman could read its start.</summary>
    public DateTime? ChildStartUtc { get; set; }
    /// <summary>
    /// Linux only: the child's start in clock ticks after boot, which is what identity is compared
    /// by there, because the wall-clock start moves whenever the clock steps. Null elsewhere, and in
    /// records written before tman recorded it — those fall back to the wall-clock comparison, a
    /// migration path that ends once such records are pruned.
    /// </summary>
    public long? ChildStartTicks { get; set; }
    public DateTime HeartbeatUtc { get; set; }
    public DateTime LastOutputUtc { get; set; }
    /// <summary>
    /// When its own tman last saw a run do anything: the reading that starts `--stall`'s clock again (output, CPU or io past an idle runtime's
    /// timers, its CPU quota holding it back). Null until it has, and in a record from a tman before this. Read through <see cref="HoldUsage.ActiveAt"/>.
    /// </summary>
    public DateTime? ActiveUtc { get; set; }
    public RunState State { get; set; } = RunState.Running;
    public int? ExitCode { get; set; }
    /// <summary>
    /// What the program itself said its exit means, written to <see cref="Runner.ExitHintEnvVar"/>'s file before it exited
    /// (<c>busy</c>: an exit 75 by design, see <see cref="RunOutcome"/>); null when it said nothing. Read only for an exit
    /// the program chose, never for a kill.
    /// </summary>
    public string? ExitHint { get; set; }
    /// <summary>The effective caps this run was started under — the same shape the config parses into.</summary>
    public Caps Caps { get; set; } = new();
    public long PeakMemMb { get; set; }
    /// <summary>CPU the whole process tree used, in seconds, from the first tree sample to the last.</summary>
    public double CpuSeconds { get; set; }
    /// <summary>
    /// How long the child has run, in seconds, on the runner's monotonic clock: written at every tick and
    /// at the end. A step of the wall clock (NTP, a WSL resync) moves <see cref="StartedUtc"/> and
    /// <see cref="HeartbeatUtc"/> apart by the step; this it cannot move. Null on records from before it.
    /// </summary>
    public double? WallSeconds { get; set; }
    /// <summary>Most cores the tree kept busy over one sample interval, to one decimal.</summary>
    public double PeakCores { get; set; }
    /// <summary>Cores the tree kept busy over its latest sample interval; null before the first.</summary>
    public double? CurrentCores { get; set; }
    /// <summary>
    /// Memory the tree holds now, in MB, from its latest sample; null before the first. Admission charges an
    /// admitted run at the larger of this and its booking (<see cref="Admission.ChargeOf"/>).
    /// </summary>
    public long? CurrentMemMb { get; set; }
    /// <summary>The CPUs limit-cpus confined the run to; null when it set none. See <see cref="Confinement"/>.</summary>
    public int[]? Cpus { get; set; }
    /// <summary>
    /// Cores the kernel holds the tree to under max-cpu; null when nothing holds it — no max-cpu,
    /// <c>max-cpu-action kill</c>, or a machine where tman can only cull (see <see cref="Confinement"/>).
    /// </summary>
    public double? CpuLimitCores { get; set; }
    /// <summary>
    /// What holds <see cref="CpuLimitCores"/>: <c>scope</c> (a systemd user scope tman made),
    /// <c>cgroup</c> (a leaf in the machine config's delegated cgroup), <c>enclosing</c> (a cgroup the
    /// run was already inside, whose quota is at or below max-cpu) or <c>job</c> (a Windows Job
    /// Object's CPU rate cap) or <c>hold</c> (its own scope, while cores are short: <see cref="HoldCores"/>). Null when
    /// <see cref="CpuLimitCores"/> is.
    /// </summary>
    public string? CpuLimitedBy { get; set; }
    /// <summary>
    /// Quota periods in which the limiting cgroup was throttled since the run started, from its
    /// cpu.stat <c>nr_throttled</c>; null where the kernel does not count them (a Windows job). For an
    /// <c>enclosing</c> cgroup the count is that cgroup's, which other processes may share.
    /// </summary>
    public long? ThrottledPeriods { get; set; }
    /// <summary>Time the limiting cgroup spent throttled since the run started (cpu.stat <c>throttled_usec</c>), in seconds.</summary>
    public double? ThrottledSeconds { get; set; }
    /// <summary>The kernel throttled the tree during the latest sample interval: slow because held, not stuck.</summary>
    public bool ThrottledNow { get; set; }
    /// <summary>
    /// The kernel is holding the run at its cgroup's memory.high this tick (see <see cref="MemPressure"/>): it
    /// reads as running while reclaim stalls it. Admission charges it what it holds (<see cref="Admission.ChargeOf"/>).
    /// </summary>
    public bool MemThrottledNow { get; set; }
    /// <summary>Most memory the run held that the kernel could not drop, in MB: no file cache (<see cref="RunSampler"/>). On Windows, its tree's highest commit. Null when not measured, as for every field below.</summary>
    public long? MemNeedMb { get; set; }
    /// <summary>What it needs now, and how fast that grows, while it runs: what the memory floor reads (<see cref="Watcher"/>).</summary>
    public long? MemNeedNowMb { get; set; }
    /// <summary>The most it had needed by the time it had run <see cref="Measured.YoungChargeSettings.After"/>, MB: what E5a's charge was k times then (<see cref="RunSampler"/>).</summary>
    public long? MemNeedAtChargeMb { get; set; }
    public double? MemGrowthNowMbPerMin { get; set; }
    /// <summary>What it held when it was asked for its room (<see cref="RoomFile"/>), MB: kept for it until it has that much again, or for <see cref="RoomFile.Rest"/> after <see cref="RoomBackUtc"/>. Null when nothing is kept.</summary>
    public long? RoomHeldMb { get; set; }
    /// <summary>When its own tman saw that it has its room back; null while it is without.</summary>
    public DateTime? RoomBackUtc { get; set; }
    /// <summary>How long it has been without room, all times together, in seconds: no part of its age (<see cref="Measured.WorkedFor"/>).</summary>
    public double? RoomWaitedSeconds { get; set; }
    /// <summary>Its tman ends a pause (<see cref="Pause"/>) when nobody else does. Null for a run of an older tman: it is never paused, for it would stand still for good.</summary>
    public bool? EndsAPause { get; set; }
    /// <summary>When it last went on after a pause: it is not paused again for <see cref="RoomFile.Rest"/>.</summary>
    public DateTime? PauseEndedUtc { get; set; }
    /// <summary>The grace its tman gives its command before a kill (<see cref="PoliteStop"/>). Null for a run of an older tman, which kills at once and is not waited for.</summary>
    public double? StopGraceSeconds { get; set; }
    /// <summary>When its command was asked to end, why, and what came of it: <c>ended</c> in its grace, or <c>killed</c>; null while that is open.</summary>
    public DateTime? StopAskedUtc { get; set; }
    public string? StopAskedFor { get; set; }
    public string? StopOutcome { get; set; }
    /// <summary>The processes that were asked, until they are gone: the command's first one may leave at once, and then nothing else names the others.</summary>
    public List<AskedProcess>? StopAsked { get; set; }
    /// <summary>How often it was stopped to give its room back and go on later (<see cref="StopOrder"/>). Null for never.</summary>
    public int? Stops { get; set; }
    /// <summary>Its tman takes it back into its line when it is stopped (<see cref="StopOrder"/>). Null for one that cannot, as every run of an older tman.</summary>
    public bool? CanGoOnLater { get; set; }
    /// <summary>How long its earlier starts ran, in seconds, without the waits: <c>max-time</c> counts all starts together. Null when it was never stopped.</summary>
    public double? RanBeforeSeconds { get; set; }
    /// <summary>When its command first started; <see cref="StartedUtc"/> is the latest start. Null when it was never stopped.</summary>
    public DateTime? FirstStartUtc { get; set; }
    /// <summary>What a service's own tman does when its command ends (<see cref="ServiceKeeper"/>). Null for any other run, and for one of an older tman.</summary>
    public Supervised? Supervised { get; set; }
    /// <summary>
    /// The most memory it needed in each tenth of its life, MB (<see cref="RunSampler"/>): when a run's peak comes, so measured admission
    /// can tell a build whose peak is behind it from one whose peak is still to come. Null when not measured.
    /// </summary>
    public long[]? MemNeedCurve { get; set; }
    /// <summary>The mean cores it used in each tenth of its life (<see cref="RunSampler"/>), for a capped run's stretch. Null when not measured.</summary>
    public double[]? CpuCurve { get; set; }
    /// <summary>
    /// Its place in line, set while it waits (`tman prio`): each step is <see cref="Admission.PriorityStep"/> of head start, -9 to 9. Null: the
    /// <c>prio</c> label it was started with, else 0.
    /// </summary>
    public int? Priority { get; set; }
    /// <summary>
    /// `tman start-now`: someone asked for this waiter to start now, past the line, on the room the machine really has (<see cref="Measured"/>);
    /// the pressure watcher and the floor still stand. Who asked and why is in <see cref="StartNowBy"/>.
    /// </summary>
    public DateTime? StartNowUtc { get; set; }
    public string? StartNowBy { get; set; }
    /// <summary>The request is the user's own, proven by the window's grant (<see cref="WindowGrant"/>): it may delay a protected waiter. Null for any other.</summary>
    public bool? StartNowGranted { get; set; }
    /// <summary>Why the last `start-now` was refused, naming the waiter it would have delayed (scheduling.md §3, S6). Null once asked again.</summary>
    public string? StartNowRefused { get; set; }
    /// <summary>The run the user started past this protected waiter with a granted `start-now`.</summary>
    public string? PassedByUser { get; set; }
    /// <summary>When measured admission first found room for this waiter that its booking did not (<see cref="Measured"/>). Null for none.</summary>
    public DateTime? MeasuredSinceUtc { get; set; }
    /// <summary>
    /// The projection this run was admitted on, when it passed a waiter that drains the queue (docs/design/scheduling.md §13, E4): which
    /// waiter, by which rule, and when this run was projected to end. Null when it passed no drainer.
    /// </summary>
    public PassNote? Passed { get; set; }
    /// <summary>When this waiter was projected to start the first time a later run passed it while it drained; null when nobody did.</summary>
    public DateTime? ProjectedStartUtc { get; set; }
    /// <summary>Started on the light lane (<see cref="LightLane"/>): tiny control work admitted past the line and the bookings. Null for no.</summary>
    public bool? OnLightLane { get; set; }
    /// <summary>Time it ran while this side was struggling for memory or CPU, whoever caused it, in seconds. Null for none.</summary>
    public double? PressureSeconds { get; set; }
    /// <summary>Median file cache in active use, in MB. Null on a kernel that keeps no active list (MGLRU).</summary>
    public long? ActiveCacheMb { get; set; }
    /// <summary>The kernel's own peak for the run's cgroup, in MB. It includes file cache, so it is no size; it shows what sampling once a second missed.</summary>
    public long? MemPeakMb { get; set; }
    /// <summary>The fastest its memory need grew, smoothed over 15 s, in MB a minute. What it held at its first sample is not growth.</summary>
    public double? MemGrowthMbPerMin { get; set; }
    /// <summary>Time some task waited on memory, in seconds: the run's own, or the whole machine's (<see cref="ConditionsFrom"/>).</summary>
    public double? MemStallSeconds { get; set; }
    /// <summary>Time some task waited for a CPU, in seconds, read the same way.</summary>
    public double? CpuStallSeconds { get; set; }
    /// <summary>Of the CPU quota periods its own cgroup was active in, the percentage it was held back in; whoever set the quota.</summary>
    public double? CpuThrottledPct { get; set; }
    /// <summary>The tightest memory.high or memory.max on the run's own cgroup, in MB.</summary>
    public long? MemLimitMb { get; set; }
    /// <summary>Whose stall it is: <c>cgroup</c> (the run's own) or <c>host</c> (everything on this side).</summary>
    public string? ConditionsFrom { get; set; }
    /// <summary>Its memory figures say what the work needs: hardly any memory stall, and never near its limit.</summary>
    public bool? MemClean { get; set; }
    /// <summary>Its CPU and duration say what the work takes: hardly any waiting for a CPU, and not held to a quota.</summary>
    public bool? CpuClean { get; set; }
    /// <summary>What was asked for the run in memory, and what its history says it needs (<see cref="Sizing"/>), in MB; null when it was not sized.</summary>
    public long? AskedMemMb { get; set; }
    public long? SizedMemMb { get; set; }
    /// <summary>memory.events <c>high</c> events of the run's own cgroup since it started; null where unread.</summary>
    public long? MemHighEvents { get; set; }
    /// <summary>
    /// While the run waits in a named queue with nothing admitted: the outside load — host load tman
    /// did not start, beyond the user's reserve — that is the whole reason it has not started. Null
    /// when it is not waiting, or is waiting for anything else. See <see cref="Admission.OutsideLoad"/>.
    /// </summary>
    public Admission.AdmissionCost? WaitingForOutside { get; set; }
    public string? KillReason { get; set; }
    /// <summary>
    /// What the machine's run-ceiling lowered in this run's caps (e.g. "limit-mem 2g, limit-cpus 2"), or
    /// null when it lowered nothing — the run's own limits were within it, the machine sets none, or the
    /// run was started with the ceiling's override. See <see cref="RunCeiling"/>.
    /// </summary>
    public string? Ceiling { get; set; }
    /// <summary>What to tell the user when the ceiling ends this run: where it is declared and what to do instead.</summary>
    public string? CeilingAdvice { get; set; }
    /// <summary>What the machine's `limits` held this run to, in words; null when none applied. See <see cref="BookingLimits"/>.</summary>
    public string? BookingLimit { get; set; }
    /// <summary>The memory.max those limits set (MB).</summary>
    public long? LimitMb { get; set; }
    /// <summary>Record mode: the memory.max enforcing would set, which the run was not held to.</summary>
    public long? LimitProposedMb { get; set; }
    /// <summary>Record mode: whether the run used more than <see cref="LimitProposedMb"/>, so enforcing would have ended it.</summary>
    public bool? LimitWouldKill { get; set; }
    /// <summary>
    /// The cap a <see cref="RunState.Culled"/> run crossed — max-mem, max-cpu or limit-mem — so a
    /// reader tells a memory kill from a CPU one by this field, never by the reason's wording. Null
    /// for any other outcome, and on a culled record written before tman recorded it.
    /// </summary>
    public string? CulledBy { get; set; }
    /// <summary>
    /// The run was ended on a kill request (`tman kill`, `--replace`): <see cref="KillReason"/> is
    /// the request's own words, and the run exits <see cref="Runner.ExitStoppedByTman"/>. Set by
    /// <see cref="EndOnKillRequest"/> only, so a reader tells the kill from a cancel, a timeout or an
    /// unknown exit by this field, never by the reason's wording.
    /// </summary>
    public bool KillRequested { get; set; }

    /// <summary>
    /// Ends the record as killed on the kill request <paramref name="reason"/>. A run still in line
    /// when the request lands — fleet-run moving it, a caller withdrawing it — never started, so it is
    /// also <see cref="Cancelled"/>.
    /// </summary>
    public void EndOnKillRequest(string reason)
    {
        Cancelled = State == RunState.Queued && Stops is null;
        State = RunState.Killed;
        KillReason = reason;
        KillRequested = true;
        // in the one write that ends it: whoever released the hold puts its figures on the record next
        Released = Hold && reason.StartsWith(Program.ReleasedReason, StringComparison.Ordinal);
    }

    /// <summary>
    /// The run ended while it was still queued, before tman started anything for it: withdrawn by a
    /// kill request, interrupted, or its caller or runner gone. Nothing ran, so nothing failed —
    /// `tman list --json` reports endReason <c>cancelled</c>, which a reader counting failures leaves out.
    /// Set by <see cref="EndOnKillRequest"/> on a queued run and by <see cref="EndCancelled"/> only;
    /// a queue-timeout is not a cancel (<see cref="QueueTimedOut"/>), and neither is a run whose child
    /// was started. The exit status is unchanged: a kill request still exits
    /// <see cref="Runner.ExitStoppedByTman"/>, anything else <see cref="Runner.ExitKilled"/>.
    /// </summary>
    public bool Cancelled { get; set; }

    /// <summary>Ends a run that never started — interrupted, or its caller or runner gone while it waited — as cancelled.</summary>
    public void EndCancelled(string reason)
    {
        State = RunState.Killed;
        KillReason = reason;
        // one that was stopped to go on later had started: it did not end before anything ran
        Cancelled = Stops is null;
    }

    /// <summary>
    /// The run waited out its queue-timeout — for a bucket slot or a named queue's admission — and
    /// ended without starting its child; <see cref="QueuedSeconds"/> says how long it waited. Like a
    /// kill request it is tman stopping the run, not the run failing, so it exits
    /// <see cref="Runner.ExitStoppedByTman"/>. Set by <see cref="EndOnQueueTimeout"/> only, so a
    /// reader tells it from a cancel by this field, never by the reason's wording.
    /// </summary>
    public bool QueueTimedOut { get; set; }

    /// <summary>Ends the record as killed on its queue-timeout, after waiting <paramref name="waited"/>.</summary>
    public void EndOnQueueTimeout(string reason, TimeSpan waited)
    {
        State = RunState.Killed;
        KillReason = reason;
        QueueTimedOut = true;
        QueuedSeconds = waited.TotalSeconds;
    }

    /// <summary>
    /// The hold asked for more memory than this machine could ever give, so it was refused rather than left to wait out its queue-timeout.
    /// Set by <see cref="EndTooLarge"/> only; like a queue-timeout it exits <see cref="Runner.ExitStoppedByTman"/>.
    /// </summary>
    public bool TooLarge { get; set; }

    /// <summary>Ends the record as refused for its size, after <paramref name="waited"/> in line.</summary>
    public void EndTooLarge(string reason, TimeSpan waited)
    {
        State = RunState.Killed;
        KillReason = reason;
        TooLarge = true;
        QueuedSeconds = waited.TotalSeconds;
    }
    /// <summary>The named queue the run joined, from the machine config; null when it named none.</summary>
    public string? Queue { get; set; }
    /// <summary>
    /// When the run joined its named queue's line. Arrival order across every tman on the machine
    /// is read from this, so it is the one wall-clock time admission depends on.
    /// </summary>
    public DateTime? QueuedUtc { get; set; }

    /// <summary>
    /// When the queue admitted this run — the instant it stopped waiting and its admission was
    /// counted. Null while it is still waiting, which is how a queued record is told from one that
    /// is merely holding the queue: a run with <see cref="RunState.Queued"/> and no AdmittedUtc is
    /// in line; with one, it is admitted and running. Null for a run that joined no queue.
    /// </summary>
    public DateTime? AdmittedUtc { get; set; }

    /// <summary>The cores this run was admitted with — its expected cost, from history or a default.</summary>
    public double? AdmittedCores { get; set; }

    /// <summary>The memory in MiB this run was admitted with.</summary>
    public long? AdmittedMemMb { get; set; }

    /// <summary>
    /// The cores this run was predicted at when it was admitted at fewer (<see cref="Admission.CoreCapped"/>): its memory fitted and the
    /// cores did not, so it started at <see cref="AdmittedCores"/>, held to them by a CPU quota, and is expected to take this ÷
    /// <see cref="AdmittedCores"/> times as long (<see cref="Admission.Stretch"/>). Null for a run admitted at what it asked for.
    /// </summary>
    public double? CappedFromCores { get; set; }

    /// <summary>
    /// The cores a capped run was granted when it was admitted. <see cref="AdmittedCores"/> starts there and may only rise toward
    /// <see cref="CappedFromCores"/>, when the run blocks a waiter and cores free up (<see cref="Admission.Uncaps"/>); its projected end
    /// stays stretched from this one, since the time it ran at it is spent (<see cref="Admission.Stretch"/>). Null for an uncapped run.
    /// </summary>
    public double? CappedAtCores { get; set; }

    /// <summary>
    /// How many times longer than asked its max-time and stall limits are, because it was admitted at fewer cores
    /// (<see cref="Admission.LimitStretch"/>). It stays when the run is stopped and starts again at all its cores: the time it ran slowly
    /// still counts toward max-time. Null for a run that was never capped.
    /// </summary>
    public double? LimitStretch { get; set; }

    /// <summary>
    /// Whether this run yields its cores to every run that does not (<see cref="Yielding"/>): decided when it was admitted, and not changed by a later
    /// `tman prio`, for its CPU weight does not change either.
    /// </summary>
    public bool? Yields { get; set; }

    /// <summary>
    /// Whether the process that waits with this record, and starts its command, tells the command that it yields (<see cref="Yielding.EnvVar"/>). That process
    /// writes it itself as it joins. An older tman does not, so what waits under one never yields, whichever program admits it.
    /// </summary>
    public bool? TellsItYields { get; set; }

    /// <summary>A waiter that would yield if it were admitted now, and a yielding run that gets hardly any CPU: as <see cref="Yielding.Mark"/> says, never saved.</summary>
    [JsonIgnore]
    public bool WouldYield { get; set; }
    [JsonIgnore]
    public bool Starved { get; set; }

    /// <summary>
    /// The slots this run takes of a queue that counts them (`slots N`); null when it takes none,
    /// which is every run of a queue without a slot budget unless `--slots` said otherwise.
    /// </summary>
    public int? AdmittedSlots { get; set; }
    /// <summary>
    /// The other queues this run holds a slot in, each for as long as it runs, taken together with its own queue's booking or not at all
    /// (`--also-queue`). Null for a run in one queue. Kept in the record's <see cref="Labels"/> (<see cref="AlsoLabel"/>), not in a field of
    /// its own: a tman that predates it rewrites a record it has read without the fields it does not know, and a label is one it keeps, so
    /// the run goes on counting in the other queues whoever saves its record.
    /// </summary>
    [JsonIgnore]
    public List<AlsoQueue>? AlsoQueues
    {
        get
        {
            // `<this run's id>:name=slots;name=slots`: a value written for another run (a label copied from it) is not this run's booking
            if (Labels is null || !Labels.TryGetValue(AlsoLabel, out var text) || !text.StartsWith(Id + ":", StringComparison.Ordinal)) return null;
            var list = new List<AlsoQueue>();
            foreach (var part in text[(Id.Length + 1)..].Split(';'))
            {
                var at = part.LastIndexOf('=');
                if (at <= 0 || !int.TryParse(part[(at + 1)..], out var slots) || slots <= 0) continue;
                list.Add(new AlsoQueue { Name = part[..at], Slots = slots });
            }
            return list.Count == 0 ? null : list;
        }
        set
        {
            if (value is not { Count: > 0 })
            {
                Labels?.Remove(AlsoLabel);
                return;
            }
            Labels ??= new SortedDictionary<string, string>(StringComparer.Ordinal);
            Labels[AlsoLabel] = Id + ":" + string.Join(";", value.Select(a => $"{a.Name}={a.Slots}"));
        }
    }

    /// <summary>
    /// For a run that waits in several queues: when its other queues last became free for it (null while they are not). The clocks of its own
    /// queue's line (<see cref="Admission.InLine"/>: starvation, backfill) go on from here, with what it had waited before (<see cref="AlsoLineSeconds"/>), not from <see cref="QueuedUtc"/>:
    /// waiting for a slot elsewhere is not waiting for room here, and must not alone make the run drain this queue. Its place among
    /// the waiters is still by <see cref="QueuedUtc"/>. Only a waiting record carries it, and an older tman never sees one.
    /// </summary>
    public DateTime? AlsoFreeUtc { get; set; }

    /// <summary>
    /// The seconds such a run waited in its own queue's line before its other queues last filled up again: they count on from there
    /// (<see cref="Admission.LeaveLine"/>). A slot of a busy queue comes and goes many times while a large run waits for room, and a wait that
    /// began anew each time never reached the bound that keeps later runs from passing it.
    /// </summary>
    public double? AlsoLineSeconds { get; set; }

    /// <summary>The label that carries <see cref="AlsoQueues"/>.</summary>
    public const string AlsoLabel = "tman.also-queues";

    /// <summary>True while the run waits to be admitted in more than one queue: the one state saved as <see cref="JointWaitingSchema"/>.</summary>
    [JsonIgnore]
    public bool WaitsJointly => State == RunState.Queued && AdmittedUtc is null && AlsoQueues is { Count: > 0 };

    /// <summary>
    /// A hold's owner: the process whose life the hold lasts (`--pid`, or for `hold --wait` the
    /// caller). Null for a run, and for a hold that lasts until it is released.
    /// </summary>
    public int? OwnerPid { get; set; }
    /// <summary>A hold's owner tree: its summed CPU jiffies at <see cref="UsageAtUtc"/>, the baseline of the next sample (<see cref="HoldUsage"/>).</summary>
    public long? UsageJiffies { get; set; }
    /// <summary>When <see cref="HoldUsage"/> last sampled this hold's owner tree.</summary>
    public DateTime? UsageAtUtc { get; set; }
    /// <summary>When a sample last showed a hold's work, or a run, using CPU (its first sample counts): what <see cref="HoldUsage.IdleSince"/> reads.</summary>
    public DateTime? UsageBusyUtc { get; set; }
    /// <summary>When a sweep last failed to sample this one (<see cref="HoldUsage"/>'s side file alone).</summary>
    [JsonIgnore]
    public DateTime? SampleTriedUtc { get; set; }
    /// <summary>
    /// Set by an admission pass on the copy it read: whether this one is idle, answered once (<see cref="HoldUsage.JudgeOnce"/>), so that every rule of the
    /// pass charges it the same and its side file is read once. Never stored.
    /// </summary>
    internal (DateTime? Since, bool Judged) IdleJudged;
    /// <summary>A virtual machine's hold: the process that ran the machine at <see cref="UsageAtUtc"/>, and the memory it had then.</summary>
    public int? UsageVmPid { get; set; }
    public long? UsageVmMemMb { get; set; }
    /// <summary>The memory of that process when it was last seen to rise (<see cref="UsagePeakUtc"/>). It follows no smaller rise, or a machine that
    /// grows a little between any two readings would count as level.</summary>
    public long? UsageVmLevelMb { get; set; }
    /// <summary>When a sample last showed a hold's highest memory rising: what <see cref="HoldUsage.Level"/> reads.</summary>
    public DateTime? UsagePeakUtc { get; set; }
    /// <summary>The most a hold's containers held in any sample, as reported beside it (<see cref="HoldUsage.ContainersFile"/>).</summary>
    public long? ContainersPeakMb { get; set; }
    /// <summary>How much of <see cref="ContainersPeakMb"/> the last sample found free again, so still to come (<see cref="HoldUsage.GoneMb"/>).</summary>
    public long? ContainersGoneMb { get; set; }
    /// <summary>The owner's start, compared with <see cref="OwnerPid"/> so a reused pid is not the owner.</summary>
    public DateTime? OwnerStartUtc { get; set; }
    /// <summary>Linux: the owner's start in clock ticks after boot. See <see cref="ChildStartTicks"/>.</summary>
    public long? OwnerStartTicks { get; set; }

    /// <summary>
    /// A hold no tman process keeps: `tman hold --wait` returned once it was admitted, and the hold's
    /// runner fields name its owner instead, so it lives exactly as long as the owner does. It has no
    /// child (Pid 0) — killing or releasing it ends the record and touches nothing else.
    /// </summary>
    public bool Detached { get; set; }

    /// <summary>The hold was ended by `tman release`, not killed: its owner gave its booking back.</summary>
    public bool Released { get; set; }

    /// <summary>
    /// <see cref="CpuSeconds"/> and <see cref="PeakMemMb"/> are what the hold's owner measured of the work it booked for, given with
    /// `tman release --cpu-seconds --peak-mem`, not what tman sampled. A hold books for work tman does not run and often cannot see: a
    /// Windows CI job held from the machine's WSL surface runs on Windows, and the owner tman can sample is a WSL process that sleeps
    /// (beagle-ab, 2026-12-21: 284 such holds recorded 0.5 CPU-hours between them, so every used-against-booked figure read high).
    /// </summary>
    public bool UsageReported { get; set; }

    /// <summary>
    /// The owner pid a `tman hold transfer` last took the hold from; null for a hold never handed on.
    /// The booking itself is untouched by a transfer — only <see cref="OwnerPid"/> and the runner fields move.
    /// </summary>
    public int? TransferredFromPid { get; set; }
    /// <summary>When the hold was last handed to its current owner.</summary>
    public DateTime? TransferredUtc { get; set; }

    /// <summary>True when this run may never run beside another admitted run (a perf audit).</summary>
    public bool Exclusive { get; set; }

    /// <summary>
    /// True when the admission was booked by `tman hold` for work tman did not start. Its end is
    /// not the queue's to wait for: the held work may itself be waiting in this queue.
    /// </summary>
    public bool Hold { get; set; }

    /// <summary>
    /// True for a hold of work that is already running (`tman hold --running`): a CI job, a build a
    /// terminal started. Waiting cannot delay that work, only hide it: while the hold waited, its
    /// load counted as outside load and held back the run ahead of it, which held back the hold, until
    /// the starvation bound broke the tie (build3, 2026-12-04). Such a hold is admitted at once,
    /// whatever the cores and memory budget, so its load is booked under its own name and later runs
    /// wait for it. The slot budget still binds.
    /// </summary>
    public bool HeldRunning { get; set; }

    /// <summary>
    /// For a hold: the run whose work took it, the <c>TMAN_RUN_ID</c> its process carried (a CI job's later steps carry the job's hold, a
    /// tman run's children carry that run). The hold is then that booking's work, which may wait on it: a waiter that waits for that
    /// booking to end, keeping its place against this hold, would wait on itself. So it keeps no place in line (<see cref="Admission.Admits"/>).
    /// Null for a hold taken outside any run. For a run that ends: the slots-only hold whose step it is, which waits for it too.
    /// </summary>
    public string? WithinRun { get; set; }

    /// <summary>
    /// The live run whose work this is as tman itself found when it joined, not as its environment says (<see cref="Nesting.ProvenOuter"/>).
    /// Null where nothing shows it. Only the limit on `start-now` asks (<see cref="Admission.DelayedByStartNow"/>).
    /// </summary>
    public string? ProvenWithin { get; set; }

    /// <summary>
    /// True when the run was declared a service (`service true`, `--service`): it never ends — a dev
    /// server, a watch — so, like a hold, it is not the queue's to wait for.
    /// </summary>
    public bool Service { get; set; }

    /// <summary>
    /// True when the run asked to reserve its queue while it waits (`--reserve`): the earliest live
    /// reserver in a queue holds its reservation, and the queue drains for it — no later run is
    /// admitted ahead of it unless its predicted duration ends before the reserver could start anyway
    /// (see <see cref="Admission.ReservationHolder"/>).
    /// </summary>
    public bool Reserve { get; set; }

    /// <summary>True when <see cref="Reserve"/> was not asked for but set for the run's size as it joined (<see cref="Admission.ReservesBySize"/>).</summary>
    public bool ReservedBySize { get; set; }

    /// <summary>
    /// When this run became its queue's reservation holder; null while it has not. The reservation
    /// lapses <see cref="Admission.MaxReservationWait"/> after this, and the run then waits as a plain
    /// waiter that drains nothing, so a mis-sized reserver can never hold a machine idle.
    /// </summary>
    public DateTime? ReservedUtc { get; set; }

    /// <summary>
    /// The time in line (<see cref="Admission.InLine"/>, seconds) from which a later run that passes this waiter by ending first is recorded as over its cutoff: its time in line
    /// when it began to hold later runs back, plus the time to the start then projected for it, plus the slip budget. Set once by the
    /// pass (<see cref="Admission.StampCutoff"/>) and never moved; null while it has no projected start.
    /// </summary>
    public double? CutoffSeconds { get; set; }
    /// <summary>Since when only another waiter's cutoff keeps this one waiting (`pass-cutoff "on"`); null while anything else does, or nothing.</summary>
    public DateTime? CutoffHeldUtc { get; set; }

    /// <summary>
    /// How far behind the time it joined this run stands, because its agent had other runs here already (<see cref="Admission.TurnBack"/>);
    /// below zero, how far ahead of it, because it is over soon (<see cref="Admission.ShortHead"/>). Null for none. Set once, when it joins.
    /// </summary>
    public double? TurnBackSeconds { get; set; }

    /// <summary>
    /// How long the run waited in its queue before admission, or before its queue-timeout ended it;
    /// null when it never queued. An admitted run that was moved here (`--line-since`) counts its wait elsewhere too; a queue-timeout is of
    /// this queue, and counts here alone.
    /// </summary>
    public double? QueuedSeconds { get; set; }

    /// <summary>
    /// True when this waiter is admitted by its queue's arbiter, which writes the admission into this
    /// record, rather than by itself (see <see cref="Arbiter"/>). False on a waiter an older tman
    /// started, which admits itself and which no arbiter writes.
    /// </summary>
    public bool Arbitrated { get; set; }

    /// <summary>Where the waiter stands, as the last arbiter pass saw it; null when no pass has.</summary>
    public Arbiter.WaitNote? Waiting { get; set; }

    /// <summary>
    /// What the waiter last said it is short of, with the numbers of then (<see cref="Tman.WaitReason"/>): it writes it itself with each minute's "still queued"
    /// line, once that line gives a reason. It stays on a run that gave up; null once admitted.
    /// </summary>
    public string? WaitReason { get; set; }

    /// <summary>
    /// What a newer tman wrote on this record and this one has no name for, written back as it was read: a record is rewritten by whichever
    /// tman passes the line, sweeps or hands a hold over, and the older of two on one store would otherwise take the newer one's fields off it.
    /// </summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Unknown { get; set; }

    /// <summary>Length of a run id: random hex, then the issuing store's <see cref="Store.Tag"/>.</summary>
    public const int IdLength = 16;

    /// <summary>
    /// A fresh run id: ten random hex digits, then the tag of the store issuing it, so the id says
    /// whose it is wherever it travels — into TMAN_RUN_ID, and from there into a container's label.
    /// The random part leads, so an id prefix typed at `tman status` still tells runs apart.
    /// </summary>
    public static string NewId() =>
        Guid.NewGuid().ToString("N")[..(IdLength - Store.TagLength)] + Store.Tag;

    /// <summary>
    /// True once the containers labelled with this run (see <see cref="Containers"/>) have been dealt
    /// with: docker was asked after the run ended and none were left up, or there is no docker to
    /// ask. Until then an ended run is what sends the sweep to docker. False on records from before.
    /// </summary>
    public bool ContainersSwept { get; set; }

    /// <summary>The names of the containers labelled with this run that tman removed once it was over; null for none.</summary>
    public string[]? RemovedContainers { get; set; }

    /// <summary>What the run was predicted to use when it was admitted, from its key's history; null without one.</summary>
    public History.Prediction? Prediction { get; set; }

    public bool IsNested => ParentId is not null;

    /// <summary>True once the run reached a terminal state and can be pruned.</summary>
    public bool IsFinished => State is not (RunState.Running or RunState.Queued);

    /// <summary>
    /// What the end means for the fleet (<see cref="RunOutcome"/>): passed, failed-verdict, infra-failed, cancelled or
    /// unknown; null while the run is live. Derived from the record's own fields, so it is written into the record file
    /// at every save and reads the same in <c>tman list --json</c>; never read back.
    /// </summary>
    public string? Outcome => RunOutcome.Of(this)?.Outcome;
    /// <summary>The <see cref="Outcome"/>'s cause, a short kebab-case word (queue-timeout, tests-failed, caller-gone…).</summary>
    public string? OutcomeCause => RunOutcome.Of(this)?.Cause;
    /// <summary>For a cancelled run, whose act it was: owner, system or relocated.</summary>
    public string? CancelledBy => RunOutcome.Of(this)?.CancelledBy;

    /// <summary>Minimum id characters accepted as a prefix, short enough to type and long enough to be unique.</summary>
    public const int MinIdPrefix = 4;

    public bool Matches(string nameOrId) =>
        string.Equals(Name, nameOrId, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(Id, nameOrId, StringComparison.OrdinalIgnoreCase) ||
        (nameOrId.Length >= MinIdPrefix && Id.StartsWith(nameOrId, StringComparison.OrdinalIgnoreCase));
}

/// <summary>A queue a run books besides its own, and how many of its slots.</summary>
/// <summary>A run admitted past a draining waiter: whom, by which rule, and the projection it relied on (E4).</summary>
public sealed class PassNote
{
    public string Drainer { get; set; } = "";
    /// <summary><c>ends-first</c> (its p90 ends before the drainer could start) or <c>beside</c> (the drainer's start moves no later with it).</summary>
    public string Rule { get; set; } = "";
    /// <summary>When it was projected to end (admission plus its p90), for <c>ends-first</c>; null for <c>beside</c>, which assumes it never ends.</summary>
    public DateTime? EndUtc { get; set; }
    /// <summary>When the drainer was projected to start, at this admission.</summary>
    public DateTime? DrainerStartUtc { get; set; }
}

public sealed class AlsoQueue
{
    public required string Name { get; set; }
    public int Slots { get; set; } = 1;
}

[JsonSourceGenerationOptions(WriteIndented = false)]
[JsonSerializable(typeof(RunRecord))]
internal partial class RunRecordJsonContext : JsonSerializerContext;

/// <summary>
/// Reporting view of a record. The default encoder escapes quotes and angle brackets to \uXXXX,
/// which is safe for HTML but turns a shell command line into something nobody can read; this is
/// console output, so it uses the relaxed encoder.
/// </summary>
internal static class RunRecordReport
{
    static readonly RunRecordJsonContext Context = new(new JsonSerializerOptions
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    });

    public static string ToJson(RunRecord r) => JsonSerializer.Serialize(r, Context.RunRecord);
}

public static class Store
{
    public static string Root =>
        Environment.GetEnvironmentVariable("TMAN_HOME")
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".tman");

    static string RunsDir => Path.Combine(Root, "runs");

    /// <summary>
    /// Where a run's record goes once nothing live can need it (<see cref="Archivable"/>): `runs/done`.
    /// The live directory is what every queued run re-reads on every wake of its admission loop, and
    /// finished records used to sit in it for the whole retention window: build3's store held 4,306
    /// records (26 MB), nearly all finished, and each of about 28 waiters held 51-81 MB of RSS from
    /// parsing them, against ~25 MB on a small store, with the host's swap full (2026-12-12).
    ///
    /// A subdirectory of <see cref="RunsDir"/>, not a second root: it is on the same filesystem, so a
    /// record moves into it by one rename(2), never a copy across devices; every enumeration of the
    /// store is <c>*.json</c> in the top directory only (an older tman's admission, prune and peer
    /// read, the lock sweep, `tman watch`), so all of them stop paying for history without a change;
    /// and the event-file watchers are not recursive, so a move wakes nothing it did not wake before.
    /// </summary>
    static string ArchiveDir => Path.Combine(RunsDir, "done");

    public const int TagLength = 6;

    /// <summary>
    /// The tag every run id this store issues ends in: a hash of the machine and the store's path.
    /// Every tman on a host shares its docker daemon, but not its store — another user's, a Windows
    /// tman beside the one in WSL, a test's throwaway TMAN_HOME — so a container labelled with a run
    /// this store has no record of is only this store's to remove when the id carries this tag.
    /// </summary>
    public static string Tag
    {
        get
        {
            var identity = Environment.MachineName + "\n" + Path.GetFullPath(Root);
            var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(identity));
            return Convert.ToHexStringLower(hash)[..TagLength];
        }
    }

    /// <summary>
    /// True when this store issued <paramref name="id"/>. An id from before ids carried a tag is
    /// claimed by no store: nothing in it says whose it was.
    /// </summary>
    public static bool Issued(string id) =>
        id.Length == RunRecord.IdLength && id.EndsWith(Tag, StringComparison.Ordinal);

    public static void EnsureDirs() => Writing(() => Directory.CreateDirectory(RunsDir));

    /// <summary>
    /// A write to the store, with a refusal from the filesystem — read-only mount, permissions, no
    /// space, a home that is not a directory — reported as <see cref="Unwritable"/>. Only IO faults
    /// map; anything else is a defect and propagates as it is.
    /// </summary>
    internal static T Writing<T>(Func<T> write)
    {
        try { return write(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw Unwritable(e); }
    }

    static void Writing(Action write) => Writing(() => { write(); return 0; });

    /// <summary>
    /// tman does not run a command it cannot record: an unrecorded run is one nothing can list,
    /// reap, or cap across processes. The everyday cause is an agent sandbox that mounts $HOME
    /// read-only, so that is the first thing the instructions name.
    /// </summary>
    internal static KnownError Unwritable(Exception cause) => new(
        $"cannot write its run store {RunsDir}: {cause.Message}",
        [
            "tman records every run there to enforce caps and reap orphans, and will not run a command it cannot record.",
            $"Inside an agent sandbox, make {Root} writable. For Codex, use a permissions profile that",
            $"extends \":workspace\" and adds \"{Root}\" = \"write\" under its filesystem table.",
            "Otherwise check the directory's owner, permissions, and free space, or set TMAN_HOME to a",
            "writable directory that every tman on this machine shares.",
        ],
        Runner.ExitStoreUnwritable,
        cause);

    internal static string PathFor(string id) => Path.Combine(RunsDir, id + ".json");

    static string ArchivePathFor(string id) => Path.Combine(ArchiveDir, id + ".json");

    /// <summary>
    /// The archive's index: one <see cref="RunSummary"/> line per archived run, appended under the archive
    /// lock before the record moves. History is read from here (<see cref="LoadHistory"/>), never by
    /// opening every archived record.
    /// </summary>
    internal static string IndexPath => Path.Combine(ArchiveDir, "index.jsonl");

    /// <summary>
    /// True when a record file for <paramref name="id"/> is on disk, readable or not. The id may come
    /// from a container label anyone could have written, so only a plain token is looked up.
    /// </summary>
    public static bool RecordExists(string id)
    {
        if (id.Length == 0 || !id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')) return false;
        try { return File.Exists(PathFor(id)) || File.Exists(ArchivePathFor(id)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>A housekeeping stamp file in the store, named <paramref name="name"/>.</summary>
    internal static string MarkerPath(string name) => Path.Combine(RunsDir, name);

    /// <summary>
    /// Whether the lock file at <paramref name="path"/> is one a run keeps until it ends: its name (<see cref="LockPathFor"/>) or a slot of its
    /// bucket. Every other lock of the store is held for a moment, and somebody may be waiting for it.
    /// </summary>
    internal static bool IsForARunsLife(string path) =>
        System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(path), @"-[0-9a-f]{8}(-slot\d+)?\.lock$");

    public static string LockPathFor(string runKey) =>
        Path.Combine(RunsDir, RunKey.LockStem(runKey) + ".lock");

    /// <summary>
    /// One of a bucket's parallel slots. Claimed, held, and given up exactly as the dedup name lock
    /// is — one <see cref="TryClaimLock"/> serves both — hence the shared `.lock` suffix.
    /// </summary>
    public static string SlotPathFor(string runKey, int slot) =>
        Path.Combine(RunsDir, $"{RunKey.LockStem(runKey)}-slot{slot}.lock");

    /// <summary>
    /// The serializing lock a queue's admission decision is made under. Holding it while the
    /// admitted set is read and the run either recorded as admitted or left waiting is what keeps
    /// two runners from both reading the same set and both concluding they fit. Claimed transiently,
    /// never held for the run's life — admission is carried by the record, so a dead runner's
    /// admission is reaped by the sweep rather than wedging the queue on an abandoned handle.
    /// </summary>
    public static string GatePathFor(string runKey) =>
        Path.Combine(RunsDir, $"{RunKey.LockStem(runKey)}-gate.lock");

    /// <summary>
    /// The lock a detached hold's owner is changed under (`tman hold transfer`), and under which the hold is
    /// ended after re-reading it (<see cref="Reaper.EndDetachedHold"/>: the sweep, `tman release`, `tman kill`),
    /// so no two of them interleave. Store-wide and claimed transiently: each holds it for one record read and one save.
    /// </summary>
    internal static string HoldOwnerLockPath => Path.Combine(RunsDir, "hold-owner.lock");

    /// <summary>
    /// The lock a record is changed under by anyone who is not its own live runner: the sweep ending an
    /// orphan, `tman kill` ending a run whose runner is gone, the arbiter writing a waiter's admission, a
    /// waiter ending itself while its queue's gate is held, a container sweep marking an ended run. Store-wide
    /// and claimed transiently: each holder holds it for one record read and one save (<see cref="ChangeIfStill"/>).
    /// </summary>
    internal static string RecordLockPath => Path.Combine(RunsDir, "record.lock");

    /// <summary>How long a change on another's behalf waits for <see cref="RecordLockPath"/>. Its holders hold it for one read and one save.</summary>
    internal static readonly TimeSpan RecordLockWait = TimeSpan.FromSeconds(2);

    /// <summary>Claims <see cref="RecordLockPath"/>, retrying for up to <paramref name="wait"/>; null when it stayed held.</summary>
    internal static FileStream? ClaimRecordLock(TimeSpan wait)
    {
        EnsureDirs();
        var deadline = Stopwatch.GetTimestamp() + (long)(Stopwatch.Frequency * wait.TotalSeconds);
        for (;;)
        {
            var held = Writing(() => TryClaimLock(RecordLockPath));
            if (held is not null) return held;
            if (Stopwatch.GetTimestamp() >= deadline) return null;
            Thread.Sleep(2);
        }
    }

    /// <summary>
    /// Changes the record <paramref name="id"/> on another's behalf, judged on the record as it is NOW, not
    /// on a copy read earlier. THE RULE: <em>a record is changed by anyone but its own live runner only
    /// under <see cref="RecordLockPath"/>, after reading it again there, and the outcome of a finished one is
    /// never changed so.</em> (A detached hold has no runner; it is ended, and its owner changed, under
    /// <see cref="HoldOwnerLockPath"/> instead, by the same rule. <see cref="Containers"/> adds to a finished
    /// record what it removed for the run.) A copy read earlier is a guess: between the read and the save its runner can write
    /// the outcome, archive it and exit (archiving deletes the kill request the outcome was made from), and a
    /// save of the copy then replaced a run killed on request (exit 75) with "child exit status unknown"
    /// (exit 130) — the run.kdl failures on beagle-ab, 2026-12-17. The lock orders this writer against every
    /// other one that follows the rule (a second sweep, `tman kill`, the arbiter); the runner needs none,
    /// because a sweeper acts only once the runner is gone, and the runner writes nothing after it is.
    /// <paramref name="change"/> sees the fresh record and returns false to leave it as it is. Returns the
    /// record as saved, or null when nothing was saved: the record is gone or finished, the change declined,
    /// or the lock stayed held (the next sweep, or the next pass, looks again).
    /// </summary>
    internal static RunRecord? ChangeIfStill(string id, Func<RunRecord, bool> change, TimeSpan? wait = null)
    {
        using var held = ClaimRecordLock(wait ?? RecordLockWait);
        if (held is null) return null;
        if (Load(id) is not { IsFinished: false } now || !change(now)) return null;
        Save(now);
        return now;
    }

    /// <summary>
    /// Saves <paramref name="copy"/>, a record another process may also be writing, only if the record on disk
    /// still satisfies <paramref name="still"/> — under <see cref="RecordLockPath"/>, so no writer that follows
    /// <see cref="ChangeIfStill"/>'s rule lands between the look and the save. False when it did not save:
    /// the record changed under the copy, or the lock stayed held.
    /// </summary>
    internal static bool SaveIfStill(RunRecord copy, Func<RunRecord, bool> still, TimeSpan? wait = null)
    {
        using var held = ClaimRecordLock(wait ?? RecordLockWait);
        if (held is null) return false;
        if (Load(copy.Id) is not { } now || !still(now)) return false;
        Save(copy);
        return true;
    }

    /// <summary>
    /// How long a save that must land waits out a destination another process holds before it is
    /// reported as <see cref="Unwritable"/>. The swap being waited on takes microseconds, but on Windows
    /// anything that opens the record without sharing delete holds the rename off for as long as it has
    /// it open: a virus scanner opening the fresh file, or a script reading the store with Get-Content
    /// (which shares read and write, not delete). About one second was the bound through 0.16.0, and on
    /// beagle-ab-win (2026-12-13) a reader held a live build's record longer than that, and the build was
    /// killed 3.7 minutes in as one tman "can no longer record". Ten seconds is long enough for a reader
    /// to finish on a loaded machine and short enough that a store that is really gone is still
    /// reported, not waited on.
    /// </summary>
    internal static readonly TimeSpan SaveBudget = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How long one heartbeat of a live run waits for a held destination before it gives up for this
    /// tick (<see cref="SaveLive"/>). The next tick saves a newer copy anyway, so waiting longer here
    /// only delays the caps the runner checks between heartbeats.
    /// </summary>
    internal static readonly TimeSpan HeartbeatBudget = TimeSpan.FromSeconds(2);

    /// <summary>The pause before the next rename: 4 ms doubling to a 250 ms ceiling.</summary>
    static int RenamePauseMs(int attempt) => Math.Min(2 << Math.Min(attempt, 10), 250);

    /// <summary>
    /// The rename a save uses. A test replaces it for its own async flow only, so a test that refuses
    /// renames reaches its own runner and never a test running beside it.
    /// </summary>
    static readonly AsyncLocal<Action<string, string>?> s_renameForTest = new();

    internal static Action<string, string>? RenameForTest
    {
        get => s_renameForTest.Value;
        set => s_renameForTest.Value = value;
    }

    static Action<string, string> Rename => s_renameForTest.Value ?? StoreRename.Replace;

    /// <summary>
    /// Writes a record whole. A reader sees the previous record or this one and never a half-written
    /// file, because the record is built under a per-writer temp name and put in place by a rename.
    ///
    /// THE INVARIANT: <em>a save either lands the record or throws, and a rename refused because
    /// another process holds the destination at that instant is not a fault.</em> POSIX rename(2)
    /// does not report that case at all; on Windows a rename onto a file someone has open without
    /// sharing delete fails with a sharing violation, which is how a runner threw out of the middle of
    /// a live run on win-x64 while every POSIX target passed. That one case is waited out, for up to
    /// <see cref="SaveBudget"/>. What has not settled by then is thrown, never swallowed — a save that
    /// reported success without placing the record would leave the run's state silently behind. A
    /// save that can afford to wait for the next one says so with <see cref="SaveLive"/> instead.
    ///
    /// The rename is <see cref="StoreRename.Replace"/>: on Windows a POSIX-semantics rename, which
    /// replaces the record even while another tman is reading it (MoveFileEx refuses that outright,
    /// and under several agents it refused often enough to kill runs); elsewhere, and on a volume
    /// without it, File.Move(overwrite: true), which is rename(2) on POSIX.
    /// </summary>
    public static void Save(RunRecord r) =>
        Save(r, Rename);

    /// <summary>
    /// Save with the rename (and the wait) injected. The one case this has to get right — another
    /// process holding the destination at that instant — is a thing rename(2) never reports and
    /// Windows always might, so on any POSIX host it can only be driven from here.
    /// </summary>
    internal static void Save(RunRecord r, Action<string, string> rename, TimeSpan? budget = null) =>
        Place(r, rename, budget ?? SaveBudget, mayDefer: false);

    /// <summary>
    /// The save of a live run's heartbeat: the record of a run that is already started and already
    /// recorded, which the next heartbeat saves again. A destination another process still holds
    /// after <see cref="HeartbeatBudget"/> is returned, not thrown — the record on disk is a heartbeat
    /// behind, which is no fault, and the caller keeps its command running and tries again next time.
    /// Every other fault (a store that cannot take the temp file, a home that has gone) is thrown as
    /// <see cref="Unwritable"/>, exactly as <see cref="Save(RunRecord)"/> throws it. Null when the
    /// record landed.
    /// </summary>
    public static Exception? SaveLive(RunRecord r) => SaveLive(r, Rename, HeartbeatBudget);

    internal static Exception? SaveLive(RunRecord r, Action<string, string> rename, TimeSpan budget) =>
        Place(r, rename, budget, mayDefer: true);

    static Exception? Place(RunRecord r, Action<string, string> rename, TimeSpan budget, bool mayDefer) => Writing(() =>
    {
        EnsureDirs();
        // THE schema rule, in the one place that writes a record whoever saves it (the arbiter, the run's own heartbeat, its end): a run waiting
        // to be admitted in several queues is saved as a schema an older tman leaves alone, and every other state, admitted and ended
        // included, as the one it reads (so it counts the run's own queue's booking right, and the archive takes a finished one)
        r.Schema = r.WaitsJointly ? RunRecord.JointWaitingSchema : RunRecord.CurrentSchema;
        // a detached hold's usage is kept beside its record while it lasts; the save that ends it takes it in
        HoldUsage.FoldOnEnd(r);
        // one record has two writers — its own runner, and the housekeeping sweep any other tman
        // command runs — so the temp name is per writer: on a shared one, whichever renames second
        // finds the file already gone and throws in the middle of a run
        var tmp = $"{PathFor(r.Id)}.{Environment.ProcessId}-{Environment.CurrentManagedThreadId}.tmp";
        var placed = false;
        try
        {
            File.WriteAllText(tmp, JsonSerializer.Serialize(r, RunRecordJsonContext.Default.RunRecord));
            var waited = Stopwatch.StartNew();
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    rename(tmp, PathFor(r.Id));
                    placed = true;
                    break;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException
                                          && OnlyTheDestinationIsLeftToBlame(tmp))
                {
                    var pause = RenamePauseMs(attempt);
                    if (waited.Elapsed + TimeSpan.FromMilliseconds(pause) > budget)
                    {
                        if (mayDefer) return e;
                        throw;
                    }
                    Thread.Sleep(pause);
                }
            }
        }
        // a save that did not land takes its temp file with it: the next save writes a fresh one, and
        // one left behind is a leftover nothing else owns (beagle-ab-win kept the killed build's)
        finally
        {
            if (!placed)
            {
                try { File.Delete(tmp); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        }
        // a finished queue member releases its admission: that, and an admission granted
        // (touched by whoever admits the run), is what wakes a queue's waiters. A periodic
        // heartbeat save of a live run is not finished and so wakes nobody.
        if (r is { Queue: { } queue, State: not (RunState.Running or RunState.Queued) })
        {
            TouchQueue(Admission.QueueKey(queue));
            foreach (var also in r.AlsoQueues ?? []) TouchQueue(Admission.QueueKey(also.Name));
            // a member of a class leaves room a member waiting in another queue may need
            RunClass.WakeOnMemberEnd(r);
        }
        // landed live first, archived second: a crash in between leaves the finished
        // record live, where the next sweep moves it, and never a live copy older than
        // the archived one (live wins a duplicate, so that would read back as running)
        if (Archivable(r)) ArchiveSaved(r.Id);
        HoldUsage.ForgetOnEnd(r);
        return (Exception?)null;
    });

    /// <summary>
    /// True when the only thing left that can have refused the rename is another writer holding the
    /// destination: the record is still there to be placed, and the directory is still there to take
    /// it. A temp file that has gone, or a tman home that has, is a fault in its own right, and
    /// waiting on one only delays the report.
    /// </summary>
    static bool OnlyTheDestinationIsLeftToBlame(string tmp) =>
        File.Exists(tmp) && Directory.Exists(RunsDir);

    /// <summary>The record for <paramref name="id"/>, live or archived; the live copy wins a duplicate.</summary>
    public static RunRecord? Load(string id) => ReadFile(PathFor(id)) ?? ReadFile(ArchivePathFor(id));

    /// <summary>
    /// As <see cref="Load"/>, for a caller to whom "there is none" and "it cannot be read just now" are different answers:
    /// false when a file is there and stayed unreadable (another program has it open, no file handle was to be had).
    /// </summary>
    internal static bool TryLoad(string id, out RunRecord? record)
    {
        for (var attempt = 0; ; attempt++)
        {
            record = Load(id);
            if (record is not null || !(File.Exists(PathFor(id)) || File.Exists(ArchivePathFor(id)))) return true;
            if (attempt == 20) return false;
            Thread.Sleep(10);
        }
    }

    /// <summary>The record in the store file at <paramref name="path"/>, or null when it cannot be read.</summary>
    internal static RunRecord? LoadPath(string path) => ReadFile(path);

    internal static string KillRequestPathFor(string id) => Path.Combine(RunsDir, id + ".kill");

    static string StartingPathFor(string id) => Path.Combine(RunsDir, id + ".starting");

    /// <summary>
    /// Says that run <paramref name="id"/> is starting its command before its record says so: an unqueued run saves its record
    /// only once its child has started (the record carries the child's pid and start), and a child that re-enters tman at once
    /// looks first. Nesting.LoadLive waits for the record while this marker is there. The mark names the runner that wrote it
    /// (pid and start), so a mark whose runner died before it could take it back is no start under way; and the parent and
    /// outer run the starting run is the work of, so a release of that hold sees work whose record is not saved yet
    /// (<see cref="StartingUnder"/>). Best effort: a store that cannot take it leaves the child to the short wait it had before.
    /// </summary>
    internal static void MarkStarting(string id, string? parentId = null, string? outerId = null, bool required = false)
    {
        try { WriteMark(StartingPathFor(id), RunnerLines() + $"parent={parentId ?? ""}\nouter={outerId ?? ""}\n"); }
        // a run that is the work of another must be seen by that run's release: a mark it could not write is one nothing sees
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { if (required) throw Unwritable(e); }
    }

    /// <summary>
    /// Says in the starting mark that the command runs, as <paramref name="pid"/>: until the record is saved the mark is all that
    /// knows of it, and should the runner die there, the next sweep ends the process it names (<see cref="SweepStartingMarks"/>,
    /// <see cref="Reaper.ReapOrphans(bool)"/>) rather than leave it running with nothing that lists it, kills it or books it.
    /// What is left is the moment between the process's start and this, and the sweep of an older tman, which drops the mark
    /// unread. Best effort, as an optional <see cref="MarkStarting"/> is.
    /// </summary>
    internal static void MarkStarted(string id, string? parentId, string? outerId, int pid, DateTime startUtc, long? startTicks)
    {
        try
        {
            WriteMark(StartingPathFor(id), RunnerLines() + $"parent={parentId ?? ""}\nouter={outerId ?? ""}\n" +
                $"child={pid}\nchildstart={startUtc.Ticks}\nchildticks={startTicks?.ToString(CultureInfo.InvariantCulture) ?? ""}\n");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>The lines that name this process as a mark's writer: its pid and its start, which a reader checks it still is.</summary>
    static string RunnerLines()
    {
        var me = ProcUtil.OwnStart();
        return $"pid={Environment.ProcessId}\nstart={me.Utc.Ticks}\nticks={me.Ticks?.ToString(CultureInfo.InvariantCulture) ?? ""}\n";
    }

    /// <summary>
    /// Writes a mark whole or not at all: to a temporary file, then renamed over the mark. A reader never finds it empty or half
    /// written, which a rewrite in place (truncate, then write) showed it between the two, read as a mark naming nothing.
    /// </summary>
    internal static void WriteMark(string path, string text)
    {
        var tmp = $"{path}.{Environment.ProcessId}-{Environment.CurrentManagedThreadId}.tmp";
        try
        {
            // a store a run has not saved into yet may have no runs directory
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(tmp, text);
            // as a record's save: on Windows File.Move is refused while anyone reads the mark (a sweep, a run looking at its parent)
            StoreRename.Replace(tmp, path);
        }
        catch
        {
            Delete(tmp);
            throw;
        }
    }

    /// <summary>Takes back <see cref="MarkStarting"/> once the record is saved, or the start failed.</summary>
    internal static void ClearStarting(string id) => Delete(StartingPathFor(id));

    /// <summary>
    /// How long a mark that does not name its runner (an older tman wrote it, empty) is taken as a start under way. Past it the
    /// mark is a leftover: a start takes milliseconds, and a stall long enough to pass this is what Nesting.ParentStartDeadline
    /// already stops a waiting child for.
    /// </summary>
    internal static TimeSpan UnnamedMarkLife = TimeSpan.FromSeconds(60);

    /// <summary>
    /// What a starting mark says: its runner, the runs the starting run is the work of, and the command's process once it runs
    /// (<see cref="MarkStarted"/>; <see cref="ChildPid"/> is 0 before that).
    /// </summary>
    internal sealed record StartingMark(string Id, int Pid, DateTime? RunnerStartUtc, long? RunnerStartTicks, string? ParentId, string? OuterId,
        DateTime WrittenUtc, int ChildPid, DateTime? ChildStartUtc, long? ChildStartTicks);

    /// <summary>The starting mark of run <paramref name="id"/>, or null when there is none (or it cannot be read).</summary>
    internal static StartingMark? ReadStarting(string id) => ReadStartingAt(StartingPathFor(id), id);

    /// <summary>As <see cref="ReadStarting"/>, but false where a mark is there and cannot be read just now.</summary>
    internal static bool TryReadStarting(string id, out StartingMark? mark)
    {
        mark = ReadStarting(id);
        return mark is not null || !File.Exists(StartingPathFor(id));
    }

    static StartingMark? ReadStartingAt(string path, string id)
    {
        try
        {
            var written = File.GetLastWriteTimeUtc(path);
            // shared as every store reader is, so a runner renaming its mark over this one is never refused by the read
            var text = ReadShared(path);
            int pid = 0, childPid = 0;
            DateTime? start = null, childStart = null;
            long? ticks = null, childTicks = null;
            string? parent = null, outer = null;
            foreach (var line in text.Split('\n'))
            {
                var eq = line.IndexOf('=');
                if (eq <= 0) continue;
                var (key, value) = (line[..eq], line[(eq + 1)..].TrimEnd('\r'));
                switch (key)
                {
                    case "pid": int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out pid); break;
                    case "child": int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out childPid); break;
                    case "start" or "childstart" when long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var t)
                                                      && t is >= 0 && t <= DateTime.MaxValue.Ticks:
                        if (key == "start") start = new DateTime(t, DateTimeKind.Utc);
                        else childStart = new DateTime(t, DateTimeKind.Utc);
                        break;
                    case "ticks" or "childticks" when long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var k):
                        if (key == "ticks") ticks = k;
                        else childTicks = k;
                        break;
                    case "parent" when value.Length > 0: parent = value; break;
                    case "outer" when value.Length > 0: outer = value; break;
                }
            }
            return new StartingMark(id, pid, start, ticks, parent, outer, written, childPid, childStart, childTicks);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// True while the runner that wrote <paramref name="mark"/> lives: a mark it could not take back (killed, or crashed between
    /// the mark and the save) is no start under way. A mark that names no runner counts for <see cref="UnnamedMarkLife"/>.
    /// </summary>
    internal static bool StartUnderWay(StartingMark mark) =>
        mark.Pid > 0
            // the start is compared even for this process's own pid: a runner that died may have left its pid to this one
            ? ProcUtil.Identify(mark.Pid, mark.RunnerStartUtc, mark.RunnerStartTicks) == ProcessIdentity.Mine
            : DateTime.UtcNow - mark.WrittenUtc < UnnamedMarkLife;

    /// <summary>True while run <paramref name="id"/> has said it is starting, has not saved its record yet, and its runner lives.</summary>
    internal static bool IsStarting(string id) => ReadStarting(id) is { } m && StartUnderWay(m);

    /// <summary>The starting marks under way whose run is the work of <paramref name="holdId"/> (its parent or outer run).</summary>
    internal static List<string> StartingUnder(string holdId)
    {
        var found = new List<string>();
        foreach (var path in StartingMarkPaths())
        {
            var id = Path.GetFileNameWithoutExtension(path);
            if (ReadStartingAt(path, id) is { } m && (m.ParentId == holdId || m.OuterId == holdId) && StartUnderWay(m)) found.Add(id);
        }
        return found;
    }

    static string[] StartingMarkPaths()
    {
        try { return Directory.Exists(RunsDir) ? Directory.GetFiles(RunsDir, "*.starting") : []; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }

    /// <summary>
    /// Removes the starting marks no start is behind any more: the runner died before it could take its mark back, so nothing
    /// will. A command such a mark names is ended first; where part of it could not be, the mark stays, for the next sweep.
    /// While an unfinished record of the run is there the mark stays too: a live runner may be about to write its command into
    /// it, and with the runner gone it is <see cref="Reaper.ReapOrphans(bool)"/> that ends the command and says so in the
    /// record. A live runner's mark goes once its record names the command: past the queue, and for a service past its next start. Returns how many went.
    /// </summary>
    internal static int SweepStartingMarks(bool quiet = true)
    {
        var removed = 0;
        foreach (var path in StartingMarkPaths())
        {
            var id = Path.GetFileNameWithoutExtension(path);
            if (ReadStartingAt(path, id) is not { } m || !TryLoad(id, out var record)) continue;
            if (StartUnderWay(m))
            {
                if (record is null or { State: RunState.Queued } or { Supervised: not null, Pid: 0, IsFinished: false }) continue;
            }
            else if (record is { IsFinished: false }) continue;
            else if (m.ChildPid > 0 && ProcUtil.Identify(m.ChildPid, m.ChildStartUtc, m.ChildStartTicks) == ProcessIdentity.Mine)
            {
                if (!quiet) Console.Error.WriteLine($"tman: reaping orphan pid {m.ChildPid} (id {id}): its tman died before it recorded it");
                if (!ProcUtil.KillTree(m.ChildPid, m.ChildStartUtc, m.ChildStartTicks)) continue;
            }
            if (Delete(path)) removed++;
        }
        return removed;
    }

    /// <summary>
    /// Says that hold <paramref name="id"/> is being released, before the release looks for work under it: a run about to nest
    /// under the hold writes its starting mark first and then looks for this, so one of the two always sees the other
    /// (<see cref="Nesting.VerifyParentStillHolds"/>). It names the releasing process as a starting mark does, so one a release
    /// left when it was killed mid-scan stops no run once that process is gone, and the sweep removes it. Taken back when the
    /// release is refused or fails; a finished hold's goes with it.
    /// </summary>
    /// <remarks>
    /// Each release writes a mark of its own (<c>runs/&lt;hold&gt;.&lt;nonce&gt;.releasing</c>), never over another's: the sweep
    /// reads a mark, finds its releaser dead and deletes it, and a release that had renamed its own mark over that one between
    /// the read and the delete lost it, so a run about to nest saw no release and ran unbooked under a hold being released.
    /// A file only its writer ever writes is one the sweep's verdict on it stays true for. Returns the mark, which the caller
    /// takes back with <see cref="ClearReleasing"/>.
    /// </remarks>
    internal static string MarkReleasing(string id)
    {
        var path = Path.Combine(RunsDir, $"{id}.{Guid.NewGuid():N}.releasing");
        Writing(() => WriteMark(path, RunnerLines()));
        return path;
    }

    /// <summary>Takes back the mark <see cref="MarkReleasing"/> wrote, and only that one.</summary>
    internal static void ClearReleasing(string mark) => Delete(mark);

    /// <summary>True while a release of hold <paramref name="id"/> is under way: a mark of it is there and the process that wrote it lives.</summary>
    internal static bool IsReleasing(string id) =>
        ReleasingMarkPaths(id).Any(path => ReadStartingAt(path, id) is { } m && StartUnderWay(m));

    /// <summary>The release marks of hold <paramref name="id"/>, or of every hold; none when the store cannot be listed.</summary>
    static string[] ReleasingMarkPaths(string? id = null)
    {
        try { return Directory.Exists(RunsDir) ? Directory.GetFiles(RunsDir, (id is null ? "*" : id + ".*") + ".releasing") : []; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }

    /// <summary>The hold a release mark's file name names: the part before its first dot.</summary>
    static string ReleasingHoldOf(string path) => Path.GetFileName(path).Split('.')[0];

    /// <summary>Removes release marks whose releaser is gone (killed mid-scan): nothing else would, while the hold lives on.</summary>
    internal static int SweepReleasingMarks()
    {
        var removed = 0;
        // a mark is written by its releaser alone, never over: one read dead stays dead, so the delete takes no one else's
        foreach (var path in ReleasingMarkPaths())
            if (ReadStartingAt(path, ReleasingHoldOf(path)) is { } m && !StartUnderWay(m) && Delete(path)) removed++;
        return removed;
    }

    /// <summary>Where a run's program may leave its exit hint (<see cref="RunRecord.ExitHint"/>); its runner reads and removes it.</summary>
    internal static string ExitHintPathFor(string id) => Path.Combine(RunsDir, id + ".exit-hint");

    /// <summary>The longest exit hint read: a word, never a report.</summary>
    internal const int MaxExitHintBytes = 64;

    /// <summary>
    /// The exit hint the program left for run <paramref name="id"/>, removed as it is read; null when there is none or it is
    /// not one short kebab-case word. Anything else is not a hint and is not kept, but never silently: tman says so on stderr.
    /// </summary>
    public static string? TakeExitHint(string id) => TakeExitHint(id, out DateTime? _);

    /// <summary>As <see cref="TakeExitHint(string)"/>, with when the hint was written (null when there is none).</summary>
    public static string? TakeExitHint(string id, out DateTime? writtenUtc)
    {
        try { writtenUtc = File.Exists(ExitHintPathFor(id)) ? File.GetLastWriteTimeUtc(ExitHintPathFor(id)) : null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { writtenUtc = null; }
        var hint = TakeExitHint(id, out string? refused);
        if (refused is not null) Runner.Say($"tman: exit hint ignored: {refused}; a hint is one word, such as busy");
        return hint;
    }

    internal static string? TakeExitHint(string id, out string? refused)
    {
        refused = null;
        var path = ExitHintPathFor(id);
        string? text = null;
        try
        {
            using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var buf = new byte[MaxExitHintBytes + 1];
            var n = f.ReadAtLeast(buf, buf.Length, throwOnEndOfStream: false);
            if (n <= MaxExitHintBytes) text = System.Text.Encoding.UTF8.GetString(buf, 0, n).Trim();
            else refused = $"over {MaxExitHintBytes} bytes";
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { refused = $"cannot read it: {e.Message}"; }
        finally { Delete(path); }
        if (text is null) return null;
        if (text.Length is > 0 and <= 32 && text.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-')) return text;
        refused = text.Length == 0 ? "the file is empty" : "not one lower-case word";
        return null;
    }

    /// <summary>
    /// Asks a run to end as killed, for <paramref name="reason"/>. A live runner is the only writer
    /// of its record — a second writer saving the outcome loses it to the runner's next save of the
    /// copy it holds — so whoever kills a run leaves this beside the record first and lets the
    /// runner write the outcome from it. Written whole by a rename, like the record.
    /// </summary>
    /// <param name="now">Without the grace the run's tman would give its command (<see cref="KillsNow"/>).</param>
    public static void RequestKill(string id, string reason, bool now = false) => Writing(() =>
    {
        EnsureDirs();
        var tmp = $"{KillRequestPathFor(id)}.{Environment.ProcessId}-{Environment.CurrentManagedThreadId}.tmp";
        // a later request without it does not take an earlier `--now` back
        File.WriteAllText(tmp, now || KillsNow(id) ? reason + NowMark : reason);
        StoreRename.Replace(tmp, KillRequestPathFor(id));
    });

    const string NowMark = "\n--now";

    /// <summary>The reason a kill was requested for, or null when none was.</summary>
    public static string? ReadKillRequest(string id) =>
        ReadRequest(id) is not { } text ? null : text.EndsWith(NowMark, StringComparison.Ordinal) ? text[..^NowMark.Length] : text;

    /// <summary>Whether the kill was requested with `--now`. A request that cannot be read says nothing: the stop goes on with its grace, and then kills.</summary>
    internal static bool KillsNow(string id)
    {
        try { return ReadRequest(id)?.EndsWith(NowMark, StringComparison.Ordinal) == true; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    static string? ReadRequest(string id)
    {
        try { return ReadShared(KillRequestPathFor(id)); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    /// <summary>
    /// Reads a store file without standing in the way of a writer replacing it. File.ReadAllText
    /// opens without FILE_SHARE_DELETE, and on Windows a rename onto a file someone holds that way is
    /// refused even to a POSIX-semantics rename (<see cref="StoreRename"/>): with several tman
    /// processes listing the store at once (every queued run polls it), a runner's save kept landing
    /// on a record another tman was reading, ran out of retries, and the run was killed as one tman
    /// "can no longer record". Sharing delete lets that rename through; the reader keeps the version
    /// it opened.
    /// </summary>
    internal static string ReadShared(string path)
    {
        using var reader = new StreamReader(OpenForRead(path));
        return reader.ReadToEnd();
    }

    /// <summary>How every reader opens a store file (see <see cref="ReadShared"/>).</summary>
    internal static FileStream OpenForRead(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    internal static string RecordPathFor(string id) => PathFor(id);

    /// <summary>
    /// The records in the live directory: every run that is queued or under way, plus the few finished
    /// ones not yet archived — a run whose containers are still owed a sweep, one an older tman wrote,
    /// one saved a moment ago. Callers still filter on <see cref="RunRecord.IsFinished"/>. This is the
    /// read for anything that runs per admission attempt, per reap or per booking: admission, capacity,
    /// the reaper, confinement, containers, hold transfer. It never opens the archive.
    /// </summary>
    public static List<RunRecord> LoadLive()
    {
        EnsureDirs();
        var list = new List<RunRecord>();
        foreach (var f in Directory.EnumerateFiles(RunsDir, "*.json"))
        {
            var r = ReadFile(f);
            if (r is not null) list.Add(r);
        }
        return list;
    }

    /// <summary>
    /// Every whole record, live and archived. It parses every record in the retention window, so no
    /// command path uses it: a path that repeats while a run waits reads <see cref="LoadLive"/>, and a
    /// history report reads the index (<see cref="LoadHistory"/>). Kept for tests and for a caller that
    /// truly needs every field of every record. A record in both places — a move a crash cut short, or an older tman
    /// that saved it live again — is read once, the live copy winning.
    /// </summary>
    public static List<RunRecord> LoadAll() => LoadAll(_ => true);

    /// <summary>
    /// <see cref="LoadAll()"/>, keeping only what <paramref name="where"/> accepts as it reads, so a caller
    /// after a handful of past runs does not hold the whole archive in memory at once.
    /// </summary>
    public static List<RunRecord> LoadAll(Func<RunRecord, bool> where)
    {
        var list = new List<RunRecord>();
        var live = new HashSet<string>(StringComparer.Ordinal);
        foreach (var r in LoadLive())
        {
            live.Add(r.Id);
            if (where(r)) list.Add(r);
        }
        foreach (var f in ArchiveFiles())
        {
            if (live.Contains(Path.GetFileNameWithoutExtension(f))) continue;
            if (ReadFile(f) is { } r && where(r)) list.Add(r);
        }
        return list;
    }

    /// <summary>
    /// History through the index: the live records, then a summary-as-record
    /// (<see cref="RunSummary.ToRecord"/>) for each archived run no live record shadows, kept as
    /// <paramref name="where"/> accepts them while the index streams. What `tman list --all`, `tman status`
    /// and a cost read from past runs use; a caller that needs one whole record loads it by id.
    /// An index line repeated (a move a crash cut short, then made again) is read once, the last winning.
    /// </summary>
    /// <param name="newest">
    /// Keep only this many archived matches, the latest in the index (which is the order runs were
    /// archived in, about the order they ended): a caller after a run's last few predecessors then
    /// holds those, not every match in the window.
    /// </param>
    public static List<RunRecord> LoadHistory(Func<RunRecord, bool>? where = null, int? newest = null)
    {
        where ??= _ => true;
        var live = LoadLive();
        var shadowed = live.Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
        // insertion-ordered by last appearance, so a repeated id counts as its latest line
        var archived = new Dictionary<string, RunRecord>(StringComparer.Ordinal);
        var order = new List<string>();
        foreach (var line in IndexLines())
        {
            if (RunSummary.FromLine(line) is not { } s || shadowed.Contains(s.Id)) continue;
            var r = s.ToRecord();
            if (!where(r)) { archived.Remove(s.Id); continue; }
            archived[s.Id] = r;
            order.Add(s.Id);
            if (newest is { } n && order.Count > 2 * n + 16) Trim(n);
        }
        if (newest is { } keep) Trim(keep);
        var kept = new List<RunRecord>(live.Where(where));
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = order.Count - 1; i >= 0; i--)
            if (seen.Add(order[i]) && archived.TryGetValue(order[i], out var r)) kept.Add(r);
        return kept;

        void Trim(int n)
        {
            // the latest n distinct ids survive; everything older leaves memory now
            var latest = new HashSet<string>(StringComparer.Ordinal);
            for (var i = order.Count - 1; i >= 0 && latest.Count < n; i--)
                if (archived.ContainsKey(order[i])) latest.Add(order[i]);
            foreach (var id in archived.Keys.Where(id => !latest.Contains(id)).ToList()) archived.Remove(id);
            order.RemoveAll(id => !latest.Contains(id));
        }
    }

    static IEnumerable<string> IndexLines()
    {
        StreamReader reader;
        try { reader = new StreamReader(OpenForRead(IndexPath)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { yield break; }
        using (reader)
        {
            while (true)
            {
                string? line;
                try { line = reader.ReadLine(); }
                catch (IOException) { yield break; }
                if (line is null) yield break;
                yield return line;
            }
        }
    }

    /// <summary>
    /// Appends <paramref name="r"/>'s summary to the index, fsynced, so a record never reaches the archive
    /// without its line. A torn last line a crash left is closed first, so it costs only itself.
    /// </summary>
    static void AppendToIndex(RunRecord r)
    {
        using var index = new FileStream(IndexPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        var torn = false;
        if (index.Length > 0)
        {
            index.Seek(-1, SeekOrigin.End);
            torn = index.ReadByte() != '\n';
        }
        index.Seek(0, SeekOrigin.End);
        index.Write(System.Text.Encoding.UTF8.GetBytes((torn ? "\n" : "") + RunSummary.From(r).ToLine() + "\n"));
        index.Flush(flushToDisk: true);
    }

    static IEnumerable<string> ArchiveFiles()
    {
        try { return Directory.EnumerateFiles(ArchiveDir, "*.json").ToList(); }
        catch (DirectoryNotFoundException) { return []; }
        catch (IOException) { return []; }
        catch (UnauthorizedAccessException) { return []; }
    }

    /// <summary>
    /// True when nothing live can still need <paramref name="r"/>: it has ended, and its containers are
    /// not owed a sweep (<see cref="Containers.Unswept"/> — the sweep and a nested run's outer run find
    /// those among live records).
    /// </summary>
    internal static bool Archivable(RunRecord r) => r.IsFinished && !Containers.Unswept(r);

    /// <summary>The most finished records one process moves to the archive in one sweep.</summary>
    internal const int ArchiveBatch = 500;

    /// <summary>The most time one sweep spends moving records, whatever is left: a tman call must not stall on it.</summary>
    internal static readonly TimeSpan ArchiveBudget = TimeSpan.FromSeconds(2);

    /// <summary>The store-wide lock records are moved to the archive under. Claimed transiently, never waited on long.</summary>
    static string ArchiveLockPath => Path.Combine(RunsDir, "archive.lock");

    /// <summary>A test seam: called between the archive copy landing and the live record's removal.</summary>
    internal static Action<string>? AfterArchiveCopyForTest;

    /// <summary>
    /// Moves up to <paramref name="batch"/> finished records left in the live directory into the
    /// archive: the one-time migration of a store from before the archive, and from then on whatever an
    /// older tman (a rollout runs both) or an interrupted move left there. Every command's sweep runs it
    /// (<see cref="Reaper.Sweep"/>), so it is bounded — by count and by <see cref="ArchiveBudget"/> — and
    /// cheap when there is nothing to move: one listing of the live directory. Under the archive lock;
    /// a tman that finds it held leaves the work to the holder rather than waiting. Returns how many moved.
    /// </summary>
    public static int ArchiveFinished(int batch = ArchiveBatch)
    {
        EnsureDirs();
        FileStream? held;
        // a store this process cannot write still answers `tman list`: the move is housekeeping
        try { held = TryClaimLock(ArchiveLockPath); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return 0; }
        if (held is null) return 0;
        using var _ = held;
        var since = System.Diagnostics.Stopwatch.GetTimestamp();
        var moved = 0;
        foreach (var f in Directory.EnumerateFiles(RunsDir, "*.json").ToList())
        {
            if (moved >= batch || System.Diagnostics.Stopwatch.GetElapsedTime(since) >= ArchiveBudget) break;
            try { if (ArchiveOne(Path.GetFileNameWithoutExtension(f), compact: true)) moved++; }
            // a full disk or a refused write ends this sweep's batch, not the command it runs ahead of:
            // what was not moved stays live, which is correct, only slower
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { break; }
        }
        return moved;
    }

    /// <summary>
    /// The archive step of a save that ended a run. Tries the archive lock briefly; a lock held by a
    /// migration leaves the record live, where that migration or the next sweep moves it.
    /// </summary>
    static void ArchiveSaved(string id)
    {
        try
        {
            for (var attempt = 0; attempt < 5; attempt++)
            {
                using var held = TryClaimLock(ArchiveLockPath);
                if (held is not null) { ArchiveOne(id); return; }
                Thread.Sleep(10);
            }
        }
        // the record is saved, which is what the caller asked for; an archive that cannot be
        // written now leaves it live, and the next sweep's move says nothing different
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>
    /// Moves one live record into the archive, under the archive lock. Crash-safe by order: its summary
    /// is appended to the index (<see cref="IndexPath"/>), then the archive copy is written whole and fsynced, and only then does the live name go — by renaming the
    /// live file over that copy, not by deleting it, so a newer finished version another writer put
    /// there in between is what lands, never lost to a delete. A crash between the two leaves the record
    /// in both places, never in neither, and every reader takes the live copy (<see cref="LoadAll()"/>).
    /// The archive's file keeps the record's heartbeat as its write time, which is what
    /// <see cref="Prune"/> ages it by without opening it. False when there was nothing to move: a record
    /// that is gone, unreadable, from another schema, or not <see cref="Archivable"/>.
    /// </summary>
    /// <param name="compact">[retention] the sweep's move: a success past retain-success is compacted to its summary instead.</param>
    static bool ArchiveOne(string id, bool compact = false)
    {
        var live = PathFor(id);
        string text;
        try { text = ReadShared(live); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
        RunRecord? r;
        try { r = JsonSerializer.Deserialize(text, RunRecordJsonContext.Default.RunRecord); }
        catch (JsonException) { return false; }
        // unreadable and off-schema records stay where Prune ages them out, as before
        if (r is null || r.Schema != RunRecord.CurrentSchema || !Archivable(r)) return false;   // a waiter that never joined is not archived
        // [retention] the summary and the copy are optional writes: on a volume short of room the
        // record stays live, which is correct, only slower
        if (!Staged.HasRoom(RunsDir, 2L * text.Length + 4096, "archiving finished records")) return false;

        Directory.CreateDirectory(ArchiveDir);
        var archived = ArchivePathFor(id);
        // the same record already archived, its line already in the index: a move a crash cut short
        // after the copy, now finished. A second line would be a duplicate every reader has to skip
        var alreadyArchived = SameArchivedCopy(archived, text);
        // [retention] a success already past retain-success keeps only its summary: it is compacted, not
        // moved. The summary is fsynced first, so a crash before the delete leaves the record live with
        // its line written, and the next pass deletes it (index compaction drops the second line). One
        // already archived finishes its move instead, and the archive's own pass trims it
        if (compact && !alreadyArchived && Retention.CompactsInsteadOfMoving(r))
        {
            AppendToIndex(r);
            Retention.AfterCompactionSummaryForTest?.Invoke(id);
            if (Delete(live)) Retention.CountCompacted(text.Length);
            Delete(KillRequestPathFor(id));
            ServiceKeeper.Forget(id);
            Delete(ExitHintPathFor(id));
            Delete(StartingPathFor(id));
            foreach (var mark in ReleasingMarkPaths(id)) Delete(mark);
            return true;
        }
        if (!alreadyArchived) AppendToIndex(r);
        var tmp = $"{archived}.{Environment.ProcessId}-{Environment.CurrentManagedThreadId}.tmp";
        using (var copy = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            copy.Write(System.Text.Encoding.UTF8.GetBytes(text));
            copy.Flush(flushToDisk: true);
        }
        StoreRename.Replace(tmp, archived);
        AfterArchiveCopyForTest?.Invoke(id);
        try { StoreRename.Replace(live, archived); }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        // a kill request (or an exit hint) for a run that has ended is moot
        Delete(KillRequestPathFor(id));
        ServiceKeeper.Forget(id);
        Delete(ExitHintPathFor(id));
        Delete(StartingPathFor(id));
        foreach (var mark in ReleasingMarkPaths(id)) Delete(mark);
        if (r.HeartbeatUtc > DateTime.UnixEpoch && r.HeartbeatUtc <= DateTime.UtcNow)
        {
            try { File.SetLastWriteTimeUtc(archived, r.HeartbeatUtc); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return true;
    }

    /// <summary>True when the archive already holds exactly <paramref name="text"/> for this record.</summary>
    static bool SameArchivedCopy(string archived, string text)
    {
        try { return File.Exists(archived) && ReadShared(archived) == text; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>
    /// Records written by a newer tman are skipped rather than half-read: an unknown shape would
    /// deserialize with defaults, and a record whose Pid defaulted to 0 is a reaping hazard.
    /// </summary>
    static RunRecord? ReadFile(string path)
    {
        try
        {
            var r = JsonSerializer.Deserialize(ReadShared(path), RunRecordJsonContext.Default.RunRecord);
            return r?.Schema is RunRecord.CurrentSchema or RunRecord.JointWaitingSchema ? r : null;
        }
        catch (JsonException) { return null; }
        catch (IOException) { return null; }
        // Windows: a record removed (pruned, replaced) while it was being listed is "delete pending",
        // and opening it is refused as access denied. It is gone, not a store fault; skipped like an
        // IOException above.
        catch (UnauthorizedAccessException) { return null; }
    }

    public static void Remove(string id)
    {
        Delete(PathFor(id));
        Delete(ArchivePathFor(id));
        Delete(KillRequestPathFor(id));
        ServiceKeeper.Forget(id);
        Delete(ExitHintPathFor(id));
    }

    /// <summary>
    /// Removes a file if it is there, and says whether it went. Callers count what they removed, so
    /// a delete that lost a race or was refused must not be counted as one — a housekeeping figure
    /// that reports work it did not do is the one number nobody ever checks.
    /// </summary>
    internal static bool Delete(string path)
    {
        try { if (File.Exists(path)) { File.Delete(path); return true; } }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return false;
    }

    /// <summary>
    /// Deletes finished records past their retention, plus any file the current tman cannot read —
    /// unparsable JSON and off-schema records would otherwise accumulate forever, since nothing
    /// else ever revisits them — and lock files nobody has claimed within the retention
    /// (<see cref="LockSweep"/>). Returns how many files went.
    /// </summary>
    /// <param name="keep">Finished records kept whatever their age (see <see cref="Containers.HeldForAnOuterRun"/>).</param>
    public static int Prune(TimeSpan retain, Func<RunRecord, bool>? keep = null)
    {
        EnsureDirs();
        var cutoff = DateTime.UtcNow - retain;
        var removed = 0;
        var live = new List<RunRecord>();
        foreach (var f in Directory.EnumerateFiles(RunsDir, "*.json"))
        {
            var r = ReadFile(f);
            if (r is not null && !r.IsFinished) live.Add(r);
            if (r is null)
            {
                // unreadable: only reap once it is old enough to not be a record being written now
                if (File.GetLastWriteTimeUtc(f) < cutoff && Delete(f)) removed++;
                continue;
            }
            if (r.IsFinished && r.HeartbeatUtc < cutoff && keep?.Invoke(r) != true && Delete(f)) removed++;
        }
        // a kill request outlives its record by at most the retention window, like a temp file
        foreach (var f in Directory.EnumerateFiles(RunsDir, "*.tmp").Concat(Directory.EnumerateFiles(RunsDir, "*.kill")))
            if (File.GetLastWriteTimeUtc(f) < cutoff && Delete(f)) removed++;
        // the archive by write time alone, which is the record's heartbeat (ArchiveOne): the same
        // retention as a live record's, and no archived record is opened to apply it. A held-for-an-
        // outer-run record is never archived (its containers are unswept), so `keep` has nothing here.
        if (Directory.Exists(ArchiveDir))
            foreach (var f in Directory.EnumerateFiles(ArchiveDir))
                if ((f.EndsWith(".json", StringComparison.Ordinal) || f.EndsWith(".tmp", StringComparison.Ordinal))
                    && File.GetLastWriteTimeUtc(f) < cutoff && Delete(f)) removed++;
        return removed + SweepLocks(cutoff, LiveBucketStems(live));
    }

    /// <summary>
    /// Removes lock files last claimed before <paramref name="retain"/> ago that nobody holds.
    /// <see cref="Prune"/> runs this on every sweep; it is its own entry point so a test can drive
    /// it in a tight loop without pruning the records it is scoring.
    /// </summary>
    /// <param name="spareLiveRuns">
    /// Whether a live run's bucket is spared. The safety does not rest on it (a held lock is never
    /// removed), so a test of that safety turns it off to sweep the very name runs are racing for.
    /// </param>
    internal static int PruneLocks(TimeSpan retain, bool spareLiveRuns = true)
    {
        EnsureDirs();
        var live = spareLiveRuns ? LoadLive().Where(r => !r.IsFinished) : [];
        return SweepLocks(DateTime.UtcNow - retain, LiveBucketStems(live));
    }

    static int SweepLocks(DateTime cutoff, IReadOnlySet<string> spared)
    {
        try { return LockSweep.Sweep(RunsDir, LockGuardPath, cutoff, spared); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return 0; }
    }

    /// <summary>The lock stems a live run's name, slots and queue gate are named from.</summary>
    static HashSet<string> LiveBucketStems(IEnumerable<RunRecord> live)
    {
        var stems = new HashSet<string>(StringComparer.Ordinal);
        foreach (var r in live)
        {
            if (r.Group is { } group) stems.Add(RunKey.LockStem(group));
            if (r.Queue is { } queue) stems.Add(RunKey.LockStem(Admission.QueueKey(queue)));
        }
        return stems;
    }

    /// <summary>The store-wide guard every claim of a store lock shares and the lock sweep takes alone.</summary>
    static string LockGuardPath => Path.Combine(RunsDir, LockSweep.GuardName);

    /// <summary>True for a lock file in the runs directory, the only place the lock sweep looks.</summary>
    static bool InRunsDir(string path) =>
        string.Equals(Path.GetDirectoryName(Path.GetFullPath(path)), Path.GetFullPath(RunsDir), StringComparison.Ordinal);

    /// <summary>
    /// Stamps the owning runner over whatever the lock held before. This is no longer a staleness
    /// test — nothing judges staleness, because the kernel dropping a dead holder's handle is the
    /// whole signal — but the stamp did not become dead with it. It is what makes the ownership
    /// invariant below <em>observable</em>: a claim that took the existing file over in place and a
    /// claim that unlinked the name and created a fresh one are indistinguishable by name, and
    /// differ only in which inode ends up carrying the new owner's pid. That is what
    /// <c>ReclaimingADeadRunnersName_TakesOverItsLockFileRatherThanReplacingIt</c> reads through a
    /// hard link, and it is the only evidence the repo has that the dedup path obeys the invariant.
    /// It also answers "who holds this bucket" from `~/.tman/runs/*.lock` with no running tman.
    /// </summary>
    public static void StampLockOwner(FileStream lockFile)
    {
        var startUtc = ProcUtil.OwnStart().Utc;
        var bytes = System.Text.Encoding.UTF8.GetBytes(
            $"{Environment.ProcessId} {startUtc:O}\n");
        lockFile.SetLength(0);
        lockFile.Write(bytes);
        lockFile.Flush(flushToDisk: false);
    }

    // THE LOCK OWNERSHIP INVARIANT, which every claim and release below obeys:
    //
    //     a lock is claimed by opening its file exclusively, and a lock file is never unlinked
    //     while anybody could be claiming it.
    //
    // Both halves are load-bearing, and neither is a check that can be tightened. Creating a lock
    // only after removing someone else's is two steps that no ordering makes atomic — two
    // claimants each remove the file the other created, and each holds a different file answering
    // to one name. And no unlink is safe, not even one made while holding the file exclusively: a
    // claimant that opened the name a moment earlier takes the lock the instant the unlinker drops
    // it, and is then holding a file that no longer has a name, while the next arrival creates a
    // fresh one and holds that. Measured on this platform, driving runs and a stale-lock sweep at
    // one name: 2% of rounds ran two runs of that name at once, and none once the sweep stopped
    // unlinking. Nothing is gained by removing them either — a lock whose holder is gone is taken
    // over in place, because the kernel drops the hold when the process dies. Holding it is the
    // whole of the claim.
    //
    // The one exception is LockSweep, and it is not a race with a claim but an exclusion of it:
    // every claim of a lock in the runs directory holds the store-wide guard shared across its open
    // and its flock, and the sweep unlinks only while holding that guard exclusively, and only a
    // lock file it can itself flock exclusively. With nobody between the two steps of a claim, an
    // unheld file has no claimant who opened it, so its name can go. Without that, the hub's store
    // held 16,260 lock files against 888 records, and a Windows peer lists it over 9P in 2 s.
    // Nothing else unlinks a lock file, and a lock outside the runs directory (a RunLog's) never is.

    /// <summary>
    /// Takes a bucket's dedup lock, or returns null when another runner holds the name.
    /// </summary>
    public static FileStream? TryAcquireNameLock(string runKey)
    {
        EnsureDirs();
        return Writing(() => TryClaimLock(LockPathFor(runKey)));
    }

    /// <summary>
    /// Claims one of a bucket's <paramref name="maxParallel"/> slots, or returns null when every
    /// slot is taken. Holding the slot file exclusively is the claim, so two runners racing for the
    /// last slot cannot both win — counting live records could not offer that, because the count is
    /// read before any of the racers has a record to be counted.
    /// </summary>
    public static FileStream? TryAcquireSlot(string runKey, int maxParallel)
    {
        EnsureDirs();
        for (var slot = 0; slot < maxParallel; slot++)
        {
            var claimed = Writing(() => TryClaimLock(SlotPathFor(runKey, slot)));
            if (claimed is not null) return claimed;
        }
        return null;
    }

    /// <summary>
    /// Takes a lock file exclusively, creating it when absent and taking it over in place when its
    /// previous holder is gone. The single claim both the dedup name and the parallel slots are
    /// taken with, and the one a <see cref="RunLog"/> holds its file with — see the ownership
    /// invariant above.
    /// </summary>
    internal static FileStream? TryClaimLock(string path)
    {
        // held across the open and the flock below, and no longer: see the ownership invariant
        using var guard = InRunsDir(path) ? LockSweep.Share(LockGuardPath) : null;
        FileStream file;
        // a user or another tool can remove a lock file without the guard, and a claim that raced
        // that removal reads as a fault it is not; one retry settles it without hiding a real one
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                file = new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
                break;
            }
            catch (IOException e) when (IsHeldByAnother(e, path)) { return null; }
            catch (IOException) when (attempt == 0) { }
        }

        StampLockOwner(file);
        return file;
    }

    /// <summary>
    /// True when the only thing that refused the open was another holder — the one reason
    /// <see cref="FileShare.None"/> turns away a lock file that is there. A path that is not there,
    /// a missing directory, or a create that fails outright is a fault, and a run that reads it as a
    /// busy slot waits out its whole queue timeout before blaming contention for it.
    /// </summary>
    static bool IsHeldByAnother(IOException e, string path) =>
        e is not (FileNotFoundException or DirectoryNotFoundException) && File.Exists(path);

    /// <summary>
    /// Gives up a held lock. The file stays: it is the handle, not the name, that admits a run.
    /// </summary>
    public static void ReleaseLock(FileStream lockFile) => lockFile.Dispose();

    /// <summary>
    /// Waits until the queue's admission events change, or <paramref name="backstop"/> passes. Every
    /// waiter in <paramref name="gate"/>'s queue watches this one file and nothing else, so a live
    /// run's periodic heartbeat save — which is written whether or not it holds an admission — does
    /// not wake a waiter that is already waiting for that admission: only an admission granted, an
    /// admission released, or a waiter leaving the line does. The backstop is only a guard against a
    /// missed filesystem event, and is long enough that it is not a poll.
    /// <paramref name="alsoFile"/>, when given, wakes the waiter as well: the machine config, whose
    /// edit can raise a budget. It is watched by its directory and name, so a deploy that renames a
    /// new file over it (a rename, not a write) wakes the waiter as an in-place edit does.
    /// </summary>
    public static QueueWake WatchQueue(string gate, string? alsoFile = null, IEnumerable<string>? moreGates = null)
    {
        // a waiter for more than one queue is woken by an event of any of them
        var eventWatchers = new List<FileSystemWatcher?>();
        foreach (var g in new[] { gate }.Concat(moreGates ?? []))
        {
            try
            {
                EnsureDirs();
                eventWatchers.Add(new FileSystemWatcher(RunsDir, EventFileName(g))
                {
                    NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.CreationTime,
                    EnableRaisingEvents = true,
                });
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
                // no watcher available: still waits the backstop, which is not a poll
            }
        }
        FileSystemWatcher? file = null;
        if (alsoFile is not null && Path.GetDirectoryName(Path.GetFullPath(alsoFile)) is { } dir && Directory.Exists(dir))
        {
            try
            {
                // the directory unfiltered, matched by name below: a rename's new name must match,
                // and a platform's filter is not relied on to look at it
                file = new FileSystemWatcher(dir)
                {
                    NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.CreationTime | NotifyFilters.Size,
                    EnableRaisingEvents = true,
                };
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or PlatformNotSupportedException or ArgumentException)
            {
                // an edit is still read by the next attempt, at the latest the backstop's
            }
        }
        return new QueueWake(eventWatchers, file, alsoFile is null ? null : Path.GetFileName(alsoFile));
    }

    /// <summary>
    /// Touches a queue's event file, so waiters watching it are woken to re-check admission. Call it
    /// only for a change that can alter admission — an admission granted or released, or a waiter
    /// leaving the line — never for a record's periodic heartbeat, which cannot.
    /// </summary>
    public static void TouchQueue(string gate)
    {
        try
        {
            EnsureDirs();
            var path = EventPathFor(gate);
            File.WriteAllText(path, DateTime.UtcNow.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>The file <see cref="TouchQueue"/> writes, which a queue's waiters watch.</summary>
    internal static string QueueEventPath(string gate) => EventPathFor(gate);

    static string EventFileName(string gate) => RunKey.LockStem(gate) + "-gate.evt";

    static string EventPathFor(string gate) => Path.Combine(RunsDir, EventFileName(gate));

    /// <summary>
    /// A waiter's handle on its queue's event file. A watcher that could not be created still waits
    /// the backstop, so callers never branch on availability.
    /// </summary>
    public sealed class QueueWake : IDisposable
    {
        readonly FileSystemWatcher?[] _watchers;
        readonly SemaphoreSlim _changed = new(0);
        volatile bool _disposed;

        internal QueueWake(IReadOnlyList<FileSystemWatcher?> eventWatchers, FileSystemWatcher? file = null, string? fileName = null)
        {
            _watchers = [.. eventWatchers, file];
            foreach (var events in eventWatchers)
            {
                if (events is null) continue;
                FileSystemEventHandler onChanged = (_, _) => Signal();
                events.Changed += onChanged;
                events.Created += onChanged;
                events.Deleted += onChanged;
                events.Renamed += (_, _) => Signal();
            }
            if (file is not null)
            {
                // the file's directory is watched whole; only the file itself wakes the waiter
                bool Named(string? name) => string.Equals(name, fileName, StringComparison.Ordinal);
                FileSystemEventHandler onChanged = (_, e) => { if (Named(e.Name)) Signal(); };
                file.Changed += onChanged;
                file.Created += onChanged;
                file.Deleted += onChanged;
                file.Renamed += (_, e) => { if (Named(e.Name) || Named(e.OldName)) Signal(); };
            }
        }

        /// <summary>
        /// Wakes the waiter. Reached on the watcher's own thread, and a caller may dispose the wake
        /// in the same breath as it touches the event file (Arbiter.Pass touches, ClaimAdmission
        /// returns and disposes), so a signal can land after <see cref="Dispose"/> has freed the
        /// semaphore: that late signal is ignored, not thrown out of a FileSystemWatcher handler
        /// nothing catches.
        /// </summary>
        internal void Signal()
        {
            if (_disposed) return;
            try { if (_changed.CurrentCount == 0) _changed.Release(); }
            catch (ObjectDisposedException) { }
        }

        /// <summary>Waits for the next queue event, or the backstop, whichever comes first.</summary>
        public async Task Wait(TimeSpan backstop, CancellationToken ct)
        {
            // a non-positive backstop would wait forever on a value SemaphoreSlim truncates to -1 ms
            // (or throw above its bound); clamp so a caller's arithmetic slip cannot abort the run
            if (backstop < TimeSpan.Zero) backstop = TimeSpan.Zero;
            try { await _changed.WaitAsync(backstop, ct); }
            catch (OperationCanceledException) { }
        }

        public void Dispose()
        {
            _disposed = true;
            foreach (var watcher in _watchers) watcher?.Dispose();
            _changed.Dispose();
        }
    }
}
