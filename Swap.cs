using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;

namespace Tman;

/// <summary>
/// `tman swap`: puts another tman at an installed one's path while runs go on, wait, are held and are reserved. Nothing is drained: a run ends with
/// the tman that began it, the next one starts with the new, and both read one store meanwhile (docs/design/scheduling.md §22). It stages the new
/// program beside the old, renames each side given, asks the new one for what the old one answered a moment before, and puts the old one back
/// when it does not say the same.
/// </summary>
internal static class Swap
{
    /// <summary>
    /// The oldest tman this one shares a store with, and so the oldest a swap needs no empty store for. A record change that an older one
    /// cannot live with raises it (the rule: §22); nothing else does. CI runs this build beside the two newest releases (tests/CrossVersion).
    /// </summary>
    internal static readonly Version OldestShared = new(0, 28, 8);

    internal const string OldestFlag = "--oldest-shared";

    /// <summary>One program to put in place: the Linux one, or the Windows one on the same machine.</summary>
    internal sealed record Side(string From, string At);

    /// <summary>How long one question to a tman may take: a full store on a busy machine, or a Windows program started from WSL.</summary>
    static readonly TimeSpan AskFor = TimeSpan.FromSeconds(60);

    /// <summary>What a tman answers for the store it runs on.</summary>
    sealed record Answers(string Version, HashSet<string>? Live, HashSet<string>? Queues, int ConfigErrors);

    internal static int Cmd(string[] argv, string? ownPath)
    {
        string? from = null, at = null, windows = null, windowsAt = null;
        for (var i = 0; i < argv.Length; i++)
        {
            var a = argv[i];
            string Next() => i + 1 < argv.Length ? argv[++i] : throw new FormatException($"flag {a} requires a value");
            switch (a)
            {
                case OldestFlag: Console.WriteLine(OldestShared); return 0;
                case "--at": at = Next(); break;
                case "--windows": windows = Next(); break;
                case "--windows-at": windowsAt = Next(); break;
                default:
                    if (a.StartsWith('-')) throw new FormatException($"unknown flag {a} for 'swap' (see tman swap --help)");
                    from = from is null ? a : throw new FormatException("swap takes one program; the Windows one goes with --windows");
                    break;
            }
        }
        if (from is null) throw new FormatException("swap requires the program to put in place: tman swap <file> [--at <path>]");
        if (windows is null != windowsAt is null) throw new FormatException("--windows and --windows-at go together");
        at ??= Hook.IsProvenTmanExecutable(ownPath) ? ownPath : throw new FormatException("swap needs --at <path>: this tman does not run from an installed file");
        var sides = new List<Side> { new(Path.GetFullPath(from), Installed(at!)) };
        if (windows is not null) sides.Add(new(Path.GetFullPath(windows), Installed(windowsAt!)));
        foreach (var side in sides) if (!File.Exists(side.From)) throw new FormatException($"no such file: {side.From}");
        return Run(sides);
    }

    /// <summary>The file at <paramref name="path"/>, not the link to it: a rename over a link would leave what it points to as it was.</summary>
    static string Installed(string path) =>
        File.Exists(path) && File.ResolveLinkTarget(path, returnFinalTarget: true) is { } target ? target.FullName : Path.GetFullPath(path);

