using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Tman;

/// <summary>
/// The limits the kernel enforces on a run's tree, as opposed to the caps tman samples once a
/// second and culls on. <c>max-mem</c> can be outrun: a runner that allocates 30 GB between two
/// ticks has already pushed the machine into swap by the time tman looks. These cannot.
/// <list type="bullet">
/// <item><c>limit-cpus</c>: an affinity mask, so the tree runs on N CPUs and `nproc`, .NET's
/// ProcessorCount, Go's GOMAXPROCS and pytest-xdist all size their worker pools to N. Linux sets it
/// on the starting thread around the fork, so the child inherits it before it runs a single
/// instruction; Windows sets it on the run's Job Object.</item>
/// <item><c>limit-mem</c>: on Linux a memory cgroup. An unprivileged process may set memory.max
/// only on a cgroup delegated to it, so the cgroup comes from whoever delegates one: by default the
/// systemd user manager, through <c>systemd-run --user --scope</c> with <c>OOMPolicy=kill</c>; or,
/// when the machine config names a <c>cgroup</c>, a leaf tman makes in that delegated directory
/// itself with <c>memory.oom.group</c> set — a container's own cgroup, or one an admin handed over.
/// Either way the kernel's OOM kill ends the whole tree rather than one worker. On Windows a Job
/// Object's job memory limit, which fails the allocation that would cross it; tman then ends the
/// tree.</item>
/// </list>
/// <item><c>max-cpu</c> (unless <c>max-cpu-action kill</c>): a CPU quota on the tree's cgroup —
/// <c>CPUQuota</c> on the same systemd user scope limit-mem uses, or <c>cpu.max</c> on the same leaf
/// in the configured cgroup — so the kernel throttles the tree to its share and the run finishes.
/// A run already inside a cgroup whose quota is at or below it is held by that cgroup and makes
/// none. On Windows a Job Object CPU rate hard cap. Where no quota can be set (macOS; Linux with no
/// user manager or delegated cpu controller; a run nested in a tman run's memory scope) it says so once
/// and the run goes on without it: a limit is never culled on (<see cref="CpuHold.Unheld"/>).</item>
/// </list>
/// macOS has neither limit-cpus nor limit-mem, for an unprivileged process, and a run that asks for
/// either is refused there. A limit someone wrote down is enforced or refused, never quietly left
/// out — except max-cpu, a limit to throttle by: where it cannot be held it is said, never culled on (only
/// <c>max-cpu-action kill</c> culls).
/// </summary>
public sealed partial class Confinement : IDisposable
{
    /// <summary>
    /// Set on the children of a run whose memory is in a scope of its own, naming that scope. A
    /// nested tman that made a scope of its own would move its child out of the parent's, and out
    /// from under the parent's limit — so it stays where it is, and says so.
    /// </summary>
    public const string MemScopeEnvVar = "TMAN_MEM_SCOPE";

    /// <summary>Set on a run's child: the memory ceiling (MB) its scope or leaf carries, so a wrapper that makes a scope of its own can hold the work to the same number.</summary>
    public const string MemLimitEnvVar = "TMAN_MEM_LIMIT_MB";

    /// <summary>
    /// Set on a run's child: the cores its scope or leaf is held to when it starts, for the same wrapper. Without it the work of a run started at
    /// fewer cores left the quota behind and used more than was booked. A grant raised later is not told.
    /// </summary>
    public const string CpuLimitEnvVar = "TMAN_CPU_LIMIT_CORES";

    /// <summary>Set beside <see cref="MemLimitEnvVar"/> when the ceiling is the machine's limits: the run's booking (MB).</summary>
    public const string MemBookedEnvVar = "TMAN_MEM_BOOKED_MB";

    /// <summary>How long tman waits on systemctl when it asks what became of a run's scope.</summary>
    static readonly TimeSpan SystemctlTimeout = TimeSpan.FromSeconds(5);

    readonly Caps _caps;
    readonly int[]? _cpus;
    /// <summary>The run's systemd scope unit (Linux limit-mem or max-cpu, by default), or null when it has none.</summary>
    string? _scope;
    /// <summary>The run's own cgroup directory (Linux limit-mem or max-cpu in a configured cgroup), or null.</summary>
    string? _leaf;
    /// <summary>The memory.max the run's scope or leaf carries, own (limit-mem) or carried from the cgroup it left; bytes.</summary>
    long? _memMaxBytes;
    /// <summary>The CPU quota the run's own scope, leaf or job holds the tree to, in cores; null when it sets none.</summary>
    double? _cpuQuotaCores;
    /// <summary>How max-cpu is held for this run.</summary>
    CpuHold _cpuHold;
    /// <summary>The cgroup whose cpu.stat says how much the tree was throttled; for a scope, found once the child is in it.</summary>
    string? _cpuStatDir;
    CpuStat? _cpuStatBase, _cpuStatLast;

    Confinement(Caps caps, int[]? cpus)
    {
        _caps = caps;
        _cpus = cpus;
    }

