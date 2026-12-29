using System.Text.Json;
using Tman;
using Xunit;

namespace Tman.Tests;

/// <summary>
/// Load tman did not start counts in full. With nothing admitted a queue's head used to start
/// whatever the host was doing, so on a saturated host the first waiter was always admitted; and a
/// WSL surface saw only its Windows peer's bookings, never the Windows host's own work. Both starved
/// unbooked jobs (CI runners, site builds) of the cores agent runs then took.
/// </summary>
[Collection("cwd")]
public class OutsideLoadTests : IDisposable
{
    readonly TempDir _home = new();
    readonly TempDir _peer = new();
    readonly string? _prevHome = Environment.GetEnvironmentVariable("TMAN_HOME");
    readonly string? _prevParent = Environment.GetEnvironmentVariable(Runner.ParentIdEnvVar);
    readonly Func<Host.Usage?> _prevHost = Admission.MeasureHost;
    readonly Func<Host.Usage?> _prevPublish = HostLoad.Measure;
    readonly Func<Host.Usage?> _prevGuest = Capacity.MeasureSelfAsGuest;
    readonly TimeSpan _prevBound = Admission.StarvationBound;
    readonly TimeSpan _prevPeerTimeout = Capacity.PeerTimeout;

    public OutsideLoadTests()
    {
        Environment.SetEnvironmentVariable("TMAN_HOME", _home.Path);
        Environment.SetEnvironmentVariable(Runner.ParentIdEnvVar, null);
        // a cold first read of a temp directory can overrun the 2s production budget (see CapacityTests)
        Capacity.PeerTimeout = TimeSpan.FromSeconds(30);
        Directory.CreateDirectory(Path.Combine(_peer.Path, "runs"));
    }

    public void Dispose()
    {
        Admission.MeasureHost = _prevHost;
        HostLoad.Measure = _prevPublish;
        Capacity.MeasureSelfAsGuest = _prevGuest;
        Admission.StarvationBound = _prevBound;
        Capacity.PeerTimeout = _prevPeerTimeout;
        Environment.SetEnvironmentVariable("TMAN_HOME", _prevHome);
        Environment.SetEnvironmentVariable(Runner.ParentIdEnvVar, _prevParent);
        _home.Dispose();
        _peer.Dispose();
    }

    static readonly NamedQueue Eight = new("q", Cores: 8, MemMb: 16 * 1024, TimeSpan.FromHours(1), 1, 1024);

    static RunRecord Waiter(DateTime queuedAt) => new()
    {
        Id = "waiter000001", Command = "/bin/sh", Args = [], State = RunState.Queued, Queue = "q", QueuedUtc = queuedAt,
    };

    static bool AdmitsAlone(RunRecord candidate, Admission.AdmissionCost cost, Admission.AdmissionCost? outside) =>
        Admission.Admits(candidate, Eight, cost, exclusive: false, [candidate], [], outside);

    // ---- (a) with nothing admitted, the head fits beside outside load or waits out the bound ----

    [Fact]
    public void WithNothingAdmitted_TheHeadWaitsWhileOutsideLoadLeavesNoRoom()
    {
        var head = Waiter(DateTime.UtcNow);
        var cost = new Admission.AdmissionCost(4, 4096);
        Assert.False(AdmitsAlone(head, cost, new Admission.AdmissionCost(6, 2048)), "admitted onto a host six of eight cores busy with outside work");
        Assert.True(AdmitsAlone(head, cost, new Admission.AdmissionCost(3, 2048)));
        Assert.False(AdmitsAlone(head, cost, new Admission.AdmissionCost(0, 14 * 1024)), "memory is room too");
        // unmeasured is no load, as before
        Assert.True(AdmitsAlone(head, cost, null));
    }

    [Fact]
    public void ARunLargerThanTheBudget_StillStartsAlone_OnAHostQuietButForItsBackground()
    {
        var head = Waiter(DateTime.UtcNow);
        var huge = new Admission.AdmissionCost(20, 64 * 1024);
        // an idle host is never at zero; below the noise floor outside load is none
        Assert.True(AdmitsAlone(head, huge, new Admission.AdmissionCost(0.6, 900)));
        Assert.False(AdmitsAlone(head, huge, new Admission.AdmissionCost(2, 900)));
    }

