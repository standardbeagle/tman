using System.Globalization;
using System.Text.Json.Nodes;

namespace Tman;

/// <summary>
/// <c>run-ceiling { … }</c> in the machine config: the most memory and CPU any one run on this machine
/// may take, whatever its project asks for. It exists for a machine whose job is not to build — an agent
/// hub, a laptop — where one agent's full test suite can take the memory every other session on the box
/// lives in. A run is held to the ceiling with the same kernel limits a project's own <c>limit-mem</c>,
/// <c>limit-cpus</c> and <c>max-cpu</c> use (see <see cref="Confinement"/>), so a run that outgrows it is
/// ended by the kernel, and its record and stderr say which ceiling ended it and what to do instead
/// (<see cref="Advice"/>).
/// <para>
/// A run's own tighter limit stands; the ceiling only lowers what is higher or absent. A long-lived run
/// — declared a service (<c>--service</c>, an alias's <c>service true</c>) or recognisably a dev server
/// (<see cref="LooksLikeServer"/>) — is held to the service figures instead, which may be larger: a dev
/// server is something to keep running, a build is something to send elsewhere. A nested run is its
/// parent's work and is already inside its parent's limits, so the ceiling is applied once, at the top.
/// </para>
/// <para>
/// The escape hatch is an environment variable the config names (<see cref="OverrideEnv"/>): a run
/// started with it set to <c>1</c> is not held to the ceiling, says so on stderr, and is appended to
/// <see cref="OverrideLogPath"/> — an override is a decision someone made, and it leaves a record.
/// </para>
/// </summary>
public sealed record RunCeiling(
    long MemMb,
    double? Cores,
    long ServiceMemMb,
    double? ServiceCores,
    string? OverrideEnv,
    string? Advice)
{
    /// <summary>Every run started past the ceiling with the override set, one JSON object per line.</summary>
    public static string OverrideLogPath => Path.Combine(Store.Root, "ceiling-overrides.jsonl");

    /// <summary>
    /// The override log's bound: past it, it is rewritten to its newest half (<see cref="Retention.CapAppendLog"/>).
    /// About 3,000 overrides at the usual line length, which is months of a hub's.
    /// </summary>
    public static long OverrideLogCapBytes => RetentionPolicy.Default.OverridesCapBytes;

    /// <summary>
    /// <c>run-ceiling { mem "2g"; cores 2; service-mem "3g"; service-cores 2; override-env "X"; advice "…" }</c>.
    /// <c>mem</c> is required — a ceiling with no memory figure is not the ceiling this exists for; the
    /// rest are optional, and the service figures default to the run figures.
    /// </summary>
    /// <summary>
    /// This ceiling and <paramref name="other"/> as one, each figure the lower: the machine's ceiling declared in two config files binds
    /// at its strictest (<see cref="Config.ParseMachine"/>). A cores figure one copy leaves unset (no cores ceiling) is the other's. The
    /// service figures are compared as each copy resolved them: a copy that names none has its run figures there (<see cref="Read"/>). The override variable
    /// is kept only when both copies name the same one, so a copy that has none is not escaped by the other's; the advice is the first's.
    /// </summary>
    internal RunCeiling Stricter(RunCeiling other)
    {
        static double? Lower(double? a, double? b) => a is null ? b : b is null ? a : Math.Min(a.Value, b.Value);
        return new RunCeiling(
            Math.Min(MemMb, other.MemMb), Lower(Cores, other.Cores),
            Math.Min(ServiceMemMb, other.ServiceMemMb), Lower(ServiceCores, other.ServiceCores),
            OverrideEnv == other.OverrideEnv ? OverrideEnv : null,
            Advice ?? other.Advice);
    }

    internal static RunCeiling Read(KdlNode n, string where, Func<KdlNode, string, double> parseCores,
        Func<KdlNode, string, long> parseMem)
    {
        if (n.Args.Count > 0)
            throw new FormatException($"{where}: takes a block, as in run-ceiling {{ mem \"2g\"; cores 2 }}");
        long? mem = null, serviceMem = null;
        double? cores = null, serviceCores = null;
        string? overrideEnv = null, advice = null;
        var seen = new HashSet<string>();
        foreach (var child in n.Children)
        {
            if (!seen.Add(child.Name)) throw new FormatException($"{where}: {child.Name} is set twice");
            switch (child.Name)
            {
                case "mem": mem = parseMem(child, where); break;
                case "cores": cores = parseCores(child, where); break;
                case "service-mem": serviceMem = parseMem(child, where); break;
                case "service-cores": serviceCores = parseCores(child, where); break;
                case "override-env":
                    overrideEnv = child.Children.Count == 0 && child.Args.Count == 1
                                  && child.Arg(0) is { Length: > 0 } env && env.All(c => char.IsAsciiLetterOrDigit(c) || c == '_')
                        ? env
                        : throw new FormatException($"{where}: override-env takes one environment variable name, as in override-env \"FLEET_HUB_OK\"");
                    break;
                case "advice":
                    advice = child.Children.Count == 0 && child.Args.Count == 1 && child.Arg(0) is { Length: > 0 } text
                        ? text
                        : throw new FormatException($"{where}: advice takes one string, what to do instead of running past the ceiling");
                    break;
                default:
                    throw new FormatException(
                        $"{where}: unknown setting \"{child.Name}\" (expected mem, cores, service-mem, service-cores, override-env or advice)");
            }
        }
        if (mem is null) throw new FormatException($"{where}: mem is required, as in run-ceiling {{ mem \"2g\" }}");
        return new RunCeiling(mem.Value, cores, serviceMem ?? mem.Value, serviceCores ?? cores, overrideEnv, advice);
    }

    /// <summary>Whether the override variable is set to 1 in this process's environment.</summary>
    public bool Overridden() =>
        OverrideEnv is { } env && Environment.GetEnvironmentVariable(env) == "1";

    /// <summary>
    /// <paramref name="caps"/> lowered to this ceiling, and a description of what it lowered (null when
    /// the run's own caps were already within it, so a limit the run hits is then its own).
    /// <paramref name="machineCpus"/> converts the core count into max-cpu's percentage of the machine.
    /// </summary>
    public (Caps Caps, string? Applied) Apply(Caps caps, bool service, int machineCpus)
    {
        var memMb = service ? ServiceMemMb : MemMb;
        var cores = service ? ServiceCores : Cores;
        var applied = new List<string>();
        if (caps.LimitMemMb is not { } own || own > memMb)
        {
            caps = caps with { LimitMemMb = memMb };
            applied.Add($"limit-mem {Canon.Mem(memMb)}");
        }
        if (cores is { } c && c < machineCpus)
        {
            var whole = Math.Max(1, (int)Math.Ceiling(c));
            if (caps.LimitCpus is not { } ownCpus || ownCpus > whole)
            {
                caps = caps with { LimitCpus = whole };
                applied.Add($"limit-cpus {whole}");
            }
            var pct = Math.Round(c / machineCpus * 100.0, 2);
            // a kill-on-CPU cap is a different promise from a quota: the ceiling holds the tree to its
            // share either way, so a looser or culling max-cpu becomes the ceiling's quota
            if (caps.MaxCpuPct is not { } ownPct || ownPct > pct || caps.KillsOnCpu())
            {
                caps = caps with { MaxCpuPct = pct, MaxCpuAction = "limit" };
                applied.Add(string.Create(CultureInfo.InvariantCulture, $"max-cpu {pct:0.##}% ({c:0.##} cores)"));
            }
        }
        return (caps, applied.Count == 0 ? null : string.Join(", ", applied));
    }

    /// <summary>
    /// What the ceiling's message adds to a run it ended: which ceiling, where it is declared, and the
    /// machine's advice on what to do instead.
    /// </summary>
    public string Explain() =>
        $"this machine's run-ceiling ({Config.MachineConfigPath}) holds every run to it" +
        (OverrideEnv is { } env ? $"; {env}=1 lifts it for a run that must be here" : "") +
        (Advice is { } advice ? $". {advice}" : "");

    /// <summary>Appends one override to <see cref="OverrideLogPath"/>; a log that cannot be written is said, never fatal.</summary>
    public void LogOverride(string command, string[] args, string? cwd)
    {
        var line = new JsonObject
        {
            ["utc"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
            ["env"] = OverrideEnv,
            ["command"] = command,
            ["args"] = new JsonArray([.. args.Select(a => (JsonNode?)a)]),
            ["cwd"] = cwd ?? Directory.GetCurrentDirectory(),
            ["session"] = Scope.CurrentSession(),
            ["pid"] = Environment.ProcessId,
        }.ToJsonString();
        try
        {
            Directory.CreateDirectory(Store.Root);
            // appended and capped under one lock, so a rewrite to the newest half never drops an
            // append that landed between its read and its rename. A lock that stays held is not a
            // reason to lose the record: it is appended anyway, and the next append caps it
            using var held = Retention.ClaimLock(Retention.OverridesLockPath, TimeSpan.FromSeconds(1));
            File.AppendAllText(OverrideLogPath, line + "\n");
            if (held is not null) Retention.CapAppendLogHeld(OverrideLogPath, OverrideLogCapBytes);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"tman: cannot record the override in {OverrideLogPath}: {e.Message}");
        }
    }

    static readonly HashSet<string> PackageManagers = new(StringComparer.Ordinal) { "npm", "pnpm", "yarn", "bun" };
    static readonly HashSet<string> Launchers = new(StringComparer.Ordinal) { "npx", "bunx", "pnpx" };
    static readonly HashSet<string> ServerScripts = new(StringComparer.Ordinal) { "dev", "start", "serve", "preview", "watch" };

    /// <summary>
    /// Whether a command line is recognisably a long-lived server or watcher — the shapes a dev server is
    /// started in (<c>pnpm dev</c>, <c>npm run dev:fixed</c>, <c>next dev</c>, <c>vite</c>, <c>dotnet watch</c>,
    /// …). Deliberately a recogniser of known shapes, not a guess: a command it does not recognise is a
    /// step, and held to the step ceiling, which is the tighter of the two.
    /// </summary>
    public static bool LooksLikeServer(string command, IReadOnlyList<string> args)
    {
        var words = new List<string> { Base(command) };
        words.AddRange(args);
        // a launcher (`npx next dev`, `pnpm exec vite`) runs the tool after it
        if (Launchers.Contains(words[0]) || (PackageManagers.Contains(words[0]) && words.Count > 1 && words[1] is "exec" or "dlx"))
            words = [.. words.Skip(Launchers.Contains(words[0]) ? 1 : 2).SkipWhile(w => w.StartsWith('-'))];
        if (words.Count == 0) return false;
        var tool = Base(words[0]);
        var sub = words.Count > 1 ? words[1] : "";
        if (PackageManagers.Contains(tool))
        {
            var rest = words.Skip(1).SkipWhile(w => w.StartsWith('-')).ToList();
            if (rest.Count > 0 && rest[0] is "run" or "run-script") rest = [.. rest.Skip(1).SkipWhile(w => w.StartsWith('-'))];
            if (rest.Count == 0) return false;
            var script = rest[0];
            var head = script.Split(':')[0];
            return ServerScripts.Contains(script) || ServerScripts.Contains(head);
        }
        return tool switch
        {
            "next" or "astro" or "nuxt" or "nuxi" or "remix" or "wrangler" or "storybook" => sub is "dev" or "start" or "preview",
            "vite" => sub is "" or "dev" or "serve" or "preview" || sub.StartsWith('-'),
            "ng" => sub == "serve",
            "gatsby" => sub == "develop",
            "webpack" or "webpack-cli" => sub == "serve",
            "webpack-dev-server" or "nodemon" or "uvicorn" => true,
            "dotnet" or "tsx" => sub == "watch",
            "flask" => sub == "run",
            "hugo" or "jekyll" => sub is "server" or "serve",
            _ => false,
        };
    }

    static string Base(string path)
    {
        var cut = path.LastIndexOfAny(['/', '\\']);
        var name = cut < 0 ? path : path[(cut + 1)..];
        return name.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? name[..^4] : name;
    }
}
