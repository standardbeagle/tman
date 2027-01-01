using System.Text.Json;
using Tman;
using Xunit;

namespace Tman.Tests;

/// <summary>
/// `--reserve`: a large waiter drains its queue at once instead of after the starvation bound. No later
/// run is admitted ahead of it unless its history says it ends before the reserver could start anyway;
/// one reservation per queue; it ends with the waiter (admitted, cancelled, killed, owner gone) and
/// lapses after <see cref="Admission.MaxReservationWait"/>. Records stand in for runs tman did not
/// start: their runner is this test process, so the queue sees them live.
/// </summary>
[Collection("cwd")]
[Trait("Tier", "long")]
public class ReservationTests : IDisposable
{
    readonly TempDir _home = new();
    readonly string? _prevHome = Environment.GetEnvironmentVariable("TMAN_HOME");
    readonly string? _prevParent = Environment.GetEnvironmentVariable(Runner.ParentIdEnvVar);
    readonly TimeSpan _prevBound = Admission.StarvationBound;
    readonly TimeSpan _prevMaxWait = Admission.MaxReservationWait;
    readonly NamedQueue _q;

    public ReservationTests()
    {
        Environment.SetEnvironmentVariable("TMAN_HOME", _home.Path);
        Environment.SetEnvironmentVariable(Runner.ParentIdEnvVar, null);
        _home.WriteFile("tman.kdl", "queue \"q\" {\n    cores 8\n    mem 8g\n}\n");
        // short enough that a refused claim ends quickly; every refusal below is a verdict, not a race
        _q = Config.Queue("q") with { Timeout = TimeSpan.FromMilliseconds(600) };
    }

    public void Dispose()
    {
        Admission.StarvationBound = _prevBound;
        Admission.MaxReservationWait = _prevMaxWait;
        Environment.SetEnvironmentVariable("TMAN_HOME", _prevHome);
        Environment.SetEnvironmentVariable(Runner.ParentIdEnvVar, _prevParent);
        _home.Dispose();
    }

    static History.Prediction Lasting(double medianSeconds, double p90Seconds) =>
        new() { Key = "k", Source = "key", Runs = 5, MedianWallSeconds = medianSeconds, WallSeconds = p90Seconds };

    /// <summary>An admitted finite run, predicted (when given) to end <paramref name="median"/> after its admission.</summary>
    RunRecord Occupy(string id, double cores, long memMb, TimeSpan? median = null, bool hold = false)
    {
        var me = ProcUtil.OwnStart();
        var r = new RunRecord
        {
            Id = id, Name = id, Command = "/bin/sh", Args = [], Group = id + "@" + _home.Path, State = RunState.Running,
            Hold = hold, Queue = "q", AdmittedUtc = DateTime.UtcNow, AdmittedCores = cores, AdmittedMemMb = memMb,
            QueuedUtc = DateTime.UtcNow, StartedUtc = DateTime.UtcNow, HeartbeatUtc = DateTime.UtcNow,
            Cwd = "/tmp", Pid = Environment.ProcessId, ChildStartUtc = me.Utc, ChildStartTicks = me.Ticks,
            RunnerPid = Environment.ProcessId, RunnerStartUtc = me.Utc, RunnerStartTicks = me.Ticks,
            Prediction = median is { } m ? Lasting(m.TotalSeconds, m.TotalSeconds * 1.5) : null,
        };
        Store.Save(r);
        return r;
    }

    /// <summary>A live waiter that joined <paramref name="joinedAgo"/> ago.</summary>
    RunRecord Wait(string id, double cores, long memMb, TimeSpan joinedAgo, bool reserve = false,
        DateTime? reservedUtc = null, int? runnerPid = null, bool exclusive = false)
    {
        var me = ProcUtil.OwnStart();
        var r = new RunRecord
        {
            Id = id, Name = id, Command = "/bin/sh", Args = [], Group = id + "@" + _home.Path, State = RunState.Queued,
            Queue = "q", AdmittedCores = cores, AdmittedMemMb = memMb, Reserve = reserve, ReservedUtc = reservedUtc,
            Exclusive = exclusive, QueuedUtc = DateTime.UtcNow - joinedAgo, StartedUtc = DateTime.UtcNow,
            HeartbeatUtc = DateTime.UtcNow, Cwd = "/tmp", Pid = 0,
            RunnerPid = runnerPid ?? Environment.ProcessId, RunnerStartUtc = me.Utc, RunnerStartTicks = me.Ticks,
        };
        Store.Save(r);
        return r;
    }

    void Clear(string id)
    {
        var r = Store.Load(id)!;
        r.State = RunState.Killed;
        r.KillReason = "test";
        Store.Save(r);
    }

    /// <summary>A newcomer costing 1 core and 512 MB, predicted (when given) to take <paramref name="p90"/>.</summary>
    static RunRecord Small(string name, TimeSpan? p90 = null)
    {
        var r = Runner.NewRecord("go", ["test"], new Caps(), name, null, name + "@/s", "/tmp");
        if (p90 is { } d) r.Prediction = Lasting(d.TotalSeconds / 2, d.TotalSeconds);
        return r;
    }

    Task<bool> Claim(RunRecord r, double cores = 1, long memMb = 512, bool reserve = false, bool exclusive = false) =>
        Admission.ClaimAdmission(r, _q, new Admission.AdmissionCost(cores, memMb), exclusive, null, null, default, reserve: reserve);

    // ---- a head that does not fit (build runner, 2026-12-15: 25 cores and 6.5 GB free, eight runs waiting) ----

    Admission.AdmissionCost CostOf(string id) => Admission.CostOf(Store.Load(id)!);

    bool AdmitsNow(string id, NamedQueue? queue = null)
    {
        var all = Store.LoadLive();
        return Admission.Admits(all.Single(r => r.Id == id), queue ?? _q, CostOf(id), false, all, Admission.AdmittedRuns("q", all), null);
    }

    [UnixFact("writes records this process's runner owns")]
    public void RunsThatFit_PassAHeadThatDoesNot_UntilItHasWaitedFifteenMinutes()
    {
        Assert.Equal(TimeSpan.FromMinutes(15), Admission.BackfillUntil(_q));
        Occupy("admitted0001", cores: 2, memMb: 5000);
        foreach (var (minutes, passes) in new[] { (4, true), (6, true), (14, true), (16, false) })
        {
            Wait("head00000001", cores: 2, memMb: 6000, joinedAgo: TimeSpan.FromMinutes(minutes));
            Wait("later0000001", cores: 1, memMb: 500, joinedAgo: TimeSpan.FromMinutes(3));
            Wait("reserver0001", cores: 1, memMb: 500, joinedAgo: TimeSpan.FromMinutes(2), reserve: true);
            Assert.False(AdmitsNow("head00000001"));
            Assert.True(passes == AdmitsNow("later0000001"), $"a later run, head waiting {minutes} min");
            Assert.True(passes == AdmitsNow("reserver0001"), $"a reserver, head waiting {minutes} min");
        }
        // and once there is room the head goes first, however long it waited
        Clear("admitted0001");
        Assert.True(AdmitsNow("head00000001"));
        Assert.False(AdmitsNow("later0000001"));
    }