    [Fact]
    public void AHeadPastTheStarvationBound_StartsWhateverTheHostIsDoing()
    {
        var starving = Waiter(DateTime.UtcNow - Admission.StarvationBound - TimeSpan.FromSeconds(1));
        Assert.True(AdmitsAlone(starving, new Admission.AdmissionCost(4, 4096), new Admission.AdmissionCost(8, 16 * 1024)));
    }

    [Fact]
    public void ASmallRun_PassesAHeadThatOutsideLoadHoldsBack()
    {
        var head = Waiter(DateTime.UtcNow - TimeSpan.FromSeconds(30));
        head.AdmittedCores = 6;
        head.AdmittedMemMb = 2048;
        // a waiter whose tman is alive holds its place: this process stands in for its runner
        var me = ProcUtil.OwnStart();
        (head.RunnerPid, head.RunnerStartUtc, head.RunnerStartTicks) = (Environment.ProcessId, me.Utc, me.Ticks);
        var small = new RunRecord
        {
            Id = "small0000001", Command = "/bin/sh", Args = [], State = RunState.Queued, Queue = "q", QueuedUtc = DateTime.UtcNow,
        };
        var outside = new Admission.AdmissionCost(4, 1024);
        // the head's six cores do not fit beside four outside; a one-core run does, and takes the gap
        Assert.True(Admission.Admits(small, Eight, new Admission.AdmissionCost(1, 512), false, [head, small], [], outside));
    }

    [Fact]
    public void AHoldOfRunningWork_BehindAHeadThatOutsideLoadHoldsBack_IsAdmitted()
    {
        // build3, 2026-12-04: a CI job's hold queued behind an agent run; the job's processes were
        // the outside load holding that run back, so each waited on the other until the bound
        var head = Waiter(DateTime.UtcNow - TimeSpan.FromSeconds(30));
        head.AdmittedCores = 6;
        head.AdmittedMemMb = 4096;
        var me = ProcUtil.OwnStart();
        (head.RunnerPid, head.RunnerStartUtc, head.RunnerStartTicks) = (Environment.ProcessId, me.Utc, me.Ticks);
        var hold = new RunRecord
        {
            Id = "cihold000001", Command = "hold", Args = [], State = RunState.Queued, Queue = "q", QueuedUtc = DateTime.UtcNow,
            Hold = true,
        };
        var cost = new Admission.AdmissionCost(6, 8 * 1024);
        var outside = new Admission.AdmissionCost(6, 8 * 1024);
        Assert.False(Admission.Admits(hold, Eight, cost, false, [head, hold], [], outside),
            "a plain hold keeps its place behind the head");
        hold.HeldRunning = true;
        Assert.True(Admission.Admits(hold, Eight, cost, false, [head, hold], [], outside),
            "a hold of running work waited behind a head its own load held back");
    }

    [UnixFact("records owned by this process's runner")]
    public async Task AWaiterHeldByOutsideLoad_SaysSo_ThenStartsAtTheStarvationBound()
    {
        _home.WriteFile("tman.kdl", "queue \"q\" {\n    cores 8\n    mem 16g\n}\n");
        Admission.MeasureHost = () => new Host.Usage(8, 4 * 1024);
        var q = Config.Queue("q") with { Timeout = TimeSpan.FromMilliseconds(900) };
        var record = Runner.NewRecord("ci", [], new Caps(), "ci", null, "ci@/a", "/tmp");

        var err = new StringWriter();
        var prevErr = Console.Error;
        Console.SetError(err);
        try
        {
            Assert.False(await Admission.ClaimAdmission(record, q, new Admission.AdmissionCost(2, 1024), false, null, null, default),
                "a head started on a host saturated by outside load");
            Assert.Contains("waiting for outside load: 8 cores, 4.0GB not tman's", err.ToString());
            Assert.Contains("nothing is admitted to 'q'", err.ToString());

            // the record carries it while it waits, which is what `tman list --json` and `tman queue --json` say
            var waiting = Runner.NewRecord("ci", [], new Caps(), "ci", null, "ci@/a", "/tmp");
            var claim = Admission.ClaimAdmission(waiting, q with { Timeout = TimeSpan.FromSeconds(30) },
                new Admission.AdmissionCost(2, 1024), false, null, null, default);
            await Task.WhenAny(claim, Task.Delay(500));
            Assert.False(claim.IsCompleted);
            var saved = Store.Load(waiting.Id)!;
            Assert.Equal(new Admission.AdmissionCost(8, 4096), saved.WaitingForOutside);
            using (var doc = JsonDocument.Parse(JsonReport.Runs([saved], [saved])))
            {
                var outside = doc.RootElement.GetProperty("runs")[0].GetProperty("waitingForOutside");
                Assert.Equal(8, outside.GetProperty("cores").GetDouble());
                Assert.Equal(4096, outside.GetProperty("memMb").GetInt64());
            }

            // the bound is the escape: outside load that never ends cannot hold the queue forever
            Admission.StarvationBound = TimeSpan.FromMilliseconds(200);
            Store.TouchQueue(Admission.QueueKey("q"));
            Assert.True(await claim.WaitAsync(TimeSpan.FromSeconds(20)));
            Assert.Null(waiting.WaitingForOutside);
        }
        finally { Console.SetError(prevErr); }
    }

