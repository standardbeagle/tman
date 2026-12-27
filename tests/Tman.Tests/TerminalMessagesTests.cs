using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Tman;
using Xunit;

namespace Tman.Tests;

/// <summary>What a run writes to a person's terminal, sequence by sequence.</summary>
[Collection("cwd")]
public class TerminalMessagesTests
{
    const string Token = "dummy-token-replace-me";
    static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1795543200);

    static string Text(string base64) => Encoding.UTF8.GetString(Convert.FromBase64String(base64));

    static RunRecord Run(Supervised? supervised = null) => new()
    {
        Id = "0b2e5ee52c4f3a91", Name = "web", Command = "/usr/bin/npm", Args = ["start"], Cwd = "/", Supervised = supervised,
    };

    [Fact]
    public void TheMacIsTheOneOfTheSpecificationsOwnExample() =>
        Assert.EndsWith(":mac=9dbb99bfb856749a87563839d7ce9062818d78cf25909db93f309e0cd3b1909b\e\\", TerminalMessages.Signed(
            "pid=74877:time=1795543200:argv=bnZpbQ==,LVM=,L2hvbWUvdXNlci8ubG9jYWwvc3RhdGUvbnZpbS9zZXNzaW9ucy84ZjJjMWQudmlt", Token));

    [Fact]
    public void AReportHasTheCommandLineAndTheDirectory()
    {
        var report = TerminalMessages.ResumeReport(7, Now, ["tman", "run", "--service", "--", "a b", "", "ü"], "/srv/a b", Token)!;
        var m = Regex.Match(report, @"^\e\]7577;pid=7:time=1795543200:argv=([^:]+):cwd=([^:]+):mac=[0-9a-f]{64}\e\\$");
        Assert.True(m.Success, report);
        Assert.Equal(["tman", "run", "--service", "--", "a b", "", "ü"], m.Groups[1].Value.Split(',').Select(Text));
        Assert.Equal("/srv/a b", Text(m.Groups[2].Value));
        Assert.DoesNotContain(Token, report);
    }

    [Fact]
    public void ACommandLineThatNoReportCanCarryIsNotReported()
    {
        string? Report(params string[] argv) => TerminalMessages.ResumeReport(7, Now, argv, "/", Token);
        Assert.Null(Report("tman", "two\nlines"));
        Assert.Null(Report("tman", "no character \ud83d"));
        Assert.Null(Report("tman", new string('x', TerminalMessages.ResumeLimit)));
        Assert.NotNull(Report([.. Enumerable.Repeat("x", TerminalMessages.MostArgs)]));
        Assert.Null(Report([.. Enumerable.Repeat("x", TerminalMessages.MostArgs + 1)]));
    }

    [Theory]
    [InlineData("tman", "/opt/tman", "tman")]
    [InlineData("./tman", "/opt/tman", "/opt/tman")]
    [InlineData("/opt/tman.dll", "/opt/tman", "/opt/tman")]
    public void TheProgramIsABareNameOrAnAbsolutePath(string typed, string program, string expected) =>
        Assert.Equal([expected, "run"], TerminalMessages.OwnCommandLine([typed, "run"], program));

    [Fact]
    public void UnderDotnetTheHostIsPartOfTheCommand() =>
        Assert.Equal(["/usr/bin/dotnet", Path.GetFullPath("/opt/tman.dll"), "run"], TerminalMessages.OwnCommandLine(["/opt/tman.dll", "run"], "/usr/bin/dotnet"));

    [Theory]
    [InlineData(false, null, null, null, false)]                               // ended by itself
    [InlineData(true, "killed", 143, null, false)]                             // tman kill
    [InlineData(false, "interrupted", 130, null, false)]                       // Ctrl+C
    [InlineData(false, "cancelled while queued", null, null, false)]           // Ctrl+C in the queue
    [InlineData(false, "terminated", null, "terminated", true)]
    [InlineData(false, null, 143, "terminated", true)]
    [InlineData(false, null, 143, null, false)]                                // somebody ended the command, and not tman
    [InlineData(false, "cancelled while queued: its terminal closed", null, null, true)]
    public void TheReportStays_OnlyWhereNoPersonEndedTheService(bool killed, string? reason, int? exit, string? stopWords, bool stays)
    {
        var sent = new List<string>();
        var r = Run(new Supervised { Restart = ServiceKeeper.Never });
        var terminal = new TerminalMessages(r, s => { sent.Add(s); return true; }, Token);
        terminal.Resumable(["tman", "run"], "/");
        (r.KillRequested, r.KillReason, r.ExitCode, r.State) = (killed, reason, exit, RunState.Exited);
        terminal.Ends(r, () => stopWords);
        Assert.Equal(stays ? 1 : 2, sent.Count);
        if (!stays) Assert.Matches(@"^\e\]7577;pid=\d+:time=\d+:clear=1:mac=[0-9a-f]{64}\e\\$", sent[1]);
    }

    [Fact]
    public void AWaitingRunSaysWhereItStands_AndClearsOnlyItsOwnRecord()
    {
        using var home = new TempDir();
        var before = Environment.GetEnvironmentVariable("TMAN_HOME");
        Environment.SetEnvironmentVariable("TMAN_HOME", home.Path);
        try
        {
            var sent = new List<string>();
            var r = Run();
            r.Waiting = new() { Reservation = "kept free\nfor another" };
            var terminal = new TerminalMessages(r, s => { sent.Add(s); return true; }, null);
            var queue = new NamedQueue("default", 4, 4096, TimeSpan.FromMinutes(10), 1, 512);
            terminal.Waits(r, queue, 3);
            terminal.Waits(r, queue, 2);   // at once after the first: not said
            var m = Regex.Match(Assert.Single(sent), @"^\e\]7501;state=working:id=tman/0b2e5ee52c4f3a91:app=tman:title=([^:]+):msg=([^:]+)\e\\$");
            Assert.True(m.Success, sent[0]);
            Assert.Equal("web", Text(m.Groups[1].Value));
            Assert.Equal("queued for 'default', position 3: kept free for another", Text(m.Groups[2].Value));
            terminal.HandsOver();
            terminal.HandsOver();
            r.ExitCode = 1;   // a command that failed is no error of tman
            terminal.Ends(r, () => null);
            Assert.Equal("\e]7501;state=clear:id=tman/0b2e5ee52c4f3a91\e\\", Assert.Single(sent.Skip(1)));
        }
        finally { Environment.SetEnvironmentVariable("TMAN_HOME", before); }
    }

    [Fact]
    public void ASignalThatTmanHandlesAfterItsCommandHasGone_StillKeepsTheReport()
    {
        var sent = new List<string>();
        var r = Run(new Supervised { Restart = ServiceKeeper.Never });
        var terminal = new TerminalMessages(r, s => { sent.Add(s); return true; }, Token);
        terminal.Resumable(["tman", "run"], "/");
        r.ExitCode = 129;
        var looks = 0;
        terminal.Ends(r, () => ++looks > 3 ? "its terminal closed" : null);
        Assert.Single(sent);
    }

    [Theory]
    [InlineData("xterm-256color", true)]
    [InlineData("dumb", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void ATerminalThatKnowsNoSequencesGetsNone(string? term, bool understands) => Assert.Equal(understands, TerminalMessages.Understands(term));

    [Fact]
    public void ACrashLoopIsAnError()
    {
        var sent = new List<string>();
        new TerminalMessages(Run(new Supervised { Restart = ServiceKeeper.Always, End = ServiceKeeper.CrashLooping }), s => { sent.Add(s); return true; }, null).Ends(
            Run(new Supervised { Restart = ServiceKeeper.Always, End = ServiceKeeper.CrashLooping }), () => null);
        Assert.Contains("state=error:", Assert.Single(sent));
    }

    [Fact]
    public void ATerminalThatTakesNothingIsNotTriedAgain()
    {
        var tries = 0;
        var r = Run(new Supervised { Restart = ServiceKeeper.Never });
        var terminal = new TerminalMessages(r, _ => { tries++; return false; }, Token);
        terminal.Resumable(["tman", "run"], "/");
        terminal.Ends(r, () => null);
        Assert.Equal(1, tries);
    }
}

/// <summary>The built tman in a real terminal, made by util-linux's `script`: the steps of tests/Statewalk/models/terminal-resume.kdl.</summary>
public class TerminalMessagesInATerminalTests : IDisposable
{
    const string Token = "a-token-of-this-test";
    readonly TempDir _home = new(), _cwd = new();
    readonly StringBuilder _said = new();

    public void Dispose()
    {
        _home.Dispose();
        _cwd.Dispose();
    }

    sealed class InATerminalFact : FactAttribute
    {
        public InATerminalFact()
        {
            if (!OperatingSystem.IsLinux() || !File.Exists("/usr/bin/script")) Skip = "needs util-linux's script";
        }
    }

    Process Start(string tmanArgs, bool windowOwnsIt = false)
    {
        var psi = new ProcessStartInfo("/usr/bin/script")
        {
            WorkingDirectory = _cwd.Path, RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false,
        };
        var dotnet = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet";
        foreach (var a in new[] { "-qfec", $"exec '{dotnet}' '{typeof(Tman.Program).Assembly.Location}' {tmanArgs}", "/dev/null" }) psi.ArgumentList.Add(a);
        foreach (var name in TmanProcess.Inherited) psi.Environment.Remove(name);
        psi.Environment["TMAN_HOME"] = _home.Path;
        psi.Environment["SHELL"] = "/bin/sh";
        psi.Environment["TERM"] = "xterm-256color";
        psi.Environment[TerminalMessages.TokenEnvVar] = Token;
        psi.Environment.Remove(TerminalMessages.NoResumeEnvVar);
        if (windowOwnsIt) psi.Environment[TerminalMessages.NoResumeEnvVar] = "1";
        var proc = Process.Start(psi)!;
        proc.OutputDataReceived += (_, e) => { lock (_said) _said.Append(e.Data).Append('\n'); };
        proc.BeginOutputReadLine();
        return proc;
    }

    string Said { get { lock (_said) return _said.ToString(); } }

    async Task Ended(Process proc)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try { await proc.WaitForExitAsync(deadline.Token); }
        catch (OperationCanceledException)
        {
            proc.Kill(entireProcessTree: true);
            throw new TimeoutException($"it did not end; it said: {Said}");
        }
    }

    static MatchCollection Reports(string said) => Regex.Matches(said, @"\e\]7577;pid=(\d+):time=\d+:(argv|clear)=([^:]+)");

    [InATerminalFact]
    public async Task AServiceIsReportedAsTman_ItsCommandHasNoToken_AndItsEndTakesTheReportBack()
    {
        using var proc = Start("run --service -- sh -c 'echo \"has[$OSC7577_TOKEN]\"'");
        await Ended(proc);
        var said = Said;
        Assert.Contains("has[]", said);
        Assert.DoesNotContain(Token, said);
        var reports = Reports(said);
        Assert.Equal(["argv", "clear"], reports.Select(m => m.Groups[2].Value));
        var argv = reports[0].Groups[3].Value.Split(',').Select(a => Encoding.UTF8.GetString(Convert.FromBase64String(a))).ToList();
        Assert.Equal([typeof(Tman.Program).Assembly.Location, "run", "--service", "--", "sh", "-c"], argv.Skip(1).Take(6));
        Assert.True(Path.IsPathRooted(argv[0]));
    }

    async Task Says(string words)
    {
        var since = Stopwatch.GetTimestamp();
        while (!Said.Contains(words, StringComparison.Ordinal))
        {
            if (Stopwatch.GetElapsedTime(since) > TimeSpan.FromSeconds(40)) throw new TimeoutException($"it did not say {words}; it said: {Said}");
            await Task.Delay(50);
        }
    }

    [InATerminalFact]
    public async Task CtrlCTakesTheReportBack()
    {
        using var proc = Start("run --service -- sh -c 'echo is-up; exec sleep 60'");
        await Says("is-up");
        proc.StandardInput.Write('\x03');
        proc.StandardInput.Flush();
        await Ended(proc);
        Assert.Equal(["argv", "clear"], Reports(Said).Select(m => m.Groups[2].Value));
    }

    [InATerminalFact]
    public async Task ARunWhoseErrorsGoElsewhere_WritesNothingToTheTerminal()
    {
        using var proc = Start("run --service -- sh -c 'echo is-up' 2>/dev/null");
        await Ended(proc);
        Assert.Contains("is-up", Said);
        Assert.Empty(Reports(Said));
    }

    [InATerminalFact]
    public async Task AServiceStartedWhileItsPredecessorIsEnding_WaitsForIt()
    {
        using var first = Start("run --service --name web -- sh -c 'trap \"sleep 2; echo saved; exit 0\" TERM; echo is-up; while :; do sleep 0.1; done'");
        await Says("is-up");
        using var kill = Process.Start("kill", ["-TERM", Assert.Single(Reports(Said)).Groups[1].Value]);
        var asked = Stopwatch.GetTimestamp();
        while (Directory.EnumerateFiles(Path.Combine(_home.Path, "runs"), "*.json").All(f => !File.ReadAllText(f).Contains("\"StopAskedUtc\": \"") && !File.ReadAllText(f).Contains("\"StopAskedUtc\":\"")))
        {
            Assert.True(Stopwatch.GetElapsedTime(asked) < TimeSpan.FromSeconds(20), "it was not asked to stop");
            await Task.Delay(20);
        }
        var second = await TmanProcess.Run(_home.Path, _cwd.Path, null, "run", "--service", "--name", "web", "--", "echo", "second");
        await Ended(first);
        Assert.Contains("saved", Said);
        Assert.Contains("second", second.Out);
        Assert.Contains("is ending", second.Err);
        Assert.Equal(0, second.Exit);
    }

    [InATerminalFact]
    public async Task ASignalToTmanLeavesTheReport()
    {
        using var proc = Start("run --service -- sh -c 'echo is-up; exec sleep 60'");
        await Says("is-up");
        using var kill = Process.Start("kill", ["-TERM", Assert.Single(Reports(Said)).Groups[1].Value]);
        await Ended(proc);
        Assert.Single(Reports(Said));
    }

    [InATerminalFact]
    public async Task WhatAnotherProgramStartsAgain_IsNotReported_AndHasNoTokenEither()
    {
        using var proc = Start("run --service -- sh -c 'echo \"has[$OSC7577_TOKEN]\"'", windowOwnsIt: true);
        await Ended(proc);
        Assert.Contains("has[]", Said);
        Assert.Empty(Reports(Said));
    }

    [InATerminalFact]
    public async Task ARunThatIsNoService_ReportsNothing_AndItsCommandMayReportItself()
    {
        using var proc = Start("run -- sh -c 'echo \"has[$OSC7577_TOKEN]\"'");
        await Ended(proc);
        Assert.Contains($"has[{Token}]", Said);
        Assert.Empty(Reports(Said));
    }

    [Fact]
    public async Task PipedOutputHasNoneOfIt()
    {
        var env = new Dictionary<string, string> { [TerminalMessages.TokenEnvVar] = Token };
        var ran = await TmanProcess.Run(_home.Path, _cwd.Path, env, "run", "--service", "--", "dotnet", "--version");
        Assert.DoesNotContain("\e", ran.Out + ran.Err, StringComparison.Ordinal);
    }
}
