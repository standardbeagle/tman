using Tman;
using Xunit;

namespace Tman.Tests;

/// <summary>
/// The lone-run rule admits a run larger than the budget when nothing else is admitted, so a suite bigger than
/// the budget can start at all. On a machine shared by two surfaces "nothing else" must mean the whole machine:
/// beagle-ab2 2026-12-13 had a Windows E2E step (4 cores) admitted alone beside a 4-core CI job the WSL side held,
/// 8 cores on a machine with 6 to give. Over budget is now admitted only when BOTH surfaces are idle.
/// </summary>
[Collection("cwd")]
public class LoneRunPeerTests : IDisposable
{
    readonly TempDir _home = new();
    readonly string? _prevHome = Environment.GetEnvironmentVariable("TMAN_HOME");
    readonly string? _prevParent = Environment.GetEnvironmentVariable(Runner.ParentIdEnvVar);
    readonly TimeSpan _prevBound = Admission.StarvationBound;
    readonly Func<long> _prevHostMb = Capacity.MeasureHostMb;

    public LoneRunPeerTests()
    {
        Capacity.MeasureHostMb = () => 64 * 1024;   // the surfaces below are larger than a small CI machine
        Environment.SetEnvironmentVariable("TMAN_HOME", _home.Path);
        Environment.SetEnvironmentVariable(Runner.ParentIdEnvVar, null);
    }

    public void Dispose()
    {
        Admission.StarvationBound = _prevBound;
        Capacity.MeasureHostMb = _prevHostMb;
        Environment.SetEnvironmentVariable("TMAN_HOME", _prevHome);
        Environment.SetEnvironmentVariable(Runner.ParentIdEnvVar, _prevParent);
        _home.Dispose();
    }

    static readonly NamedQueue Two = new("q", Cores: 2, MemMb: 8 * 1024, TimeSpan.FromHours(1), 1, 1024);
    static readonly NamedQueue TwoPeerBusy = Two with { PeerBusy = true };
    static readonly Admission.AdmissionCost Big = new(4, 4096);
    static readonly Admission.AdmissionCost Small = new(1, 1024);

    static RunRecord Waiter(string id, Admission.AdmissionCost cost, bool starving = false, bool hold = false)
    {
        var me = ProcUtil.OwnStart();
        return new RunRecord
        {
            Id = id, Command = "/bin/sh", Args = [], Group = "g@" + id, State = RunState.Queued, Queue = "q", Hold = hold,
            AdmittedCores = cost.Cores, AdmittedMemMb = cost.MemMb,
            QueuedUtc = DateTime.UtcNow - (starving ? TimeSpan.FromMinutes(10) : TimeSpan.Zero),
            StartedUtc = DateTime.UtcNow, HeartbeatUtc = DateTime.UtcNow, Cwd = "/tmp",
            Pid = Environment.ProcessId, ChildStartUtc = me.Utc, ChildStartTicks = me.Ticks,
            RunnerPid = Environment.ProcessId, RunnerStartUtc = me.Utc, RunnerStartTicks = me.Ticks,
        };
    }

    static Capacity.Surface Surface(bool reachable, double peerCores = 0, long peerMem = 0, Admission.AdmissionCost? here = null) =>
        new(new UserReserve(2, 8 * 1024), null,
            new Capacity.PeerReading("/peer", reachable, peerCores, peerMem, null, reachable ? null : "unreadable", Here: here),
            2, 8 * 1024);

    [Fact]
    public void A_lone_run_over_the_budget_is_admitted_only_while_the_other_surface_is_idle()
    {
        Assert.True(Admission.Fits(Big, [], Two));
        Assert.False(Admission.Fits(Big, [], TwoPeerBusy));
        Assert.True(Admission.Fits(Small, [], TwoPeerBusy), "a run that fits the budget left is admitted as ever");
    }