    // ---- (b) a surface publishes its host's load; the peer charges what none of its runs booked ----

    static PhysicalHost Box(string peer, double cores = 6, double share = 0.5) => new("box", cores, Host.MemMb, share, peer);

    void PeerLoad(string os, double hostCores, long hostMemMb, double bookedCores, long bookedMemMb, DateTime at) =>
        HostLoad.Write(_peer.Path, new HostLoad.Reading(at, os, hostCores, hostMemMb, bookedCores, bookedMemMb));

    [Fact]
    public void APeersUnbookedLoad_BeyondItsShareOfTheReserve_IsCharged()
    {
        // the peer's host: 4 busy cores, 1 of them booked by its own runs; 3 nobody booked
        PeerLoad("linux", 4, 4096, 1, 1024, DateTime.UtcNow);

        var surface = Capacity.Compute(new UserReserve(2, 0), Box(_peer.Path));

        // the reserve is the user's on both sides: the peer's unbooked load eats its half (1 core) first
        Assert.Equal(new Admission.AdmissionCost(2, 3072), surface.Peer!.Outside);
        // six cores, less two reserved, less the two charged
        Assert.Equal(Math.Min(2, Host.Cores), surface.Cores!.Value, precision: 6);
    }

    /// <summary>What the peer's unbooked load took off the room is kept with each reading, so that a start past the bookings is judged by the
    /// busiest moment of both surfaces, and it says how much of it is off the budget now.</summary>
    [Fact]
    public void ThePeersUnbookedLoad_IsKeptWithEachReadingOfThisSide()
    {
        _home.WriteFile("tman.kdl", $"user-reserve {{ cores 2; mem 1m }}\nphysical-host \"box\" {{ cores 6; mem 64g; share \"50%\"; peer \"{_peer.Path.Replace('\\', '/')}\" }}\n");
        PeerLoad("linux", 4, 4096, 1, 1024, DateTime.UtcNow);
        Assert.Equal(2, Capacity.OutsideCores(1));           // 3 nobody booked, less the peer's half of the reserve
        Assert.Equal(4, Capacity.Effective(Eight, Capacity.Current()).BeforeOutside!.Value.Cores);     // 6, less the reserve

        var s = new PressureState { AtUtc = DateTime.UtcNow };
        s.SawBusy(1, DateTime.UtcNow, Capacity.OutsideCores(1));
        PressureState.Write(s);
        Assert.Equal(2, Assert.Single(PressureState.Read()!.Busy).Outside);

        PeerLoad("linux", 4, 4096, 1, 1024, DateTime.UtcNow - TimeSpan.FromHours(1));
        Assert.Null(Capacity.OutsideCores(1));
    }

    /// <summary>
    /// A queue of 2 cores on a machine of 16: the peer's load takes room from it only past 14. Each moment is judged by the budget it had, so
    /// neither does load that cost nothing hide this side's own peak, nor does it count as one. One core was busy here 40 s ago and is now, unless said.
    /// </summary>
    [Theory]
    [InlineData(2, 0, 6, false, 1 - 10 / 75d)]        // this side's own peak of 2, for 10 of 75 s; the peer's 6 cores since cost nothing and do not hide it
    [InlineData(1, 6, 0, false, 1)]        // the peer's 6 cores then cost nothing either
    [InlineData(1, 15, 0, false, 1 - 10 / 75d)]       // 15 did: one core was left then, and it was busy
    [InlineData(1, 15, 15, false, 0)]      // and still are: off the budget now, charged once
    [InlineData(1, 15, 0, true, 1)]        // the peer's reading is too old: held to the share, and nothing on top
    public void EachMomentIsJudgedByTheBudgetItHad(double busyThen, double outsideThen, double outsideNow, bool stale, double lasting)
    {
        Assert.True(Host.Cores >= 2, "needs two cores");
        PeerLoad("linux", outsideNow, 1024, 0, 0, stale ? DateTime.UtcNow - TimeSpan.FromHours(1) : DateTime.UtcNow);
        var budget = Capacity.Effective(Eight with { Cores = 2 }, Capacity.Compute(null, Box(_peer.Path, cores: 16)));
        var now = DateTime.UtcNow;
        var s = new PressureState { AtUtc = now };
        for (var ago = 90; ago >= 0; ago -= 10) s.SawBusy(ago == 40 ? busyThen : 1, now.AddSeconds(-ago), ago == 40 ? outsideThen : outsideNow);
        Assert.Equal(lasting, Measured.RoomOf(budget, [], s, new Host.Usage(1, 1024), 0.1, now).LastingCores!.Value, precision: 2);
    }

