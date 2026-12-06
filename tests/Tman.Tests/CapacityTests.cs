using System.Text.Json;
using Tman;
using Xunit;

namespace Tman.Tests;

/// <summary>
/// What a machine's queues may book once the user's reserve and the peer surface on the same
/// physical machine (a WSL distro and the Windows beside it) are taken off, and the config that
/// declares them. A machine that declares neither keeps every declared budget exactly.
/// </summary>
[Collection("cwd")]
public class CapacityTests : IDisposable
{
    readonly TempDir _home = new();
    readonly TempDir _peer = new();
    readonly string? _prevHome = Environment.GetEnvironmentVariable("TMAN_HOME");
    readonly TimeSpan _prevPeerTimeout = Capacity.PeerTimeout;

    public CapacityTests()
    {
        Environment.SetEnvironmentVariable("TMAN_HOME", _home.Path);
        // The production budget for reading the peer's store is 2s. These tests prove what a peer
        // that DOES answer contributes, and on a cold Windows CI runner the very first read of a temp
        // directory overran 2s (release v0.8.0's win-x64 build: "no answer within 2s"). The budget is
        // the mechanism for an unreachable peer, not what these tests measure.
        Capacity.PeerTimeout = TimeSpan.FromSeconds(30);
    }

    public void Dispose()
    {
        Capacity.PeerTimeout = _prevPeerTimeout;
        Environment.SetEnvironmentVariable("TMAN_HOME", _prevHome);
        _home.Dispose();
        _peer.Dispose();
    }

    static readonly NamedQueue Big = new("q", Cores: 1000, MemMb: 10_000_000, TimeSpan.FromHours(1), 1, 1024);

    [Fact]
    public void NoReserveNoPhysicalHost_LeavesTheDeclaredBudgetAlone()
    {
        var surface = Capacity.Compute(null, null);
        Assert.False(surface.Limits);
        Assert.Same(Big, Capacity.Effective(Big, surface));
        var u = new Admission.AdmissionCost(3, 4096);
        Assert.Equal(u, Capacity.BeyondReserve(u, surface));
    }

    [Fact]
    public void AReserve_ComesOffTheHost_AndTheUsersLoadEatsItFirst()
    {
        var surface = Capacity.Compute(new UserReserve(1, 512), null);
        var q = Capacity.Effective(Big, surface);
        Assert.Equal(Math.Max(0, Host.Cores - 1), q.Cores);
        Assert.Equal(Math.Max(0, Host.MemMb - 512), q.MemMb);
        // a small queue keeps its own smaller budget
        var small = Big with { Cores = 0.5, MemMb = 100 };
        Assert.Equal(0.5, Capacity.Effective(small, surface).Cores);
        Assert.Equal(new Admission.AdmissionCost(0, 0), Capacity.BeyondReserve(new Admission.AdmissionCost(0.6, 300), surface));
        Assert.Equal(new Admission.AdmissionCost(2, 488), Capacity.BeyondReserve(new Admission.AdmissionCost(3, 1000), surface));
    }

    [Fact]
    public void APeerThatCannotBeRead_GivesThisSurfaceItsShare_NeverAllOfIt()
    {
        var physical = new PhysicalHost("box", Host.Cores, Host.MemMb, Share: 0.25, Peer: Path.Combine(_peer.Path, "missing"));
        var surface = Capacity.Compute(new UserReserve(0, 0), physical);
        Assert.False(surface.Peer!.Reachable);
        Assert.Equal(Host.Cores * 0.25, surface.Cores!.Value, precision: 6);
        Assert.Equal((long)(Host.MemMb * 0.25), surface.MemMb);
    }

