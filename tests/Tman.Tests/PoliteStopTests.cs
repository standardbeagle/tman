using System.Diagnostics;
using System.Text.Json;
using Tman;
using Xunit;

namespace Tman.Tests;

/// <summary>
/// A command that is stopped is asked first: a program that saves on SIGTERM has saved, whoever stopped it, and one that takes no notice is
/// gone after its grace. Real programs under a real tman, which alone can be sent a signal.
/// </summary>
[Collection("cwd")]
[Trait("Tier", "long")]
public class PoliteStopTests : IDisposable
{
    readonly TempDir _home = new();
    readonly TempDir _dir = new();
    readonly string? _prevHome = Environment.GetEnvironmentVariable("TMAN_HOME");
    readonly string? _prevParent = Environment.GetEnvironmentVariable(Runner.ParentIdEnvVar);

    public PoliteStopTests()
    {
        Environment.SetEnvironmentVariable("TMAN_HOME", _home.Path);
        Environment.SetEnvironmentVariable(Runner.ParentIdEnvVar, null);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("TMAN_HOME", _prevHome);
        Environment.SetEnvironmentVariable(Runner.ParentIdEnvVar, _prevParent);
        _home.Dispose();
        _dir.Dispose();
    }

    string Saved => Path.Combine(_dir.Path, "saved");
    string Ready => Path.Combine(_dir.Path, "ready");

    /// <summary>Takes a moment to save, as a real one does, and says so on its output.</summary>
    string Saves => $"trap 'sleep 0.3; echo yes > {Saved}; echo saved-it; exit 0' TERM; echo > {Ready}; while :; do sleep 0.1; done";
    string TakesNoNotice => $"trap '' TERM; echo > {Ready}; while :; do sleep 0.1; done";

    Process Tman(params string[] args)
    {
        var psi = new ProcessStartInfo(AppHost.Path) { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = _dir.Path };
        psi.Environment["TMAN_HOME"] = _home.Path;
        psi.Environment.Remove(Runner.ParentIdEnvVar);
        foreach (var a in args) psi.ArgumentList.Add(a);
        return AppHost.Start(psi);
    }

    async Task<RunRecord> Up()
    {
        for (var i = 0; i < 300; i++)
        {
            if (File.Exists(Ready) && Store.LoadAll().FirstOrDefault(r => r is { State: RunState.Running, ChildStartUtc: not null }) is { } r) return r;
            await Task.Delay(50);
        }
        throw new TimeoutException("the command never came up");
    }

    static void Signal(string signal, int pid)
    {
        using var kill = Process.Start("kill", [$"-{signal}", pid.ToString()])!;
        kill.WaitForExit();
    }

    [UnixTheory("traps SIGTERM in a shell")]
    [InlineData("kill")]
    [InlineData("TERM")]
    [InlineData("HUP")]
    [InlineData("max-time")]
    [InlineData("stall")]
    [InlineData("replace")]
    public async Task AProgramThatSavesWhenAsked_HasSaved_WhoeverStoppedIt(string how)
    {
        // silent and idle for the stall: one long sleep in the background, which `wait` leaves at once when the signal comes
        var command = how == "stall" ? $"trap 'echo yes > {Saved}; echo saved-it; exit 0' TERM; echo > {Ready}; sleep 60 & wait" : Saves;
        string[] flags = how switch { "max-time" => ["--max-time", "2s"], "stall" => ["--stall", "2s"], _ => [] };
        using var tman = Tman(["run", "--name", "s", .. flags, "--", "sh", "-c", command]);
        var output = tman.StandardOutput.ReadToEndAsync();
        _ = tman.StandardError.ReadToEndAsync();
        try
        {
            var run = await Up();
            if (how == "kill") Assert.Equal(0, await Program.Main(["kill", run.Id]));
            if (how is "TERM" or "HUP") Signal(how, tman.Id);
            if (how == "replace")
            {
                using var next = Tman("run", "--name", "s", "--replace", "--", "true");
                Assert.True(next.WaitForExit(20_000));
                Assert.Equal(0, next.ExitCode);
            }
            Assert.True(tman.WaitForExit(20_000), "tman did not end the run");
            Assert.True(File.Exists(Saved), "the command was killed before it had saved");
            // what it said while it saved is not lost with the caller's signal
            Assert.Contains("saved-it", await output);
            var ended = Store.Load(run.Id)!;
            Assert.Equal("ended", ended.StopOutcome);
            Assert.Equal(how switch { "max-time" => RunState.TimedOut, "stall" => RunState.Stalled, _ => RunState.Killed }, ended.State);
            Assert.Equal(ended.KillReason, ended.StopAskedFor);
        }
        finally { if (!tman.HasExited) tman.Kill(entireProcessTree: true); }
    }

