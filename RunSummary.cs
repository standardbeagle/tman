using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Tman;

/// <summary>
/// One finished run as the archive's index keeps it (<c>runs/done/index.jsonl</c>, see
/// docs/storage-and-retention.md): what ran, where, how it ended, how long and how much — the
/// fields `tman list --all`, `tman status` and a cost read from past runs use, and nothing else.
/// About a sixth of a full record, so history is read by streaming this file, never by opening the
/// record of every run in the retention window.
/// <para>
/// The command line is cut to <see cref="MaxCommandChars"/>: fleet-run embeds its whole wrapper
/// script in Args (a mean of 961 bytes on build3, 24 KB at most, 2026-12-12), and copying that into
/// every line would make the summary nearly as heavy as the record. <see cref="CommandHash"/> names
/// the full line, so runs of the same command still group.
/// </para>
/// </summary>
public sealed class RunSummary
{
    /// <summary>Longest command path, and longest argument text, a summary keeps.</summary>
    public const int MaxCommandChars = 160;

    public required string Id { get; set; }
    public string? Name { get; set; }
    public string? Alias { get; set; }
    public SortedDictionary<string, string>? Labels { get; set; }
    public string? Group { get; set; }
    public string? Queue { get; set; }
    public string? ProjectRoot { get; set; }
    public string? Cwd { get; set; }
    public string? ParentId { get; set; }
    public string? WrapperId { get; set; }
    public string? OuterId { get; set; }
    public string? NotNested { get; set; }
    public string? WithinRun { get; set; }
    public string? ProvenWithin { get; set; }
    public required string Command { get; set; }
    public required string[] Args { get; set; }
    /// <summary>The first 16 hex digits of the SHA-256 of the full, uncut command line.</summary>
    public string CommandHash { get; set; } = "";
    public RunState State { get; set; }
    public int? ExitCode { get; set; }
    /// <summary>The program's own word on its exit (<see cref="RunRecord.ExitHint"/>), which its outcome is judged by.</summary>
    public string? ExitHint { get; set; }
    public string? KillReason { get; set; }
    public bool Hold { get; set; }
    /// <summary>A hold of work already running took no place in line, which a replay of the queue has to know.</summary>
    public bool HeldRunning { get; set; }
    /// <summary>The budget the run was last judged by (<see cref="Arbiter.WaitNote"/>): on a shared machine it moves with the other side's load.</summary>
    public double? JudgedBudgetCores { get; set; }
    public long? JudgedBudgetMemMb { get; set; }
    public bool Service { get; set; }
    public int Pid { get; set; }
    public DateTime StartedUtc { get; set; }
    public DateTime HeartbeatUtc { get; set; }
    public double? WallSeconds { get; set; }
    public double CpuSeconds { get; set; }
    public double PeakCores { get; set; }
    public long PeakMemMb { get; set; }
    public double? AdmittedCores { get; set; }
    public long? AdmittedMemMb { get; set; }
    public double? CappedFromCores { get; set; }
    public double? CappedAtCores { get; set; }
    public bool? Yields { get; set; }
    public double? QueuedSeconds { get; set; }
    public PassNote? Passed { get; set; }
    public DateTime? ProjectedStartUtc { get; set; }
    public string[]? RemovedContainers { get; set; }
    // the rest of what `tman list --json` reports of a finished run (JsonReport.WriteRun), so a run read
    // back from the index reports as it did from its record, the cut command line aside
    public string? AgentSession { get; set; }
    public int RunnerPid { get; set; }
    public bool KillRequested { get; set; }
    public bool Cancelled { get; set; }
    public string? CulledBy { get; set; }
    public string? Ceiling { get; set; }
    public DateTime? QueuedUtc { get; set; }
    public DateTime? AdmittedUtc { get; set; }
    public int? AdmittedSlots { get; set; }
    public bool Exclusive { get; set; }
    public bool Reserve { get; set; }
    public bool ReservedBySize { get; set; }
    public DateTime? ReservedUtc { get; set; }
    public double? CutoffSeconds { get; set; }
    public DateTime? CutoffHeldUtc { get; set; }
    public double? TurnBackSeconds { get; set; }
    public bool Detached { get; set; }
    public bool Released { get; set; }
    public bool UsageReported { get; set; }
    public int? OwnerPid { get; set; }
    public DateTime? OwnerStartUtc { get; set; }
    public long? OwnerStartTicks { get; set; }
    public int? TransferredFromPid { get; set; }
    public DateTime? TransferredUtc { get; set; }
    public bool QueueTimedOut { get; set; }
    public bool TooLarge { get; set; }
    public History.Prediction? Prediction { get; set; }
    public double? CpuLimitCores { get; set; }
    public string? CpuLimitedBy { get; set; }
    public long? ThrottledPeriods { get; set; }
    public double? ThrottledSeconds { get; set; }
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
    public long? AskedMemMb { get; set; }
    public long? SizedMemMb { get; set; }
    public int? Stops { get; set; }
    public DateTime? FirstStartUtc { get; set; }
    public Supervised? Supervised { get; set; }