    /// <summary>Where the peer's store cannot be read, its reading in this store counts for the watcher as for admission.</summary>
    [Fact]
    public void ThePeersReadingInThisStore_CountsForTheWatcherToo()
    {
        var gone = Path.Combine(_peer.Path, "gone").Replace('\\', '/');
        _home.WriteFile("tman.kdl", $"physical-host \"box\" {{ cores 6; mem 64g; share \"50%\"; peer \"{gone}\" }}\n");
        // 3 cores busy there, 1 of them booked; 1 more booked for work that runs here; and it cannot see this side, which then keeps to its share
        HostLoad.Write(Store.Root, new HostLoad.Reading(DateTime.UtcNow, "linux", 3, 1024, 1, 0, ForPeerCores: 1, SeesPeer: false), HostLoad.PeerFileName);
        Assert.Equal(2, Capacity.OutsideCores(1));
        Assert.Equal((4, Math.Min(Host.Cores, 3)), Capacity.Current().BeforeOutside);
    }

    [Fact]
    public void AStaleOrAbsentReading_IsUnknown_AndLeavesThisSurfaceItsShare()
    {
        // unknown is not zero: the peer may be running anything its bookings do not show (2026-12-05)
        var reserve = new UserReserve(2, 0);
        var absent = Capacity.Compute(reserve, Box(_peer.Path));
        Assert.Null(absent.Peer!.Outside);
        Assert.Equal(Math.Min((6 - 2) * 0.5, Host.Cores), absent.Cores!.Value, precision: 6);

        PeerLoad("linux", 6, 4096, 0, 0, DateTime.UtcNow - HostLoad.Fresh - TimeSpan.FromMinutes(1));
        var stale = Capacity.Compute(reserve, Box(_peer.Path));
        Assert.NotNull(stale.Peer!.Load);
        Assert.Null(stale.Peer.Outside);
        Assert.Equal(absent.Cores, stale.Cores);
    }

    [UnixFact("the WSL side takes its own VM off the Windows host's figures")]
    public void AWindowsPeersFigures_LoseTheWslVm_SoItIsNotChargedBackToItself()
    {
        // the Windows host is 5 cores busy and has booked nothing; 3 of those cores are this WSL VM
        PeerLoad("windows", 5, 10 * 1024, 0, 0, DateTime.UtcNow);
        Capacity.MeasureSelfAsGuest = () => new Host.Usage(3, 6 * 1024);

        var surface = Capacity.Compute(null, Box(_peer.Path));

        Assert.Equal(new Admission.AdmissionCost(2, 4 * 1024), surface.Peer!.Outside);
    }

    [Fact]
    public void AReadingFromTheFutureBeyondFreshness_IsUnknownToo()
    {
        // WSL steps its clock; a reading far ahead of this clock says nothing about now
        var reading = new HostLoad.Reading(DateTime.UtcNow + TimeSpan.FromMinutes(10), "linux", 8, 0, 0, 0);
        Assert.Null(HostLoad.Unattributed(reading, DateTime.UtcNow, null));
        Assert.NotNull(HostLoad.Unattributed(reading with { At = DateTime.UtcNow }, DateTime.UtcNow, null));
    }

    [Fact]
    public void OnASharedMachine_ThisSidesOutsideLoad_EatsOnlyItsShareOfTheReserve()
    {
        var shared = new Capacity.Surface(new UserReserve(4, 4096), Box(_peer.Path, share: 0.25), null, 4, 4096);
        Assert.Equal(new Admission.AdmissionCost(2, 3072), Capacity.BeyondReserve(new Admission.AdmissionCost(3, 4096), shared, 16_000));
        var alone = shared with { Physical = null };
        Assert.Equal(new Admission.AdmissionCost(0, 0), Capacity.BeyondReserve(new Admission.AdmissionCost(3, 4096), alone));
    }