    /// <summary>
    /// The confinement <paramref name="record"/>'s caps ask for, with the CPUs it will run on chosen
    /// and stored on the record, and how max-cpu is held stored on it too. Throws FormatException
    /// naming what this machine cannot enforce.
    /// </summary>
    public static Confinement For(RunRecord record)
    {
        var caps = record.Caps;
        long? memHighMb = null, bookedMb = null;
        // the machine's limits as a factor of the booking: any admitted run, whoever started it. A scope that cannot be made
        // is said, and the run goes on without the limit: a safety net never fails the work it is under
        if (Config.MachineBookingLimits() is { } limits && limits.For(record, Host.MemMb) is { } derived)
        {
            if (Refusal(derived.Caps) is { } why)
                Console.Error.WriteLine($"tman: this machine's limits are not applied to this run, which goes on without them: {why}");
            else
            {
                caps = derived.Caps;
                memHighMb = derived.HighMb;
                (record.BookingLimit, record.LimitMb) = (derived.Note, derived.LimitMb);
                bookedMb = record.AdmittedMemMb;
                if (!limits.Enforce) record.LimitProposedMb = derived.ProposedMb;
            }
        }
        // a run admitted at fewer cores than predicted is held to them (Admission.CoreCapped). Only the quota: tman never culls a tree for
        // going over it, since the runner culls on the run's own caps alone, so where no quota can be set the run is only slower than planned
        caps = WithAdmissionCap(caps, record, Host.MachineCpus);
        var limitsCpu = caps.MaxCpuPct is not null && !caps.KillsOnCpu();
        if (OperatingSystem.IsLinux() && caps.LimitCpus is null && caps.LimitMemMb is null && caps.MaxCpuPct is null && HoldCores.On()
            && HoldCores.For(record, Store.Load) is { } share && share < Host.MachineCpus)
        {
            var own = new Confinement(caps, null) { HoldLimitCores = share };
            own.PlaceLinux(record, null, forHold: true);
            return own;
        }
        if (caps.LimitCpus is null && caps.LimitMemMb is null && !limitsCpu)
            return new Confinement(caps, null) { _cpuHold = caps.MaxCpuPct is null ? CpuHold.None : CpuHold.Sampled };
        if (Refusal(caps) is { } refusal) throw new FormatException(refusal);

        int[]? cpus = null;
        if (caps.LimitCpus is { } count)
        {
            var claimed = Store.LoadLive()
                .Where(r => !r.IsFinished && r.Id != record.Id && r.Cpus is not null)
                .Select(r => r.Cpus!);
            cpus = ChooseCpus(AllowedCpus(), count, claimed);
            record.Cpus = cpus;
        }

        var confinement = new Confinement(caps, cpus) { _cpuHold = caps.MaxCpuPct is null ? CpuHold.None : limitsCpu ? CpuHold.Unheld : CpuHold.Sampled, _memHighBytes = memHighMb is { } hm ? hm * 1024 * 1024 : null, _bookedMb = bookedMb };
        var cores = limitsCpu ? caps.MaxCpuPct!.Value / 100.0 * Host.MachineCpus : (double?)null;
        // a share at or above the whole machine is held by the machine itself
        if (cores >= Host.MachineCpus) { confinement._cpuHold = CpuHold.Machine; cores = null; }

        if (OperatingSystem.IsLinux()) confinement.PlaceLinux(record, cores);
        else if (OperatingSystem.IsWindows())
        {
            confinement._cpuQuotaCores = cores;
            confinement.CreateJob();
        }
        else if (cores is not null)
            confinement.SayUnheld("macOS offers an unprivileged process no CPU quota for a process tree");

        if (confinement._cpuHold is CpuHold.Scope or CpuHold.Cgroup or CpuHold.Enclosing or CpuHold.Job)
        {
            record.CpuLimitCores = Math.Round(confinement._cpuHold == CpuHold.Enclosing
                ? confinement._enclosingCpus!.Value : confinement._cpuQuotaCores!.Value, 2);
            record.CpuLimitedBy = confinement._cpuHold.ToString().ToLowerInvariant();
        }
        return confinement;
    }

    /// <summary>
    /// Whether this platform can hold a run's tree to a CPU quota at all (a systemd scope or delegated cgroup on Linux, a Job Object on
    /// Windows). Where it cannot (macOS), no run is admitted at fewer cores than predicted: nothing would hold it to them.
    /// </summary>
    internal static bool CanHoldCpuQuota => OperatingSystem.IsLinux() || OperatingSystem.IsWindows();

    /// <summary>
    /// Widens the CPU quota this run's own scope, leaf or job holds it to, to <paramref name="cores"/>, never past an enclosing cgroup's or
    /// the run's own <paramref name="ownCeiling"/> (its max-cpu): a capped run's grant raised because it blocks a waiter (design §5 I5).
    /// A quota only ever widens. Returns the cores now held, or null when nothing changed: no quota of its own, not wider, or the
    /// scope, file or job refused it, in which case the run goes on at its grant and is only slower than its booking says.
    /// </summary>
    internal double? RaiseCpuQuota(double cores, double? ownCeiling = null)
    {
        if (_cpuHold is not (CpuHold.Scope or CpuHold.Cgroup or CpuHold.Job) || _cpuQuotaCores is not { } held) return null;
        if (_enclosingCpus is { } outer) cores = Math.Min(cores, outer);
        if (ownCeiling is { } own) cores = Math.Min(cores, own);
        if (cores <= held + 1e-9) return null;
        if (!SetQuota(cores)) return null;
        _cpuQuotaCores = cores;
        if (_scope is not null) _scopeQuotaCores = cores;
        return cores;
    }