    [UnixFact("writes records this process's runner owns")]
    public void BackfillUntil_IsTheMachinesToSet_AndNeverUnderTheStarvationBound()
    {
        Occupy("admitted0001", cores: 2, memMb: 5000);
        Wait("head00000001", cores: 2, memMb: 6000, joinedAgo: TimeSpan.FromMinutes(6));
        Wait("later0000001", cores: 1, memMb: 500, joinedAgo: TimeSpan.FromMinutes(3));
        foreach (var (set, passes) in new[] { ("10m", true), ("5m", false), ("1s", false) })
        {
            _home.WriteFile("tman.kdl", $"scheduler {{\n    backfill-until \"{set}\"\n}}\nqueue \"q\" {{\n    cores 8\n    mem 8g\n}}\n");
            Assert.True(passes == AdmitsNow("later0000001", Config.Queue("q")), set);
        }
        _home.WriteFile("tman.kdl", "scheduler {\n    backfill-until \"soon\"\n}\n");
        Assert.Throws<FormatException>(() => Config.MachineSamples());
    }

    [UnixFact("writes records this process's runner owns")]
    public void AReserverThatFits_BehindAHeadThatDoesNot_NamesIt_AndDoesNotSayAnyMoment()
    {
        Occupy("admitted0001", cores: 2, memMb: 5000, median: TimeSpan.FromMinutes(20));
        Wait("head00000001", cores: 2, memMb: 6000, joinedAgo: TimeSpan.FromMinutes(16));
        Wait("reserver0001", cores: 1, memMb: 500, joinedAgo: TimeSpan.FromMinutes(2), reserve: true);
        var (all, now) = (Store.LoadLive(), DateTime.UtcNow);
        var info = Admission.ReservationOf(_q, all, null, null, now)!;
        Assert.Equal("reserver0001", info.Holder.Id);
        Assert.Equal("head00000001", info.Behind?.Id);
        Assert.InRange((info.Eta!.Value - now).TotalMinutes, 18, 21);
        var says = Admission.DescribeReservation(info, info.Holder, "q", now);
        Assert.Contains("waits behind head00000001", says);
        Assert.DoesNotContain("any moment", says);
        // with nobody ahead it is as it was
        Clear("head00000001");
        Assert.Null(Admission.ReservationOf(_q, Store.LoadLive(), null, null, now)!.Behind);
    }

    // ---- a reservation drains the queue at once ----

    [UnixFact("writes records this process's runner owns")]
    public async Task AReservation_BlocksALaterRunThatFits_UntilTheReserverStarts()
    {
        Occupy("finite000001", cores: 4, memMb: 4096);
        var reserver = Wait("reserver0001", cores: 8, memMb: 8192, joinedAgo: TimeSpan.FromSeconds(1), reserve: true);

        // the newcomer fits beside the admitted run, and without the reservation it would be admitted
        // ahead of the larger waiter (AdmissionBudgetTests covers that gap-fill)
        Assert.False(await Claim(Small("small")), "a later run that fits was admitted ahead of a reservation");

        Clear("finite000001");
        Assert.True(await Claim(reserver, cores: 8, memMb: 8192, reserve: true), "the reserver did not start once the queue drained");
        Assert.NotNull(reserver.AdmittedUtc);
    }

    [UnixFact("writes records this process's runner owns")]
    public async Task WithoutReserve_TheSameLaterRun_FillsTheGap()
    {
        // the control for the test above: the same queue and waiter, but no reservation
        Occupy("finite000001", cores: 4, memMb: 4096);
        Wait("largewait001", cores: 8, memMb: 8192, joinedAgo: TimeSpan.FromSeconds(1));
        Assert.True(await Claim(Small("small")));
    }

    [UnixFact("writes records this process's runner owns")]
    public async Task AReservation_IsReleased_WhenTheReserverIsCancelled()
    {
        Occupy("finite000001", cores: 4, memMb: 4096);
        Wait("reserver0001", cores: 8, memMb: 8192, joinedAgo: TimeSpan.FromSeconds(1), reserve: true);
        Assert.NotNull(Admission.ReservationHolder("q", Store.LoadAll()));

        Clear("reserver0001");
        Assert.Null(Admission.ReservationHolder("q", Store.LoadAll()));
        Assert.True(await Claim(Small("small")), "a cancelled reservation still held the queue");
    }

    [UnixFact("writes records this process's runner owns")]
    public async Task AReservation_IsReleased_WhenItsOwnerDies()
    {
        Occupy("finite000001", cores: 4, memMb: 4096);
        // a waiter whose runner is gone (killed outright, or a hold whose owner died) holds nothing
        Wait("reserver0001", cores: 8, memMb: 8192, joinedAgo: TimeSpan.FromSeconds(1), reserve: true, runnerPid: 2_000_000_000);
        Assert.Null(Admission.ReservationHolder("q", Store.LoadAll()));
        Assert.True(await Claim(Small("small")), "a dead reserver still held the queue");
    }

    [UnixFact("writes records this process's runner owns")]
    public async Task AReservation_Lapses_AfterTheMaxWait_AndNoLongerHoldsTheQueue()
    {
        Admission.MaxReservationWait = TimeSpan.FromMilliseconds(200);
        // backfill-until 30 s: the reserver below is past its lapse and well short of backfill-until, so nothing drains for it
        // (past backfill-until it drains as any waiter does: the next test)
        Admission.StarvationBound = TimeSpan.FromSeconds(10);
        Occupy("finite000001", cores: 4, memMb: 4096);
        Wait("reserver0001", cores: 8, memMb: 8192, joinedAgo: TimeSpan.FromSeconds(1), reserve: true,
            reservedUtc: DateTime.UtcNow - TimeSpan.FromSeconds(1));
        Assert.Null(Admission.ReservationHolder("q", Store.LoadAll()));
        Assert.True(await Claim(Small("small")), "a lapsed reservation still held the queue");
    }

