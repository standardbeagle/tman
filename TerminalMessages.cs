using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Tman;

/// <summary>
/// What a run tells the terminal a person started it in, with the two sequences other terminals read as well: its status while tman itself is
/// what they wait for (OSC 7501, superlogical.com/rex/docs/build/program-status), and for a service the command that brings it back after the
/// terminal is gone (OSC 7577, superlogical.com/rex/docs/build/program-resume).
/// <para>
/// Written to <c>/dev/tty</c>, and only while stderr is a terminal too: a tman that a tool runs has its output read by that tool, and a status
/// of it would stand in place of the tool's own. Nothing here can fail a run or hold it up.
/// </para>
/// </summary>
internal sealed class TerminalMessages
{
    /// <summary>The terminal's secret. Whoever knows it can say what is started after a restart, so it is never written anywhere.</summary>
    internal const string TokenEnvVar = "OSC7577_TOKEN";
    /// <summary>Set by a program that starts this service again itself: two owners would start two copies.</summary>
    internal const string NoResumeEnvVar = "TMAN_NO_RESUME";

    /// <summary>What a terminal has to keep of one resume report, opener and terminator included, and its most arguments.</summary>
    internal const int ResumeLimit = 8192, MostArgs = 64;
    const int MostMessage = 200, MostTitle = 48;
    /// <summary>How often a waiting run looks for a new reason: it is a look at the whole queue.</summary>
    static readonly TimeSpan ReasonEvery = TimeSpan.FromSeconds(10);
    /// <summary>A terminal that takes nothing (Ctrl+S) is given this long, once.</summary>
    static readonly TimeSpan WriteGrace = TimeSpan.FromSeconds(2);
    /// <summary>How much later than its command this tman may handle a signal they both got.</summary>
    static readonly TimeSpan SignalGrace = TimeSpan.FromMilliseconds(500);

    readonly Func<string, bool> _write;
    readonly string? _token;
    readonly string _id, _title;
    bool _standing, _resumable, _stuck;
    string? _said;
    long _looked;

    internal TerminalMessages(RunRecord r, Func<string, bool> write, string? token)
    {
        (_write, _token) = (write, token);
        // an id of its own: `clear` without one takes away every record of the terminal, the command's own too
        _id = "tman/" + r.Id;
        _title = r.Name ?? r.Alias ?? Path.GetFileName(r.Command);
    }

    /// <summary>
    /// For a new run; null where it says nothing. A service's command does not get the token, whether or not tman reports for it: it would
    /// report itself, and come back without its tman and the limits it has here.
    /// </summary>
    internal static TerminalMessages? For(RunRecord r, bool service, bool nested)
    {
        string? token = null;
        if (service)
        {
            token = Environment.GetEnvironmentVariable(TokenEnvVar);
            Environment.SetEnvironmentVariable(TokenEnvVar, null);
            if (Environment.GetEnvironmentVariable(NoResumeEnvVar) is { Length: > 0 }) token = null;
        }
        if (nested || OperatingSystem.IsWindows() || Console.IsErrorRedirected || !Understands(Environment.GetEnvironmentVariable("TERM"))) return null;
        return new TerminalMessages(r, WriteToTerminal, token);
    }

    /// <summary>A terminal that says it knows no sequences (an editor's shell window, a job with a made-up one) would show them as text.</summary>
    internal static bool Understands(string? term) => term is { Length: > 0 } and not "dumb";