    // build4, 2026-12-23: a 3.9 GB distro beside a Windows side, 6 GB reserved. 3 GB of the user's programs in the distro were taken as inside
    // the reserve, and a queue of 3.5 GB would have been booked in full beside them. The other machines' VMs hold their half, as before
    [Theory]
    [InlineData(3917, 6144, 3000)]
    [InlineData(12_287, 6144, 3000)]
    [InlineData(12_288, 6144, 0)]
    [InlineData(15_996, 6144, 0)]
    [InlineData(24_035, 8192, 0)]
    [InlineData(48_174, 8192, 0)]
    public void InAVmTooSmallForTheReserve_TheUsersMemoryIsChargedInFull(long hostMb, long reserveMb, long chargedMb)
    {
        var surface = new Capacity.Surface(new UserReserve(2, reserveMb), Box(_peer.Path), null, 6, hostMb);
        var load = new Admission.AdmissionCost(1, 3000);
        Assert.Equal(new Admission.AdmissionCost(0, chargedMb), Capacity.BeyondReserve(load, surface, hostMb));
        // measured admission leaves out of the room exactly what the bookings do not charge
        Assert.Equal(new Admission.AdmissionCost(1, 3000 - chargedMb), Admission.ReserveLoad(load, surface, hostMb));
        // a machine with one surface: its own budget has the whole reserve off, whatever its size
        Assert.Equal(new Admission.AdmissionCost(0, 0), Capacity.BeyondReserve(load, surface with { Physical = null }, hostMb));
    }

    [Fact]
    public void Publish_WritesTheHostAndWhatItsLiveAdmittedRunsAccountFor()
    {
        HostLoad.Measure = () => new Host.Usage(7, 9000);
        var now = DateTime.UtcNow;
        RunRecord Run(string id, double? current, double? booked, long mem, bool admitted = true, bool finished = false) => new()
        {
            Id = id, Command = "x", Args = [], Queue = "q", State = finished ? RunState.Exited : RunState.Running,
            AdmittedUtc = admitted ? now : null, CurrentCores = current, AdmittedCores = booked, AdmittedMemMb = mem,
        };

        HostLoad.Publish([
            Run("measured0001", current: 1.5, booked: 3, mem: 1000),
            Run("unsampled001", current: null, booked: 2, mem: 500),
            Run("notbooked001", current: 4, booked: null, mem: 800, admitted: false),
            Run("finished0001", current: 4, booked: 4, mem: 800, finished: true),
        ], now);

        var read = HostLoad.Read(_home.Path)!;
        Assert.Equal(7, read.HostCores);
        Assert.Equal(9000, read.HostMemMb);
        Assert.Equal(3.5, read.BookedCores, precision: 6);
        Assert.Equal(1500, read.BookedMemMb);
        Assert.Equal(OperatingSystem.IsWindows() ? "windows" : "linux", read.Os);
    }

    [UnixFact("records owned by this process's runner")]
    public async Task AnAdmissionAttempt_OnASharedMachine_PublishesTheHostLoad()
    {
        _home.WriteFile("tman.kdl", $$"""
            physical-host "box" {
                cores 64
                mem "64g"
                peer "{{_peer.Path}}"
            }
            queue "q" {
                cores 8
                mem 16g
            }
            """);
        HostLoad.Measure = () => new Host.Usage(1, 2048);
        var record = Runner.NewRecord("a", [], new Caps(), "a", null, "a@/a", "/tmp");
        Assert.True(await Admission.ClaimAdmission(record, Config.Queue("q"), new Admission.AdmissionCost(1, 512), false, null, null, default));
        var published = HostLoad.Read(_home.Path)!;
        Assert.Equal(1, published.HostCores);
        Assert.True(DateTime.UtcNow - published.At < TimeSpan.FromMinutes(1));
    }

