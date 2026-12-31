namespace Tman;

/// <summary>
/// What the work behind a hold uses. A hold books a size for a process it did not start (a container's main process, a CI job's worker, a
/// step's shell): it has no child to measure, so its record said peak 0 and cpu 0 for as long as tman has had holds, and everything that learns
/// from records (the audit, a size, a replay) was blind to them. A hold made with an owner pid (`--pid`, `--wait`) is measured by sampling
/// that process's tree, the way a run's own tree is: peak memory, peak cores and CPU seconds, and nothing else.
/// <para>
/// It touches only <see cref="RunRecord.PeakMemMb"/>, <see cref="RunRecord.PeakCores"/> and <see cref="RunRecord.CpuSeconds"/>:
/// <see cref="RunRecord.CurrentCores"/> and <see cref="RunRecord.CurrentMemMb"/> stay empty, because admission charges the larger of a run's
/// booking and its current use, and a hold must keep being charged what it booked.
/// </para>
/// <para>
/// A detached hold has no tman process of its own, so the sweep every tman command makes reads it, at most <see cref="PerSweep"/> holds
/// and at most every <see cref="MinGap"/> per hold, and not more often than <see cref="SweepGap"/> overall (a /proc scan per hold is not free).
/// A foreground hold reads its own owner in its loop. Coverage is as dense as tman is called, which on a fleet machine is many times a minute.
/// </para>
/// <para>
/// The same sweep reads admitted runs that have been running a while (<see cref="RunAge"/>), every <see cref="RunGap"/>, for one question alone:
/// has the run done nothing for hours (<see cref="IdleSince"/>)? Its own tman measures everything else about it. The sweep asks, not the run's
/// tman, because a server lives for days: the tman that started it may be older than this rule, and only the reader can be upgraded.
/// </para>
/// <para>
/// A virtual machine's hold (<see cref="Admission.VmOf"/>) is read from the process that runs the machine, never from its owner's tree: the owner
/// only waits for it. Read there, a machine of 6 GB showed nothing (build3, 2026-12-24): its memory was in the host's use and in what was still
/// to come, both in full, and after two quiet hours of its owner its cores went to others. A machine tman cannot find has no reading, so its
/// hold keeps its whole booking. Model: tests/Statewalk/models/vm-hold.kdl.
/// </para>
/// </summary>
internal static class HoldUsage
{
    internal static readonly TimeSpan MinGap = TimeSpan.FromSeconds(10);
    internal static readonly TimeSpan SweepGap = TimeSpan.FromSeconds(5);
    internal const int PerSweep = 8;
    /// <summary>A run younger than this is not sampled here: most runs end sooner, and it could not be idle yet.</summary>
    internal static readonly TimeSpan RunAge = TimeSpan.FromMinutes(10);
    /// <summary>How often a run is sampled here: often enough to be fresh (<see cref="IdleFresh"/>), and seldom beside a hold's.</summary>
    internal static readonly TimeSpan RunGap = TimeSpan.FromMinutes(1);

    /// <summary>Replaced by a test: the sampler of an owner's tree.</summary>
    internal static Func<int, TreeSample?> Sampler = pid => TreeStats.TrySample(pid, out var s) ? s : null;

    /// <summary>Replaced by a test: what the kernel counted in a run's own scope.</summary>
    internal static Func<int, string, double?> ScopeCpuSeconds = Confinement.ScopeCpuSeconds;

    /// <summary>Replaced by a test: the process that runs the virtual machine of this name, the last known one first; null when none or more than one does.</summary>
    internal static Func<string, int?, int?> VmPid = FindVm;

