using System.Diagnostics;
using System.Text.Json;

namespace Tman;

public static partial class Program
{
    internal static string Version
    {
        get
        {
            var v = System.Reflection.CustomAttributeExtensions
                .GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>(
                    System.Reflection.Assembly.GetExecutingAssembly())
                ?.InformationalVersion ?? "dev";
            var plus = v.IndexOf('+');
            return plus > 0 ? v[..plus] : v;
        }
    }

    public static async Task<int> Main(string[] argv)
    {
        try
        {
            // before the store is touched: help must neither create ~/.tman nor need it writable
            if (Help.Requested(argv) is { } topic) return PrintHelp(topic);
            Store.EnsureDirs();
            Arbiter.NoteOwnProgram();

            var cmd = argv[0];
            var rest = argv[1..];
            switch (cmd)
            {
                case "run": return await CmdRun(rest, null);
                case "list" or "ls": return CmdList(rest);
                case "kill": return CmdKill(rest);
                case "restart": return CmdRestart(rest);
                case "clean": return CmdClean(rest);
                case "storage": return CmdStorage(rest);
                case "status": return CmdStatus(rest);
                case "init": return CmdInit(rest);
                case "hook": return CmdHook(rest);
                case "probe": return CmdProbe(rest);
                case "hold": return await CmdHold(rest);
                case "queue": return CmdQueue(rest);
                case "predict": return CmdPredict(rest);
                case "prio": return CmdPrio(rest);
                case "start-now": return CmdStartNow(rest);
                case "release": return CmdRelease(rest);
                case "watch": return await CmdWatch(rest);
                case "swap": return Swap.Cmd(rest, Environment.ProcessPath);
                // started by a waiting run, never by a person: one admission pass for a queue's line
                case Arbiter.Command: return Arbiter.Cmd(rest);
                case "--version" or "-v": Console.WriteLine($"tman {Version}"); return 0;
                default:
                    {
                        var config = Config.Load();
                        if (config is not null && config.Aliases.TryGetValue(cmd, out var alias))
                            return await RunAlias(alias, config, rest);
                        Console.Error.WriteLine($"tman: unknown command or alias '{cmd}'");
                        Console.WriteLine(Help.Overview());
                        return Runner.ExitNotFound;
                    }
            }
        }
        catch (FormatException e)
        {
            Console.Error.WriteLine($"tman: {e.Message}");
            return Runner.ExitNotFound;
        }
        catch (KnownError e)
        {
            Console.Error.WriteLine($"tman: {e.Message}");
            foreach (var line in e.Instructions) Console.Error.WriteLine($"  {line}");
            return e.ExitCode;
        }
    }

    /// <summary>
    /// Retention for automatic pruning. A broken config must not stop housekeeping, so a config
    /// that fails to parse falls back to the built-in window rather than propagating, and so does a
    /// folder that is gone: what only reports works from there as from any folder without a config.
    /// </summary>
    static TimeSpan Retention()
    {
        try { return Config.EffectiveCaps(null, new Caps(), Config.Load()).Retain ?? Reaper.DefaultRetain; }
        catch (Exception e) when (e is FormatException or KnownError) { return Reaper.DefaultRetain; }
    }

    static async Task<int> RunAlias(AliasDef alias, TmanConfig config, string[] extraArgs)
    {
        Reaper.Sweep(Retention());
        var args = alias.Args.Concat(extraArgs).ToArray();
        var caps = Config.EffectiveCaps(alias, new Caps(), config);
        return await GatedRun(alias.Command, args, caps, alias.Name, alias.Name, replace: false,
            RunKey.ScopeDir(config), config.Dir, cwd: config.Dir,
            queue: alias.NoQueue ? null : Join(alias.Queue ?? config.DefaultQueue, null, alias.Exclusive, alias.Service),
            expectedCores: alias.ExpectedCores ?? config.ExpectedCores, expectedMemMb: alias.ExpectedMemMb ?? config.ExpectedMemMb,
            projectMemMb: alias.ExpectedMemMb ?? config.ExpectedMemMb, labels: Labels.ForNewRun(null), service: alias.Service, restart: alias.Restart, recycle: alias.Recycle);
    }

    static async Task<int> CmdRun(string[] argv, string? _)
    {
        Reaper.Sweep(Retention());

        string? name = null, aliasName = null, queueName = null, restart = null;
        bool replace = false, noQueue = false, exclusive = false, service = false, reserve = false;
        DateTime? lineSince = null;
        var cliCaps = new Caps();
        var cliRecycle = new RecycleRules();
        var cliLabels = new SortedDictionary<string, string>(StringComparer.Ordinal);
        double? cliCores = null;
        long? cliMemMb = null;
        int? cliSlots = null;
        var alsoRaw = new List<string>();
        var cmdArgs = new List<string>();
        var i = 0;
        var sawDashDash = false;

        for (; i < argv.Length; i++)
        {
            var a = argv[i];
            if (!sawDashDash && a == "--") { sawDashDash = true; continue; }
            if (!sawDashDash && a.StartsWith("--"))
            {
                string Next() => i + 1 < argv.Length ? argv[++i] : throw new FormatException($"flag {a} requires a value");
                switch (a)
                {
                    case "--name": name = Next(); break;
                    case "--alias": aliasName = Next(); break;
                    case "--replace": replace = true; break;
                    case "--queue": queueName = Next(); break;
                    case "--no-queue": noQueue = true; break;
                    case "--exclusive": exclusive = true; break;
                    case "--service": service = true; break;
                    case "--restart": restart = ServiceKeeper.ParseRule(Next(), a); break;
                    case "--reserve": reserve = true; break;
                    case "--line-since": lineSince = ParseLineSince(Next()); break;
                    case "--label": Labels.AddFlag(cliLabels, Next()); break;
                    // The run's expected cost, as an alias's `cores`/`mem` declare it: a floor under the
                    // bucket's measured history, for a command the queue has not measured yet.
                    case "--cores":
                        cliCores = double.TryParse(Next(), System.Globalization.NumberStyles.Float,
                            System.Globalization.CultureInfo.InvariantCulture, out var fc) && fc > 0
                            ? fc : throw new FormatException("--cores takes a number of cores above 0");
                        break;
                    case "--mem":
                        cliMemMb = Caps.ParseMemMb(Next()) is { } fm and > 0
                            ? fm : throw new FormatException("--mem takes a size above 0 (4096, 2g)");
                        break;
                    case "--slots": cliSlots = ParseSlotsFlag(Next()); break;
                    case "--also-queue": alsoRaw.Add(Next()); break;
                    case "--max-time" or "--stall" or "--max-mem" or "--max-cpu" or "--max-cpu-action" or "--max-parallel" or "--limit-cpus"
                        or "--limit-mem" or "--stop-grace" or "--queue-timeout":
                        cliCaps = Caps.With(cliCaps, a[2..], Next(), a);
                        break;
                    case var f when RecycleRules.Keys.Contains(f[2..]):
                        cliRecycle = RecycleRules.With(cliRecycle, a[2..], Next(), a);
                        break;
                    default: throw new FormatException($"unknown flag {a}");
                }
                continue;
            }
            cmdArgs.Add(a);
        }
        if (noQueue && queueName is not null)
            throw new FormatException("--queue and --no-queue cannot both be given");
        if (noQueue && exclusive)
            throw new FormatException("--exclusive needs a queue; --no-queue and --exclusive cannot both be given");
        if (service && noQueue)
            throw new FormatException("--service books its cost in a queue; --no-queue and --service cannot both be given");
        if (service && exclusive)
            throw new FormatException("a run that never ends cannot hold the queue alone; --service and --exclusive cannot both be given");
        if (noQueue && cliSlots is not null)
            throw new FormatException("--slots is a queue's count; --no-queue and --slots cannot both be given");
        if (noQueue && reserve)
            throw new FormatException("--reserve drains a queue for the run; --no-queue and --reserve cannot both be given");
        if (noQueue && lineSince is not null)
            throw new FormatException("--line-since is a place in a queue's line; --no-queue and --line-since cannot both be given");
        if (noQueue && alsoRaw.Count > 0)
            throw new FormatException("--also-queue books a slot beside the run's own queue; --no-queue and --also-queue cannot both be given");
        // read before anything waits or is replaced: a scope tman cannot read refuses the run whole
        var labels = Labels.ForNewRun(cliLabels);

        if (aliasName is not null)
        {
            var config = Config.Load()
                ?? throw new FormatException("no .tman.kdl found (run 'tman init')");
            if (!config.Aliases.TryGetValue(aliasName, out var alias))
                throw new FormatException($"alias '{aliasName}' not defined in {config.FilePath}");
            var args = alias.Args.Concat(cmdArgs).ToArray();
            var caps = Config.EffectiveCaps(alias, cliCaps, config);
            // a queue named on the command line overrides the alias's own opt-out; otherwise the
            // alias's no-queue stands, alongside the CLI --no-queue
            var aliasNoQueue = alias.NoQueue && queueName is null;
            // --exclusive is a claim on a queue's shared limit, so it cannot be silently dropped
            // onto an alias that opted out of every queue: refuse it and name both settings
            if (aliasNoQueue && (alias.Exclusive || exclusive))
                throw new FormatException(
                    $"alias '{aliasName}' sets no-queue, so --exclusive cannot be given: " +
                    "no-queue and exclusive cannot both be given");
            if ((alias.Service || service) && (alias.Exclusive || exclusive))
                throw new FormatException(
                    $"alias '{aliasName}' with --service or --exclusive: a run that never ends cannot hold the queue alone; " +
                    "service and exclusive cannot both be given");
            return await GatedRun(
                alias.Command, args, caps, name ?? alias.Name, alias.Name, replace,
                RunKey.ScopeDir(config), config.Dir, cwd: config.Dir,
                queue: noQueue || aliasNoQueue ? null : Join(queueName ?? alias.Queue ?? config.DefaultQueue,
                    cliCaps.QueueTimeout, alias.Exclusive || exclusive, alias.Service || service, cliSlots, reserve, alsoRaw, lineSince),
                expectedCores: cliCores ?? alias.ExpectedCores ?? config.ExpectedCores,
                expectedMemMb: cliMemMb ?? alias.ExpectedMemMb ?? config.ExpectedMemMb,
                projectMemMb: alias.ExpectedMemMb ?? config.ExpectedMemMb, labels: labels, service: alias.Service || service,
                restart: Rule(restart ?? alias.Restart, alias.Service || service),
                recycle: cliRecycle.Over(alias.Recycle).Checked(alias.Service || service));
        }

        if (cmdArgs.Count == 0) throw new FormatException("run requires a command");
        {
            var config = Config.Load();
            var caps = Config.EffectiveCaps(null, cliCaps, config);
            return await GatedRun(
                cmdArgs[0], cmdArgs[1..].ToArray(), caps, name, null, replace,
                RunKey.ScopeDir(config), config?.Dir,
                queue: noQueue ? null : Join(queueName ?? config?.DefaultQueue, cliCaps.QueueTimeout, exclusive, service, cliSlots, reserve, alsoRaw, lineSince),
                expectedCores: cliCores ?? config?.ExpectedCores, expectedMemMb: cliMemMb ?? config?.ExpectedMemMb,
                projectMemMb: config?.ExpectedMemMb, labels: labels, service: service, restart: Rule(restart, service),
                recycle: cliRecycle.Checked(service));
        }
    }

    static string Rule(string? restart, bool service) =>
        restart is null or ServiceKeeper.Never || service ? restart ?? ServiceKeeper.Never
            : throw new FormatException("--restart needs --service: only a run that is meant to stay up is started again");

    /// <summary>
    /// What queue a run joins. A name is resolved against the machine config: a machine that declares
    /// a "default" queue makes every run whose alias, defaults and `--queue` name no other join it,
    /// which is what gives parallel worktrees one shared limit instead of a per-directory
    /// `max-parallel`. There are two opt-outs: `--no-queue`, and an alias's `no-queue true`, which the
    /// alias and `tman run --alias` doors cannot pass a flag for; both join nothing.
    /// </summary>
    /// <param name="cliQueueTimeout">
    /// `--queue-timeout` overrides the queue's own: a project's `queue-timeout` sizes its bucket's
    /// wait, and is no judge of a line shared across projects.
    /// </param>
    internal static QueueJoin? Join(string? name, TimeSpan? cliQueueTimeout, bool exclusive, bool service = false, int? slots = null,
        bool reserve = false, IReadOnlyList<string>? alsoRaw = null, DateTime? lineSince = null)
    {
        // an exclusive run names its own queue, or joins the machine's "default": exclusivity is a
        // claim on the shared limit, and a run that holds a queue only if it happens to name one
        // would run beside everything on a machine that declared the default for it
        var resolved = name ?? Config.MachineDefaultQueue();
        if (resolved is null)
        {
            if (exclusive)
                throw new FormatException(
                    "an exclusive run needs a queue: name one with --queue, or declare the machine's \"default\" queue in " + Config.MachineConfigPath);
            if (reserve)
                throw new FormatException(
                    "--reserve needs a queue to drain: name one with --queue, or declare the machine's \"default\" queue in " + Config.MachineConfigPath);
            if (lineSince is not null)
                throw new FormatException(
                    "--line-since needs a queue to stand in: name one with --queue, or declare the machine's \"default\" queue in " + Config.MachineConfigPath);
            return null;
        }
        // after 5 minutes an exclusive run stops waiting for the queue to empty, because this machine did not manage it: time spent elsewhere says nothing of that
        if (exclusive && lineSince is not null)
            throw new FormatException("an exclusive run waits for this queue to empty, whatever it waited for elsewhere; --line-since and --exclusive cannot both be given");
        var queue = Config.Queue(resolved);
        if (cliQueueTimeout is { } timeout) queue = queue with { Timeout = timeout };
        return new QueueJoin(queue, exclusive, service, slots ?? queue.DefaultSlots, reserve, AlsoQueues(queue.Name, alsoRaw), lineSince);
    }

