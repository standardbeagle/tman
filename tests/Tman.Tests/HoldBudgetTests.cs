using Tman;
using Xunit;

namespace Tman.Tests;

/// <summary>
/// Holds are admitted within the budget. beagle-ab 2026-12-12: the default queue, 6 cores effective,
/// had 22 cores booked. A hold past the starvation bound was admitted whatever it cost as long as
/// only holds were admitted — so every hold that got in that way let the next one in too — and a
/// <c>--running</c> hold was admitted on its slot alone, with nothing after it held back.
/// </summary>
[Collection("cwd")]
public class HoldBudgetTests : IDisposable
{
    readonly TempDir _home = new();
    readonly string? _prevHome = Environment.GetEnvironmentVariable("TMAN_HOME");
    readonly string? _prevParent = Environment.GetEnvironmentVariable(Runner.ParentIdEnvVar);
    readonly Func<Host.Usage?> _prevHost = Admission.MeasureHost;
    readonly TimeSpan _prevBound = Admission.StarvationBound;

    public HoldBudgetTests()
    {
        Environment.SetEnvironmentVariable("TMAN_HOME", _home.Path);
        Environment.SetEnvironmentVariable(Runner.ParentIdEnvVar, null);
        Admission.MeasureHost = () => new Host.Usage(0, 0);
    }

    public void Dispose()
    {
        Admission.MeasureHost = _prevHost;
        Admission.StarvationBound = _prevBound;
        Environment.SetEnvironmentVariable("TMAN_HOME", _prevHome);
        Environment.SetEnvironmentVariable(Runner.ParentIdEnvVar, _prevParent);
        _home.Dispose();
    }

    static readonly NamedQueue Four = new("q", Cores: 4, MemMb: 4096, TimeSpan.FromHours(1), 1, 1024);

    static RunRecord Record(string id, Admission.AdmissionCost cost, bool hold = false, bool running = false,
        bool exclusive = false, bool service = false, bool starving = false)
    {
        var me = ProcUtil.OwnStart();
        return new RunRecord
        {
            Id = id, Command = "/bin/sh", Args = [], Group = "g@" + id, State = RunState.Queued, Queue = "q",
            Hold = hold, HeldRunning = running, Exclusive = exclusive, Service = service,
            AdmittedCores = cost.Cores, AdmittedMemMb = cost.MemMb,
            QueuedUtc = DateTime.UtcNow - (starving ? TimeSpan.FromMinutes(2) : TimeSpan.Zero),
            StartedUtc = DateTime.UtcNow, HeartbeatUtc = DateTime.UtcNow, Cwd = "/tmp",
            Pid = Environment.ProcessId, ChildStartUtc = me.Utc, ChildStartTicks = me.Ticks,
            RunnerPid = Environment.ProcessId, RunnerStartUtc = me.Utc, RunnerStartTicks = me.Ticks,
        };
    }

    static Admission.AdmissionCost Booked(List<RunRecord> admitted)
    {
        var costs = admitted.Select(Admission.ChargeOf).ToList();
        return new Admission.AdmissionCost(costs.Sum(c => c.Cores), costs.Sum(c => c.MemMb));
    }

    static bool Within(Admission.AdmissionCost c, NamedQueue q) => c.Cores <= q.Cores && c.MemMb <= q.MemMb;

    [UnixFact("writes records this process's runner owns")]
    public async Task HoldsPastTheStarvationBound_DoNotStack_AndARunningHoldHoldsTheRestBack()
    {
        // the beagle-ab repro (tmanrepro/repro.sh), in a 2-core queue: two 2-core holds and a
        // 2-core `--running` hold ended with 6 cores booked
        _home.WriteFile("tman.kdl", "queue \"q\" {\n    cores 2\n    mem 2g\n}\n");
        var q = Config.Queue("q") with { Timeout = TimeSpan.FromMilliseconds(700) };
        Admission.StarvationBound = TimeSpan.FromMilliseconds(100);
        var cost = new Admission.AdmissionCost(2, 512);

        var a = Runner.NewRecord("hold", [], new Caps(), "a", null, "a@/a", "/tmp");
        a.Hold = true;
        Assert.True(await Admission.ClaimAdmission(a, q, cost, false, null, null, default), "a hold on an empty queue");

        // waits past the bound, beside only a hold, and still does not fit: it is not admitted
        var b = Runner.NewRecord("hold", [], new Caps(), "b", null, "b@/b", "/tmp");
        b.Hold = true;
        Assert.False(await Admission.ClaimAdmission(b, q, cost, false, null, null, default),
            "a hold past the starvation bound was admitted on top of another hold, over the budget");

        // a hold of work already running is never refused, and books what it holds
        var c = Runner.NewRecord("hold", [], new Caps(), "c", null, "c@/c", "/tmp");
        c.Hold = true;
        c.HeldRunning = true;
        Assert.True(await Admission.ClaimAdmission(c, q, cost, false, null, null, default), "a running hold was refused");
        var admitted = Admission.AdmittedRuns("q", Store.LoadAll());
        Assert.Equal(4, Booked(admitted).Cores);

        // over budget now, so nothing else gets in — not a hold, not a finite run past the bound
        var d = Runner.NewRecord("go", ["test"], new Caps(), "d", null, "d@/d", "/tmp");
        Assert.False(await Admission.ClaimAdmission(d, q, new Admission.AdmissionCost(1, 256), false, null, null, default),
            "a run past the bound was admitted to a queue a running hold had taken over its budget");

        foreach (var r in admitted)
        {
            r.State = RunState.Killed;
            r.KillReason = "test";
            Store.Save(r);
        }
        var e = Runner.NewRecord("hold", [], new Caps(), "e", null, "e@/e", "/tmp");
        e.Hold = true;
        Assert.True(await Admission.ClaimAdmission(e, q, cost, false, null, null, default), "the emptied queue admits the next hold");
    }

