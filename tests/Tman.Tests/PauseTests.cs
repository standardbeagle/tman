using System.Diagnostics;
using Tman;
using Xunit;

namespace Tman.Tests;

/// <summary>Whether a run may be held still, from its groups and its processes alone.</summary>
public sealed class PauseGroupsTests
{
    static Dictionary<string, List<int>> Groups(params (string Name, int[] Pids)[] g) => g.ToDictionary(x => x.Name, x => x.Pids.ToList());

    [Fact]
    public void AGroupThatHoldsSomebodyElse_IsNotHeld()
    {
        var why = Pause.NotItsOwn("abc", Groups(("/a/tman-abc.scope", [10]), ("/a/shared.scope", [11, 99])), new HashSet<int> { 10, 11 }.Contains);
        Assert.Contains("99", why);
    }

    [Fact]
    public void ASecondGroupWithItsOwnProcessesOnly_IsHeld() =>
        Assert.Null(Pause.NotItsOwn("abc", Groups(("/a/tman-abc.scope", [10]), ("/a/fleet-1.scope", [11, 12])), new HashSet<int> { 10, 11, 12 }.Contains));

    [Fact]
    public void WhatLeftTheTreeInsideTheRunsOwnGroup_IsStillTheRuns() =>
        Assert.Null(Pause.NotItsOwn("abc", Groups(("/a/tman-abc.scope", [10, 77])), new HashSet<int> { 10 }.Contains));

    [Fact]
    public void AnotherRunsGroup_IsNotTakenForItsOwn() =>
        Assert.NotNull(Pause.NotItsOwn("abc", Groups(("/a/tman-abcd.scope", [10, 77])), new HashSet<int> { 10 }.Contains));

    [Fact]
    public void ARunWithNoProcess_CannotBeHeld() => Assert.NotNull(Pause.NotItsOwn("abc", Groups(), new HashSet<int> { 10 }.Contains));
}

/// <summary>The kernel's freezer on real groups, each started here with systemd-run.</summary>
[Collection("cwd")]
[Trait("Tier", "long")]
public sealed class PauseRunTests : IDisposable
{
    readonly TempDir _home = new();
    readonly TempDir _work = new();
    readonly string? _prevHome = Environment.GetEnvironmentVariable("TMAN_HOME");
    readonly string _id = "pause" + Guid.NewGuid().ToString("N")[..8];
    Process? _run;

    public PauseRunTests()
    {
        Environment.SetEnvironmentVariable("TMAN_HOME", _home.Path);
        Store.EnsureDirs();
    }

    public void Dispose()
    {
        if (_run is { HasExited: false })
        {
            Pause.End(_run.Id);
            _run.Kill(entireProcessTree: true);
            _run.WaitForExit(10_000);
        }
        _run?.Dispose();
        // what left the tree is in the run's own group still, held or not
        using (var rest = Process.Start(new ProcessStartInfo("systemctl", ["--user", "kill", "--signal=KILL", $"tman-{_id}.scope"]) { RedirectStandardError = true }))
            rest?.WaitForExit(10_000);
        Environment.SetEnvironmentVariable("TMAN_HOME", _prevHome);
        _work.Dispose();
        _home.Dispose();
    }

    string File_(string name) => Path.Combine(_work.Path, name);
    long Size(string name) => File.Exists(File_(name)) ? new FileInfo(File_(name)).Length : 0;

    /// <summary>Runs <paramref name="script"/> in a group of its own, and waits until each of <paramref name="ticks"/> has been written to.</summary>
    async Task<int> Start(string script, params string[] ticks)
    {
        var psi = new ProcessStartInfo("systemd-run") { WorkingDirectory = _work.Path, UseShellExecute = false };
        foreach (var a in (string[])["--user", "--scope", "--quiet", "--collect", $"--unit=tman-{_id}.scope", "sh", "-c", script]) psi.ArgumentList.Add(a);
        psi.Environment["UNIT"] = $"second-{_id}.scope";
        _run = Process.Start(psi)!;
        for (var i = 0; i < 200 && !ticks.All(t => Size(t) > 0); i++) await Task.Delay(50);
        Assert.All(ticks, t => Assert.True(Size(t) > 0, $"{t} was never written"));
        return _run.Id;
    }

