using Tman;
using Xunit;

namespace Tman.Tests;

[Collection("cwd")]
public class ReaperTests : IDisposable
{
    readonly TempDir _home = new();
    readonly string? _prevHome = Environment.GetEnvironmentVariable("TMAN_HOME");

    public ReaperTests() => Environment.SetEnvironmentVariable("TMAN_HOME", _home.Path);

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("TMAN_HOME", _prevHome);
        _home.Dispose();
    }

    static RunRecord Finished(string id, TimeSpan age) => new()
    {
        Id = id,
        Command = "/bin/echo",
        Args = Array.Empty<string>(),
        State = RunState.Exited,
        StartedUtc = DateTime.UtcNow - age,
        HeartbeatUtc = DateTime.UtcNow - age,
    };

    [Fact]
    public void Sweep_PrunesExpiredRecords_WithoutAnExplicitClean()
    {
        Store.Save(Finished("expired00001", TimeSpan.FromHours(48)));
        Store.Save(Finished("recent000001", TimeSpan.FromMinutes(5)));

        var swept = Reaper.Sweep(TimeSpan.FromHours(24), quiet: true);

        Assert.Empty(swept.Reaped);
        Assert.Equal(1, swept.Pruned);
        Assert.Null(Store.Load("expired00001"));
        Assert.NotNull(Store.Load("recent000001"));
    }

    /// <summary>
    /// The lock sweep removes a lock only when nobody holds it, nobody has claimed it within the
    /// retention, and no live run is named by it. Every lock here is aged past the retention, so
    /// each survivor is spared for the reason it names rather than for being fresh.
    /// </summary>
    [UnixFact("the lock sweep runs on Linux and macOS; Windows leaves its lock files in place")]
    public void Prune_RemovesAbandonedLockFiles_AndSparesHeldFreshAndLiveOnes()
    {
        Store.EnsureDirs();
        var ancient = DateTime.UtcNow - TimeSpan.FromHours(48);
        string Abandoned(string path, DateTime? at = null)
        {
            File.WriteAllText(path, $"2147483646 {DateTime.UtcNow:O}\n");
            File.SetLastWriteTimeUtc(path, at ?? ancient);
            return path;
        }

        var gone = Abandoned(Store.LockPathFor("gone@/repo"));
        var goneSlot = Abandoned(Store.SlotPathFor("gone@/repo", 1));
        var goneGate = Abandoned(Store.GatePathFor(Admission.QueueKey("gone")));
        var held = Abandoned(Store.LockPathFor("busy@/repo"));
        var fresh = Abandoned(Store.LockPathFor("recent@/repo"), DateTime.UtcNow);
        var liveName = Abandoned(Store.LockPathFor("waiting@/repo"));
        var liveSlot = Abandoned(Store.SlotPathFor("waiting@/repo", 0));
        var liveGate = Abandoned(Store.GatePathFor(Admission.QueueKey("busyq")));
        Store.Save(new RunRecord
        {
            Id = "waitingrun01",
            Command = "/bin/echo",
            Args = [],
            State = RunState.Queued,
            Group = "waiting@/repo",
            Queue = "busyq",
            StartedUtc = ancient,
            HeartbeatUtc = DateTime.UtcNow,
        });
        // opening does not touch mtime: the lock stays held, and stays older than the cutoff
        using var holder = new FileStream(held, FileMode.Open, FileAccess.Write, FileShare.None);

        var pruned = Store.Prune(TimeSpan.FromHours(24));

        Assert.Equal(3, pruned);
        Assert.False(File.Exists(gone));
        Assert.False(File.Exists(goneSlot));
        Assert.False(File.Exists(goneGate));
        foreach (var kept in new[] { held, fresh, liveName, liveSlot, liveGate })
            Assert.True(File.Exists(kept), $"{Path.GetFileName(kept)} was removed");
        // the guard every claim shares is never a candidate
        Assert.True(File.Exists(Path.Combine(_home.Path, "runs", LockSweep.GuardName)));

        // a name the sweep removed is created afresh by the next claim
        var reclaimed = Store.TryAcquireNameLock("gone@/repo");
        Assert.NotNull(reclaimed);
        Store.ReleaseLock(reclaimed);
        Assert.True(File.Exists(gone));
    }

    /// <summary>
    /// A sweep that finds another tman mid-claim removes nothing that round rather than waiting
    /// for it: the claim holds the guard shared, and the sweep never blocks on it.
    /// </summary>
    [UnixFact("the lock sweep runs on Linux and macOS; Windows leaves its lock files in place")]
    public void PruneLocks_SkipsItsRound_WhileAClaimHoldsTheGuard()
    {
        Store.EnsureDirs();
        var gone = Store.LockPathFor("gone@/repo");
        File.WriteAllText(gone, "2147483646\n");
        File.SetLastWriteTimeUtc(gone, DateTime.UtcNow - TimeSpan.FromHours(48));

        using (LockSweep.Share(Path.Combine(_home.Path, "runs", LockSweep.GuardName)))
            Assert.Equal(0, Store.PruneLocks(TimeSpan.FromHours(24)));
        Assert.True(File.Exists(gone));

        Assert.Equal(1, Store.PruneLocks(TimeSpan.FromHours(24)));
        Assert.False(File.Exists(gone));
    }

    /// <summary>
    /// Windows has no lock sweep: a delete pending there refuses the next claim's open as access
    /// denied, which a claim would report as a store fault. Its lock files stay where they are.
    /// </summary>
    [WindowsFact("the lock sweep's Windows behaviour is to do nothing")]
    public void Sweep_LeavesEveryLockFileWhereItIs_OnWindows()
    {
        Store.EnsureDirs();
        var abandoned = Store.LockPathFor("gone@/repo");
        File.WriteAllText(abandoned, $"2147483646 {DateTime.UtcNow:O}\n");
        File.SetLastWriteTimeUtc(abandoned, DateTime.UtcNow - TimeSpan.FromHours(48));

        Reaper.Sweep(TimeSpan.FromHours(24), quiet: true);

        Assert.True(File.Exists(abandoned));
        var claimed = Store.TryAcquireNameLock("gone@/repo");
        Assert.NotNull(claimed);
        Store.ReleaseLock(claimed);
    }

    [Fact]
    public void ReapOrphans_RecordsADeadChildAsKilled_NotAsAZeroExit()
    {
        // A Running record whose child is gone but whose runner never wrote the outcome. Nobody
        // saw that child's exit status, so the record may not read as a finished run: Exited with
        // no code is what the digest and `tman show` print as a pass. The Runner names this case
        // "child exit status unknown"; the Reaper must say the same thing.
        var r = DeadChildOfADeadRunner("deadchild001");
        Store.Save(r);

        var reaped = Reaper.ReapOrphans(quiet: true);

        Assert.Empty(reaped);
        var saved = Store.Load("deadchild001")!;
        Assert.Equal(RunState.Killed, saved.State);
        Assert.Equal(Runner.ExitStatusUnknownReason, saved.KillReason);
        Assert.Null(saved.ExitCode);
    }

    /// <summary>A Running record whose child and runner are both gone: no one is left to finish it.</summary>
    RunRecord DeadChildOfADeadRunner(string id)
    {
        var r = Finished(id, TimeSpan.FromMinutes(1));
        r.State = RunState.Running;
        r.Pid = 2147483646;
        r.ChildStartUtc = DateTime.UtcNow;
        r.RunnerPid = 2147483645;
        r.RunnerStartUtc = DateTime.UtcNow;
        return r;
    }

    [Fact]
    public void ReapOrphans_ADeadChildSomeoneKilled_IsRecordedWithTheirReason()
    {
        // `tman kill` leaves its reason before it kills; if the runner died before writing the
        // outcome, the sweep that finishes the record says what actually happened
        Store.Save(DeadChildOfADeadRunner("killedchild1"));
        Store.RequestKill("killedchild1", "killed via tman kill");

        Reaper.ReapOrphans(quiet: true);

        Assert.Equal("killed via tman kill", Store.Load("killedchild1")!.KillReason);
    }

    [Fact]
    public void ReapOrphans_LeavesALiveRunnersRecordToItsRunner()
    {
        // the runner saves the copy it holds every tick; an outcome written beside it here is
        // overwritten by that save, which is how a killed run came to read as exited
        var r = DeadChildOfADeadRunner("liverunner01");
        r.RunnerPid = Environment.ProcessId;
        Store.Save(r);

        Reaper.ReapOrphans(quiet: true);

        Assert.Equal(RunState.Running, Store.Load("liverunner01")!.State);
    }

    [WindowsFact("only Windows refuses to open a process of the same user")]
    public void ReapOrphans_LeavesARunnerItMayNotOpen_InItsPlaceInTheQueue()
    {
        // bt-e2e runs elevated, and any `tman ls` beside it that is not took its waiting backend for dead: "runner died while queued", with
        // the runner alive four minutes later (beagle-ab2, 2026-12-22)
        using var elevated = ProcUtilTests.StartUnopenable();
        try
        {
            var r = DeadChildOfADeadRunner("elevatedrun1");
            r.State = RunState.Queued;
            r.Pid = 0;
            r.ChildStartUtc = null;
            r.QueuedUtc = DateTime.UtcNow;
            r.RunnerPid = elevated.Id;
            r.RunnerStartUtc = elevated.StartTime.ToUniversalTime();
            Store.Save(r);

            Reaper.ReapOrphans(quiet: true);
            Assert.Equal(RunState.Queued, Store.Load("elevatedrun1")!.State);
        }
        finally { elevated.Kill(); elevated.WaitForExit(10_000); }
        // and once it has really gone, the record ends
        Reaper.ReapOrphans(quiet: true);
        Assert.True(Store.Load("elevatedrun1")!.IsFinished);
    }

    [WindowsFact("only Windows refuses to open a process of the same user")]
    public void KillRun_OfARunItMayNotOpen_LeavesItToTheRunsOwnRunner()
    {
        using var elevated = ProcUtilTests.StartUnopenable();
        try
        {
            var r = DeadChildOfADeadRunner("elevatedrun2");
            r.Pid = elevated.Id;
            r.ChildStartUtc = elevated.StartTime.ToUniversalTime();
            r.RunnerPid = Environment.ProcessId;   // its runner lives, and reads the request
            Store.Save(r);
            Assert.True(Reaper.KillRun(r, "replaced by newer run"));
            Assert.Equal("replaced by newer run", Store.ReadKillRequest(r.Id));
            // with no runner left to ask, nothing ends it, and that is said
            r.RunnerPid = 2147483645;
            Store.Save(r);
            Assert.False(Reaper.KillRun(r, "killed via tman kill"));
        }
        finally { elevated.Kill(); elevated.WaitForExit(10_000); }
    }

    /// <summary>
    /// Linux derives a process's wall-clock start from boot time, recomputed on every read, so an
    /// NTP step or a WSL clock resync after sleep moves it. A run recorded before such a step is the
    /// same process afterwards, and must still be live — not reaped as an orphan whose pid was reused.
    /// </summary>
    [LinuxFact("the recomputed wall-clock start and /proc starttime ticks are Linux's")]
    public void LiveRuns_ARunWhoseStartMovedWithTheWallClock_IsStillLive()
    {
        using var child = System.Diagnostics.Process.Start("sleep", "30")
            ?? throw new IOException("could not start sleep");
        try
        {
            var r = Finished("clockstep001", TimeSpan.FromMinutes(1));
            r.State = RunState.Running;
            r.Pid = child.Id;
            r.RunnerPid = Environment.ProcessId;
            // recorded before the clock stepped 10s back: today's re-read is 10s off the record
            r.ChildStartUtc = child.StartTime.ToUniversalTime() + TimeSpan.FromSeconds(10);
            r.ChildStartTicks = StartTicksOf(child.Id);
            Store.Save(r);

            Assert.Contains(Reaper.LiveRuns(), live => live.Id == r.Id);
        }
        finally
        {
            child.Kill();
            child.WaitForExit();
        }
    }

    /// <summary>Field 22 of /proc/&lt;pid&gt;/stat: start time in clock ticks after boot, which no clock step moves.</summary>
    static long StartTicksOf(int pid)
    {
        var stat = File.ReadAllText($"/proc/{pid}/stat");
        var afterComm = stat[(stat.LastIndexOf(')') + 2)..].Split(' ');
        return long.Parse(afterComm[19]);
    }

    [Fact]
    public void Resolve_FindsFinishedRunsByName()
    {
        var r = Finished("aaaabbbbcccc", TimeSpan.FromMinutes(1));
        r.Name = "build";
        Store.Save(r);

        // FindLiveByNameOrId only sees running work; detail is usually wanted after a failure
        Assert.Null(Reaper.FindLiveByNameOrId("build"));
        Assert.Equal("aaaabbbbcccc", Reaper.Resolve("build")?.Id);
        Assert.Equal("aaaabbbbcccc", Reaper.Resolve("aaaa")?.Id);
        Assert.Null(Reaper.Resolve("nosuchrun"));
    }

    [Fact]
    public void Resolve_PrefersTheMostRecentRunOfAReusedName()
    {
        var older = Finished("older0000001", TimeSpan.FromHours(2));
        older.Name = "test";
        var newer = Finished("newer0000001", TimeSpan.FromMinutes(2));
        newer.Name = "test";
        Store.Save(older);
        Store.Save(newer);

        Assert.Equal("newer0000001", Reaper.Resolve("test")?.Id);
    }
}
