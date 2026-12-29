using System.Diagnostics;
using System.Text.Json;
using Tman;
using Xunit;

namespace Tman.Tests;

/// <summary>
/// `tman hold transfer`, driven through the built tman as a supervisor would: a `--wait` hold moves
/// from one owner to another without its booking ever leaving the queue. The point is the waiter
/// behind it: a release-and-rebook let that waiter take the slot, a transfer must not. Every owner is
/// a real process this test starts and kills.
/// </summary>
[Trait("Tier", "long")]
public class HoldTransferTests : IDisposable
{
    readonly TempDir _home = new();
    readonly TempDir _cwd = new();
    readonly List<Process> _owners = [];

    public HoldTransferTests()
    {
        _home.WriteFile("tman.kdl", """
            queue "agents" {
                slots 1
                queue-timeout "2m"
            }
            """);
    }

    public void Dispose()
    {
        foreach (var p in _owners)
        {
            try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            p.Dispose();
        }
        _home.Dispose();
        _cwd.Dispose();
    }

    Process Owner()
    {
        var psi = OperatingSystem.IsWindows()
            ? new ProcessStartInfo("ping", "-n 600 127.0.0.1")
            : new ProcessStartInfo("sleep", "600");
        psi.RedirectStandardOutput = true;
        psi.UseShellExecute = false;
        var p = Process.Start(psi)!;
        _owners.Add(p);
        return p;
    }

    static async Task Kill(Process p)
    {
        p.Kill(entireProcessTree: true);
        await p.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
    }

    Task<TmanProcess.Result> Tman(params string[] args) => TmanProcess.Run(_home.Path, _cwd.Path, null, args);

    static JsonElement Parse(string line) => JsonDocument.Parse(line).RootElement.Clone();

    async Task<JsonElement> Run(string id)
    {
        var list = await Tman("list", "--all", "--json");
        Assert.True(list.Exit == 0, list.Err);
        return Parse(list.Out).GetProperty("runs").EnumerateArray().Single(r => r.GetProperty("id").GetString() == id);
    }

    async Task<string> HoldFor(Process owner, params string[] extra)
    {
        var held = await Tman(["hold", "--queue", "agents", "--pid", owner.Id.ToString(), "--wait", "--label", "kind=agent", .. extra]);
        Assert.True(held.Exit == 0, held.Err);
        return held.Out.Trim();
    }

    [Fact]
    public async Task ATransferredHold_OutlivesItsOldOwner_AndEndsWithItsNewOne()
    {
        var donor = Owner();
        var adopter = Owner();
        var id = await HoldFor(donor);
        var admittedAt = (await Run(id)).GetProperty("admittedAt").GetString();

        var moved = await Tman("hold", "transfer", id, "--from", donor.Id.ToString(), "--to", adopter.Id.ToString());
        Assert.True(moved.Exit == 0, moved.Err);
        Assert.Contains($"now held for pid {adopter.Id}", moved.Out);

        // asked again, by either side, it is already there: success, nothing changes
        var again = await Tman("hold", "transfer", id, "--from", donor.Id.ToString(), "--to", adopter.Id.ToString());
        Assert.True(again.Exit == 0, again.Err);
        Assert.Contains("already held", again.Out);

        var run = await Run(id);
        Assert.Equal("running", run.GetProperty("state").GetString());
        Assert.Equal(adopter.Id, run.GetProperty("owner").GetProperty("pid").GetInt32());
        Assert.Equal(donor.Id, run.GetProperty("owner").GetProperty("transferredFrom").GetInt32());
        // the booking itself is untouched: same admission, same slot, same labels
        Assert.Equal(admittedAt, run.GetProperty("admittedAt").GetString());
        Assert.Equal(1, run.GetProperty("admittedSlots").GetInt32());
        Assert.Equal("agent", run.GetProperty("labels").GetProperty("kind").GetString());

        // the donor exits: every tman command sweeps, and the sweep must not give the booking back
        await Kill(donor);
        run = await Run(id);
        Assert.Equal("running", run.GetProperty("state").GetString());

        await Kill(adopter);
        run = await Run(id);
        Assert.Equal("exited", run.GetProperty("state").GetString());
        Assert.Contains($"owner pid {adopter.Id} exited", run.GetProperty("killReason").GetString());
    }