    [UnixFact("ignores SIGTERM in a shell")]
    public async Task AProgramThatTakesNoNotice_IsGoneAfterItsGrace()
    {
        using var tman = Tman("run", "--stop-grace", "2s", "--", "sh", "-c", TakesNoNotice);
        _ = tman.StandardOutput.ReadToEndAsync();
        var said = tman.StandardError.ReadToEndAsync();
        try
        {
            var run = await Up();
            var since = Stopwatch.StartNew();
            Assert.Equal(0, await Program.Main(["kill", run.Id]));
            Assert.InRange(since.Elapsed, TimeSpan.FromSeconds(1.9), TimeSpan.FromSeconds(6.5));
            Assert.True(tman.WaitForExit(10_000));
            Assert.Equal(Runner.ExitStoppedByTman, tman.ExitCode);
            Assert.NotEqual(ProcessIdentity.Mine, ProcUtil.Identify(run.Pid, run.ChildStartUtc, run.ChildStartTicks));
            Assert.Equal("killed", Store.Load(run.Id)!.StopOutcome);
            Assert.Contains("it did not end within 2s", await said);
        }
        finally { if (!tman.HasExited) tman.Kill(entireProcessTree: true); }
    }

    [UnixTheory("ignores SIGTERM in a shell")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NowAndAGraceOfNothing_KillAtOnce(bool now)
    {
        using var tman = Tman("run", "--stop-grace", now ? "60s" : "0", "--", "sh", "-c", TakesNoNotice);
        _ = tman.StandardOutput.ReadToEndAsync();
        _ = tman.StandardError.ReadToEndAsync();
        try
        {
            var run = await Up();
            var since = Stopwatch.StartNew();
            Assert.Equal(0, await Program.Main(now ? ["kill", run.Id, "--now"] : ["kill", run.Id]));
            Assert.True(tman.WaitForExit(10_000));
            Assert.InRange(since.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(5));
            Assert.True(Store.Load(run.Id)!.KillRequested);
        }
        finally { if (!tman.HasExited) tman.Kill(entireProcessTree: true); }
    }

    [UnixFact("a shell that dies of SIGTERM over a program that saves")]
    public async Task TheProgramUnderAShell_IsAskedToo_AndWaitedFor()
    {
        var script = Path.Combine(_dir.Path, "saves.sh");
        File.WriteAllText(script, Saves);
        // the outer shell has no trap: it is gone at once, and its program still saves
        using var tman = Tman("run", "--", "sh", "-c", $"sh {script}; echo after");
        _ = tman.StandardOutput.ReadToEndAsync();
        _ = tman.StandardError.ReadToEndAsync();
        try
        {
            var run = await Up();
            Assert.Equal(0, await Program.Main(["kill", run.Id]));
            Assert.True(File.Exists(Saved), "the program under the shell was killed before it had saved");
            Assert.Equal("ended", Store.Load(run.Id)!.StopOutcome);
        }
        finally { if (!tman.HasExited) tman.Kill(entireProcessTree: true); }
    }

    [MemScopeFact]
    public async Task ARunThatIsHeldStillAsItIsAskedToEnd_GoesOnAndSaves()
    {
        _home.WriteFile("tman.kdl", "scheduler {\n    take-back \"pause\"\n    take-back-repos \"mine\"\n}\n");
        var slow = Saves.Replace("sleep 0.3", "sleep 2");
        Assert.NotEqual(Saves, slow);
        using var tman = Tman("run", "--limit-mem", "256m", "--stop-grace", "20s", "--label", "by=agent", "--label", "repo=mine", "--label", "kind=build", "--", "sh", "-c", slow);
        _ = tman.StandardOutput.ReadToEndAsync();
        _ = tman.StandardError.ReadToEndAsync();
        try
        {
            var run = await Up();
            Assert.True(run.EndsAPause);
            var kill = Task.Run(() => Program.Main(["kill", run.Id]));
            for (var i = 0; i < 100 && Store.Load(run.Id)!.StopAskedUtc is null; i++) await Task.Delay(20);
            // as a watcher does that read the record just before
            Assert.Null(Pause.Begin(run.Id, run.Pid, groups => Store.WriteMark(Store.MarkerPath(run.Id + Pause.Extension), string.Join('\n', [DateTime.UtcNow.ToString("o"), .. groups]))));
            Assert.False(File.Exists(Saved));

            Assert.Equal(0, await kill);

            Assert.True(File.Exists(Saved), "it was killed before it had saved");
            Assert.Equal("ended", Store.Load(run.Id)!.StopOutcome);
        }
        finally { if (!tman.HasExited) tman.Kill(entireProcessTree: true); }
    }

    [UnixFact("ignores SIGTERM in a shell")]
    public async Task ATmanThatDiesInTheGrace_DoesNotLeaveTheCommand()
    {
        using var tman = Tman("run", "--stop-grace", "3s", "--", "sh", "-c", TakesNoNotice);
        _ = tman.StandardOutput.ReadToEndAsync();
        _ = tman.StandardError.ReadToEndAsync();
        var run = await Up();
        var kill = Task.Run(() => Program.Main(["kill", run.Id]));
        for (var i = 0; i < 100 && Store.Load(run.Id)!.StopAskedUtc is null; i++) await Task.Delay(50);
        tman.Kill();
        Assert.Equal(0, await kill);
        Assert.NotEqual(ProcessIdentity.Mine, ProcUtil.Identify(run.Pid, run.ChildStartUtc, run.ChildStartTicks));
        Assert.Equal(RunState.Killed, Store.Load(run.Id)!.State);
    }

    /// <summary>A program under a shell that dies of the signal: takes no notice itself, and says its pid.</summary>
    string[] ShellOverOneThatTakesNoNotice(string grace)
    {
        var script = Path.Combine(_dir.Path, "stays.sh");
        File.WriteAllText(script, $"echo $$ > {Saved}; {TakesNoNotice}");
        return ["run", "--stop-grace", grace, "--", "sh", "-c", $"sh {script}; echo after"];
    }

    /// <summary>The process whose pid is in <paramref name="file"/>.</summary>
    static AskedProcess Named(string file)
    {
        var pid = int.Parse(File.ReadAllText(file));
        var at = ProcUtil.Start(pid)!.Value;
        return new AskedProcess(pid, at.Utc, at.Ticks);
    }

    static async Task UntilTheShellIsGone(RunRecord run)
    {
        for (var i = 0; i < 100; i++)
        {
            if (Store.Load(run.Id)!.StopAsked is not null && ProcUtil.Identify(run.Pid, run.ChildStartUtc, run.ChildStartTicks) != ProcessIdentity.Mine) return;
            await Task.Delay(50);
        }
        throw new TimeoutException("the shell did not die of SIGTERM");
    }

    [UnixTheory("a shell that dies of SIGTERM over a program that ignores it")]
    [InlineData("kill")]
    [InlineData("sweep")]
    public async Task ATmanThatDiesInTheGrace_LeavesNothing_ThoughTheShellIsGone(string who)
    {
        using var tman = Tman(ShellOverOneThatTakesNoNotice("60s"));
        _ = tman.StandardOutput.ReadToEndAsync();
        _ = tman.StandardError.ReadToEndAsync();
        var run = await Up();
        var program = Named(Saved);
        try
        {
            Signal("TERM", tman.Id);
            await UntilTheShellIsGone(run);
            tman.Kill();
            tman.WaitForExit();
            Assert.True(program.Lives);
            if (who == "kill")
            {
                Assert.Contains(Reaper.LiveRuns(), r => r.Id == run.Id);
                // not `tman kill`, which sweeps before it looks: this is a tman that dies after that look
                Assert.True(Reaper.KillRun(Store.Load(run.Id)!, "enough"));
            }
            else Reaper.ReapOrphans(quiet: true);
            Assert.False(program.Lives, "the program outlived its run");
            var ended = Store.Load(run.Id)!;
            Assert.True(ended.IsFinished);
            // null would say the stop is still going on
            Assert.Equal("killed", ended.StopOutcome);
            Assert.Null(ended.StopAsked);
        }
        finally { ProcUtil.KillTree(program.Pid, program.StartUtc, program.StartTicks); }
    }

    [UnixFact("a shell that dies of SIGTERM over a program that ignores it")]
    public async Task NowEndsAGraceThatRuns_ThoughTheShellIsGone()
    {
        using var tman = Tman(ShellOverOneThatTakesNoNotice("60s"));
        _ = tman.StandardOutput.ReadToEndAsync();
        _ = tman.StandardError.ReadToEndAsync();
        try
        {
            var run = await Up();
            var program = Named(Saved);
            Signal("TERM", tman.Id);
            await UntilTheShellIsGone(run);
            Assert.Equal(0, await Program.Main(["kill", run.Id, "--now"]));
            Assert.True(tman.WaitForExit(10_000));
            Assert.False(program.Lives);
            var ended = Store.Load(run.Id)!;
            Assert.Equal("killed", ended.StopOutcome);
            Assert.Null(ended.StopAsked);
        }
        finally { if (!tman.HasExited) tman.Kill(entireProcessTree: true); }
    }

    [UnixFact("a trap that saves through another program")]
    public async Task TheProgramThatSaves_IsNotAskedToEnd()
    {
        var dump = Path.Combine(_dir.Path, "dump.sh");
        // no trap of its own: a SIGTERM while it writes would leave the save half done
        File.WriteAllText(dump, $"for i in 1 2 3 4 5 6 7 8 9 10; do sleep 0.1; done; echo yes > {Saved}");
        using var tman = Tman("run", "--", "sh", "-c", $"trap 'sh {dump}; exit 0' TERM; echo > {Ready}; while :; do sleep 0.1; done");
        _ = tman.StandardOutput.ReadToEndAsync();
        _ = tman.StandardError.ReadToEndAsync();
        try
        {
            var run = await Up();
            Assert.Equal(0, await Program.Main(["kill", run.Id]));
            Assert.True(File.Exists(Saved), "the program that saves was stopped before it had saved");
            Assert.Equal("ended", Store.Load(run.Id)!.StopOutcome);
        }
        finally { if (!tman.HasExited) tman.Kill(entireProcessTree: true); }
    }

    [UnixFact("a trap that starts another program")]
    public async Task WhatIsStartedInTheGrace_IsGoneAfterIt()
    {
        var late = Path.Combine(_dir.Path, "late.sh");
        // its output goes elsewhere, so nothing but the walk finds it
        File.WriteAllText(late, $"trap '' TERM; echo $$ > {Saved}; while :; do sleep 0.1; done");
        using var tman = Tman("run", "--stop-grace", "2s", "--", "sh", "-c",
            $"trap 'sh {late} >/dev/null 2>&1 & sleep 1; exit 0' TERM; echo > {Ready}; while :; do sleep 0.1; done");
        _ = tman.StandardOutput.ReadToEndAsync();
        _ = tman.StandardError.ReadToEndAsync();
        try
        {
            var run = await Up();
            Signal("TERM", tman.Id);
            for (var i = 0; i < 40 && !(File.Exists(Saved) && File.ReadAllText(Saved).EndsWith('\n')); i++) await Task.Delay(50);
            var program = Named(Saved);
            Assert.True(tman.WaitForExit(10_000));
            Assert.False(program.Lives, "what the trap started outlived the run");
            Assert.Equal("killed", Store.Load(run.Id)!.StopOutcome);
        }
        finally { if (!tman.HasExited) tman.Kill(entireProcessTree: true); }
    }

    [Fact]
    public void AKillRequest_SaysWhetherItIsNow_AndItsReasonDoesNot()
    {
        Store.RequestKill("a1", "enough");
        Assert.False(Store.KillsNow("a1"));
        Store.RequestKill("a1", "enough", now: true);
        Assert.True(Store.KillsNow("a1"));
        Assert.Equal("enough", Store.ReadKillRequest("a1"));
        Store.RequestKill("a1", "again");
        Assert.True(Store.KillsNow("a1"));
    }

    [Fact]
    public void AKillRequestThatCannotBeRead_IsNotNow_AndStopsNothing()
    {
        Store.EnsureDirs();
        // a directory in its place: opening it is refused on every platform, for root too
        Directory.CreateDirectory(Store.KillRequestPathFor("a1"));
        Assert.False(Store.KillsNow("a1"));
    }

    [Fact]
    public void ListJson_SaysWhatItCanDo_AndHowAStopWent()
    {
        var at = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        var r = new RunRecord
        {
            Id = "a1", Command = "x", Args = [], Cwd = "/x", State = RunState.Running, StartedUtc = at, HeartbeatUtc = at,
            StopGraceSeconds = 10, StopAskedUtc = at, StopAskedFor = "killed via tman kill",
        };
        using var json = JsonDocument.Parse(JsonReport.Runs([r], [r]));
        Assert.Contains("stop-grace", json.RootElement.GetProperty("features").EnumerateArray().Select(f => f.GetString()));
        var run = json.RootElement.GetProperty("runs")[0];
        Assert.Equal(10, run.GetProperty("stopGraceSeconds").GetDouble());
        var stop = run.GetProperty("stop");
        Assert.Equal(TimeSpan.FromSeconds(10), stop.GetProperty("killsAt").GetDateTime() - stop.GetProperty("askedAt").GetDateTime());
        Assert.Equal("killed via tman kill", stop.GetProperty("reason").GetString());
        Assert.Equal(JsonValueKind.Null, stop.GetProperty("outcome").ValueKind);
    }

    [Fact]
    public void TheDefaultGrace_IsTenSeconds_AndNothingOnWindows()
    {
        var plain = new RunRecord { Id = "a", Command = "x", Args = [] };
        Assert.Equal(OperatingSystem.IsWindows() ? TimeSpan.Zero : TimeSpan.FromSeconds(10), PoliteStop.GraceOf(plain));
        Assert.Equal(TimeSpan.Zero, PoliteStop.GraceOf(new RunRecord { Id = "a", Command = "x", Args = [], Caps = Caps.With(new Caps(), "stop-grace", "0", "--stop-grace") }));
    }
}
