using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Tman;

/// <summary>
/// The documents tman prints for another program to read: `tman list --json` and, from the same
/// writers, `tman queue --json`. Written field by field rather than serialized from the record, so
/// the contract is this file and not the store's on-disk shape: a field renamed in the store keeps
/// its name here, and a field appears here because it was added here. Every document carries
/// <see cref="Schema"/>. A field may be added under the same number; one removed, renamed or changed
/// in meaning bumps it, so a reader that checks the number never misreads a field.
/// </summary>
public static class JsonReport
{
    public const int Schema = 1;

    /// <summary>Indented and relaxed, as `tman status --json` is: a command line stays readable.</summary>
    static readonly JsonWriterOptions Options = new()
    {
        Indented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>`tman list --json`: <paramref name="runs"/>, each placed in its queue's line by <paramref name="all"/>.</summary>
    public static string Runs(IEnumerable<RunRecord> runs, IReadOnlyCollection<RunRecord> all) =>
        Document(w =>
        {
            Features(w);
            w.WriteStartArray("runs");
            foreach (var r in runs) WriteRun(w, r, all);
            w.WriteEndArray();
        });

    /// <summary>
    /// <c>features</c>: a word for each part a caller may build on, so it need not compare versions; an older tman has no such list.
    /// <c>stop-grace</c>: `run --stop-grace`, `kill --now`, and a run's <c>stopGraceSeconds</c> and <c>stop</c>.
    /// <c>restart</c>: `run --service --restart`, `tman restart`, and a run's <c>supervised</c>.
    /// <c>recycle</c>: `run --service --recycle-…` and `--health`, and in <c>supervised</c> <c>recycles</c>, <c>lastRecycle</c> and <c>leak</c>.
    /// <c>terminal-messages</c>: <see cref="TerminalMessages"/>, and <c>TMAN_NO_RESUME</c> for a caller that starts the service again itself.
    /// <c>line-since</c>: `run --line-since`; an older tman refuses the flag, so whoever moves a run between machines asks first.
    /// </summary>
    internal static void Features(Utf8JsonWriter w)
    {
        w.WriteStartArray("features");
        w.WriteStringValue("stop-grace");
        w.WriteStringValue("restart");
        w.WriteStringValue("recycle");
        w.WriteStringValue("terminal-messages");
        w.WriteStringValue("line-since");
        w.WriteEndArray();
    }

    /// <summary>One line of a stream (`tman watch --json`, `tman hold --wait --json`): unindented, schema first.</summary>
    internal static string Line(Action<Utf8JsonWriter> body) => Document(body, LineOptions);

    static readonly JsonWriterOptions LineOptions = new()
    {
        Indented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>
    /// One event about one record, as `tman watch --json` and `tman hold --wait --json` print it:
    /// the event, the record's id, queue and place in line at the top for a reader that wants only
    /// those, and the whole record as `tman list --json` writes it under "run".
    /// </summary>
    /// <param name="rev">The watch stream's revision; null outside a watch.</param>
    /// <param name="budget">
    /// The budget the waiter's last attempt judged by — the queue's, cut to what the surface may book,
    /// as `tman queue --json` says "budget" — written only when given (`hold --wait --json`).
    /// </param>
    /// <summary>The other queues the run books a slot in (`--also-queue`), and the one it waits on now; empty for a run of one queue.</summary>
    internal static void AlsoQueues(Utf8JsonWriter w, RunRecord r)
    {
        w.WriteStartArray("alsoQueues");
        foreach (var a in r.AlsoQueues ?? [])
        {
            w.WriteStartObject();
            w.WriteString("name", a.Name);
            w.WriteNumber("slots", a.Slots);
            w.WriteEndObject();
        }
        w.WriteEndArray();
        String(w, "waitingForQueue", r.Waiting?.AlsoQueue);
        // the class of runs whose memory ceiling keeps it waiting (RunClass); why is in the run's waiting note
        String(w, "waitingForClass", r.Waiting?.Class);
    }

    internal static string Event(string evt, RunRecord r, IReadOnlyCollection<RunRecord> all, long? rev, NamedQueue? budget = null) =>
        Line(w =>
        {
            if (rev is { } n) w.WriteNumber("rev", n);
            Time(w, "at", DateTime.UtcNow);
            w.WriteString("event", evt);
            w.WriteString("id", r.Id);
            String(w, "queue", r.Queue);
            Number(w, "position", Admission.Position(r, all));
            if (budget is not null)
            {
                w.WriteStartObject("budget");
                w.WriteNumber("cores", budget.Cores);
                w.WriteNumber("memMb", budget.MemMb);
                Number(w, "slots", budget.Slots);
                w.WriteEndObject();
            }
            w.WritePropertyName("run");
            WriteRun(w, r, all, budget);
        });

    internal static string Document(Action<Utf8JsonWriter> body) => Document(body, Options);

    static string Document(Action<Utf8JsonWriter> body, JsonWriterOptions options)
    {
        using var buffer = new MemoryStream();
        using (var w = new Utf8JsonWriter(buffer, options))
        {
            w.WriteStartObject();
            w.WriteNumber("schema", Schema);
            body(w);
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    static void WriteRun(Utf8JsonWriter w, RunRecord r, IReadOnlyCollection<RunRecord> all, NamedQueue? budget = null)
    {
        w.WriteStartObject();
        w.WriteString("id", r.Id);
        String(w, "name", r.Name);
        String(w, "alias", r.Alias);
        String(w, "parentId", r.ParentId);
        String(w, "wrapperId", r.WrapperId);
        String(w, "outerId", r.OuterId);
        String(w, "notNested", r.NotNested);
        String(w, "withinRun", r.WithinRun);
        String(w, "cwd", r.Cwd);
        w.WriteString("projectRoot", Scope.RootOf(r));
        String(w, "agentSession", r.AgentSession);
        w.WriteString("command", r.Command);
        w.WriteStartArray("args");
        foreach (var a in r.Args) w.WriteStringValue(a);
        w.WriteEndArray();
        // 0 while no child exists: queued, or a program that could not be started
        w.WriteNumber("pid", r.Pid);
        w.WriteNumber("runnerPid", r.RunnerPid);
        w.WriteString("state", StateName(r));
        String(w, "endReason", EndReason(r));
        Number(w, "exitCode", r.ExitCode);
        String(w, "exitHint", r.ExitHint);
        Number(w, "tmanExit", r.IsFinished ? Runner.ExitCodeFor(r) : null);
        String(w, "killReason", r.KillReason);
        // what the end means for the fleet (RunOutcome): a failing test is a verdict delivered, not a fault
        var outcome = RunOutcome.Of(r);
        String(w, "outcome", outcome?.Outcome);
        String(w, "outcomeCause", outcome?.Cause);
        String(w, "cancelledBy", outcome?.CancelledBy);
        w.WriteBoolean("killRequested", r.KillRequested);
        String(w, "culledBy", r.CulledBy);
        // what the machine's run-ceiling lowered in the run's caps; null when nothing
        String(w, "ceiling", r.Ceiling);
        Time(w, "queuedAt", QueuedAt(r));
        Time(w, "admittedAt", r.AdmittedUtc);
        Time(w, "startedAt", StartedAt(r));
        Number(w, "stopGraceSeconds", r.StopGraceSeconds);
        Stop(w, r);
        // a run stopped to give its room back: how often, and its latest start
        Number(w, "stops", r.Stops);
        Time(w, "restartedAt", (r.Stops is > 0 || r.Supervised is { Restarts: > 0 }) && r.State != RunState.Queued && r.Pid != 0 ? r.StartedUtc : null);
        Time(w, "endedAt", r.IsFinished ? r.HeartbeatUtc : null);
        Time(w, "heartbeatAt", r.HeartbeatUtc);
        String(w, "queue", r.Queue);
        Number(w, "position", Admission.Position(r, all));
        Number(w, "queuedSeconds", r.QueuedSeconds);
        Number(w, "admittedCores", r.AdmittedCores);
        Number(w, "admittedMemMb", r.AdmittedMemMb);
        Number(w, "cappedFromCores", r.CappedFromCores);
        Number(w, "cappedAtCores", r.CappedAtCores);
        Number(w, "limitStretch", r.LimitStretch);
        w.WriteBoolean("yields", r.Yields == true);
        Number(w, "admittedSlots", r.AdmittedSlots);
        AlsoQueues(w, r);
        w.WriteBoolean("exclusive", r.Exclusive);
        w.WriteBoolean("reserve", r.Reserve);
        w.WriteBoolean("reservedBySize", r.ReservedBySize);
        Time(w, "reservedAt", r.ReservedUtc);
        Reservation(w, r, all, budget);
        w.WriteBoolean("hold", r.Hold);
        w.WriteBoolean("detached", r.Detached);
        w.WriteBoolean("released", r.Released);
        Owner(w, r);
        w.WriteBoolean("service", r.Service);
        SupervisedPart(w, r);
        var used = HoldUsage.Reported(r);
        w.WriteNumber("peakMemMb", used.PeakMemMb);
        w.WriteNumber("peakCores", used.PeakCores);
        Number(w, "currentCores", r.CurrentCores);
        Number(w, "currentMemMb", r.CurrentMemMb);
        w.WriteNumber("cpuSeconds", used.CpuSeconds);
        w.WriteBoolean("usageReported", r.UsageReported);
        Number(w, "wallSeconds", r.WallSeconds);
        Needs(w, r);
        CpuLimit(w, r);
        WaitingForOutside(w, r);
        QueueReport.Predicted(w, r);
        WriteLabels(w, r.Labels);
        w.WriteEndObject();
    }

    /// <summary><c>supervised</c>: what the tman of a run with `--service` does with it; null for any other run.</summary>
    static void SupervisedPart(Utf8JsonWriter w, RunRecord r)
    {
        if (r.Supervised is not { } s) { w.WriteNull("supervised"); return; }
        w.WriteStartObject("supervised");
        String(w, "state", ServiceKeeper.StateOf(r));
        w.WriteString("restart", s.Restart);
        w.WriteNumber("restarts", s.Restarts - s.Recycles);
        Time(w, "restartAt", r.IsFinished ? null : s.RestartAtUtc);
        w.WriteNumber("crashes", ServiceKeeper.CrashesNow(s, DateTime.UtcNow));
        if (s.LastExit is not { } last) w.WriteNull("lastExit");
        else
        {
            w.WriteStartObject("lastExit");
            Time(w, "at", last.AtUtc);
            Number(w, "exitCode", last.ExitCode);
            w.WriteString("reason", last.Reason);
            String(w, "output", last.Output);
            w.WriteEndObject();
        }
        w.WriteNumber("recycles", s.Recycles);
        if (s.LastRecycle is not { } recycled) w.WriteNull("lastRecycle");
        else
        {
            w.WriteStartObject("lastRecycle");
            Time(w, "at", recycled.AtUtc);
            w.WriteString("reason", recycled.Reason);
            Number(w, "memBeforeMb", recycled.MemBeforeMb);
            Number(w, "memAfterMb", recycled.MemAfterMb);
            w.WriteEndObject();
        }
        if (s.Leak is not { } leak) w.WriteNull("leak");
        else
        {
            w.WriteStartObject("leak");
            Time(w, "at", leak.AtUtc);
            w.WriteString("reason", leak.Reason);
            Number(w, "mbPerHour", leak.MbPerHour);
            w.WriteEndObject();
        }
        w.WriteEndObject();
    }

    /// <summary><c>stop</c>: when the run's command was asked to end, when it is killed, why, and what came of it; null when it was never asked.</summary>
    static void Stop(Utf8JsonWriter w, RunRecord r)
    {
        if (r.StopAskedUtc is not { } at) { w.WriteNull("stop"); return; }
        w.WriteStartObject("stop");
        Time(w, "askedAt", at);
        Time(w, "killsAt", at + TimeSpan.FromSeconds(r.StopGraceSeconds ?? 0));
        String(w, "reason", r.StopAskedFor);
        String(w, "outcome", r.StopOutcome);
        w.WriteEndObject();
    }

    /// <summary>
    /// <c>needs</c>: what the run needed and the conditions it ran under (<see cref="RunSampler"/>), or null when nothing
    /// was sampled. A figure that could not be measured here is null, and the two verdicts come once the run has ended.
    /// </summary>
    internal static void Needs(Utf8JsonWriter w, RunRecord r)
    {
        if (r.MemNeedMb is null && r.ConditionsFrom is null) { w.WriteNull("needs"); return; }
        w.WriteStartObject("needs");
        Number(w, "memNeedMb", r.MemNeedMb);
        Number(w, "activeCacheMb", r.ActiveCacheMb);
        Number(w, "memPeakMb", r.MemPeakMb);
        Number(w, "memGrowthMbPerMin", r.MemGrowthMbPerMin);
        Number(w, "memLimitMb", r.MemLimitMb);
        Number(w, "memStallSeconds", r.MemStallSeconds);
        Number(w, "cpuStallSeconds", r.CpuStallSeconds);
        Number(w, "cpuThrottledPct", r.CpuThrottledPct);
        Number(w, "pressureSeconds", r.PressureSeconds);
        String(w, "conditionsFrom", r.ConditionsFrom);
        if (r.MemClean is { } mem) w.WriteBoolean("memClean", mem); else w.WriteNull("memClean");
        if (r.CpuClean is { } cpu) w.WriteBoolean("cpuClean", cpu); else w.WriteNull("cpuClean");
        w.WriteEndObject();
    }

    /// <summary>
    /// What holds the run to max-cpu, so a slow run reads as throttled rather than stuck: the cores
    /// it is held to, by what (<c>scope</c>, <c>cgroup</c>, <c>enclosing</c>, <c>job</c>), how many
    /// quota periods and seconds the kernel has throttled it since it started (null where the kernel
    /// does not count — a Windows job), and whether it was throttled in the latest second. Null when
    /// nothing holds it: no max-cpu, <c>max-cpu-action kill</c>, or a machine where no quota can be set (the run goes on without it).
    /// </summary>
    internal static void CpuLimit(Utf8JsonWriter w, RunRecord r)
    {
        if (r.CpuLimitCores is not { } cores) { w.WriteNull("cpuLimit"); return; }
        w.WriteStartObject("cpuLimit");
        w.WriteNumber("cores", cores);
        String(w, "by", r.CpuLimitedBy);
        Number(w, "throttledPeriods", r.ThrottledPeriods);
        Number(w, "throttledSeconds", r.ThrottledSeconds);
        w.WriteBoolean("throttledNow", r.ThrottledNow);
        w.WriteBoolean("memThrottledNow", r.MemThrottledNow);
        Number(w, "memHighEvents", r.MemHighEvents);
        w.WriteEndObject();
    }

    /// <summary>
    /// <c>reservation</c>: for a run waiting in a queue whose reservation it holds or a run ahead of it does, that reservation —
    /// <c>{holderId, holderName, holdsIt, draining, waitingOn: [ids], eta, etaSeconds}</c> — else null.
    /// The ETA projects the admitted runs' median durations against the queue's declared budget; null
    /// when a run it waits on has no history.
    /// </summary>
    internal static void Reservation(Utf8JsonWriter w, RunRecord r, IReadOnlyCollection<RunRecord> all, NamedQueue? queue = null)
    {
        if (r is not { State: RunState.Queued, AdmittedUtc: null, Queue: { } name } || ReservationIn(name, all, queue) is not { } info
            || !Admission.Concerns(info, r))
        {
            w.WriteNull("reservation");
            return;
        }
        ReservationBody(w, "reservation", info, r.Id);
    }

    /// <summary>A reservation's fields, as `tman list --json`, `tman queue --json` and `tman hold --wait --json` write them.</summary>
    internal static void ReservationBody(Utf8JsonWriter w, string property, Admission.ReservationInfo info, string? self)
    {
        var now = DateTime.UtcNow;
        w.WriteStartObject(property);
        w.WriteString("holderId", info.Holder.Id);
        String(w, "holderName", info.Holder.Name);
        if (self is not null) w.WriteBoolean("holdsIt", info.Holder.Id == self);
        w.WriteBoolean("draining", true);
        Time(w, "queuedAt", info.Holder.QueuedUtc);
        Time(w, "reservedAt", info.Holder.ReservedUtc);
        Time(w, "lapsesAt", info.Holder.ReservedUtc + Admission.MaxReservationWait);
        // the earlier waiter that keeps the holder back though it would fit; the eta is then that run's
        String(w, "behind", info.Behind?.Id);
        w.WriteStartArray("waitingOn");
        foreach (var o in info.WaitingOn) w.WriteStringValue(o.Id);
        w.WriteEndArray();
        Time(w, "eta", info.Eta);
        Number(w, "etaSeconds", info.Eta is { } e ? Math.Max(0, Math.Round((e - now).TotalSeconds)) : null);
        w.WriteString("says", Admission.DescribeEta(info.Eta, now));
        w.WriteEndObject();
    }

    /// <summary>
    /// The reservation in queue <paramref name="name"/>, judged against <paramref name="queue"/> when the
    /// caller has the budget admission used, else the machine config's declaration (no ETA when it cannot
    /// be read). Outside load is not measured here: a report must not take the host's reading for a list.
    /// </summary>
    internal static Admission.ReservationInfo? ReservationIn(string name, IReadOnlyCollection<RunRecord> all, NamedQueue? queue)
    {
        var list = all as List<RunRecord> ?? all.ToList();
        if (Admission.ReservationHolder(name, list) is null) return null;
        if (queue is null)
        {
            try { queue = Config.Queue(name); }
            catch (Exception e) when (e is FormatException or IOException or UnauthorizedAccessException)
            {
                var holder = Admission.ReservationHolder(name, list)!;
                return new Admission.ReservationInfo(holder, Admission.AdmittedRuns(name, list).Where(o => !o.Hold && !o.Service).ToList(), null);
            }
        }
        return Admission.ReservationOf(queue, list, null, null, DateTime.UtcNow);
    }

    /// <summary>
    /// <c>waitingForOutside</c>: <c>{cores, memMb}</c> of load tman did not start that alone holds a
    /// waiting run back (nothing is admitted in its queue), or null.
    /// </summary>
    internal static void WaitingForOutside(Utf8JsonWriter w, RunRecord r)
    {
        if (r.State != RunState.Queued || r.AdmittedUtc is not null || r.WaitingForOutside is not { } o)
        {
            w.WriteNull("waitingForOutside");
            return;
        }
        w.WriteStartObject("waitingForOutside");
        w.WriteNumber("cores", Math.Round(o.Cores, 2));
        w.WriteNumber("memMb", o.MemMb);
        w.WriteEndObject();
    }

    /// <summary>
    /// A hold's owner — the process it lasts for — as pid and start (`startTicks` on Linux only, as
    /// `tman probe --start-ticks` takes it); null for a run and for a hold that lasts until released.
    /// </summary>
    internal static void Owner(Utf8JsonWriter w, RunRecord r)
    {
        if (r.OwnerPid is not { } pid) { w.WriteNull("owner"); return; }
        w.WriteStartObject("owner");
        w.WriteNumber("pid", pid);
        Number(w, "startTicks", r.OwnerStartTicks);
        Time(w, "startedAt", r.OwnerStartUtc);
        Number(w, "transferredFrom", r.TransferredFromPid);
        Time(w, "transferredAt", r.TransferredUtc);
        w.WriteEndObject();
    }

    /// <summary>Three states a reader acts on: waiting, under way, over. Why it ended is <see cref="EndReason"/>.</summary>
    static string StateName(RunRecord r) => r.State switch
    {
        RunState.Queued => "queued",
        RunState.Running => "running",
        _ => "exited",
    };

    /// <summary>
    /// Why a finished run ended, from the record's state and the fields set at the decision — never
    /// from <see cref="RunRecord.KillReason"/>'s wording. Null while the run is live. "cancelled" is a
    /// run that ended while still queued, before anything was started for it (withdrawn, interrupted,
    /// its caller or runner gone — <see cref="RunRecord.Cancelled"/>); "killed" is every other kill not
    /// named otherwise — `tman kill` (killRequested), Ctrl+C, an exit status nobody read; "culled" is a
    /// cap kill recorded before tman named the cap. A reader that knows only the older values reads
    /// "cancelled" as it read the "killed" it used to be.
    /// </summary>
    internal static string? EndReason(RunRecord r) => r.State switch
    {
        RunState.Running or RunState.Queued => null,
        _ when r.Released => "released",
        _ when r.Supervised?.End == ServiceKeeper.CrashLooping => "crash-loop",
        RunState.Exited => "exit",
        RunState.TimedOut => "max-time",
        RunState.Stalled => "stall",
        RunState.Culled => r.CulledBy switch
        {
            "max-mem" or "limit-mem" => "mem",
            "max-cpu" => "cpu",
            _ => "culled",
        },
        RunState.Killed when r.QueueTimedOut => "queue-timeout",
        RunState.Killed when r.TooLarge => "too-large",
        RunState.Killed when r.Cancelled => "cancelled",
        RunState.Killed => "killed",
        RunState.Reaped => "reaped",
        RunState.StartFailed => "start-failed",
        _ => throw new ArgumentOutOfRangeException(nameof(r), r.State, "a run state the report does not name"),
    };

    /// <summary>
    /// When the run joined its named queue; for a run still waiting for a bucket slot, when that
    /// wait began. A run that waited for a slot and has since started keeps no record of the wait.
    /// </summary>
    static DateTime? QueuedAt(RunRecord r) =>
        r.QueuedUtc ?? (r.State == RunState.Queued ? r.StartedUtc : null);

    /// <summary>
    /// When the child started: null for a run that never had one — still queued, ended while
    /// queued, or unable to start. One stopped to go on later, or started again as a service, keeps its first start. A hold starts nothing of its own; it is under way once admitted.
    /// </summary>
    internal static DateTime? StartedAt(RunRecord r) =>
        r.FirstStartUtc is { } first ? first
        : r.State == RunState.Queued ? null
        : r.Hold ? r.AdmittedUtc
        : r.Pid == 0 ? null
        : r.StartedUtc;

    internal static void WriteLabels(Utf8JsonWriter w, IReadOnlyDictionary<string, string>? labels)
    {
        w.WriteStartObject("labels");
        if (labels is not null)
            foreach (var (k, v) in labels.OrderBy(kv => kv.Key, StringComparer.Ordinal)) w.WriteString(k, v);
        w.WriteEndObject();
    }

    internal static void String(Utf8JsonWriter w, string name, string? value)
    {
        if (value is null) w.WriteNull(name);
        else w.WriteString(name, value);
    }

    internal static void Number(Utf8JsonWriter w, string name, double? value)
    {
        if (value is { } v) w.WriteNumber(name, v);
        else w.WriteNull(name);
    }

    internal static void Number(Utf8JsonWriter w, string name, long? value)
    {
        if (value is { } v) w.WriteNumber(name, v);
        else w.WriteNull(name);
    }

    /// <summary>UTC, ISO 8601 with its Z: a record's times are UTC whatever kind they read back as.</summary>
    /// <summary>
    /// An absolute time, and beside it how far it is from <paramref name="now"/> in seconds (<c>expectedStartAt</c> →
    /// <c>expectedStartInSeconds</c>, negative once past). A reader on another machine compares the seconds, never two clocks
    /// (docs/design/scheduling.md §11, N5); the document's <c>now</c> says what this machine's clock read.
    /// </summary>
    internal static void Time(Utf8JsonWriter w, string name, DateTime? value, DateTime now)
    {
        Time(w, name, value);
        var rel = (name.EndsWith("At", StringComparison.Ordinal) ? name[..^2] : name) + "InSeconds";
        if (value is { } v) w.WriteNumber(rel, Math.Round((v - now).TotalSeconds, 1));
        else w.WriteNull(rel);
    }

    internal static void Time(Utf8JsonWriter w, string name, DateTime? value)
    {
        if (value is { } v) w.WriteString(name, DateTime.SpecifyKind(v, DateTimeKind.Utc));
        else w.WriteNull(name);
    }
}