    // docs/design/scheduling.md §3, S1: a lapsed reserver used to drain nothing, ever, so a big run that asked for priority ended below a
    // plain waiter of the same age. Past backfill-until it now drains as any waiter does: only a run that ends before it could start passes.
    [UnixFact("writes records this process's runner owns")]
    public async Task ALapsedReserver_PastBackfillUntil_DrainsAsAnyWaiterOfItsAgeDoes()
    {
        Admission.MaxReservationWait = TimeSpan.FromMilliseconds(200);
        Occupy("finite000001", cores: 4, memMb: 4096, median: TimeSpan.FromMinutes(10));
        Wait("reserver0001", cores: 8, memMb: 8192, joinedAgo: TimeSpan.FromMinutes(20), reserve: true,
            reservedUtc: DateTime.UtcNow - TimeSpan.FromSeconds(1));
        Assert.Null(Admission.ReservationHolder("q", Store.LoadAll()));
        Assert.False(await Claim(Small("suite")), "a run of no history passed a lapsed reserver twenty minutes in line");
        Assert.True(await Claim(Small("lint", p90: TimeSpan.FromSeconds(10))), "a ten-second run waited behind a drain of ten minutes");
    }

    [UnixFact("writes records this process's runner owns")]
    public async Task TheHolder_StampsWhenItsReservationBegan_AndSaysItLapsed()
    {
        Admission.MaxReservationWait = TimeSpan.FromMilliseconds(300);
        Occupy("finite000001", cores: 4, memMb: 4096);
        var reserver = Small("big");
        var stderr = new StringWriter();
        var prevErr = Console.Error;
        Console.SetError(stderr);
        try
        {
            var claim = Admission.ClaimAdmission(reserver, _q with { Timeout = TimeSpan.FromSeconds(2) },
                new Admission.AdmissionCost(8, 8192), false, null, null, default, reserve: true);
            // past the lapse, any queue event has the waiter judge again rather than park to its timeout
            await Task.WhenAny(claim, Task.Delay(700));
            Store.TouchQueue(Admission.QueueKey("q"));
            Assert.False(await claim.WaitAsync(TimeSpan.FromSeconds(10)));
        }
        finally { Console.SetError(prevErr); }
        Assert.NotNull(reserver.ReservedUtc);
        var said = stderr.ToString();
        Assert.Contains("holding the reservation in 'q'", said);
        Assert.Contains("waiting on 1 admitted run(s): finite000001", said);
        Assert.Contains("reservation in 'q' lapsed after", said);
    }

    // ---- a large run reserves without asking (`promise-share`, scheduling.md §15) ----

    static History.Prediction Needs(double cores, long memMb, string source = "key") =>
        new() { Key = "k", Source = source, Runs = 5, Cores = cores, MemMb = memMb, MedianWallSeconds = 300, WallSeconds = 450 };

    [Theory]
    [InlineData("key", 1, 3000, 1, 3000, true)]         // a third of 8g is 2703 MB
    [InlineData("shape", 3, 500, 3, 500, true)]         // by cores alone
    [InlineData("key", 1, 2700, 1, 2700, false)]
    [InlineData("work", 1, 3000, 1, 3000, true)]        // the same command in its repository, no labels
    [InlineData("pooled", 6, 6000, 6, 6000, false)]     // other work's history
    [InlineData("few", 6, 6000, 6, 6000, false)]
    [InlineData("key", 1, 1000, 6, 6000, false)]        // a large ask over a small history
    [InlineData("key", 6, 6000, 1, 1000, false)]        // booked smaller than its history
    public void ARun_ReservesForItsSize_ByItsOwnHistoryAndWhatItBooks(string source, double needCores, long needMb, double cores, long memMb, bool reserves)
    {
        var q = _q with { PromiseShare = 0.33 };
        var run = Small("suite");
        run.Prediction = Needs(needCores, needMb, source);
        var cost = new Admission.AdmissionCost(cores, memMb);
        Assert.Equal(reserves, Admission.ReservesBySize(run, cost, q));
        Assert.False(Admission.ReservesBySize(run, cost, _q), "without the setting nothing reserves by itself");
        Assert.False(Admission.ReservesBySize(run, cost with { Slots = 1 }, q));
        foreach (var set in new Action<RunRecord>[] { r => r.Hold = true, r => r.Service = true, r => r.Exclusive = true, r => r.Prediction = null })
        {
            var other = Small("other");
            other.Prediction = Needs(needCores, needMb, source);
            set(other);
            Assert.False(Admission.ReservesBySize(other, cost, q));
        }
    }

    [UnixFact("writes records this process's runner owns")]
    public async Task ALargeRun_ThatDidNotAsk_DrainsItsQueueFromTheMomentItJoins()
    {
        Occupy("finite000001", cores: 4, memMb: 4096, median: TimeSpan.FromMinutes(10));
        var big = Small("suite");
        big.Prediction = Needs(8, 8000);
        Assert.False(await Admission.ClaimAdmission(big, _q with { PromiseShare = 0.33 }, new Admission.AdmissionCost(8, 8000), false, null, null, default));
        Assert.True(big is { Reserve: true, ReservedBySize: true, ReservedUtc: not null });

        // the same run, waiting still; it leaves no room for another beside it
        Wait("large0000001", cores: 8, memMb: 8000, joinedAgo: TimeSpan.FromSeconds(1), reserve: big.Reserve);
        Assert.False(await Claim(Small("later")), "a run of no history passed a large run a second in line");
        Assert.True(await Claim(Small("lint", p90: TimeSpan.FromSeconds(10))), "a ten-second run waited behind a drain of ten minutes");
    }

    /// <summary>A reservation holds only runs that joined after its holder, and only until the holder is past backfill-until, when it drains anyway: large
    /// runs in a row add at most that to a small run's wait (tests/Statewalk/models/reservers-in-turn.kdl).</summary>
    [UnixFact("writes records this process's runner owns")]
    public void LargeRunsInARow_HoldASmallOneOnlyWhileOneThatJoinedBeforeItIsYoung()
    {
        Occupy("admitted0001", cores: 2, memMb: 5000);
        bool SmallStarts(int firstAgo, int secondAgo, bool reserve, long largeMb = 8000)
        {
            foreach (var (id, ago) in new[] { ("large0000001", firstAgo), ("large0000002", secondAgo) })
                Wait(id, cores: 2, memMb: largeMb, joinedAgo: TimeSpan.FromMinutes(ago), reserve: reserve);
            Wait("small0000001", cores: 1, memMb: 500, joinedAgo: TimeSpan.FromMinutes(3));
            return AdmitsNow("small0000001");
        }
        Assert.True(SmallStarts(2, 1, reserve: true), "held by reservations of runs that joined after it");
        Assert.False(SmallStarts(5, 4, reserve: true));
        Assert.True(SmallStarts(5, 4, reserve: false));
        Assert.True(SmallStarts(5, 4, reserve: true, largeMb: 6000), "it fits beside the reserver, which starts no later for it");
        // the first is past backfill-until: the reservations no longer make a difference
        Assert.False(SmallStarts(16, 4, reserve: true));
        Assert.False(SmallStarts(16, 4, reserve: false));
    }

