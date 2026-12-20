namespace Tman;

/// <summary>
/// What a run without size labels runs, told apart from what it is called. A run fleet-run does not label is keyed by its
/// bucket, the name (or command) in its scope directory, and a harness that gives each attempt its own name and its own clone
/// (worktrack's hardset arms: <c>tman run --name hardset-&lt;task&gt;-&lt;model&gt;-&lt;label&gt; -- build-and-test.sh [filter]</c>
/// from <c>wt/&lt;task&gt;/&lt;arm&gt;</c>) makes every key new, so none ever reaches the runs a prediction needs. Two facts are
/// the same across those runs: the repository the scope directory belongs to (<see cref="RepoOf"/>), and the command with its
/// arguments reduced to their shape (<see cref="ArgShape"/>). <see cref="History.Predict"/> falls back on runs that share them.
/// </summary>
public static class WorkIdentity
{
    /// <summary>Directories walked up from a scope directory looking for its <c>.git</c>.</summary>
    const int MaxDepth = 64;
    /// <summary>Lines of a git config read for its origin: a config is a few dozen lines, and a bound costs nothing.</summary>
    const int MaxConfigLines = 4000;
    const int MaxShapeTokens = 12;
    const int MaxShapeChars = 200;

    /// <summary>The replay's repositories, read on the recorded machine rather than the one replaying (tests/Tman.Replay).</summary>
    internal static Func<string, string?>? RepoOverride;

    /// <summary>
    /// The repository <paramref name="dir"/> belongs to, read from files alone (no git process), with the directory's path inside
    /// the work tree after a <c>#</c> when it is not the root (<c>github.com/standardbeagle/track#v2</c>). In order:
    /// <list type="bullet">
    ///   <item>the origin URL of its git directory, normalised (scheme, user and <c>.git</c> dropped, lower case), the common
    ///     directory's for a linked worktree (<c>.git</c> a file naming <c>gitdir:</c>, whose <c>commondir</c> names the repository);</item>
    ///   <item>else the origin of the repository its objects borrow (<c>objects/info/alternates</c>): a clone made with
    ///     <c>--shared</c>/<c>--reference</c> and its remote removed, as hardset's arms are, still names its source that way;
    ///     that repository's path when it has no origin either;</item>
    ///   <item>else the git directory's path: worktrees of one repository still share it.</item>
    /// </list>
    /// Null when no <c>.git</c> is above <paramref name="dir"/>, or it cannot be read. Never throws.
    /// </summary>
    public static string? RepoOf(string? dir)
    {
        if (string.IsNullOrEmpty(dir)) return null;
        if (RepoOverride is { } probe) return probe(dir);
        try
        {
            var root = Canon.Dir(dir);
            var top = root;
            string? dotGit = null;
            for (var i = 0; i < MaxDepth && top is not null; i++)
            {
                var candidate = Path.Combine(top, ".git");
                if (Directory.Exists(candidate) || File.Exists(candidate)) { dotGit = candidate; break; }
                top = Path.GetDirectoryName(top);
            }
            if (dotGit is null || top is null) return null;
            var gitDir = File.Exists(dotGit) ? LinkedGitDir(dotGit, top) : dotGit;
            if (gitDir is null) return null;
            var id = Origin(gitDir) ?? Borrowed(gitDir) ?? "dir:" + Canon.Dir(gitDir);
            var sub = Path.GetRelativePath(top, root).Replace('\\', '/');
            return sub is "." or "" ? id : id + "#" + sub;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }

    /// <summary>The repository's git directory of a linked worktree: <c>gitdir:</c> in the file, then its <c>commondir</c>.</summary>
    static string? LinkedGitDir(string file, string top)
    {
        var line = File.ReadLines(file).FirstOrDefault(l => l.StartsWith("gitdir:", StringComparison.Ordinal));
        if (line is null) return null;
        var gitDir = Path.GetFullPath(Path.Combine(top, line["gitdir:".Length..].Trim()));
        var common = Path.Combine(gitDir, "commondir");
        if (File.Exists(common) && File.ReadLines(common).FirstOrDefault()?.Trim() is { Length: > 0 } c)
            gitDir = Path.GetFullPath(Path.Combine(gitDir, c));
        return gitDir;
    }

    /// <summary>The repository whose objects <paramref name="gitDir"/> borrows: its origin, else its path.</summary>
    static string? Borrowed(string gitDir)
    {
        var alternates = Path.Combine(gitDir, "objects", "info", "alternates");
        if (!File.Exists(alternates)) return null;
        var first = File.ReadLines(alternates).Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0 && !l.StartsWith('#'));
        if (first is null) return null;
        var objects = Path.GetFullPath(Path.Combine(gitDir, "objects", first));
        var source = Path.GetFileName(objects.TrimEnd('/', '\\')) == "objects" ? Path.GetDirectoryName(objects.TrimEnd('/', '\\'))! : objects;
        return Origin(source) ?? "alt:" + Canon.Dir(source);
    }

