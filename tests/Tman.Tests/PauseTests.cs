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

    [Theory]
    [InlineData("77 (true) X 0 -1 -1", null)]        // being collected
    [InlineData("77 (true) Z 0 -1 -1", null)]
    [InlineData("77 (true) Z 10 10 10", 10)]         // ended, and its parent has not looked yet
    [InlineData("1 (systemd) S 0 1 1", 0)]
    public void AProcessThatIsJustBeingCollected_HasNoParent_RatherThanNobodysChild(string start, int? parent)
    {
        Assert.True(TreeStats.TryParseStat(start + " 0 -1 4194304 1 0 0 0 1 2 0 0 20 0 1 0 12345 1000 10" + string.Concat(Enumerable.Repeat(" 0", 28)), out var stat));
        Assert.Equal(parent, ProcUtil.ParentIn(stat));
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
        KillTheScope();
        Environment.SetEnvironmentVariable("TMAN_HOME", _prevHome);
        _work.Dispose();
        _home.Dispose();
    }

    /// <summary>What left the tree is in the run's own group still, held or not.</summary>
    void KillTheScope()
    {
        using var rest = Process.Start(new ProcessStartInfo("systemctl", ["--user", "kill", "--signal=KILL", $"tman-{_id}.scope"]) { RedirectStandardError = true });
        rest?.WaitForExit(10_000);
        // the name is free again once the group is gone
        for (var i = 0; i < 100 && Directory.EnumerateDirectories("/sys/fs/cgroup/user.slice", $"tman-{_id}.scope", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true }).Any(); i++)
            Thread.Sleep(50);
        foreach (var f in new[] { "one", "two" }) File.Delete(File_(f));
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

    /// <summary>The record of the run started last, on disk, with this process as its tman.</summary>
    RunRecord Recorded(Action<RunRecord>? but = null)
    {
        var (start, me) = (ProcUtil.StartStamp(_run!), ProcUtil.OwnStart());
        var r = new RunRecord
        {
            Id = _id, Command = "sh", Args = [], State = RunState.Running, Pid = _run!.Id, ChildStartUtc = start.Utc, ChildStartTicks = start.Ticks, EndsAPause = true,
            RunnerPid = Environment.ProcessId, RunnerStartUtc = me.Utc, RunnerStartTicks = me.Ticks,
        };
        but?.Invoke(r);
        Store.Save(r);
        return r;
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
            var why = Pause.Begin(_id, pid);
            Assert.True(why is null, $"round {i}: {why}");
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
        var r = Recorded();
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
        await Start("(setsid sh -c 'while echo x >> two; do sleep 0.02; done' &); " + Ticks, "one", "two");
        Assert.Null(Pause.Begin(Recorded(), DateTime.UtcNow));
        Assert.False(await Grows("two"));
        // its tman is gone since: a pid no kernel gives out
        return Recorded(r => r.RunnerPid = 2_000_000_000);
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
        await Start(Ticks, "one");
        var r = Recorded();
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

    public static TheoryData<string, Action<RunRecord>> NotToBeHeldNow => new()
    {
        { "runs no more", r => (r.State, r.ExitCode) = (RunState.Exited, 0) },
        { "being ended", r => r.StopAskedUtc = DateTime.UtcNow },
        { "being ended", r => Store.RequestKill(r.Id, "test") },
        { "being ended", r => StopOrder.Give(r.Id, "test") },
        { "its tman is gone", r => r.RunnerPid = 2_000_000_000 },
        { "its process is gone", r => r.ChildStartTicks -= 1000 },
    };

    [MemScopeTheory]
    [MemberData(nameof(NotToBeHeldNow))]
    public async Task WhatTheRecordOnDiskSays_Decides_NotTheCopyTheWatcherRead(string why, Action<RunRecord> since)
    {
        var pid = await Start(Ticks, "one");
        var copy = Recorded();
        Recorded(since);

        var stoodStill = false;
        Assert.Contains(why, Pause.Begin(copy, DateTime.UtcNow, () => stoodStill = true));

        Assert.False(stoodStill);
        Assert.False(Pause.IsOn(pid));
        Assert.Null(Pause.Since(_id));
    }

    [MemScopeFact]
    public async Task ARunThatIsAskedToEnd_AsItIsBeingHeld_IsLetGoAtOnce()
    {
        var pid = await Start(Ticks, "one");
        var stoodStill = false;
        Assert.Contains("being ended", Pause.Begin(Recorded(), DateTime.UtcNow, () =>
        {
            stoodStill = Pause.IsOn(pid);
            Recorded(r => r.StopAskedUtc = DateTime.UtcNow);
        }));
        Assert.True(stoodStill);
        Assert.False(Pause.IsOn(pid));
        Assert.Null(Pause.Since(_id));
    }

    [MemScopeFact]
    public async Task ANestedRunsName_DoesNotKeepTheRunFromBeingHeld_AQueuesGateDoes()
    {
        var pid = await Start($"exec 8> '{Store.LockPathFor("unit@/x")}'; flock 8; exec 7> '{Store.SlotPathFor("unit@/x", 0)}'; flock 7; {Ticks}", "one");
        Assert.Null(Pause.Begin(_id, pid));
        Assert.True(Pause.End(pid));
        Assert.False(Store.IsForARunsLife(Store.GatePathFor("queue@q")));
        Assert.False(Store.IsForARunsLife(Store.RecordLockPath));
    }

    [MemScopeFact]
    public async Task ALockHeldByWhatLeftTheTree_CountsToo()
    {
        var pid = await Start($"(setsid sh -c 'exec 9> \"{Path.Combine(_home.Path, "some.lock")}\"; flock 9; while echo x >> two; do sleep 0.02; done' &); {Ticks}", "one", "two");
        Assert.Contains("lock", Pause.Begin(_id, pid));
        Assert.False(Pause.IsOn(pid));
    }

    [MemScopeFact]
    public async Task ARunThatEnded_WithoutAnyoneReadingItsMark_IsLetGoByTheNextLook_AndByRetention()
    {
        foreach (var how in new Action[]
                 {
                     () => TakeBack.See(new PressureState { ExpectedMb = 100, LimitMb = 10_000 }, [], new Config.Switches(TakeBack: Config.Switch.On, TakeBackPauses: true), DateTime.UtcNow),
                     () => Retention.ReapKillRequests(new RetentionPolicy(), DateTime.UtcNow.AddHours(2), new PruneReport()),
                 })
        {
            await HeldWithOneThatLeft();
            _run!.Kill();
            Assert.True(_run.WaitForExit(10_000));
            // an older tman filed it, and knew nothing of the mark
            File.Delete(Path.Combine(Retention.RunsDir, _id + ".json"));

            how();

            Assert.True(await Grows("two"));
            Assert.False(File.Exists(Store.MarkerPath(_id + Pause.Extension)));
            KillTheScope();
        }
    }

    [MemScopeTheory]
    [InlineData(true, true, true)]
    [InlineData(false, true, false)]   // the floor alone foresees it: no work is undone for that
    [InlineData(true, false, false)]   // nobody could read of the stop afterwards
    public async Task AfterFiveMinutes_ItIsStopped_OrGoesOn_ButStandsStillNoLonger(bool waitsOnMemory, bool canSay, bool stopped)
    {
        _home.WriteFile("tman.kdl", "scheduler {\n    pressure \"on\"\n    floor \"on\"\n    take-back \"pause\"\n    take-back-repos \"mine\"\n}\n");
        if (!canSay) Directory.CreateDirectory(Path.Combine(_home.Path, StopOrder.LogName));
        var pid = await Start(Ticks, "one");
        var r = Recorded(r => r.CanGoOnLater = true);
        File.WriteAllText(Store.MarkerPath(_id + RoomFile.FollowsExtension), $"{{\"pid\":{pid},\"startTicks\":{r.ChildStartTicks}}}");
        PressureState.Write(new PressureState { AtUtc = DateTime.UtcNow, Memory = waitsOnMemory });
        var t0 = DateTime.UtcNow;
        Assert.Null(Pause.Begin(r, t0));

        new RoomWatch(RoomFile.PathFor(_id), r).See(TimeSpan.FromSeconds(1), t0 + Pause.Longest, _ => { });

        Assert.Equal((stopped, stopped), (StopOrder.Read(_id) is not null, Pause.IsOn(pid)));
    }

    [MemScopeFact]
    public async Task TheWatchersLook_HoldsOneRun_AndLetsItGoWhenThereIsMemory()
    {
        var pid = await Start(Ticks, "one");
        var r = Recorded(r =>
        {
            (r.AdmittedUtc, r.MemNeedNowMb, r.MemGrowthNowMbPerMin, r.AgentSession) = (DateTime.UtcNow.AddMinutes(-5), 4000, 500, "s");
            r.Labels = new(StringComparer.Ordinal) { ["by"] = "agent", ["repo"] = "mine", ["kind"] = "build" };
        });
        var on = new Config.Switches(TakeBack: Config.Switch.On, TakeBackRepos: new HashSet<string> { "mine" }, TakeBackStops: true, TakeBackPauses: true, Pressure: Config.Switch.On, Floor: Config.Switch.On);
        var s = new PressureState { ExpectedMb = 10_000, LimitMb = 10_000, Memory = true };

        TakeBack.See(s, [r], on, DateTime.UtcNow);
        Assert.True(Pause.IsOn(pid));
        Assert.Equal([_id], s.Paused);

        TakeBack.See(new PressureState { ExpectedMb = 100, LimitMb = 10_000 }, [r], on, DateTime.UtcNow);
        Assert.False(Pause.IsOn(pid));
        Assert.True(await Grows("one"));
    }

    [MemScopeFact]
    public async Task WhereMemoryIsAlmostFull_TheLookThatPausesARun_StopsNobody_AndTheNextOneDoes()
    {
        var pid = await Start(Ticks, "one");
        var r = Recorded(r =>
        {
            (r.AdmittedUtc, r.MemNeedNowMb, r.MemGrowthNowMbPerMin, r.AgentSession, r.CanGoOnLater) = (DateTime.UtcNow.AddMinutes(-5), 4000, 500, "s", true);
            r.Labels = new(StringComparer.Ordinal) { ["by"] = "agent", ["repo"] = "mine", ["kind"] = "test" };
        });
        File.WriteAllText(Store.MarkerPath(_id + RoomFile.FollowsExtension), $"{{\"pid\":{pid},\"startTicks\":{r.ChildStartTicks}}}");
        var on = new Config.Switches(TakeBack: Config.Switch.On, TakeBackRepos: new HashSet<string> { "mine" }, TakeBackStops: true, TakeBackPauses: true, Pressure: Config.Switch.On, Floor: Config.Switch.On);
        var s = new PressureState { ExpectedMb = 10_000, LimitMb = 10_000, Memory = true, OverStopLineMb = 500 };

        TakeBack.See(s, [r], on, DateTime.UtcNow);
        Assert.Equal((true, null), (Pause.IsOn(pid), StopOrder.Read(_id)));

        TakeBack.See(s, [r], on, DateTime.UtcNow);
        Assert.NotNull(StopOrder.Read(_id));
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
