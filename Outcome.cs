namespace Tman;

/// <summary>
/// What a finished run's end means for the machine that ran it, as opposed to what it means for the work.
/// A run that executed and delivered a verdict — failing tests, lint findings, a build error in the user's
/// code — is a success for the fleet: it did its job. Only the fleet's own faults count against it.
/// <list type="bullet">
/// <item><c>passed</c>: exit 0, or a hold released.</item>
/// <item><c>failed-verdict</c>: the code under test failed (a test, a lint, a build of the user's code). A fleet success.</item>
/// <item><c>infra-failed</c>: the fleet's fault — a queue timeout, a cap, a lost run, a tool missing, a harness crash.</item>
/// <item><c>cancelled</c>: ended on purpose; <see cref="RunOutcome.CancelledBy"/> says whose: <c>owner</c>, <c>system</c>
/// (its caller or runner gone while it waited — counted against the fleet), or <c>relocated</c> (moved or re-queued; the work
/// goes on elsewhere, so neither a success nor a fault).</item>
/// <item><c>unknown</c>: nothing proves which (an exit nobody read, a signal that may be the code's or the harness's).</item>
/// </list>
/// <para>
/// <b>What the caller declares, and only that, refines it</b> — never a guess from timing:
/// <list type="bullet">
/// <item>a label <c>queue-timeout=retry</c> says the caller books this run again if it times out waiting: its queue timeout is
/// <c>cancelled</c> / <c>retrying</c> by <c>relocated</c> (the work goes on in the next attempt). The attempt it does not retry
/// carries no such label, so its timeout is the one fault.</item>
/// <item>an exit hint <c>busy</c> (the program wrote it to <see cref="Runner.ExitHintEnvVar"/>'s file) says its own exit 75 is a
/// busy exit by design: <c>cancelled</c> / <c>busy</c> by its <c>owner</c>.</item>
/// <item>an exit hint that names one of tman's own limit causes (<see cref="LimitHints"/>) on the exit tman gives for it (124, 125,
/// 126): a nested tman run ended by that limit wrote it (<see cref="Runner.TellParentWhyItEnded"/>), so the outer run's outcome is
/// <c>infra-failed</c> / that cause, not <c>tool-missing</c>.</item>
/// <item>a release whose reason starts <c>no-room:</c> (the CI hook's give-up after its whole wait) is <c>infra-failed</c> /
/// <c>no-room</c>: the fleet had no room, once per job.</item>
/// </list>
/// Each applies to exactly that end; any other end of the same run is judged as before.
/// </para>
/// <para>
/// The rule is one function of what <c>tman list --json</c> already reports (<c>endReason</c>, whether it started, the exit,
/// the kill reason, hold, and whether the program is testwalk). <b>BeagleTerm's fleet stats and dev-setup's fleet-run hold the
/// same rule and the same vectors</b> (<c>tests/Tman.Tests/outcome-vectors.json</c>) for records an older tman wrote:
/// change all three together, never one.
/// </para>
/// </summary>
public static class RunOutcome
{
    public const string Passed = "passed";
    public const string FailedVerdict = "failed-verdict";
    public const string InfraFailed = "infra-failed";
    public const string Cancelled = "cancelled";
    public const string Unknown = "unknown";

    /// <summary>One run's outcome: the class, a short kebab-case cause (null for a plain exit 0), and who cancelled it.</summary>
    public readonly record struct Verdict(string Outcome, string? Cause, string? CancelledBy);

    /// <summary>testwalk's exit codes (its docs/config.md, "the exit and the stdout JSON are a check's").</summary>
    static readonly Dictionary<int, (string Outcome, string Cause)> Testwalk = new()
    {
        [1] = (FailedVerdict, "tests-failed"),
        [4] = (FailedVerdict, "vacuous"),
        [2] = (InfraFailed, "harness-unreadable"),
        [3] = (InfraFailed, "usage"),
        [5] = (InfraFailed, "missing"),
        [6] = (InfraFailed, "host-busy"),
        [7] = (InfraFailed, "report-unreadable"),
    };

    // A queued run ended by a kill request names who asked in its reason: fleet-run's and the coordinator's words.
    static readonly string[] RelocatedWords = ["moved to", "re-queued", "handed to", "coordinator: scheduling"];
    // A queued run whose caller or runner went away (tman's own words: Reaper, Admission).
    static readonly string[] CallerGoneWords = ["runner died while queued", "owner pid", "caller was st", "caller is gone"];

    /// <summary>The label a caller puts on a run it books again if the run times out waiting (see the class summary).</summary>
    public const string QueueTimeoutLabel = "queue-timeout";
    public const string QueueTimeoutRetry = "retry";
    /// <summary>The exit hint a program gives for its own busy exit 75.</summary>
    public const string BusyHint = "busy";
    /// <summary>The causes of a run ended by one of tman's own limits, which a nested run passes to its outer run as an exit hint.</summary>
    public static readonly IReadOnlySet<string> LimitHints =
        new HashSet<string>(StringComparer.Ordinal) { "limit-mem", "limit-cpu", "limit-max-time", "limit-stall", "limit-culled" };
    /// <summary>The release reason the CI hook gives when its whole wait found no room.</summary>
    public const string NoRoomReason = "no-room:";