    static int? FindVm(string name, int? last)
    {
        if (!OperatingSystem.IsLinux()) return null;
        // the last one by itself: a listing of /proc can miss a live process, and one miss would throw its reading away
        if (last is { } known && Runs(known)) return known;
        int? found = null;
        foreach (var dir in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(dir), out var pid)) continue;
            if (!Runs(pid)) continue;
            if (found is not null) return null;
            found = pid;
        }
        return found;

        bool Runs(int pid)
        {
            try { return RunsVm(File.ReadAllText($"/proc/{pid}/cmdline").Split('\0'), name); }
            catch (Exception e) when (ProcUtil.VerdictFor(e) is not null) { return false; }   // gone since the listing, or not ours to read
        }
    }

    /// <summary>Whether it is QEMU, by the program's file and not the process's name, which its <c>process=</c> option sets, and its arguments name the machine: <c>-name x</c>, <c>-name x,debug-threads=on</c> or <c>-name guest=x,…</c>.</summary>
    internal static bool RunsVm(IReadOnlyList<string> argv, string name)
    {
        if (argv.Count == 0 || Path.GetFileName(argv[0]) is not { } exe || !(exe.StartsWith("qemu", StringComparison.Ordinal) || exe == "kvm")) return false;
        for (var i = 1; i + 1 < argv.Count; i++)
            if (argv[i] is "-name" or "--name" && argv[i + 1].Split(',')[0] is var first && (first == name || first == "guest=" + name)) return true;
        return false;
    }

    static string Marker => Store.MarkerPath("hold-usage.swept");

    /// <summary>How often a sweep looks for side files whose hold is gone: a listing of the store's directory, so not on every command.</summary>
    internal static readonly TimeSpan OrphanGap = TimeSpan.FromMinutes(10);
    static string OrphanMarker => Store.MarkerPath("hold-usage.orphans");

    /// <summary>
    /// What a detached hold has used, kept BESIDE its record, never in it: the record of a hold is rewritten whole by whoever releases, transfers or
    /// ends it, and a sweep that read-modified-saved it (the first version did) can put back an owner a transfer had just replaced, which
    /// ended the hold and admitted the waiter behind it. A side file is the sweep's alone.
    /// </summary>
    static string SideFile(string id) => Store.MarkerPath(SidePrefix + id + SideSuffix);

    /// <summary>For a reader of the figures: once a look (<see cref="Look"/>). What writes the file reads it by the other one.</summary>
    internal static RunRecord? ReadSide(string id) => Look.Side(id, () => ReadSide(id, out _));

    /// <param name="there">True when the side file is there and could not be read now: its record goes on, so nobody may start a new one.</param>
    internal static RunRecord? ReadSide(string id, out bool there)
    {
        there = false;
        byte[] bytes;
        try { bytes = File.ReadAllBytes(SideFile(id)); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { there = true; return null; }
        try
        {
            var d = System.Text.Json.JsonDocument.Parse(bytes).RootElement;
            return new RunRecord
            {
                Id = id, Command = "hold", Args = [],
                PeakMemMb = d.GetProperty("peakMemMb").GetInt64(), PeakCores = d.GetProperty("peakCores").GetDouble(),
                CpuSeconds = d.GetProperty("cpuSeconds").GetDouble(),
                UsageJiffies = d.TryGetProperty("jiffies", out var j) && j.ValueKind == System.Text.Json.JsonValueKind.Number ? j.GetInt64() : null,
                UsageAtUtc = d.TryGetProperty("at", out var at) && at.ValueKind == System.Text.Json.JsonValueKind.String && at.TryGetDateTime(out var t) ? t : null,
                SampleTriedUtc = d.TryGetProperty("triedAt", out var tr) && tr.ValueKind == System.Text.Json.JsonValueKind.String && tr.TryGetDateTime(out var tt) ? tt : null,
                UsageBusyUtc = d.TryGetProperty("busyAt", out var b) && b.ValueKind == System.Text.Json.JsonValueKind.String && b.TryGetDateTime(out var bt) ? bt : null,
                UsageVmPid = d.TryGetProperty("vmPid", out var vp) && vp.ValueKind == System.Text.Json.JsonValueKind.Number ? vp.GetInt32() : null,
                UsageVmMemMb = d.TryGetProperty("vmMemMb", out var vm) && vm.ValueKind == System.Text.Json.JsonValueKind.Number ? vm.GetInt64() : null,
                UsageVmLevelMb = d.TryGetProperty("vmLevelMb", out var vk) && vk.ValueKind == System.Text.Json.JsonValueKind.Number ? vk.GetInt64() : null,
                UsagePeakUtc = d.TryGetProperty("peakAt", out var pk) && pk.ValueKind == System.Text.Json.JsonValueKind.String && pk.TryGetDateTime(out var pt) ? pt : null,
                ContainersPeakMb = d.TryGetProperty("containersPeakMb", out var cp) && cp.ValueKind == System.Text.Json.JsonValueKind.Number ? cp.GetInt64() : null,
                ContainersGoneMb = d.TryGetProperty("containersGoneMb", out var cg) && cg.ValueKind == System.Text.Json.JsonValueKind.Number ? cg.GetInt64() : null,
            };
        }
        catch (Exception e) when (e is System.Text.Json.JsonException or KeyNotFoundException or InvalidOperationException or FormatException) { return null; }
    }

    static void WriteSide(RunRecord u)
    {
        var path = SideFile(u.Id);
        var tmp = $"{path}.{Environment.ProcessId}.tmp";
        // written by hand: tman is published native AOT, where reflection-based serialization is off
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        string Time(DateTime? t) => t is { } x ? $"\"{x.ToString("o", inv)}\"" : "null";
        File.WriteAllText(tmp, string.Create(inv,
            $"{{\"peakMemMb\":{u.PeakMemMb},\"peakCores\":{u.PeakCores},\"cpuSeconds\":{u.CpuSeconds},\"jiffies\":{(u.UsageJiffies is { } j ? j.ToString(inv) : "null")},\"at\":{Time(u.UsageAtUtc)},\"busyAt\":{Time(u.UsageBusyUtc)},\"peakAt\":{Time(u.UsagePeakUtc)},\"triedAt\":{Time(u.SampleTriedUtc)},\"vmPid\":{(u.UsageVmPid is { } vp ? vp.ToString(inv) : "null")},\"vmMemMb\":{(u.UsageVmMemMb is { } vm ? vm.ToString(inv) : "null")},\"vmLevelMb\":{(u.UsageVmLevelMb is { } vk ? vk.ToString(inv) : "null")},\"containersPeakMb\":{u.ContainersPeakMb ?? 0},\"containersGoneMb\":{u.ContainersGoneMb ?? 0}}}"));
        StoreRename.Replace(tmp, path);
        Look.SideChanged(u.Id);
    }

    /// <summary>What a report says a hold used: what its owner reported at release, else its own record's figures, else its side file's
    /// (a detached hold's). A reported zero is an answer, not a gap the sampler fills.</summary>
    internal static (long PeakMemMb, double PeakCores, double CpuSeconds) Reported(RunRecord r)
    {
        if (!r.Hold || r.UsageReported || r.PeakMemMb > 0 || r.CpuSeconds > 0 || ReadSide(r.Id) is not { } u) return (r.PeakMemMb, r.PeakCores, r.CpuSeconds);
        return (u.PeakMemMb, u.PeakCores, u.CpuSeconds);
    }

    /// <summary>
    /// What a hold's containers have held and, by the last sample, no longer do (stopped between two steps, or no fresh report), MB, and never
    /// more than the hold as a whole is below its peak.
    /// The host has it free again and the job may take it again, so it is still to come.
    /// </summary>
    internal static long GoneMb(RunRecord r) =>
        !r.Hold || r.UsageReported ? 0 : (r.UsageAtUtc is null ? ReadSide(r.Id) : r)?.ContainersGoneMb ?? 0;

    /// <summary>Work that used less than this share of a core between two samples did nothing.</summary>
    internal const double IdleCores = 0.02;
    /// <summary>How long a hold's work, or a run, does nothing before its cores go to others.</summary>
    internal static readonly TimeSpan IdleAfter = TimeSpan.FromHours(2);
    /// <summary>A reading older than this says nothing about now.</summary>
    internal static readonly TimeSpan IdleFresh = TimeSpan.FromMinutes(10);
    /// <summary>
    /// How far ahead of a pass's clock a reading may lie: another tman takes one while the pass runs. One further ahead is from before the clock
    /// was set back, and says nothing until it is taken anew: trusted, it kept a server idle, and the sweep asleep, for as long as the clock went back.
    /// </summary>
    internal static readonly TimeSpan ClockSlack = TimeSpan.FromMinutes(1);
    static bool Fresh(DateTime at, DateTime now) => now - at <= IdleFresh && at - now <= ClockSlack;
    /// <summary>Whether something last done at <paramref name="last"/> and done again after <paramref name="gap"/> is due.</summary>
    static bool Due(DateTime last, DateTime now, TimeSpan gap) => now - last >= gap || last - now > ClockSlack;

    /// <summary>
    /// Since when an admitted run, or the work behind an admitted hold, has used no CPU, once that is <see cref="IdleAfter"/> or more; null
    /// while it works, and null whenever tman cannot tell: work on the peer surface, a hold with no owner pid, no fresh sample. Nothing seen is
    /// not nothing done. Service or not makes no difference: a web server started without `--service` held a core of the hub's two for 69 hours,
    /// in which it used 25 CPU-seconds, while four runs waited (2026-12-22).
    /// An idle one is charged its memory and no cores (<see cref="Admission.ChargeOf"/>) until a sample shows CPU again. Work the tree
    /// does not show (a job's containers are dockerd's) is not hidden by that: the host's load that no charge covers is charged as unattributed.
    /// Its cores go only to work that ends (<see cref="Admission.ChargeFor"/>). Model: tests/Statewalk/models/hold-idle.kdl.
    /// </summary>
    internal static DateTime? IdleSince(RunRecord r, DateTime now)
    {
        if (r.IdleJudged.Judged) return r.IdleJudged.Since;
        if (r.AdmittedUtc is not { } admitted || r.IsFinished || SampledPid(r) is null || Capacity.RunsOnPeer(r)) return null;
        if (!r.Hold && (now - admitted < IdleAfter || !RunsLend())) return null;   // nearly every run: answered without reading a file
        var u = Reading(r);
        return u is { UsageAtUtc: { } at, UsageBusyUtc: { } busy } && Fresh(at, now) && now - busy >= IdleAfter ? busy : null;
    }

    /// <summary>
    /// When <paramref name="r"/>'s work was last seen to do anything, for a report alone: nothing here decides by it. A run's own tman says so; a
    /// hold's comes from the sweep's samples, whose first counts as activity. Null whenever tman cannot tell, never now or the start instead.
    /// </summary>
    internal static DateTime? ActiveAt(RunRecord r, DateTime now)
    {
        if (r.IsFinished || Capacity.RunsOnPeer(r)) return null;
        // a runner that stopped writing (stopped, killed, a machine asleep) leaves its last value behind: that is no hung work
        if (!r.Hold) return Fresh(r.HeartbeatUtc, now) ? r.ActiveUtc : null;
        if (SampledPid(r) is null) return null;
        return Reading(r) is { UsageAtUtc: { } at } u && Fresh(at, now) ? u.UsageBusyUtc : null;
    }

    /// <summary>
    /// Whether a run can be idle at all here: only where tman measures the host's load, which is what charges work a run started outside its
    /// own tree (containers, a build server). That is Linux; its trees also count the CPU of processes that ended. Elsewhere a run keeps its cores.
    /// Replaced by a test.
    /// </summary>
    internal static Func<bool> RunsLend = () => OperatingSystem.IsLinux() && Host.LoadMeasured;

    /// <summary>Answers <see cref="IdleSince"/> once for every one of <paramref name="read"/>, the records one admission pass has just read. A report judges each when asked.</summary>
    internal static void JudgeOnce(IEnumerable<RunRecord> read, DateTime now)
    {
        foreach (var r in read) r.IdleJudged = (IdleSince(r, now), true);
    }

    /// <summary>The root of the tree sampled for <paramref name="r"/>: a hold's owner, a run's child. Null when there is none to sample.</summary>
    static int? SampledPid(RunRecord r) => r.Hold ? r.OwnerPid : r is { State: RunState.Running, Pid: > 0, AdmittedCores: > 0 } ? r.Pid : null;

    /// <summary>Whether a sweep samples <paramref name="r"/>: a detached hold, or a run old enough to be asked whether it is idle.</summary>
    static bool Swept(RunRecord r, DateTime now) =>
        !r.IsFinished && SampledPid(r) is not null
        && (r.Hold ? r.Detached : r.AdmittedUtc is { } at && now - at >= RunAge && !Capacity.RunsOnPeer(r) && RunsLend());

    /// <summary>
    /// True when figures measured before the first sweep read <paramref name="r"/> prove it did nothing for the last <see cref="IdleAfter"/>, so
    /// that a server two days old needs no two more hours after an upgrade. Two measurements must agree: the kernel's count for the run's own
    /// scope, over its whole life and with every process that ended, is less than <see cref="IdleCores"/> of those two hours alone; and its own
    /// tman, still beating, never read any use of it. Without both (no scope, another system, an older record) it waits the two hours.
    /// </summary>
    static bool MeasuredQuiet(RunRecord r, DateTime now) =>
        !r.Hold && r.AdmittedUtc is { } admitted && now - admitted >= IdleAfter && r is { PeakCores: 0, CurrentCores: 0 } && Fresh(r.HeartbeatUtc, now)
        && SampledPid(r) is { } pid && ScopeCpuSeconds(pid, r.Id) is { } used && used < IdleCores * IdleAfter.TotalSeconds;

    /// <summary>How long a hold's highest memory has not risen before nothing more of its booking is taken to be on its way.</summary>
    internal static readonly TimeSpan LevelAfter = TimeSpan.FromHours(1);
    internal const double LevelWithin = 0.05;
    internal const long LevelSlackMb = 32;

    /// <summary>True when the work behind an admitted hold has been at its highest memory for <see cref="LevelAfter"/>; false whenever tman cannot tell.</summary>
    internal static bool Level(RunRecord r, DateTime now)
    {
        if (!r.Hold || r.AdmittedUtc is null || r.OwnerPid is null || Capacity.RunsOnPeer(r)) return false;
        var u = Reading(r);
        return u is { PeakMemMb: > 0, UsageAtUtc: { } at, UsagePeakUtc: { } rose } && Fresh(at, now) && now - rose >= LevelAfter;
    }

    /// <summary>What the virtual machine behind a hold has in use now, MB; null whenever tman cannot tell.</summary>
    internal static long? VmMemMb(RunRecord r, DateTime now)
    {
        return Reading(r) is { UsageVmMemMb: { } mb, UsageAtUtc: { } at } && Fresh(at, now) ? mb : null;
    }

    /// <summary>
    /// The last reading of <paramref name="r"/>, its own or the sweep's; null when there is none. One of a virtual machine's hold that names no
    /// process is an older tman's, of the owner, and says nothing of the machine.
    /// </summary>
    static RunRecord? Reading(RunRecord r)
    {
        var u = r.UsageAtUtc is null ? ReadSide(r.Id) : r;
        return u is { UsageVmPid: null } && Admission.VmOf(r) is not null ? null : u;
    }

    /// <summary>
    /// Samples the detached holds and the long runs of <paramref name="live"/> that are due, oldest reading first, and removes the side files of those whose
    /// live record is gone (ended by a tman that predates this, or a reading that landed just after the hold's end took its file).
    /// </summary>
    internal static void SampleDetached(IEnumerable<RunRecord> live)
    {
        var now = DateTime.UtcNow;
        try
        {
            if (!File.Exists(OrphanMarker) || Due(File.GetLastWriteTimeUtc(OrphanMarker), now, OrphanGap))
            {
                File.WriteAllBytes(OrphanMarker, []);
                RemoveOrphans();
            }
            if (!SweepDue(now)) return;
            // also when nothing turns out to be due: whoever comes by next would read the whole store again to find that out (SampleLive)
            File.WriteAllBytes(Marker, []);
            // last tried, not last read: work that cannot be read would otherwise be first in every sweep and could fill all its places
            static DateTime? Tried(RunRecord? side) => side is null ? null : side.SampleTriedUtc > side.UsageAtUtc || side.UsageAtUtc is null ? side.SampleTriedUtc : side.UsageAtUtc;
            var due = live.Where(r => Swept(r, now)).Select(r => (r, side: ReadSide(r.Id, out var there), there))
                .Where(x => !x.there && (Tried(x.side) is not { } at || Due(at, now, x.r.Hold ? MinGap : RunGap)))
                .OrderBy(x => Tried(x.side) ?? DateTime.MinValue).Take(PerSweep).ToList();
            foreach (var (swept, side, _) in due)
            {
                var u = side ?? new RunRecord { Id = swept.Id, Command = "hold", Args = [] };
                u.OwnerPid = SampledPid(swept);
                (u.Hold, u.Labels) = (swept.Hold, swept.Labels);
                // asked until a first reading lands, each time anew: the two hours it proves end now
                if (u.UsageAtUtc is null) u.UsageBusyUtc = MeasuredQuiet(swept, now) ? now - IdleAfter : null;
                if (!Sample(u, now)) u.SampleTriedUtc = now;
                // one that cannot be stored costs its own reading, not the rest of the sweep's
                try { WriteSide(u); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or KnownError) { }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or KnownError) { /* a reading that cannot be stored is lost, never fatal */ }
    }

    static bool SweepDue(DateTime now) => !File.Exists(Marker) || Due(File.GetLastWriteTimeUtc(Marker), now, SweepGap);

    /// <summary>
    /// <see cref="SampleDetached"/> for a caller that has no records at hand and comes back for as long as it lives: a waiter's pass, `tman watch`.
    /// Reads the store only when a sweep is due. Never throws.
    /// </summary>
    internal static void SampleLive()
    {
        try { if (SweepDue(DateTime.UtcNow)) SampleDetached(Store.LoadLive()); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or KnownError) { }
    }

    const string SidePrefix = "hold-usage.", SideSuffix = ".use";

    static void RemoveOrphans()
    {
        // left by a tman that ended between writing a side file and renaming it into place
        foreach (var f in Directory.EnumerateFiles(Path.GetDirectoryName(Marker)!, SidePrefix + "*" + SideSuffix + ".*.tmp"))
            try { if (DateTime.UtcNow - File.GetLastWriteTimeUtc(f) >= OrphanGap) File.Delete(f); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        foreach (var f in Directory.EnumerateFiles(Path.GetDirectoryName(Marker)!, SidePrefix + "*" + SideSuffix))
        {
            var name = Path.GetFileName(f);
            var id = name[SidePrefix.Length..^SideSuffix.Length];
            if (File.Exists(Store.PathFor(id))) continue;
            try { File.Delete(f); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// Called by <see cref="Store"/> as a hold's record is saved: a hold that has ended takes its side file's figures into the record it is
    /// ending with, by whoever ends it (its release, a transfer's end, the sweep that finds its owner gone), in the save that ends it. A finished
    /// record is archived by that same save and is never written again by anyone else, so this is the one moment the figures can join it.
    /// </summary>
    internal static void FoldOnEnd(RunRecord r)
    {
        if (!r.Hold || !r.IsFinished || r.PeakMemMb > 0 || r.CpuSeconds > 0 || !File.Exists(SideFile(r.Id))) return;
        if (ReadSide(r.Id, out _) is not { } u) return;
        r.PeakMemMb = u.PeakMemMb; r.PeakCores = u.PeakCores; r.CpuSeconds = u.CpuSeconds;
    }

    /// <summary>After an ended hold's or run's record landed: its side file has nothing more to give.</summary>
    internal static void ForgetOnEnd(RunRecord r)
    {
        if (!r.IsFinished) return;
        // a peer job's hold is filed for its wall time alone (History.RecordJob), which needs no reading of its owner here; a finished
        // record can be saved more than once (a release that reports figures saves it again), and RecordJob files each run once
        // (a run files its own history as it ends: nothing of its side file goes there)
        if (r.Hold && (File.Exists(SideFile(r.Id)) || Capacity.RunsOnPeer(r))) History.RecordJob(r);
        Look.SideChanged(r.Id);
        try { File.Delete(SideFile(r.Id)); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>A foreground hold reads its own owner, at the same pace.</summary>
    internal static void SampleOwn(RunRecord hold)
    {
        var now = DateTime.UtcNow;
        if (hold.OwnerPid is null || !Due(hold, now, MinGap) || hold.SampleTriedUtc is { } tried && !Due(tried, now, MinGap)) return;
        if (!Sample(hold, now)) hold.SampleTriedUtc = now;
    }

    static bool Due(RunRecord r, DateTime now, TimeSpan gap) => r.UsageAtUtc is not { } at || Due(at, now, gap);

    /// <summary>Container memory reported longer ago than this says nothing about now.</summary>
    internal static readonly TimeSpan ContainersFresh = TimeSpan.FromMinutes(2);

    const long MaxContainersFileBytes = 64 * 1024;

    /// <summary>Where whoever booked hold <paramref name="id"/> reports what its containers hold.</summary>
    internal static string ContainersFile(string id) => Path.Combine(Store.Root, "hold-use", id + ".json");

    /// <summary>
    /// The memory of a hold's containers, MB, as whoever booked it reports it (<c>{"at": time, "memNowMb": n}</c>, other fields ignored): they are
    /// dockerd's children, so the owner's tree read next to nothing of such a job and its whole booking stayed "still to come". 0 when there is
    /// no file, or an old or unreadable one: the hold is then measured by its tree alone, as one without containers. Their CPU is not
    /// taken: it is renewed more seldom than a hold is read, so half a minute of it would read as ten seconds' burst of cores.
    /// </summary>
    static long ContainersMb(string id, DateTime now)
    {
        try
        {
            var file = new FileInfo(ContainersFile(id));
            if (!file.Exists || file.Length > MaxContainersFileBytes) return 0;
            var d = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(file.FullName)).RootElement;
            var at = d.GetProperty("at").GetDateTimeOffset().UtcDateTime;
            var mb = d.GetProperty("memNowMb").GetInt64();
            // more than the machine has is another unit or a fault, not a use
            return now - at <= ContainersFresh && at - now <= ClockSlack && mb > 0 && mb <= Host.MemMb ? mb : 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or KeyNotFoundException
                                      or InvalidOperationException or FormatException) { return 0; }
    }

    /// <summary>
    /// Folds one reading of the owner's tree, or of the process that runs its virtual machine, and its containers' memory, into <paramref name="r"/>; false when that is gone
    /// or unreadable.
    /// </summary>
    internal static bool Sample(RunRecord r, DateTime now)
    {
        if (r.OwnerPid is not { } pid) return false;
        if (Admission.VmOf(r) is { } vm)
        {
            if (VmPid(vm, r.UsageVmPid) is not { } runs)
            {
                // its memory is free again and still to be taken: the last reading says neither
                (r.UsageAtUtc, r.UsageJiffies, r.UsagePeakUtc, r.UsageBusyUtc) = (null, null, null, null);
                (r.UsageVmPid, r.UsageVmMemMb, r.UsageVmLevelMb) = (null, null, null);
                return false;
            }
            pid = runs;
        }
        if (Sampler(pid) is not { } s) return false;
        // a virtual machine has its memory in its own process, and none of ours beside it
        var containers = Admission.VmOf(r) is null ? ContainersMb(r.Id, now) : 0;
        s = s with { RssMb = s.RssMb + containers };
        var level = r.PeakMemMb;
        if (Admission.VmOf(r) is not null)
        {
            // another process than the last reading's: the machine was started again, or an older tman read the owner. Its CPU is not the last
            // one's gone on, and it has its memory still to take
            if (r.UsageVmPid != pid) (r.UsageJiffies, r.UsagePeakUtc, r.UsageBusyUtc, r.UsageVmLevelMb) = (null, null, now, 0);
            level = r.UsageVmLevelMb ?? 0;
            (r.UsageVmPid, r.UsageVmMemMb) = (pid, s.RssMb);
        }
        // a rise of a few MB is a level hold still: only one past LevelWithin starts the clock again
        if (r.UsagePeakUtc is null || s.RssMb > level * (1 + LevelWithin) + LevelSlackMb)
        {
            r.UsagePeakUtc = now;
            if (Admission.VmOf(r) is not null) r.UsageVmLevelMb = s.RssMb;
        }
        if (s.RssMb > r.PeakMemMb) r.PeakMemMb = s.RssMb;
        // the most the containers held need not be at the hold's own peak, and what they gave back its tree may have taken meanwhile
        r.ContainersPeakMb = Math.Max(r.ContainersPeakMb ?? 0, containers);
        r.ContainersGoneMb = Math.Max(0, Math.Min(r.PeakMemMb - s.RssMb, r.ContainersPeakMb.Value - containers));
        r.UsageBusyUtc ??= now;
        if (r.UsageJiffies is { } before && r.UsageAtUtc is { } at)
        {
            // an interval where the sum went down says nothing (a process of the tree ended: its CPU left the sum)
            if (Runner.CoresBetween(before, s.CpuJiffies, (now - at).TotalSeconds, 100) is { } cores)
            {
                if (cores > r.PeakCores) r.PeakCores = cores;
                r.CpuSeconds += (s.CpuJiffies - before) / 100.0;
                // not `cores`, which is rounded to a tenth: anything under 0.05 of a core read as nothing
                // and a gap longer than a reading is good for allows no more than that long would: averaged over five hours, minutes of
                // work in it read as nothing
                if ((s.CpuJiffies - before) / 100.0 >= IdleCores * Math.Min((now - at).TotalSeconds, IdleFresh.TotalSeconds)) r.UsageBusyUtc = now;
            }
            else r.UsageBusyUtc = now;   // the tree changed: something happened
        }
        r.UsageJiffies = s.CpuJiffies;
        r.UsageAtUtc = now;
        return true;
    }
}