    [UnixFact("writes records this process's runner owns")]
    public void AnExclusiveRun_WaitsForAReservationMadeForSize_UpToTheStarvationBound()
    {
        Occupy("agenthold001", cores: 1, memMb: 512, hold: true);
        bool ExclusiveStarts(int minutes, bool bySize)
        {
            var big = Wait("large0000001", cores: 8, memMb: 8192, joinedAgo: TimeSpan.FromMinutes(minutes + 1), reserve: true);
            big.ReservedBySize = bySize;
            Store.Save(big);
            Wait("audit0000001", cores: 1, memMb: 512, joinedAgo: TimeSpan.FromMinutes(minutes), exclusive: true);
            var all = Store.LoadLive();
            return Admission.Admits(all.Single(r => r.Id == "audit0000001"), _q, CostOf("audit0000001"), true, all, Admission.AdmittedRuns("q", all), null);
        }
        Assert.False(ExclusiveStarts(4, bySize: true));
        Assert.True(ExclusiveStarts(6, bySize: true));
        Assert.False(ExclusiveStarts(6, bySize: false), "a reservation somebody asked for holds it to its end");
    }

    [UnixFact("writes records this process's runner owns")]
    public async Task ARunThatAsked_IsNotMarkedAsReservedForItsSize()
    {
        Occupy("finite000001", cores: 4, memMb: 4096);
        var big = Small("suite");
        big.Prediction = Needs(6, 6000);
        Assert.False(await Admission.ClaimAdmission(big, _q with { PromiseShare = 0.33 }, new Admission.AdmissionCost(6, 6000), false, null, null, default, reserve: true));
        Assert.True(big is { Reserve: true, ReservedBySize: false });
    }

    [Theory]
    [InlineData("0.33", 0.33)]
    [InlineData("0.2", 0.2)]
    [InlineData("off", null)]
    [InlineData("0.1", -1.0)]
    [InlineData("1", -1.0)]
    [InlineData("NaN", -1.0)]
    [InlineData("33%", -1.0)]
    public void APromiseShare_IsAShareOfTheBudget_OrOff(string value, double? share)
    {
        _home.WriteFile("tman.kdl", $"queue \"q\" {{ cores 8; mem \"8g\" }}\nscheduler {{ promise-share \"{value}\" }}\n");
        if (share < 0) Assert.Contains("promise-share", Assert.Throws<FormatException>(() => Config.MachineQueues()).Message);
        else Assert.Equal(share, Config.Queue("q").PromiseShare);
    }

    // ---- one reservation per queue ----

    [UnixFact("writes records this process's runner owns")]
    public async Task OnlyOneReservationPerQueue_TheNextReserverTakesItWhenTheFirstEnds()
    {
        Occupy("finite000001", cores: 4, memMb: 4096);
        Wait("reserver0001", cores: 8, memMb: 8192, joinedAgo: TimeSpan.FromSeconds(2), reserve: true);
        Wait("reserver0002", cores: 6, memMb: 6144, joinedAgo: TimeSpan.FromSeconds(1), reserve: true);
        Assert.Equal("reserver0001", Admission.ReservationHolder("q", Store.LoadAll())?.Id);

        // the second reserver waits in arrival order: it fits beside the admitted run no more than the
        // first, and a reserver behind a reservation is an ordinary waiter
        var third = Wait("reserver0003", cores: 1, memMb: 512, joinedAgo: TimeSpan.Zero, reserve: true);
        Assert.False(await Claim(third, reserve: true), "a later reserver was admitted ahead of the reservation");

        Clear("reserver0001");
        Assert.Equal("reserver0002", Admission.ReservationHolder("q", Store.LoadAll())?.Id);
    }

    [UnixFact("writes records this process's runner owns")]
    public async Task AnExclusiveRun_DoesNotStartAheadOfAnEarlierReservation()
    {
        // only a hold is admitted: an exclusive run would start now, and hold the queue the
        // reservation drains for
        Occupy("agenthold001", cores: 1, memMb: 512, hold: true);
        Wait("reserver0001", cores: 8, memMb: 8192, joinedAgo: TimeSpan.FromSeconds(1), reserve: true);
        Assert.False(await Claim(Small("audit"), exclusive: true), "an exclusive run started ahead of a reservation");
    }

    static (string?, string?) Head(JsonElement q) =>
        (q.GetProperty("drainingFor").GetProperty("id").GetString(), q.GetProperty("drainingFor").GetProperty("reason").GetString());

    [Fact]
    public void AQueueThatDrainsForARunPastBackfillUntil_NamesTheFirstOfThem_AndOneThatDoesNotDrainNamesNobody()
    {
        Occupy("finite000001", cores: 8, memMb: 8192, median: TimeSpan.FromMinutes(10));
        Wait("youngwait001", cores: 8, memMb: 8192, joinedAgo: TimeSpan.FromMinutes(1));
        Assert.Equal(JsonValueKind.Null, Report(out var quiet).GetProperty("drainingFor").ValueKind);
        Assert.DoesNotContain("draining for", quiet);

        Wait("oldwait00001", cores: 8, memMb: 8192, joinedAgo: TimeSpan.FromMinutes(31));
        Wait("oldwait00002", cores: 8, memMb: 8192, joinedAgo: TimeSpan.FromMinutes(20));
        var q = Report(out var text);
        Assert.True(q.GetProperty("draining").GetBoolean());
        Assert.Equal(("oldwait00001", "past-backfill-until"), Head(q));
        Assert.InRange(q.GetProperty("drainingFor").GetProperty("inLineSeconds").GetDouble(), 1860, 1920);
        Assert.Contains("draining for oldwait00001 (oldwait00001): in line for 31m", text);
    }

    [Fact]
    public void AnEarlierDrainer_IsNamedBeforeTheReservation_ThatDoesNotPassIt()
    {
        Occupy("finite000001", cores: 8, memMb: 8192, median: TimeSpan.FromMinutes(10));
        Wait("oldwait00001", cores: 8, memMb: 8192, joinedAgo: TimeSpan.FromMinutes(31));
        Wait("reserver0001", cores: 8, memMb: 8192, joinedAgo: TimeSpan.FromMinutes(2), reserve: true);
        Assert.Equal(("oldwait00001", "past-backfill-until"), Head(Report(out var text)));
        Assert.Contains("draining for oldwait00001 (oldwait00001)", text);
        Assert.Contains("draining for a reservation by reserver0001", text);
    }

