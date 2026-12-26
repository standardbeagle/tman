using System.Diagnostics;
using System.Text.Json;
using Tman;
using Xunit;

namespace Tman.Tests;

/// <summary>When a service is started again, how long that waits and what is a loop: arithmetic, on a clock that is set by hand.</summary>
public class ServiceRestartRuleTests
{
    sealed class HandClock : TimeProvider
    {
        long _ticks;
        internal void Pass(TimeSpan t) => _ticks += t.Ticks;
        public override long GetTimestamp() => _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch + TimeSpan.FromTicks(_ticks);
    }

    [Fact]
    public void TheWaitsDouble_UpToFiveMinutes() =>
        Assert.Equal([5, 10, 20, 40, 80, 160, 300, 300], Enumerable.Range(1, 8).Select(n => (int)ServiceKeeper.Times.Default.WaitAfter(n).TotalSeconds));

    [Theory]
    [InlineData(ServiceKeeper.Always, true, true)]
    [InlineData(ServiceKeeper.Always, false, true)]
    [InlineData(ServiceKeeper.OnFailure, true, true)]
    [InlineData(ServiceKeeper.OnFailure, false, false)]
    [InlineData(ServiceKeeper.Never, true, false)]
    [InlineData(ServiceKeeper.Never, false, false)]
    public void TheRuleSaysWhichEndIsStartedAgain(string rule, bool failed, bool again)
    {
        var keeper = new ServiceKeeper(new Supervised { Restart = rule }, new HandClock());
        Assert.Equal(again, keeper.Judge(asked: false, failed, TimeSpan.FromSeconds(1), DateTime.UnixEpoch));
        // a person's word is above the rule
        Assert.True(keeper.Judge(asked: true, failed, TimeSpan.FromSeconds(1), DateTime.UnixEpoch));
    }

    [Theory]
    [InlineData(4, false)]    // the third end comes 8 minutes after the first
    [InlineData(6, true)]     // 12 minutes after it: the first has left the window
    public void ThreeEndsInTenMinutesAreALoop(int minutesApart, bool goesOn)
    {
        var clock = new HandClock();
        var kept = new Supervised { Restart = ServiceKeeper.Always };
        var keeper = new ServiceKeeper(kept, clock);
        var ran = TimeSpan.FromMinutes(minutesApart);
        bool End() { clock.Pass(ran); return keeper.Judge(asked: false, failed: true, ran, clock.GetUtcNow().UtcDateTime); }
        Assert.True(End());
        Assert.True(End());
        Assert.Equal(goesOn, End());
        Assert.Equal(goesOn ? 2 : 3, kept.CrashesUtc.Count);
    }

    [Fact]
    public void ARestartAPersonAskedFor_ForgetsTheCrashesBeforeIt()
    {
        var kept = new Supervised { Restart = ServiceKeeper.Always };
        var keeper = new ServiceKeeper(kept, new HandClock());
        bool End(bool asked) => keeper.Judge(asked, failed: true, TimeSpan.FromSeconds(1), DateTime.UnixEpoch);
        Assert.True(End(false) && End(false) && End(true));
        Assert.Empty(kept.CrashesUtc);
        Assert.True(End(false) && End(false));
        Assert.False(End(false));
    }

    [Fact]
    public void TheTailIsTheLastEightLines_AndAtMost1200Characters()
    {
        var tail = new OutputTail();
        Assert.Null(tail.Take());
        for (var i = 1; i <= 20; i++) tail.Write($"line {i}\n");
        Assert.Equal(string.Join('\n', Enumerable.Range(13, 8).Select(i => $"line {i}")), tail.Take());
        // taken is gone: the next start's own words are not mixed with it
        Assert.Null(tail.Take());
        tail.Write(new string('a', 5000));
        tail.Write("end");
        var said = tail.Take()!;
        Assert.Equal(OutputTail.Chars, said.Length);
        Assert.EndsWith("aend", said);
    }
}