    [Fact]
    public void Beside_outside_load_too_a_run_is_judged_as_the_whole_budget_only_while_the_peer_is_idle()
    {
        var noise = new Admission.AdmissionCost(0.2, 256);
        Assert.True(Admission.FitsBesideOutside(Big, noise, Two));
        Assert.False(Admission.FitsBesideOutside(Big, noise, TwoPeerBusy));
        Assert.True(Admission.FitsBesideOutside(Small, noise, TwoPeerBusy));
    }

    [Fact]
    public void Starvation_does_not_pass_the_other_surfaces_work()
    {
        Admission.StarvationBound = TimeSpan.FromMinutes(1);
        var run = Waiter("runstarve001", Big, starving: true);
        Assert.True(Admission.Admits(run, Two, Big, false, [run], [], null), "an idle machine still admits it alone");
        Assert.False(Admission.Admits(run, TwoPeerBusy, Big, false, [run], [], null));
        var hold = Waiter("holdstarve01", Big, starving: true, hold: true);
        Assert.False(Admission.Admits(hold, TwoPeerBusy, Big, false, [hold], [], null));
        Assert.True(Admission.Admits(Waiter("small0000001", Small), TwoPeerBusy, Small, false, [], [], null));
    }

    [Fact]
    public void A_waiters_age_is_judged_by_the_clock_so_recorded_times_can_be_replayed()
    {
        var source = Clock.Source;
        try
        {
            var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            // past the two cores beside the hold, but by no more than the rule may start it at the bound (A9)
            Admission.AdmissionCost two = new(2, 1024), half = new(0.5, 1024);
            var run = Waiter("runreplay001", two);
            run.QueuedUtc = start;
            // a hold it cannot outwait is admitted: only starvation lets a run start beside it
            var hold = Waiter("holdreplay01", half, hold: true);
            hold.State = RunState.Running;
            hold.AdmittedUtc = start;
            bool Admits() => Admission.Admits(run, Two, two, false, [run, hold], [hold], null);
            Clock.Source = () => start + Admission.StarvationBound - TimeSpan.FromSeconds(1);
            Assert.False(Admits());
            Clock.Source = () => start + Admission.StarvationBound;
            Assert.True(Admits());
        }
        finally { Clock.Source = source; }
    }

    [Fact]
    public void The_other_surface_is_busy_when_it_books_work_of_its_own_or_work_that_runs_here()
    {
        Assert.False(Capacity.PeerBusy(Surface(reachable: true)));
        Assert.True(Capacity.PeerBusy(Surface(reachable: true, peerCores: 4, peerMem: 6400)));
        Assert.True(Capacity.PeerBusy(Surface(reachable: true, here: new Admission.AdmissionCost(4, 8192))));
        // unread: this surface keeps to its share instead, and is not held back for what it cannot see
        Assert.False(Capacity.PeerBusy(Surface(reachable: false, peerCores: 4)));
        Assert.True(Capacity.Effective(Two with { Cores = 8 }, Surface(reachable: true, peerCores: 4)).PeerBusy);
        Assert.False(Capacity.Effective(Two with { Cores = 8 }, Surface(reachable: true)).PeerBusy);
    }

    // ---- work on the other surface that never ends

    static RunRecord Admitted(string id, double cores, long memMb, bool hold = true, bool service = false, params (string Key, string Value)[] labels)
    {
        var r = Waiter(id, new(cores, memMb), hold: hold);
        (r.State, r.AdmittedUtc, r.Service) = (RunState.Running, DateTime.UtcNow, service);
        r.Labels = new SortedDictionary<string, string>(labels.ToDictionary(l => l.Key, l => l.Value));
        return r;
    }

    static RunRecord Container(double cores = 0.25, long memMb = 512) => Admitted("container001", cores, memMb, labels: [("kind", "container")]);
    static RunRecord CiJob(double cores = 1.5, long memMb = 1024) => Admitted("cijob0000001", cores, memMb, labels: [("on", "peer")]);

