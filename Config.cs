namespace Tman;

public sealed record AliasDef(
    string Name,
    string Command,
    string[] Args,
    Caps Caps,
    string? Queue = null,
    /// <summary>True when the alias may never run beside another admitted run: a perf audit.</summary>
    bool Exclusive = false,
    /// <summary>The alias's declared expected cost: a floor under what the bucket's history measures.</summary>
    double? ExpectedCores = null,
    long? ExpectedMemMb = null,
    /// <summary>True when the alias joins no queue at all (see README).</summary>
    bool NoQueue = false,
    /// <summary>True when the alias never ends — a dev server or a watch — and books like a hold (see README).</summary>
    bool Service = false,
    /// <summary>When its tman starts a service again (<see cref="ServiceKeeper"/>): never, unless the block says so.</summary>
    string Restart = ServiceKeeper.Never,
    /// <summary>When its tman stops a service and starts it anew by itself; null for never.</summary>
    RecycleRules? Recycle = null);

/// <summary>
/// A queue declared once for the whole machine, which any project's runs can join by name. It
/// budgets the host in cores and memory rather than counting slots, so a run is admitted when the
/// cost it is expected to bear fits beside what is already admitted — a 5 GB suite and a 120 MB
/// single test are not the same claim on the machine.
/// </summary>
public sealed record NamedQueue(
    string Name,
    double Cores,
    long MemMb,
    TimeSpan Timeout,
    double DefaultCores,
    long DefaultMemMb,
    /// <summary>
    /// A count budget (`slots N`): at most this many slot-costing admissions at once, whatever they
    /// cost in cores and memory — an agent is a slot however little CPU it uses. Null when the queue
    /// declares none, and then nothing about the queue counts slots.
    /// </summary>
    int? Slots = null)
{
    /// <summary>
    /// The slots a booking costs when it does not say: one in a queue that counts slots, none in a
    /// queue that does not, so a queue without a slot budget admits exactly as before.
    /// </summary>
    public int DefaultSlots => Slots is null ? 0 : 1;

    /// <summary>
    /// True when the other surface of this machine has work booked (its own admissions, or work it booked to run
    /// here). Never declared: <see cref="Capacity.Effective"/> sets it on the budget a pass judges by. While it is
    /// true the lone-run rule does not apply — a run larger than this surface's budget is admitted only when BOTH
    /// surfaces are idle, since "nothing else is admitted" on one side says nothing about the other.
    /// </summary>
    public bool PeerBusy { get; init; }

    /// <summary>
    /// The cores this surface has left before the other surface's unbooked load comes off, and the most this queue may book whatever that load is.
    /// Null where that load is not known. Never declared, as <see cref="PeerBusy"/>.
    /// </summary>
    public (double Cores, double AtMost)? BeforeOutside { get; init; }

    /// <summary>What <see cref="Cores"/> would be with <paramref name="outside"/> cores of such load; as it is where either is not known.</summary>
    internal double CoresBeside(double? outside) =>
        BeforeOutside is { } b && outside is { } o ? Math.Max(0, Math.Min(b.Cores - o, b.AtMost)) : Cores;

    /// <summary>
    /// What this surface has left of the memory beside work of the other surface that never ends (<see cref="Admission.NeverEnds"/>): now, and
    /// once that surface's other work has ended. Null where no such work is booked. It does not make the peer busy: a run larger than what it
    /// leaves would wait for ever. That run starts alone past the budget, but never past this: the memory such work holds stays held. Not the
    /// queue's own budget, which a lone run passes. Never declared, as <see cref="PeerBusy"/>.
    /// </summary>
    public (long NowMb, long OnceEndedMb)? PeerStays { get; init; }

    /// <summary>
    /// True where a pass may start a run at fewer cores than it asked for (<see cref="Admission.CoreCapped"/> is on and a CPU quota can hold
    /// it there), so that a waiter's earliest start is the one at those cores (<see cref="Admission.AtFewestCores"/>). Never declared: whoever
    /// judges a pass sets it from the machine's switches.
    /// </summary>
    public bool CapsCpu { get; init; }

    /// <summary>The `repo` labels whose runs are never started at fewer cores (`cpu-capped-not`), or null. Never declared, as <see cref="CapsCpu"/>.</summary>
    public IReadOnlySet<string>? NeverCapped { get; init; }

    /// <summary>
    /// True while the pressure gate calls this side slowed, enforced or not (<see cref="PressureState.Slowed"/>): no start takes the booked
    /// cores past the limit then, short of a run that has waited past backfill-until (A9). Never declared, as <see cref="CapsCpu"/>.
    /// </summary>
    public bool Slowed { get; init; }

    /// <summary>
    /// The machine's own account, where this surface shares the machine with another and judges by it (<see cref="MachineMemory"/>).
    /// Never declared: <see cref="Capacity.Effective"/> sets it. Null: the budget above is the whole judgement, as before 0.28.8.
    /// </summary>
    public HostAccount? Machine { get; init; }

    /// <summary>
    /// What the budget becomes once the other surface's work that ends has ended; null where nothing is shared or judged. Never declared:
    /// <see cref="Capacity.Effective"/> sets it, and only <see cref="Admission.StartReachable"/> asks it.
    /// </summary>
    public (double Cores, long MemMb)? Reach { get; init; }

    /// <summary>The machine's `scheduler { backfill-until }`, or null when it does not say (<see cref="Admission.BackfillUntil"/>).</summary>
    public TimeSpan? BackfillUntil { get; init; }

    /// <summary>
    /// The machine's `scheduler { slip-budget }`, or null when it does not say (<see cref="Admission.DefaultSlipBudget"/>);
    /// <see cref="Admission.NoCutoff"/> for "off" (<see cref="Admission.StampCutoff"/>).
    /// </summary>
    public TimeSpan? SlipBudget { get; init; }

    /// <summary>
    /// The machine's `scheduler { pass-cutoff "on" }`: past a draining waiter's cutoff (<see cref="Admission.StampCutoff"/>) a later run passes it only
    /// by fitting beside it. Off, the cutoff only records.
    /// </summary>
    public bool CutoffActs { get; init; }

    /// <summary>The machine's `scheduler { promise-share }`: the share of this queue's memory or cores above which a run reserves without asking; null = none does (<see cref="Admission.ReservesBySize"/>).</summary>
    public double? PromiseShare { get; init; }

    /// <summary>
    /// Whether the memory really free now, on the machine its work runs on, holds a waiter: a fresh reading above the reserve, less what this
    /// pass has started. Null where nothing reads it. Never declared: the pass sets it, and only a start past the core limit that must
    /// not overbook memory asks it (<see cref="Admission.JobHoldStartsBeside"/>).
    /// </summary>
    public Func<RunRecord, bool>? HoldsInFreeMemory { get; init; }

    /// <summary>
    /// Long, because a named queue exists to serialize heavy work across projects and its line can
    /// legitimately be hours deep; bounded, because an unbounded wait hides a queue that is wedged.
    /// </summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromHours(8);

    /// <summary>
    /// The cost assumed for a run the queue has no history for: one core and 1 GiB. Small enough
    /// that several unknown runs share the budget, large enough that a stampede of them is still
    /// bounded — the history the first few runs leave replaces it with the truth.
    /// </summary>
    public static readonly double FallbackCores = 1;
    public static readonly long FallbackMemMb = 1024;
}

public sealed record TmanConfig(
    string FilePath,
    string Dir,
    Caps Defaults,
    IReadOnlyDictionary<string, AliasDef> Aliases,
    string? DefaultQueue = null,
    /// <summary>Expected cost the project declares for runs no alias names; null when it declares none.</summary>
    double? ExpectedCores = null,
    long? ExpectedMemMb = null);

public static class Config
{
    public const string FileName = ".tman.kdl";