    [Fact]
    public async Task AWaiterBehindTheHold_IsNeverAdmitted_AcrossTheTransfer()
    {
        var donor = Owner();
        var adopter = Owner();
        var id = await HoldFor(donor);

        // another agent waits for the one slot
        var other = Owner();
        var waiter = Tman("hold", "--queue", "agents", "--pid", other.Id.ToString(), "--wait", "--queue-timeout", "6s");

        Assert.Equal(0, (await Tman("hold", "transfer", id, "--to", adopter.Id.ToString())).Exit);
        await Kill(donor);

        // the waiter wakes on every queue event and retries; it must time out, not take the slot
        var waited = await waiter;
        Assert.Equal(Runner.ExitStoppedByTman, waited.Exit);
        var q = Parse((await Tman("queue", "agents", "--json")).Out).GetProperty("queues")[0];
        var admitted = Assert.Single(q.GetProperty("admitted").EnumerateArray());
        Assert.Equal(id, admitted.GetProperty("id").GetString());
        Assert.Equal(adopter.Id, admitted.GetProperty("owner").GetProperty("pid").GetInt32());
    }

    [Fact]
    public async Task FromAlone_MovesEveryHoldThatPidOwns_NarrowedByLabel()
    {
        _home.WriteFile("tman.kdl", """
            queue "agents" {
                slots 4
            }
            """);
        var donor = Owner();
        var adopter = Owner();
        var a = await HoldFor(donor);
        var b = await HoldFor(donor);
        var other = await Tman("hold", "--queue", "agents", "--pid", donor.Id.ToString(), "--wait", "--label", "kind=build");
        Assert.Equal(0, other.Exit);
        var c = other.Out.Trim();

        var moved = await Tman("hold", "transfer", "--from", donor.Id.ToString(), "--to", adopter.Id.ToString(), "--label", "kind=agent");
        Assert.True(moved.Exit == 0, moved.Err);
        Assert.Equal(adopter.Id, (await Run(a)).GetProperty("owner").GetProperty("pid").GetInt32());
        Assert.Equal(adopter.Id, (await Run(b)).GetProperty("owner").GetProperty("pid").GetInt32());
        Assert.Equal(donor.Id, (await Run(c)).GetProperty("owner").GetProperty("pid").GetInt32());
    }

    [Fact]
    public async Task ATransferFromTheWrongOwner_ToAGoneProcess_OrOfARun_IsRefused()
    {
        var donor = Owner();
        var adopter = Owner();
        var stranger = Owner();
        var id = await HoldFor(donor);

        var wrong = await Tman("hold", "transfer", id, "--from", stranger.Id.ToString(), "--to", adopter.Id.ToString());
        Assert.Equal(1, wrong.Exit);
        Assert.Contains($"held for pid {donor.Id}, not pid {stranger.Id}", wrong.Err);
        Assert.Equal(donor.Id, (await Run(id)).GetProperty("owner").GetProperty("pid").GetInt32());

        var gone = Owner();
        var gonePid = gone.Id;
        await Kill(gone);
        var toGone = await Tman("hold", "transfer", id, "--to", gonePid.ToString());
        Assert.Equal(1, toGone.Exit);
        Assert.Equal(donor.Id, (await Run(id)).GetProperty("owner").GetProperty("pid").GetInt32());

        var unknown = await Tman("hold", "transfer", "nosuchhold00", "--to", adopter.Id.ToString());
        Assert.Equal(1, unknown.Exit);
        Assert.Contains("no live hold", unknown.Err);

        var usage = await Tman("hold", "transfer", id);
        Assert.NotEqual(0, usage.Exit);
    }

    [Fact]
    public async Task AnEndedHold_CannotBeTransferred()
    {
        var donor = Owner();
        var adopter = Owner();
        var id = await HoldFor(donor);
        Assert.Equal(0, (await Tman("release", id)).Exit);
        var r = await Tman("hold", "transfer", id, "--to", adopter.Id.ToString());
        Assert.Equal(1, r.Exit);
        Assert.Equal("exited", (await Run(id)).GetProperty("state").GetString());
    }

