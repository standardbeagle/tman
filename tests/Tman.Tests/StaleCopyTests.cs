using Tman;
using Xunit;

namespace Tman.Tests;

/// <summary>
/// A record has one owner while its runner lives, and several other writers: the sweep every tman command
/// runs, `tman kill` ending a run whose runner is gone, and the arbiter writing a waiter's admission. Each of
/// those reads the store, decides, and saves — and between the read and the save the record's owner (or
/// another of them) can end the run. These pin that a save made on such a stale copy never replaces an
/// outcome already written (Store.ChangeIfStill / SaveIfStill). Each interleaving is forced here by handing
/// the writer the copy it would have read; tests/Statewalk/models/race-*.kdl drive the same ones through real
/// processes.
/// </summary>
[Collection("cwd")]
public sealed class StaleCopyTests : IDisposable
{
    readonly TempDir _home = new();
    readonly string? _prevHome = Environment.GetEnvironmentVariable("TMAN_HOME");
    readonly Func<Host.Usage?> _prevMeasure = Admission.MeasureHost;

    public StaleCopyTests() => Environment.SetEnvironmentVariable("TMAN_HOME", _home.Path);

    public void Dispose()
    {
        Admission.MeasureHost = _prevMeasure;
        Environment.SetEnvironmentVariable("TMAN_HOME", _prevHome);
        _home.Dispose();
    }

    /// <summary>A pid no process has (above any pid_max), recorded with a start, so it identifies as gone.</summary>
    const int GonePid = 2147483646;

    static RunRecord RunningWithGoneRunner(string id) => new()
    {
        Id = id,
        Command = "/bin/sh",
        Args = [],
        State = RunState.Running,
        StartedUtc = DateTime.UtcNow,
        HeartbeatUtc = DateTime.UtcNow,
        Pid = GonePid,
        ChildStartUtc = DateTime.UtcNow,
        ChildStartTicks = 1,
        RunnerPid = GonePid,
        RunnerStartUtc = DateTime.UtcNow,
        RunnerStartTicks = 1,
    };

    static RunRecord Copy(RunRecord r) => Store.LoadPath(Store.RecordPathFor(r.Id)) ?? throw new InvalidOperationException("no record");

    /// <summary>
    /// The beagle-ab failure (run.kdl, 2026-12-17): a sweep read a run while it was running; the run was killed
    /// on request, its runner wrote "killed" (exit 75), marked its containers swept — the save that archives the
    /// record and deletes the kill request — and exited; then the sweep found the runner gone and the child gone, looked for a kill request, found
    /// none, and saved its copy as "child exit status unknown" (exit 130).
    /// </summary>
    [UnixFact("identifies runners through /proc and ps")]
    public void ASweepsStaleCopy_NeverReplacesTheOutcomeItsRunnerWrote()
    {
        var run = RunningWithGoneRunner("stalekill001");
        Store.Save(run);
        var seen = Store.LoadLive();   // what the sweep read while the run was running
        Assert.Equal(RunState.Running, Assert.Single(seen).State);

        // the kill and the runner's end, between the sweep's read and its look at the runner
        Store.RequestKill(run.Id, "killed via tman kill");
        var final = Copy(run);
        final.EndOnKillRequest("killed via tman kill");
        Store.Save(final);
        // the runner's last save before it exits (Containers.AfterRun marks its containers dealt with): that one
        // archives the record, and the kill request goes with it
        final.ContainersSwept = true;
        Store.Save(final);
        Assert.Null(Store.ReadKillRequest(run.Id));

        Reaper.ReapOrphans(seen, quiet: true);

        var after = Store.Load(run.Id)!;
        Assert.True(after.KillRequested, $"the outcome was rewritten as: {after.State} ({after.KillReason})");
        Assert.Equal(Runner.ExitStoppedByTman, Runner.ExitCodeFor(after));
    }

