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

    public LoneRunPeerTests()
    {
        Environment.SetEnvironmentVariable("TMAN_HOME", _home.Path);
        Environment.SetEnvironmentVariable(Runner.ParentIdEnvVar, null);
    }

    public void Dispose()
    {
        Admission.StarvationBound = _prevBound;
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
            var run = Waiter("runreplay001", Big);
            run.QueuedUtc = start;
            // a hold it cannot outwait is admitted: only starvation lets a run start beside it
            var hold = Waiter("holdreplay01", Small, hold: true);
            hold.State = RunState.Running;
            hold.AdmittedUtc = start;
            bool Admits() => Admission.Admits(run, Two, Big, false, [run, hold], [hold], null);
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
}