    static Capacity.Surface WithRuns(params RunRecord[] runs) => new(new UserReserve(2, 8 * 1024), null,
        new Capacity.PeerReading("/peer", true, runs.Sum(r => r.AdmittedCores ?? 0), runs.Sum(r => r.AdmittedMemMb ?? 0), null, null, Runs: runs),
        6 - runs.Sum(r => r.AdmittedCores ?? 0), 8 * 1024 - runs.Sum(r => r.AdmittedMemMb ?? 0));

    static readonly NamedQueue Six = Two with { Cores = 6 };

    [Fact]
    public void Only_work_that_says_it_never_ends_leaves_the_other_surface_idle()
    {
        Assert.False(Capacity.PeerBusy(WithRuns(Container())));
        Assert.False(Capacity.PeerBusy(WithRuns(Admitted("server000001", 1, 512, hold: false, service: true))));
        Assert.True(Capacity.PeerBusy(WithRuns(CiJob())));
        Assert.True(Capacity.PeerBusy(WithRuns(Container(), CiJob())));
        // a lease or an agent's hold has no predicted end either, and is somebody's work all the same
        Assert.True(Capacity.PeerBusy(WithRuns(Admitted("lease0000001", 1, 512, labels: [("agent", "a")]))));
        Assert.True(Capacity.PeerBusy(WithRuns(Admitted("containerrun", 1, 512, hold: false, labels: [("kind", "container")]))), "a run in a container ends");
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(null, true)]     // an older tman does not say
    public void A_peer_known_only_by_its_reading_is_idle_when_it_says_all_of_it_never_ends(bool? neverEnds, bool busy)
    {
        var surface = Surface(reachable: true, peerCores: 0.25, peerMem: 512);
        surface = surface with { Peer = surface.Peer! with { Load = new HostLoad.Reading(DateTime.UtcNow, "linux", 0, 0, 0.25, 512, NeverEnds: neverEnds) } };
        Assert.Equal(busy, Capacity.PeerBusy(surface));
        Assert.Equal(!busy, Capacity.Effective(Six, surface).PeerStays is not null);
    }

    [Fact]
    public void Beside_a_container_there_a_run_larger_than_what_it_leaves_starts_alone()
    {
        var left = Capacity.Effective(Six, WithRuns(Container()));
        Assert.Equal(5.75, left.Cores);
        var all = new Admission.AdmissionCost(6, 4096);
        Assert.True(Admission.Fits(all, [], left));
        Assert.True(Admission.Fits(new(9, 4096), [], left), "larger than the whole budget too");
        Assert.True(Admission.FitsBesideOutside(all, new(0.2, 256), left));
        Assert.False(Admission.Fits(all, [new(1, 512)], left), "but not beside other work here");
        Assert.False(Admission.Fits(all, [], Capacity.Effective(Six, WithRuns(Container(), CiJob()))), "nor beside work there that ends");
    }

    [Fact]
    public void The_memory_a_container_there_holds_is_never_passed()
    {
        Admission.StarvationBound = TimeSpan.FromMinutes(1);
        var left = Capacity.Effective(Six, WithRuns(Container()));
        var tooMuch = new Admission.AdmissionCost(6, left.MemMb + 1);
        Assert.False(Admission.Fits(tooMuch, [], left));
        Assert.False(Admission.FitsBesideOutside(tooMuch, new(0.2, 0), left));
        var run = Waiter("runstarve002", tooMuch, starving: true);
        Assert.False(Admission.Admits(run, left, tooMuch, false, [run], [], null));
        // so no room is kept for it either: nothing that ends would let it start
        Assert.False(Admission.StartReachable(run, left, [], new(0, 0)));
        var fits = Waiter("runstarve003", new(6, left.MemMb), starving: true);
        Assert.True(Admission.StartReachable(fits, left, [], new(0, 0)));
        Assert.True(Admission.Admits(fits, left, new(6, left.MemMb), false, [fits], [], null));
    }

    /// <summary>A surface with 24 GB to give, so that the queue's own 8 GB is not what a container's memory is taken from.</summary>
    static Capacity.Surface Roomy(params RunRecord[] runs) =>
        WithRuns(runs) with { MemMb = 24 * 1024 - runs.Sum(r => r.AdmittedMemMb ?? 0) };