    /// <summary><c>[remote "origin"] url</c> of a git directory's config, normalised; null without one.</summary>
    static string? Origin(string gitDir)
    {
        var config = Path.Combine(gitDir, "config");
        if (!File.Exists(config)) return null;
        var inOrigin = false;
        foreach (var raw in File.ReadLines(config).Take(MaxConfigLines))
        {
            var line = raw.Trim();
            if (line.StartsWith('['))
            {
                inOrigin = line.Replace(" ", "").Equals("[remote\"origin\"]", StringComparison.OrdinalIgnoreCase);
                continue;
            }
            if (!inOrigin) continue;
            var eq = line.IndexOf('=');
            if (eq > 0 && line[..eq].Trim().Equals("url", StringComparison.OrdinalIgnoreCase))
                return NormaliseUrl(line[(eq + 1)..].Trim());
        }
        return null;
    }

    /// <summary>
    /// One spelling per repository: <c>git@github.com:a/b.git</c>, <c>https://github.com/a/b</c> and <c>ssh://git@github.com/a/b.git</c>
    /// are all <c>github.com/a/b</c>. A local path stays a path.
    /// </summary>
    internal static string NormaliseUrl(string url)
    {
        var u = url.Trim().Trim('"');
        var scheme = u.IndexOf("://", StringComparison.Ordinal);
        if (scheme >= 0) u = u[(scheme + 3)..];
        else if (u.IndexOf(':') is > 0 and var colon && !u[..colon].Contains('/') && colon > 1) u = u[..colon] + "/" + u[(colon + 1)..];
        var at = u.IndexOf('@');
        var slash = u.IndexOf('/');
        if (at >= 0 && (slash < 0 || at < slash)) u = u[(at + 1)..];
        u = u.TrimEnd('/');
        if (u.EndsWith(".git", StringComparison.OrdinalIgnoreCase)) u = u[..^4];
        return u.ToLowerInvariant();
    }

    /// <summary>
    /// A command with its arguments reduced to their shape, so runs of the same work compare equal whatever they filter on or
    /// point at: <c>dotnet test tests/X.Test --filter FullyQualifiedName~Y</c> is <c>dotnet test tests/X.Test --filter *</c>,
    /// <c>build-and-test.sh FullyQualifiedName~Z</c> is <c>build-and-test.sh *</c> and a bare <c>build-and-test.sh</c> stays
    /// itself. The rules:
    /// <list type="bullet">
    ///   <item>the program is its file name;</item>
    ///   <item>a flag keeps its name (<c>--tier=db</c> is <c>--tier=*</c>), and every argument after a flag that is not one is a
    ///     value: <c>*</c>;</item>
    ///   <item>before the first flag, a subcommand word (<c>test</c>, <c>run</c>, lower case) or a path (a script, a project)
    ///     is kept, as a path relative to <paramref name="scopeDir"/> when it is under it; anything else (a filter, a number, a
    ///     test name) is <c>*</c>;</item>
    ///   <item>runs of <c>*</c> collapse to one, and the shape is cut at 12 words.</item>
    /// </list>
    /// </summary>
    public static string ArgShape(string command, IReadOnlyList<string> args, string? scopeDir = null)
    {
        var shape = string.Join(' ', Words(command, args, scopeDir, detail: false).Select(w => w.Text));
        return shape.Length <= MaxShapeChars ? shape : shape[..MaxShapeChars];
    }

    /// <summary>
    /// The argument detail: <see cref="ArgShape"/> with each value cut to its lead instead of <c>*</c>, up to and including its first
    /// <c>/ ~ . = :</c>, else its first 12 characters (<c>--select e2e/assigned.spec.ts</c> is <c>--select e2e/</c>, <c>--select
    /// tests/A.cs</c> is <c>--select tests/</c>), so runs of one shape that select different suites can be told apart
    /// (<see cref="HistorySplit"/>). It would hold text of the arguments, so only a keyed hash (<see cref="HistoryKey"/>) of each word is
    /// given. Null when it cannot be hashed.
    /// </summary>
    public static string? FiledDetail(string command, IReadOnlyList<string> args, string? scopeDir = null)
    {
        var hashes = Words(command, args, scopeDir, detail: true).Select(w => HistoryKey.Digest(w.Text)).ToList();
        return hashes.Contains(null) ? null : string.Join(' ', hashes);
    }

    /// <summary>
    /// What to call word <paramref name="word"/> of the run's detail without saying what it holds: <c>--select</c>, <c>the value of
    /// --select</c>, else <c>argument 3</c>.
    /// </summary>
    internal static string WordName(int word, string command, IReadOnlyList<string> args, string? scopeDir = null)
    {
        var words = Words(command, args, scopeDir, detail: true);
        if (word >= words.Count) return "the arguments it lacks";
        if (word == 0) return "the program";
        var at = words[word].Arg;
        if (FlagName(args[at]) is { } flag) return args[at].Contains('=') ? "the value of " + flag : flag;
        return at > 0 && !args[at - 1].Contains('=') && FlagName(args[at - 1]) is { } before ? "the value of " + before : $"argument {at + 1}";
    }