    [Fact]
    public void AWaiterThatHoldsNobodyBackHere_IsNotNamed()
    {
        Occupy("finite000001", cores: 8, memMb: 8192, median: TimeSpan.FromMinutes(10));
        var other = Wait("otherqueue01", cores: 8, memMb: 8192, joinedAgo: TimeSpan.FromMinutes(40));
        (other.Queue, other.AlsoQueues) = ("elsewhere", [new() { Name = "q", Slots = 1 }]);
        Store.Save(other);
        var held = Wait("classheld001", cores: 8, memMb: 8192, joinedAgo: TimeSpan.FromMinutes(35));
        held.Waiting = new() { Class = "heavy" };
        Store.Save(held);
        var q = Report(out var text);
        Assert.Equal(JsonValueKind.Null, q.GetProperty("drainingFor").ValueKind);
        Assert.False(q.GetProperty("draining").GetBoolean());
        Assert.DoesNotContain("draining for", text);

        Wait("exclusive001", cores: 1, memMb: 1024, joinedAgo: TimeSpan.FromMinutes(7), exclusive: true);
        Assert.Equal(("exclusive001", "past-starvation-bound"), Head(Report(out text)));
        Assert.Contains("past the starvation bound (", text);
    }

    [Fact]
    public void AReservationItsClassHolds_PassesToTheNextReserver_AndDrainsNothingAlone()
    {
        Occupy("finite000001", cores: 8, memMb: 8192, median: TimeSpan.FromMinutes(10));
        var held = Wait("classheld001", cores: 8, memMb: 8192, joinedAgo: TimeSpan.FromMinutes(3), reserve: true);
        held.Waiting = new() { Class = "heavy" };
        Store.Save(held);
        Wait("reserver0002", cores: 8, memMb: 8192, joinedAgo: TimeSpan.FromMinutes(2), reserve: true);
        var q = Report(out var text);
        Assert.True(q.GetProperty("draining").GetBoolean());
        Assert.Equal(("reserver0002", "reservation"), Head(q));
        Assert.Contains("draining for a reservation by reserver0002", text);

        Clear("reserver0002");
        q = Report(out text);
        Assert.False(q.GetProperty("draining").GetBoolean());
        Assert.Equal(JsonValueKind.Null, q.GetProperty("reservation").ValueKind);
        Assert.DoesNotContain("draining for", text);
    }

    static JsonElement Report(out string said)
    {
        var now = DateTime.UtcNow;
        var snap = QueueReport.Take(Config.Queue("q"), Store.LoadAll(), null, null, now, surface: Capacity.Compute(null, null));
        said = QueueReport.Text([snap], new Dictionary<string, string>(), now);
        using var doc = JsonDocument.Parse(QueueReport.Json([snap], new Dictionary<string, string>(), now));
        return doc.RootElement.GetProperty("queues")[0].Clone();
    }

    // ---- backfill: a later run passes a draining waiter only if it ends first ----

    [UnixFact("writes records this process's runner owns")]
    public async Task Backfill_PastAReservation_IsAllowed_WhenTheRunIsPredictedToEndFirst()
    {
        // the admitted run's median says it ends in ten minutes; the reserver can start only then
        Occupy("finite000001", cores: 4, memMb: 4096, median: TimeSpan.FromMinutes(10));
        Wait("reserver0001", cores: 8, memMb: 8192, joinedAgo: TimeSpan.FromSeconds(1), reserve: true);
        Assert.True(await Claim(Small("lint", p90: TimeSpan.FromMinutes(2))),
            "a run predicted to end long before the reserver could start was refused");
    }

    [UnixFact("writes records this process's runner owns")]
    public async Task ARunThatPassesADrainer_RecordsTheProjectionItWasAdmittedOn_AndTheDrainerItsProjectedStart()
    {
        // scheduling.md §13, E4: the pass is judged later against what really happened
        Occupy("finite000001", cores: 4, memMb: 4096, median: TimeSpan.FromMinutes(10));
        Wait("reserver0001", cores: 8, memMb: 8192, joinedAgo: TimeSpan.FromSeconds(1), reserve: true);
        var lint = Small("lint", p90: TimeSpan.FromMinutes(2));
        var before = DateTime.UtcNow;
        Assert.True(await Claim(lint));
        var passed = Store.Load(lint.Id)!.Passed;
        Assert.NotNull(passed);
        Assert.Equal("reserver0001", passed!.Drainer);
        Assert.Equal("ends-first", passed.Rule);
        Assert.InRange(passed.EndUtc!.Value, before.AddMinutes(2), DateTime.UtcNow.AddMinutes(2));
        var drainer = Store.Load("reserver0001")!;
        Assert.NotNull(drainer.ProjectedStartUtc);
        Assert.Equal(passed.DrainerStartUtc, drainer.ProjectedStartUtc);
        // about ten minutes off, when the admitted run is due to end
        Assert.InRange(drainer.ProjectedStartUtc!.Value, before.AddMinutes(9), DateTime.UtcNow.AddMinutes(11));
    }

    [UnixFact("writes records this process's runner owns")]
    public async Task TheNoteOfAPass_IsStillThere_OnceBothRunsHaveSavedTheirOwnRecords()
    {
        // each run goes on to save its own copy, which it read before the arbiter wrote the note
        Occupy("finite000001", cores: 4, memMb: 4096, median: TimeSpan.FromMinutes(10));
        var drainer = Wait("reserver0001", cores: 8, memMb: 8192, joinedAgo: TimeSpan.FromSeconds(1), reserve: true);
        var lint = Small("lint", p90: TimeSpan.FromMinutes(2));
        Assert.True(await Claim(lint));
        var projected = Store.Load(drainer.Id)!.ProjectedStartUtc;
        Assert.NotNull(projected);

        lint.HeartbeatUtc = DateTime.UtcNow;
        Store.Save(lint);
        Arbiter.SaveOwn(drainer, own => own.HeartbeatUtc = DateTime.UtcNow, mustLand: true);

        var passed = Store.Load(lint.Id)!.Passed;
        Assert.Equal("reserver0001", passed?.Drainer);
        Assert.Equal("ends-first", passed?.Rule);
        Assert.Equal(projected, Store.Load(drainer.Id)!.ProjectedStartUtc);
    }

    [Fact]
    public void TheProjectionReport_SaysHowLateThePassesEnded_AndTheDrainersStarted()
    {
        var t0 = new DateTime(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc);
        RunRecord Passer(int lateSeconds) => new()
        {
            Id = "p" + lateSeconds, Command = "x", Args = [], AdmittedUtc = t0, WallSeconds = 120 + lateSeconds,
            Passed = new PassNote { Drainer = "d", Rule = "ends-first", EndUtc = t0.AddSeconds(120) },
        };
        var runs = new List<RunRecord>
        {
            Passer(-30), Passer(0), Passer(60), Passer(300),
            new() { Id = "b", Command = "x", Args = [], AdmittedUtc = t0, Passed = new PassNote { Drainer = "d", Rule = "beside" } },
            new() { Id = "d", Command = "x", Args = [], AdmittedUtc = t0.AddMinutes(12), ProjectedStartUtc = t0.AddMinutes(10) },
            // admitted before the window: not counted
            new() { Id = "old", Command = "x", Args = [], AdmittedUtc = t0.AddDays(-9), WallSeconds = 1000,
                Passed = new PassNote { Drainer = "d", Rule = "ends-first", EndUtc = t0.AddDays(-9) } },
        };
        var r = ProjectionErrors.Of(runs, t0.AddDays(-7));
        Assert.Equal(4, r.EndsFirst!.Runs);
        Assert.Equal(0, r.EndsFirst.P50Seconds, 3);
        Assert.Equal(300, r.EndsFirst.P90Seconds, 3);
        Assert.Equal(0.5, r.EndsFirst.LateShare, 3);
        Assert.Equal(1, r.Beside);
        Assert.Equal(1, r.DrainerStart!.Runs);
        Assert.Equal(120, r.DrainerStart.WorstSeconds, 3);
        Assert.Contains(ProjectionErrors.Lines(r), l => l.StartsWith("runs that passed a drainer to end first: 4 runs"));
    }