    static bool WriteToTerminal(string text)
    {
        try
        {
            // shared for writing too: any other share locks the terminal against the next one who opens it so
            using var tty = new FileStream("/dev/tty", FileMode.Open, FileAccess.Write, FileShare.ReadWrite, bufferSize: 0);
            // a job in the background is not what the terminal shows, and under `stty tostop` the write would stop it
            if (tcgetpgrp((int)tty.SafeFileHandle.DangerousGetHandle()) != getpgrp()) return true;
            tty.Write(Encoding.UTF8.GetBytes(text));
            return true;
        }
        // no terminal, or it has gone
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException) { return false; }
    }

    [DllImport("libc")]
    static extern int tcgetpgrp(int fd);

    [DllImport("libc")]
    static extern int getpgrp();

    void Send(string sequence)
    {
        if (_stuck) return;
        var write = Task.Run(() => _write(sequence));
        // one that does not take this is not given more: it would come late and out of order
        if (!write.Wait(WriteGrace) || !write.Result) _stuck = true;
    }

    // ── status ──────────────────────────────────────────────────────────────────────────────────

    /// <summary>The run did not start at this look at the queue.</summary>
    internal void Waits(RunRecord r, NamedQueue queue, int? position)
    {
        if (_stuck || (_standing && Stopwatch.GetElapsedTime(_looked) < ReasonEvery)) return;
        _looked = Stopwatch.GetTimestamp();
        var why = r.Waiting?.Reservation ?? WaitReason.Now(r, queue);
        Status("working", $"queued for '{queue.Name}'" + (position is { } at ? $", position {at}" : "") + (why is null ? "" : $": {why}"));
    }

    /// <summary>The run waits for something that is not its queue.</summary>
    internal void Waits(string why) => Status("working", "queued: " + why);

    /// <summary>The run is admitted: from here the terminal is the command's.</summary>
    internal void HandsOver()
    {
        if (!_standing) return;
        (_standing, _said) = (false, null);
        Send($"\e]7501;state=clear:id={_id}\e\\");
    }

    void Status(string state, string message)
    {
        var said = $"\e]7501;state={state}:id={_id}:app=tman:title={Base64(Line(_title, MostTitle))}:msg={Base64(Line(message, MostMessage))}\e\\";
        if (said == _said) return;
        (_standing, _said) = (true, said);
        Send(said);
    }

    // ── resume ──────────────────────────────────────────────────────────────────────────────────

    /// <summary>Reports this tman's own command line, so what comes back is the service with its queue, limits and rules.</summary>
    internal void Resumable(IReadOnlyList<string> argv, string cwd)
    {
        if (_token is null || ResumeReport(Environment.ProcessId, DateTimeOffset.UtcNow, argv, cwd, _token) is not { } report) return;
        _resumable = true;
        Send(report);
    }

    /// <summary>
    /// The run is over. The report stays when the terminal or a signal ended it, for that is when it is wanted, and is taken back otherwise. A
    /// crash loop is said: the command is gone, and nobody else says why.
    /// </summary>
    /// <param name="stopWords">What signal this tman got, if it got one (<see cref="Interrupt.StopWords"/>).</param>
    internal void Ends(RunRecord r, Func<string?> stopWords)
    {
        // the command can get the terminal's signal and leave before this tman has handled its own
        if (_resumable && r is { ExitCode: 128 + 1 or 128 + 15, KillRequested: false })
            SpinWait.SpinUntil(() => stopWords() is not null, SignalGrace);
        if (_resumable && !WasSignalled(r, stopWords()))
        {
            _resumable = false;
            Send(Signed($"pid={Environment.ProcessId}:time={DateTimeOffset.UtcNow.ToUnixTimeSeconds()}:clear=1", _token!));
        }
        if (r.Supervised?.End == ServiceKeeper.CrashLooping) Status("error", "crash loop: tman does not start it again");
        else if (r.QueueTimedOut) Status("error", r.KillReason ?? "queue timeout");
        else HandsOver();
    }

    /// <summary>
    /// Whether a SIGTERM, a SIGHUP or a caller that went ended the run, and no person. A command that somebody ended by such a signal, and tman
    /// not, ended by itself: not every terminal sees that the process has gone.
    /// </summary>
    internal static bool WasSignalled(RunRecord r, string? stopWords) =>
        !r.KillRequested && r.KillReason != ServiceKeeper.Interrupted
        && (stopWords is not null || r.KillReason?.StartsWith(Admission.CancelledReason + ":", StringComparison.Ordinal) == true);

    /// <summary>
    /// How this process was started. A bare name stays one: it is looked up again then, and an update may have moved the program. Under
    /// `dotnet tman.dll` the host is part of the command.
    /// </summary>
    internal static IReadOnlyList<string> OwnCommandLine(IReadOnlyList<string> args, string? program)
    {
        if (program is null) return args;
        if (Path.GetFileNameWithoutExtension(program) == "dotnet") return [program, Path.GetFullPath(args[0]), .. args.Skip(1)];
        var bare = args[0].Length > 0 && args[0][0] != '-' && !args[0].Contains('/') && !args[0].EndsWith(".dll", StringComparison.Ordinal);
        return [bare ? args[0] : program, .. args.Skip(1)];
    }

    /// <summary>Null for a command line that no report can carry: too long, too many arguments, or a control character in one.</summary>
    internal static string? ResumeReport(int pid, DateTimeOffset now, IReadOnlyList<string> argv, string cwd, string token)
    {
        if (token.Length == 0 || argv.Count is 0 or > MostArgs || !Path.IsPathRooted(cwd)) return null;
        if (argv.Append(cwd).Any(a => a.Any(char.IsControl) || !IsWhole(a))) return null;
        var report = Signed($"pid={pid}:time={now.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)}:argv={string.Join(',', argv.Select(Base64))}:cwd={Base64(cwd)}", token);
        return report.Length <= ResumeLimit ? report : null;
    }

    internal static string Signed(string body, string token) =>
        $"\e]7577;{body}:mac={Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{body}:{token}")))}\e\\";

    static string Base64(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text));

    /// <summary>False for text that is no Unicode: an argument of other bytes would come back as another one.</summary>
    static bool IsWhole(string text)
    {
        if (text.Contains('\uFFFD')) return false;
        for (var i = 0; i < text.Length; i++)
        {
            if (!char.IsSurrogate(text[i])) continue;
            if (!char.IsSurrogatePair(text, i)) return false;
            i++;
        }
        return true;
    }

    /// <summary>One line without control characters, cut to <paramref name="most"/> characters.</summary>
    static string Line(string text, int most)
    {
        var line = string.Concat(text.EnumerateRunes().Select(r => Rune.IsControl(r) ? " " : r.ToString()));
        if (line.Length <= most) return line;
        var end = most - 1;
        if (char.IsHighSurrogate(line[end - 1])) end--;
        return line[..end] + "…";
    }
}