/// <summary>Services that end, are stopped and are restarted: real programs, tests/Statewalk/models/service-restart.kdl's steps.</summary>
[Collection("cwd")]
[Trait("Tier", "long")]
public class ServiceRestartTests : IDisposable
{
    readonly TempDir _home = new();
    readonly TempDir _dir = new();
    readonly string? _prevHome = Environment.GetEnvironmentVariable("TMAN_HOME");
    readonly string? _prevParent = Environment.GetEnvironmentVariable(Runner.ParentIdEnvVar);

    public ServiceRestartTests()
    {
        Environment.SetEnvironmentVariable("TMAN_HOME", _home.Path);
        Environment.SetEnvironmentVariable(Runner.ParentIdEnvVar, null);
    }

    public void Dispose()
    {
        ServiceKeeper.TimesForTest = null;
        Environment.SetEnvironmentVariable("TMAN_HOME", _prevHome);
        Environment.SetEnvironmentVariable(Runner.ParentIdEnvVar, _prevParent);
        _home.Dispose();
        _dir.Dispose();
    }

    string Starts => Path.Combine(_dir.Path, "starts");
    string[] Started => File.Exists(Starts) ? File.ReadAllLines(Starts) : [];
    /// <summary>One line for each start, with what TMAN_RESTART said.</summary>
    string Notes => $"echo \"start ${{{StopOrder.RestartVariable}:-first}}\" >> {Starts}; ";
    string StaysUp => Notes + "while :; do sleep 0.1; done";

    static void Quick(double waitSeconds) =>
        ServiceKeeper.TimesForTest = ServiceKeeper.Times.Default with { First = TimeSpan.FromSeconds(waitSeconds), Most = TimeSpan.FromSeconds(waitSeconds) };

    static Task<int> Serve(string restart, string command, params string[] flags) =>
        Program.GatedRun("sh", ["-c", command], new Caps { StopGrace = TimeSpan.FromSeconds(3), Stall = flags.Contains("stall") ? TimeSpan.FromSeconds(2) : null }, "svc", null,
            replace: false, Directory.GetCurrentDirectory(), service: true, restart: restart);

    static async Task<RunRecord> When(Func<RunRecord, bool> isSo, string what)
    {
        for (var i = 0; i < 400; i++)
        {
            if (Store.LoadAll().FirstOrDefault(isSo) is { } r) return r;
            await Task.Delay(50);
        }
        throw new TimeoutException($"never {what}");
    }

    static Task<RunRecord> Up(int restarts = 0) => When(r => r is { State: RunState.Running, Pid: > 0 } && r.Supervised?.Restarts == restarts, $"up after {restarts} restarts");
    /// <summary>The command itself has begun, not only its process.</summary>
    async Task Said(int starts)
    {
        for (var i = 0; i < 400 && Started.Length < starts; i++) await Task.Delay(50);
        Assert.Equal(starts, Started.Length);
    }

    static Task<RunRecord> Waiting() => When(r => ServiceKeeper.StateOf(r) == "waiting-to-restart", "waiting to restart");

    static JsonElement Reported(RunRecord r) => JsonDocument.Parse(JsonReport.Runs([r], [r])).RootElement.GetProperty("runs")[0].Clone();

    [UnixTheory("runs a shell")]
    [InlineData("exit 3", 3)]
    [InlineData("exit 0", 1)]
    public async Task AServiceThatDoesNotStayUp_IsStartedTwiceMore_AndThenItsRunEnds(string ends, int exit)
    {
        Quick(0.2);
        Assert.Equal(exit, await Serve("always", Notes + "echo what it said last; " + ends));
        Assert.Equal(["start first", "start 1", "start 1"], Started);
        // one run, whatever number of starts
        var ended = Assert.Single(Store.LoadAll());
        var json = Reported(ended);
        Assert.Equal("exited", json.GetProperty("state").GetString());
        Assert.Equal("crash-loop", json.GetProperty("endReason").GetString());
        var kept = json.GetProperty("supervised");
        Assert.Equal("crash-looping", kept.GetProperty("state").GetString());
        Assert.Equal(2, kept.GetProperty("restarts").GetInt32());
        Assert.Equal(3, kept.GetProperty("crashes").GetInt32());
        Assert.Equal(ends, kept.GetProperty("lastExit").GetProperty("reason").GetString());
        Assert.Equal("what it said last", kept.GetProperty("lastExit").GetProperty("output").GetString());
    }