    [UnixFact("writes records this process's runner owns")]
    public async Task Backfill_PastAReservation_IsRefused_WhenTheRunWouldOutlastTheDrain()
    {
        Occupy("finite000001", cores: 4, memMb: 4096, median: TimeSpan.FromMinutes(10));
        Wait("reserver0001", cores: 8, memMb: 8192, joinedAgo: TimeSpan.FromSeconds(1), reserve: true);
        Assert.False(await Claim(Small("suite", p90: TimeSpan.FromMinutes(20))),
            "a run predicted to outlast the drain was admitted ahead of the reserver");
    }

    [UnixFact("writes records this process's runner owns")]
    public async Task Backfill_PastAReservation_IsRefused_WithNoHistory()
    {
        // no history for the newcomer
        Occupy("finite000001", cores: 4, memMb: 4096, median: TimeSpan.FromMinutes(10));
        Wait("reserver0001", cores: 8, memMb: 8192, joinedAgo: TimeSpan.FromSeconds(1), reserve: true);
        Assert.False(await Claim(Small("unknown")), "a run with no history passed a reservation");
    }

    [UnixFact("writes records this process's runner owns")]
    public async Task Backfill_PastAReservation_IsRefused_WhenTheDrainIsAHold()
    {
        // the admitted run is a hold that is not a CI job's: when the reserver could start is unknown
        Occupy("finite000001", cores: 4, memMb: 4096, hold: true);
        Wait("reserver0001", cores: 8, memMb: 8192, joinedAgo: TimeSpan.FromSeconds(1), reserve: true);
        Assert.False(await Claim(Small("lint", p90: TimeSpan.FromSeconds(10))),
            "a run passed a reservation whose start cannot be predicted");
    }

    [UnixFact("writes records this process's runner owns")]
    public async Task Backfill_PastAReservation_WhoseDrainHasNoHistory_IsAllowedOnlyForARunThatEndsBeforeItsAgeAgain()
    {
        // since 0.28 an admitted run with no history is expected to take its age again, at least 2 minutes
        Occupy("finite000001", cores: 4, memMb: 4096);
        Wait("reserver0001", cores: 8, memMb: 8192, joinedAgo: TimeSpan.FromSeconds(1), reserve: true);
        Assert.True(await Claim(Small("lint", p90: TimeSpan.FromSeconds(10))), "a ten-second run waited behind a drain of two minutes");
        Assert.False(await Claim(Small("suite", p90: TimeSpan.FromMinutes(20))), "a twenty-minute run passed a reservation due in two");
    }

    [UnixFact("writes records this process's runner owns")]
    public async Task Backfill_PastAPlainLargeWaiter_IsRefused_WhenHistorySaysItWouldDelayIt()
    {
        // no reservation: the larger waiter fits once the admitted run ends in ten minutes, and the
        // newcomer would still be running then
        Occupy("finite000001", cores: 4, memMb: 4096, median: TimeSpan.FromMinutes(10));
        Wait("largewait001", cores: 8, memMb: 8192, joinedAgo: TimeSpan.FromSeconds(1));
        Assert.False(await Claim(Small("suite", p90: TimeSpan.FromMinutes(20))));
        // with no history it fills the gap, as it always did
        Assert.True(await Claim(Small("unknown")));
    }

    [UnixTheory("writes records this process's runner owns")]
    [InlineData(9, false)]     // a median of 10 minutes: one to go
    [InlineData(12, false)]    // past it: its p90, 15 minutes, is the estimate, three to go
    [InlineData(20, true)]     // past that too: it is expected to take its age again, 20 minutes, and the 5-minute run ends first
    public async Task ARunPastItsHistory_NoLongerKeepsARunThatFitsWaiting(int minutesIn, bool passes)
    {
        var running = Occupy("finite000001", cores: 4, memMb: 4096, median: TimeSpan.FromMinutes(10));
        running.AdmittedUtc = DateTime.UtcNow - TimeSpan.FromMinutes(minutesIn);
        Store.Save(running);
        Wait("largewait001", cores: 8, memMb: 8192, joinedAgo: TimeSpan.FromSeconds(1));
        Assert.Equal(passes, await Claim(Small("suite", p90: TimeSpan.FromMinutes(5))));
        // a waiter that drains the queue is passed only by a run that ends before its projected start: 20 minutes on, beside the first passer
        Admission.StarvationBound = TimeSpan.FromMilliseconds(100);
        if (passes) Assert.False(await Claim(Small("later", p90: TimeSpan.FromMinutes(30))), "a run passed a starving waiter it would outlast");
    }

    [UnixFact("writes records this process's runner owns")]
    public async Task Backfill_PastAStarvingWaiter_IsAllowed_WhenTheRunEndsFirst()
    {
        Admission.StarvationBound = TimeSpan.FromMilliseconds(100);
        Occupy("finite000001", cores: 4, memMb: 4096, median: TimeSpan.FromMinutes(10));
        Wait("largewait001", cores: 8, memMb: 8192, joinedAgo: TimeSpan.FromSeconds(1));
        Assert.True(await Claim(Small("lint", p90: TimeSpan.FromMinutes(1))));
        Assert.False(await Claim(Small("unknown")), "a run with no history passed a starving waiter");
    }

    // ---- what the reports say ----