    [Fact]
    public void Beside_a_container_a_run_over_its_queues_memory_starts_alone_as_it_does_on_an_idle_machine()
    {
        Admission.StarvationBound = TimeSpan.FromMinutes(1);
        var nine = new Admission.AdmissionCost(1, 9 * 1024);
        Assert.True(Admission.Fits(nine, [], Capacity.Effective(Six, Roomy())), "with the other surface idle");
        var left = Capacity.Effective(Six, Roomy(Container()));
        Assert.True(Admission.Fits(nine, [], left));
        Assert.True(Admission.FitsBesideOutside(nine, new(0.2, 256), left));
        Assert.True(Admission.StartReachable(Waiter("runnine00001", nine), left, [], null));
        Assert.Null(Capacity.HeldByPeer(nine, [], left, Six, Roomy(Container())));
        // what the container leaves of the machine is the limit
        var most = 24L * 1024 - 512;
        Assert.True(Admission.Fits(new(1, most), [], left));
        Assert.False(Admission.Fits(new(1, most + 1), [], left));
        Assert.False(Admission.FitsBesideOutside(new(1, most + 1), new(0.2, 256), left));
        Assert.False(Admission.Fits(nine, [], Capacity.Effective(Six, Roomy(Container(), CiJob()))), "nor beside work there that ends");
    }

    [Fact]
    public void A_run_whose_memory_a_container_holds_does_not_drain_its_own_queue()
    {
        var queue = Six with { BackfillUntil = TimeSpan.FromMinutes(5) };
        var left = Capacity.Effective(queue, WithRuns(Container()));
        RunRecord Old(long memMb)
        {
            var r = Waiter("runolder0001", new(6, memMb));
            r.QueuedUtc = DateTime.UtcNow - TimeSpan.FromMinutes(20);
            return r;
        }
        var later = Waiter("runlater0001", Small);
        bool Later(RunRecord older, NamedQueue q) => Admission.Admits(later, q, Small, false, [older, later], [], null);
        Assert.True(Later(Old(left.MemMb + 1), left), "nothing that ends would let the older run start");
        Assert.False(Later(Old(left.MemMb), left), "one that can start keeps its place");
        // it fits once the CI job there has ended: it keeps its place meanwhile
        var beside = Capacity.Effective(queue, WithRuns(Container(), CiJob()));
        Assert.True(left.MemMb > beside.MemMb);
        Assert.False(Later(Old(left.MemMb), beside));
        Assert.True(Later(Old(left.MemMb + 1), beside));
        // an exclusive run starts whatever the budget, so it keeps its place as before
        var alone = Old(left.MemMb + 1);
        alone.Exclusive = true;
        Assert.False(Later(alone, left));
        Assert.True(Admission.StartReachable(alone, left, [], null));
    }

    // ---- the pass, with the other surface's records in a store of their own

    static void Machine(TempDir home, TempDir peer)
    {
        Directory.CreateDirectory(Path.Combine(home.Path, "runs"));
        Directory.CreateDirectory(Path.Combine(peer.Path, "runs"));
        home.WriteFile("tman.kdl", $$"""
            queue "q" { cores 6; mem "8g" }
            user-reserve { cores 2; mem "2g" }
            physical-host "box" { cores 8; mem "32g"; share "50%"; peer "{{peer.Path.Replace('\\', '/')}}" }
            scheduler { machine-memory "off" }
            """);
    }