    [UnixTheory("runs a shell")]
    [InlineData("on-failure", 0)]
    [InlineData("never", 4)]
    public async Task AnEndItsRuleAsksNoRestartFor_IsTheRunsEnd(string rule, int exit)
    {
        Quick(0.2);
        Assert.Equal(exit, await Serve(rule, Notes + $"exit {exit}"));
        Assert.Single(Started);
        var ended = Assert.Single(Store.LoadAll());
        Assert.Equal((RunState.Exited, "ended"), (ended.State, ServiceKeeper.StateOf(ended)));
    }

    [UnixFact("runs a shell")]
    public async Task ACommandThatStalls_IsStoppedAndStartedAgain()
    {
        Quick(0.2);
        var run = Serve("on-failure", Notes + "exec sleep 60", "stall");
        var up = await When(r => r.Supervised is { LastExit: not null }, "stopped for its silence");
        Assert.StartsWith("no output or activity", up.Supervised!.LastExit!.Reason);
        await Said(2);
        Assert.Equal(0, await Program.Main(["kill", "--now", up.Id]));
        Assert.Equal(Runner.ExitStoppedByTman, await run);
    }

    [UnixFact("runs a shell")]
    public async Task AStopWhileItWaits_IsTheEnd_AndUntilThenItIsFoundAsALiveRun()
    {
        Quick(60);
        var run = Serve("always", Notes + "exit 1");
        var waits = await Waiting();
        Assert.Equal((RunState.Running, 0), (waits.State, waits.Pid));
        var json = Reported(waits);
        Assert.Equal("running", json.GetProperty("state").GetString());
        Assert.Equal(JsonValueKind.String, json.GetProperty("supervised").GetProperty("restartAt").ValueKind);
        // found by its name although it has no process, by those who stop and those who would start it a second time
        Assert.Equal(waits.Id, Reaper.FindLiveInGroup(waits.Group!)?.Id);
        Assert.Equal(0, await Program.Main(["kill", waits.Id]));
        Assert.Equal(Runner.ExitStoppedByTman, await run);
        Assert.Single(Started);
        var ended = Store.Load(waits.Id)!;
        Assert.Equal("stopped", ServiceKeeper.StateOf(ended));
        Assert.Equal("killed", JsonReport.EndReason(ended));
    }

    [UnixTheory("runs a shell")]
    [InlineData("never")]
    [InlineData("always")]
    public async Task TmanRestart_StopsItAndStartsItAgain_InTheSameRun(string rule)
    {
        Quick(60);
        var run = Serve(rule, StaysUp);
        var first = await Up();
        await Said(1);
        Assert.Equal(0, await Program.Main(["restart", first.Id]));
        var second = Store.Load(first.Id)!;
        Assert.NotEqual(first.Pid, second.Pid);
        Assert.NotEqual(ProcessIdentity.Mine, ProcUtil.Identify(first.Pid, first.ChildStartUtc, first.ChildStartTicks));
        Assert.Equal((1, 0), (second.Supervised!.Restarts, second.Supervised.CrashesUtc.Count));
        Assert.Equal(first.StartedUtc, second.FirstStartUtc);
        await Said(2);
        Assert.Equal(0, await Program.Main(["kill", first.Id]));
        Assert.Equal(Runner.ExitStoppedByTman, await run);
        Assert.Equal(["start first", "start 1"], Started);
        Assert.Equal(3, await Program.Main(["restart", first.Id]));
    }

    [UnixFact("runs a shell")]
    public async Task TmanRestart_EndsTheWaitForTheNextStart()
    {
        Quick(60);
        var once = Path.Combine(_dir.Path, "once");
        var run = Serve("always", Notes + $"[ -e {once} ] || {{ touch {once}; exit 1; }}; while :; do sleep 0.1; done");
        var waits = await Waiting();
        Assert.Equal(0, await Program.Main(["restart", waits.Id]));
        await Said(2);
        Assert.Equal(0, await Program.Main(["kill", waits.Id]));
        await run;
        Assert.Equal(["start first", "start 1"], Started);
    }

