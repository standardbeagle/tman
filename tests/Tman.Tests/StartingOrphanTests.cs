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