    [Fact]
    public void AReachablePeer_HasItsAdmittedBookingsTakenOffTheMachine()
    {
        var me = ProcUtil.OwnStart();
        void Peer(string id, double cores, long mem, bool admitted, bool finished = false, bool hold = false, TimeSpan? stale = null)
        {
            var r = new RunRecord
            {
                Id = id, Command = "x", Args = [], Queue = "default",
                State = finished ? RunState.Exited : admitted ? RunState.Running : RunState.Queued,
                QueuedUtc = DateTime.UtcNow, AdmittedUtc = admitted ? DateTime.UtcNow : null,
                AdmittedCores = cores, AdmittedMemMb = mem, Hold = hold,
                StartedUtc = DateTime.UtcNow, HeartbeatUtc = DateTime.UtcNow - (stale ?? TimeSpan.Zero),
                RunnerPid = 999999, RunnerStartUtc = me.Utc,
            };
            _peer.WriteFile(Path.Combine("runs", id + ".json"), JsonSerializer.Serialize(r, RunRecordJsonContext.Default.RunRecord));
        }
        Peer("a", 1, 1000, admitted: true);
        Peer("b", 0.5, 500, admitted: true, hold: true, stale: TimeSpan.FromHours(1)); // a hold has no heartbeat to go stale
        Peer("c", 7, 7000, admitted: false);                                          // waiting: books nothing
        Peer("d", 7, 7000, admitted: true, finished: true);                           // over
        Peer("e", 7, 7000, admitted: true, stale: TimeSpan.FromHours(1));             // an orphan its tman has not swept
        // a fresh reading whose host use is exactly its bookings: no unattributed load, so only bookings come off
        HostLoad.Write(_peer.Path, new HostLoad.Reading(DateTime.UtcNow, "linux", 1.5, 1500, 1.5, 1500));

        var physical = new PhysicalHost("box", Cores: Host.Cores + 4, MemMb: Host.MemMb + 4000, Share: 0.5, Peer: _peer.Path);
        var surface = Capacity.Compute(new UserReserve(1, 1000), physical);
        Assert.True(surface.Peer!.Reachable, surface.Peer.Error);
        Assert.Equal(1.5, surface.Peer.Cores, precision: 6);
        Assert.Equal(1500, surface.Peer.MemMb);
        // the machine less the reserve less the peer, and never more than this surface itself sees
        Assert.Equal(Math.Min(Host.Cores, Host.Cores + 4 - 1 - 1.5), surface.Cores!.Value, precision: 6);
        Assert.Equal(Math.Min(Host.MemMb, Host.MemMb + 4000 - 1000 - 1500), surface.MemMb);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_reachable_peer_with_no_fresh_reading_leaves_this_surface_its_share_not_the_rest(bool stale)
    {
        // Unknown is not zero: on 2026-12-05 the Windows sides of beagle-ab and build1 ran CI and a spinning
        // wsl.exe at 100% with no fresh reading, and the WSL side booked everything Windows had not booked.
        Directory.CreateDirectory(Path.Combine(_peer.Path, "runs"));   // a reachable store
        if (stale) HostLoad.Write(_peer.Path, new HostLoad.Reading(DateTime.UtcNow - TimeSpan.FromHours(1), "linux", 0, 0, 0, 0));
        var physical = new PhysicalHost("box", Cores: Host.Cores, MemMb: Host.MemMb, Share: 0.5, Peer: _peer.Path);
        var surface = Capacity.Compute(new UserReserve(0, 0), physical);
        Assert.True(surface.Peer!.Reachable, surface.Peer.Error);
        Assert.Null(surface.Peer.Outside);
        Assert.Equal(Host.Cores * 0.5, surface.Cores!.Value, precision: 6);
        Assert.Equal((long)(Host.MemMb * 0.5), surface.MemMb);
    }

    [Fact]
    public void A_reachable_peer_with_a_fresh_idle_reading_leaves_this_surface_the_machine_less_its_bookings()
    {
        Directory.CreateDirectory(Path.Combine(_peer.Path, "runs"));   // a reachable store
        HostLoad.Write(_peer.Path, new HostLoad.Reading(DateTime.UtcNow, "linux", 0, 0, 0, 0));
        var physical = new PhysicalHost("box", Cores: Host.Cores, MemMb: Host.MemMb, Share: 0.5, Peer: _peer.Path);
        var surface = Capacity.Compute(new UserReserve(0, 0), physical);
        Assert.NotNull(surface.Peer!.Outside);
        Assert.Equal(Host.Cores, surface.Cores!.Value, precision: 6);
    }

    void PeerRun(string id, bool admitted, bool finished)
    {
        var me = ProcUtil.OwnStart();
        var r = new RunRecord
        {
            Id = id, Command = "x", Args = [], Queue = "default",
            State = finished ? RunState.Exited : admitted ? RunState.Running : RunState.Queued,
            QueuedUtc = DateTime.UtcNow, AdmittedUtc = admitted ? DateTime.UtcNow : null,
            AdmittedCores = 2, AdmittedMemMb = 2000,
            StartedUtc = DateTime.UtcNow, HeartbeatUtc = DateTime.UtcNow,
            RunnerPid = 999999, RunnerStartUtc = me.Utc,
        };
        _peer.WriteFile(Path.Combine("runs", id + ".json"), JsonSerializer.Serialize(r, RunRecordJsonContext.Default.RunRecord));
    }

    PhysicalHost Box => new("box", Host.Cores + 8, Host.MemMb + 8000, 0.5, _peer.Path);

    [Fact]
    public void AFinishedPeerRecord_IsNeverOpenedAgain()
    {
        PeerRun("done", admitted: true, finished: true);
        PeerRun("live", admitted: true, finished: false);
        Assert.Equal(2, Capacity.Compute(null, Box).Peer!.Cores, precision: 6);

        // only a record the first read never opened can book now: a finished one turning live again
        // cannot happen, so if this one counted, it was opened a second time
        PeerRun("done", admitted: true, finished: false);
        var again = Capacity.Compute(null, Box).Peer!;
        Assert.True(again.Reachable, again.Error);
        Assert.Equal(2, again.Cores, precision: 6);
    }

    [Fact]
    public void TheCache_BelongsToOnePeerStore()
    {
        PeerRun("done", admitted: true, finished: true);
        Capacity.Compute(null, Box);

        using var other = new TempDir();
        var r = new RunRecord
        {
            Id = "done", Command = "x", Args = [], Queue = "default", State = RunState.Running,
            QueuedUtc = DateTime.UtcNow, AdmittedUtc = DateTime.UtcNow, AdmittedCores = 3, AdmittedMemMb = 3000,
            StartedUtc = DateTime.UtcNow, HeartbeatUtc = DateTime.UtcNow, RunnerPid = 999999, RunnerStartUtc = ProcUtil.OwnStart().Utc,
        };
        other.WriteFile(Path.Combine("runs", "done.json"), JsonSerializer.Serialize(r, RunRecordJsonContext.Default.RunRecord));
        var peer = Capacity.Compute(null, new PhysicalHost("box", Host.Cores + 8, Host.MemMb + 8000, 0.5, other.Path)).Peer!;
        Assert.Equal(3, peer.Cores, precision: 6);
    }

    [Fact]
    public void ThePeersPrunedRecords_LeaveTheCache()
    {
        PeerRun("old", admitted: true, finished: true);
        PeerRun("kept", admitted: true, finished: true);
        Capacity.Compute(null, Box);
        File.Delete(Path.Combine(_peer.Path, "runs", "old.json"));
        Capacity.Compute(null, Box);

        var cache = File.ReadAllLines(Path.Combine(_home.Path, "peer-finished.txt"));
        Assert.Equal(_peer.Path, cache[0]);
        Assert.Equal(["kept"], cache.Skip(1));
    }

    [Fact]
    public void APeerOnAnotherSchema_IsUnreachable_SoTheShareApplies()
    {
        _peer.WriteFile(Path.Combine("runs", "z.json"), """{"Schema":99,"Id":"z","Command":"x","Args":[]}""");
        var surface = Capacity.Compute(null, new PhysicalHost("box", Host.Cores, Host.MemMb, 0.5, _peer.Path));
        Assert.False(surface.Peer!.Reachable);
        Assert.Contains("schema", surface.Peer.Error);
        Assert.Equal(Host.Cores * 0.5, surface.Cores!.Value, precision: 6);
    }

    [Fact]
    public void TheMachineConfig_DeclaresSlotsReserveAndPhysicalHost()
    {
        _home.WriteFile("tman.kdl", $$"""
            user-reserve {
                cores 2
                mem "25%"
            }
            physical-host "beagle-ab" {
                cores 12
                mem "48g"
                share "40%"
                peer "{{_peer.Path.Replace("\\", "\\\\")}}"
            }
            queue "agents" {
                slots 4
            }
            queue "default" {
                cores 6
                mem 8g
            }
            """);
        var agents = Config.Queue("agents");
        Assert.Equal(4, agents.Slots);
        Assert.Equal(0, agents.DefaultCores);
        Assert.Equal(0, agents.DefaultMemMb);
        Assert.Equal(Host.Cores, agents.Cores);
        Assert.Null(Config.Queue("default").Slots);
        Assert.Equal(1, Config.Queue("default").DefaultCores);

        var reserve = Config.MachineUserReserve()!;
        Assert.Equal(2, reserve.Cores);
        Assert.Equal((long)Math.Ceiling(Host.MemMb * 0.25), reserve.MemMb);
        var physical = Config.MachinePhysicalHost()!;
        Assert.Equal("beagle-ab", physical.Name);
        Assert.Equal(12, physical.Cores);
        Assert.Equal(48 * 1024, physical.MemMb);
        Assert.Equal(0.4, physical.Share, precision: 6);
        Assert.Equal(_peer.Path, physical.Peer);
    }

    [Theory]
    [InlineData("queue \"a\" { slots 0 }", "slots")]
    [InlineData("queue \"a\" { slots 1.5 }", "slots")]
    [InlineData("queue \"a\" { cores 2 }", "mem is required")]
    [InlineData("user-reserve { disk 3 }", "unknown setting")]
    [InlineData("physical-host \"x\" { share \"150%\" }", "share")]
    [InlineData("physical-host { }", "one name")]
    public void ABadDeclaration_IsRefusedNamingIt(string kdl, string says)
    {
        _home.WriteFile("tman.kdl", kdl + "\n");
        var e = Assert.Throws<FormatException>(() => Config.MachineQueues());
        Assert.Contains(says, e.Message);
    }
}