    // A nested run books nothing because its hold pays for it: a release under it would leave work running that nothing books
    // (design §8 I1a). The release is refused while the work runs, and goes through once it has ended.
    [Fact]
    public async Task AHoldWithNestedWorkRunning_IsNotReleased_UntilTheWorkEnds()
    {
        var owner = Owner();
        var id = await HoldFor(owner);
        var worker = Owner();
        var start = ProcUtil.StartStamp(worker);
        var work = new RunRecord
        {
            Id = RunRecord.NewId(), Command = "/bin/sh", Args = [], State = RunState.Running, ParentId = id, Cwd = "/tmp",
            StartedUtc = DateTime.UtcNow, HeartbeatUtc = DateTime.UtcNow,
            Pid = worker.Id, ChildStartUtc = start.Utc, ChildStartTicks = start.Ticks,
            RunnerPid = worker.Id, RunnerStartUtc = start.Utc, RunnerStartTicks = start.Ticks,
        };
        var runs = Path.Combine(_home.Path, "runs");
        File.WriteAllText(Path.Combine(runs, work.Id + ".json"), JsonSerializer.Serialize(work, RunRecordJsonContext.Default.RunRecord));

        var refused = await Tman("release", id);
        Assert.Equal(1, refused.Exit);
        Assert.Contains(work.Id, refused.Err);
        Assert.Equal("running", (await Run(id)).GetProperty("state").GetString());

        await Kill(worker);
        Assert.Equal(0, (await Tman("release", id)).Exit);
        Assert.Equal("exited", (await Run(id)).GetProperty("state").GetString());
    }

    RunRecord WorkUnder(string holdId, Process worker, string? parentId = null, string? outerId = null)
    {
        var start = ProcUtil.StartStamp(worker);
        return new RunRecord
        {
            Id = RunRecord.NewId(), Command = "/bin/sh", Args = [], State = RunState.Running, ParentId = parentId ?? holdId, OuterId = outerId,
            Cwd = "/tmp", StartedUtc = DateTime.UtcNow, HeartbeatUtc = DateTime.UtcNow,
            Pid = worker.Id, ChildStartUtc = start.Utc, ChildStartTicks = start.Ticks,
            RunnerPid = worker.Id, RunnerStartUtc = start.Utc, RunnerStartTicks = start.Ticks,
        };
    }

    static void Write(string runs, RunRecord r) =>
        File.WriteAllText(Path.Combine(runs, r.Id + ".json"), JsonSerializer.Serialize(r, RunRecordJsonContext.Default.RunRecord));

    // review of #97 (4): a run that decided to nest under the hold had not saved its record yet (an unqueued run saves once its
    // command starts), so the release saw nothing under the hold. Its starting mark names the hold, and the release reads it
    [Fact]
    public async Task AHoldWithNestedWorkStillStarting_IsNotReleased()
    {
        var id = await HoldFor(Owner());
        var worker = Owner();
        var start = ProcUtil.StartStamp(worker);
        var child = RunRecord.NewId();
        File.WriteAllText(Path.Combine(_home.Path, "runs", child + ".starting"),
            $"pid={worker.Id}\nstart={start.Utc.Ticks}\nticks={start.Ticks}\nparent={id}\nouter=\n");

        var refused = await Tman("release", id);
        Assert.Equal(1, refused.Exit);
        Assert.Contains(child, refused.Err);
        Assert.Equal("running", (await Run(id)).GetProperty("state").GetString());

        // the runner that wrote it dies before it could save: its mark holds nothing, and the release goes through
        await Kill(worker);
        Assert.Equal(0, (await Tman("release", id)).Exit);
    }

    // review of #97 (4): the release asked State != Queued, but admission stamps AdmittedUtc before the state moves: an admitted
    // hold read as one still in line, and was released under its work
    [Fact]
    public async Task AnAdmittedHoldNotYetSavedRunning_WithWorkUnderIt_IsNotReleased()
    {
        var id = await HoldFor(Owner());
        var runs = Path.Combine(_home.Path, "runs");
        var hold = JsonSerializer.Deserialize(File.ReadAllText(Path.Combine(runs, id + ".json")), RunRecordJsonContext.Default.RunRecord)!;
        Assert.NotNull(hold.AdmittedUtc);
        hold.State = RunState.Queued;
        Write(runs, hold);
        var work = WorkUnder(id, Owner());
        Write(runs, work);

        var refused = await Tman("release", id);
        Assert.Equal(1, refused.Exit);
        Assert.Contains(work.Id, refused.Err);
    }

