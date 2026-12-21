using System.Diagnostics;
using Tman;
using Xunit;

namespace Tman.Tests;

/// <summary>
/// A run waiting for a slot is a run: it has a record, `tman list` shows it, `tman kill` and Ctrl+C
/// end it with an outcome, and it never starts a child once told to stop. Before, a waiter had no
/// record at all — invisible, unkillable by name, and gone without trace on Ctrl+C.
/// </summary>
[Collection("cwd")]
public class QueuedRunTests : IDisposable
{
    readonly TempDir _home = new();
    readonly string _scope;
    readonly string? _prevHome = Environment.GetEnvironmentVariable("TMAN_HOME");
    readonly string? _prevParent = Environment.GetEnvironmentVariable(Runner.ParentIdEnvVar);

    public QueuedRunTests()
    {
        Environment.SetEnvironmentVariable("TMAN_HOME", _home.Path);
        Environment.SetEnvironmentVariable(Runner.ParentIdEnvVar, null);
        // physical, as the apphost's cwd-derived bucket is: on macOS the temp root is behind /var
        _scope = TempDir.RealPath(_home.Mkdir("proj"));
    }

    public void Dispose()
    {
        foreach (var r in Store.LoadAll().Where(r => !r.IsFinished)) Reaper.KillRun(r, "test cleanup");
        Environment.SetEnvironmentVariable("TMAN_HOME", _prevHome);
        Environment.SetEnvironmentVariable(Runner.ParentIdEnvVar, _prevParent);
        _home.Dispose();
    }

    static readonly Caps OneSlot = new() { MaxParallel = 1, QueueTimeout = TimeSpan.FromMinutes(1) };

    Task<int> Sleep(Caps caps) =>
        Task.Run(() => Program.GatedRun("sleep", ["30"], caps, null, null, replace: false, _scope));

    /// <summary>The first record matching <paramref name="match"/>, waiting at most 10s for it.</summary>
    static async Task<RunRecord> Await(Func<RunRecord, bool> match)
    {
        for (var i = 0; i < 200; i++)
        {
            if (Store.LoadAll().FirstOrDefault(match) is { } r) return r;
            await Task.Delay(50);
        }
        throw new TimeoutException("no matching run record within 10s");
    }

    static async Task<string> Captured(Func<Task<int>> command)
    {
        var outw = new StringWriter();
        var prevOut = Console.Out;
        Console.SetOut(outw);
        try { Assert.Equal(0, await command()); }
        finally { Console.SetOut(prevOut); }
        return outw.ToString();
    }

    [UnixFact("queues behind a sleep child")]
    public async Task AWaiter_IsListedAsQueued_AndKillEndsItWithoutStartingIt()
    {
        var holder = Sleep(OneSlot);
        var running = await Await(r => r is { State: RunState.Running, ChildStartUtc: not null });
        var waiter = Sleep(OneSlot);
        var queued = await Await(r => r.State == RunState.Queued);

        Assert.Equal(0, queued.Pid);
        Assert.Equal(running.Group, queued.Group);
        var listed = (await Captured(() => Program.Main(["list"]))).Split('\n');
        var row = Assert.Single(listed, l => l.StartsWith(queued.Id));
        Assert.Matches(@"\s-\s+queued\s", row);

        Assert.Equal(0, await Program.Main(["kill", queued.Id]));

        Assert.Equal(Runner.ExitStoppedByTman, await waiter.WaitAsync(TimeSpan.FromSeconds(10)));
        var ended = Store.Load(queued.Id)!;
        Assert.Equal(RunState.Killed, ended.State);
        Assert.True(ended.KillRequested);
        Assert.Equal("killed via tman kill", ended.KillReason);
        Assert.Null(ended.ChildStartUtc);
        // withdrawn before it started: nothing ran, so nothing failed
        Assert.True(ended.Cancelled);
        Assert.Equal("cancelled", JsonReport.EndReason(ended));
        // the holder was never touched
        Assert.False(holder.IsCompleted);
        Assert.Equal(RunState.Running, Store.Load(running.Id)!.State);
    }

    [UnixFact("queues behind a sleep child")]
    public async Task AWaiterThatRunsOutOfQueueTime_IsRecordedAsKilledWithTheReason()
    {
        _ = Sleep(OneSlot);
        await Await(r => r is { State: RunState.Running, ChildStartUtc: not null });

        var exit = await Sleep(OneSlot with { QueueTimeout = TimeSpan.FromSeconds(1) }).WaitAsync(TimeSpan.FromSeconds(10));

        // tman stopped work that never started, as a kill request does: 75, not Ctrl+C's 130, so a
        // supervisor re-runs it instead of charging the work with it
        Assert.Equal(Runner.ExitStoppedByTman, exit);
        var ended = Assert.Single(Store.LoadAll(), r => r.State == RunState.Killed);
        Assert.StartsWith("queue timeout waiting for a 'sleep@", ended.KillReason);
        Assert.Null(ended.ChildStartUtc);
        Assert.True(ended.QueueTimedOut);
        Assert.InRange(ended.QueuedSeconds ?? 0, 1, 10);
        // a queue-timeout is tman giving up on the run, not the run being withdrawn
        Assert.False(ended.Cancelled);
        Assert.Equal("queue-timeout", JsonReport.EndReason(ended));
    }