    [Fact]
    public void AHoldPastTheBound_StillStartsAlone_BesideOutsideLoad()
    {
        // outside load can stay high for hours; on an otherwise empty queue starvation still admits a hold
        Admission.StarvationBound = TimeSpan.FromMinutes(1);
        var outside = new Admission.AdmissionCost(3, 3072);
        var cost = new Admission.AdmissionCost(2, 1024);
        var fresh = Record("holdfresh001", cost, hold: true);
        Assert.False(Admission.Admits(fresh, Four, cost, false, [fresh], [], outside));
        var starving = Record("holdstarve01", cost, hold: true, starving: true);
        Assert.True(Admission.Admits(starving, Four, cost, false, [starving], [], outside));
    }

    [Fact]
    public void AHoldWaitingPastTheBound_IsPassedByARunThatFits()
    {
        // the run that fits may be the admitted hold's own work: if a waiting hold made it wait, the
        // hold would wait on itself until the queue-timeout
        Admission.StarvationBound = TimeSpan.FromMinutes(1);
        var admittedHold = Record("holdadmit001", new Admission.AdmissionCost(2, 1024), hold: true);
        admittedHold.AdmittedUtc = DateTime.UtcNow;
        var waiting = Record("holdwait0001", new Admission.AdmissionCost(3, 1024), hold: true, starving: true);
        var small = Record("smallrun0001", new Admission.AdmissionCost(1, 512));
        Assert.True(Admission.Admits(small, Four, new Admission.AdmissionCost(1, 512), false,
            [admittedHold, waiting, small], [admittedHold], null), "a run that fits waited behind a hold that does not");
    }

    /// <summary>
    /// The invariant, over a long random sequence of admissions and departures of every kind: nothing
    /// is admitted to a queue already over its budget but a running hold; a hold never takes the
    /// queue over budget except alone on an empty queue; and anything else takes it over at most once
    /// (a lone oversized run, or one run past the bound beside holds and services it cannot drain).
    /// </summary>
    [Fact]
    public void BookedStaysWithinTheBudget_AtEveryAdmission_ButForOneOversizedEntryOrARunningHold()
    {
        Admission.StarvationBound = TimeSpan.FromMinutes(1);
        var rng = new Random(20261212);
        var admitted = new List<RunRecord>();
        double[] sizes = [0.5, 1, 2, 3, 5];
        int admissions = 0, holdAdmissions = 0, overByStarvation = 0;
        for (var step = 0; step < 4000; step++)
        {
            if (admitted.Count > 0 && rng.NextDouble() < 0.3)
            {
                admitted.RemoveAt(rng.Next(admitted.Count));
                continue;
            }
            var size = sizes[rng.Next(sizes.Length)];
            var cost = new Admission.AdmissionCost(size, (long)(size * 1024));
            var kind = rng.Next(5);
            var c = Record($"cand{step:D8}", cost,
                hold: kind is 1 or 2, running: kind == 2, exclusive: kind == 3, service: kind == 4,
                starving: rng.NextDouble() < 0.6);
            Admission.AdmissionCost? outside = rng.NextDouble() < 0.5 ? null : new Admission.AdmissionCost(rng.Next(0, 4), 512);
            if (!Admission.Admits(c, Four, cost, c.Exclusive, [.. admitted, c], admitted, outside)) continue;

            admissions++;
            var before = Booked(admitted);
            var after = new Admission.AdmissionCost(before.Cores + cost.Cores, before.MemMb + cost.MemMb);
            if (!c.HeldRunning)
            {
                Assert.True(admitted.Count == 0 || Within(before, Four),
                    $"step {step}: {Describe(c)} admitted to a queue already over budget ({before.Cores} cores booked of {Four.Cores})");
                if (c.Hold)
                {
                    holdAdmissions++;
                    Assert.True(admitted.Count == 0 || Within(after, Four),
                        $"step {step}: {Describe(c)} took the queue over budget beside {admitted.Count} admitted ({after.Cores} cores of {Four.Cores})");
                }
                else if (admitted.Count > 0 && !Within(after, Four)) overByStarvation++;
            }
            c.State = RunState.Running;
            c.AdmittedUtc = DateTime.UtcNow;
            admitted.Add(c);
        }
        // the sequence exercised what it checks
        Assert.True(admissions > 500, $"only {admissions} admissions");
        Assert.True(holdAdmissions > 100, $"only {holdAdmissions} hold admissions");
        Assert.True(overByStarvation > 0, "no run past the bound started beside undrainable work over the budget");
    }

    static string Describe(RunRecord r) =>
        $"{(r.HeldRunning ? "running hold" : r.Hold ? "hold" : r.Exclusive ? "exclusive run" : r.Service ? "service" : "run")} " +
        $"of {r.AdmittedCores} cores{(DateTime.UtcNow - r.QueuedUtc >= Admission.StarvationBound ? " past the bound" : "")}";
}
