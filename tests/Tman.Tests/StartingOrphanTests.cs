using System.Diagnostics;
using Tman;
using Xunit;

namespace Tman.Tests;

/// <summary>
/// A runner killed between its command's start and the save of the record that names it: the starting mark is all that knows
/// of the command, and the next sweep ends it. The marks are written here as text, as another process's are read.
/// </summary>
[Collection("cwd")]
public sealed class StartingOrphanTests : IDisposable
{
    readonly TempDir _home = new();
    readonly string? _prevHome = Environment.GetEnvironmentVariable("TMAN_HOME");
    readonly Process _command = Sleep();
    readonly string _id = RunRecord.NewId();

    public StartingOrphanTests()
    {
        Environment.SetEnvironmentVariable("TMAN_HOME", _home.Path);
        Directory.CreateDirectory(Path.Combine(_home.Path, "runs"));
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("TMAN_HOME", _prevHome);
        if (!_command.HasExited) _command.Kill();
        _command.Dispose();
        _home.Dispose();
    }

    static Process Sleep() => Process.Start(new ProcessStartInfo("sleep", "600") { UseShellExecute = false })!;

    static (int Pid, DateTime Utc, long? Ticks) Gone()
    {
        using var p = Sleep();
        var start = ProcUtil.StartStamp(p);
        p.Kill();
        p.WaitForExit();
        return (p.Id, start.Utc, start.Ticks);
    }

    string MarkPath => Path.Combine(_home.Path, "runs", _id + ".starting");

    void Mark((int Pid, DateTime Utc, long? Ticks) runner)
    {
        var child = ProcUtil.StartStamp(_command);
        File.WriteAllText(MarkPath, $"pid={runner.Pid}\nstart={runner.Utc.Ticks}\nticks={runner.Ticks}\nparent=\nouter=\n" +
            $"child={_command.Id}\nchildstart={child.Utc.Ticks}\nchildticks={child.Ticks}\n");
    }

    void SaveQueued((int Pid, DateTime Utc, long? Ticks) runner) => Store.Save(new RunRecord
    {
        Id = _id, Command = "sleep", Args = ["600"], State = RunState.Queued, Queue = "q", QueuedUtc = DateTime.UtcNow, HeartbeatUtc = DateTime.UtcNow,
        RunnerPid = runner.Pid, RunnerStartUtc = runner.Utc, RunnerStartTicks = runner.Ticks,
    });

    static void Sweep() => Reaper.Sweep(TimeSpan.FromDays(1), quiet: true);

    [UnixFact("runs the sleep binary")]
    public void TheCommandOfARunnerThatDiedBeforeItsFirstSave_IsEnded()
    {
        Mark(Gone());
        Sweep();
        Assert.True(_command.WaitForExit(10_000), "the command runs on, and nothing lists it");
        Assert.False(File.Exists(MarkPath));
    }

    [UnixFact("runs the sleep binary")]
    public void TheCommandOfAQueuedRunWhoseRunnerDiedAsItStarted_IsReaped_AndTheRecordSaysSo()
    {
        var runner = Gone();
        SaveQueued(runner);
        Mark(runner);
        Sweep();
        Assert.True(_command.WaitForExit(10_000), "the command runs on, its booking given back");
        Assert.Equal(RunState.Reaped, Store.Load(_id)!.State);
        Assert.False(File.Exists(MarkPath));
    }

    /// <summary>A service between two starts names no command either: its record says running with pid 0, and only the mark knows of the new one.</summary>
    [UnixTheory("runs the sleep binary")]
    [InlineData(true)]
    [InlineData(false)]
    public void TheCommandOfAServiceBeingStartedAgain_IsNotLostWithItsTman(bool runnerLives)
    {
        var own = ProcUtil.OwnStart();
        var runner = runnerLives ? (Environment.ProcessId, own.Utc, own.Ticks) : Gone();
        Store.Save(new RunRecord
        {
            Id = _id, Command = "sleep", Args = ["600"], State = RunState.Running, StartedUtc = DateTime.UtcNow.AddMinutes(-1), HeartbeatUtc = DateTime.UtcNow,
            RunnerPid = runner.Item1, RunnerStartUtc = runner.Item2, RunnerStartTicks = runner.Item3,
            Supervised = new Supervised { Restart = ServiceKeeper.Always, Restarts = 1 },
        });
        Mark(runner);
        Sweep();
        // while its tman lives the mark is all that names the command, so nobody else takes it away
        Assert.Equal(runnerLives, File.Exists(MarkPath));
        if (runnerLives) { Assert.False(_command.HasExited); return; }
        Assert.True(_command.WaitForExit(10_000), "the command runs on, and nothing lists it");
        var ended = Store.Load(_id)!;
        Assert.Equal((RunState.Reaped, _command.Id), (ended.State, ended.Pid));
    }