    /// <summary>A flag's name when it is only a name: <c>--select</c>, <c>-c</c>; null for <c>-pSECRET</c>, which holds a value.</summary>
    static string? FlagName(string arg)
    {
        var eq = arg.IndexOf('=');
        var name = eq > 0 ? arg[..eq] : arg;
        if (name.Length == 2 && name[0] == '-' && char.IsAsciiLetter(name[1])) return name;
        return name.Length is > 2 and <= 32 && name.StartsWith("--", StringComparison.Ordinal) && name.Skip(2).All(c => char.IsAsciiLetterLower(c) || c == '-') ? name : null;
    }

    /// <summary>A shape's words, each with the index of the argument it came from (-1 for the program).</summary>
    static List<(string Text, int Arg)> Words(string command, IReadOnlyList<string> args, string? scopeDir, bool detail)
    {
        var words = new List<(string Text, int Arg)> { (Canon.CommandLabel(command), -1) };
        var afterFlag = false;
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            string word;
            if (arg.Length > 1 && arg[0] == '-' && !arg.Contains(' '))
            {
                var eq = arg.IndexOf('=');
                word = eq > 0 ? arg[..eq] + "=" + (detail ? Lead(arg[(eq + 1)..]) : "*") : arg;
                afterFlag = true;
            }
            else if (!afterFlag && KeptPositional(arg, scopeDir) is { } kept) word = kept;
            else word = detail ? Lead(arg) : "*";
            if (word == words[^1].Text && (word == "*" || detail)) continue;
            words.Add((word, i));
            if (words.Count >= MaxShapeTokens) break;
        }
        return words;
    }

    static string Lead(string value)
    {
        var cut = value.IndexOfAny(['/', '~', '.', '=', ':', ' ']);
        var lead = cut >= 0 ? value[..(cut + 1)] : value;
        return lead.Length <= 12 ? lead : lead[..12];
    }

    /// <summary>
    /// <see cref="ArgShape"/> as the history files and compares it: the program, and a keyed hash (<see cref="HistoryKey"/>) of the rest. A
    /// shape still holds words of the command line (a path, a lower-case word, <c>-pSECRET</c>). Null when it cannot be hashed.
    /// </summary>
    public static string? FiledShape(string shape)
    {
        var program = ProgramOf(shape);
        return shape == program ? program : HistoryKey.Digest(shape) is { } hash ? program + " " + hash : null;
    }

    static string? KeptPositional(string arg, string? scopeDir)
    {
        if (arg.Length is 0 or > 160) return null;
        if (IsSubcommand(arg)) return arg;
        if (arg.IndexOfAny(['~', '|', '*', '?', '=', ':', ';', '$', ' ', '"', '\'', '(', ')', '&', '<', '>', ',']) >= 0) return null;
        if (!arg.Contains('/') && !arg.Contains('\\') && !HasExtension(arg)) return null;
        if (Path.IsPathRooted(arg) && scopeDir is { Length: > 0 })
        {
            var rel = Path.GetRelativePath(scopeDir, arg).Replace('\\', '/');
            return rel.StartsWith("..", StringComparison.Ordinal) ? arg : rel;
        }
        return arg;
    }

    /// <summary><c>test</c>, <c>run</c>, <c>build-all</c>: a lower-case word, as subcommands are.</summary>
    static bool IsSubcommand(string arg)
    {
        if (arg.Length > 24 || !char.IsAsciiLetterLower(arg[0])) return false;
        foreach (var c in arg)
            if (!char.IsAsciiLetterLower(c) && !char.IsAsciiDigit(c) && c != '-') return false;
        return true;
    }

    /// <summary>A file name with an extension (<c>x.sh</c>, <c>App.csproj</c>), not a dotted test name (<c>A.B.C</c>).</summary>
    static bool HasExtension(string arg)
    {
        var dot = arg.LastIndexOf('.');
        if (dot <= 0 || dot == arg.Length - 1) return false;
        var ext = arg[(dot + 1)..];
        if (ext.Length > 8) return false;
        foreach (var c in ext)
            if (!char.IsAsciiLetterLower(c) && !char.IsAsciiDigit(c)) return false;
        return arg.Count(c => c == '.') == 1;
    }

    /// <summary>The program of a shape: its first word.</summary>
    public static string ProgramOf(string shape)
    {
        var sp = shape.IndexOf(' ');
        return sp < 0 ? shape : shape[..sp];
    }

    /// <summary>The scope a run's repository is read from: its project root, else its working directory.</summary>
    public static string? ScopeOf(RunRecord r) => r.ProjectRoot ?? r.Cwd;
}