    // review of #97 (4): a refusal had no way through for a user who means it: --force releases, and names what it leaves unbooked
    [Fact]
    public async Task Force_ReleasesAHoldWithWorkUnderIt_AndNamesTheWorkLeftUnbooked()
    {
        var id = await HoldFor(Owner());
        var work = WorkUnder(id, Owner());
        Write(Path.Combine(_home.Path, "runs"), work);

        var forced = await Tman("release", "--force", id);
        Assert.True(forced.Exit == 0, forced.Err);
        Assert.Contains(work.Id, forced.Err);
        Assert.Contains("nothing books them", forced.Err);
        Assert.Equal("exited", (await Run(id)).GetProperty("state").GetString());
    }

    // review of #97 (4): a step on the physical-host peer nests under `peer:<hold>`, and its record is in the peer's store, which the
    // release never read; nor may it release when that store cannot be read
    [Fact]
    public async Task AHoldWithWorkOnThePeer_IsNotReleased_NorWhenThePeerCannotBeRead()
    {
        using var peer = new TempDir();
        var peerRuns = Path.Combine(peer.Path, "runs");
        Directory.CreateDirectory(peerRuns);
        _home.WriteFile("tman.kdl", $$"""
            queue "agents" {
                slots 1
                queue-timeout "2m"
            }
            physical-host "box" {
                cores 64
                mem "64g"
                peer "{{peer.Path.Replace("\\", "/")}}"
            }
            """);
        var id = await HoldFor(Owner());
        var step = WorkUnder(id, Owner(), parentId: "peer:" + id);
        Write(peerRuns, step);

        var refused = await Tman("release", id);
        Assert.Equal(1, refused.Exit);
        Assert.Contains("peer:" + step.Id, refused.Err);

        // the store itself gone (a stopped VM's mount): its work cannot be shown absent, and --force is named as the way through
        File.Delete(Path.Combine(peerRuns, step.Id + ".json"));
        Directory.Delete(peerRuns);
        Directory.Delete(peer.Path);
        var unread = await Tman("release", id);
        Assert.Equal(1, unread.Exit);
        Assert.Contains("peer", unread.Err);
        Assert.Contains("--force", unread.Err);
        Assert.Equal("running", (await Run(id)).GetProperty("state").GetString());

        Directory.CreateDirectory(peerRuns);
        Assert.Equal(0, (await Tman("release", id)).Exit);
    }

    // review of #97 (5): a configured peer where no tman has run yet has no runs directory, and that blocked every release for good
    [Fact]
    public async Task APeerStoreWithNoRunsDirectory_HasNoWork_AndTheHoldIsReleased()
    {
        using var peer = new TempDir();
        _home.WriteFile("tman.kdl", $$"""
            queue "agents" {
                slots 1
                queue-timeout "2m"
            }
            physical-host "box" {
                cores 64
                mem "64g"
                peer "{{peer.Path.Replace("\\", "/")}}"
            }
            """);
        var id = await HoldFor(Owner());
        var released = await Tman("release", id);
        Assert.True(released.Exit == 0, released.Err);
        Assert.Equal("exited", (await Run(id)).GetProperty("state").GetString());
    }
}

/// <summary>
/// The sweep and a transfer, interleaved in-process: a sweep that read a hold before it was handed
/// on must not end it on the old owner's exit.
/// </summary>
[Collection("cwd")]
public class HoldTransferSweepTests : IDisposable
{
    readonly TempDir _home = new();
    readonly string? _prevHome = Environment.GetEnvironmentVariable("TMAN_HOME");