    [Fact]
    public void A_peer_store_this_side_cannot_read_is_known_from_the_reading_the_peer_wrote_here()
    {
        // build1, 2026-12-06: Windows could not see \\wsl.localhost from its ssh session, and where it
        // could, listing 12,743 WSL run records overran the peer timeout. WSL writes its reading here.
        var unreadable = Path.Combine(_peer.Path, "not-there");
        HostLoad.Write(_home.Path, new HostLoad.Reading(DateTime.UtcNow, "linux", 5, 8192, 3, 4096), HostLoad.PeerFileName);

        var surface = Capacity.Compute(null, Box(unreadable, cores: 16));

        Assert.True(surface.Peer!.Reachable);
        Assert.Equal(3, surface.Peer.Cores, precision: 6);
        Assert.Equal(4096, surface.Peer.MemMb);
        Assert.Equal(new Admission.AdmissionCost(2, 4096), surface.Peer.Outside);
        Assert.Contains(HostLoad.PeerFileName, surface.Peer.Error);
    }

    [Fact]
    public void Work_booked_here_for_the_peer_is_charged_once_not_again_as_the_peers_outside_load()
    {
        // a 6-core Windows CI job, held on the WSL side with on=peer, is also 6 cores of Windows load
        PeerLoad("linux", 7, 8192, 0, 0, DateTime.UtcNow);
        var prev = Capacity.OwnPeerWork;
        Capacity.OwnPeerWork = () => new Admission.AdmissionCost(6, 4096);
        try
        {
            var surface = Capacity.Compute(null, Box(_peer.Path, cores: 16));
            Assert.Equal(new Admission.AdmissionCost(1, 4096), surface.Peer!.Outside);
        }
        finally { Capacity.OwnPeerWork = prev; }
    }

    static RunRecord Booked(string id, double cores, long memMb, bool onPeer, DateTime now) => new()
    {
        Id = id, Command = "x", Args = [], Queue = "q", State = RunState.Running, Hold = onPeer,
        AdmittedUtc = now, AdmittedCores = cores, AdmittedMemMb = memMb, StartedUtc = now, HeartbeatUtc = now,
        Labels = onPeer ? new SortedDictionary<string, string> { [Capacity.OnLabel] = Capacity.OnPeer } : null,
    };

    [Fact]
    public void Work_booked_here_for_the_peer_hides_none_of_this_hosts_own_outside_load()
    {
        // WSL: 7 busy cores of its own, 1 of them a booked run; a 6-core hold for a Windows CI job is
        // booked here too, but runs on Windows and is no part of the 7
        Admission.MeasureHost = () => new Host.Usage(7, 8192);
        var now = DateTime.UtcNow;
        var outside = Admission.UnattributedLoad([Booked("local0000001", 1, 1024, false, now), Booked("peerhold0001", 6, 4096, true, now)]);
        Assert.Equal(new Admission.AdmissionCost(6, 7168), outside);
    }

    [Fact]
    public void Work_booked_here_for_the_peer_is_not_published_as_this_hosts_booked_load()
    {
        HostLoad.Measure = () => new Host.Usage(7, 9000);
        var now = DateTime.UtcNow;
        HostLoad.Publish([Booked("local0000001", 1, 1000, false, now), Booked("peerhold0001", 6, 4000, true, now)], now);
        var read = HostLoad.Read(_home.Path)!;
        Assert.Equal(1, read.BookedCores, precision: 6);
        Assert.Equal(1000, read.BookedMemMb);
    }

    [Fact]
    public void The_peers_booking_of_work_that_runs_here_is_not_charged_again_as_a_peer_booking()
    {
        // the WSL store, read from Windows: a 2-core run of its own and a 6-core hold for a Windows CI
        // job, which Windows already measures as its own load
        var now = DateTime.UtcNow;
        foreach (var r in new[] { Booked("local0000001", 2, 1024, false, now), Booked("peerhold0001", 6, 4096, true, now) })
            File.WriteAllText(Path.Combine(_peer.Path, "runs", r.Id + ".json"), JsonSerializer.Serialize(r, RunRecordJsonContext.Default.RunRecord));
        var peer = Capacity.ReadPeer(_peer.Path);
        Assert.True(peer.Reachable, peer.Error);
        Assert.Equal(2, peer.Cores);
        Assert.Equal(1024, peer.MemMb);
    }