    [UnixFact("writes records this process's runner owns")]
    public void TheQueueReport_NamesTheReservation_TheRunsItWaitsOn_AndItsEta()
    {
        Occupy("finite000001", cores: 4, memMb: 4096, median: TimeSpan.FromMinutes(10));
        Wait("reserver0001", cores: 8, memMb: 8192, joinedAgo: TimeSpan.FromSeconds(1), reserve: true);
        Wait("smallwait001", cores: 1, memMb: 512, joinedAgo: TimeSpan.Zero);
        var now = DateTime.UtcNow;
        var snap = QueueReport.Take(Config.Queue("q"), Store.LoadAll(), null, null, now, surface: Capacity.Compute(null, null));

        var text = QueueReport.Text([snap], new Dictionary<string, string>(), now);
        Assert.Contains("draining for a reservation by reserver0001 (reserver0001): waiting on finite000001 (finite000001); ~10 min", text);
        Assert.Contains("holds the queue's reservation", text);

        using var doc = JsonDocument.Parse(QueueReport.Json([snap], new Dictionary<string, string>(), now));
        // docs/design/scheduling.md §11, N5: this machine's clock, and every absolute time in seconds from it, for a reader with another clock
        Assert.Equal(now, doc.RootElement.GetProperty("now").GetDateTime().ToUniversalTime(), TimeSpan.FromMilliseconds(1));
        var q = doc.RootElement.GetProperty("queues")[0];
        var end = q.GetProperty("admitted")[0];
        Assert.InRange(end.GetProperty("predictedEndInSeconds").GetDouble(), 590, 600);
        Assert.Equal((end.GetProperty("predictedEndAt").GetDateTime().ToUniversalTime() - now).TotalSeconds,
            end.GetProperty("predictedEndInSeconds").GetDouble(), 0);
        Assert.True(q.GetProperty("waiting")[1].TryGetProperty("predictedStartInSeconds", out _));
        Assert.True(q.GetProperty("probe").TryGetProperty("expectedStartInSeconds", out _));
        Assert.True(q.GetProperty("draining").GetBoolean());
        Assert.Equal(("reserver0001", "reservation"), Head(q));
        var res = q.GetProperty("reservation");
        Assert.Equal("reserver0001", res.GetProperty("holderId").GetString());
        Assert.Equal("finite000001", res.GetProperty("waitingOn")[0].GetString());
        Assert.InRange(res.GetProperty("etaSeconds").GetDouble(), 540, 600);
        var waiting = q.GetProperty("waiting");
        Assert.True(waiting[0].GetProperty("holdsReservation").GetBoolean());
        Assert.False(waiting[1].GetProperty("holdsReservation").GetBoolean());

        // `tman list --json` carries it on each waiter, from the holder's side and from behind it
        using var list = JsonDocument.Parse(JsonReport.Runs(Store.LoadAll(), Store.LoadAll()));
        var behind = list.RootElement.GetProperty("runs").EnumerateArray().Single(r => r.GetProperty("id").GetString() == "smallwait001");
        Assert.Equal("reserver0001", behind.GetProperty("reservation").GetProperty("holderId").GetString());
        Assert.False(behind.GetProperty("reservation").GetProperty("holdsIt").GetBoolean());
    }

    [UnixFact("writes records this process's runner owns")]
    public async Task AWaiterBehindAReservation_SaysWhoseItIs()
    {
        Occupy("finite000001", cores: 4, memMb: 4096, median: TimeSpan.FromMinutes(10));
        Wait("reserver0001", cores: 8, memMb: 8192, joinedAgo: TimeSpan.FromSeconds(1), reserve: true);
        var stderr = new StringWriter();
        var prevErr = Console.Error;
        Console.SetError(stderr);
        try { Assert.False(await Claim(Small("unknown"))); }
        finally { Console.SetError(prevErr); }
        Assert.Contains("tman: queued behind reservation by reserver0001 (reserver0001) (draining, ~10 min)", stderr.ToString());
    }

    [UnixFact("writes records this process's runner owns")]
    public async Task AWaiterAheadOfTheReservation_IsNotSaidToBeBehindIt()
    {
        // a CI hold 37 minutes in line was told it waited for a reservation that had just been made behind it (2026-12-25)
        Occupy("finite000001", cores: 4, memMb: 4096, median: TimeSpan.FromMinutes(10));
        // judged by the pass, as every waiter of this tman is; one that is not gets no note
        void Judged(RunRecord r) { r.Arbitrated = true; Store.Save(r); }
        Judged(Wait("reserver0001", cores: 8, memMb: 8192, joinedAgo: TimeSpan.FromSeconds(1), reserve: true));
        var older = Small("unknown");
        older.QueuedUtc = DateTime.UtcNow - TimeSpan.FromMinutes(5);
        var info = Admission.ReservationOf(_q, Store.LoadLive(), null, null, DateTime.UtcNow)!;
        Assert.False(Admission.Concerns(info, older));
        Assert.True(Admission.Concerns(info, info.Holder));

        Judged(Wait("bigolder0001", cores: 8, memMb: 8192, joinedAgo: TimeSpan.FromMinutes(5)));
        Assert.False(await Claim(Small("newest")));   // a pass over the whole line writes every waiter's note
        Assert.Null(Store.Load("bigolder0001")!.Waiting?.Reservation);
        Assert.NotNull(Store.Load("reserver0001")!.Waiting?.Reservation);
        using var list = JsonDocument.Parse(JsonReport.Runs(Store.LoadAll(), Store.LoadAll()));
        JsonElement Of(string id) => list.RootElement.GetProperty("runs").EnumerateArray().Single(r => r.GetProperty("id").GetString() == id).GetProperty("reservation");
        Assert.Equal(JsonValueKind.Null, Of("bigolder0001").ValueKind);
        Assert.True(Of("reserver0001").GetProperty("holdsIt").GetBoolean());
    }

    // ---- --line-since: a run that waited in another machine's line first ----

    DateTime Place(TimeSpan waited, string? prio = null, IReadOnlyList<DateTime>? keptElsewhere = null)
    {
        var r = Small("moved");
        r.QueuedUtc = DateTime.UtcNow;
        if (prio is not null) r.Labels = new(StringComparer.Ordinal) { ["prio"] = prio };
        return Admission.PlaceSince(r, DateTime.UtcNow - waited, _q, Store.LoadLive(), keptElsewhere ?? [], DateTime.UtcNow);
    }

    [UnixFact("writes records this process's runner owns")]
    public async Task ARunThatWaitedElsewhere_IsAheadOfThoseThatJoinedAfterIt()
    {
        Occupy("admitted0001", cores: 8, memMb: 1000);
        Wait("early0000001", cores: 8, memMb: 500, joinedAgo: TimeSpan.FromMinutes(12));
        Wait("late00000001", cores: 8, memMb: 500, joinedAgo: TimeSpan.FromMinutes(3));
        var moved = Small("moved");
        var since = DateTime.UtcNow - TimeSpan.FromMinutes(8);

        Assert.False(await Admission.ClaimAdmission(moved, _q, new Admission.AdmissionCost(8, 500), false, null, null, default, lineSince: since));

        Assert.Equal(since, moved.QueuedUtc);
        Assert.Equal(2, moved.Waiting!.Position);
    }