    void SaveThere(TempDir peer, RunRecord r)
    {
        Environment.SetEnvironmentVariable("TMAN_HOME", peer.Path);
        try { Store.Save(r); }
        finally { Environment.SetEnvironmentVariable("TMAN_HOME", _home.Path); }
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void A_pass_starts_the_oversized_run_beside_a_container_and_names_the_job_it_waits_for(bool ciJob, bool starts)
    {
        using var peer = new TempDir();
        Machine(_home, peer);
        SaveThere(peer, Container());
        if (ciJob) SaveThere(peer, CiJob());
        var run = Waiter("bigrun000001", new(6, 1024));
        run.Arbitrated = true;
        Store.Save(run);
        Assert.Equal(Arbiter.Outcome.Done, Arbiter.Pass("q", null, TimeSpan.FromSeconds(10)));
        var after = Store.Load(run.Id)!;
        Assert.True(starts == after.AdmittedUtc is not null, after.Waiting?.Gate);
        if (starts) return;
        Assert.StartsWith("waiting for the other surface of this machine", after.Waiting!.Gate);
        Assert.Contains("cijob0000001", after.Waiting.Gate);
        Assert.Contains("it has 1.75 cores", after.Waiting.Gate);
        Assert.Contains("; 3 cores", after.Waiting.Gate);   // that side publishes no reading, so this side keeps to its share of the 6
    }

    [Fact]
    public void The_reason_is_silent_when_the_other_surface_is_not_what_holds_the_waiter()
    {
        var surface = WithRuns(CiJob());
        var left = Capacity.Effective(Six, surface);
        Assert.NotNull(Capacity.HeldByPeer(new(5, 1024), [], left, Six, surface));
        Assert.Null(Capacity.HeldByPeer(new(5, 1024), [new(4, 1024)], left, Six, surface));   // the work admitted here holds it
        Assert.Null(Capacity.HeldByPeer(new(4, 1024), [], left, Six, surface));               // it fits
    }

    [Fact]
    public void The_reason_names_what_ends_first_and_the_memory_the_run_is_held_to()
    {
        var surface = Roomy(Container(cores: 2), CiJob());
        var gate = Capacity.HeldByPeer(new(5, 1024), [], Capacity.Effective(Six, surface), Six, surface)!;
        Assert.True(gate.IndexOf("cijob0000001", StringComparison.Ordinal) < gate.IndexOf("container001", StringComparison.Ordinal), gate);
        surface = Roomy(Container());
        gate = Capacity.HeldByPeer(new(1, 24 * 1024), [], Capacity.Effective(Six, surface), Six, surface)!;
        Assert.Contains($"{Canon.Mem(24 * 1024 - 512)} are left here, and", gate);
    }

    [Theory]
    [InlineData(true, false, 5)]      // the machine's memory binds this surface's work
    [InlineData(false, false, 16)]    // work in a VM of a fixed size is bound by the VM's alone
    [InlineData(false, true, 5)]      // but not work that runs on the other surface
    public void The_reason_prints_the_memory_of_the_account_only_where_it_binds(bool countsAll, bool onPeer, int gb)
    {
        var queue = Six with { MemMb = 16 * 1024 };
        var judged = queue with { Cores = 3, PeerBusy = true, Machine = new HostAccount(3, 5 * 1024, countsAll) };
        var gate = Capacity.HeldByPeer(new(4.4, 4 * 1024, OnPeer: onPeer), [], judged, queue, Roomy(CiJob(cores: 3)))!;
        Assert.Contains($"; 3 cores and {Canon.Mem(gb * 1024)} are left here, and this run needs 4.4", gate);
    }

    [Fact]
    public void A_waiter_that_runs_alone_is_not_said_to_wait_for_the_other_surface()
    {
        using var peer = new TempDir();
        Machine(_home, peer);
        SaveThere(peer, CiJob());
        var here = Admitted("runhere00001", 1, 512, hold: false);
        Store.Save(here);
        var run = Waiter("alone0000001", new(3, 1024));
        (run.Arbitrated, run.Exclusive) = (true, true);
        Store.Save(run);
        Assert.Equal(Arbiter.Outcome.Done, Arbiter.Pass("q", null, TimeSpan.FromSeconds(10)));
        var after = Store.Load(run.Id)!;
        Assert.Null(after.AdmittedUtc);
        Assert.DoesNotContain("other surface", after.Waiting?.Gate ?? "");
    }
}