    /// <summary>What a run in a hold is held to while cores are short (<see cref="HoldCores"/>), or null when it is not one, or has no scope to hold.</summary>
    internal double? HoldLimitCores { get; private set; }

    /// <summary>
    /// Holds the run to <see cref="HoldLimitCores"/>, or lets it go to what the cgroup it left allowed. False when the scope or file refused
    /// it: the run goes on as it was.
    /// </summary>
    internal bool HoldTo(bool held)
    {
        if (HoldLimitCores is not { } cores || !SetQuota(held ? cores : _scopeQuotaCores ?? Host.MachineCpus)) return false;
        (_cpuHold, _cpuQuotaCores) = held ? (_scope is not null ? CpuHold.Scope : CpuHold.Cgroup, cores) : (CpuHold.None, (double?)null);
        if (_leaf is not null) _cpuStatDir = _leaf;
        _cpuStatBase ??= new CpuStat(0, 0);
        return true;
    }

    /// <summary>Writes the quota of this run's own scope, leaf or job; the whole machine is no quota.</summary>
    bool SetQuota(double cores)
    {
        var whole = cores >= Host.MachineCpus;
        var ok = false;
        if (_scope is not null)
            ok = Systemctl("set-property", "--runtime", _scope,
                whole ? "CPUQuota=" : string.Create(CultureInfo.InvariantCulture, $"CPUQuota={ScopeQuotaPercent(cores)}%")) is not null;
        else if (_leaf is not null)
            try
            {
                File.WriteAllText(Path.Combine(_leaf, "cpu.max"),
                    whole ? $"max {CpuPeriodMicros}" : string.Create(CultureInfo.InvariantCulture, $"{QuotaMicros(cores)} {CpuPeriodMicros}"));
                ok = true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        else if (OperatingSystem.IsWindows()) ok = RaiseJobCpuRate(cores);
        return ok;
    }

    /// <summary>
    /// <paramref name="caps"/> with the CPU quota a capped admission was granted (<see cref="RunRecord.CappedFromCores"/>): max-cpu at
    /// <see cref="RunRecord.AdmittedCores"/> of the machine's <paramref name="machineCpus"/>, held, never culled. A tighter max-cpu of the
    /// run's own stands, and so does one it asked to be killed on; an uncapped run's caps are returned as they are.
    /// </summary>
    internal static Caps WithAdmissionCap(Caps caps, RunRecord record, int machineCpus)
    {
        if (record.CappedFromCores is null || record.AdmittedCores is not > 0 || machineCpus <= 0 || caps.KillsOnCpu()) return caps;
        var pct = Math.Round(record.AdmittedCores.Value / machineCpus * 100.0, 4);
        if (pct >= 100 || caps.MaxCpuPct is { } own && own <= pct) return caps;
        return caps with { MaxCpuPct = pct, MaxCpuAction = "limit" };
    }

    double? _enclosingCpus;
    /// <summary>The soft memory.high the run's scope carries (the machine's limits), or null.</summary>
    long? _memHighBytes;
    /// <summary>The booking the machine's limits were derived from (MB), or null.</summary>
    long? _bookedMb;

    /// <summary>
    /// Linux: where the run's tree goes. limit-mem and max-cpu share one scope or one leaf. A run
    /// already held to max-cpu or less by a cgroup it is inside stays there for CPU. A run that does
    /// make a scope or leaf leaves the cgroup it is in, so the new one carries every CPU quota and
    /// memory ceiling it would leave behind — a nested run is never less bounded than its outer one.
    /// </summary>
    /// <param name="forHold">A scope of its own even with no limit yet: <see cref="HoldTo"/> sets one while cores are short.</param>
    void PlaceLinux(RunRecord record, double? cores, bool forHold = false)
    {
        var memMb = _caps.LimitMemMb;
        var inParentMemScope = Environment.GetEnvironmentVariable(MemScopeEnvVar) is { Length: > 0 } parentScope ? parentScope : null;
        if (memMb is { } mb && inParentMemScope is not null)
        {
            Console.Error.WriteLine(
                $"tman: nested run stays in its parent's memory scope {inParentMemScope}; " +
                $"its own limit-mem {Canon.Mem(mb)} is not applied separately");
            memMb = null;
        }
        // in a scope that bounds its memory it stays, and so does a run in a hold: the scope is its outer run's to hold
        if (forHold && inParentMemScope is not null) { HoldLimitCores = null; return; }
        if (memMb is null && cores is null && !forHold) return;

        var enclosing = ReadEnclosing();
        if (forHold && enclosing.Cpus <= HoldLimitCores) { HoldLimitCores = null; return; }
        if (cores is { } c && enclosing.Cpus is { } outer && outer <= c)
        {
            _cpuHold = CpuHold.Enclosing;
            _enclosingCpus = outer;
            _cpuStatDir = enclosing.CpuDir;
            _cpuStatBase = ReadCpuStat(enclosing.CpuDir!);
            cores = null;
        }
        else if (cores is not null && inParentMemScope is not null)
        {
            // leaving the parent's scope would take the tree out from under its memory limit
            SayUnheld($"it is tighter than the scope this nested run is in ({inParentMemScope}), which it may not leave, " +
                      "and a scope cannot be made inside another");
            cores = null;
        }
        if (memMb is null && cores is null && !forHold) return;

        var name = $"tman-{record.Id}";
        // the CPU this scope carries is its own quota, else the one it leaves, which it must not escape
        var quota = cores ?? enclosing.Cpus;
        var memBytes = Min(memMb * 1024 * 1024, enclosing.MemBytes);
        if (Config.MemCgroup() is { } root)
        {
            var own = OwnCgroupDir();
            var cpuRefusal = MemCgroupRefusal(root, own, "cpu");
            if (forHold && cpuRefusal is not null) { HoldLimitCores = null; return; }
            if (cores is not null && cpuRefusal is not null)
            {
                SayUnheld(cpuRefusal);
                cores = null;
                if (memMb is null) return;
            }
            // a leaf can carry only what its root's controllers offer; limit-mem's own ceiling was
            // checked before the run queued, a carried one is dropped where it cannot be set
            if (cpuRefusal is not null) quota = null;
            if (memMb is null && MemCgroupRefusal(root, own) is not null) memBytes = null;
            _leaf = MakeLeaf(root, name, memBytes, quota);
            _memMaxBytes = memBytes;
            if (cores is not null) (_cpuHold, _cpuQuotaCores, _cpuStatDir) = (CpuHold.Cgroup, cores, _leaf);
        }
        else
        {
            if (forHold && SystemdScopeRefusal("cpu") is not null) { HoldLimitCores = null; return; }
            if (cores is not null && SystemdScopeRefusal("cpu") is { } why)
            {
                SayUnheld(why);
                cores = null;
                quota = enclosing.Cpus;
                if (memMb is null) return;
            }
            _scope = name + ".scope";
            _memMaxBytes = memBytes;
            _scopeQuotaCores = quota;
            if (cores is not null) (_cpuHold, _cpuQuotaCores) = (CpuHold.Scope, cores);
        }
        _ownsMemLimit = memMb is not null;
        // the run's own cgroup is new: everything it counts is this run's
        if (_cpuHold is CpuHold.Scope or CpuHold.Cgroup) _cpuStatBase = new CpuStat(0, 0);
    }

    /// <summary>
    /// Says, once, that this run's max-cpu limit cannot be held here and why, and that the run goes on without it. A limit is never
    /// culled on (<see cref="CpuHold.Unheld"/>); <c>max-cpu-action kill</c> is how to ask for a cull.
    /// </summary>
    internal void SayUnheld(string why)
    {
        _cpuHold = CpuHold.Unheld;
        if (_saidUnheld) return;
        _saidUnheld = true;
        Console.Error.WriteLine(
            $"tman: max-cpu {_caps.MaxCpuPct:0.##}% cannot be held here ({why}); the run goes on without it " +
            "(--max-cpu-action kill culls a tree that stays above it instead)");
    }

    bool _saidUnheld;

    /// <summary>The CPU quota the run's scope carries, own or from the cgroup it leaves; cores.</summary>
    double? _scopeQuotaCores;
    /// <summary>The scope or leaf's memory ceiling is the run's own limit-mem, not only one carried from outside.</summary>
    bool _ownsMemLimit;

    static long? Min(long? a, long? b) => a is null ? b : b is null ? a : Math.Min(a.Value, b.Value);

    /// <summary>
    /// Why this machine cannot enforce <paramref name="caps"/>' limits, or null when it can (or
    /// they set none). Read before a run queues, so a run that can never start does not wait for a
    /// slot first, and again when it starts.
    /// </summary>
    public static string? Refusal(Caps caps)
    {
        if (caps.LimitCpus is null && caps.LimitMemMb is null) return null;
        if (OperatingSystem.IsMacOS())
            return "limit-cpus and limit-mem cannot be enforced on macOS, which offers an unprivileged " +
                   "process neither CPU affinity nor a memory ceiling for a process tree; " +
                   "max-mem culls on samples instead, and max-cpu goes on without a quota (max-cpu-action kill culls on samples)";
        if (!OperatingSystem.IsLinux() || caps.LimitMemMb is null) return null;
        // a nested run makes no cgroup (see MemScopeEnvVar), so needs nothing to make one with
        if (Environment.GetEnvironmentVariable(MemScopeEnvVar) is { Length: > 0 }) return null;
        return Config.MemCgroup() is { } root
            ? MemCgroupRefusal(root, OwnCgroupDir())
            : SystemdScopeRefusal();
    }

    /// <summary>What stops a systemd user scope being made for limit-mem on this machine, or null.</summary>
    internal static string? SystemdScopeRefusal(string controller = "memory") =>
        LinuxScopeRefusal(Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR"), getuid(), FindOnPath("systemd-run"), controller);

    /// <summary>
    /// What stops tman making a run's cgroup inside the configured <paramref name="root"/>, given
    /// that tman itself runs in <paramref name="ownCgroup"/>. Besides the directory being there,
    /// carrying the memory controller and being tman's to write, the kernel moves a process between
    /// cgroups only for a writer of cgroup.procs in the nearest cgroup holding both — so a root
    /// delegated to this user is still no use to a tman running outside it, as from a login session
    /// or WSL's /non-systemd, where that nearest cgroup is the machine's own.
    /// </summary>
    internal static string? MemCgroupRefusal(string root, string ownCgroup, string controller = "memory")
    {
        var cap = controller == "cpu" ? "max-cpu" : "limit-mem";
        var needs = $"{cap} makes its cgroups in {root}, from the machine config {Config.MachineConfigPath}";
        if (!Directory.Exists(root)) return $"{needs}, and it does not exist";
        string controllers;
        try { controllers = File.ReadAllText(Path.Combine(root, "cgroup.controllers")); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return $"{needs}, and it is not a cgroup v2 directory ({e.Message})";
        }
        if (!controllers.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Contains(controller))
            return $"{needs}, and the {controller} controller is not enabled for it — enable it in its parent's cgroup.subtree_control";
        foreach (var file in new[] { root, Path.Combine(root, "cgroup.subtree_control") })
            if (!Writable(file)) return $"{needs}, and {file} is not writable by this user";
        var ancestor = NearestCommonDir(root, ownCgroup);
        var procs = Path.Combine(ancestor, "cgroup.procs");
        return Writable(procs)
            ? null
            : $"{needs}, and tman runs in {ownCgroup}: moving a process from there into {root} needs " +
              $"write access to {procs}. Run tman inside the delegated cgroup's subtree, as from a container's own cgroup";
    }

    /// <summary>The deepest directory that contains both paths.</summary>
    internal static string NearestCommonDir(string a, string b)
    {
        var x = a.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var y = b.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var shared = x.Zip(y).TakeWhile(p => p.First == p.Second).Count();
        return "/" + string.Join('/', x.Take(shared));
    }

    /// <summary>tman's own cgroup directory, from /proc/self/cgroup's v2 line.</summary>
    static string OwnCgroupDir() =>
        "/sys/fs/cgroup" + File.ReadLines("/proc/self/cgroup").First(l => l.StartsWith("0::"))[3..].TrimEnd('/');

    static bool Writable(string path) => access(path, WriteOk) == 0;

    /// <summary>
    /// The run's cgroup in <paramref name="root"/>: memory.max at <paramref name="memBytes"/> with no
    /// swap to spill into and memory.oom.group so the kernel's OOM kill takes the whole tree, and
    /// cpu.max at <paramref name="cpuCores"/>; either may be absent. The root's subtree_control is
    /// given each controller it lacks — the root being delegated to this user is what the machine
    /// config says, and a leaf without the controller has no file to set. A cgroup half made is
    /// removed before the error that says why.
    /// </summary>
    static string MakeLeaf(string root, string name, long? memBytes, double? cpuCores)
    {
        var leaf = Path.Combine(root, name);
        try
        {
            var subtree = Path.Combine(root, "cgroup.subtree_control");
            var enabled = File.ReadAllText(subtree).Split(' ', StringSplitOptions.TrimEntries);
            if (memBytes is not null && !enabled.Contains("memory")) File.WriteAllText(subtree, "+memory");
            if (cpuCores is not null && !enabled.Contains("cpu")) File.WriteAllText(subtree, "+cpu");
            Directory.CreateDirectory(leaf);
            if (memBytes is { } bytes)
            {
                File.WriteAllText(Path.Combine(leaf, "memory.max"), bytes.ToString(CultureInfo.InvariantCulture));
                // a ceiling the tree can swap past is not a ceiling on what it takes from the machine
                File.WriteAllText(Path.Combine(leaf, "memory.swap.max"), "0");
                File.WriteAllText(Path.Combine(leaf, "memory.oom.group"), "1");
            }
            if (cpuCores is { } cores)
                File.WriteAllText(Path.Combine(leaf, "cpu.max"),
                    string.Create(CultureInfo.InvariantCulture, $"{QuotaMicros(cores)} {CpuPeriodMicros}"));
            return leaf;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            RemoveMemLeaf(leaf);
            throw new FormatException($"cannot make the run's cgroup {leaf}: {e.Message}");
        }
    }

    /// <summary>
    /// Removes the run's cgroup, ending first anything the run left in it. The run is over when its
    /// root is, and a leftover inside the cgroup is the run's by construction — as the scope's would
    /// be, which systemd ends with it.
    /// </summary>
    /// <returns>Whether it is gone.</returns>
    static bool RemoveMemLeaf(string leaf)
    {
        if (!Directory.Exists(leaf)) return true;
        var deadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 2;
        while (true)
        {
            try { Directory.Delete(leaf); return true; }
            catch (IOException) when (Stopwatch.GetTimestamp() < deadline)
            {
                try { File.WriteAllText(Path.Combine(leaf, "cgroup.kill"), "1"); }
                catch (IOException) { }
                Thread.Sleep(20);
            }
            catch (IOException e)
            {
                Runner.Say($"tman: cannot remove the run's cgroup {leaf}: {e.Message}");
                return false;
            }
        }
    }

    /// <summary>
    /// What stops a memory scope being made, read from the three things one needs: systemd-run,
    /// a running user manager to ask, and the memory controller delegated to it. Every one is the
    /// difference between a run that is limited and one whose `systemd-run` fails with exit 1 —
    /// which would read as the run's own failure.
    /// </summary>
    internal static string? LinuxMemScopeRefusal(string? runtimeDir, uint uid, string? systemdRun) =>
        LinuxScopeRefusal(runtimeDir, uid, systemdRun, "memory");

    /// <summary>
    /// <see cref="LinuxMemScopeRefusal"/> for either controller a scope is made for: <c>memory</c>
    /// (limit-mem) or <c>cpu</c> (max-cpu).
    /// </summary>
    internal static string? LinuxScopeRefusal(string? runtimeDir, uint uid, string? systemdRun, string controller)
    {
        var needs = $"{(controller == "cpu" ? "max-cpu" : "limit-mem")} on Linux runs the command in a systemd user scope";
        if (systemdRun is null) return $"{needs}, and systemd-run is not on PATH";
        if (runtimeDir is not { Length: > 0 } || !File.Exists(Path.Combine(runtimeDir, "systemd", "private")))
            return $"{needs}, and no systemd user manager is running for this user " +
                   "(no $XDG_RUNTIME_DIR/systemd/private; `loginctl enable-linger` starts one)";
        var controllers = $"/sys/fs/cgroup/user.slice/user-{uid}.slice/user@{uid}.service/cgroup.subtree_control";
        string delegated;
        try { delegated = File.ReadAllText(controllers); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return $"{needs}, and {controllers} cannot be read ({e.Message}); is this cgroup v2?";
        }
        return delegated.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Contains(controller)
            ? null
            : $"{needs}, and the {controller} controller is not delegated to it ({controllers} has \"{delegated.Trim()}\")";
    }

    /// <summary>
    /// <paramref name="count"/> of the <paramref name="allowed"/> CPUs, preferring those the fewest
    /// live runs already hold: two runs of limit-cpus 4 on sixteen CPUs get eight between them, not
    /// the same four. Ties go to the lower CPU. A count at or above what is allowed is every allowed
    /// CPU — the ceiling holds already, and asking for more than exists is not an error.
    /// </summary>
    internal static int[] ChooseCpus(IReadOnlyList<int> allowed, int count, IEnumerable<int[]> claimed)
    {
        if (count >= allowed.Count) return [.. allowed];
        var load = allowed.ToDictionary(cpu => cpu, _ => 0);
        foreach (var cpus in claimed)
            foreach (var cpu in cpus)
                if (load.ContainsKey(cpu)) load[cpu]++;
        return [.. allowed.OrderBy(cpu => load[cpu]).ThenBy(cpu => cpu).Take(count).Order()];
    }

    /// <summary>The CPUs tman itself may run on — a nested run narrows its parent's set, never widens it.</summary>
    static int[] AllowedCpus()
    {
        if (OperatingSystem.IsWindows()) return AllowedCpusWindows();
        var mask = ThreadAffinity();
        var cpus = new List<int>();
        for (var i = 0; i < mask.Length * 64; i++)
            if ((mask[i / 64] & (1UL << (i % 64))) != 0) cpus.Add(i);
        return [.. cpus];
    }

    /// <summary>
    /// Starts <paramref name="psi"/> inside this confinement. On Linux the affinity is set on the
    /// calling thread and restored after: .NET forks from the thread that calls Process.Start, and a
    /// forked child inherits that thread's mask, so the child and everything it starts run on the
    /// chosen CPUs from the first instruction. Setting it on the child afterwards would let anything
    /// it forked in the meantime keep every CPU.
    /// </summary>
    public Process Start(ProcessStartInfo psi)
    {
        // The ceiling this run's memory is held to, for a wrapper that starts a scope of its own inside the run (a second scope is
        // a different cgroup: the work would leave this one's limit behind). It reads the number instead of computing it again.
        if (_memMaxBytes is { } ceilingBytes && !OperatingSystem.IsWindows())
        {
            psi.Environment[MemLimitEnvVar] = (ceilingBytes / (1024 * 1024)).ToString(CultureInfo.InvariantCulture);
            if (_bookedMb is { } booked) psi.Environment[MemBookedEnvVar] = booked.ToString(CultureInfo.InvariantCulture);
        }
        if (_cpuHold is CpuHold.Scope or CpuHold.Cgroup && _cpuQuotaCores is { } quota)
            psi.Environment[CpuLimitEnvVar] = quota.ToString("0.##", CultureInfo.InvariantCulture);
        if (_scope is not null) WrapInScope(psi, _scope, _memMaxBytes, _scopeQuotaCores, _ownsMemLimit, _memHighBytes);
        if (_leaf is not null) WrapInMemLeaf(psi, _leaf, _ownsMemLimit);
        if (OperatingSystem.IsWindows()) return StartInJob(psi);
        if (_cpus is null) return Process.Start(psi) ?? throw new InvalidOperationException("failed to start process");

        var saved = ThreadAffinity();
        SetThreadAffinity(MaskOf(_cpus));
        try { return Process.Start(psi) ?? throw new InvalidOperationException("failed to start process"); }
        finally { SetThreadAffinity(saved); }
    }

    /// <summary>
    /// Rewrites <paramref name="psi"/> to run its command through `systemd-run --scope`, which asks
    /// the user manager for the scope and then execs the command in place: the pid tman watches is
    /// the command's own. A scope with a memory ceiling is not collected on failure, so that after
    /// the run tman can still ask it whether it ended in an OOM kill — <see cref="Verdict"/> clears it
    /// once asked; a scope with only a CPU quota has nothing to ask and is collected.
    /// </summary>
    /// <param name="ownsMem">The ceiling is the run's own limit-mem, so a nested run stays inside it.</param>
    internal static void WrapInScope(ProcessStartInfo psi, string unit, long? memBytes, double? cpuCores, bool ownsMem, long? highBytes = null)
    {
        var command = psi.FileName;
        var args = psi.ArgumentList.ToArray();
        psi.FileName = FindOnPath("systemd-run") ?? throw new FormatException("systemd-run is not on PATH");
        psi.ArgumentList.Clear();
        var argv = new List<string>
        {
            "--user", "--scope", "--quiet", $"--unit={unit}",
            // systemd 259 expands a scope's command line as it does a unit's ExecStart, so a
            // command's `$$` arrived as "$" and its `${HOME}` as the user manager's value.
            // Since systemd 254; an older one refuses the flag before the command starts.
            "--expand-environment=no",
        };
        if (memBytes is { } bytes)
            argv.AddRange([
                "-p", $"MemoryMax={bytes}",
                .. highBytes is { } high ? (string[])["-p", $"MemoryHigh={high}"] : [],
                // a ceiling the tree can swap past is not a ceiling on what it takes from the machine
                "-p", "MemorySwapMax=0",
                // the default policy, DefaultOOMPolicy=stop, ends the tree too — but a host can
                // set it to continue, which would leave the rest of the tree running
                "-p", "OOMPolicy=kill"]);
        else argv.Add("--collect");
        if (cpuCores is { } cores)
            argv.AddRange(["-p", string.Create(CultureInfo.InvariantCulture, $"CPUQuota={ScopeQuotaPercent(cores)}%")]);
        argv.AddRange(["--", command]);
        foreach (var a in argv) psi.ArgumentList.Add(a);
        foreach (var a in args) psi.ArgumentList.Add(a);
        if (ownsMem) psi.Environment[MemScopeEnvVar] = unit;
    }

    /// <summary>
    /// Rewrites <paramref name="psi"/> to join <paramref name="leaf"/> before the command runs: a
    /// shell writes its own pid into the leaf's cgroup.procs and then execs the command, so the pid
    /// tman watches is the command's own, and nothing the command starts can start outside the leaf.
    /// Moving the child in after Process.Start would leave a window for that; moving tman in would
    /// put tman under the limit, where the OOM kill that ends the tree would end its record too. A
    /// write that fails fails the shell, loudly, before the command runs.
    /// </summary>
    internal static void WrapInMemLeaf(ProcessStartInfo psi, string leaf, bool ownsMem = true)
    {
        var command = psi.FileName;
        var args = psi.ArgumentList.ToArray();
        psi.FileName = "/bin/sh";
        psi.ArgumentList.Clear();
        foreach (var a in (string[])["-c", "echo $$ > \"$0\" && exec \"$@\"", Path.Combine(leaf, "cgroup.procs"), command])
            psi.ArgumentList.Add(a);
        foreach (var a in args) psi.ArgumentList.Add(a);
        if (ownsMem) psi.Environment[MemScopeEnvVar] = leaf;
    }

    /// <summary>
    /// A limit the tree crossed while running, once per tick: Windows reports the job memory limit
    /// through the job's completion port. On Linux the kernel acts on its own and there is nothing
    /// to report until the run is over.
    /// </summary>
    public string? Breach() => OperatingSystem.IsWindows() ? JobMemoryBreach() : null;

    /// <summary>
    /// After the root has exited: why a limit ended the run, or null when none did. On Linux the
    /// scope's Result says whether the kernel's OOM kill ended it; the root's own status is only a
    /// SIGKILL, which says nothing about who sent it.
    /// </summary>
    public string? Verdict()
    {
        if (OperatingSystem.IsWindows()) return JobMemoryBreach();
        if (_memMaxBytes is null) return null;
        if (_leaf is not null) return LeafOomKilled(_leaf) ? OomVerdict() : null;
        if (_scope is null) return null;
        var result = Systemctl("show", _scope, "-p", "Result", "--value");
        // a scope that ended cleanly is unloaded at once; one that failed stays until it is reset
        if (result is { Length: > 0 } && result != "success") Systemctl("reset-failed", _scope);
        // unknown leaves the child's own status standing — after an OOM kill that is 137, a failure,
        // so not knowing who killed it can cost the label but never turn into a pass
        if (result is null)
            Runner.Say(
                $"tman: cannot tell whether limit-mem ended the run: `systemctl --user show {_scope}` failed");
        return result == "oom-kill" ? OomVerdict() : null;
    }

    string OomVerdict() => _ownsMemLimit
        ? $"tree memory reached limit-mem {Canon.Mem(_caps.LimitMemMb!.Value)}; the kernel ended the tree"
        : $"tree memory reached {Canon.Mem(_memMaxBytes!.Value / (1024 * 1024))}, the memory.max of the cgroup the run left; the kernel ended the tree";

    /// <summary>Whether the kernel OOM-killed anything in the leaf, from its memory.events.</summary>
    static bool LeafOomKilled(string leaf)
    {
        var events = Path.Combine(leaf, "memory.events");
        try
        {
            foreach (var line in File.ReadLines(events))
                if (line.Split(' ') is ["oom_kill", var count] && count != "0") return true;
        }
        // as with the scope: not knowing leaves the child's own status, a SIGKILL's 137, standing
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Runner.Say($"tman: cannot tell whether limit-mem ended the run: {events}: {e.Message}");
        }
        return false;
    }

    /// <summary>
    /// Ends whatever a stopped command left in the run's own cgroup, and waits until that is gone. The run starts again under the same
    /// name, and systemd refuses a scope whose name is still loaded; a process that left the tree (setsid) keeps it so, and keeps its memory.
    /// Null when the run has no cgroup of its own; false when something still lives in it, or systemd could not be asked. After
    /// <see cref="Verdict"/>, which reads what the cgroup says.
    /// </summary>
    internal async Task<bool?> EndWhatIsLeft()
    {
        if (_leaf is not null) return RemoveMemLeaf(_leaf);
        if (_scope is null) return null;
        var since = Stopwatch.GetTimestamp();
        while (true)
        {
            var state = Systemctl("show", _scope, "-p", "LoadState", "-p", "ActiveState");
            if (state is not null && state.Contains("LoadState=not-found", StringComparison.Ordinal)) return true;
            if (Stopwatch.GetElapsedTime(since) >= ScopeEndTimeout) return false;
            if (state is not null && state.Contains("ActiveState=failed", StringComparison.Ordinal)) Systemctl("reset-failed", _scope);
            // not `stop`: it asks with SIGTERM first and waits up to 90 s
            else if (state is not null) Systemctl("kill", "--kill-whom=all", "--signal=SIGKILL", _scope);
            await Task.Delay(50);
        }
    }

    /// <summary>How long the processes of a stopped run get to be gone after SIGKILL.</summary>
    static readonly TimeSpan ScopeEndTimeout = TimeSpan.FromSeconds(10);

    /// <summary>systemctl --user's trimmed stdout, or null when it could not be asked.</summary>
    static string? Systemctl(params string[] args)
    {
        var psi = new ProcessStartInfo(FindOnPath("systemctl") ?? "systemctl")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        psi.ArgumentList.Add("--user");
        foreach (var a in args) psi.ArgumentList.Add(a);
        try
        {
            using var p = Process.Start(psi)!;
            var stdout = p.StandardOutput.ReadToEndAsync();
            if (!p.WaitForExit(SystemctlTimeout)) { p.Kill(); return null; }
            return p.ExitCode == 0 ? stdout.Result.Trim() : null;
        }
        catch (System.ComponentModel.Win32Exception) { return null; }
    }

    static string? FindOnPath(string program) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(dir => Path.Combine(dir, program))
            .FirstOrDefault(File.Exists);

    public void Dispose()
    {
        if (OperatingSystem.IsWindows()) CloseJob();
        if (_leaf is not null) RemoveMemLeaf(_leaf);
    }

    // 1024 CPUs, the kernel's CONFIG_NR_CPUS default; a mask smaller than the kernel's is EINVAL
    const int AffinityWords = 16;

    internal static ulong[] ThreadAffinity()
    {
        var mask = new ulong[AffinityWords];
        if (sched_getaffinity(0, AffinityWords * sizeof(ulong), mask) != 0)
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError(), "sched_getaffinity");
        return mask;
    }

    static void SetThreadAffinity(ulong[] mask)
    {
        if (sched_setaffinity(0, AffinityWords * sizeof(ulong), mask) != 0)
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError(), "sched_setaffinity");
    }

    static ulong[] MaskOf(int[] cpus)
    {
        var mask = new ulong[AffinityWords];
        foreach (var cpu in cpus) mask[cpu / 64] |= 1UL << (cpu % 64);
        return mask;
    }

    [DllImport("libc", SetLastError = true)]
    static extern int sched_getaffinity(int pid, nint cpusetsize, ulong[] mask);

    [DllImport("libc", SetLastError = true)]
    static extern int sched_setaffinity(int pid, nint cpusetsize, ulong[] mask);

    [DllImport("libc")]
    static extern uint getuid();

    const int WriteOk = 2;

    [DllImport("libc", SetLastError = true)]
    static extern int access(string path, int mode);
}