    [Fact]
    public void Only_live_admitted_runs_labelled_on_peer_count_as_work_for_the_peer()
    {
        var now = DateTime.UtcNow;
        void Rec(string id, string? on, bool admitted = true, RunState state = RunState.Running)
        {
            var r = new RunRecord
            {
                Id = id, Command = "x", Args = [], Queue = "q", State = state, Hold = true,
                AdmittedUtc = admitted ? now : null, AdmittedCores = 2, AdmittedMemMb = 1000, StartedUtc = now, HeartbeatUtc = now,
                Labels = on is null ? null : new SortedDictionary<string, string> { [Capacity.OnLabel] = on },
            };
            _home.WriteFile(Path.Combine("runs", id + ".json"), JsonSerializer.Serialize(r, RunRecordJsonContext.Default.RunRecord));
        }
        Rec("peerwork0001", "peer");
        Rec("peerwork0002", "peer");
        Rec("local0000001", null);
        Rec("waiting00001", "peer", admitted: false, state: RunState.Queued);
        Rec("ended0000001", "peer", state: RunState.Exited);
        Assert.Equal(new Admission.AdmissionCost(4, 2000), Capacity.OwnPeerWork());
    }

    // ---- one pool for the machine: work the peer booked to run HERE is this surface's own ----

    void PeerRecord(RunRecord r) =>
        File.WriteAllText(Path.Combine(_peer.Path, "runs", r.Id + ".json"), JsonSerializer.Serialize(r, RunRecordJsonContext.Default.RunRecord));

    [Fact]
    public void The_peers_booking_of_work_that_runs_here_is_read_as_this_surfaces_own()
    {
        var now = DateTime.UtcNow;
        PeerRecord(Booked("local0000001", 2, 1024, false, now));
        PeerRecord(Booked("peerhold0001", 6, 4096, true, now));
        PeerRecord(Booked("peerhold0002", 1, 512, true, now));
        var peer = Capacity.ReadPeer(_peer.Path);
        Assert.True(peer.Reachable, peer.Error);
        Assert.Equal(new Admission.AdmissionCost(7, 4608), peer.Here);
    }

    [Fact]
    public void Work_the_peer_booked_to_run_here_comes_off_this_surfaces_budget()
    {
        // beagle-ab, 2026-12-12: the WSL side held a Windows CI job (on=peer); the Windows surface, which
        // measures none of its own load, judged its budget as if the job were not there
        var now = DateTime.UtcNow;
        PeerLoad("linux", 0, 0, 0, 0, now);
        PeerRecord(Booked("peerhold0001", 1.5, 2048, true, now));
        var cores = Math.Min(Host.Cores, 4);
        var mem = Math.Min(Host.MemMb, 16 * 1024);
        var surface = Capacity.Compute(null, new PhysicalHost("box", cores, mem, 0.5, _peer.Path));
        Assert.Equal(Math.Max(0, cores - 1.5), surface.Cores!.Value, precision: 6);
        Assert.Equal(Math.Max(0, mem - 2048), surface.MemMb);
    }

    [Fact]
    public void Work_the_peer_booked_to_run_here_is_carried_in_the_reading_it_wrote_here()
    {
        // Windows cannot read the WSL store from every session; WSL's copy of its reading says what it booked for Windows
        var unreadable = Path.Combine(_peer.Path, "not-there");
        HostLoad.Write(_home.Path, new HostLoad.Reading(DateTime.UtcNow, "linux", 3, 4096, 3, 4096, ForPeerCores: 6, ForPeerMemMb: 8192), HostLoad.PeerFileName);
        var surface = Capacity.Compute(null, Box(unreadable, cores: 16));
        Assert.True(surface.Peer!.Reachable);
        Assert.Equal(new Admission.AdmissionCost(6, 8192), surface.Peer.Here);
    }

    [Fact]
    public void This_surfaces_outside_load_is_not_charged_again_for_work_the_peer_booked_here()
    {
        Admission.MeasureHost = () => new Host.Usage(7, 8192);
        var surface = new Capacity.Surface(null, Box(_peer.Path), new Capacity.PeerReading(_peer.Path, true, 0, 0, null, null,
            Here: new Admission.AdmissionCost(6, 4096)), 6, 8192);
        Assert.Equal(new Admission.AdmissionCost(1, 4096), Admission.OutsideLoad([], surface));
    }

    [Fact]
    public void A_peer_that_cannot_read_this_surface_leaves_this_surface_its_share()
    {
        // the peer admits up to its own share whatever this side booked; this side keeps to the rest
        var cores = Math.Min(Host.Cores, 4);
        PeerLoad("linux", 0, 0, 0, 0, DateTime.UtcNow);
        var sees = Capacity.Compute(null, new PhysicalHost("box", cores, Host.MemMb, 0.5, _peer.Path));
        Assert.Equal(cores, sees.Cores!.Value, precision: 6);
        HostLoad.Write(_peer.Path, new HostLoad.Reading(DateTime.UtcNow, "linux", 0, 0, 0, 0, SeesPeer: false));
        var blind = Capacity.Compute(null, new PhysicalHost("box", cores, Host.MemMb, 0.5, _peer.Path));
        Assert.Equal(cores * 0.5, blind.Cores!.Value, precision: 6);
    }

