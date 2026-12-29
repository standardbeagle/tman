using System.Diagnostics;
using Tman;
using Xunit;

namespace Tman.Tests;

/// <summary>
/// A run stopped to give its room back goes on later in its old place, by its own tman (scheduling.md §20, model take-back-stop.kdl).
/// Driven against the real tman, in a store of its own.
/// </summary>
[Collection("cwd")]
[Trait("Tier", "long")]
public sealed class StopOrderTests : IDisposable
{
    readonly TempDir _home = new();
    readonly TempDir _proj = new();
    readonly string? _prevHome = Environment.GetEnvironmentVariable("TMAN_HOME");
    readonly string? _prevParent = Environment.GetEnvironmentVariable(Runner.ParentIdEnvVar);
    Process? _tman;
    readonly Dictionary<string, string> _env = [];

    public StopOrderTests()
    {
        Environment.SetEnvironmentVariable("TMAN_HOME", _home.Path);
        Environment.SetEnvironmentVariable(Runner.ParentIdEnvVar, null);
        _home.WriteFile("tman.kdl", "queue \"q\" {\n    cores 1\n    mem 1g\n}\n");
        Store.EnsureDirs();
    }

    public void Dispose()
    {
        try { if (_tman is { HasExited: false }) _tman.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
        _tman?.Dispose();
        Environment.SetEnvironmentVariable("TMAN_HOME", _prevHome);
        Environment.SetEnvironmentVariable(Runner.ParentIdEnvVar, _prevParent);
        _home.Dispose();
        _proj.Dispose();
    }

    string File_(string name) => Path.Combine(_proj.Path, name);

    /// <summary>`tman run` of a shell script in queue q, which takes the whole queue.</summary>
    void Start(string script, params string[] extra)
    {
        var psi = new ProcessStartInfo(AppHost.Path)
        {
            RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = _proj.Path, UseShellExecute = false,
        };
        psi.Environment["TMAN_HOME"] = _home.Path;
        foreach (var name in TmanProcess.Inherited.Append(StopOrder.RestartVariable)) psi.Environment.Remove(name);
        foreach (var (k, v) in _env) psi.Environment[k] = v;
        foreach (var a in (string[])["run", "--queue", "q", "--cores", "1", "--mem", "512m", .. extra, "--", "sh", "-c", script]) psi.ArgumentList.Add(a);
        _tman = AppHost.Start(psi);
        _tman.OutputDataReceived += (_, _) => { };
        _tman.ErrorDataReceived += (_, _) => { };
        _tman.BeginOutputReadLine();
        _tman.BeginErrorReadLine();
    }

    static async Task<RunRecord> Await(Func<RunRecord, bool> match)
    {
        for (var i = 0; i < 400; i++)
        {
            if (Store.LoadAll().FirstOrDefault(match) is { } r) return r;
            await Task.Delay(50);
        }
        throw new TimeoutException("no matching run record within 20s");
    }

    /// <summary>A run of this process that takes the whole queue, so a run stopped meanwhile has to wait.</summary>
    RunRecord Occupant()
    {
        var r = Runner.NewRecord("occupant", [], new Caps(), null, null, "occupant", _proj.Path);
        (r.State, r.Queue, r.QueuedUtc, r.AdmittedUtc, r.AdmittedCores, r.AdmittedMemMb) = (RunState.Running, "q", DateTime.UtcNow, DateTime.UtcNow, 1, 512);
        r.HeartbeatUtc = DateTime.UtcNow;
        Store.Save(r);
        return r;
    }

    static void Leaves(RunRecord occupant)
    {
        (occupant.State, occupant.ExitCode, occupant.HeartbeatUtc) = (RunState.Exited, 0, DateTime.UtcNow);
        Store.Save(occupant);
    }

    int Exit()
    {
        Assert.True(_tman!.WaitForExit(30_000), "tman did not end");
        return _tman.ExitCode;
    }

    const string FirstSleepsThenPasses = "if [ -n \"$TMAN_RESTART\" ]; then touch second; exit 0; fi; touch first; sleep 60";

    /// <summary>The run, running, then stopped and waiting behind the occupant.</summary>
    async Task<(RunRecord First, RunRecord Waiting, RunRecord Occupant)> Stopped(params string[] extra)
    {
        Start(FirstSleepsThenPasses, extra);
        var first = await Await(r => r is { State: RunState.Running, ChildStartUtc: not null });
        var occupant = Occupant();
        StopOrder.Give(first.Id, "memory is short");
        var waiting = await Await(r => r.Id == first.Id && r is not { State: RunState.Running });
        Assert.Equal(RunState.Queued, waiting.State);
        waiting = await Await(r => r.Id == first.Id && r is { State: RunState.Queued, Queue: "q" });
        return (first, waiting, occupant);
    }

    [UnixFact("runs a shell script under the tman apphost")]
    public async Task AStoppedRun_WaitsInItsOldPlace_AndGoesOnAsTheSameRun()
    {
        var (first, waiting, occupant) = await Stopped("--max-parallel", "1", "--queue-timeout", "2s");

        Assert.NotEqual(ProcessIdentity.Mine, ProcUtil.Identify(first.Pid, first.ChildStartUtc, first.ChildStartTicks));
        Assert.Equal((0, null, 1), (waiting.Pid, waiting.AdmittedUtc, waiting.Stops));
        Assert.Equal(first.QueuedUtc, waiting.QueuedUtc);
        Assert.Null(StopOrder.Read(first.Id));
        // it keeps its project's slot, as every run in line does
        Assert.Null(Store.TryAcquireSlot(first.Group!, 1));

        // past its queue-timeout, which is not for a run that made room
        await Task.Delay(3500);
        Assert.Equal(RunState.Queued, Store.Load(first.Id)!.State);
        Assert.False(File.Exists(File_("second")));

        Leaves(occupant);
        Assert.Equal(0, Exit());
        Assert.True(File.Exists(File_("second")));
        var ended = Store.Load(first.Id)!;
        Assert.Equal((RunState.Exited, 0, 1), (ended.State, ended.ExitCode, ended.Stops));
        Assert.Equal(first.StartedUtc, JsonReport.StartedAt(ended));
        Assert.True(ended.StartedUtc > first.StartedUtc);
        Assert.True(ended.WallSeconds >= ended.RanBeforeSeconds);
        var line = Assert.Single(File.ReadAllLines(Path.Combine(_home.Path, StopOrder.LogName)));
        Assert.Contains("\"event\":\"back in line\"", line);
        Assert.Contains(first.Id, line);
    }

    [UnixFact("runs a shell script under the tman apphost")]
    public async Task AQueueMadeSmallerWhileItRan_IsWhatAStoppedRunIsJudgedBy()
    {
        _home.WriteFile("tman.kdl", "queue \"q\" {\n    cores 2\n    mem 2g\n}\n");
        Start(FirstSleepsThenPasses);
        var first = await Await(r => r is { State: RunState.Running, ChildStartUtc: not null } && File.Exists(File_("first")));
        var occupant = Occupant();   // beside it: there is room for both
        _home.WriteFile("tman.kdl", "queue \"q\" {\n    cores 1\n    mem 1g\n}\n");
        StopOrder.Give(first.Id, "memory is short");
        await Await(r => r.Id == first.Id && r.Stops == 1);

        await Task.Delay(2000);
        Assert.False(File.Exists(File_("second")), "it started beside the other run, past the queue's one core");
        Assert.Equal((RunState.Queued, "q"), (Store.Load(first.Id)!.State, Store.Load(first.Id)!.Queue));

        Leaves(occupant);
        Assert.Equal(0, Exit());
        Assert.True(File.Exists(File_("second")));
    }

    [UnixFact("runs a shell script under the tman apphost")]
    public async Task AKillWhileItWaits_IsTheEnd_AndNotTheCancelOfARunThatNeverStarted()
    {
        var (first, _, _) = await Stopped();

        Assert.True(Reaper.KillRun(Store.Load(first.Id)!, "killed by test"));

        Assert.Equal(Runner.ExitStoppedByTman, Exit());
        var ended = Store.Load(first.Id)!;
        Assert.Equal("killed by test", ended.KillReason);
        Assert.Equal("killed", JsonReport.EndReason(ended));
        Assert.False(File.Exists(File_("second")));
    }

    [MemScopeFact]
    public async Task AProcessThatLeftTheTree_IsGoneBeforeTheRunWaits_AndDoesNotBlockItsSecondStart()
    {
        // the subshell ends at once, so the sleep is no descendant of the command: only the run's scope still holds it
        Start("if [ -n \"$TMAN_RESTART\" ]; then touch second; exit 0; fi; (setsid sleep 300 >/dev/null 2>&1 & echo $! > left); touch first; sleep 60",
            "--limit-mem", "200m");
        var first = await Await(r => r is { State: RunState.Running, ChildStartUtc: not null } && File.Exists(File_("first")));
        var left = int.Parse(File.ReadAllText(File_("left")));
        Assert.True(Directory.Exists($"/proc/{left}"));
        var occupant = Occupant();
        StopOrder.Give(first.Id, "memory is short");
        var waiting = await Await(r => r.Id == first.Id && r is not { State: RunState.Running });

        Assert.Equal(RunState.Queued, waiting.State);
        Assert.False(Directory.Exists($"/proc/{left}"), "a process of the stopped command lives on while the run waits");
        await Await(r => r.Id == first.Id && r is { State: RunState.Queued, Queue: "q" });
        Leaves(occupant);
        Assert.Equal(0, Exit());
        Assert.True(File.Exists(File_("second")));
    }

    [UnixFact("runs sh and a docker script under the tman apphost")]
    public async Task WhatDockerKeptAtTheStop_GoesWhenTheRunIsKilledInLine()
    {
        using var docker = new TempDir();
        _env[Containers.EngineEnvVar] = docker.WriteScript("docker", ContainerRunTests.FakeDocker + "\n");
        _env["FAKE_DOCKER_STATE"] = docker.Path;
        docker.WriteFile("down", "");
        Start(ContainerRunTests.LabelAContainer + "; touch first; sleep 60");
        var first = await Await(r => r is { State: RunState.Running, ChildStartUtc: not null } && File.Exists(File_("first")));
        Occupant();
        StopOrder.Give(first.Id, "memory is short");
        await Await(r => r.Id == first.Id && r is { State: RunState.Queued, Queue: "q" });
        Assert.False(File.Exists(Path.Combine(docker.Path, "removed")));

        // docker is back, and the backoff its silence began is up
        File.Delete(Path.Combine(docker.Path, "down"));
        File.Delete(Path.Combine(_home.Path, "runs", "containers.backoff"));
        Assert.True(Reaper.KillRun(Store.Load(first.Id)!, "killed by test"));

        Assert.Equal(Runner.ExitStoppedByTman, Exit());
        Assert.True(File.Exists(Path.Combine(docker.Path, "removed")));
    }

    [Fact]
    public void TheSummaryInTheArchive_KeepsTheStopsAndTheFirstStart()
    {
        var r = Runner.NewRecord("x", [], new Caps(), null, null, "g", _proj.Path);
        var began = DateTime.UtcNow.AddMinutes(-30);
        (r.State, r.ExitCode, r.Pid, r.Stops, r.FirstStartUtc, r.StartedUtc) = (RunState.Exited, 0, 4711, 2, began, began.AddMinutes(20));

        var back = RunSummary.FromLine(RunSummary.From(r).ToLine())!.ToRecord();

        Assert.Equal((2, began, began), (back.Stops, back.FirstStartUtc, JsonReport.StartedAt(back)));
    }

    // 137 is also what a killed command leaves: there only the look before the kill tells whose end it was
    [UnixTheory("runs a shell script under the tman apphost")]
    [InlineData(3)]
    [InlineData(137)]
    public async Task ACommandThatEndedByItself_KeepsItsResult(int code)
    {
        // the order is there before the command ends, and tman sees both at the same look
        Start($"[ -z \"$TMAN_RESTART\" ] || exit 0; printf x > \"$TMAN_HOME/runs/$TMAN_RUN_ID.stop\"; exit {code}");

        Assert.Equal(code, Exit());
        var ended = await Await(r => r.IsFinished);
        Assert.Equal((RunState.Exited, code, null), (ended.State, ended.ExitCode, ended.Stops));
        Assert.Null(StopOrder.Read(ended.Id));
        Assert.Contains("ended first", Assert.Single(File.ReadAllLines(Path.Combine(_home.Path, StopOrder.LogName))));
    }

    [Fact]
    public void WhatTheStoppedCommandLeftUp_Goes_AndNothingOfAnotherRun()
    {
        RunRecord Saved(string? parent = null, string? outer = null)
        {
            var r = Runner.NewRecord("x", [], new Caps(), null, null, "g", _proj.Path);
            (r.State, r.ParentId, r.OuterId, r.HeartbeatUtc) = (RunState.Running, parent, outer, DateTime.UtcNow);
            Store.Save(r);
            return r;
        }
        var run = Saved();
        RunRecord nested = Saved(run.Id), wrapped = Saved(outer: run.Id), other = Saved();
        var docker = new FakeEngine();
        foreach (var (id, name) in new[] { (run.Id, "own"), (nested.Id, "nested"), (wrapped.Id, "wrapped"), (other.Id, "other"), ("", "unlabelled") })
            docker.Present.Add(new LabelledContainer("id-" + name, name, id, DateTime.UtcNow));
        var before = Containers.FindEngine;
        try
        {
            Containers.FindEngine = () => docker;
            Containers.AfterStop(run);
        }
        finally { Containers.FindEngine = before; }
        Assert.Equal(["id-nested", "id-own"], docker.RemovedIds.Order());
    }

    [UnixFact("runs a shell script under the tman apphost")]
    public async Task MaxTime_CountsAllItsStartsTogether_WithoutTheWait()
    {
        Start("sleep 60", "--max-time", "6s");
        var first = await Await(r => r is { State: RunState.Running, WallSeconds: >= 3 });
        var occupant = Occupant();
        StopOrder.Give(first.Id, "memory is short");
        await Await(r => r.Id == first.Id && r is { State: RunState.Queued, Queue: "q" });
        await Task.Delay(4000);
        Leaves(occupant);

        Assert.Equal(Runner.ExitTimeout, Exit());
        var ended = Store.Load(first.Id)!;
        Assert.Equal(RunState.TimedOut, ended.State);
        // over six seconds together, and neither start alone; had the wait counted, the second start would have ended at once
        Assert.True(ended.WallSeconds > 6);
        Assert.InRange(ended.WallSeconds!.Value - ended.RanBeforeSeconds!.Value, 1, 5.5);
    }

    [Fact]
    public void WhatItBooksNext_IsMoreThanItHadNeeded_AndNothingOfTheStoppedCommandStays()
    {
        var r = Runner.NewRecord("x", [], new Caps(), null, null, "g", _proj.Path);
        (r.State, r.Queue, r.QueuedUtc, r.AdmittedUtc) = (RunState.Running, "q", DateTime.UtcNow.AddMinutes(-9), DateTime.UtcNow.AddMinutes(-5));
        (r.AdmittedCores, r.CappedFromCores, r.CappedAtCores, r.AdmittedMemMb) = (2, 4, 2, 1000);
        (r.MemNeedMb, r.MemNeedNowMb, r.CurrentMemMb, r.Pid) = (2000, 1900, 1900, 4711);
        (r.StartNowUtc, r.StartNowBy) = (DateTime.UtcNow, "somebody");
        (r.ProjectedStartUtc, r.CutoffSeconds) = (DateTime.UtcNow, 60);

        StopOrder.GoesOnLater(r, TimeSpan.FromSeconds(30), DateTime.UtcNow);
        StopOrder.GoesOnLater(r, TimeSpan.FromSeconds(12), DateTime.UtcNow);

        var saved = Store.Load(r.Id)!;
        Assert.Equal((RunState.Queued, 2, 42d), (saved.State, saved.Stops, saved.RanBeforeSeconds));
        Assert.Equal((2500L, 4d), (saved.AdmittedMemMb, saved.AdmittedCores));
        Assert.Equal((null, null, null, 0), (saved.CappedFromCores, saved.MemNeedNowMb, saved.CurrentMemMb, saved.Pid));
        Assert.Equal((null, null, null), (saved.AdmittedUtc, saved.StartNowUtc, saved.Queue));
        Assert.Equal((null, null), (saved.ProjectedStartUtc, saved.CutoffSeconds));
    }
}
