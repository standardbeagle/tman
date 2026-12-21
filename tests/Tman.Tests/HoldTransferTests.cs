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
}