    [Fact]
    public void Publish_says_what_it_booked_for_the_peer_and_whether_it_saw_the_peer()
    {
        HostLoad.Measure = () => new Host.Usage(7, 9000);
        var now = DateTime.UtcNow;
        HostLoad.Publish([Booked("local0000001", 1, 1000, false, now), Booked("peerhold0001", 6, 4000, true, now)], now, seesPeer: false);
        var read = HostLoad.Read(_home.Path)!;
        Assert.Equal(6, read.ForPeerCores, precision: 6);
        Assert.Equal(4000, read.ForPeerMemMb);
        Assert.False(read.SeesPeer);
    }

    [Fact]
    public void A_reading_an_older_tman_wrote_says_nothing_of_work_for_the_peer_or_of_sight()
    {
        File.WriteAllText(Path.Combine(_peer.Path, HostLoad.FileName),
            """{"At":"2026-12-12T00:00:00Z","Os":"windows","HostCores":3,"HostMemMb":100,"BookedCores":1,"BookedMemMb":50}""");
        var read = HostLoad.Read(_peer.Path)!;
        Assert.Equal(0, read.ForPeerCores);
        Assert.Null(read.SeesPeer);
    }

    [Fact]
    public void Publishing_never_creates_a_peer_store_that_is_not_there()
    {
        // beagle-ab, 2026-12-12: /mnt/c was not mounted, and the copy made /mnt/c/Users/andyb/.tman on the Linux side
        HostLoad.Measure = () => new Host.Usage(4, 2048);
        var missing = Path.Combine(_peer.Path, "mnt", "c", ".tman");
        var prev = HostLoad.PeerStore;
        HostLoad.PeerStore = () => missing;
        try { HostLoad.Publish([], DateTime.UtcNow); }
        finally { HostLoad.PeerStore = prev; }
        Assert.False(Directory.Exists(missing));
        Assert.False(Directory.Exists(Path.Combine(_peer.Path, "mnt")));
    }

    [Fact]
    public void A_stale_reading_the_peer_wrote_here_leaves_the_peer_unreadable()
    {
        var unreadable = Path.Combine(_peer.Path, "not-there");
        HostLoad.Write(_home.Path, new HostLoad.Reading(DateTime.UtcNow - TimeSpan.FromHours(1), "linux", 5, 8192, 3, 4096), HostLoad.PeerFileName);
        Assert.False(Capacity.Compute(null, Box(unreadable)).Peer!.Reachable);
    }

    [Fact]
    public void Publishing_also_writes_the_reading_into_the_peer_store()
    {
        HostLoad.Measure = () => new Host.Usage(4, 2048);
        var prev = HostLoad.PeerStore;
        HostLoad.PeerStore = () => _peer.Path;
        try { HostLoad.Publish([], DateTime.UtcNow); }
        finally { HostLoad.PeerStore = prev; }
        var copy = HostLoad.Read(_peer.Path, HostLoad.PeerFileName);
        Assert.NotNull(copy);
        Assert.Equal(4, copy!.HostCores);
    }

    [LinuxFact("measures this host through /proc")]
    public async Task A_queue_report_on_a_shared_machine_publishes_the_host_load_with_no_admission()
    {
        // A Windows surface admits nothing when its CI jobs are booked from the WSL side, so a reading
        // written only at an admission went stale and the WSL peer charged Windows' own load as none.
        _home.WriteFile("tman.kdl", $$"""
            physical-host "box" {
                cores 64
                mem "64g"
                peer "{{_peer.Path}}"
            }
            queue "q" {
                cores 8
                mem 16g
            }
            """);
        using var cwd = new TempDir();
        // the suite turns load measurement off for every process (AssumeAnIdleHost); this child must measure
        var r = await TmanProcess.Run(_home.Path, cwd.Path, new Dictionary<string, string> { [Host.LoadEnvVar] = "on" }, "queue", "--json");
        Assert.Equal(0, r.Exit);
        var published = HostLoad.Read(_home.Path);
        Assert.NotNull(published);
        Assert.True(DateTime.UtcNow - published!.At < TimeSpan.FromMinutes(1));
        Assert.Equal(0, published.BookedCores);
    }
}