    public HoldTransferSweepTests() => Environment.SetEnvironmentVariable("TMAN_HOME", _home.Path);

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("TMAN_HOME", _prevHome);
        _home.Dispose();
    }

    static RunRecord DetachedHold(string id, int ownerPid, (DateTime Utc, long? Ticks) start) => new()
    {
        Id = id,
        Name = "hold",
        Command = "hold",
        Args = [$"--pid={ownerPid}"],
        State = RunState.Running,
        Hold = true,
        Detached = true,
        Queue = "agents",
        AdmittedUtc = DateTime.UtcNow,
        AdmittedSlots = 1,
        OwnerPid = ownerPid,
        OwnerStartUtc = start.Utc,
        OwnerStartTicks = start.Ticks,
        RunnerPid = ownerPid,
        RunnerStartUtc = start.Utc,
        RunnerStartTicks = start.Ticks,
        StartedUtc = DateTime.UtcNow,
        HeartbeatUtc = DateTime.UtcNow,
    };

    [Fact]
    public void ASweepThatReadTheHoldBeforeItsTransfer_DoesNotEndIt()
    {
        // an owner that is gone: a pid with a start no process has
        var deadStart = (DateTime.UnixEpoch, (long?)1);
        var gonePid = 2_000_000_000;
        Store.Save(DetachedHold("transfer0001", gonePid, deadStart));
        var stale = Store.Load("transfer0001")!;

        // handed to this live process after the sweep read it
        var self = ProcUtil.OwnStart();
        var (outcome, _) = HoldTransfer.Transfer("transfer0001", gonePid, Environment.ProcessId, self);
        Assert.Equal(HoldTransfer.Outcome.Moved, outcome);

        Assert.False(Reaper.EndIfOwnerGone(stale));
        var now = Store.Load("transfer0001")!;
        Assert.Equal(RunState.Running, now.State);
        Assert.Equal(Environment.ProcessId, now.OwnerPid);
        Assert.Equal(gonePid, now.TransferredFromPid);
    }

    [Fact]
    public void AHoldWhoseOwnerIsGone_IsStillEndedByTheSweep()
    {
        var gonePid = 2_000_000_000;
        Store.Save(DetachedHold("transfer0002", gonePid, (DateTime.UnixEpoch, 1)));
        Reaper.ReapOrphans(quiet: true);
        var r = Store.Load("transfer0002")!;
        Assert.Equal(RunState.Exited, r.State);
        Assert.Contains($"owner pid {gonePid} exited", r.KillReason);
    }

    [Fact]
    public void AHoldEndedFirst_IsNotTransferred()
    {
        var gonePid = 2_000_000_000;
        Store.Save(DetachedHold("transfer0003", gonePid, (DateTime.UnixEpoch, 1)));
        Reaper.ReapOrphans(quiet: true);
        var (outcome, _) = HoldTransfer.Transfer("transfer0003", gonePid, Environment.ProcessId, ProcUtil.OwnStart());
        Assert.Equal(HoldTransfer.Outcome.NotFound, outcome);
    }

    /// <summary>
    /// `tman kill` (and `tman release`) read the hold, and a transfer handed it on before they ended it: the end was
    /// saved from the copy, so the record said the hold had been the old owner's to the last.
    /// </summary>
    [Fact]
    public void AKillThatReadTheHoldBeforeItsTransfer_EndsItAsTheNewOwners()
    {
        var self = ProcUtil.OwnStart();
        Store.Save(DetachedHold("transfer0004", 2_000_000_000, (DateTime.UnixEpoch, 1)));
        var seen = Store.Load("transfer0004")!;
        Assert.Equal(HoldTransfer.Outcome.Moved, HoldTransfer.Transfer("transfer0004", null, Environment.ProcessId, self).Outcome);

        Assert.True(Reaper.KillRun(seen, "killed via tman kill"));

        var now = Store.Load("transfer0004")!;
        Assert.True(now.IsFinished);
        Assert.True(now.KillRequested);
        Assert.Equal(Environment.ProcessId, now.OwnerPid);
        Assert.Equal(2_000_000_000, now.TransferredFromPid);
    }

    /// <summary>
    /// A transfer holds the owner lock from its read of the hold to its write. An end written in between was replaced by
    /// that write, and the hold was booked again. The test holds the lock as the transfer does, and waits for nothing.
    /// </summary>
    [Fact]
    public void AKill_EndsNothingWhileATransferHoldsTheHold_AndSaysSo()
    {
        var self = ProcUtil.OwnStart();
        Store.Save(DetachedHold("transfer0005", Environment.ProcessId, self));
        var seen = Store.Load("transfer0005")!;
        var wait = HoldTransfer.LockWait;
        HoldTransfer.LockWait = TimeSpan.Zero;
        try
        {
            using (HoldTransfer.ClaimOwnerLock(TimeSpan.FromSeconds(5)) ?? throw new InvalidOperationException("the lock is held"))
            {
                Assert.False(Reaper.KillRun(seen, "killed via tman kill"));
                Assert.Equal(RunState.Running, Store.Load("transfer0005")!.State);
            }
            Assert.True(Reaper.KillRun(seen, "killed via tman kill"));
            Assert.True(Store.Load("transfer0005")!.IsFinished);
        }
        finally { HoldTransfer.LockWait = wait; }
    }

    /// <summary>The sweep ended the hold, its owner gone, after a kill had read it: the kill replaced that outcome with its own.</summary>
    [Fact]
    public void AKillThatReadTheHoldBeforeTheSweepEndedIt_LeavesThatOutcome()
    {
        var gonePid = 2_000_000_000;
        Store.Save(DetachedHold("transfer0006", gonePid, (DateTime.UnixEpoch, 1)));
        var seen = Store.Load("transfer0006")!;
        Reaper.ReapOrphans(quiet: true);

        Assert.True(Reaper.KillRun(seen, "killed via tman kill"));

        var now = Store.Load("transfer0006")!;
        Assert.Equal(RunState.Exited, now.State);
        Assert.False(now.KillRequested);
        Assert.Contains($"owner pid {gonePid} exited", now.KillReason);
    }

    /// <summary>A record that is there and cannot be read says nothing of whether the hold ended, so it is not reported as ended.</summary>
    [Fact]
    public void AKill_DoesNotTakeAHoldItCannotRead_ForOneThatEnded()
    {
        Store.Save(DetachedHold("transfer0007", Environment.ProcessId, ProcUtil.OwnStart()));
        var seen = Store.Load("transfer0007")!;
        var file = Path.Combine(_home.Path, "runs", "transfer0007.json");
        var whole = File.ReadAllText(file);
        File.WriteAllText(file, whole[..10]);

        Assert.False(Reaper.KillRun(seen, "killed via tman kill"));
        File.WriteAllText(file, whole);
        Assert.True(Reaper.KillRun(seen, "killed via tman kill"));
        Assert.True(Store.Load("transfer0007")!.IsFinished);
    }

    static RunRecord KeptHold(string id, System.Diagnostics.Process by)
    {
        var start = ProcUtil.StartStamp(by);
        var r = DetachedHold(id, by.Id, start);
        r.Detached = false;
        (r.Pid, r.ChildStartUtc, r.ChildStartTicks) = (by.Id, start.Utc, start.Ticks);
        return r;
    }

    /// <summary>A hold's process that does not answer the request (here it knows nothing of it) is killed, and the hold ends as asked.</summary>
    [UnixFact("sleep stands in for the hold's process")]
    public void AReleaseOfAKeptHoldThatDoesNotAnswer_KillsItsProcess_AndTheHoldReadsAsReleased()
    {
        using var stuck = System.Diagnostics.Process.Start("sleep", "600");
        var grace = Reaper.HoldGrace;
        Reaper.HoldGrace = TimeSpan.Zero;
        try
        {
            Store.Save(KeptHold("transfer0008", stuck));
            Assert.True(Reaper.EndHold(Store.Load("transfer0008")!, Program.ReleasedReason, _ => Assert.Fail("it is not detached")));
        }
        finally
        {
            Reaper.HoldGrace = grace;
            stuck.Kill();
        }

        Assert.True(stuck.WaitForExit(TimeSpan.FromSeconds(30)));
        var now = Store.Load("transfer0008")!;
        Assert.True(now.IsFinished);
        Assert.True(now.Released);
    }

    /// <summary>A record that cannot be read does not make a kept hold one that ended: its process is still there, and booked.</summary>
    [Fact]
    public void AReleaseOfAKeptHoldItCannotRead_DoesNotSayItEnded()
    {
        using var self = System.Diagnostics.Process.GetCurrentProcess();
        var hold = KeptHold("transfer0009", self);
        // a pid no process has: nothing of this is ever killed
        (hold.Pid, hold.RunnerPid) = (2_000_000_000, 2_000_000_000);
        Store.Save(hold);
        File.WriteAllText(Path.Combine(_home.Path, "runs", "transfer0009.json"), "{");

        Assert.False(Reaper.EndHold(hold, Program.ReleasedReason, _ => Assert.Fail("it was not read")));
    }
}