    async Task<bool> Grows(string name)
    {
        var before = Size(name);
        for (var i = 0; i < 20; i++)
        {
            await Task.Delay(50);
            if (Size(name) > before) return true;
        }
        return false;
    }

    const string Ticks = "while :; do echo x >> one; sleep 0.02; done";

    [MemScopeFact]
    public async Task ThePausedRunStandsStill_AndGoesOnAfterwards()
    {
        var pid = await Start(Ticks, "one");
        Assert.False(Pause.IsOn(pid));

        Assert.Null(Pause.Begin(_id, pid));
        Assert.True(Pause.IsOn(pid));
        Assert.False(await Grows("one"));

        Assert.True(Pause.End(pid));
        Assert.False(Pause.IsOn(pid));
        Assert.True(await Grows("one"));
    }

    [MemScopeFact]
    public async Task WhatRunsInASecondGroup_StandsStillToo()
    {
        var pid = await Start("systemd-run --user --scope --quiet --collect --unit=$UNIT sh -c 'while :; do echo x >> two; sleep 0.02; done' & " + Ticks, "one", "two");

        Assert.Null(Pause.Begin(_id, pid));
        Assert.False(await Grows("one"));
        Assert.False(await Grows("two"));

        Assert.True(Pause.End(pid));
        Assert.True(await Grows("one"));
        Assert.True(await Grows("two"));
    }

    [MemScopeFact]
    public async Task ARunThatStartsAndEndsProcessesAllTheTime_IsNeverTakenForSomebodyElses()
    {
        var pid = await Start("systemd-run --user --scope --quiet --collect --unit=$UNIT sh -c 'while :; do echo x >> two; true | true | /bin/true; done' & " + Ticks, "one", "two");
        for (var i = 0; i < 60; i++)
        {
            Assert.Null(Pause.Begin(_id, pid));
            Assert.True(Pause.End(pid));
        }
    }

    [MemScopeFact]
    public async Task ARunThatHoldsALockOfTheStore_IsLeftRunning()
    {
        var gate = Path.Combine(_home.Path, "some.lock");
        var pid = await Start($"exec 9> '{gate}'; flock 9; {Ticks}", "one");

        Assert.Contains("lock", Pause.Begin(_id, pid));
        Assert.False(Pause.IsOn(pid));
        Assert.True(await Grows("one"));
    }

    [LinuxFact("reads groups from /proc")]
    public void ARunThatHoldsTheCallerItself_IsRefused()
    {
        Assert.Equal("this tman runs in it", Pause.Begin(_id, Environment.ProcessId));
        Assert.False(Pause.IsOn(Environment.ProcessId));
    }

    [MemScopeFact]
    public async Task ItsOwnTmanLetsItGoOn_WhenNobodyElseDoes()
    {
        var pid = await Start(Ticks, "one");
        var r = new RunRecord { Id = _id, Command = "sh", Args = [], State = RunState.Running, Pid = pid, EndsAPause = true };
        var watch = new RoomWatch(RoomFile.PathFor(_id), r);
        var t0 = DateTime.UtcNow;
        Assert.Null(Pause.Begin(r, t0));
        var said = new List<string>();

        Assert.True(watch.See(TimeSpan.FromSeconds(1), t0.AddSeconds(1), said.Add));
        Assert.True(Pause.IsOn(pid));
        Assert.True(watch.See(TimeSpan.FromSeconds(1), t0 + Pause.Longest, said.Add));
        Assert.False(Pause.IsOn(pid));
        Assert.False(watch.See(TimeSpan.FromSeconds(1), t0 + Pause.Longest + TimeSpan.FromSeconds(1), said.Add));

        Assert.True(await Grows("one"));
        Assert.Equal((2, 2.0), (said.Count, r.RoomWaitedSeconds!.Value));
        Assert.NotNull(r.PauseEndedUtc);
    }