    [UnixFact("ignores SIGTERM in a shell")]
    public async Task AStopGivenWhileItIsRestarted_Wins()
    {
        Quick(60);
        var run = Serve("always", "trap '' TERM; " + StaysUp);
        var up = await Up();
        await Said(1);
        ServiceKeeper.Ask(up.Id);
        await When(r => ServiceKeeper.StateOf(r) == "stopping", "stopping");
        Assert.Equal(0, await Program.Main(["kill", up.Id]));
        Assert.Equal(Runner.ExitStoppedByTman, await run);
        Assert.Single(Started);
        Assert.Equal("stopped", ServiceKeeper.StateOf(Store.Load(up.Id)!));
        Assert.False(ServiceKeeper.IsAsked(up.Id));
    }

    [UnixTheory("ignores SIGTERM in a shell")]
    [InlineData("always")]
    [InlineData("never")]
    public async Task AStopGivenWhileItIsEndedForItsSilence_IsWhatTheRecordSays(string rule)
    {
        Quick(60);
        var run = Serve(rule, "trap '' TERM; " + Notes + "sleep 60", "stall");
        var up = await When(r => ServiceKeeper.StateOf(r) == "stopping", "stopping");
        Assert.Equal(0, await Program.Main(["kill", up.Id]));
        Assert.Equal(Runner.ExitStoppedByTman, await run);
        var ended = Store.Load(up.Id)!;
        Assert.Equal(("stopped", true), (ServiceKeeper.StateOf(ended), ended.KillRequested));
    }

    /// <summary>Whoever sent the signal may start the service again; whoever killed it by name wants it down.</summary>
    [UnixFact("sends a signal to tman")]
    public async Task AKillGivenWhileASignalEndsIt_IsWhatTheRecordSays()
    {
        var psi = new ProcessStartInfo(AppHost.Path) { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = _dir.Path };
        psi.Environment["TMAN_HOME"] = _home.Path;
        psi.Environment.Remove(Runner.ParentIdEnvVar);
        foreach (var a in (string[])["run", "--service", "--restart", "always", "--stop-grace", "4s", "--", "sh", "-c", "trap '' TERM; " + StaysUp]) psi.ArgumentList.Add(a);
        using var tman = AppHost.Start(psi);
        _ = tman.StandardOutput.ReadToEndAsync();
        _ = tman.StandardError.ReadToEndAsync();
        try
        {
            await Said(1);
            using (var term = Process.Start("kill", ["-TERM", tman.Id.ToString()])!) term.WaitForExit();
            var stopping = await When(r => ServiceKeeper.StateOf(r) == "stopping", "stopping");
            Assert.Equal(0, await Program.Main(["kill", stopping.Id]));
            Assert.True(tman.WaitForExit(20_000), "tman did not end");
            Assert.Equal(Runner.ExitStoppedByTman, tman.ExitCode);
            Assert.Equal("stopped", ServiceKeeper.StateOf(Store.Load(stopping.Id)!));
        }
        finally { if (!tman.HasExited) tman.Kill(entireProcessTree: true); }
    }

    [Fact]
    public void ARestartAskedForWhileAStartIsUnderWay_IsNotUsedUpByIt()
    {
        Assert.False(ServiceKeeper.Take("a1"));
        ServiceKeeper.Ask("a1");
        Assert.True(ServiceKeeper.Take("a1"));
        // the first is under way: its asker still waits, and the command that comes up does not see it as a new one
        Assert.Equal((true, false), (ServiceKeeper.IsPending("a1"), ServiceKeeper.IsAsked("a1")));
        ServiceKeeper.Ask("a1");
        ServiceKeeper.Given("a1");
        Assert.Equal((true, true), (ServiceKeeper.IsPending("a1"), ServiceKeeper.IsAsked("a1")));
        Assert.True(ServiceKeeper.Take("a1"));
        ServiceKeeper.Given("a1");
        Assert.False(ServiceKeeper.IsPending("a1"));
    }