    internal static int Run(IReadOnlyList<Side> sides)
    {
        using var alone = Store.TryClaimLock(Store.MarkerPath("swap.lock"));
        if (alone is null) { Console.Error.WriteLine("tman: another swap is under way"); return 1; }

        var staged = new List<(Side Side, string Next, string Version, Answers? Before)>();
        var done = new List<(Side Side, string? Saved)>();
        try
        {
            // everything that can be refused is refused here, with nothing changed
            foreach (var side in sides)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(side.At)!);
                var next = Free(side.At, "next", side.From);
                staged.Add((side, next, "", null));
                File.Copy(side.From, next);
                // only where it is not so already: a Windows drive in WSL shows every file so, and may refuse to be told
                const UnixFileMode Runs = (UnixFileMode)0b111_101_101;
                if (!OperatingSystem.IsWindows() && (File.GetUnixFileMode(next) & Runs) != Runs) File.SetUnixFileMode(next, Runs);
                if (VersionOf(next) is not { } version) return Refuse($"{side.From} does not run here as a tman; nothing was changed");
                var before = File.Exists(side.At) ? Answer(side.At) : null;
                staged[^1] = (side, next, version, before);
                if (before is { Live: not { Count: 0 } } && CannotMix(before.Version, side.At, version, next) is { } why)
                {
                    Refuse($"{why}, and {(before.Live is { } runs ? $"{runs.Count} run(s) are under way" : $"{before.Version} does not say whether runs are under way")}. " +
                        "Nothing was changed. Let them end (`tman list`), then swap");
                    return Runner.ExitStoppedByTman;
                }
            }
            foreach (var (side, next, version, before) in staged)
            {
                var saved = File.Exists(side.At) ? Save(side) : null;
                // before the rename, so that one that fails halfway is undone too
                done.Add((side, saved));
                Put(next, side.At);
                if (Fault(side.At, version, before, saved) is { } fault) return GoBack(done, fault);
            }
            foreach (var ((side, saved), (_, _, version, before)) in done.Zip(staged))
            {
                var previous = saved is null ? null : Keep(saved, side);
                Console.WriteLine($"tman: {side.At} is now {version}" + (before is null ? "" : $", was {before.Version}") +
                    (before?.Live is { Count: > 0 } live ? $"; {live.Count} run(s) go on" : "") +
                    (previous is null ? "" : $". The way back: tman swap {Canon.Quote(previous)} --at {Canon.Quote(side.At)}"));
            }
            return 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return GoBack(done, e.Message); }
        finally
        {
            foreach (var (_, next, _, _) in staged) Delete(next);
        }
    }

    static int Refuse(string why)
    {
        Console.Error.WriteLine($"tman: {why}");
        return 1;
    }

    /// <summary>Puts back what was there on every side already changed: two sides of one machine are swapped together or not at all.</summary>
    static int GoBack(List<(Side Side, string? Saved)> done, string fault)
    {
        var left = new List<string>();
        foreach (var (side, saved) in done)
            try
            {
                if (saved is null) File.Delete(side.At);
                else Put(saved, side.At);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { left.Add($"{side.At} could not be put back ({e.Message}); the program that was there is {saved}"); }
        return Refuse($"{(left.Count == 0 ? "the swap was undone" : "the swap failed and could not be undone")}: {fault}" + string.Concat(left.Select(l => "\ntman: " + l)));
    }

    /// <summary>
    /// Why a tman of <paramref name="installed"/> and one of <paramref name="incoming"/> cannot share a store, or null when they can. The newer
    /// of the two knows: it says the oldest it shares with. One from before it could say so changed nothing this tman does not know of.
    /// </summary>
    static string? CannotMix(string installed, string installedPath, string incoming, string incomingPath)
    {
        if (Numbers(installed) is not { } a || Numbers(incoming) is not { } b) return null;
        if (a == b) return null;
        var (older, newer, newerPath) = a < b ? (a, b, incomingPath) : (b, a, installedPath);
        var said = Ask(newerPath, "swap", OldestFlag);
        var oldest = said.Exit == 0 && Version.TryParse(said.Out.Trim(), out var v) ? v : OldestShared;
        return older < oldest ? $"tman {newer} shares a store with {oldest} and later, not with {older}" : null;
    }

    /// <summary>The numbers of a version such as 0.30.0-test; null for a build without them.</summary>
    static Version? Numbers(string version) => Version.TryParse(version.Split('-')[0], out var v) ? v : null;

    /// <summary>
    /// What is wrong with the tman now at <paramref name="at"/>, or null. It must answer as its version, know every live run and queue the one
    /// before it knew, read the config as well, and carry one small run through the store from start to end.
    /// </summary>
    static string? Fault(string at, string version, Answers? before, string? saved)
    {
        if (Answer(at) is not { } now) return $"{at} does not answer";
        if (now.Version != version) return $"{at} says it is {now.Version}, not {version}";
        // no answer is a fault, unless the one before could not say either
        if (now.Live is null && before is not { Live: null }) return $"{version} cannot list the runs on this store";
        if (now.Queues is null && before is not { Queues: null }) return $"{version} cannot read this machine's config";
        if (before?.Live is { } live && now.Live is not null)
        {
            // a run that ended meanwhile is no fault: the one before says which are still there
            var missing = live.Except(now.Live).ToList();
            if (missing.Count > 0 && Answer(saved!)?.Live is { } still) missing = missing.Where(still.Contains).ToList();
            if (missing.Count > 0) return $"{version} does not know {missing.Count} live run(s) that {before.Version} knows ({string.Join(", ", missing.Take(3))})";
        }
        if (before?.Queues is { } queues && now.Queues is not null)
        {
            if (queues.Except(now.Queues).ToList() is { Count: > 0 } gone) return $"{version} does not know queue '{gone[0]}' of this machine's config";
            if (now.ConfigErrors > before.ConfigErrors) return $"{version} refuses a part of this machine's config that {before.Version} reads (see `tman queue`)";
        }
        // what the one before cannot carry either (a config neither reads) is not the new one's fault
        var run = SmallRun(at);
        return run.Exit == 0 || saved is not null && SmallRun(saved).Exit != 0 ? null : $"{version} did not carry a small run through (exit {run.Exit}{(run.Err.Length > 0 ? ": " + run.Err.ReplaceLineEndings(" ") : "")})";
    }

    /// <summary>One run of the program itself, named from its own folder: a Windows program started from WSL does not know its path there.</summary>
    static (int Exit, string Out, string Err) SmallRun(string program) =>
        Ask(program, "run", "--no-queue", "--name", "tman-swap-check", "--", "./" + Path.GetFileName(program), "--version");

    static string? VersionOf(string program) =>
        Ask(program, "--version") is { Exit: 0 } said && said.Out.Trim() is var text && text.StartsWith("tman ", StringComparison.Ordinal) ? text[5..] : null;

    static Answers? Answer(string program)
    {
        if (VersionOf(program) is not { } version) return null;
        var live = Read(Ask(program, "list", "--json"), "runs", "id");
        var queue = Ask(program, "queue", "--json");
        return new(version, live, Read(queue, "queues", "name"), Read(queue, "configErrors", null)?.Count ?? 0);
    }

    /// <summary>The strings of the array <paramref name="array"/> of a report, or its objects' <paramref name="field"/>; null when it was not answered.</summary>
    static HashSet<string>? Read((int Exit, string Out, string Err) said, string array, string? field)
    {
        if (said.Exit != 0) return null;
        try
        {
            using var doc = JsonDocument.Parse(said.Out);
            return doc.RootElement.TryGetProperty(array, out var items)
                ? items.EnumerateArray().Select(i => (field is null ? i : i.GetProperty(field)).GetString()!).ToHashSet(StringComparer.Ordinal) : null;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or KeyNotFoundException) { return null; }
    }

    /// <summary>Runs <paramref name="program"/> from its own folder, which a Windows program started from WSL can be in too, and outside any run this one is in.</summary>
    static (int Exit, string Out, string Err) Ask(string program, params string[] args)
    {
        var psi = new ProcessStartInfo(program)
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(program)!,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment.Remove(Runner.ParentIdEnvVar);
        try
        {
            using var proc = Process.Start(psi)!;
            proc.StandardInput.Close();
            var output = proc.StandardOutput.ReadToEndAsync();
            var errors = proc.StandardError.ReadToEndAsync();
            if (!proc.WaitForExit(AskFor)) { proc.Kill(entireProcessTree: true); return (-1, "", $"no answer within {Canon.Duration(AskFor)}"); }
            return (proc.ExitCode, output.GetAwaiter().GetResult(), errors.GetAwaiter().GetResult().Trim());
        }
        catch (Exception e) when (e is Win32Exception or IOException or InvalidOperationException) { return (-1, "", e.Message); }
    }

    /// <summary>
    /// Renames <paramref name="from"/> over <paramref name="at"/>: at no moment is there no program. Windows does not replace a file that runs, but
    /// renames it, so there the running one is moved aside first, and for that moment a new `tman` is not found.
    /// </summary>
    static void Put(string from, string at)
    {
        try { File.Move(from, at, overwrite: true); return; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException && File.Exists(at) && File.Exists(from)) { }
        var aside = Free(at, "aside", from);
        File.Move(at, aside);
        File.Move(from, at);
    }

    /// <summary>A copy of the installed program, to put back. The one an earlier swap kept stays as it is until this swap is good.</summary>
    static string Save(Side side)
    {
        var saved = Free(side.At, "before", side.From);
        try { File.Copy(side.At, saved); return saved; }
        catch { Delete(saved); throw; }
    }

    /// <summary>The copy under the name the way back has, or under its own when that cannot be had: the swap is good by now.</summary>
    static string Keep(string saved, Side side)
    {
        try
        {
            var previous = Free(side.At, "previous", side.From);
            File.Move(saved, previous);
            return previous;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return saved; }
    }

    /// <summary><paramref name="at"/> with a word before its extension: a Windows program must keep its .exe to run.</summary>
    static string Beside(string at, string word) =>
        Path.Combine(Path.GetDirectoryName(at)!, $"{Path.GetFileNameWithoutExtension(at)}.{word}{Path.GetExtension(at)}");

    /// <summary>A free name beside <paramref name="at"/>, the ones an earlier swap left removed where nothing runs from them; never <paramref name="keep"/>.</summary>
    static string Free(string at, string word, string keep)
    {
        for (var n = 1; n <= 100; n++)
        {
            var path = Beside(at, n == 1 ? word : $"{word}-{n}");
            // whatever the case of its letters: a Windows drive has one file for both
            if (!path.Equals(keep, StringComparison.OrdinalIgnoreCase) && Delete(path)) return path;
        }
        throw new IOException($"no free name beside {at}: {Beside(at, word)} and the 99 after it cannot be removed");
    }

    static bool Delete(string path)
    {
        try { File.Delete(path); return true; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }
}