    /// <summary>
    /// Two sweeps that read the same orphan: the first ends it from its kill request (exit 75) and archives it,
    /// which deletes the request; the second, judging its own copy, found no request and wrote exit 130.
    /// </summary>
    [UnixFact("identifies runners through /proc and ps")]
    public void TwoSweepsOfOneOrphan_EndItOnce()
    {
        var run = RunningWithGoneRunner("orphankill01");
        Store.Save(run);
        Store.RequestKill(run.Id, "killed via tman kill");
        var second = Store.LoadLive();

        Reaper.ReapOrphans(quiet: true);
        // the same sweep goes on to its containers (Containers.Sweep), whose mark archives the ended record and
        // with it the kill request
        var ended = Store.Load(run.Id)!;
        Assert.True(ended.KillRequested);
        ended.ContainersSwept = true;
        Store.Save(ended);
        Assert.Null(Store.ReadKillRequest(run.Id));

        Reaper.ReapOrphans(second, quiet: true);

        var after = Store.Load(run.Id)!;
        Assert.True(after.KillRequested, $"the outcome was rewritten as: {after.State} ({after.KillReason})");
        Assert.Equal(Runner.ExitStoppedByTman, Runner.ExitCodeFor(after));
    }

    /// <summary>
    /// `tman kill` read a run as live, and its child exited 0 before the kill reached it: the runner recorded the
    /// success and exited. The kill found the runner gone and wrote "killed" over the success from its copy.
    /// </summary>
    [UnixFact("identifies runners through /proc and ps")]
    public void AKillsStaleCopy_NeverReplacesARunThatEndedOnItsOwn()
    {
        var run = RunningWithGoneRunner("stalesucc001");
        Store.Save(run);
        var seen = Copy(run);

        var done = Copy(run);
        done.State = RunState.Exited;
        done.ExitCode = 0;
        Store.Save(done);

        Assert.True(Reaper.KillRun(seen, "killed via tman kill"));

        var after = Store.Load(run.Id)!;
        Assert.Equal(RunState.Exited, after.State);
        Assert.Equal(0, Runner.ExitCodeFor(after));
    }

    /// <summary>
    /// The arbiter read the line, and the waiter it is about to admit left it meanwhile — killed, its
    /// queue-timeout, its caller gone — writing its end without the gate, which the pass held. The pass then
    /// saved its copy as admitted: a finished run back in the store as queued and admitted, booking the queue for
    /// a runner that had exited, until a sweep ended it again with its kill request gone (exit 130, not 75).
    /// The host-load read is the pass's own seam between reading the store and writing the admission.
    /// </summary>
    [UnixFact("identifies runners through /proc and ps")]
    public void APass_DoesNotAdmitAWaiterThatLeftTheLine_AfterItReadTheStore()
    {
        _home.WriteFile("tman.kdl", "queue \"q\" {\n    cores 4\n    mem 4g\n}\n");
        var me = ProcUtil.OwnStart();
        var waiter = new RunRecord
        {
            Id = "leaving00001", Command = "/bin/sh", Args = [], State = RunState.Queued, Group = "wait@" + _home.Path,
            Queue = "q", AdmittedCores = 1, AdmittedMemMb = 512, Arbitrated = true,
            QueuedUtc = DateTime.UtcNow, StartedUtc = DateTime.UtcNow, HeartbeatUtc = DateTime.UtcNow, Cwd = "/tmp",
            RunnerPid = Environment.ProcessId, RunnerStartUtc = me.Utc, RunnerStartTicks = me.Ticks,
        };
        Store.Save(waiter);

        var left = false;
        Admission.MeasureHost = () =>
        {
            if (left) return null;
            left = true;
            // the waiter's own end, as Arbiter.SaveOwn writes it when the gate stays held
            var own = Copy(waiter);
            own.EndOnKillRequest("killed via tman kill");
            Store.Save(own);
            return null;
        };

        Assert.Equal(Arbiter.Outcome.Done, Arbiter.Pass("q", null, TimeSpan.FromSeconds(2)));

        Assert.True(left, "the pass never read the host's load, so nothing came between its read and its write");
        var after = Store.Load(waiter.Id)!;
        Assert.True(after.IsFinished, $"a finished waiter is back as {after.State}, admitted {after.AdmittedUtc}");
        Assert.True(after.KillRequested);
    }
}