    [Fact]
    public void AWaiterWhoseRunnerDied_IsEndedByTheSweep()
    {
        Store.Save(new RunRecord
        {
            Id = "deadwaiter01", Command = "/bin/sleep", Args = [], State = RunState.Queued,
            RunnerPid = 2147483645, RunnerStartUtc = DateTime.UtcNow,
            StartedUtc = DateTime.UtcNow, HeartbeatUtc = DateTime.UtcNow,
        });
        Assert.Contains(Store.LoadAll(), r => r.Id == "deadwaiter01" && !r.IsFinished);

        Reaper.ReapOrphans(quiet: true);

        var ended = Store.Load("deadwaiter01")!;
        Assert.Equal(RunState.Killed, ended.State);
        Assert.Equal("runner died while queued", ended.KillReason);
        Assert.True(ended.Cancelled);
        Assert.Equal("cancelled", JsonReport.EndReason(ended));
        Assert.DoesNotContain(Reaper.LiveRuns(), r => r.Id == "deadwaiter01");
    }

    [Fact]
    public void AWaiterKilledAfterItsRunnerDied_IsCancelled_AndARunningRunKilledIsNot()
    {
        var now = DateTime.UtcNow;
        Store.Save(new RunRecord
        {
            Id = "deadwaiter02", Command = "/bin/sleep", Args = [], State = RunState.Queued,
            RunnerPid = 2147483645, RunnerStartUtc = now, StartedUtc = now, HeartbeatUtc = now,
        });
        Store.RequestKill("deadwaiter02", "moved by fleet-run");

        Reaper.ReapOrphans(quiet: true);

        var waiter = Store.Load("deadwaiter02")!;
        Assert.True(waiter.KillRequested);
        Assert.True(waiter.Cancelled);
        Assert.Equal("cancelled", JsonReport.EndReason(waiter));
        Assert.Equal(Runner.ExitStoppedByTman, Runner.ExitCodeFor(waiter));

        // the same request on a run whose child had started is a kill, as it always was
        var running = new RunRecord { Id = "running0001", Command = "/bin/sleep", Args = [], State = RunState.Running };
        running.EndOnKillRequest("killed via tman kill");
        Assert.False(running.Cancelled);
        Assert.Equal("killed", JsonReport.EndReason(running));
    }