    public static string? FindConfigDir(string? startDir = null)
    {
        var dir = new DirectoryInfo(startDir ?? Directory.GetCurrentDirectory());
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, FileName)))
                return dir.FullName;
            dir = dir.Parent;
        }
        return null;
    }

    /// <summary>
    /// Reads the nearest `.tman.kdl` whole, or refuses it. Every node either means something here
    /// or is a FormatException naming it: a node tman skipped — a misspelt key, a second copy, a
    /// value it cannot read — would be a bound the user believes is in force and is not.
    /// </summary>
    public static TmanConfig? Load(string? startDir = null)
    {
        var dir = FindConfigDir(startDir);
        if (dir is null) return null;
        var path = Path.Combine(dir, FileName);
        var nodes = ParseFile(path);

        Caps? defaults = null;
        string? defaultQueue = null;
        double? defaultCores = null;
        long? defaultMemMb = null;
        var aliases = new Dictionary<string, AliasDef>(StringComparer.OrdinalIgnoreCase);
        foreach (var n in nodes)
        {
            switch (n.Name)
            {
                case "defaults":
                    if (defaults is not null) throw new FormatException($"{path}: defaults is declared twice");
                    defaults = ReadCaps(n, $"{path}, defaults", child => child.Name is "queue" or "cores" or "mem");
                    defaultQueue = ReadQueueName(n, $"{path}, defaults");
                    defaultCores = ReadExpectedCores(n, $"{path}, defaults");
                    defaultMemMb = ReadExpectedMem(n, $"{path}, defaults");
                    break;
                case "alias":
                    var alias = ReadAlias(n, path);
                    if (!aliases.TryAdd(alias.Name, alias))
                        throw new FormatException($"{path}: alias \"{alias.Name}\" is declared twice");
                    break;
                default:
                    throw new FormatException($"{path}: unknown node \"{n.Name}\" (expected defaults or alias)");
            }
        }
        return new TmanConfig(path, dir, defaults ?? new Caps(), aliases, defaultQueue, defaultCores, defaultMemMb);
    }

    static AliasDef ReadAlias(KdlNode n, string path)
    {
        if (n.Args.Count != 1 || n.Arg(0) is not { Length: > 0 } name)
            throw new FormatException($"{path}: alias takes exactly one name, as in alias \"test\" {{ ... }}");
        var where = $"{path}, alias \"{name}\"";
        var caps = ReadCaps(n, where, child => child.Name is "command" or "args" or "queue" or "exclusive" or "cores" or "mem" or "no-queue" or "service" or "restart" || RecycleRules.Keys.Contains(child.Name));

        var commandNode = n.Child("command")
            ?? throw new FormatException($"alias \"{name}\" in {path} is missing a command");
        if (commandNode.Args.Count != 1 || commandNode.Arg(0) is not { Length: > 0 } command)
            throw new FormatException($"{where}: command takes exactly one program; put its arguments under args");
        var args = n.Child("args")?.Args.Select(a => a.AsString() ?? "").ToArray() ?? [];
        var exclusive = n.Child("exclusive") is { } ex && ReadBool(ex, $"{where}: exclusive");
        var noQueue = n.Child("no-queue") is { } nq && ReadBool(nq, $"{where}: no-queue");
        var service = n.Child("service") is { } sv && ReadBool(sv, $"{where}: service");
        var restart = ServiceKeeper.Never;
        if (n.Child("restart") is { } rs)
        {
            if (rs.Args.Count != 1) throw new FormatException($"{where}: restart takes one word: always, on-failure or never");
            restart = ServiceKeeper.ParseRule(rs.Arg(0), $"{where}: restart");
            if (restart != ServiceKeeper.Never && !service)
                throw new FormatException($"{where}: restart needs `service true`; only a run that is meant to stay up is started again");
        }
        var recycle = new RecycleRules();
        foreach (var child in n.Children.Where(c => RecycleRules.Keys.Contains(c.Name)))
        {
            if (child.Args.Count != 1) throw new FormatException($"{where}: {child.Name} takes exactly one value");
            recycle = RecycleRules.With(recycle, child.Name, child.Arg(0), $"{where}: {child.Name}");
        }
        var queueName = ReadQueueName(n, where);
        if (noQueue && queueName is not null)
            throw new FormatException($"{where}: no-queue and queue name a queue and its absence; give only one");
        if (noQueue && exclusive)
            throw new FormatException($"{where}: no-queue and exclusive cannot both be given");
        if (noQueue && service)
            throw new FormatException($"{where}: no-queue and service cannot both be given; a service books its cost in a queue");
        if (service && exclusive)
            throw new FormatException($"{where}: service and exclusive cannot both be given; a run that never ends cannot hold the queue alone");
        return new AliasDef(
            name, command, args, caps, queueName, exclusive,
            ReadExpectedCores(n, where), ReadExpectedMem(n, where), noQueue, service, restart, recycle.Checked(service, $"{where}: "));
    }

    static bool ReadBool(KdlNode node, string where)
    {
        if (node.Children.Count > 0 || node.Args.Count != 1 || node.AsBool() is not { } value)
            throw new FormatException($"{where} takes exactly one value, true or false");
        return value;
    }

    /// <summary>An alias's declared expected core count, as in `cores 3`; null when it declares none.</summary>
    static double? ReadExpectedCores(KdlNode block, string where) =>
        block.Child("cores") is { } node ? ParseCores(node, where) : null;

    /// <summary>An alias's declared expected memory, as in `mem 2g`; null when it declares none.</summary>
    static long? ReadExpectedMem(KdlNode block, string where) =>
        block.Child("mem") is { } node ? ParseMem(node, where) : null;

    /// <summary>The named queue a `defaults` or alias block joins, or null when it names none.</summary>
    static string? ReadQueueName(KdlNode block, string where)
    {
        if (block.Child("queue") is not { } queueNode) return null;
        if (queueNode.Args.Count != 1 || queueNode.Arg(0) is not { Length: > 0 } queue)
            throw new FormatException($"{where}: queue takes exactly one queue name");
        return queue;
    }

    /// <summary>The machine config, beside the run store so TMAN_HOME relocates both together.</summary>
    public static string MachineConfigPath => Path.Combine(Store.Root, "tman.kdl");

    /// <summary>
    /// The machine config's drop-in directory, `tman.d` beside it: every `*.kdl` there is read after the main file, in file-name order,
    /// as more of the same config. A tool that owns one part of the machine's setup (the CI runner's hooks and their `class "ci"`) writes
    /// its own file there instead of editing a file the person at the machine also edits.
    /// </summary>
    public static string MachineDropInDir => Path.Combine(Store.Root, "tman.d");

    /// <summary>The drop-in files, in the order they are read: by file name, ordinal. Only `*.kdl`; an editor's backup or a note is not config.</summary>
    internal static List<string> MachineDropIns()
    {
        try
        {
            if (!Directory.Exists(MachineDropInDir)) return [];
            return Directory.GetFiles(MachineDropInDir)
                .Where(f => string.Equals(Path.GetExtension(f), ".kdl", StringComparison.Ordinal) && !Path.GetFileName(f).StartsWith('.'))
                .OrderBy(f => Path.GetFileName(f), StringComparer.Ordinal).ToList();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }

    /// <summary>The first line of the text <see cref="ReadMachineText"/> gives when there are drop-ins: one text that names every file it holds.</summary>
    const string BundleHeader = "//tman-machine-config 3";
    /// <summary>
    /// The first line of a bundle as builds before format 3 wrote it (never released): the same, but a name's backslashes were escaped
    /// without being decoded, or not escaped at all, so its names are read as written.
    /// </summary>
    const string BundleHeaderV2 = "//tman-machine-config 2";
    /// <summary>
    /// The first line of a bundle as the first builds with drop-ins wrote it (never released), where each file followed a bare marker line.
    /// A file's own line that looked like the marker split it, the rest read as the file the line named; a last good copy kept by such a
    /// build (<see cref="LiveQueue.RememberGood"/>) is still read.
    /// </summary>
    const string BundleHeaderV1 = "//tman-machine-config 1";
    /// <summary>The line before each file's text in that bundle, followed by the length of the text in characters and the file's path.</summary>
    const string BundleSource = "//tman-source ";

    /// <summary>
    /// The machine config as one text: the main file's when there are no drop-ins (exactly its text, as always), else a bundle of the main file
    /// and every drop-in, each under a line naming its path, which <see cref="ParseMachine"/> reads back file by file. Null when there is no
    /// main file and no drop-in. A drop-in removed between the listing and its read is left out, as if it had been removed a moment sooner.
    /// </summary>
    internal static string? ReadMachineText()
    {
        var main = MachineConfigPath;
        var dropIns = MachineDropIns();
        if (dropIns.Count == 0) return File.Exists(main) ? File.ReadAllText(main) : null;
        var sb = new System.Text.StringBuilder(BundleHeader).Append('\n');
        foreach (var file in (File.Exists(main) ? [main] : new List<string>()).Concat(dropIns))
        {
            string text;
            try { text = File.ReadAllText(file); }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { continue; }
            if (!text.EndsWith('\n')) text += "\n";
            // the text's length says where it ends: a line of the file's own is never read as the next file's marker
            // a line break in a file's name would split its marker line and refuse the whole config: the name is written escaped
            // (EscapeSourceName) and read back as it is on disk (UnescapeSourceName)
            sb.Append(BundleSource).Append(text.Length).Append(' ').Append(EscapeSourceName(file)).Append('\n').Append(text);
        }
        return sb.ToString();
    }

    /// <summary>
    /// <see cref="ReadMachineText"/> as bytes, for a reader that compares what it read last (<see cref="LiveQueue"/>): the main file's own
    /// bytes when there are no drop-ins, so a kept copy of them reads as it always did. Null when there is no config at all.
    /// </summary>
    internal static byte[]? ReadMachineBytes()
    {
        if (MachineDropIns().Count == 0)
        {
            try { return File.ReadAllBytes(MachineConfigPath); }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return null; }
        }
        return ReadMachineText() is { } text ? System.Text.Encoding.UTF8.GetBytes(text) : null;
    }

    /// <summary>What can change the machine config, as one string: each file's size and time (an arbiter's stamp, <see cref="Arbiter"/>).</summary>
    internal static string MachineStamp()
    {
        var parts = new List<string>();
        foreach (var file in new[] { MachineConfigPath }.Concat(MachineDropIns()))
        {
            var info = new FileInfo(file);
            parts.Add(info.Exists ? $"{info.LastWriteTimeUtc.Ticks}:{info.Length}" : "-");
        }
        return string.Join(";", parts);
    }

    /// <summary>A file's name for its bundle marker line: a backslash, a line feed and a carriage return each written as a backslash and a letter.</summary>
    static string EscapeSourceName(string name) => name.Replace("\\", "\\\\").Replace("\n", "\\n").Replace("\r", "\\r");

    /// <summary>
    /// The name <see cref="EscapeSourceName"/> wrote, as it is on disk. Null for a sequence it never writes: a bundle that holds one does
    /// not read back.
    /// </summary>
    static string? UnescapeSourceName(string escaped)
    {
        var sb = new System.Text.StringBuilder(escaped.Length);
        for (var i = 0; i < escaped.Length; i++)
        {
            if (escaped[i] != '\\') { sb.Append(escaped[i]); continue; }
            if (++i == escaped.Length) return null;
            switch (escaped[i])
            {
                case '\\': sb.Append('\\'); break;
                case 'n': sb.Append('\n'); break;
                case 'r': sb.Append('\r'); break;
                default: return null;
            }
        }
        return sb.ToString();
    }

    /// <summary>The text's files and their texts: one, the main file, unless it is a bundle (<see cref="ReadMachineText"/>).</summary>
    static List<(string Path, string Text)> Sources(string text, string path)
    {
        var escaped = text.StartsWith(BundleHeader + "\n", StringComparison.Ordinal);
        if (escaped || text.StartsWith(BundleHeaderV2 + "\n", StringComparison.Ordinal))
        {
            var files = new List<(string Path, string Text)>();
            var at = BundleHeader.Length + 1;
            while (at < text.Length)
            {
                var eol = text.IndexOf('\n', at);
                var line = eol < 0 ? text[at..] : text[at..eol];
                var space = line.IndexOf(' ', BundleSource.Length);
                if (eol < 0 || !line.StartsWith(BundleSource, StringComparison.Ordinal) || space < 0
                    || !int.TryParse(line.AsSpan(BundleSource.Length, space - BundleSource.Length), System.Globalization.NumberStyles.None,
                        System.Globalization.CultureInfo.InvariantCulture, out var length)
                    || length > text.Length - eol - 1
                    || (escaped ? UnescapeSourceName(line[(space + 1)..]) : line[(space + 1)..]) is not { } name)
                    throw new FormatException($"{path}: a machine config bundle that does not read back");
                files.Add((name, text.Substring(eol + 1, length)));
                at = eol + 1 + length;
            }
            return files;
        }
        if (!text.StartsWith(BundleHeaderV1 + "\n", StringComparison.Ordinal)) return [(path, text)];
        var sources = new List<(string Path, string Text)>();
        string? current = null;
        var body = new System.Text.StringBuilder();
        foreach (var line in text[(BundleHeaderV1.Length + 1)..].Split('\n'))
        {
            if (line.StartsWith(BundleSource, StringComparison.Ordinal))
            {
                if (current is not null) sources.Add((current, body.ToString()));
                current = line[BundleSource.Length..];
                body.Clear();
            }
            else body.Append(line).Append('\n');
        }
        if (current is not null) sources.Add((current, body.ToString()));
        return sources;
    }

    /// <summary>
    /// What makes two top-level nodes the same declaration: a queue's or a class's name with its kind, any other block by its kind alone
    /// (there is one `scheduler`, one `user-reserve`).
    /// </summary>
    static string Declaration(KdlNode n) =>
        n.Name is "queue" or "class" && n.Arg(0) is { Length: > 0 } name ? $"{n.Name} \"{name}\"" : n.Name;

    /// <summary>
    /// The named queue <paramref name="name"/>, as the machine config declares it. Read only when a
    /// run names a queue, so no other run pays for the file. A queue the file does not declare is an
    /// error: projects only join queues, and a name nobody declared is a typo or a missing setup.
    /// </summary>
    public static NamedQueue Queue(string name)
    {
        var machine = LoadMachine();
        return machine.Queues.TryGetValue(name, out var queue)
            ? queue
            : throw new FormatException(
                $"queue \"{name}\" is not declared in {MachineConfigPath}; declare it there, e.g. queue \"{name}\" {{ cores \"80%\"; mem \"80%\" }}");
    }

    /// <summary>Every queue the machine config declares, in the order it declares them.</summary>
    public static IReadOnlyList<NamedQueue> MachineQueues() => [.. LoadMachine().Queues.Values];

    /// <summary>
    /// The queue a run joins when its alias, its `.tman.kdl` defaults and `--queue` all name none:
    /// the machine's "default" queue, when it declares one. Null when it declares none, which is the
    /// unqueued machine. This is what makes a machine-wide queue the limit every worktree shares,
    /// rather than a per-directory `max-parallel` each worktree gets its own copy of.
    /// </summary>
    public static string? MachineDefaultQueue() =>
        LoadMachine().Queues.ContainsKey("default") ? "default" : null;

    /// <summary>
    /// The delegated cgroup limit-mem makes its runs' cgroups in, or null for a systemd user scope —
    /// see <see cref="Confinement"/>. Read only when a run sets limit-mem.
    /// </summary>
    public static string? MemCgroup() => LoadMachine().Cgroup;

    /// <summary>The machine config, read whole or refused like `.tman.kdl`; empty when the file is absent.</summary>
    static MachineConfig LoadMachine()
    {
        var path = MachineConfigPath;
        // The line's order and a run's limits ask for the machine config many times a pass, and a parse each time was thousands a second with
        // twenty waiters. Kept by path and CONTENT: an edit of the same length inside one tick of the file's clock (0.5 to 0.6) must be
        // seen, and nothing would correct a stale one later. A text that does not parse is never kept: it is refused each time.
        // The content is the main file's and every drop-in's (ReadMachineText), so an edit of a drop-in is seen as an edit of the file.
        if (ReadMachineText() is not { } text) return Empty;
        lock (s_machineLock)
            if (s_machine is not null && s_machineSource == (path, text)) return s_machine;
        MachineConfig parsed;
        try { parsed = ParseMachine(text, path); }
        catch (FormatException e) when (KeepsLastGood(path) is { } kept)
        {
            // A run already in line keeps the config it was judged by. A new tman writes settings an older one cannot read, and a rollout
            // swaps the binary and the config while runs wait under the old binary: on build3 (2026-12-16) three such waiters re-read the
            // new file at admission and failed to start on `mem-ceiling`. The new file is for the new binary's runs; this one finishes on
            // what it had. Said once per process, so a bad edit is still seen.
            if (System.Threading.Interlocked.Exchange(ref s_saidKept, 1) == 0)
                Console.Error.WriteLine($"tman: {e.Message}; this run, already in line, keeps the machine config it was admitted by");
            return kept;
        }
        lock (s_machineLock) { s_machineSource = (path, text); s_machine = parsed; }
        return parsed;
    }

    /// <summary>
    /// Set once this process has a run in line (waiting for admission, or admitted and running): from then on a machine config that no
    /// longer parses is met with the last one that did, at the same path, instead of failing the run. A command that only reads the
    /// config (`tman queue`, a fresh `tman run` before it joins) still refuses a bad file. Flows with the run's own async context (set by
    /// the command that joins the line, seen by its admission, its start and its monitor), so a test that runs a command in-process does not
    /// carry it into the next one.
    /// </summary>
    internal static bool KeepLastGoodMachineConfig { get => s_keepLastGood.Value; set => s_keepLastGood.Value = value; }
    static readonly System.Threading.AsyncLocal<bool> s_keepLastGood = new();

    static MachineConfig? KeepsLastGood(string path)
    {
        if (!KeepLastGoodMachineConfig) return null;
        lock (s_machineLock) return s_machine is not null && s_machineSource.Path == path ? s_machine : null;
    }

    static readonly object s_machineLock = new();
    static (string Path, string Text) s_machineSource;
    static MachineConfig? s_machine;
    static int s_saidKept;

    /// <summary>How many times the machine config has been parsed in this process (a test counts them across one admission pass).</summary>
    internal static long MachineParsesForTest => System.Threading.Interlocked.Read(ref s_parses);
    static long s_parses;

    /// <summary>The machine config of a machine that has no `tman.kdl`: no queues, nothing reserved.</summary>
    internal static readonly MachineConfig Empty = new(new Dictionary<string, NamedQueue>(StringComparer.Ordinal), null);

    /// <summary>
    /// The machine config <paramref name="text"/>, read whole or refused (a FormatException naming
    /// <paramref name="configPath"/>). Split from the read so a run waiting for admission can re-read the
    /// file it already holds the bytes of (see <see cref="LiveQueue"/>).
    /// </summary>
    internal static MachineConfig ParseMachine(string text, string configPath)
    {
        System.Threading.Interlocked.Increment(ref s_parses);
        var queues = new Dictionary<string, NamedQueue>(StringComparer.Ordinal);
        var classes = new List<RunClass>();
        string? cgroup = null;
        UserReserve? reserve = null;
        PhysicalHost? physical = null;
        RunCeiling? ceiling = null;
        Switches? scheduler = null;
        BookingLimits? limits = null;
        QueuePriority? priority = null;
        // every file's nodes, in the order they are read: the main file's, then each drop-in's by file name
        var nodes = new List<(KdlNode Node, string Path)>();
        foreach (var (file, fileText) in Sources(text, configPath))
        {
            try { nodes.AddRange(Kdl.Parse(fileText).Select(n => (n, file))); }
            catch (FormatException e) { throw new FormatException($"{file}: {e.Message}"); }
        }
        // A declaration in two files is an error that names both files, said on stderr and kept on the config (`tman queue` shows it), and
        // everything else still applies: a CI hook's drop-in must not stop the machine because someone also wrote its class in tman.kdl.
        // Which copy wins would be an accident of file names, and the person who wrote the other believes in it, so neither wins:
        // - a LIMIT (a class's ceiling, the user's reserve, the run ceiling) binds at its strictest across the copies (Stricter): every
        //   copy of a class applies, each a ceiling of its own; the reserve is the larger of each field; the run ceiling the lower. A limit
        //   applied from neither was no limit at all: a class in the hook's drop-in and in tman.kdl admitted every member on the host's
        //   room alone (the second review of #113). A limit must fail closed, as a queue does.
        // - anything else is applied from neither: a queue then is undeclared, and its runs refuse to start, which fails closed; a
        //   switch, a priority, physical-host, limits or cgroup goes back to its default.
        // Twice in one file is refused as it always was (below): that file's author sees both copies.
        var errors = new List<string>();
        var refused = new HashSet<string>(StringComparer.Ordinal);
        var stricter = new HashSet<string>(StringComparer.Ordinal);
        foreach (var twice in nodes.GroupBy(e => Declaration(e.Node), StringComparer.Ordinal)
                     .Where(g => g.Select(e => e.Path).Distinct(StringComparer.Ordinal).Count() > 1))
        {
            var files = string.Join(" and in ", twice.Select(e => e.Path).Distinct(StringComparer.Ordinal));
            if (twice.First().Node.Name is "class" or "user-reserve" or "run-ceiling")
            {
                stricter.Add(twice.Key);
                errors.Add($"{twice.Key} is declared in {files}; every copy applies, the strictest binding, until one of them is removed");
            }
            else
            {
                refused.Add(twice.Key);
                errors.Add($"{twice.Key} is declared in {files}; neither copy is applied until one of them is removed");
            }
        }
        foreach (var error in errors) SayConfigError(error);
        // a limit merged across files is still refused twice in ONE file
        var limitSeenIn = new HashSet<(string Key, string Path)>();
        bool AnotherFilesCopy(KdlNode n, string path)
        {
            var key = Declaration(n);
            if (!limitSeenIn.Add((key, path))) return false;
            return stricter.Contains(key);
        }
        foreach (var (n, path) in nodes)
        {
            if (refused.Contains(Declaration(n))) continue;
            switch (n.Name)
            {
                case "queue":
                    if (n.Args.Count != 1 || n.Arg(0) is not { Length: > 0 } declared)
                        throw new FormatException($"{path}: queue takes exactly one name, as in queue \"compile\" {{ cores \"80%\"; mem \"80%\" }}");
                    var where = $"{path}, queue \"{declared}\"";
                    // the slot-counting form is replaced, not kept: a machine that still writes
                    // max-parallel would otherwise be read as a queue with no budget and refuse
                    if (n.Child("max-parallel") is { } slots)
                        throw new FormatException(
                            $"{where}: max-parallel {slots.Arg(0)} counts slots and is no longer read; " +
                            "a queue budgets the host instead, as in queue \"" + declared + "\" { cores \"80%\"; mem \"80%\" }");
                    var caps = ReadCaps(n, where, child => child.Name is "cores" or "mem" or "cores-default" or "mem-default" or "slots",
                        ["queue-timeout"]);
                    int? slotBudget = n.Child("slots") is { } slotsNode ? ParseSlots(slotsNode, where) : null;
                    // a queue that counts slots may leave cores and memory to the host: an agents
                    // queue caps how many run, not what they use. Its default cost is then nothing,
                    // so a slot-only booking never competes for cores it does not use
                    if (n.Child("cores") is not { } coresNode && slotBudget is null)
                        throw new FormatException($"{where}: cores is required (an absolute count or a fraction of the host, as in cores \"80%\"), unless the queue counts slots");
                    if (n.Child("mem") is not { } memNode && slotBudget is null)
                        throw new FormatException($"{where}: mem is required (an absolute size or a fraction of the host, as in mem \"80%\"), unless the queue counts slots");
                    var cores = n.Child("cores") is { } cn ? ParseCores(cn, where) : Host.Cores;
                    var memMb = n.Child("mem") is { } mn ? ParseMem(mn, where) : Host.MemMb;
                    var slotOnly = slotBudget is not null && n.Child("cores") is null && n.Child("mem") is null;
                    var defaultCores = n.Child("cores-default") is { } dc ? ParseCores(dc, where) : slotOnly ? 0 : NamedQueue.FallbackCores;
                    var defaultMemMb = n.Child("mem-default") is { } dm ? ParseMem(dm, where) : slotOnly ? 0 : NamedQueue.FallbackMemMb;
                    if (!queues.TryAdd(declared, new NamedQueue(
                            declared, cores, memMb, caps.QueueTimeout ?? NamedQueue.DefaultTimeout, defaultCores, defaultMemMb, slotBudget)))
                        throw new FormatException($"{path}: queue \"{declared}\" is declared twice");
                    break;
                case "cgroup":
                    if (cgroup is not null) throw new FormatException($"{path}: cgroup is declared twice");
                    if (n.Children.Count > 0 || n.Args.Count != 1 || n.Arg(0) is not { Length: > 0 } dir || !Path.IsPathFullyQualified(dir))
                        throw new FormatException(
                            $"{path}: cgroup takes exactly one absolute directory, as in cgroup \"/sys/fs/cgroup/tman\"");
                    cgroup = Path.TrimEndingDirectorySeparator(dir);
                    break;
                case "user-reserve":
                {
                    var merges = AnotherFilesCopy(n, path);
                    if (reserve is not null && !merges) throw new FormatException($"{path}: user-reserve is declared twice");
                    var read = ReadReserve(n, $"{path}, user-reserve");
                    reserve = reserve is null ? read : new UserReserve(Math.Max(reserve.Cores, read.Cores), Math.Max(reserve.MemMb, read.MemMb));
                    break;
                }
                case "physical-host":
                    if (physical is not null) throw new FormatException($"{path}: physical-host is declared twice");
                    physical = ReadPhysicalHost(n, $"{path}, physical-host");
                    break;
                case "run-ceiling":
                {
                    var merges = AnotherFilesCopy(n, path);
                    if (ceiling is not null && !merges) throw new FormatException($"{path}: run-ceiling is declared twice");
                    var read = RunCeiling.Read(n, $"{path}, run-ceiling", ParseCores, ParseMem);
                    ceiling = ceiling is null ? read : ceiling.Stricter(read);
                    break;
                }
                case "priority":
                    if (priority is not null) throw new FormatException($"{path}: priority is declared twice");
                    priority = QueuePriority.Read(n, $"{path}, priority");
                    break;
                case "limits":
                    if (limits is not null) throw new FormatException($"{path}: limits is declared twice");
                    limits = BookingLimits.Read(n, $"{path}, limits", ParseMem);
                    break;
                case "scheduler":
                    if (scheduler is not null) throw new FormatException($"{path}: scheduler is declared twice");
                    scheduler = ReadSwitches(n, $"{path}, scheduler");
                    break;
                case "class":
                {
                    var merges = AnotherFilesCopy(n, path);
                    var cls = RunClass.Read(n, path, ParseMem);
                    if (!merges && classes.Any(c => c.Name == cls.Name)) throw new FormatException($"{path}: class \"{cls.Name}\" is declared twice");
                    // each file's copy applies: a member of either is held to its ceiling (Arbiter keeps each class's charge apart)
                    classes.Add(cls);
                    break;
                }
                default:
                    Ignore(path, n.Name, "queue, class, user-reserve, physical-host, run-ceiling, limits, priority, scheduler or cgroup");
                    break;
            }
        }
        if (scheduler?.BackfillUntil is { } until)
            foreach (var name in queues.Keys.ToList()) queues[name] = queues[name] with { BackfillUntil = until };
        if (scheduler?.SlipBudget is { } slip)
            foreach (var name in queues.Keys.ToList()) queues[name] = queues[name] with { SlipBudget = slip };
        if (scheduler?.PassCutoff == true)
            foreach (var name in queues.Keys.ToList()) queues[name] = queues[name] with { CutoffActs = true };
        if (scheduler?.PromiseShare is { } share)
            foreach (var name in queues.Keys.ToList()) queues[name] = queues[name] with { PromiseShare = share };
        return new MachineConfig(queues, cgroup, reserve, physical, ceiling, scheduler, limits, priority, classes, errors);
    }

    static readonly HashSet<string> s_saidErrors = new(StringComparer.Ordinal);

    /// <summary>A config error that refuses one declaration and not the file: said on stderr once per process, as an ignored setting is.</summary>
    static void SayConfigError(string error)
    {
        lock (s_saidErrors)
            if (!s_saidErrors.Add(error)) return;
        Console.Error.WriteLine($"tman: config error: {error}");
    }

    static readonly HashSet<string> s_ignored = new(StringComparer.Ordinal);

    /// <summary>
    /// Says, once per process, that a setting of the machine config means nothing to this tman, and goes on. The
    /// file is shared by every tman on the machine, and refusing it made a newer tman's setting stop every
    /// older one: no run could start until all were upgraded. A setting tman does know is still read whole or
    /// refused, and so is a project's `.tman.kdl`, where a skipped line is a bound its author believes in.
    /// </summary>
    static void Ignore(string where, string name, string known)
    {
        lock (s_ignored)
            if (!s_ignored.Add($"{where}|{name}")) return;
        Console.Error.WriteLine($"tman: {where}: ignoring \"{name}\", which this tman does not know (it knows {known}); a newer tman's setting, or a misspelt one");
    }

    /// <param name="Classes">The classes of runs the config declares (<see cref="RunClass"/>), in the order it declares them.</param>
    /// <param name="Errors">Declarations refused without refusing the file: one made in two files (see <see cref="ParseMachine"/>).</param>
    internal sealed record MachineConfig(
        IReadOnlyDictionary<string, NamedQueue> Queues, string? Cgroup,
        UserReserve? Reserve = null, PhysicalHost? Physical = null, RunCeiling? Ceiling = null, Switches? Scheduler = null, BookingLimits? Limits = null, QueuePriority? Priority = null,
        IReadOnlyList<RunClass>? Classes = null, IReadOnlyList<string>? Errors = null);

    /// <summary>The classes of runs the machine config declares, each with its memory ceiling (<see cref="RunClass"/>); none when it declares none.</summary>
    public static IReadOnlyList<RunClass> MachineClasses() => LoadMachine().Classes ?? [];

    /// <summary>The declarations the machine config refused without refusing the file: each made in two of its files.</summary>
    public static IReadOnlyList<string> MachineConfigErrors() => LoadMachine().Errors ?? [];

    /// <summary>How far one part of the scheduler goes on this machine.</summary>
    public enum Switch { Off, Observe, On }

    /// <summary>`scheduler { samples "observe" }`: one switch per part, each observing until someone turns it on.</summary>
    /// <param name="Sizes">Memory booked from what the same work needed before (<see cref="Sizing"/>); observing, each run's record says what it would have booked.</param>
    /// <param name="Samples">What each run needed and the conditions it ran under (<see cref="RunSampler"/>). Nothing acts on them, so <c>on</c> is the same as <c>observe</c>.</param>
    /// <param name="Pressure">Nothing new starts while the machine is struggling (<see cref="Watcher"/>).</param>
    /// <param name="Floor">Nor while its memory in use, a minute from now, would not fit.</param>
    /// <param name="BackfillUntil">How long a waiting run that does not fit is passed by later runs that do.</param>
    /// <param name="SlipBudget">How long after the start first projected for a waiter past backfill-until later runs that pass it by ending first are recorded as over its cutoff.</param>
    /// <param name="PassCutoff">`pass-cutoff "on"`: such runs wait instead (<see cref="NamedQueue.CutoffActs"/>).</param>
    /// <param name="PromiseShare">`promise-share 0.33`: a run whose own history needs more than this share of its queue's memory or cores holds
    /// the reservation without asking (<see cref="Admission.ReservesBySize"/>). Null (no line, or "off"): only `--reserve` does.</param>
    /// <param name="Measured">Waiters judged by the room the machine really has, not by what is booked (<see cref="Tman.Measured"/>).</param>
    /// <param name="MeasuredMargin">`measured-margin 0.1`: the share of the budget measured admission keeps free beyond the prediction.</param>
    /// <param name="SizesKinds">`sizes-kinds "test" "build"`: the `kind` labels `sizes "on"` books the size for; every other run
    /// is observed only. Null (no line) is every run, as before.</param>
    /// <param name="YoungCharge">`young-charge "off"`: a run nothing predicts is charged its booking as memory to come for its whole life, as
    /// before 0.28.2; on (the default), once it has run <paramref name="YoungChargeAfter"/> (`young-charge-after 5m`), <paramref name="YoungChargeK"/>
    /// (`young-charge-k 2.5`) times the most it has needed so far, never more than its booking (<see cref="Tman.Measured.ShownCharge"/>).</param>
    /// <param name="Light">`light "beaglectl" "notify-send"`: programs whose runs are tiny control work, started on the light lane
    /// (<see cref="LightLane"/>) past the line and the bookings. Null (no line): only work whose own history is tiny.</param>
    /// <param name="CpuCapped">`cpu-capped "off"`: a run whose memory fits and which waits only on cores no longer starts at the cores that are free,
    /// held to them (<see cref="Admission.CoreCapped"/>). On unless the file says otherwise; observing logs `would-cap` and admits nothing.</param>
    /// <param name="NeverCapped">`cpu-capped-not "mine" "other"`: the `repo` labels whose runs start at the cores they asked for or wait, whatever
    /// <paramref name="CpuCapped"/> says. A single run says so with the label `cores=whole`. Null (no line): none.</param>
    /// <param name="MachineMemory">`machine-memory "on"`: on a machine two surfaces share, work that runs on Windows is judged by the machine's
    /// physical memory, never by the WSL VM's (<see cref="Tman.MachineMemory"/>); observing (the default) logs where that would differ.</param>
    /// <param name="MachineVmByUse">`machine-memory-vm "use"`: that account counts the VM at what runs in it, both surfaces' work in one sum;
    /// `"size"` (the default) at its full configured size.</param>
    /// <param name="TakeBack">`take-back "off"`: no longer records whose room would be taken back when memory is short (<see cref="Tman.TakeBack"/>).
    /// `take-back "ask"` (<see cref="Switch.On"/>): the run is asked for it, and gets it again (<see cref="RoomFile"/>); nothing is stopped.
    /// `take-back "stop"`: that, and one that gives no answer is stopped, to go on later (<paramref name="TakeBackStops"/>, <see cref="StopOrder"/>).
    /// `take-back "pause"`: both, and before them a run that still grows is held still (<paramref name="TakeBackPauses"/>, <see cref="Tman.Pause"/>). There is no <c>on</c>.</param>
    /// <param name="GrowthReserve">`growth-reserve 0.05`: where runs are paused when memory is short, measured admission keeps this share of the budget for
    /// what all running work may still take, not the whole of what each may (<see cref="PressureState.GrowthReserve"/>). Null (`off`, or no line): the whole.</param>
    /// <param name="TakeBackRepos">`take-back-repos "mine" "other"`: the `repo` labels whose runs may be asked. Null (no line): none.</param>
    /// <param name="FairTurns">`fair-turns "on"`: each run an agent already has in the queue moves its next one back in line a little (<see cref="Admission.TurnBack"/>).</param>
    /// <param name="ShortFirst">`short-first "10m"`: a run that is over soon stands that much further forward in line (<see cref="Admission.ShortHead"/>). Null (`off`, or no line): not at all.</param>
    /// <param name="HoldCores">`hold-cores "on"`: while cores are short, a run inside a hold is held to about the hold's cores (<see cref="Tman.HoldCores"/>).</param>
    public sealed record Switches(Switch Samples = Switch.Observe, Switch Pressure = Switch.Observe, Switch Floor = Switch.Observe,
        Switch Sizes = Switch.Observe, TimeSpan? BackfillUntil = null, IReadOnlySet<string>? SizesKinds = null,
        Switch Measured = Switch.Off, double? MeasuredMargin = null, IReadOnlySet<string>? Light = null, Switch? CpuCapped = null,
        Switch YoungCharge = Switch.On, TimeSpan? YoungChargeAfter = null, double? YoungChargeK = null,
        Switch MachineMemory = Switch.Observe, bool MachineVmByUse = false, TimeSpan? SlipBudget = null,
        double? PromiseShare = null, Switch TakeBack = Switch.Observe, IReadOnlySet<string>? TakeBackRepos = null,
        bool TakeBackStops = false, bool TakeBackPauses = false, IReadOnlySet<string>? NeverCapped = null, double? GrowthReserve = null,
        bool FairTurns = false, bool HoldCores = false, TimeSpan? ShortFirst = null, bool PassCutoff = false);

    public static Switches MachineSwitches() => LoadMachine().Scheduler ?? new Switches();

    /// <summary>Whether runs on this machine are sampled: unless the machine config says `samples "off"`.</summary>
    public static bool MachineSamples() => MachineSwitches().Samples != Switch.Off;

    /// <summary>Whether runs book what their history says they need. Nothing to learn from without samples.</summary>
    public static Switch MachineSizes() =>
        LoadMachine().Scheduler is { } s ? (s.Samples == Switch.Off ? Switch.Off : s.Sizes) : new Switches().Sizes;

    /// <summary>The kinds `sizes "on"` books for (`sizes-kinds`), or null for every run.</summary>
    public static IReadOnlySet<string>? MachineSizesKinds() => LoadMachine().Scheduler?.SizesKinds;

    static Switches ReadSwitches(KdlNode n, string where)
    {
        if (n.Args.Count > 0) throw new FormatException($"{where}: takes a block, as in scheduler {{ samples \"observe\" }}");
        var switches = new Switches();
        var seen = new HashSet<string>();
        foreach (var child in n.Children)
        {
            if (!seen.Add(child.Name)) throw new FormatException($"{where}: {child.Name} is set twice");
            // another part of the scheduler, which a newer tman has
            if (child.Name is not ("samples" or "pressure" or "floor" or "sizes" or "sizes-kinds" or "backfill-until" or "slip-budget" or "pass-cutoff" or "promise-share" or "measured" or "measured-margin" or "growth-reserve" or "light"
                    or "cpu-capped" or "cpu-capped-not" or "hold-cores" or "young-charge" or "young-charge-after" or "young-charge-k" or "machine-memory" or "machine-memory-vm" or "take-back" or "take-back-repos" or "fair-turns" or "short-first"))
            { Ignore(where, child.Name, "samples, pressure, floor, sizes, sizes-kinds, backfill-until, slip-budget, pass-cutoff, promise-share, measured, measured-margin, growth-reserve, light, cpu-capped, cpu-capped-not, young-charge, young-charge-after, young-charge-k, machine-memory, machine-memory-vm, take-back, take-back-repos, fair-turns and short-first"); continue; }
            if (child.Name == "light")
            {
                // one or more program names, as a run's command names them (its file name): a typo must fail loudly, never let a path through
                if (child.Children.Count > 0 || child.Args.Count == 0)
                    throw new FormatException($"{where}: light takes one or more program names, as in light \"beaglectl\"");
                var programs = new HashSet<string>(StringComparer.Ordinal);
                for (var i = 0; i < child.Args.Count; i++)
                {
                    var p = child.Arg(i);
                    if (p is null || !System.Text.RegularExpressions.Regex.IsMatch(p, "^[A-Za-z0-9][A-Za-z0-9._+-]{0,63}$"))
                        throw new FormatException($"{where}: bad light program \"{p}\": a program's file name, letters, digits, . _ + and -, no path");
                    programs.Add(p);
                }
                switches = switches with { Light = programs };
                continue;
            }
            if (child.Name == "sizes-kinds")
            {
                // one or more kind labels, each a plain word: a typo must fail loudly, never widen what is cut
                if (child.Children.Count > 0 || child.Args.Count == 0)
                    throw new FormatException($"{where}: sizes-kinds takes one or more kind labels, as in sizes-kinds \"test\" \"build\"");
                var kinds = new HashSet<string>(StringComparer.Ordinal);
                for (var i = 0; i < child.Args.Count; i++)
                {
                    var k = child.Arg(i);
                    if (k is null || !System.Text.RegularExpressions.Regex.IsMatch(k, "^[a-z][a-z0-9_-]{0,31}$"))
                        throw new FormatException($"{where}: bad sizes-kinds \"{k}\": a kind label is lower-case letters, digits, _ and -");
                    kinds.Add(k);
                }
                switches = switches with { SizesKinds = kinds };
                continue;
            }
            if (child.Name is "take-back-repos" or "cpu-capped-not")
            {
                // one or more repo labels: a typo must fail loudly, never change who is asked or capped
                if (child.Children.Count > 0 || child.Args.Count == 0)
                    throw new FormatException($"{where}: {child.Name} takes one or more repo labels, as in {child.Name} \"mine\" \"other\"");
                var repos = new HashSet<string>(StringComparer.Ordinal);
                for (var i = 0; i < child.Args.Count; i++)
                {
                    var repo = child.Arg(i);
                    if (repo is null || !System.Text.RegularExpressions.Regex.IsMatch(repo, "^[A-Za-z0-9_.-]+(/[A-Za-z0-9_.-]+)?$"))
                        throw new FormatException($"{where}: bad {child.Name} \"{repo}\": a repo label as runs carry it, such as \"mine\" or \"owner/mine\"");
                    repos.Add(repo);
                }
                switches = child.Name == "take-back-repos" ? switches with { TakeBackRepos = repos } : switches with { NeverCapped = repos };
                continue;
            }
            var value = child.Children.Count == 0 && child.Args.Count == 1 ? child.Arg(0) : null;
            Switch Read() => value switch
            {
                "off" => Switch.Off,
                "observe" => Switch.Observe,
                "on" => Switch.On,
                _ => throw new FormatException($"{where}: bad {child.Name} \"{value}\": expected off, observe or on"),
            };
            if (child.Name == "take-back")
            {
                switches = switches with { TakeBack = value switch { "off" => Switch.Off, "observe" => Switch.Observe, "ask" or "stop" or "pause" => Switch.On, _ => throw new FormatException($"{where}: bad take-back \"{value}\": expected off, observe, ask, stop or pause") },
                    TakeBackStops = value is "stop" or "pause", TakeBackPauses = value == "pause" };
                continue;
            }
            if (child.Name == "hold-cores")
            {
                switches = switches with { HoldCores = value switch { "on" => true, "off" => false, _ => throw new FormatException($"{where}: bad hold-cores \"{value}\": expected off or on") } };
                continue;
            }
            if (child.Name == "pass-cutoff")
            {
                switches = switches with { PassCutoff = value switch { "on" => true, "off" => false, _ => throw new FormatException($"{where}: bad pass-cutoff \"{value}\": expected off or on") } };
                continue;
            }
            if (child.Name == "fair-turns")
            {
                switches = switches with { FairTurns = value switch { "on" => true, "off" => false, _ => throw new FormatException($"{where}: bad fair-turns \"{value}\": expected off or on") } };
                continue;
            }
            if (child.Name == "machine-memory-vm")
            {
                switches = switches with { MachineVmByUse = value switch { "use" => true, "size" => false, _ => throw new FormatException($"{where}: bad machine-memory-vm \"{value}\": expected size or use") } };
                continue;
            }
            if (child.Name == "measured-margin")
            {
                switches = switches with
                {
                    MeasuredMargin = double.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var m) && m >= Tman.Measured.MinMargin && m <= Tman.Measured.MaxMargin ? m
                        : throw new FormatException($"{where}: bad measured-margin \"{value}\": expected a share of the budget from {Tman.Measured.MinMargin} to {Tman.Measured.MaxMargin}, such as 0.1"),
                };
                continue;
            }
            if (child.Name == "growth-reserve")
            {
                switches = switches with
                {
                    GrowthReserve = value == "off" ? null
                        : double.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var g) && g >= Tman.Measured.MinMargin && g <= Tman.Measured.MaxMargin ? g
                        : throw new FormatException($"{where}: bad growth-reserve \"{value}\": expected off, or a share of the budget from {Tman.Measured.MinMargin.ToString(System.Globalization.CultureInfo.InvariantCulture)} to {Tman.Measured.MaxMargin.ToString(System.Globalization.CultureInfo.InvariantCulture)}, such as 0.05"),
                };
                continue;
            }
            if (child.Name == "young-charge-k")
            {
                switches = switches with
                {
                    YoungChargeK = double.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var k) && k >= Tman.Measured.MinYoungChargeK && k <= Tman.Measured.MaxYoungChargeK ? k
                        : throw new FormatException($"{where}: bad young-charge-k \"{value}\": expected a factor from {Tman.Measured.MinYoungChargeK} to {Tman.Measured.MaxYoungChargeK}, such as 2.5"),
                };
                continue;
            }
            if (child.Name == "young-charge-after")
            {
                switches = switches with
                {
                    YoungChargeAfter = Caps.ParseDuration(value) is { } t && t >= Tman.Measured.Warmup ? t
                        : throw new FormatException($"{where}: bad young-charge-after \"{value}\": expected a duration of at least 1m such as 5m"),
                };
                continue;
            }
            if (child.Name == "short-first")
            {
                switches = switches with
                {
                    ShortFirst = value == "off" ? null : Caps.ParseDuration(value) is { } t && t > TimeSpan.Zero && t <= TimeSpan.FromHours(1) ? t
                        : throw new FormatException($"{where}: bad short-first \"{value}\": expected a duration above 0 and up to an hour such as 10m, or off"),
                };
                continue;
            }
            if (child.Name == "slip-budget")
            {
                switches = switches with
                {
                    SlipBudget = value == "off" ? Admission.NoCutoff : Caps.ParseDuration(value) is { } t && t > TimeSpan.Zero && t <= TimeSpan.FromDays(1) ? t
                        : throw new FormatException($"{where}: bad slip-budget \"{value}\": expected a duration above 0 and up to a day such as 5m, or off"),
                };
                continue;
            }
            if (child.Name == "promise-share")
            {
                switches = switches with
                {
                    PromiseShare = value == "off" ? null
                        : double.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var share) && share >= Admission.MinPromiseShare && share < 1 ? share
                        : throw new FormatException($"{where}: bad promise-share \"{value}\": expected a share of the queue's budget from {Admission.MinPromiseShare.ToString(System.Globalization.CultureInfo.InvariantCulture)} and under 1, such as 0.33, or off"),
                };
                continue;
            }
            if (child.Name == "backfill-until")
            {
                switches = switches with
                {
                    BackfillUntil = Caps.ParseDuration(value) is { } t && t > TimeSpan.Zero ? t
                        : throw new FormatException($"{where}: bad backfill-until \"{value}\": expected a duration above 0 such as 15m"),
                };
                continue;
            }
            switches = child.Name switch
            {
                "samples" => switches with { Samples = Read() },
                "pressure" => switches with { Pressure = Read() },
                "sizes" => switches with { Sizes = Read() },
                "measured" => switches with { Measured = Read() },
                "cpu-capped" => switches with { CpuCapped = Read() },
                "young-charge" => switches with { YoungCharge = Read() },
                "machine-memory" => switches with { MachineMemory = Read() },
                _ => switches with { Floor = Read() },
            };
        }
        return switches;
    }

    /// <summary>The machine's user reserve, or null when the machine config declares none.</summary>
    public static UserReserve? MachineUserReserve() => LoadMachine().Reserve;

    /// <summary>The most any one run on this machine may take, or null when the machine config sets none.</summary>
    public static RunCeiling? MachineRunCeiling() => LoadMachine().Ceiling;
    /// <summary>The machine's `limits` block, or null when it has none (the default: no run is limited by its booking).</summary>
    public static BookingLimits? MachineBookingLimits() => LoadMachine().Limits;
    /// <summary>The machine's `priority` block, or null (the default: the line is first come, first served).</summary>
    public static QueuePriority? MachinePriority() => LoadMachine().Priority;

    /// <summary>The physical host this surface shares, or null when it declares none.</summary>
    public static PhysicalHost? MachinePhysicalHost() => LoadMachine().Physical;

    /// <summary>`slots N`: a whole count of at least one.</summary>
    static int ParseSlots(KdlNode node, string where)
    {
        if (node.Children.Count > 0 || node.Args.Count != 1) throw new FormatException($"{where}: slots takes exactly one value");
        var raw = node.Arg(0) ?? "";
        return int.TryParse(raw, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) && n >= 1
            ? n
            : throw new FormatException($"{where}: bad slots \"{raw}\": expected a whole count of at least 1, as in slots 4");
    }

    /// <summary>
    /// `user-reserve { cores 2; mem "6g" }`: what no queue may book, absolute or a fraction of the
    /// host. Either may be left out, and reserves nothing of its kind.
    /// </summary>
    static UserReserve ReadReserve(KdlNode n, string where)
    {
        if (n.Args.Count > 0) throw new FormatException($"{where}: takes a block, as in user-reserve {{ cores 2; mem \"6g\" }}");
        double cores = 0;
        long memMb = 0;
        var seen = new HashSet<string>();
        foreach (var child in n.Children)
        {
            if (!seen.Add(child.Name)) throw new FormatException($"{where}: {child.Name} is set twice");
            switch (child.Name)
            {
                case "cores": cores = ParseCores(child, where); break;
                case "mem": memMb = ParseMem(child, where); break;
                default: throw new FormatException($"{where}: unknown setting \"{child.Name}\" (expected cores or mem)");
            }
        }
        return new UserReserve(cores, memMb);
    }

    /// <summary>
    /// `physical-host "beagle-ab" { cores 16; mem "64g"; share "50%"; peer "/mnt/c/Users/me/.tman" }`:
    /// this surface shares one machine with the peer surface whose tman home is `peer`.
    /// </summary>
    static PhysicalHost ReadPhysicalHost(KdlNode n, string where)
    {
        if (n.Args.Count != 1 || n.Arg(0) is not { Length: > 0 } name)
            throw new FormatException($"{where}: takes exactly one name, as in physical-host \"beagle-ab\" {{ peer \"/mnt/c/Users/me/.tman\" }}");
        double? cores = null;
        long? memMb = null;
        double share = PhysicalHost.DefaultShare;
        string? peer = null;
        var seen = new HashSet<string>();
        foreach (var child in n.Children)
        {
            if (!seen.Add(child.Name)) throw new FormatException($"{where}: {child.Name} is set twice");
            switch (child.Name)
            {
                case "cores": cores = ParseCores(child, where); break;
                case "mem": memMb = ParseMem(child, where); break;
                case "share":
                    {
                        var raw = child.Args.Count == 1 ? child.Arg(0) ?? "" : "";
                        var value = raw.EndsWith('%') ? ParseFractionOrNumber(raw, 1) : null;
                        share = value is > 0 and <= 1 ? value.Value
                            : throw new FormatException($"{where}: bad share \"{raw}\": expected a percentage above 0 and at most 100, as in share \"50%\"");
                        break;
                    }
                case "peer":
                    if (child.Children.Count > 0 || child.Args.Count != 1 || child.Arg(0) is not { Length: > 0 } dir)
                        throw new FormatException($"{where}: peer takes the peer surface's tman home, as in peer \"/mnt/c/Users/me/.tman\"");
                    peer = dir;
                    break;
                default: throw new FormatException($"{where}: unknown setting \"{child.Name}\" (expected cores, mem, share or peer)");
            }
        }
        return new PhysicalHost(name, cores ?? Host.Cores, memMb ?? Host.MemMb, share, peer);
    }

    /// <summary>
    /// A queue's cores, absolute (`cores 6`) or a fraction of the host (`cores "80%"`). A fraction
    /// is resolved once, here, against <see cref="Host"/>, so the queue carries a number every reader
    /// agrees on.
    /// </summary>
    static double ParseCores(KdlNode node, string where)
    {
        if (node.Children.Count > 0 || node.Args.Count != 1) throw new FormatException($"{where}: cores takes exactly one value");
        var raw = node.Arg(0) ?? "";
        var value = ParseFractionOrNumber(raw, Host.Cores)
            ?? throw new FormatException($"{where}: bad cores \"{raw}\": expected a count or a fraction such as \"80%\"");
        if (value <= 0) throw new FormatException($"{where}: cores must be greater than zero");
        return value;
    }

    /// <summary>
    /// A queue's memory, absolute in MiB or a size (`mem "36g"`), or a fraction of the host
    /// (`mem "80%"`). Resolved against <see cref="Host.MemMb"/> like cores.
    /// </summary>
    static long ParseMem(KdlNode node, string where)
    {
        if (node.Children.Count > 0 || node.Args.Count != 1) throw new FormatException($"{where}: mem takes exactly one value");
        var raw = node.Arg(0) ?? "";
        if (raw.EndsWith('%'))
        {
            var fraction = ParseFractionOrNumber(raw, Host.MemMb)
                ?? throw new FormatException($"{where}: bad mem \"{raw}\": expected a size such as 8g or a fraction such as \"80%\"");
            var mb = (long)Math.Ceiling(fraction);
            if (mb <= 0) throw new FormatException($"{where}: mem must be greater than zero");
            return mb;
        }
        var absolute = Caps.ParseMemMb(raw)
            ?? throw new FormatException($"{where}: bad mem \"{raw}\": expected a size such as 8g or a fraction such as \"80%\"");
        if (absolute <= 0) throw new FormatException($"{where}: mem must be greater than zero");
        return absolute;
    }

    /// <summary>
    /// A figure that is either a plain number or a percentage of <paramref name="whole"/>
    /// (`"80%"` → 80% of the host). Null when it is neither, or not finite and positive.
    /// </summary>
    static double? ParseFractionOrNumber(string raw, double whole)
    {
        raw = raw.Trim();
        if (raw.EndsWith('%'))
        {
            if (!double.TryParse(raw[..^1], System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var pct)) return null;
            var value = whole * pct / 100.0;
            return double.IsFinite(value) ? value : null;
        }
        return double.TryParse(raw, System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var n) && double.IsFinite(n)
            ? n
            : null;
    }

    /// <summary>A config file's nodes; a parse error names the file, since the offset alone does not.</summary>
    static List<KdlNode> ParseFile(string path)
    {
        try { return Kdl.Parse(File.ReadAllText(path)); }
        catch (FormatException e) { throw new FormatException($"{path}: {e.Message}"); }
    }

    /// <param name="ownedElsewhere">Children the caller reads itself, such as an alias's command.</param>
    /// <param name="keys">The cap keys this block may set; every one by default.</param>
    static Caps ReadCaps(KdlNode block, string where, Func<KdlNode, bool> ownedElsewhere, IReadOnlyList<string>? keys = null)
    {
        keys ??= Caps.Keys;
        var caps = new Caps();
        var seen = new HashSet<string>();
        foreach (var child in block.Children)
        {
            if (!seen.Add(child.Name)) throw new FormatException($"{where}: {child.Name} is set twice");
            if (child.Children.Count > 0) throw new FormatException($"{where}: {child.Name} takes no block");
            if (ownedElsewhere(child)) continue;
            if (!keys.Contains(child.Name))
                throw new FormatException(
                    $"{where}: unknown setting \"{child.Name}\" (expected one of {string.Join(", ", keys)})");
            if (child.Args.Count != 1) throw new FormatException($"{where}: {child.Name} takes exactly one value");
            try { caps = Caps.With(caps, child.Name, child.Arg(0), child.Name); }
            catch (FormatException e) { throw new FormatException($"{where}: {e.Message}"); }
        }
        return caps;
    }

    public static Caps EffectiveCaps(AliasDef? alias, Caps cliCaps, TmanConfig? config) =>
        cliCaps
            .MergeOver(alias?.Caps)
            .MergeOver(config?.Defaults)
            .MergeOver(Caps.SaneDefaults);
}