    [UnixFact("writes records this process's runner owns")]
    public void TheRunThisMachineIsKeptFor_IsNotOvertakenByOneThatWaitedLongerElsewhere()
    {
        Occupy("admitted0001", cores: 6, memMb: 1000, median: TimeSpan.FromMinutes(10));
        var kept = Wait("kept00000001", cores: 8, memMb: 500, joinedAgo: TimeSpan.FromMinutes(20));
        var moved = Wait("moved0000001", cores: 1, memMb: 500, joinedAgo: TimeSpan.FromMinutes(40));
        Assert.True(AdmitsNow("moved0000001"));   // with its own time it would start, and hold the kept one up for as long as it runs

        moved.QueuedUtc = null;
        Store.Save(moved);
        moved.QueuedUtc = Place(TimeSpan.FromMinutes(40));
        Store.Save(moved);
        // right behind it, before anyone younger
        Assert.Equal(kept.QueuedUtc!.Value.AddMilliseconds(1), moved.QueuedUtc);
        Assert.False(AdmitsNow("moved0000001"));
    }

    [UnixFact("writes records this process's runner owns")]
    public void AReservation_IsNotOvertakenEither_HoweverYoung()
    {
        Occupy("admitted0001", cores: 6, memMb: 1000, median: TimeSpan.FromMinutes(10));
        var kept = Wait("kept00000001", cores: 8, memMb: 500, joinedAgo: TimeSpan.FromMinutes(1), reserve: true);
        Assert.True(Place(TimeSpan.FromMinutes(40)) > kept.QueuedUtc);
    }

    [Fact]
    public void ATimeAheadOrFarBack_IsCut()
    {
        var now = DateTime.UtcNow;
        var r = Small("moved");
        r.QueuedUtc = now;
        Assert.Equal(now, Admission.PlaceSince(r, now.AddMinutes(5), _q, [], [], now));
        Assert.Equal(now - Admission.MaxLineSince, Admission.PlaceSince(r, now.AddYears(-1), _q, [], [], now));
        // and with nobody able to say whom this machine is kept for, it comes last
        Assert.Equal(now, Admission.PlaceSince(r, now.AddMinutes(-40), _q, [], null, now));
    }

    [UnixFact("writes records this process's runner owns")]
    public void APriorityBroughtAlong_DoesNotPassTheRunThisMachineIsKeptFor()
    {
        Occupy("admitted0001", cores: 6, memMb: 1000, median: TimeSpan.FromMinutes(10));
        var kept = Wait("kept00000001", cores: 8, memMb: 500, joinedAgo: TimeSpan.FromMinutes(20));
        var moved = Wait("moved0000001", cores: 1, memMb: 500, joinedAgo: TimeSpan.Zero);
        moved.Labels = new(StringComparer.Ordinal) { ["prio"] = "2" };
        moved.QueuedUtc = Place(TimeSpan.FromMinutes(40), prio: "2");
        Store.Save(moved);
        Assert.Equal(TimeSpan.FromMilliseconds(1), Admission.LineTime(moved) - Admission.LineTime(kept));
        Assert.False(AdmitsNow("moved0000001"));
    }

    [Fact]
    public void TheRoomKeptByAnotherQueue_OrTheOtherSide_IsRespectedToo()
    {
        var line = DateTime.UtcNow.AddMinutes(-18);
        Assert.Equal(line.AddMilliseconds(1), Place(TimeSpan.FromMinutes(40), keptElsewhere: [line]));
    }

    [Fact]
    public void LineSince_TakesATimeWithItsZone()
    {
        var at = new DateTime(2026, 12, 28, 19, 5, 0, DateTimeKind.Utc);
        Assert.Equal(at, Program.ParseLineSince("2026-12-28T19:05:00Z"));
        Assert.Equal(at, Program.ParseLineSince("2026-12-28T13:05:00-06:00"));
        foreach (var bad in new[] { "2026-12-28T19:05:00", "19:05", "soon", "" }) Assert.Throws<FormatException>(() => Program.ParseLineSince(bad));
    }

    [UnixFact("runs a command")]
    public async Task TheFlag_ReachesTheRecord()
    {
        var since = DateTime.UtcNow - TimeSpan.FromMinutes(7);
        Assert.Equal(0, await Program.Main(["run", "--queue", "q", "--name", "moved", "--line-since", since.ToString("o"), "--", "true"]));
        Assert.Equal(since, Store.LoadAll().Single(r => r.Name == "moved").QueuedUtc);
        using var json = JsonDocument.Parse(JsonReport.Runs([], []));
        Assert.Contains("line-since", json.RootElement.GetProperty("features").EnumerateArray().Select(f => f.GetString()));
        foreach (var not in new[] { new[] { "--no-queue" }, ["--queue", "q", "--exclusive"], [] })   // the last: this machine has no default queue
            Assert.Equal(Runner.ExitNotFound, await Program.Main(["run", "--line-since", since.ToString("o"), .. not, "--", "true"]));
    }

    [UnixFact("a hold is owned by this process")]
    public async Task AHold_TakesTheFlagToo_AndStandsBehindTheRunTheMachineIsKeptFor()
    {
        var since = DateTime.UtcNow - TimeSpan.FromMinutes(7);
        var hold = new[] { "hold", "--wait", "--queue", "q", "--cores", "8", "--mem", "500m", "--queue-timeout", "1s", "--line-since", since.ToString("o") };
        Occupy("admitted0001", cores: 8, memMb: 1000);
        Wait("late00000001", cores: 8, memMb: 500, joinedAgo: TimeSpan.FromMinutes(3));
        await Program.Main(hold);
        var waited = Store.LoadAll().Single(r => r.Name == "hold");
        Assert.Null(waited.AdmittedUtc);
        Assert.Equal(since, waited.QueuedUtc);
        Assert.True(Admission.LineTime(waited) < Admission.LineTime(Store.Load("late00000001")!));

        var kept = Wait("kept00000001", cores: 8, memMb: 500, joinedAgo: TimeSpan.FromMinutes(20));
        await Program.Main([.. hold[..^1], (DateTime.UtcNow - TimeSpan.FromMinutes(40)).ToString("o")]);
        var second = Store.LoadAll().Single(r => r.Name == "hold" && r.Id != waited.Id);
        Assert.Equal(TimeSpan.FromMilliseconds(1), Admission.LineTime(second) - Admission.LineTime(kept));

        Assert.Equal(Runner.ExitNotFound, await Program.Main(["hold", "--queue", "q", "--running", "--line-since", since.ToString("o")]));
    }

    [Fact]
    public async Task ReserveWithNoQueue_IsRefused()
    {
        Assert.Equal(Runner.ExitNotFound, await Program.Main(["run", "--reserve", "--no-queue", "--", "true"]));
        Assert.Equal(Runner.ExitNotFound, await Program.Main(["hold", "--reserve", "--running"]));
    }
}