    [Theory]
    [InlineData(ServiceKeeper.Never)]
    [InlineData(ServiceKeeper.Always)]
    public async Task AStopThatComesJustBeforeAStartThatFails_IsAStop(string rule)
    {
        var run = Runner.NewRecord(Path.Combine(_dir.Path, "gone"), [], new Caps(), null, null, null, _dir.Path);
        run.Supervised = new Supervised { Restart = rule, Restarts = 1 };
        var keeper = new ServiceKeeper(run.Supervised);
        Store.RequestKill(run.Id, "killed via tman kill", false);
        Assert.Equal(Runner.ExitStoppedByTman, await Runner.Supervise(run, service: keeper));
        Assert.False(keeper.StartsAgain);
        Assert.Equal("stopped", ServiceKeeper.StateOf(Store.Load(run.Id)!));
    }

    [Theory]
    [InlineData(Admission.CancelledReason, "stopped")]
    [InlineData(Admission.CancelledReason + ": " + Interrupt.TerminatedWords, "ended")]
    public void AServiceThatNeverLeftItsQueue_IsStoppedByCtrlC_AndEndedBySignals(string reason, string state)
    {
        var run = Runner.NewRecord("true", [], new Caps(), null, null, null, null);
        (run.State, run.Supervised) = (RunState.Queued, new Supervised { Restart = ServiceKeeper.Always });
        Assert.Null(ServiceKeeper.StateOf(run));
        run.EndCancelled(reason);
        Assert.Equal(state, ServiceKeeper.StateOf(run));
    }

    [Fact]
    public void AServiceStartedAgain_IsAsYoungAsItsLatestStart()
    {
        var now = DateTime.UtcNow;
        var run = Runner.NewRecord("true", [], new Caps(), null, null, null, null);
        (run.AdmittedUtc, run.StartedUtc) = (now.AddHours(-2), now.AddMinutes(-1));
        run.Supervised = new Supervised { Restart = ServiceKeeper.Always };
        Assert.Equal(TimeSpan.FromHours(2), Measured.WorkedFor(run, now));
        run.Supervised.Restarts = 1;
        Assert.Equal(TimeSpan.FromMinutes(1), Measured.WorkedFor(run, now));
    }

    /// <summary>Where nothing can name what holds the output, a next start would come beside it: the run ends and says why.</summary>
    [MacFact("on Linux what holds the output is found and ended")]
    public async Task WhatCannotBeNamed_KeepsTheServiceFromBeingStartedAgain()
    {
        Quick(0.2);
        await Serve("always", Notes + "sleep 30 & exit 1");
        Assert.Single(Started);
        var ended = Assert.Single(Store.LoadAll());
        Assert.Equal(("ended", ServiceKeeper.StillLivesReason), (ServiceKeeper.StateOf(ended), ended.KillReason));
    }

    [LinuxFact("finds what holds the output in /proc")]
    public async Task WhatTheEndedCommandLeftHoldingItsOutput_IsGoneBeforeTheNextStart()
    {
        Quick(0.2);
        var left = Path.Combine(_dir.Path, "left");
        var once = Path.Combine(_dir.Path, "once");
        var run = Serve("always", $"[ -e {once} ] || {{ touch {once}; sleep 300 & echo $! > {left}; exit 1; }}; " + StaysUp);
        var up = await Up(restarts: 1);
        var pid = int.Parse(File.ReadAllText(left));
        Assert.False(Directory.Exists($"/proc/{pid}") && !File.ReadAllText($"/proc/{pid}/stat").Contains(") Z "), "the first start's child still runs beside the second start");
        Assert.Equal(0, await Program.Main(["kill", up.Id]));
        await run;
    }