    /// <summary>`--line-since`: a time with its zone. One without could be meant in the caller's zone or this machine's, hours apart.</summary>
    internal static DateTime ParseLineSince(string text) =>
        DateTime.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var at)
        && at.Kind != DateTimeKind.Unspecified
            ? at.ToUniversalTime()
            : throw new FormatException($"--line-since takes a time with its zone, as in 2026-12-28T19:05:00Z, not \"{text}\"");

    /// <summary>The most queues a run may book beside its own: a handful, so that taking their gates stays a short step.</summary>
    internal const int MaxAlsoQueues = 4;

    /// <summary>
    /// `--also-queue name[=slots]`, repeatable: the other queues a run books a slot in for as long as it runs, taken with its own queue's
    /// booking or not at all. Each must be declared by the machine, count slots (`slots N`), and differ from the run's own queue.
    /// </summary>
    internal static IReadOnlyList<AlsoQueue>? AlsoQueues(string own, IReadOnlyList<string>? raw)
    {
        if (raw is not { Count: > 0 }) return null;
        if (raw.Count > MaxAlsoQueues) throw new FormatException($"--also-queue is given at most {MaxAlsoQueues} times");
        var declared = Config.MachineQueues();
        var result = new List<AlsoQueue>();
        foreach (var item in raw)
        {
            var at = item.IndexOf('=');
            var name = at < 0 ? item : item[..at];
            var slots = 1;
            if (at >= 0 && !(int.TryParse(item[(at + 1)..], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out slots) && slots > 0))
                throw new FormatException($"bad --also-queue \"{item}\": expected a queue name or name=slots, as in --also-queue pg=1");
            if (name.Length == 0 || name.Contains('+') || name.Contains(',')) throw new FormatException($"bad --also-queue \"{item}\": expected a queue name");
            if (name == own) throw new FormatException($"--also-queue {name} is the run's own queue: name another");
            if (result.Any(a => a.Name == name)) throw new FormatException($"--also-queue {name} is given twice");
            var queue = declared.FirstOrDefault(q => q.Name == name)
                ?? throw new FormatException($"--also-queue {name}: the machine declares no queue of that name ({Config.MachineConfigPath})");
            if (queue.Slots is null)
                throw new FormatException($"--also-queue {name}: the queue does not count slots; declare `slots N` in it (as in queue \"{name}\" {{ slots 2 }})");
            result.Add(new AlsoQueue { Name = name, Slots = slots });
        }
        return result;
    }

    /// <summary>`--slots N`: a whole count, 0 for a booking that takes none.</summary>
    static int ParseSlotsFlag(string raw) =>
        int.TryParse(raw, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n)
            ? n : throw new FormatException($"bad --slots \"{raw}\": expected a whole count, as in --slots 1");

    /// <param name="logDir">
    /// The .tman.kdl directory, or null when no config governs the run. Null means no run log: an
    /// unconfigured `tman run` happens in whatever directory the caller is standing in, and
    /// scattering .tman/ dirs through arbitrary cwds — $HOME included, where it would land beside
    /// tman's own store — is not something a supervisor should do uninvited.
    /// </param>
    /// <param name="cwd">
    /// Where the child runs. An alias runs in its .tman.kdl directory, because its args are written
    /// relative to that file and mean nothing from a subdirectory; a bare `tman run -- cmd` keeps
    /// the caller's directory (null), since the user is standing where they mean to run.
    /// </param>
    const string ReplacedReason = "replaced by newer run";

    /// <summary>A queue a run joins, with the exclusivity it brings, or as a service that never ends.</summary>
    public sealed record QueueJoin(NamedQueue Queue, bool Exclusive, bool Service = false, int Slots = 0, bool Reserve = false, IReadOnlyList<AlsoQueue>? Also = null,
        DateTime? LineSince = null);

    /// <param name="queue">The queue this run joins after its bucket admits it, or null.</param>
    internal static async Task<int> GatedRun(
        string command, string[] args, Caps caps, string? name, string? alias, bool replace,
        string scopeDir, string? logDir = null, string? cwd = null, QueueJoin? queue = null,
        double? expectedCores = null, long? expectedMemMb = null, long? projectMemMb = null, SortedDictionary<string, string>? labels = null,
        bool service = false, string restart = ServiceKeeper.Never, RecycleRules? recycle = null)
    {
        if (service) caps = caps with { StopGrace = caps.StopGrace ?? PoliteStop.DefaultGrace };
        // a supervised process that re-enters tman is one logical run, not a second claim on a slot, when its parent is a
        // live run that books cost (Nesting): a made-up, ended or slots-only parent covers nothing, and the run books as its own
        var parentId = Environment.GetEnvironmentVariable(Runner.ParentIdEnvVar);
        // the memory scope counts only when this process is in it: the variable alone is a string any caller can set
        var memScope = Nesting.ProvenScope(Environment.GetEnvironmentVariable(Confinement.MemScopeEnvVar), Nesting.OwnCgroup(), out Nesting.ScopeMiss);
        var nesting = Nesting.Decide(parentId, Nesting.LoadLive, memScope, Nesting.LoadPeer);
        var provenWithin = nesting.Nested ? null : Nesting.ProvenOuter();
        if (Nesting.Note(nesting, parentId) is { } nestNote) Console.Error.WriteLine(nestNote);
        var notNested = Nesting.WhyNotNested(nesting, parentId);
        // the parent joined no queue, and no scope of its holds this run: it stays that run's work (TMAN_RUN_ID), under its own limits
        if (nesting.Nested && !nesting.Bounded) Environment.SetEnvironmentVariable(Confinement.MemScopeEnvVar, null);
        if (!nesting.Nested)
        {
            // un-nested for everything downstream (the record's ParentId, the watcher, the memory scope): this run is its own. The
            // scope goes whether or not a parent was named: Confinement drops limit-mem (the run-ceiling's too) for a run it thinks
            // is inside one, and a run that books as its own is held by its own
            Environment.SetEnvironmentVariable(Runner.ParentIdEnvVar, null);
            Environment.SetEnvironmentVariable(Confinement.MemScopeEnvVar, null);
        }
        var nested = nesting.Nested;
        // or the work of a hold that is already admitted for it: same task, step and run labels (see Admission.HoldOfSameWork). Only
        // when TMAN_RUN_ID named no parent: labels are I1's fallback, and a parent the id names is the one the run is part of
        var sameWork = !nested && nesting.Parent is null && queue is not null ? Admission.HoldOfSameWork(queue.Queue.Name, labels, Store.LoadLive()) : null;
        if (sameWork is { } slotsOnly && nesting.Parent is null && (slotsOnly.AdmittedCores ?? 0) <= 0 && (slotsOnly.AdmittedMemMb ?? 0) <= 0)
        {
            // a hold that books only a slot pays for no cores or memory: its same work books its own, as it would under the hold's
            // TMAN_RUN_ID (Nesting.Kind.UnderSlotsHold), skipping only the slots the hold holds
            var slotsHeld = Nesting.HeldAlong(slotsOnly.Id, Nesting.LoadLive, Nesting.LoadPeer, out var complete);
            nesting = new Nesting.Verdict(Nesting.Kind.UnderSlotsHold, slotsOnly) { Held = slotsHeld, HeldComplete = complete };
            sameWork = null;
        }
        var booked = nested || sameWork is not null;
        // the machine's ceiling, before anything waits: a run it lowers queues as the run it will be.
        // A run nested under a booking or in its parent's scope is bounded already, at the top; one whose parent joined no queue is not
        string? ceilingApplied = null, ceilingAdvice = null;
        if (!nesting.Bounded && Config.MachineRunCeiling() is { } ceiling)
        {
            if (ceiling.Overridden())
            {
                Console.Error.WriteLine(
                    $"tman: {ceiling.OverrideEnv}=1: this run is not held to the machine's run-ceiling " +
                    $"({Config.MachineConfigPath}); recorded in {RunCeiling.OverrideLogPath}");
                ceiling.LogOverride(command, args, cwd);
            }
            else
            {
                var isService = service || RunCeiling.LooksLikeServer(command, args);
                (caps, ceilingApplied) = ceiling.Apply(caps, isService, Host.MachineCpus);
                if (ceilingApplied is not null) ceilingAdvice = ceiling.Explain();
            }
        }
        // before any waiting: a run this machine can never confine must not sit in a queue first
        if (Confinement.Refusal(caps) is { } refusal) throw new FormatException(refusal);
        command = Canon.ResolveCommand(command, cwd ?? WorkFolder.Here());
        var group = RunKey.For(name, command, scopeDir);

        var queueTimeout = caps.QueueTimeout ?? TimeSpan.FromMinutes(5);

        FileStream? lockFile = null;
        if (name is not null)
        {
            // holding the name is the claim on it; a name held by a runner that died is free again
            // the moment the kernel drops its handle, so nothing here breaks a lock to take it
            lockFile = Store.TryAcquireNameLock(group);
            // a terminal that comes back starts its services at once, while the ones it lost are still in their stop grace
            if (lockFile is null && service && !replace) lockFile = await AwaitEndingHolder(group);
            if (lockFile is null)
            {
                var holder = Reaper.FindLiveInGroup(group);
                var who = holder is not null ? $" (pid {holder.Pid}, id {holder.Id})" : "";
                if (!replace)
                {
                    Console.Error.WriteLine($"tman: run '{name}' already active{who}; use --replace to kill it");
                    return Runner.ExitKilled;
                }
                Console.Error.WriteLine($"tman: replacing run '{name}'{who}");
                if (holder is not null && !Reaper.KillRun(holder, ReplacedReason))
                {
                    Console.Error.WriteLine($"tman: run '{name}' could not be killed; not replacing it");
                    return Runner.ExitKilled;
                }
                // killing the child does not release the name — the runner that holds it does, as
                // it winds up. Waiting for that is what replaces the old run instead of joining it.
                // A holder with no record yet (between taking the name and saving its first record) was
                // not found above, and nothing would have killed it: the replace waited for it to end on
                // its own. So the wait kills whatever live run holds the name as it shows up.
                lockFile = await AwaitNameLock(group, queueTimeout, killing: holder?.Id);
                if (lockFile is null)
                {
                    Console.Error.WriteLine($"tman: run '{name}' has not released its lock; not replacing it");
                    return Runner.ExitKilled;
                }
            }

#if TMAN_STATEWALK_SEAMS
            // the name is held and nothing says by whom yet: no record until the run is queued or started
            Seams.Pause("run.named");
#endif
            // the name can still be held by a runner that died leaving its child alive: the kernel
            // handed the name back, but the work it stood for is still running
            var existing = Reaper.FindLiveInGroup(group);
            if (existing is not null)
            {
                if (!replace)
                {
                    Console.Error.WriteLine($"tman: run '{name}' already active (pid {existing.Pid}, id {existing.Id}); use --replace to kill it");
                    Store.ReleaseLock(lockFile);
                    return Runner.ExitKilled;
                }
                Console.Error.WriteLine($"tman: replacing run '{name}' (pid {existing.Pid})");
                if (!Reaper.KillRun(existing, ReplacedReason))
                {
                    Console.Error.WriteLine($"tman: run '{name}' could not be killed; not replacing it");
                    Store.ReleaseLock(lockFile);
                    return Runner.ExitKilled;
                }
            }
        }

        // Ctrl+C while queued ends the run as cancelled, with a record saying so, instead of killing
        // tman where it stands. Held through the run too, so there is no instant between admission
        // and the runner's own handler where the signal takes the .NET default. SIGTERM and SIGHUP
        // the same: they are how a caller that went away (fleet-run's lifeline, an agent's tool, a
        // closed terminal) stops its run, and a record left open for the sweep reads as a lost run
        using var interrupt = new CancellationTokenSource();
        ConsoleCancelEventHandler onCancel = (_, e) =>
        {
            e.Cancel = true;
            interrupt.Cancel();
        };
        Action onStop = () =>
        {
            // a signal can be handled just as the run ends, on a thread of its own
            try { interrupt.Cancel(); }
            catch (ObjectDisposedException) { }
        };
        Interrupt.Listen(onCancel, onStop);

        var record = Runner.NewRecord(command, args, caps, name, alias, group, cwd, labels);
        var keeper = service ? new ServiceKeeper(record.Supervised = new Supervised { Restart = restart }, rules: recycle) : null;
        if (sameWork is not null) record.ParentId = sameWork.Id;   // the hold's nested work: listed under it, books nothing
        if (nesting.Kind is Nesting.Kind.UnderSlotsHold or Nesting.Kind.UnboundedParent && nesting.Parent is { } outer)
            record.OuterId = (nesting.OnPeer ? Nesting.PeerPrefix : "") + outer.Id;
        // the hold's slots stay taken until this step has run: a waiter that wants them must not keep the step out (MachineGate.KeptFrom)
        if (nesting.Kind is Nesting.Kind.UnderSlotsHold) record.WithinRun = record.OuterId;
        // read before this run un-named its parent (above): what is live now, not what the environment says
        record.ProvenWithin = provenWithin;
        record.NotNested = notNested;
        (record.Ceiling, record.CeilingAdvice) = (ceilingApplied, ceilingAdvice);
        // before anything is started from here: a service's command must not inherit the terminal's token
        var terminal = TerminalMessages.For(record, service, nested);
        if (service) terminal?.Resumable(TerminalMessages.OwnCommandLine(Environment.GetCommandLineArgs(), Environment.ProcessPath), WorkFolder.Here());
        Action<int?, NamedQueue> waits = (position, judged) => terminal?.Waits(record, judged, position);
        // while it waits and while it runs, this process may be the one that watches the machine
        using var watcher = Watcher.Offer();
        FileStream? slotFile = null;
        // set for a run that books in a queue of its own: only such a run has a place to come back to (StopOrder)
        Func<Task<bool>>? backInLine = null;
        // the work of a run that is live now, whose record is saved only once its command starts (or it queues): marked first, then
        // the parent looked at again, so a release of that hold either sees this run or is seen by it (Nesting.VerifyParentStillHolds)
        var marked = !string.IsNullOrEmpty(record.ParentId) || !string.IsNullOrEmpty(record.OuterId);
        try
        {
            if (marked)
            {
                // inside the try: a write that half-happens (the temp file made, the rename refused) is taken back by the finally
                Store.MarkStarting(record.Id, record.ParentId, record.OuterId, required: true);
                Nesting.VerifyParentStillHolds(record.ParentId);
                Nesting.VerifyParentStillHolds(record.OuterId);
            }
            // bucket first, then queue: a run held up in its own project must not sit on a slot of
            // a queue other projects are waiting for. A light run (LightLane) claims none: its lane has its own limit
            // nor does the work of a live run that books nothing and has no scope: that run may hold a slot of the same bucket, and keeps
            // it until this work ends, so this would wait for its own parent
            if (!booked && nesting.Kind != Nesting.Kind.UnboundedParent && caps.MaxParallel is { } maxPar && maxPar > 0
                && !LightLane.SkipsBucket(record, queue))
            {
                slotFile = await Admission.ClaimBucketSlot(record, maxPar, queueTimeout, interrupt.Token, () => Caller.Gone(),
                    waits: () => terminal?.Waits($"all {maxPar} '{group}' slots are busy"));
                if (slotFile is null) return Runner.ExitCodeFor(record);
            }
            // A nested run, or the work of a hold, books nothing of its own: it is its parent's work, and takes the slots the parent holds. A slot the
            // parent does not hold is booked by the nested run itself, and the parent keeps what it holds while this waits for it, so the warning
            // names both. It cannot wait for ever on the parent while the parent holds no slot: every holder of such a slot was admitted in all
            // its queues at once, so it never waits for cores or memory while it holds one. A parent that holds a slot is refused that wait
            // (docs/design/scheduling.md §8, D5): two parents holding slots A and B, each with a nested run waiting for the other's, would wait
            // for ever. Refusing it breaks hold-and-wait for slot holders, so no circular wait can form (model nested-slot.kdl).
            if (booked && queue?.Also is { Count: > 0 } wanted)
            {
                // the run whose booking covers this one (Nesting walks up through nested runs that book nothing), and every slot held by
                // what this run is part of (Nesting.HeldAlong: up through parents and the holds whose work they are); a peer's are its own queues
                var parent = sameWork ?? nesting.Parent;
                var prefix = sameWork is null && nesting.OnPeer ? Nesting.PeerPrefix : "";
                var complete = nesting.HeldComplete;
                var held = sameWork is not null ? Nesting.HeldAlong(sameWork.Id, Nesting.LoadLive, Nesting.LoadPeer, out complete) : nesting.Held;
                var missing = wanted.Where(a => !held.Contains(a.Name)).ToList();
                if (missing.Count > 0 && !complete && parent is not null) throw Nesting.TooDeep(parent, prefix);
                if (missing.Count > 0 && NestedSlot.Refusal(parent, held, missing, prefix) is { } slotRefusal) throw slotRefusal;
                if (missing.Count > 0)
                {
                    var holds = parent is null ? "something" : parent.Queue is null ? "its booking"
                        : $"{parent.AdmittedCores ?? 0:0.#} cores and {Canon.Mem(parent.AdmittedMemMb ?? 0)} of '{parent.Queue}'";
                    Console.Error.WriteLine(
                        $"tman: this run is part of {(parent is null ? "its parent" : $"run {prefix}{parent.Id}")}, which holds no slot of " +
                        $"{string.Join(", ", missing.Select(m => $"'{m.Name}'"))}: it books its own, and the parent keeps {holds} while this run waits for it");
                    var first = Config.MachineQueues().First(q => q.Name == missing[0].Name) with { Timeout = queue.Queue.Timeout };
                    Config.KeepLastGoodMachineConfig = true;
                    if (!await Admission.ClaimAdmission(record, first, new Admission.AdmissionCost(0, 0, missing[0].Slots), false, null, null,
                            interrupt.Token, waits, callerGone: () => Caller.Gone(), alsoQueues: missing.Skip(1).ToList()))
                        return Runner.ExitCodeFor(record);
                }
            }
            if (booked && (expectedCores is not null || expectedMemMb is not null)
                && NestedAsk.Warning(NestedAsk.BookedAncestor(sameWork ?? Store.Load(Environment.GetEnvironmentVariable(Runner.ParentIdEnvVar) ?? ""), Store.Load),
                    expectedCores, expectedMemMb) is { } overAsk)
                Console.Error.WriteLine(overAsk);
            if (!booked && queue is not null)
            {
                if (Nesting.SlotRefusal(nesting, queue.Queue.Name, queue.Slots, queue.Also) is { } slotRefusal) throw slotRefusal;
                record.Service = queue.Service;
                var cost = Admission.ExpectedCost(record, queue.Queue, expectedCores, expectedMemMb)
                    with { Slots = Nesting.SlotsFor(nesting, queue.Queue.Name, queue.Slots) };
                cost = Sizing.Apply(record, cost, projectMemMb);
                // in line from here: a machine config rewritten for a newer tman while this run waits or runs is met with the one it was judged by
                Config.KeepLastGoodMachineConfig = true;
                if (!await Admission.ClaimAdmission(record, queue.Queue, cost, queue.Exclusive, expectedCores, expectedMemMb, interrupt.Token, waits,
                        reserve: queue.Reserve, callerGone: () => Caller.Gone(), alsoQueues: Nesting.AlsoFor(nesting, queue.Also), lineSince: queue.LineSince))
                    return Runner.ExitCodeFor(record);
                backInLine = async () =>
                {
                    // in no queue yet, so the next start cannot meet them
                    Containers.AfterStop(record);
                    // it keeps its project's slot in line, as at first: taken after the room, it could wait for the slot of one that waits for that room
                    var again = cost with { Cores = record.AdmittedCores ?? cost.Cores, MemMb = record.AdmittedMemMb ?? cost.MemMb };   // cut to the budget as it is then
                    return await Admission.ClaimAdmission(record, queue.Queue, again, queue.Exclusive, expectedCores, expectedMemMb, interrupt.Token, waits,
                        reserve: queue.Reserve, callerGone: () => Caller.Gone(), alsoQueues: Nesting.AlsoFor(nesting, queue.Also), again: true);
                };
            }

            // the same reasoning as the slot: a nested run is the parent's work, and the parent is
            // already capturing it — a second log would carry the same output under another name
            using var log = logDir is null || booked ? null : RunLog.Open(logDir, name, alias, command);
            while (true)
            {
                terminal?.HandsOver();
                var exit = await Runner.Supervise(record, interrupt.Token, log: log, mayGoOnLater: backInLine is not null, service: keeper);
                // a service whose command ended: this run, its name and its booking stay while it waits for its next start
                if (keeper is { StartsAgain: true })
                {
                    if (await keeper.NextStart(record, log, interrupt.Token) is { } over) return over;
                    continue;
                }
                // queued: its command was stopped to give the room back, and the run goes on once it is admitted again
                if (record.State != RunState.Queued) return exit;
                if (await backInLine!()) continue;
                // it ended while it waited: the log of what ran before is completed with that end
                log?.Complete(record);
                // what docker did not remove at the stop
                Containers.AfterRun(record);
                return Runner.ExitCodeFor(record);
            }
        }
        finally
        {
            terminal?.Ends(record, () => Interrupt.StopWords);
            Interrupt.Unlisten(onCancel, onStop);
            // the runner takes it back once the record is saved; a run that never got there (refused, timed out) does it here
            if (marked) Store.ClearStarting(record.Id);
            if (slotFile is not null) Store.ReleaseLock(slotFile);
            if (lockFile is not null) Store.ReleaseLock(lockFile);
        }
    }

    /// <summary>
    /// The name of a service whose run is ending already, once that has let go of it. Null as soon as its holder is one that goes on, or when it takes
    /// longer than its grace and what follows it. Nothing is killed for it.
    /// </summary>
    static async Task<FileStream?> AwaitEndingHolder(string group)
    {
        var since = Stopwatch.GetTimestamp();
        var most = TimeSpan.FromSeconds(2);   // a holder without a live record has just ended, or has only just begun
        var said = false;
        while (Stopwatch.GetElapsedTime(since) < most)
        {
            if (Reaper.FindLiveInGroup(group) is { } holder)
            {
                if (!ServiceKeeper.IsEnding(holder)) return null;
                most = TimeSpan.FromSeconds(holder.StopGraceSeconds ?? 0) + TimeSpan.FromSeconds(15);
                if (!said) Console.Error.WriteLine($"tman: run '{holder.Name}' (id {holder.Id}) is ending; this one starts after it");
                said = true;
            }
            await Task.Delay(50);
            if (Store.TryAcquireNameLock(group) is { } claimed) return claimed;
        }
        return null;
    }

    /// <summary>
    /// Waits for a name the caller has just told to go away, up to <paramref name="timeout"/>.
    /// Returns null when it is still held then — reporting that is the honest end of a replace that
    /// could not happen, where taking the name anyway is the unlink that let two runs share it.
    /// </summary>
    static async Task<FileStream?> AwaitNameLock(string group, TimeSpan timeout, string? killing)
    {
        var waitingSince = Stopwatch.GetTimestamp();
        var killed = new HashSet<string>(StringComparer.Ordinal);
        if (killing is not null) killed.Add(killing);
        var lastLook = 0L;
        while (true)
        {
            var claimed = Store.TryAcquireNameLock(group);
            if (claimed is not null) return claimed;
            if (Stopwatch.GetElapsedTime(waitingSince) >= timeout) return null;
            // a look at the store every quarter second, not every retry: it is a read of every live record
            if (Stopwatch.GetElapsedTime(lastLook) >= NameHolderLook)
            {
                lastLook = Stopwatch.GetTimestamp();
                if (Reaper.FindLiveInGroup(group) is { } holder && killed.Add(holder.Id))
                {
                    Console.Error.WriteLine($"tman: replacing run '{holder.Name}' (pid {holder.Pid}, id {holder.Id})");
                    if (!Reaper.KillRun(holder, ReplacedReason)) return null;
                }
            }
            await Task.Delay(50);
        }
    }

    /// <summary>How often a replace that waits for the name looks for the run holding it.</summary>
    static readonly TimeSpan NameHolderLook = TimeSpan.FromMilliseconds(250);

    static int CmdList(string[] argv)
    {
        var args = ReadReportArgs("list", argv, ["--all", "--json"], positionals: 0);
        Reaper.Sweep(Retention(), quiet: true);
        var all = args.Switches.Contains("--all");
        // finished runs are history, read from the archive only when they are asked for
        var records = all ? Store.LoadHistory() : Store.LoadLive();
        using var look = Look.Open();
        var runs = records
            .Where(r => (all || !r.IsFinished) && Labels.Match(r.Labels, args.Filter))
            .OrderByDescending(r => r.StartedUtc)
            .ToList();
        if (args.Switches.Contains("--json")) { Console.WriteLine(JsonReport.Runs(runs, records)); return 0; }
        if (runs.Count == 0) { Console.WriteLine("no runs"); return 0; }

        var now = DateTime.UtcNow;
        Console.WriteLine($"{"ID",-18}{"NAME",-16}{"PROJECT",-26}{"PID",-8}{"STATE",-12}{"AGE",-8}{"PEAKMEM",-9}COMMAND");
        foreach (var r in runs)
        {
            // a nested run is the same work as its parent, marked so the list is not read as two runs
            var name = r.IsNested ? "└ " + (r.Name ?? "-") : r.Name ?? "-";
            Console.WriteLine(
                $"{r.Id,-18}{Canon.Ellipsize(name, 15),-16}{Scope.Short(Scope.RootOf(r)),-26}{PidLabel(r),-8}" +
                $"{StateLabel(r, records),-12}{Canon.Duration(now - r.StartedUtc),-8}" +
                $"{Canon.Mem(r.PeakMemMb),-9}{Canon.CommandLine(r.Command, r.Args)}");
        }
        // a run that books slots in other queues beside its own says which, and which one it waits for
        foreach (var r in runs.Where(r => !r.IsFinished && r.AlsoQueues is { Count: > 0 }))
            Console.WriteLine(
                $"run {r.Id} also books {string.Join(", ", r.AlsoQueues!.Select(a => $"{a.Slots} slot(s) of '{a.Name}'"))}" +
                (r.AdmittedUtc is null && r.Waiting?.AlsoQueue is { } waitsFor ? $"; waiting for a slot of '{waitsFor}'" : r.AdmittedUtc is null ? "; admitted in all of its queues at once or not at all" : ""));
        // a run its class's memory ceiling keeps waiting says which class and why, since the host may have room
        foreach (var r in runs.Where(r => r is { IsFinished: false, AdmittedUtc: null } && r.Waiting?.Class is not null && r.Waiting.Gate is not null))
            Console.WriteLine($"run {r.Id} waits on its class: {r.Waiting!.Gate}");
        if (PressureState.Current(now) is { } pressure && QueueReport.GateLines(pressure) is { Length: > 0 } gates) Console.WriteLine(gates);
        // a queue draining for a reservation says so under the list: its waiters are not stuck, they
        // are held behind the reserver until the runs it waits on end
        foreach (var queue in runs.Where(r => r.Queue is not null && Admission.Position(r, records) is not null)
                     .Select(r => r.Queue!).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
            if (JsonReport.ReservationIn(queue, records, null) is { } info)
                Console.WriteLine(
                    $"queue '{queue}' is draining for a reservation by {Admission.Who(info.Holder)}: " +
                    (info.WaitingOn.Count == 0 ? "waiting for room" : $"waiting on {info.WaitingOn.Count} admitted run(s)") +
                    $", {Admission.DescribeEta(info.Eta, now)}; later runs wait behind it unless they end first");
        return 0;
    }

    /// <summary>
    /// `tman hold`: reserve an admission in a machine queue for the lifetime of work tman did not
    /// start. A client that launches a heavy process tree of its own — an agent runner, a build
    /// daemon — runs `tman hold --cores N --mem M --pid P` and tman books that cost in the
    /// queue until P exits, so the work is admitted beside everything else on the machine without
    /// tman needing to know what it is. Without `--pid`, the hold lasts until it is killed.
    /// <para>
    /// With `--wait` the command returns once the hold is admitted, printing its id, and the hold
    /// lives on with no tman process: its record names its owner (`--pid`, else the process that ran
    /// tman) as its runner, so the sweep gives it back when the owner exits, and `tman release` or
    /// `tman kill` ends it at once (see <see cref="RunRecord.Detached"/>).
    /// </para>
    /// </summary>
    static async Task<int> CmdHold(string[] argv)
    {
        if (argv.Length > 0 && argv[0] == "transfer") return HoldTransfer.Cmd(argv[1..]);
        const string usage =
            "usage: tman hold [--cores N] [--mem M] [--slots N] [--pid <pid>] [--queue <name>] [--also-queue <name>[=N]]... [--label k=v]... " +
            "[--wait] [--queue-timeout T] [--json] [--reserve] [--line-since TIME]";
        var cliLabels = new SortedDictionary<string, string>(StringComparer.Ordinal);
        double? cores = null;
        long? memMb = null;
        int? pid = null, slots = null;
        string? queueName = null;
        TimeSpan? queueTimeout = null;
        bool wait = false, json = false, running = false, reserve = false;
        DateTime? lineSince = null;
        var alsoRaw = new List<string>();
        for (var i = 0; i < argv.Length; i++)
        {
            string Next() => ++i < argv.Length ? argv[i] : throw new FormatException(usage);
            switch (argv[i])
            {
                case "--cores":
                    cores = double.TryParse(Next(), System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out var c) && c > 0 ? c : null;
                    if (cores is null) throw new FormatException(usage);
                    break;
                case "--mem":
                    memMb = Caps.ParseMemMb(Next());
                    if (memMb is not (> 0)) throw new FormatException(usage);
                    break;
                case "--slots": slots = ParseSlotsFlag(Next()); break;
                case "--also-queue": alsoRaw.Add(Next()); break;
                case "--pid":
                    pid = int.TryParse(Next(), out var p) && p > 0 ? p : throw new FormatException(usage);
                    break;
                case "--queue": queueName = Next(); break;
                case "--label": Labels.AddFlag(cliLabels, Next()); break;
                case "--wait": wait = true; break;
                case "--json": json = true; break;
                case "--running": running = true; break;
                case "--reserve": reserve = true; break;
                case "--line-since": lineSince = ParseLineSince(Next()); break;
                case "--queue-timeout":
                    queueTimeout = Caps.With(new Caps(), "queue-timeout", Next(), "--queue-timeout").QueueTimeout;
                    break;
                default:
                    throw new FormatException(usage);
            }
        }
        if (json && !wait) throw new FormatException("--json reports the admission `--wait` returns on; give --wait with it");
        if (running && reserve)
            throw new FormatException("a hold of work already running is admitted at once and waits for nothing; --running and --reserve cannot both be given");
        if (running && lineSince is not null)
            throw new FormatException("a hold of work already running is admitted at once and has no place in line; --running and --line-since cannot both be given");
        var labels = Labels.ForNewRun(cliLabels);

        var join = Join(queueName, queueTimeout, exclusive: false, slots: slots, reserve: reserve, alsoRaw: alsoRaw, lineSince: lineSince)
            ?? throw new FormatException("no machine queue to hold: declare one in the machine config, or pass --queue");
        // a cost not given is the queue's default — nothing, in a queue that only counts slots
        var cost = new Admission.AdmissionCost(cores ?? join.Queue.DefaultCores, memMb ?? join.Queue.DefaultMemMb, join.Slots, Capacity.OnPeerBy(labels));

        // the owner, identified by pid AND start, so a pid handed out again is never taken for it
        (int Pid, DateTime Utc, long? Ticks)? owner = null;
        if (pid is { } named)
        {
            // a pid that is already gone is booked and given back at once, as it always was: the
            // MinValue start matches no live process, so the owner reads as gone at the first check
            var start = ProcUtil.Start(named);
            owner = (named, start?.Utc ?? DateTime.MinValue, start?.Ticks);
        }
        else if (wait)
        {
            owner = ProcUtil.Parent()
                ?? throw new FormatException("--wait could not identify the process that ran tman to own the hold; name it with --pid");
        }

        Reaper.Sweep(Retention());
        var own = ProcUtil.OwnStart();
        var record = new RunRecord
        {
            Id = RunRecord.NewId(),
            Name = "hold",
            Command = "hold",
            Args = owner is { } o ? [$"--pid={o.Pid}"] : [],
            RunnerPid = Environment.ProcessId,
            RunnerStartUtc = own.Utc,
            RunnerStartTicks = own.Ticks,
            Pid = Environment.ProcessId,
            ChildStartUtc = own.Utc,
            ChildStartTicks = own.Ticks,
            OwnerPid = owner?.Pid,
            OwnerStartUtc = owner is { } os && os.Utc != DateTime.MinValue ? os.Utc : null,
            OwnerStartTicks = owner?.Ticks,
            Cwd = Canon.Dir(WorkFolder.Here()),
            ProjectRoot = Scope.CurrentProjectRoot(),
            AgentSession = Scope.CurrentSession(),
            Group = RunKey.For("hold", "hold", RunKey.ScopeDir(Config.Load())),
            Labels = labels,
            Caps = new Caps(),
            State = RunState.Queued,
            Hold = true,
            HeldRunning = running,
            Reserve = reserve,
            // taken by an admitted run's own work (a CI job's later steps carry the job's hold as TMAN_RUN_ID, a tman run's children
            // carry that run): it keeps no place in line, since that run may be what a waiter ahead waits for (Admission.Admits).
            // A hold that should book as its own (fleet-run's) is taken with TMAN_RUN_ID removed
            WithinRun = Environment.GetEnvironmentVariable(Runner.ParentIdEnvVar) is { Length: > 0 } within ? within : null,
            ProvenWithin = Nesting.ProvenOuter(),
        };

        bool OwnerGone() => owner is { } w && ProcUtil.Identify(w.Pid, w.Utc, w.Ticks) != ProcessIdentity.Mine;

        using var interrupt = new CancellationTokenSource();
        // SIGTERM and SIGHUP end the hold as Ctrl+C does, with a record saying so: by their default they ended tman where
        // it stood, and the booking stayed until some later sweep recorded a lost run
        ConsoleCancelEventHandler onCancel = (_, e) => { e.Cancel = true; interrupt.Cancel(); };
        Action onStop = () =>
        {
            // a signal can be handled just as the hold ends, on a thread of its own
            try { interrupt.Cancel(); }
            catch (ObjectDisposedException) { }
#if TMAN_STATEWALK_SEAMS
            // the stop is known to the hold: the driver lets the hold go on only once it is
            Seams.Pause("hold.stopped");
#endif
        };
        Interrupt.Listen(onCancel, onStop);
        // an owner that exits while the hold still waits takes the wait with it
        var ownerLeft = false;
        using var watching = CancellationTokenSource.CreateLinkedTokenSource(interrupt.Token);
        var watcher = owner is null ? Task.CompletedTask : Task.Run(async () =>
        {
            while (!watching.IsCancellationRequested)
            {
                try { await Task.Delay(1000, watching.Token); }
                catch (OperationCanceledException) { return; }
                if (OwnerGone()) { ownerLeft = true; watching.Cancel(); return; }
            }
        });
        int? lastPosition = null;
        NamedQueue? lastBudget = null;
        string? lastHolder = null;
        try
        {
            // said when the hold's place in line moves or the budget it waits on does: a machine
            // config edit mid-wait changes what it is waiting for as surely as a release ahead of it
            // and when the queue's reservation changes hands: a hold behind one waits on it, not on room
            // what changed is judged from the hold's own record (the arbiter's note), and the store is
            // read only to write an event that is said: a waiting hold must not read it on every wake
            Action<int?, NamedQueue>? waiting = !json ? null : (position, budget) =>
            {
                var holder = record.Waiting?.ReservationHolder;
                if (position == lastPosition && holder == lastHolder && lastBudget is { } b
                    && b.Cores == budget.Cores && b.MemMb == budget.MemMb && b.Slots == budget.Slots) return;
                lastPosition = position;
                lastBudget = budget;
                lastHolder = holder;
                Console.WriteLine(JsonReport.Event("waiting", record, Store.LoadLive(), rev: null, budget));
            };
            record.Queue = join.Queue.Name;
            record.Prediction = History.PredictJob(record, cost.MemMb);
            if (json)
            {
                // said before the first attempt, so the caller learns the id it can release even
                // when the hold is admitted at once
                Console.WriteLine(JsonReport.Event("added", record, [record], rev: null));
            }
            Config.KeepLastGoodMachineConfig = true;
            var admitted = await Admission.ClaimAdmission(record, join.Queue, cost, join.Exclusive, cost.Cores, cost.MemMb, watching.Token, waiting,
                reserve: join.Reserve, alsoQueues: join.Also, lineSince: join.LineSince);
            watching.Cancel();
            await watcher;
            if (!admitted)
            {
                if (ownerLeft && !record.KillRequested && !record.QueueTimedOut && !record.TooLarge)
                {
                    record.KillReason = $"owner pid {owner!.Value.Pid} exited while queued";
                    Store.Save(record);
                }
                if (json) Console.WriteLine(JsonReport.Event("ended", record, Store.LoadLive(), rev: null));
                return Runner.ExitCodeFor(record);
            }
            if (OwnerGone())
            {
                record.State = RunState.Exited;
                record.ExitCode = 0;
                record.KillReason = $"owner pid {owner!.Value.Pid} exited";
                record.HeartbeatUtc = DateTime.UtcNow;
                Store.Save(record);
                if (json) Console.WriteLine(JsonReport.Event("ended", record, Store.LoadLive(), rev: null));
                return wait ? Runner.ExitKilled : 0;
            }

            var held = $"{cost.Cores:0.#} cores, {Canon.Mem(cost.MemMb)}" + (cost.Slots > 0 ? $", {cost.Slots} slot(s)" : "");
            if (wait)
            {
                // the hold outlives this process: its owner stands as its runner, and it has no child
                var w = owner!.Value;
                record.Detached = true;
                record.RunnerPid = w.Pid;
                record.RunnerStartUtc = w.Utc;
                record.RunnerStartTicks = w.Ticks;
                record.Pid = 0;
                record.ChildStartUtc = null;
                record.ChildStartTicks = null;
                record.State = RunState.Running;
                record.HeartbeatUtc = DateTime.UtcNow;
#if TMAN_STATEWALK_SEAMS
                // admitted, and on disk still this process's own; what it does next is detach and exit
                Seams.Pause("hold.detach");
#endif
                Store.Save(record);
                // stopped since it was admitted: whoever stopped it was told no id and will not release it. Looked at after the
                // save, so a signal that came before it is never missed
                if (interrupt.IsCancellationRequested)
                {
                    var end = Reaper.EndDetachedHold(record.Id, HoldTransfer.LockWait, now =>
                    {
                        // handed to another process since (`tman hold transfer`): it is that one's, and stays
                        if (now.RunnerPid != w.Pid || now.RunnerStartUtc != w.Utc || now.RunnerStartTicks != w.Ticks) return false;
                        EndAsStopped(now);
                        return true;
                    });
                    if (end is not (Reaper.HoldEnd.Ended or Reaper.HoldEnd.AlreadyEnded))
                    {
                        Console.Error.WriteLine($"tman: hold {record.Id} was stopped and still holds {held}: " +
                            $"{Reaper.NotLookedAt(end) ?? "it was handed to another process"}; `tman release {record.Id}` gives it back");
                        return Runner.ExitKilled;
                    }
                    if (json) Console.WriteLine(JsonReport.Event("ended", Store.Load(record.Id) ?? record, Store.LoadLive(), rev: null));
                    return Runner.ExitKilled;
                }
                Console.Error.WriteLine(
                    $"tman: holding {held} in queue '{join.Queue.Name}' for pid {w.Pid}; `tman release {record.Id}` gives it back");
                Console.WriteLine(json ? JsonReport.Event("admitted", record, Store.LoadLive(), rev: null) : record.Id);
                return 0;
            }

            record.State = RunState.Running;
            Store.Save(record);
            Console.Error.WriteLine(
                $"tman: holding {held} in queue '{join.Queue.Name}'" +
                (owner is { } heldFor ? $" for pid {heldFor.Pid}" : "") + "; Ctrl+C releases");

            while (!interrupt.IsCancellationRequested)
            {
                if (OwnerGone())
                {
                    record.State = RunState.Exited;
                    record.ExitCode = 0;
                    break;
                }
                if (EndAsAsked(record)) break;
                try { await Task.Delay(500, interrupt.Token); }
                catch (OperationCanceledException) { break; }
                record.HeartbeatUtc = DateTime.UtcNow;
                HoldUsage.SampleOwn(record);
                Store.Save(record);
            }
            if (interrupt.IsCancellationRequested && record.State == RunState.Running) EndAsStopped(record);
            record.HeartbeatUtc = DateTime.UtcNow;
            Store.Save(record);
            return record.State == RunState.Exited ? 0 : Runner.ExitCodeFor(record);
        }
        finally
        {
            watching.Cancel();
            Interrupt.Unlisten(onCancel, onStop);
        }

        // a release or a kill asked for names the end, also where a signal stops the hold before it looked
        static void EndAsStopped(RunRecord r)
        {
            if (EndAsAsked(r)) return;
            r.State = RunState.Killed;
            // a run's words for the same stops, which a reader of outcomes knows as the owner's cancel (RunOutcome)
            r.KillReason = Interrupt.StopWords ?? "interrupted";
        }

        static bool EndAsAsked(RunRecord r)
        {
            if (Store.ReadKillRequest(r.Id) is not { } requested) return false;
            if (requested.StartsWith(ReleasedReason, StringComparison.Ordinal))
            {
                r.State = RunState.Exited;
                r.ExitCode = 0;
                r.KillReason = requested;
                r.Released = true;
            }
            else r.EndOnKillRequest(requested);
            return true;
        }
    }

    /// <summary>The reason a hold ended by `tman release` records, before the requester's own `--reason`.</summary>
    internal const string ReleasedReason = "released via tman release";

    /// <summary>
    /// `tman release <hold-id>...`: gives a hold's booking back. A detached hold (`hold --wait`) is
    /// ended here; a hold a tman process keeps is asked to end, which it does within half a second,
    /// and is killed like any run if it has not after <see cref="Reaper.HoldGrace"/>. Refuses anything
    /// that is not a hold: ending a run is `tman kill`.
    /// </summary>
    static int CmdRelease(string[] argv)
    {
        Reaper.Sweep(Retention(), quiet: true);
        string? why = null;
        double? cpuSeconds = null;
        long? peakMemMb = null;
        var force = false;
        var targets = new List<string>();
        for (var i = 0; i < argv.Length; i++)
        {
            if (argv[i] == "--force") { force = true; continue; }
            if (argv[i] == "--reason")
            {
                if (i + 1 >= argv.Length || string.IsNullOrWhiteSpace(argv[i + 1]))
                    throw new FormatException("--reason needs the text to record with the release");
                why = argv[++i];
                continue;
            }
            if (argv[i] == "--cpu-seconds")
            {
                cpuSeconds = i + 1 < argv.Length
                    && double.TryParse(argv[i + 1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var c)
                    && double.IsFinite(c) && c >= 0 && c <= MaxReportedCpuSeconds
                    ? c : throw new FormatException($"--cpu-seconds needs a number of seconds from 0 to {MaxReportedCpuSeconds:0}");
                i++;
                continue;
            }
            if (argv[i] == "--peak-mem")
            {
                peakMemMb = i + 1 < argv.Length && Caps.ParseMemMb(argv[i + 1]) is { } m and >= 0 and <= MaxReportedPeakMemMb
                    ? m : throw new FormatException($"--peak-mem needs a size (2048, 2g, 512m) up to {MaxReportedPeakMemMb / 1024} GB");
                i++;
                continue;
            }
            if (argv[i].StartsWith('-')) throw new FormatException($"unknown flag {argv[i]} for 'release' (see tman release --help)");
            targets.Add(argv[i]);
        }
        if (targets.Count == 0) throw new FormatException("release requires <hold-id>...");
        var reported = cpuSeconds is not null || peakMemMb is not null;
        // one job's figures describe one hold: given for several they would be booked against each
        if (reported && targets.Count > 1) throw new FormatException("--cpu-seconds and --peak-mem describe one hold's work: release one hold with them");
        var reason = why is null ? ReleasedReason : $"{ReleasedReason}: {why}";
        var failed = 0;
        foreach (var target in targets)
        {
            var matches = Reaper.LiveRuns().Where(r => r.Matches(target) && r.Hold).ToList();
            // a name is not enough: every hold is named "hold", so only an id (or its prefix) names one
            if (string.Equals(target, "hold", StringComparison.OrdinalIgnoreCase)) matches.Clear();
            if (matches.Count == 0)
            {
                var other = Reaper.LiveRuns().FirstOrDefault(r => r.Matches(target) && !r.Hold);
                Console.Error.WriteLine(other is not null
                    ? $"tman: {target} is a run, not a hold; end it with `tman kill {other.Id}`"
                    : $"tman: no live hold '{target}'");
                failed++;
                continue;
            }
            foreach (var r in matches)
            {
                string? releasing = null;   // this release's own mark of r, taken back when the release does not go ahead
                if (reported && !Nesting.IsAdmitted(r))
                {
                    // nothing ran behind a hold still in line: figures for it would be some other work's
                    Console.Error.WriteLine($"tman: hold {r.Id} is still waiting, so nothing ran behind it; release it without --cpu-seconds/--peak-mem");
                    failed++;
                    continue;
                }
                // a nested run books nothing because this hold pays for it, and a hold's work skips the slots it holds: released under
                // them, the hold would leave work running that nothing books (design §8 I1a). The work ends first, or the hold stays.
                // Admitted is what counts (Nesting.IsAdmitted), not Running: admission stamps the record before its state moves.
                // The release marks itself before it looks, and a run about to nest marks itself before it looks again
                // (Nesting.VerifyParentStillHolds): of two that cross, one sees the other. The peer's runs under it are looked for in
                // the peer's store, and a peer that cannot be read refuses the release, since its work cannot be shown absent
                if (Nesting.IsAdmitted(r))
                {
                    // --force marks it too: a run arriving during a forced release sees it going and does not nest under it
                    releasing = Store.MarkReleasing(r.Id);
                    List<string> work;
                    List<string>? peerWork;
                    string? peerMiss;
                    try
                    {
                        work = Reaper.LiveRuns().Where(w => w.Id != r.Id && (w.ParentId == r.Id || w.OuterId == r.Id)).Select(w => w.Id)
                            .Concat(Store.StartingUnder(r.Id)).Distinct().ToList();
                        peerWork = Nesting.PeerWorkUnder(r.Id, out peerMiss);
                        if (peerWork is not null) work.AddRange(peerWork);
                    }
                    catch
                    {
                        // a scan that failed decided nothing: the hold lives on, and work may nest under it again
                        Store.ClearReleasing(releasing!);
                        throw;
                    }
                    if (force && work.Count > 0)
                        Console.Error.WriteLine(
                            $"tman: --force: releasing hold {r.Id} with {string.Join(", ", work)} still under it; they keep running, and nothing books them");
                    else if (force && peerWork is null)
                        Console.Error.WriteLine($"tman: --force: releasing hold {r.Id} though the physical-host peer could not be read ({peerMiss})");
                    else if (work.Count > 0 || peerWork is null)
                    {
                        Store.ClearReleasing(releasing!);
                        // every cause is named: work here that ends still leaves a peer that does not answer, and the reverse
                        var causes = new List<string>();
                        if (work.Count > 0) causes.Add($"it still pays for {string.Join(", ", work)}, which run under it");
                        if (peerWork is null) causes.Add($"it cannot be shown to have no work on the physical-host peer ({peerMiss})");
                        var ways = new List<string>();
                        if (work.Count > 0) ways.Add("end that work first (tman kill <id>) or release it once it finishes");
                        if (peerWork is null) ways.Add("release it once the peer answers (if the peer is down for good, its VM stopped or its store gone, nothing there can answer)");
                        Console.Error.WriteLine(
                            $"tman: hold {r.Id} is not released: {string.Join("; and ", causes)}. " +
                            $"{char.ToUpperInvariant(ways[0][0])}{string.Join("; ", ways)[1..]}; " +
                            "or `tman release --force` releases it now, and the work under it runs on unbooked");
                        failed++;
                        continue;
                    }
                }
                Console.WriteLine($"tman: releasing hold {r.Id} in queue '{r.Queue}'");
                var ended = Reaper.EndHold(r, reason, now =>
                {
                    // in the one write that ends it: a live hold's record is rewritten whole by whoever releases, transfers or ends it
                    if (reported) ApplyReported(now, cpuSeconds, peakMemMb);
                    now.State = RunState.Exited;
                    now.ExitCode = 0;
                    now.KillReason = reason;
                    now.Released = true;
                });
                if (!ended)
                {
                    // the hold lives on: work may nest under it again
                    if (releasing is not null) Store.ClearReleasing(releasing);
                    failed++;
                }
                // a kept hold writes its own end, and so does the sweep that found the owner gone first: the figures
                // go on the finished record, which nothing rewrites after
                else if (reported) ReportEnded(r.Id, cpuSeconds, peakMemMb);
            }
        }
        return failed == 0 ? 0 : 1;
    }

    /// <summary>Bounds on what an owner may report: a framing check, far past any real job, never a judgement of the figures.</summary>
    internal const double MaxReportedCpuSeconds = 1e9;
    internal const long MaxReportedPeakMemMb = 64L * 1024 * 1024;

    /// <summary>The owner's measurement of the work behind a hold, in place of what tman sampled of the owner itself.</summary>
    static void ApplyReported(RunRecord r, double? cpuSeconds, long? peakMemMb)
    {
        if (cpuSeconds is { } c) r.CpuSeconds = c;
        if (peakMemMb is { } m) r.PeakMemMb = m;
        r.UsageReported = true;
    }

    /// <summary>Puts the owner's figures on a hold someone else has ended, unless its end carries them; the outcome they wrote stands.</summary>
    static void ReportEnded(string id, double? cpuSeconds, long? peakMemMb)
    {
        // two releases of one hold can both bring figures: the first in keeps its own
        using var held = Store.ClaimRecordLock(Store.RecordLockWait);
        if (Store.Load(id) is not { IsFinished: true, UsageReported: false } done) return;
        ApplyReported(done, cpuSeconds, peakMemMb);
        Store.Save(done);
    }

    /// <summary>
    /// `tman queue`: the machine queues as admission sees them, for a scheduler choosing what to
    /// start. Sweeps first, as `list` does, so a dead runner's admission is not reported as held.
    /// </summary>
    /// <summary>
    /// `tman predict`: what a run carrying these labels would be predicted to use on this machine, from
    /// its key's history (<see cref="History.Predict"/>). A placer (fleet-run) asks it on each host before
    /// it chooses one, so placement and admission use one predictor.
    /// </summary>
    static int CmdPredict(string[] argv)
    {
        var args = ReadReportArgs("predict", argv, ["--json", "--errors", "--projection"], positionals: 0, valued: ["--since"]);
        if (args.Switches.Contains("--errors")) return PredictErrors(args);
        var labels = args.Filter.Count > 0 ? args.Filter : null;
        var p = History.Predict(labels, null);
        if (args.Switches.Contains("--json"))
        {
            using var ms = new MemoryStream();
            using (var w = new System.Text.Json.Utf8JsonWriter(ms))
            {
                w.WriteStartObject();
                w.WriteNumber("schema", 1);
                w.WriteString("key", History.KeyFor(labels, null));
                QueueReport.Predicted(w, p);
                w.WriteEndObject();
            }
            Console.WriteLine(System.Text.Encoding.UTF8.GetString(ms.ToArray()));
        }
        else Console.WriteLine(p is null ? $"no prediction for {History.KeyFor(labels, null)}: under {History.MinRuns} runs of it or its repository" : p.Why);
        return 0;
    }

    /// <summary>`tman predict --errors [--since 7d] [--json]`: how far the predictions of recent runs were from what they used (<see cref="History.Errors"/>).</summary>
    static int PredictErrors(ReportArgs args)
    {
        var span = args.Values.TryGetValue("--since", out var sv)
            ? Caps.ParseDuration(sv) is { } d && d > TimeSpan.Zero ? d : throw new FormatException($"bad --since \"{sv}\": expected a duration such as 7d")
            : TimeSpan.FromDays(7);
        var (all, bySource, worst) = History.Errors(DateTime.UtcNow - span);
        // the ends backfill relied on, beside the sizes and durations (scheduling.md §13, E4)
        var projection = args.Switches.Contains("--projection")
            ? ProjectionErrors.Of(Store.LoadHistory(r => r.Passed is not null || r.ProjectedStartUtc is not null), DateTime.UtcNow - span)
            : null;
        static void Stats(System.Text.Json.Utf8JsonWriter w, History.ErrorStats s)
        {
            w.WriteNumber("runs", s.Runs);
            w.WriteNumber("memRatioP50", s.MemRatioP50);
            w.WriteNumber("memRatioP90", s.MemRatioP90);
            w.WriteNumber("underShare", s.UnderShare);
            w.WriteNumber("wallRatioP50", s.WallRatioP50);
            w.WriteNumber("wallRatioP90", s.WallRatioP90);
            w.WriteNumber("bookedMb", s.BookedMb);
            w.WriteNumber("predictedMb", s.PredictedMb);
            w.WriteNumber("usedMb", s.UsedMb);
        }
        if (args.Switches.Contains("--json"))
        {
            using var ms = new MemoryStream();
            using (var w = new System.Text.Json.Utf8JsonWriter(ms))
            {
                w.WriteStartObject();
                w.WriteNumber("schema", 1);
                w.WriteNumber("sinceSeconds", span.TotalSeconds);
                if (all is null) w.WriteNull("all");
                else { w.WriteStartObject("all"); Stats(w, all); w.WriteEndObject(); }
                w.WriteStartObject("bySource");
                foreach (var (src, st) in bySource.OrderBy(x => x.Key, StringComparer.Ordinal)) { w.WriteStartObject(src); Stats(w, st); w.WriteEndObject(); }
                w.WriteEndObject();
                w.WriteStartArray("worst");
                foreach (var k in worst) { w.WriteStartObject(); w.WriteString("key", k.Key); Stats(w, k.Stats); w.WriteEndObject(); }
                w.WriteEndArray();
                if (projection is not null) ProjectionErrors.WriteJson(w, projection);
                w.WriteEndObject();
            }
            Console.WriteLine(System.Text.Encoding.UTF8.GetString(ms.ToArray()));
            return 0;
        }
        if (projection is not null) foreach (var l in ProjectionErrors.Lines(projection)) Console.WriteLine(l);
        if (all is null) { Console.WriteLine($"no run with a prediction filed in the last {Canon.Duration(span)}"); return 0; }
        string Line(History.ErrorStats s) =>
            $"{s.Runs} runs: peak/predicted p50 {s.MemRatioP50:0.00} p90 {s.MemRatioP90:0.00}, {s.UnderShare:P0} outgrew it; " +
            $"duration/predicted p50 {s.WallRatioP50:0.00} p90 {s.WallRatioP90:0.00}; booked {Canon.Mem(s.BookedMb)}, used {Canon.Mem(s.UsedMb)}";
        Console.WriteLine($"last {Canon.Duration(span)}: {Line(all)}");
        foreach (var (src, st) in bySource.OrderBy(x => x.Key, StringComparer.Ordinal)) Console.WriteLine($"  {src,-7} {Line(st)}");
        if (worst.Count > 0) Console.WriteLine("furthest off:");
        foreach (var k in worst) Console.WriteLine($"  {k.Key}: {Line(k.Stats)}");
        return 0;
    }

    static int CmdQueue(string[] argv)
    {
        var args = ReadReportArgs("queue", argv, ["--json"], positionals: 1, valued: ["--cores", "--mem", "--slots", "--probe-labels"]);
        var probeLabels = args.Values.TryGetValue("--probe-labels", out var pl) ? new SortedDictionary<string, string>(StringComparer.Ordinal) : null;
        foreach (var kv in pl?.Split(',', StringSplitOptions.RemoveEmptyEntries) ?? []) Labels.AddFlag(probeLabels!, kv);
        int? slots = args.Values.TryGetValue("--slots", out var sl) ? ParseSlotsFlag(sl) : null;
        double? cores = null;
        long? memMb = null;
        if (args.Values.TryGetValue("--cores", out var c))
            cores = double.TryParse(c, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var v) && v > 0 && double.IsFinite(v)
                ? v
                : throw new FormatException($"bad --cores \"{c}\": expected a number of cores above zero");
        if (args.Values.TryGetValue("--mem", out var m))
            memMb = Caps.ParseMemMb(m) is { } mb and > 0 ? mb
                : throw new FormatException($"bad --mem \"{m}\": expected megabytes, or a size such as 512m or 2g");
        // a queue named is read whole or refused, as a run naming it is
        IReadOnlyList<NamedQueue> queues = args.Positionals is [var name] ? [Config.Queue(name)] : Config.MachineQueues();

        Reaper.Sweep(Retention(), quiet: true);
        var all = Store.LoadLive();
        using var look = Look.Open(all);
        var now = DateTime.UtcNow;
        var surface = Capacity.Current();
        // A surface that shares its machine publishes its host's load here too, not only at an admission:
        // a Windows surface where nothing admits (its CI jobs are booked from the WSL side) otherwise never
        // published, and the WSL peer charged the Windows host's own load as none (beagle-ab and build1,
        // 2026-12-05). A periodic `tman queue` on such a surface keeps the reading fresh.
        if (surface.Physical is not null) HostLoad.Publish(all, now, surface.Peer?.Reachable ?? false);
        var snapshots = queues.Select(q => QueueReport.Take(q, all, cores, memMb, now, slots, surface, probeLabels)).ToList();
        // the classes of runs and their ceilings, judged as a pass judges them (a class drains past the machine's backfill-until)
        var classes = RunClass.Report(Config.MachineClasses(), all, now, Admission.BackfillUntil(Config.MachineSwitches().BackfillUntil));
        IReadOnlyList<string> errors = [.. Config.MachineConfigErrors(), .. WindowGrant.Ignored() is { } ignored ? new[] { ignored } : []];
        if (args.Switches.Contains("--json"))
            Console.WriteLine(QueueReport.Json(snapshots, args.Filter, now, surface, classes, errors));
        else if (snapshots.Count == 0)
        {
            foreach (var e in errors) Console.WriteLine($"config error: {e}");
            Console.WriteLine($"no queues declared in {Config.MachineConfigPath}");
        }
        else
            Console.WriteLine(QueueReport.Text(snapshots, args.Filter, now, classes, errors, surface));
        return 0;
    }

    /// <summary>
    /// `tman watch --json [--queue Q] [--label K=V]...`: the store as an NDJSON stream of changes
    /// (see <see cref="Watch"/>), until Ctrl+C or the reader goes away; both end it with exit 0.
    /// </summary>
    static async Task<int> CmdWatch(string[] argv)
    {
        var args = ReadReportArgs("watch", argv, ["--json"], positionals: 0, valued: ["--queue"]);
        if (!args.Switches.Contains("--json"))
            throw new FormatException("watch prints NDJSON for a program to read; give --json");
        args.Values.TryGetValue("--queue", out var queue);
        // a queue named is checked, as a run naming it is: a typo would otherwise watch nothing forever
        if (queue is not null) _ = Config.Queue(queue);
        Reaper.Sweep(Retention(), quiet: true);
        using var interrupt = new CancellationTokenSource();
        ConsoleCancelEventHandler onCancel = (_, e) => { e.Cancel = true; interrupt.Cancel(); };
        Interrupt.Listen(onCancel);
        try { return await Watch.Run(queue, args.Filter, Console.Out, interrupt.Token); }
        finally { Interrupt.Unlisten(onCancel); }
    }

    /// <summary>
    /// `tman probe`: the verdict is the exit code (0 mine, 1 gone, 3 not mine) and is also printed,
    /// so a caller can branch on either. It does not sweep — it is a read-only question and must not
    /// change what it is asked about.
    /// </summary>
    static int CmdProbe(string[] argv)
    {
        const string usage = "usage: tman probe --pid <pid> [--start-ticks <ticks>]";
        int? pid = null;
        long? ticks = null;
        for (var i = 0; i < argv.Length; i++)
        {
            string Next() => ++i < argv.Length ? argv[i] : throw new FormatException(usage);
            switch (argv[i])
            {
                case "--pid": pid = int.TryParse(Next(), out var p) ? p : throw new FormatException(usage); break;
                case "--start-ticks": ticks = long.TryParse(Next(), out var t) ? t : throw new FormatException(usage); break;
                default: throw new FormatException(usage);
            }
        }
        if (pid is null) throw new FormatException(usage);
        if (ticks is not null && !OperatingSystem.IsLinux())
            throw new FormatException("--start-ticks is recorded on Linux only; probe by --pid alone here");

        var verdict = ProcUtil.Probe(pid.Value, ticks);
        switch (verdict)
        {
            case ProcessIdentity.Mine: Console.WriteLine("mine"); return 0;
            case ProcessIdentity.Gone: Console.WriteLine("gone"); return 1;
            default: Console.WriteLine("not-mine"); return 3;
        }
    }

    /// <summary>The reason a run ended by `tman kill` records, before the requester's own `--reason`.</summary>
    const string KilledViaKill = "killed via tman kill";

    static int CmdKill(string[] argv)
    {
        Reaper.Sweep(Retention(), quiet: true);
        // a flag that is not understood is refused, not skipped: `kill all --<something>` read as
        // `kill all` kills the runs the caller was trying to exclude
        string? why = null;
        var rest = new List<string>();
        for (var i = 0; i < argv.Length; i++)
        {
            if (argv[i] != "--reason") { rest.Add(argv[i]); continue; }
            if (i + 1 >= argv.Length || string.IsNullOrWhiteSpace(argv[i + 1]))
                throw new FormatException("--reason needs the text to record with the kill");
            why = argv[++i];
        }
        var unknown = rest.FirstOrDefault(a => a.StartsWith("--") && a is not ("--everywhere" or "--queued" or "--if-exists" or "--now"));
        if (unknown is not null) throw new FormatException($"unknown flag {unknown}");
        var everywhere = rest.Contains("--everywhere");
        var queuedOnly = rest.Contains("--queued");
        var ifExists = rest.Contains("--if-exists");
        var atOnce = rest.Contains("--now");
        var targets = rest.Where(a => a is not ("--everywhere" or "--queued" or "--if-exists" or "--now")).ToList();
        if (queuedOnly && (targets.Count != 1 || targets[0] == "all"))
            throw new FormatException("--queued takes one run by id or name: it answers whether that run was taken out of line");
        // --queued already answers "nothing was taken out of line" with its own exit 3; tolerating that would
        // make its exit 0 lie about the one thing it exists to say
        if (queuedOnly && ifExists)
            throw new FormatException("--if-exists does not go with --queued: its exit 3 already says nothing was taken out of line");
        // the requester says why, and the killed run's record keeps it: a supervisor reading the
        // record learns who stopped its run without guessing from the exit code alone
        var killReason = why is null ? KilledViaKill : $"{KilledViaKill}: {why}";
        if (targets.Count == 0) throw new FormatException("kill requires <id|name|all>");
        if (everywhere && targets.Any(t => t != "all"))
            throw new FormatException("--everywhere only goes with `all`; a run named by id is killed wherever it is");
        // checked before anything is killed: an agent has no terminal, so for it this is a refusal
        // however the rest of the command reads
        if (everywhere && !Scope.HasControllingTerminal())
            throw new KnownError(
                "`kill all --everywhere` kills every run on this machine, other projects' and sessions' included, and needs a terminal",
                [
                    "This process has no controlling terminal, so it will not do that.",
                    "To kill only your own runs: tman kill all",
                    "To kill everything, a person runs this from a terminal: tman kill all --everywhere",
                ],
                Runner.ExitRefused);

        var callerRoot = Scope.CurrentProjectRoot();
        var callerSession = Scope.CurrentSession();
        var killed = 0;
        var failed = 0;
        var absent = new List<string>();
        var spared = new List<RunRecord>();
        foreach (var target in targets)
        {
            var live = Reaper.LiveRuns();
            List<RunRecord> matches;
            if (target == "all")
            {
                matches = live.Where(r => everywhere || Scope.Contains(r, callerRoot, callerSession)).ToList();
                spared.AddRange(live.Except(matches));
            }
            else matches = live.Where(r => r.Matches(target)).ToList();

            if (queuedOnly) return TakeOutOfLine(target, matches, killReason);
            // `all` is a sweep of whatever is live, so an empty one has done all it was asked; a run named
            // by id or name that matches nothing is a typo or a run that already ended, and says so
            if (matches.Count == 0 && target != "all") absent.Add(target);
            foreach (var r in matches)
            {
                // an id is deliberate, so it is honoured; the owner is named so it is never a surprise
                var owner = target != "all" && !Scope.Contains(r, callerRoot, callerSession)
                    ? $" — outside this scope, belonging to {Scope.Describe(r)}"
                    : "";
                Console.WriteLine($"tman: killing {r.Name ?? r.Id} (pid {r.Pid}){owner}");
            }
            var ended = Reaper.KillRuns(matches, killReason, atOnce).Count(done => done);
            killed += ended;
            failed += matches.Count - ended;
        }
        if (spared.Count > 0)
            Console.WriteLine(
                $"tman: left {spared.Count} live run(s) of other projects or sessions alone " +
                "(see `tman list`; kill one by id, or a person can run `tman kill all --everywhere`)");
        if (killed == 0 && failed == 0) Console.WriteLine("no matching live runs");
        else foreach (var t in absent) Console.Error.WriteLine($"tman: no live run matches '{t}'");
        // a run that is still partly alive is not killed, and a script checking the exit must see that
        if (failed > 0) return 1;
        // "killed" and "there was nothing to kill" used to share exit 0, so a typo'd id read as done
        return absent.Count > 0 && !ifExists ? ExitNothingToKill : 0;
    }

    /// <summary>`tman restart`: each named service is asked to end, as `tman kill` asks it, and started again in the same run.</summary>
    static int CmdRestart(string[] argv)
    {
        if (argv.FirstOrDefault(a => a.StartsWith('-')) is { } flag) throw new FormatException($"unknown flag {flag}");
        if (argv.Length == 0) throw new FormatException("restart requires <id|name>");
        Reaper.Sweep(Retention(), quiet: true);
        var (absent, failed) = (false, false);
        foreach (var target in argv)
        {
            var matches = Reaper.LiveRuns().Where(r => r.Matches(target)).ToList();
            if (matches.Count == 0)
            {
                Console.Error.WriteLine($"tman: no live run matches '{target}'");
                absent = true;
            }
            foreach (var r in matches) failed |= !ServiceKeeper.Restart(r);
        }
        return failed ? 1 : absent ? ExitNothingToKill : 0;
    }

    /// <summary>
    /// `tman kill` named a run (by id, prefix or name) that matched no live run: it has already ended or never
    /// existed. The same code `--queued` gives when nothing was taken out of line — in both, nothing was done.
    /// `--if-exists` turns it back into 0 for a caller to whom an already-ended run is success.
    /// </summary>
    const int ExitNothingToKill = 3;

    /// <summary>
    /// `kill --queued`: ends one run only if it has not been admitted, for a caller that will start the same work
    /// somewhere else and must never have two of it. Admission is written under the queue's gate, and so is this
    /// decision: either the request is down before any pass can admit the run, or the run was admitted and is
    /// left alone. Exit 0 says it never started and never will. Anything else says do not start it again.
    /// </summary>
    /// <summary>
    /// Changes waiting runs' records under their queue's gate, as the arbiter does, then wakes the line. <paramref name="targets"/>
    /// are ids or names, or <c>--label K=V</c> pairs that match every waiting run carrying them. Returns the exit code.
    /// </summary>
    /// <param name="refuses">Judges one run under the gate before it is changed; a run it returns a refusal for is left as it is.</param>
    static int ChangeWaiters(string verb, List<string> targets, Action<RunRecord> change, Func<RunRecord, string> said, bool json,
        Func<RunRecord, (Admission.StartNowDelay Delay, DateTime? FitsUtc)?>? refuses = null, bool fullId = false)
    {
        Reaper.Sweep(Retention(), quiet: true);
        var labels = new Dictionary<string, string>(StringComparer.Ordinal);
        var names = new List<string>();
        for (var i = 0; i < targets.Count; i++)
        {
            if (targets[i] != "--label") { names.Add(targets[i]); continue; }
            if (i + 1 >= targets.Count || targets[i + 1].Split('=', 2) is not [{ Length: > 0 } k, var v])
                throw new FormatException("--label takes K=V");
            labels[k] = v;
            i++;
        }
        if (names.Count == 0 && labels.Count == 0) throw new FormatException($"{verb} needs a run id or name, or --label K=V");
        var waiting = Store.LoadLive().Where(r => r is { State: RunState.Queued, AdmittedUtc: null, Queue: not null } && (!fullId || r.Id == names[0])).ToList();
        var matches = waiting.Where(r => names.Any(r.Matches) || (labels.Count > 0 && Labels.Match(r.Labels, labels))).ToList();
        var done = new List<RunRecord>();
        var refused = new List<(RunRecord Run, Admission.StartNowDelay Delay, DateTime? FitsUtc)>();
        foreach (var r in matches)
        {
            using var gate = Admission.ClaimGate(Admission.QueueKey(r.Queue!), TimeSpan.FromSeconds(5));
            if (gate is null) { Console.Error.WriteLine($"tman: queue '{r.Queue}' is busy; {r.Id} was left as it is"); continue; }
            if (Store.Load(r.Id) is not { State: RunState.Queued, AdmittedUtc: null } now) continue;
            if (refuses?.Invoke(now) is { } no) { refused.Add((now, no.Delay, no.FitsUtc)); continue; }
            change(now);
            if (Store.SaveIfStill(now, d => d is { State: RunState.Queued, AdmittedUtc: null })) done.Add(now);
        }
        foreach (var q in done.Select(r => r.Queue!).Distinct(StringComparer.Ordinal)) Store.TouchQueue(Admission.QueueKey(q));
        if (json)
        {
            using var ms = new MemoryStream();
            using (var w = new System.Text.Json.Utf8JsonWriter(ms))
            {
                w.WriteStartObject();
                w.WriteNumber("schema", 1);
                w.WriteStartArray("changed");
                foreach (var r in done)
                {
                    w.WriteStartObject();
                    w.WriteString("id", r.Id);
                    JsonReport.String(w, "name", r.Name);
                    JsonReport.String(w, "queue", r.Queue);
                    w.WriteNumber("priority", Admission.PriorityOf(r));
                    JsonReport.Time(w, "startNowAt", r.StartNowUtc);
                    if (refuses is not null) w.WriteBoolean("startNowGranted", r.StartNowGranted == true);
                    w.WriteEndObject();
                }
                w.WriteEndArray();
                if (refuses is not null) Refusals(w, refused);
                w.WriteEndObject();
            }
            Console.WriteLine(System.Text.Encoding.UTF8.GetString(ms.ToArray()));
        }
        else foreach (var r in done) Console.WriteLine($"tman: {r.Name ?? r.Id} ({r.Id}): {said(r)}");
        foreach (var (r, delay, fits) in refused)
            Console.Error.WriteLine($"tman: {r.Name ?? r.Id} ({r.Id}): {Arbiter.DescribeDelay(delay, DateTime.UtcNow)}. It keeps its place in line"
                + (fits is { } at ? $" and is expected to fit in {Canon.Duration(TimeSpan.FromSeconds(Math.Max(0, Math.Round((at - DateTime.UtcNow).TotalSeconds))))}." : "."));
        if (done.Count > 0) return 0;
        if (refused.Count > 0) return ExitRefused;
        Console.Error.WriteLine($"tman: no waiting run matches {string.Join(" ", targets)}");
        return ExitNotQueued;
    }

    static void Refusals(System.Text.Json.Utf8JsonWriter w, List<(RunRecord Run, Admission.StartNowDelay Delay, DateTime? FitsUtc)> refused)
    {
        var now = DateTime.UtcNow;
        w.WriteStartArray("refused");
        foreach (var (r, delay, fits) in refused)
        {
            w.WriteStartObject();
            w.WriteString("id", r.Id);
            JsonReport.String(w, "name", r.Name);
            w.WriteString("why", Arbiter.DescribeDelay(delay, now));
            w.WriteStartObject("delays");
            w.WriteString("id", delay.Waiter.Id);
            JsonReport.String(w, "name", delay.Waiter.Name);
            w.WriteNumber("waitedSeconds", Math.Round((now - delay.Waiter.QueuedUtc!.Value).TotalSeconds, 1));
            JsonReport.Time(w, "startsAt", delay.StartUtc, now);
            JsonReport.Time(w, "wouldStartAt", delay.WouldStartUtc, now);
            w.WriteEndObject();
            JsonReport.Time(w, "fitsAt", fits, now);
            w.WriteEndObject();
        }
        w.WriteEndArray();
    }

    /// <summary>`tman prio &lt;id|name|--label K=V&gt;... &lt;n&gt;`: a waiting run's priority, -9 to 9 (Admission.PriorityOf).</summary>
    static int CmdPrio(string[] argv)
    {
        var json = argv.Contains("--json");
        var rest = argv.Where(a => a != "--json").ToList();
        if (rest.Count < 2 || !int.TryParse(rest[^1], System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out var n)
            || Math.Abs(n) > Admission.MaxPriority)
            throw new FormatException($"usage: tman prio <id|name|--label K=V>... <n>, n from -{Admission.MaxPriority} to {Admission.MaxPriority}");
        return ChangeWaiters("prio", rest[..^1], r => r.Priority = n,
            r => $"priority {n} ({Canon.Duration(Admission.PriorityStep * Math.Abs(n))} {(n >= 0 ? "ahead" : "behind")} its join time)", json);
    }

    /// <summary>
    /// `tman start-now &lt;id|name|--label K=V&gt;... [--reason R] [--grant -]`: start past the line on the room the machine really has
    /// (Measured), but past a protected waiter only on the window's grant, read from stdin (scheduling.md §3 S6, §14 O4).
    /// </summary>
    static int CmdStartNow(string[] argv)
    {
        var json = argv.Contains("--json");
        var rest = new List<string>();
        string? reason = null;
        var grantOnStdin = false;
        for (var i = 0; i < argv.Length; i++)
        {
            if (argv[i] == "--json") continue;
            if (argv[i] == "--grant")
            {
                // never as an argument: `ps` shows those
                if (i + 1 >= argv.Length || argv[++i] != "-") throw new FormatException("--grant takes -: the window's grant is read from stdin");
                grantOnStdin = true;
                continue;
            }
            if (argv[i] == "--reason") { reason = i + 1 < argv.Length ? argv[++i] : throw new FormatException("--reason needs the text"); continue; }
            rest.Add(argv[i]);
        }
        var by = $"{Environment.UserName}{(reason is null ? "" : ": " + reason)}";
        if (grantOnStdin && (rest.Count != 1 || rest[0] == "--label")) throw new FormatException("--grant is for one run, named by its full id");
        var grant = grantOnStdin ? WindowGrant.Read(Console.In) : null;
        var limited = WindowGrant.KeyInstalled();
        if (WindowGrant.Ignored() is { } ignored) Console.Error.WriteLine($"tman: {ignored}");
        // a grant that proves nothing leaves an ordinary request, and says so
        bool Granted(RunRecord r)
        {
            if (!grantOnStdin) return false;
            if (WindowGrant.Refusal(grant, WindowGrant.StartNow, r.Id, DateTime.UtcNow) is not { } why) return true;
            Console.Error.WriteLine($"tman: the window's grant was not accepted: {why}. {r.Id} is asked for as by any other caller");
            return false;
        }
        var granted = false;
        return ChangeWaiters("start-now", rest,
            r =>
            {
                // the user's own request stands, whoever asks after it
                if (r is { StartNowUtc: not null, StartNowGranted: true } && !granted) return;
                (r.StartNowUtc, r.StartNowBy, r.StartNowGranted, r.StartNowRefused) = (DateTime.UtcNow, granted ? "window" : by, granted ? true : null, null);
            },
            _ => "asked to start now; it starts at the next pass if the room the machine really has fits it (tman queue says what it waits on)", json,
            r =>
            {
                granted = Granted(r);
                if (granted || !limited || r is { StartNowUtc: not null, StartNowGranted: true }) return null;
                var now = DateTime.UtcNow;
                (Admission.StartNowDelay Delay, DateTime? FitsUtc)? judged = null;
                try { judged = Arbiter.StartNowWouldDelay(r.Id, r.Queue!, now); }
                catch (Exception e) { Measured.Fault("start-now-limit", e, now); }   // the pass judges it again
                if (judged is not { } no) return null;
                var asked = r.StartNowBy;
                r.StartNowBy = by;
                Arbiter.LogDelay("start-now-refused", r, no.Delay, Measured.Settings().Mode, null, now);
                r.StartNowBy = asked;
                return no;
            }, fullId: grantOnStdin);
    }

    static int TakeOutOfLine(string target, List<RunRecord> matches, string reason)
    {
        if (matches.Count != 1)
        {
            Console.Error.WriteLine($"tman: {matches.Count} live runs match {target}; none was taken out of line");
            return ExitNotQueued;
        }
        var r = matches[0];
        if (r.Queue is { } queue)
        {
            using var gate = Admission.ClaimGate(Admission.QueueKey(queue), TimeSpan.FromSeconds(5));
            if (gate is null)
            {
                Console.Error.WriteLine($"tman: queue '{queue}' is busy; {r.Id} was left as it is");
                return 1;
            }
            if (Store.Load(r.Id) is not { State: RunState.Queued, AdmittedUtc: null })
            {
                Console.WriteLine($"tman: {r.Name ?? r.Id} is no longer waiting; left alone");
                return ExitNotQueued;
            }
            // under the gate: every pass reads this before it admits the run
            Store.RequestKill(r.Id, reason);
        }
        else
        {
            Console.WriteLine($"tman: {r.Name ?? r.Id} waits in no machine queue; left alone");
            return ExitNotQueued;
        }
        Console.WriteLine($"tman: taking {r.Name ?? r.Id} out of line");
        return Reaper.KillRun(r, reason) ? 0 : 1;
    }

    /// <summary>`kill --queued` on a run that is admitted, running or gone: nothing was done.</summary>
    const int ExitNotQueued = 3;

    /// <summary>`start-now` on a run that would delay a protected waiter: it keeps its place in line.</summary>
    const int ExitRefused = 5;

    static int CmdClean(string[] argv)
    {
        TakesOnly("clean", argv, []);
        var retain = Retention();
        var swept = Reaper.Sweep(retain, containersNow: true);
        Console.WriteLine(
            $"tman: reaped {swept.Reaped.Count} orphan(s), removed {swept.RemovedContainers.Count} container(s), " +
            $"pruned {swept.Pruned} record(s) older than {Canon.Duration(retain)}");
        Console.WriteLine($"tman: {StorageReport.Describe(Tman.Retention.ThisProcess)}");
        return 0;
    }

    static int CmdStatus(string[] argv)
    {
        TakesOnly("status", argv, ["--json"], positionals: 1);
        Reaper.Sweep(Retention(), quiet: true);
        var target = argv.FirstOrDefault(a => !a.StartsWith("--"));
        var live = Reaper.LiveRuns();

        if (target is null)
        {
            var counts = Store.LoadHistory().GroupBy(r => r.State).ToDictionary(g => g.Key, g => g.Count());
            Console.WriteLine($"live: {live.Count}");
            var admitted = live.Where(r => r.AdmittedUtc is not null);
            Console.WriteLine(Admission.UnattributedLoad(admitted) is { } outside
                ? $"unattributed: {outside.Cores:0.#} cores, {Canon.Mem(outside.MemMb)} (host load no admitted run accounts for)"
                : "unattributed: not measured on this platform");
            foreach (var (state, count) in counts.OrderBy(kv => kv.Key.ToString()))
                Console.WriteLine($"{StateLabel(state)}: {count}");
            return 0;
        }

        var r = Reaper.Resolve(target);
        if (r is null) { Console.Error.WriteLine($"tman: no run '{target}'"); return Runner.ExitNotFound; }
        if (argv.Contains("--json"))
        {
            Console.WriteLine(RunRecordReport.ToJson(r));
            return 0;
        }
        PrintRunDetail(r);
        return 0;
    }

    static string StateLabel(RunState state) => state.ToString().ToLowerInvariant();

    /// <summary>The state, with a named-queue waiter's place in line: `queued #2`.</summary>
    static string StateLabel(RunRecord r, IEnumerable<RunRecord> all) =>
        Admission.Position(r, all) is { } position
            ? (r.Reserve && Admission.ReservationHolder(r.Queue!, all)?.Id == r.Id ? "reserving" : StateLabel(r.State)) + $" #{position}"
        // held by its max-cpu quota this second: slow because limited, not stuck
        : ServiceKeeper.StateOf(r) is "waiting-to-restart" ? "restarting"
        : ServiceKeeper.StateOf(r) is "recycling" ? "recycling"
        : r.State == RunState.Running && (r.ThrottledNow || r.MemThrottledNow) ? "throttled"
        : StateLabel(r.State);

    /// <summary>A run that never had a child — queued, or unable to start — has no pid to show.</summary>
    static string PidLabel(RunRecord r) => r.Pid == 0 ? "-" : r.Pid.ToString();

    static void PrintRunDetail(RunRecord r)
    {
        var now = DateTime.UtcNow;
        void Row(string label, string? value)
        {
            if (!string.IsNullOrEmpty(value)) Console.WriteLine($"{label + ":",-12}{value}");
        }

        Row("id", r.Id);
        Row("name", r.Name);
        Row("state", StateLabel(r.State) + (r.ExitCode is { } ec ? $" (exit {ec})" : ""));
        Row("outcome", RunOutcome.Of(r) is { } o
            ? o.Outcome + (o.Cause is { } why ? $" ({why}{(o.CancelledBy is { } by ? $", by {by}" : "")})" : "")
            : null);
        Row("command", Canon.CommandLine(r.Command, r.Args, full: true));
        Row("cwd", r.Cwd);
        Row("bucket", r.Group);
        Row("queue", r.Queue is null ? null
            : Admission.Position(r, Store.LoadLive()) is { } position ? $"{r.Queue} (position {position})" : r.Queue);
        Row("admitted", r.AdmittedUtc is null ? null
            : $"{r.AdmittedCores:0.#} cores, {Canon.Mem(r.AdmittedMemMb ?? 0)}" +
              (r.CappedFromCores is { } from ? $" (held to them; predicted {from:0.#})" : "") +
              (r.Exclusive ? ", exclusive" : "") + (r.Service ? ", service" : "") +
              (r.QueuedSeconds is { } qs ? $" (queued {Canon.Duration(TimeSpan.FromSeconds(qs))})" : ""));
        Row("parent", r.ParentId);
        Row("within", r.WithinRun);
        Row("wrapper", r.WrapperId);
        Row("outer", r.OuterId);
        Row("pid", $"{PidLabel(r)} (runner {r.RunnerPid})");
        Row(r.State == RunState.Queued ? "waiting" : "started", $"{r.StartedUtc:u} ({Canon.Duration(now - r.StartedUtc)} ago)");
        Row("heartbeat", $"{r.HeartbeatUtc:u} ({Canon.Duration(now - r.HeartbeatUtc)} ago)");
        Row("peak mem", Canon.Mem(r.PeakMemMb));
        Row("caps", DescribeCaps(r.Caps));
        Row("ceiling", r.Ceiling is null ? null : $"{r.Ceiling} (the machine's run-ceiling)");
        Row("limits", r.BookingLimit is null ? null : r.BookingLimit + (r.LimitWouldKill == true ? "; enforcing would have ended this run" : ""));
        Row("cpus", r.Cpus is null ? null : string.Join(",", r.Cpus));
        Row("cpu limit", CpuLimitLabel(r));
        Row("killed", r.KillReason);
        // what went, then what is still owed: a reap the docker backoff deferred
        Row("containers", string.Join("; ", new[]
        {
            r.RemovedContainers is { Length: > 0 } names ? "removed " + string.Join(", ", names) : null,
            Containers.Pending(r, Store.LoadLive()),
        }.OfType<string>()));
    }

    /// <summary>`tman status`'s line on what holds the run to max-cpu and how hard; null when nothing does.</summary>
    internal static string? CpuLimitLabel(RunRecord r)
    {
        if (r.CpuLimitCores is not { } cores) return null;
        var by = r.CpuLimitedBy switch
        {
            "scope" => "systemd scope",
            "cgroup" => "cgroup",
            "enclosing" => "the cgroup it runs in",
            "job" => "job object",
            var other => other,
        };
        var label = $"{cores:0.##} cores ({by})";
        if (r.ThrottledPeriods is { } n)
            label += $", throttled {n} periods, {Canon.Duration(TimeSpan.FromSeconds(r.ThrottledSeconds ?? 0))}";
        return r.ThrottledNow ? label + " — throttled now" : label;
    }

    internal static string DescribeCaps(Caps c)
    {
        var parts = new List<string>();
        if (c.MaxTime is { } mt) parts.Add($"max-time {Canon.Duration(mt)}");
        if (c.Stall is { } st) parts.Add($"stall {Canon.Duration(st)}");
        if (c.MaxMemMb is { } mm) parts.Add($"max-mem {Canon.Mem(mm)}");
        if (c.MaxCpuPct is { } mc) parts.Add($"max-cpu {mc:0.#}%" + (c.KillsOnCpu() ? " (kill)" : ""));
        if (c.MaxParallel is { } mp) parts.Add($"max-parallel {mp}");
        if (c.LimitCpus is { } lc) parts.Add($"limit-cpus {lc}");
        if (c.LimitMemMb is { } lm) parts.Add($"limit-mem {Canon.Mem(lm)}");
        return parts.Count == 0 ? "none" : string.Join(", ", parts);
    }

    internal static int CmdInit(string[] argv)
    {
        TakesOnly("init", argv, ["--shims", "--gitignore"]);
        var dir = WorkFolder.Here();
        var path = Path.Combine(dir, Config.FileName);
        var withShims = argv.Contains("--shims");
        var withGitignore = argv.Contains("--gitignore");

        if (File.Exists(path))
        {
            Console.WriteLine($"tman: {Config.FileName} already exists");
        }
        else
        {
            File.WriteAllText(path, RenderConfig(DetectAliases(dir)));
            Console.WriteLine($"tman: wrote {path}");
        }

        // Shims call into the config on disk, so they are named after its aliases — a kept config's
        // aliases are not what detection would scaffold today. A config with none still gets a
        // `test` shim, which fails naming the undefined alias until one is written.
        var aliases = Config.Load(dir)!.Aliases.Values.Select(a => a.Name).ToList();
        var names = aliases.Count > 0 ? aliases : ["test"];
        if (withShims)
        {
            var (written, skipped) = Shim.Generate(dir, names);
            foreach (var p in written)
                Console.WriteLine($"tman: wrote shim {p}");
            foreach (var p in skipped)
                Console.WriteLine($"tman: skipped shim {p} (path already exists; use 'tman run' instead)");
        }
        if (withGitignore && Shim.AppendGitignore(dir, names))
            Console.WriteLine("tman: updated .gitignore");
        return 0;
    }

    /// <summary>
    /// Claude Code PreToolUse hook: request JSON on stdin, response JSON on stdout. It never
    /// returns 2 (the only blocking exit code) and never propagates an exception, because a hook
    /// that cannot decide must let the user's command through unchanged.
    /// </summary>
    static int CmdHook(string[] argv)
    {
        var evt = argv.FirstOrDefault();
        if (evt != "pretooluse")
        {
            Console.Error.WriteLine($"tman: unknown hook event '{evt ?? ""}' (expected 'pretooluse')");
            return Runner.ExitNotFound;
        }
        try
        {
            var response = Hook.Render(
                Console.In.ReadToEnd(), Environment.GetEnvironmentVariable(Runner.ParentIdEnvVar));
            if (response.Length > 0) Console.Out.Write(response);
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"tman: hook error, command left unsupervised: {e.Message}");
        }
        return 0;
    }

    internal sealed record DetectedAlias(string Name, string Command, string[] Args);

    /// <summary>
    /// Prints the help <paramref name="topic"/> names: "" for the overview, a built-in command, or
    /// an alias of the nearest .tman.kdl. A name that is none of these is refused like any unknown
    /// command, so a typo is not answered with the overview as though it were a request for it.
    /// </summary>
    static int PrintHelp(string topic)
    {
        if (topic.Length == 0) { Console.WriteLine(Help.Overview()); return 0; }
        if (Help.Find(topic) is { } command) { Console.WriteLine(Help.For(command)); return 0; }
        var config = Config.Load();
        if (config is not null && config.Aliases.TryGetValue(topic, out var alias))
        {
            Console.WriteLine(Help.ForAlias(alias, config));
            return 0;
        }
        throw new FormatException($"no command or alias '{topic}' to describe (tman help lists the commands)");
    }

    /// <summary>
    /// The arguments of a report command — `list`, `queue`: its switches, the flags in
    /// <paramref name="valued"/> with their values, the `--label K=V` filter (every pair must match),
    /// and up to <paramref name="positionals"/> positional arguments. Refused whole, as
    /// <see cref="TakesOnly"/> refuses, when any is not one the command takes.
    /// </summary>
    static ReportArgs ReadReportArgs(string command, string[] argv, string[] switches, int positionals, string[]? valued = null)
    {
        var args = new ReportArgs();
        for (var i = 0; i < argv.Length; i++)
        {
            var a = argv[i];
            if (switches.Contains(a)) { args.Switches.Add(a); continue; }
            if (a == "--label" || (valued?.Contains(a) ?? false))
            {
                if (i + 1 >= argv.Length) throw new FormatException($"flag {a} requires a value");
                if (a == "--label") Labels.AddFlag(args.Filter, argv[++i]);
                else args.Values[a] = argv[++i];
                continue;
            }
            if (a.StartsWith('-')) throw new FormatException($"unknown flag {a} for '{command}' (see tman {command} --help)");
            if (args.Positionals.Count >= positionals)
                throw new FormatException($"unexpected argument '{a}' for '{command}' (see tman {command} --help)");
            args.Positionals.Add(a);
        }
        return args;
    }

    sealed class ReportArgs
    {
        public HashSet<string> Switches { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, string> Values { get; } = new(StringComparer.Ordinal);
        public SortedDictionary<string, string> Filter { get; } = new(StringComparer.Ordinal);
        public List<string> Positionals { get; } = [];
    }

    /// <summary>
    /// Refuses any argument <paramref name="command"/> does not take. A flag that is skipped rather
    /// than refused is a request silently ignored — `tman init --help` scaffolded a project, and
    /// `tman clean --dry-run` would sweep — so every command reads its arguments whole or not at all.
    /// </summary>
    static void TakesOnly(string command, string[] argv, string[] flags, int positionals = 0)
    {
        var seen = 0;
        foreach (var a in argv)
        {
            if (flags.Contains(a)) continue;
            if (a.StartsWith('-')) throw new FormatException($"unknown flag {a} for '{command}' (see tman {command} --help)");
            if (++seen > positionals)
                throw new FormatException($"unexpected argument '{a}' for '{command}' (see tman {command} --help)");
        }
    }
}