    /// <summary>
    /// The outcome of a finished run from the fields <c>tman list --json</c> reports. First match wins; see
    /// <c>outcome-vectors.json</c> for every case.
    /// </summary>
    public static Verdict Classify(string? endReason, bool started, int? exitCode, string? killReason, bool hold, bool testwalk,
        IReadOnlyDictionary<string, string>? labels = null, string? exitHint = null)
    {
        var v = ClassifyFacts(endReason, started, exitCode, killReason, hold, testwalk);
        if (v is { Outcome: InfraFailed, Cause: "queue-timeout" }
            && labels?.GetValueOrDefault(QueueTimeoutLabel) == QueueTimeoutRetry)
            return new(Cancelled, "retrying", "relocated");
        if (v is { Outcome: InfraFailed, Cause: "tempfail" } && exitCode == 75 && exitHint == BusyHint)
            return new(Cancelled, "busy", "owner");
        // the exit tman gives for each limit: a nested run's limit, passed up, on any other exit is not that limit's end
        if (endReason == "exit" && exitHint is { } h && LimitHints.Contains(h)
            && exitCode == (h switch { "limit-max-time" => Runner.ExitTimeout, "limit-stall" => Runner.ExitStalled, _ => Runner.ExitCulled }))
            return new(InfraFailed, h, null);
        return v;
    }

    static Verdict ClassifyFacts(string? endReason, bool started, int? exitCode, string? killReason, bool hold, bool testwalk)
    {
        var kr = killReason ?? "";
        bool Has(string[] words) => words.Any(w => kr.Contains(w, StringComparison.Ordinal));

        if (endReason == "released" || kr.StartsWith("released via tman release", StringComparison.Ordinal))
            return kr.StartsWith(Program.ReleasedReason + ": " + NoRoomReason, StringComparison.Ordinal)
                ? new(InfraFailed, "no-room", null)
                : new(Passed, "released", null);
        // A run withdrawn while it waited ran nothing: who withdrew it is the only question.
        if (endReason == "cancelled" || kr.StartsWith("cancelled while queued", StringComparison.Ordinal)
            || endReason == "killed" && !started)
        {
            if (Has(RelocatedWords)) return new(Cancelled, "moved", "relocated");
            if (Has(CallerGoneWords)) return new(Cancelled, "caller-gone", "system");
            return new(Cancelled, "cancelled", "owner");
        }
        switch (endReason)
        {
            case "queue-timeout": return new(InfraFailed, "queue-timeout", null);
            case "too-large": return new(InfraFailed, "too-large", null);
            case "start-failed":
                return new(InfraFailed, kr.StartsWith("cannot start", StringComparison.Ordinal) ? "tool-missing" : "start-failed", null);
            case "mem": return new(InfraFailed, "limit-mem", null);
            case "cpu": return new(InfraFailed, "limit-cpu", null);
            case "max-time": return new(InfraFailed, "limit-max-time", null);
            case "stall": return new(InfraFailed, "limit-stall", null);
            case "culled": return new(InfraFailed, "limit-culled", null);
            // the service's own program does not stay up: the machine did what it was asked
            case "crash-loop": return new(FailedVerdict, "crash-loop", null);
        }
        if (endReason == "reaped" || kr.Contains("orphan reaped", StringComparison.Ordinal)
            || kr.Contains("can no longer record", StringComparison.Ordinal))
            return new(InfraFailed, "lost", null);
        if (endReason == "killed")
        {
            if (kr.StartsWith(Runner.ExitStatusUnknownReason, StringComparison.Ordinal))
                return new(Unknown, hold ? "hold-owner-exited" : "exit-unknown", null);
            // Ctrl+C, SIGTERM and SIGHUP stop a running run the way they stop a queued one: its caller ended it
            if (kr.StartsWith("killed via tman kill", StringComparison.Ordinal)
                || kr is "interrupted" or Interrupt.TerminatedWords or Interrupt.HangupWords)
                return new(Cancelled, "cancelled", "owner");
            return new(Unknown, "killed", null);
        }
        if (exitCode is { } c)
        {
            if (c == 0) return new(Passed, null, null);
            if (testwalk && Testwalk.TryGetValue(c, out var tw)) return new(tw.Outcome, tw.Cause, null);
            switch (c)
            {
                case 75: return new(InfraFailed, "tempfail", null);       // EX_TEMPFAIL: tman's own stop passed on, or "host busy, ran nothing"
                case 124: return new(InfraFailed, "timeout", null);       // timeout(1)
                case 126 or 127: return new(InfraFailed, "tool-missing", null);
                case 130 or 143: return new(Cancelled, "interrupted", "owner");
                case 137: return new(InfraFailed, "killed-sigkill", null); // the OOM killer, or a kill -9
            }
            if (c >= 128) return new(Unknown, $"signal-{c - 128}", null); // a crash may be the code's or the harness's
            if (c < 0) return new(Unknown, $"exit-{c}", null);
            return new(FailedVerdict, $"exit-{c}", null);
        }
        return new(Unknown, "unrecognised", null);
    }

    /// <summary>Whether the run's program is testwalk, whose exit codes say verdict from fault (an alias's command is the record's).</summary>
    public static bool IsTestwalk(RunRecord r) =>
        !string.IsNullOrEmpty(r.Command)
        && string.Equals(Path.GetFileNameWithoutExtension(r.Command), "testwalk", StringComparison.OrdinalIgnoreCase);

    /// <summary>A finished run's outcome; null while it is live.</summary>
    public static Verdict? Of(RunRecord r) =>
        r.IsFinished
            ? Classify(JsonReport.EndReason(r), JsonReport.StartedAt(r) is not null, r.ExitCode, r.KillReason, r.Hold, IsTestwalk(r),
                r.Labels, r.ExitHint)
            : null;
}