    /// <summary>A run with a second process that left its tree (setsid, and its parent ended), held still. A kill of the tree does not reach that one.</summary>
    async Task<RunRecord> HeldWithOneThatLeft()
    {
        var pid = await Start("(setsid sh -c 'while echo x >> two; do sleep 0.02; done' &); " + Ticks, "one", "two");
        var (startUtc, startTicks) = ProcUtil.StartStamp(_run!);
        var r = new RunRecord
        {
            Id = _id, Command = "sh", Args = [], State = RunState.Running, Pid = pid, ChildStartUtc = startUtc, ChildStartTicks = startTicks, EndsAPause = true,
            // its tman is gone: a pid no kernel gives out
            RunnerPid = 2_000_000_000, RunnerStartUtc = startUtc, RunnerStartTicks = startTicks,
        };
        Store.Save(r);
        Assert.Null(Pause.Begin(r, DateTime.UtcNow));
        Assert.False(await Grows("two"));
        return r;
    }

    [MemScopeFact]
    public async Task WhenItsProcessIsKilled_WhatLeftItsTreeGoesOn()
    {
        var r = await HeldWithOneThatLeft();
        _run!.Kill();
        Assert.True(_run.WaitForExit(10_000));

        Assert.True(Pause.Forget(r.Id));

        Assert.True(await Grows("two"));
        Assert.Null(Pause.Since(r.Id));
    }

    [MemScopeFact]
    public async Task TheSweepOfARunWhoseTmanDied_LeavesNothingHeld()
    {
        var r = await HeldWithOneThatLeft();

        Assert.Single(Reaper.ReapOrphans([r], quiet: true));

        Assert.True(_run!.WaitForExit(10_000));
        Assert.True(await Grows("two"));
        Assert.Null(Pause.Since(r.Id));
    }

    [MemScopeFact]
    public async Task AKillOfARunWhoseTmanDied_LeavesNothingHeld()
    {
        var r = await HeldWithOneThatLeft();

        Assert.True(Reaper.KillRun(r, "test", now: true));

        Assert.True(_run!.WaitForExit(10_000));
        Assert.True(await Grows("two"));
        Assert.Null(Pause.Since(r.Id));
    }

    [MemScopeFact]
    public async Task WhenMemoryIsEnoughAgain_ItGoesOn()
    {
        var pid = await Start(Ticks, "one");
        var r = new RunRecord { Id = _id, Command = "sh", Args = [], State = RunState.Running, Pid = pid, EndsAPause = true };
        Assert.Null(Pause.Begin(r, DateTime.UtcNow));

        TakeBack.GiveAllBack([r], new PressureState(), "memory is enough again", DateTime.UtcNow);

        Assert.True(await Grows("one"));
        Assert.Null(Pause.Since(r.Id));
    }

    [MemScopeFact]
    public async Task ARunWithItsOtherEndElsewhere_IsLeftRunning()
    {
        // the kernel names a script's process after its file
        File.WriteAllText(File_("ssh"), "#!/bin/sh\nwhile echo x >> two; do sleep 0.02; done\n");
        File.SetUnixFileMode(File_("ssh"), UnixFileMode.UserRead | UnixFileMode.UserExecute);
        var pid = await Start("./ssh & " + Ticks, "one", "two");

        Assert.Contains("ssh", Pause.Begin(_id, pid));
        Assert.False(Pause.IsOn(pid));
        Assert.True(await Grows("two"));
    }

    [MemScopeFact]
    public async Task APausedRun_CanBeEnded()
    {
        var pid = await Start(Ticks, "one");
        Assert.Null(Pause.Begin(_id, pid));

        _run!.Kill(entireProcessTree: true);

        Assert.True(_run.WaitForExit(10_000), "a paused run did not end on SIGKILL");
    }
}