    /// <summary>`tman kill` read the service while it waited; its tman started it since and was killed: with the save of its command, or before it.</summary>
    [UnixTheory("runs the sleep binary")]
    [InlineData(true)]
    [InlineData(false)]
    public void AKillOfAServiceReadBeforeItsNextStart_EndsTheCommandStartedSince(bool saved)
    {
        var runner = Gone();
        Store.Save(new RunRecord
        {
            Id = _id, Command = "sleep", Args = ["600"], State = RunState.Running, StartedUtc = DateTime.UtcNow.AddMinutes(-1), HeartbeatUtc = DateTime.UtcNow,
            RunnerPid = runner.Pid, RunnerStartUtc = runner.Utc, RunnerStartTicks = runner.Ticks,
            Supervised = new Supervised { Restart = ServiceKeeper.Always, Restarts = 1 },
        });
        var seen = Store.Load(_id)!;
        if (saved)
        {
            var run = Store.Load(_id)!;
            var child = ProcUtil.StartStamp(_command);
            (run.Pid, run.ChildStartUtc, run.ChildStartTicks) = (_command.Id, child.Utc, child.Ticks);
            Store.Save(run);
        }
        else Mark(runner);
        Assert.True(Reaper.KillRun(seen, "killed via tman kill"));
        Assert.True(_command.WaitForExit(10_000), "the run was ended and its command runs on");
        Assert.Equal("stopped", ServiceKeeper.StateOf(Store.Load(_id)!));
    }

    void EndCommand()
    {
        _command.Kill();
        _command.WaitForExit();
    }

    /// <summary>It was no longer waiting: nobody read how its command ended, which is not the owner's cancel.</summary>
    [UnixFact("runs the sleep binary")]
    public void AQueuedRunWhoseCommandHadExited_EndsAsAStartedRun_NotAsACancelledOne()
    {
        var runner = Gone();
        SaveQueued(runner);
        Mark(runner);
        EndCommand();
        Sweep();
        var run = Store.Load(_id)!;
        Assert.Equal((RunState.Killed, Runner.ExitStatusUnknownReason, false), (run.State, run.KillReason, run.Cancelled));
        Assert.Equal(_command.Id, run.Pid);
    }

    /// <summary>The sweep of marks alone, with the record still to be judged: the record is where the end is said.</summary>
    [UnixFact("runs the sleep binary")]
    public void AMarkOfARunStillOnRecord_IsLeftToTheReap()
    {
        var runner = Gone();
        SaveQueued(runner);
        Mark(runner);
        Store.SweepStartingMarks();
        Assert.True(File.Exists(MarkPath));
        Assert.False(_command.HasExited);
    }

    /// <summary>What the sweep read says queued; the run started and saved its command since, and its runner died.</summary>
    [UnixFact("runs the sleep binary")]
    public void ASweepsQueuedCopy_OfARunThatStartedSince_EndsItsCommand()
    {
        SaveQueued(Gone());
        var seen = Store.LoadLive();
        var run = Store.Load(_id)!;
        var child = ProcUtil.StartStamp(_command);
        run.State = RunState.Running;
        (run.Pid, run.ChildStartUtc, run.ChildStartTicks) = (_command.Id, child.Utc, child.Ticks);
        Store.Save(run);
        Reaper.ReapOrphans(seen, quiet: true);
        Assert.True(_command.WaitForExit(10_000), "the run was ended and its command runs on");
        Assert.Equal(RunState.Reaped, Store.Load(_id)!.State);
    }

    /// <summary>The runner has marked its start and is about to name the command in the mark: what a sweep deletes here may be that.</summary>
    [Fact]
    public void ASweepBeforeAQueuedRunNamesItsCommand_LeavesTheMark()
    {
        var me = ProcUtil.OwnStart();
        SaveQueued((Environment.ProcessId, me.Utc, me.Ticks));
        Store.MarkStarting(_id);
        Sweep();
        Assert.True(File.Exists(MarkPath));
    }

    [UnixFact("runs the sleep binary")]
    public void TheMarkOfAStart_ReadsBackAsItWasWritten()
    {
        var child = ProcUtil.StartStamp(_command);
        Store.MarkStarted(_id, "parent1", null, _command.Id, child.Utc, child.Ticks);
        var mark = Store.ReadStarting(_id)!;
        Assert.True(Store.StartUnderWay(mark));
        Assert.Equal(("parent1", null, _command.Id, child.Utc, child.Ticks),
            (mark.ParentId, mark.OuterId, mark.ChildPid, mark.ChildStartUtc!.Value, mark.ChildStartTicks));
    }

    [UnixFact("runs the sleep binary")]
    public void ASweepWhileARunStarts_LeavesTheCommand_AndTheMarkThatNamesIt()
    {
        var me = ProcUtil.OwnStart();
        SaveQueued((Environment.ProcessId, me.Utc, me.Ticks));
        Mark((Environment.ProcessId, me.Utc, me.Ticks));
        Sweep();
        Assert.True(File.Exists(MarkPath));
        Assert.False(_command.HasExited);
    }
}