    public static RunSummary From(RunRecord r)
    {
        var full = r.Command + "\0" + string.Join("\0", r.Args);
        var argText = string.Join(' ', r.Args);
        return new RunSummary
        {
            Id = r.Id,
            Name = r.Name,
            Alias = r.Alias,
            Labels = r.Labels,
            Group = r.Group,
            Queue = r.Queue,
            ProjectRoot = r.ProjectRoot,
            Cwd = r.Cwd,
            ParentId = r.ParentId,
            WrapperId = r.WrapperId,
            OuterId = r.OuterId,
            NotNested = r.NotNested,
            WithinRun = r.WithinRun,
            ProvenWithin = r.ProvenWithin,
            Command = Cut(r.Command),
            // whole args are kept when they are short, so a summary of an ordinary run reads as its record does
            Args = argText.Length <= MaxCommandChars ? r.Args : [Cut(argText)],
            CommandHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(full)))[..16],
            State = r.State,
            ExitCode = r.ExitCode,
            ExitHint = r.ExitHint,
            KillReason = r.KillReason is { Length: > 400 } k ? k[..400] + "…" : r.KillReason,
            Hold = r.Hold,
            HeldRunning = r.HeldRunning,
            JudgedBudgetCores = r.Waiting?.BudgetCores,
            JudgedBudgetMemMb = r.Waiting?.BudgetMemMb,
            Service = r.Service,
            Pid = r.Pid,
            StartedUtc = r.StartedUtc,
            HeartbeatUtc = r.HeartbeatUtc,
            WallSeconds = r.WallSeconds,
            CpuSeconds = r.CpuSeconds,
            PeakCores = r.PeakCores,
            PeakMemMb = r.PeakMemMb,
            AdmittedCores = r.AdmittedCores,
            AdmittedMemMb = r.AdmittedMemMb,
            CappedFromCores = r.CappedFromCores,
            CappedAtCores = r.CappedAtCores,
            Yields = r.Yields,
            QueuedSeconds = r.QueuedSeconds,
            Passed = r.Passed,
            ProjectedStartUtc = r.ProjectedStartUtc,
            RemovedContainers = r.RemovedContainers,
            AgentSession = r.AgentSession,
            RunnerPid = r.RunnerPid,
            KillRequested = r.KillRequested,
            Cancelled = r.Cancelled,
            CulledBy = r.CulledBy,
            Ceiling = r.Ceiling,
            QueuedUtc = r.QueuedUtc,
            AdmittedUtc = r.AdmittedUtc,
            AdmittedSlots = r.AdmittedSlots,
            Exclusive = r.Exclusive,
            Reserve = r.Reserve,
            ReservedBySize = r.ReservedBySize,
            ReservedUtc = r.ReservedUtc,
            CutoffSeconds = r.CutoffSeconds,
            CutoffHeldUtc = r.CutoffHeldUtc,
            TurnBackSeconds = r.TurnBackSeconds,
            Detached = r.Detached,
            Released = r.Released,
            UsageReported = r.UsageReported,
            OwnerPid = r.OwnerPid,
            OwnerStartUtc = r.OwnerStartUtc,
            OwnerStartTicks = r.OwnerStartTicks,
            TransferredFromPid = r.TransferredFromPid,
            TransferredUtc = r.TransferredUtc,
            QueueTimedOut = r.QueueTimedOut,
            TooLarge = r.TooLarge,
            Prediction = r.Prediction,
            CpuLimitCores = r.CpuLimitCores,
            CpuLimitedBy = r.CpuLimitedBy,
            ThrottledPeriods = r.ThrottledPeriods,
            ThrottledSeconds = r.ThrottledSeconds,
            MemNeedMb = r.MemNeedMb,
            ActiveCacheMb = r.ActiveCacheMb,
            MemPeakMb = r.MemPeakMb,
            MemGrowthMbPerMin = r.MemGrowthMbPerMin,
            MemStallSeconds = r.MemStallSeconds,
            CpuStallSeconds = r.CpuStallSeconds,
            CpuThrottledPct = r.CpuThrottledPct,
            PressureSeconds = r.PressureSeconds,
            MemLimitMb = r.MemLimitMb,
            ConditionsFrom = r.ConditionsFrom,
            MemClean = r.MemClean,
            CpuClean = r.CpuClean,
            AskedMemMb = r.AskedMemMb,
            SizedMemMb = r.SizedMemMb,
            Stops = r.Stops,
            FirstStartUtc = r.FirstStartUtc,
            Supervised = r.Supervised,
        };
    }

    static string Cut(string s) => s.Length <= MaxCommandChars ? s : s[..MaxCommandChars] + "…";

    /// <summary>
    /// The summary as a record, for the readers that take records (`list`, `status`, cost history). It
    /// is not a record to save: what the summary dropped reads as defaults.
    /// </summary>
    public RunRecord ToRecord() => new()
    {
        Id = Id,
        Name = Name,
        Alias = Alias,
        Labels = Labels,
        Group = Group,
        Queue = Queue,
        ProjectRoot = ProjectRoot,
        Cwd = Cwd,
        ParentId = ParentId,
        WrapperId = WrapperId,
        OuterId = OuterId,
        NotNested = NotNested,
        WithinRun = WithinRun,
        ProvenWithin = ProvenWithin,
        Command = Command,
        Args = Args,
        State = State,
        ExitCode = ExitCode,
        ExitHint = ExitHint,
        KillReason = KillReason,
        Hold = Hold,
        HeldRunning = HeldRunning,
        Waiting = JudgedBudgetCores is null && JudgedBudgetMemMb is null ? null
            : new Arbiter.WaitNote { BudgetCores = JudgedBudgetCores, BudgetMemMb = JudgedBudgetMemMb },
        Service = Service,
        Pid = Pid,
        StartedUtc = StartedUtc,
        HeartbeatUtc = HeartbeatUtc,
        WallSeconds = WallSeconds,
        CpuSeconds = CpuSeconds,
        PeakCores = PeakCores,
        PeakMemMb = PeakMemMb,
        AdmittedCores = AdmittedCores,
        AdmittedMemMb = AdmittedMemMb,
        CappedFromCores = CappedFromCores,
        CappedAtCores = CappedAtCores,
        Yields = Yields,
        QueuedSeconds = QueuedSeconds,
        Passed = Passed,
        ProjectedStartUtc = ProjectedStartUtc,
        RemovedContainers = RemovedContainers,
        AgentSession = AgentSession,
        RunnerPid = RunnerPid,
        KillRequested = KillRequested,
        Cancelled = Cancelled,
        CulledBy = CulledBy,
        Ceiling = Ceiling,
        QueuedUtc = QueuedUtc,
        AdmittedUtc = AdmittedUtc,
        AdmittedSlots = AdmittedSlots,
        Exclusive = Exclusive,
        Reserve = Reserve,
        ReservedBySize = ReservedBySize,
        ReservedUtc = ReservedUtc,
        CutoffSeconds = CutoffSeconds,
        CutoffHeldUtc = CutoffHeldUtc,
        TurnBackSeconds = TurnBackSeconds,
        Detached = Detached,
        Released = Released,
        UsageReported = UsageReported,
        OwnerPid = OwnerPid,
        OwnerStartUtc = OwnerStartUtc,
        OwnerStartTicks = OwnerStartTicks,
        TransferredFromPid = TransferredFromPid,
        TransferredUtc = TransferredUtc,
        QueueTimedOut = QueueTimedOut,
        TooLarge = TooLarge,
        Prediction = Prediction,
        CpuLimitCores = CpuLimitCores,
        CpuLimitedBy = CpuLimitedBy,
        ThrottledPeriods = ThrottledPeriods,
        ThrottledSeconds = ThrottledSeconds,
        MemNeedMb = MemNeedMb,
        ActiveCacheMb = ActiveCacheMb,
        MemPeakMb = MemPeakMb,
        MemGrowthMbPerMin = MemGrowthMbPerMin,
        MemStallSeconds = MemStallSeconds,
        CpuStallSeconds = CpuStallSeconds,
        CpuThrottledPct = CpuThrottledPct,
        PressureSeconds = PressureSeconds,
        MemLimitMb = MemLimitMb,
        ConditionsFrom = ConditionsFrom,
        MemClean = MemClean,
        CpuClean = CpuClean,
        AskedMemMb = AskedMemMb,
        SizedMemMb = SizedMemMb,
        Stops = Stops,
        FirstStartUtc = FirstStartUtc,
        Supervised = Supervised,
        // nothing is owed for a run that reached the archive (Store.Archivable)
        ContainersSwept = true,
    };

    public string ToLine() => JsonSerializer.Serialize(this, RunSummaryJsonContext.Default.RunSummary);

    /// <summary>The summary on one index line; null for a line that does not parse — a torn last line a crash left.</summary>
    public static RunSummary? FromLine(string line)
    {
        if (line.Length == 0) return null;
        try { return JsonSerializer.Deserialize(line, RunSummaryJsonContext.Default.RunSummary); }
        catch (JsonException) { return null; }
    }
}

[JsonSourceGenerationOptions(WriteIndented = false, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault)]
// unset fields are left out: a summary line is the run's figures, not every field's default. A finished
// state is never 0 (Running), so State is always written
[JsonSerializable(typeof(RunSummary))]
internal partial class RunSummaryJsonContext : JsonSerializerContext;