    [UnixFact("runs a shell")]
    public async Task AProgramThatIsGoneAtARestart_CountsAsACrash_AndOneThatNeverWasThereEndsAtOnce()
    {
        Quick(0.2);
        var program = Path.Combine(_dir.Path, "program");
        await File.WriteAllTextAsync(program, $"#!/bin/sh\necho start >> {Starts}\nrm -- {program}\nexit 1\n");
        File.SetUnixFileMode(program, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Task<int> Run(string what) => Program.GatedRun(what, [], new Caps(), "svc", null, replace: false, _dir.Path, service: true, restart: "always");
        await Run(program);
        var looped = Assert.Single(Store.LoadAll());
        Assert.Equal(("crash-looping", 2), (ServiceKeeper.StateOf(looped), looped.Supervised!.Restarts));
        Assert.StartsWith("cannot start", looped.Supervised.LastExit!.Reason);

        Assert.Equal(Runner.ExitNotFound, await Run(Path.Combine(_dir.Path, "never-there")));
        Assert.Equal(1, Store.LoadAll().Count(r => r.State == RunState.StartFailed && r.Supervised!.Restarts == 0));
    }

    [UnixTheory("sends a signal to tman")]
    [InlineData("TERM", "ended")]
    [InlineData("INT", "stopped")]
    public async Task ASignalToTmanWhileTheServiceWaits_EndsTheRunWithARecord(string signal, string state)
    {
        var psi = new ProcessStartInfo(AppHost.Path) { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = _dir.Path };
        psi.Environment["TMAN_HOME"] = _home.Path;
        psi.Environment.Remove(Runner.ParentIdEnvVar);
        foreach (var a in (string[])["run", "--service", "--restart", "always", "--", "sh", "-c", "exit 1"]) psi.ArgumentList.Add(a);
        using var tman = AppHost.Start(psi);
        _ = tman.StandardOutput.ReadToEndAsync();
        _ = tman.StandardError.ReadToEndAsync();
        try
        {
            var waits = await Waiting();
            using (var kill = Process.Start("kill", [$"-{signal}", tman.Id.ToString()])!) kill.WaitForExit();
            Assert.True(tman.WaitForExit(20_000), "tman did not end");
            var ended = Store.Load(waits.Id)!;
            Assert.True(ended.IsFinished);
            Assert.Equal(state, ServiceKeeper.StateOf(ended));
        }
        finally { if (!tman.HasExited) tman.Kill(entireProcessTree: true); }
    }

    [UnixFact("kills tman hard")]
    public async Task ATmanKilledWhileItsServiceWaits_IsWrittenOffByTheNextLook()
    {
        var psi = new ProcessStartInfo(AppHost.Path) { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = _dir.Path };
        psi.Environment["TMAN_HOME"] = _home.Path;
        psi.Environment.Remove(Runner.ParentIdEnvVar);
        foreach (var a in (string[])["run", "--service", "--restart", "always", "--", "sh", "-c", "exit 1"]) psi.ArgumentList.Add(a);
        using var tman = AppHost.Start(psi);
        _ = tman.StandardOutput.ReadToEndAsync();
        _ = tman.StandardError.ReadToEndAsync();
        var waits = await Waiting();
        tman.Kill();
        Assert.True(tman.WaitForExit(10_000));
        Reaper.ReapOrphans(quiet: true);
        var ended = Store.Load(waits.Id)!;
        Assert.True(ended.IsFinished);
        Assert.Equal("ended", ServiceKeeper.StateOf(ended));
    }

    [Theory]
    [InlineData("--restart", "always")]
    [InlineData("--service", "--restart", "sometimes")]
    public async Task ARuleWithoutAService_OrNoRuleAtAll_IsRefused(params string[] flags)
    {
        Assert.Equal(Runner.ExitNotFound, await Program.Main(["run", .. flags, "--", "true"]));
        Assert.Empty(Store.LoadAll());
    }

    [Theory]
    [InlineData("service true\n restart \"always\"", null)]
    [InlineData("restart \"always\"", "restart needs `service true`")]
    [InlineData("service true\n restart \"sometimes\"", "expected always, on-failure or never")]
    public void AnAliasNamesItsRule(string block, string? refused)
    {
        var path = Path.Combine(_dir.Path, ".tman.kdl");
        File.WriteAllText(path, $"alias \"web\" {{\n command \"serve\"\n {block}\n}}\n");
        if (refused is null) Assert.Equal("always", Config.Load(_dir.Path)!.Aliases["web"].Restart);
        else Assert.Contains(refused, Assert.Throws<FormatException>(() => Config.Load(_dir.Path)).Message);
    }
}