    [UnixFact("delivers SIGINT with `kill` to a queued tman apphost")]
    public async Task CtrlCWhileQueued_ExitsKilledAndNeverStartsTheChild()
    {
        // out of process: the queued path's interrupt is a console signal handler
        _ = Sleep(OneSlot);
        await Await(r => r is { State: RunState.Running, ChildStartUtc: not null });

        var psi = new ProcessStartInfo(AppHost.Path)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = _scope,
        };
        psi.Environment["TMAN_HOME"] = _home.Path;
        // the suite runs under tman: inherited, this would make the apphost a nested run, which never queues
        psi.Environment.Remove(Runner.ParentIdEnvVar);
        foreach (var a in new[] { "run", "--max-parallel", "1", "--", "sleep", "30" }) psi.ArgumentList.Add(a);
        using var tman = AppHost.Start(psi);
        var stderr = tman.StandardError.ReadToEndAsync();
        try
        {
            var queued = await Await(r => r.State == RunState.Queued);
            Assert.Equal(tman.Id, queued.RunnerPid);
            using (var kill = Process.Start("kill", ["-INT", tman.Id.ToString()])!) kill.WaitForExit();

            Assert.True(tman.WaitForExit(15_000), "tman did not end its wait on SIGINT");
            Assert.Equal(Runner.ExitKilled, tman.ExitCode);
            Assert.Contains(Admission.CancelledReason, await stderr);
            var ended = Store.Load(queued.Id)!;
            Assert.Equal(RunState.Killed, ended.State);
            Assert.Equal(Admission.CancelledReason, ended.KillReason);
            Assert.Null(ended.ChildStartUtc);
            Assert.Equal("cancelled", JsonReport.EndReason(ended));
        }
        finally
        {
            if (!tman.HasExited) tman.Kill(entireProcessTree: true);
        }
    }

    /// <summary>
    /// SIGTERM and SIGHUP are how a caller that went away stops its queued run: fleet-run's lifeline, an
    /// agent's tool, a closed terminal. Their default ended tman with the record still queued, and the
    /// next sweep wrote "runner died while queued" — a run the fleet lost, 328 of them in three days on
    /// the hub, for what was a caller stopping its own work. The run ends its own record, saying which
    /// signal, and it reads as its owner's cancel.
    /// </summary>
    [UnixTheory("delivers SIGTERM/SIGHUP with `kill` to a queued tman apphost")]
    [InlineData("TERM", "terminated")]
    [InlineData("HUP", "its terminal closed")]
    public async Task AStopSignalWhileQueued_EndsTheRecordAsTheOwnersCancel(string signal, string words)
    {
        _ = Sleep(OneSlot);
        await Await(r => r is { State: RunState.Running, ChildStartUtc: not null });

        var psi = new ProcessStartInfo(AppHost.Path)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = _scope,
        };
        psi.Environment["TMAN_HOME"] = _home.Path;
        psi.Environment.Remove(Runner.ParentIdEnvVar);
        foreach (var a in new[] { "run", "--max-parallel", "1", "--", "sleep", "30" }) psi.ArgumentList.Add(a);
        using var tman = AppHost.Start(psi);
        var stderr = tman.StandardError.ReadToEndAsync();
        try
        {
            var queued = await Await(r => r.State == RunState.Queued);
            Assert.Equal(tman.Id, queued.RunnerPid);
            using (var kill = Process.Start("kill", [$"-{signal}", tman.Id.ToString()])!) kill.WaitForExit();

            Assert.True(tman.WaitForExit(15_000), $"tman did not end its wait on SIG{signal}");
            var reason = $"{Admission.CancelledReason}: {words}";
            Assert.Contains($"tman: {reason}", await stderr);
            // read after a sweep, which is what wrote "runner died while queued" before
            await Captured(() => Program.Main(["list"]));
            var ended = Store.Load(queued.Id)!;
            Assert.Equal(RunState.Killed, ended.State);
            Assert.Equal(reason, ended.KillReason);
            Assert.Null(ended.ChildStartUtc);
            Assert.Equal("cancelled", JsonReport.EndReason(ended));
            Assert.Equal(new RunOutcome.Verdict(RunOutcome.Cancelled, "cancelled", "owner"), RunOutcome.Of(ended));
            Assert.Equal(Runner.ExitKilled, tman.ExitCode);
        }
        finally
        {
            if (!tman.HasExited) tman.Kill(entireProcessTree: true);
        }
    }

    /// <summary>
    /// The same signals on a run whose child has started: tman kills the child's tree and records the
    /// stop, as it does for Ctrl+C. Before, tman died where it stood and left the child running for the
    /// sweep to reap as an orphan ("runner died; orphan reaped", a lost run).
    /// </summary>
    [UnixTheory("delivers SIGTERM/SIGHUP with `kill` to a running tman apphost")]
    [InlineData("TERM", "terminated")]
    [InlineData("HUP", "its terminal closed")]
    public async Task AStopSignalWhileRunning_KillsTheChildAndRecordsTheStop(string signal, string words)
    {
        var psi = new ProcessStartInfo(AppHost.Path)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = _scope,
        };
        psi.Environment["TMAN_HOME"] = _home.Path;
        psi.Environment.Remove(Runner.ParentIdEnvVar);
        foreach (var a in new[] { "run", "--", "sleep", "30" }) psi.ArgumentList.Add(a);
        using var tman = AppHost.Start(psi);
        var stderr = tman.StandardError.ReadToEndAsync();
        try
        {
            var running = await Await(r => r is { State: RunState.Running, ChildStartUtc: not null });
            Assert.Equal(tman.Id, running.RunnerPid);
            using (var kill = Process.Start("kill", [$"-{signal}", tman.Id.ToString()])!) kill.WaitForExit();

            Assert.True(tman.WaitForExit(15_000), $"tman did not end its run on SIG{signal}");
            _ = await stderr;
            await Captured(() => Program.Main(["list"]));
            var ended = Store.Load(running.Id)!;
            Assert.Equal(RunState.Killed, ended.State);
            Assert.Equal(words, ended.KillReason);
            Assert.Equal(new RunOutcome.Verdict(RunOutcome.Cancelled, "cancelled", "owner"), RunOutcome.Of(ended));
            Assert.NotEqual(ProcessIdentity.Mine, ProcUtil.Identify(ended.Pid, ended.ChildStartUtc, ended.ChildStartTicks));
        }
        finally
        {
            if (!tman.HasExited) tman.Kill(entireProcessTree: true);
        }
    }
}
