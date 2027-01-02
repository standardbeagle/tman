using Tman;
using Xunit;

namespace Tman.Tests;

/// <summary>A hold has no child, so its record said peak 0 and cpu 0: HoldUsage reads the owner's tree and fills those, and only those.</summary>
[Collection("cwd")]
public class HoldUsageTests : IDisposable
{
    readonly TempDir _home = new();
    readonly string? _prevHome = Environment.GetEnvironmentVariable("TMAN_HOME");
    readonly Func<int, TreeSample?> _prevSampler = HoldUsage.Sampler;
    readonly Func<int, string, double?> _prevScope = HoldUsage.ScopeCpuSeconds;
    readonly Func<bool> _prevLend = HoldUsage.RunsLend;
    readonly Func<string, int?, int?> _prevVmPid = HoldUsage.VmPid;
    static readonly DateTime T0 = new(2027, 1, 15, 7, 0, 0, DateTimeKind.Utc);

    public HoldUsageTests()
    {
        Environment.SetEnvironmentVariable("TMAN_HOME", _home.Path);
        HoldUsage.RunsLend = () => true;                               // the rule itself, on every system the tests run on
    }

    public void Dispose()
    {
        HoldUsage.Sampler = _prevSampler;
        HoldUsage.ScopeCpuSeconds = _prevScope;
        HoldUsage.RunsLend = _prevLend;
        HoldUsage.VmPid = _prevVmPid;
        Environment.SetEnvironmentVariable("TMAN_HOME", _prevHome);
        _home.Dispose();
    }

    static RunRecord Hold(string id = "h1")
    {
        var me = ProcUtil.OwnStart();
        return new RunRecord
        {
            Id = id, Command = "hold", Args = [], Hold = true, Detached = true, State = RunState.Running, Queue = "q", Cwd = "/tmp",
            AdmittedCores = 1, AdmittedMemMb = 512, AdmittedUtc = T0, QueuedUtc = T0,
            OwnerPid = Environment.ProcessId, OwnerStartUtc = me.Utc, OwnerStartTicks = me.Ticks,
            RunnerPid = Environment.ProcessId, RunnerStartUtc = me.Utc, RunnerStartTicks = me.Ticks,
        };
    }

    static TreeSample Tree(long jiffies, long rssMb) => new(jiffies, 0, rssMb, 3, "S");

    [Fact]
    public void ASampleFillsPeakMemoryPeakCoresAndCpuSeconds_ButNeverTheCurrentFiguresAdmissionCharges()
    {
        var r = Hold();
        var readings = new Queue<TreeSample>([Tree(1_000, 300), Tree(1_300, 900), Tree(1_350, 400)]);
        HoldUsage.Sampler = _ => readings.Dequeue();
        Assert.True(HoldUsage.Sample(r, T0));
        Assert.Equal(300, r.PeakMemMb);
        Assert.True(HoldUsage.Sample(r, T0.AddSeconds(10)));          // 300 jiffies = 3 CPU-seconds over 10 s
        Assert.Equal(900, r.PeakMemMb);
        Assert.Equal(0.3, r.PeakCores);
        Assert.Equal(3.0, r.CpuSeconds, 3);
        Assert.True(HoldUsage.Sample(r, T0.AddSeconds(20)));
        Assert.Equal(900, r.PeakMemMb);                                // a peak, never lowered
        Assert.Equal(3.5, r.CpuSeconds, 3);
        Assert.Null(r.CurrentCores);
        Assert.Null(r.CurrentMemMb);                                   // a hold keeps being charged what it booked
    }

    /// <summary>Samples <paramref name="r"/> every five minutes for <paramref name="minutes"/>, its tree's jiffies given by <paramref name="jiffies"/>.</summary>
    static DateTime SampleFor(RunRecord r, int minutes, Func<int, long> jiffies)
    {
        var m = 0;
        HoldUsage.Sampler = _ => Tree(jiffies(m), 300);
        for (; m <= minutes; m += 5) HoldUsage.Sample(r, T0.AddMinutes(m));
        return T0.AddMinutes(minutes);
    }

    [Fact]
    public void AHoldWhoseWorkDidNothingForTwoHours_IsIdle_AndOneSampleOfCpuEndsThat()
    {
        var r = Hold();
        Assert.Null(HoldUsage.IdleSince(r, SampleFor(r, 115, _ => 1_000)));
        Assert.Null(HoldUsage.IdleSince(r, T0.AddMinutes(119)));
        // 300 jiffies in five minutes is 1% of a core: a process that only wakes to look around
        r = Hold();
        var now = SampleFor(r, 125, m => 1_000 + m * 60);
        Assert.Equal(T0, HoldUsage.IdleSince(r, now));
        HoldUsage.Sampler = _ => Tree(60_000, 300);
        HoldUsage.Sample(r, now.AddMinutes(1));
        Assert.Null(HoldUsage.IdleSince(r, now.AddMinutes(1)));
    }

    [Fact]
    public void WorkThatUsesFourPercentOfACore_IsNotIdle()
    {
        var r = Hold();
        Assert.Null(HoldUsage.IdleSince(r, SampleFor(r, 180, m => 1_000 + m * 240)));    // 2.4 CPU-seconds a minute, a tenth of a core once rounded: 0
        Assert.Equal(0, r.PeakCores);
    }

    [Fact]
    public void WorkTmanCannotSee_IsNeverIdle()
    {
        var r = Hold();
        var now = SampleFor(r, 180, _ => 1_000);
        Assert.NotNull(HoldUsage.IdleSince(r, now));
        Assert.Null(HoldUsage.IdleSince(r, now.AddMinutes(11)));       // no fresh sample
        r.Labels = new SortedDictionary<string, string> { ["on"] = "peer" };
        Assert.Null(HoldUsage.IdleSince(r, now));                      // its work runs on the other surface
        r.Labels = null;
        r.OwnerPid = null;
        Assert.Null(HoldUsage.IdleSince(r, now));
    }

    [Fact]
    public void ActiveAt_IsTheLastSampleThatShowedWork_AndNullWhereTmanCannotTell()
    {
        var r = Hold();
        Assert.Null(HoldUsage.ActiveAt(r, T0));                        // never sampled
        var now = SampleFor(r, 30, m => m < 20 ? 1_000 + m * 6_000 : 121_000);
        var active = HoldUsage.ActiveAt(r, now);
        Assert.InRange(active!.Value, T0.AddMinutes(19), T0.AddMinutes(21));
        Assert.Null(HoldUsage.IdleSince(r, now));                      // nothing is decided by it
        Assert.Null(HoldUsage.ActiveAt(r, now.AddMinutes(11)));        // no fresh sample
        r.OwnerPid = null;
        Assert.Null(HoldUsage.ActiveAt(r, now));

        var run = new RunRecord { Id = "r", Command = "make", Args = [], State = RunState.Running, StartedUtc = T0, HeartbeatUtc = now };
        Assert.Null(HoldUsage.ActiveAt(run, now));                     // a record from a tman before this
        run.ActiveUtc = T0.AddMinutes(5);
        Assert.Equal(T0.AddMinutes(5), HoldUsage.ActiveAt(run, now));
        run.HeartbeatUtc = now.AddMinutes(-11);                        // its own tman stopped writing
        Assert.Null(HoldUsage.ActiveAt(run, now));
        run.HeartbeatUtc = now;
        run.State = RunState.Exited;
        Assert.Null(HoldUsage.ActiveAt(run, now));
    }

    [Fact]
    public void AnIdleHold_IsChargedItsMemoryAndNoCores_AlsoFromItsSideFile()
    {
        HoldUsage.Sampler = _ => Tree(100, 250);
        var h = Hold();
        Store.Save(h);
        HoldUsage.SampleDetached([h]);
        Assert.Equal(1, Admission.ChargeOf(h).Cores);
        var side = Store.MarkerPath($"hold-usage.{h.Id}.use");
        var busy = DateTime.UtcNow.AddHours(-3);
        File.WriteAllText(side, System.Text.RegularExpressions.Regex.Replace(File.ReadAllText(side), "\"busyAt\":\"[^\"]*\"", $"\"busyAt\":\"{busy:o}\""));
        Assert.Equal(busy, HoldUsage.IdleSince(h, DateTime.UtcNow));
        Assert.Equal(0, Admission.ChargeOf(h).Cores);
        Assert.Equal(512, Admission.ChargeOf(h).MemMb);
        Assert.Null(Admission.OverBooking(h));
        // a side file from before this kept no busyAt: not idle until two hours of samples say so
        File.WriteAllText(side, System.Text.RegularExpressions.Regex.Replace(File.ReadAllText(side), ",\"busyAt\":\"[^\"]*\"", ""));
        Assert.Null(HoldUsage.IdleSince(h, DateTime.UtcNow));
    }

    /// <summary>A run as its own tman left it: a server admitted <paramref name="hours"/> ago at one core, not marked a service.</summary>
    static RunRecord Server(string id = "s1", double hours = 69)
    {
        var me = ProcUtil.OwnStart();
        var at = DateTime.UtcNow.AddHours(-hours);
        return new RunRecord
        {
            Id = id, Command = "python3", Args = ["-m", "http.server"], State = RunState.Running, Queue = "default", Cwd = "/tmp",
            AdmittedCores = 1, AdmittedMemMb = 512, AdmittedUtc = at, QueuedUtc = at, StartedUtc = at, HeartbeatUtc = DateTime.UtcNow,
            CurrentCores = 0, CurrentMemMb = 20, PeakMemMb = 20,
            Pid = Environment.ProcessId, ChildStartUtc = me.Utc, ChildStartTicks = me.Ticks,
            RunnerPid = Environment.ProcessId, RunnerStartUtc = me.Utc, RunnerStartTicks = me.Ticks,
        };
    }

    static string Side(RunRecord r) => Store.MarkerPath($"hold-usage.{r.Id}.use");

    /// <summary>Sweeps <paramref name="r"/> once, then dates that sample's last CPU <paramref name="hours"/> back, as hours of quiet samples would.</summary>
    static void SweptQuietFor(RunRecord r, double hours)
    {
        HoldUsage.ScopeCpuSeconds = (_, _) => null;
        File.Delete(Store.MarkerPath("hold-usage.swept"));
        HoldUsage.SampleDetached([r]);
        if (!File.Exists(Side(r))) return;                             // not swept: the caller's assertions say what that costs
        var busy = DateTime.UtcNow.AddHours(-hours);
        File.WriteAllText(Side(r), System.Text.RegularExpressions.Regex.Replace(File.ReadAllText(Side(r)), "\"busyAt\":\"[^\"]*\"", $"\"busyAt\":\"{busy:o}\""));
    }

    [Fact]
    public void ARunThatDidNothingForTwoHours_LetsAWaiterHaveItsCores_AndIsChargedAgainOnceItWorks()
    {
        HoldUsage.Sampler = _ => Tree(2_500, 20);
        HoldUsage.ScopeCpuSeconds = (_, _) => null;
        var server = Server();
        Store.Save(server);
        // the hub, 2026-12-22: the server's one core and 0.85 of holds and a service, in a queue of two, and a run asking for one
        var others = Hold("others");
        (others.AdmittedCores, others.Detached) = (0.85, false);
        var queue = new NamedQueue("default", 2, 8192, TimeSpan.FromHours(8), 1, 1024);
        bool Fits() => Admission.Fits(new Admission.AdmissionCost(1, 512), [Admission.ChargeOf(server), Admission.ChargeOf(others)], queue);
        HoldUsage.SampleDetached([server]);
        Assert.Null(HoldUsage.IdleSince(server, DateTime.UtcNow));     // one quiet sample is not two quiet hours
        Assert.False(Fits());
        SweptQuietFor(server, 3);
        Assert.NotNull(HoldUsage.IdleSince(server, DateTime.UtcNow));
        Assert.Equal(new Admission.AdmissionCost(0, 512), Admission.ChargeOf(server));   // its memory stays charged
        Assert.True(Fits());
        // it wakes: charged what it uses at once, and its booking from the sample that shows it
        server.CurrentCores = 0.6;
        Assert.Equal(0.6, Admission.ChargeOf(server).Cores);
        File.WriteAllText(Side(server), System.Text.RegularExpressions.Regex.Replace(File.ReadAllText(Side(server)), "\"at\":\"[^\"]*\"", $"\"at\":\"{DateTime.UtcNow.AddMinutes(-2):o}\""));
        File.Delete(Store.MarkerPath("hold-usage.swept"));
        HoldUsage.Sampler = _ => Tree(2_500 + 7_200, 20);              // 72 CPU-seconds in two minutes
        HoldUsage.SampleDetached([server]);
        Assert.Null(HoldUsage.IdleSince(server, DateTime.UtcNow));
        Assert.Equal(1, Admission.ChargeOf(server).Cores);
        Assert.False(Fits());
    }

    /// <summary>The hub's web server the moment tman is upgraded: 25 CPU-seconds in 69 hours, by the kernel and by its own tman. No two more hours.</summary>
    [Fact]
    public void ARunMeasuredQuietBeforeTheFirstSweep_IsIdleAtOnce_AndOnlyWhenBothMeasurementsSaySo()
    {
        HoldUsage.Sampler = _ => Tree(2_500, 20);
        var used = new Dictionary<string, double?>();
        HoldUsage.ScopeCpuSeconds = (_, id) => used[id];
        bool IdleAtOnce(string id, double? kernel, Action<RunRecord>? change = null)
        {
            var r = Server(id);
            change?.Invoke(r);
            used[id] = kernel;
            Store.Save(r);
            File.Delete(Store.MarkerPath("hold-usage.swept"));
            HoldUsage.SampleDetached([r]);
            Assert.True(File.Exists(Side(r)));
            return HoldUsage.IdleSince(r, DateTime.UtcNow) is not null;
        }
        Assert.True(IdleAtOnce("web", 25.26));
        Assert.False(IdleAtOnce("no-scope", null));                       // nothing measured it whole: two hours of samples decide
        Assert.False(IdleAtOnce("worked", 145));                          // more than 2% of a core, had it all been in the last two hours
        Assert.False(IdleAtOnce("burst", 25, r => r.PeakCores = 0.1));    // little in all, and its own tman saw it at work
        Assert.False(IdleAtOnce("unread", 25, r => r.CurrentCores = null));
        Assert.False(IdleAtOnce("silent", 25, r => r.HeartbeatUtc = DateTime.UtcNow.AddMinutes(-11)));   // its tman stopped reading it
        Assert.False(IdleAtOnce("clock", 25, r => r.HeartbeatUtc = DateTime.UtcNow.AddMinutes(11)));     // read before the clock was set back
        Assert.False(IdleAtOnce("young", 1, r => r.AdmittedUtc = DateTime.UtcNow.AddMinutes(-110)));
    }

    [Fact]
    public void TheKernelsCountOfAScope_IsReadFromCpuStat_AndOnlyForAProcessInIt()
    {
        Assert.Equal(25.264071, Confinement.ParseUsageSeconds("usage_usec 25264071\nuser_usec 1\nsystem_usec 2\n"));
        Assert.Null(Confinement.ParseUsageSeconds("nr_throttled 3\n"));
        Assert.Null(Confinement.ScopeCpuSeconds(Environment.ProcessId, "no-such-run"));
    }

    [Fact]
    public void ARunIsIdleOnlyWhileASampleSaysSo()
    {
        HoldUsage.Sampler = _ => Tree(2_500, 20);
        var r = Server();
        Store.Save(r);                                                 // the store's directory exists from here
        Assert.Null(HoldUsage.IdleSince(r, DateTime.UtcNow));          // never sampled
        SweptQuietFor(r, 3);
        Assert.Null(HoldUsage.IdleSince(r, DateTime.UtcNow.AddMinutes(11)));   // no fresh sample
        r.Labels = new SortedDictionary<string, string> { ["on"] = "peer" };
        Assert.Null(HoldUsage.IdleSince(r, DateTime.UtcNow));          // its work runs on the other surface
        r.Labels = null;
        Assert.NotNull(HoldUsage.IdleSince(r, DateTime.UtcNow));
        r.AdmittedUtc = DateTime.UtcNow.AddMinutes(-110);
        Assert.Null(HoldUsage.IdleSince(r, DateTime.UtcNow));          // not two hours old
    }

    [Fact]
    public void ASweepSamplesARunOnceItIsTenMinutesOld_NoOftenerThanEachMinute_AndNeverRewritesItsRecord()
    {
        var calls = 0;
        HoldUsage.Sampler = _ => { calls++; return Tree(100, 20); };
        var young = Server("young", 0.1);
        var old = Server("old");
        var nested = Server("nested");
        nested.AdmittedCores = 0;                                      // books nothing: nothing to give back
        foreach (var r in new[] { young, old, nested }) Store.Save(r);
        var before = File.ReadAllBytes(Store.PathFor("old"));
        HoldUsage.SampleDetached([young, old, nested]);
        Assert.Equal(1, calls);
        Assert.True(File.Exists(Side(old)));
        File.WriteAllText(Side(old), System.Text.RegularExpressions.Regex.Replace(File.ReadAllText(Side(old)), "\"at\":\"[^\"]*\"", $"\"at\":\"{DateTime.UtcNow.AddSeconds(-30):o}\""));
        File.Delete(Store.MarkerPath("hold-usage.swept"));
        HoldUsage.SampleDetached([young, old, nested]);
        Assert.Equal(1, calls);                                        // a hold would be due after ten seconds
        Assert.Equal(before, File.ReadAllBytes(Store.PathFor("old")));
    }

    [Fact]
    public void ARunThatEnds_TakesItsSideFileWithIt_AndNoneOfItsFigures()
    {
        HoldUsage.Sampler = _ => Tree(100, 640);
        var r = Server();
        Store.Save(r);
        HoldUsage.SampleDetached([r]);
        Assert.True(File.Exists(Side(r)));
        r.State = RunState.Exited;
        r.ExitCode = 0;
        Store.Save(r);
        Assert.False(File.Exists(Side(r)));
        Assert.Equal(20, Store.Load(r.Id)!.PeakMemMb);                 // measured by its own tman, not by the sweep
    }

    [Fact]
    public void AnIntervalWhereTheTreesJiffiesFell_AndAnOwnerThatIsGone_ChangeNothing()
    {
        var r = Hold();
        var readings = new Queue<TreeSample?>([Tree(5_000, 300), Tree(100, 300), null]);
        HoldUsage.Sampler = _ => readings.Dequeue();
        HoldUsage.Sample(r, T0);
        HoldUsage.Sample(r, T0.AddSeconds(10));                        // a process of the tree ended: the sum fell
        Assert.Equal(0, r.CpuSeconds);
        Assert.Equal(0, r.PeakCores);
        Assert.False(HoldUsage.Sample(r, T0.AddSeconds(20)));          // the owner is gone: nothing read
    }

    [Fact]
    public void ASweepReadsAtMostEightDueHolds_AndNotOftenerThanFiveSeconds_AndNeverRewritesAHoldsRecord()
    {
        HoldUsage.Sampler = _ => Tree(100, 250);
        var holds = Enumerable.Range(0, 12).Select(i => Hold($"h{i:00}")).ToList();
        foreach (var h in holds) Store.Save(h);
        var before = Store.LoadLive().ToDictionary(r => r.Id, r => File.ReadAllBytes(Store.PathFor(r.Id)));
        HoldUsage.SampleDetached(holds);
        int Read() => Store.LoadLive().Count(r => HoldUsage.Reported(r).PeakMemMb == 250);
        Assert.Equal(8, Read());
        HoldUsage.SampleDetached(Store.LoadLive());                    // within the five seconds: nothing more is read
        Assert.Equal(8, Read());
        // the record itself is the transfer's, the release's: a sweep that saved it could put an old owner back (and did: a waiter was admitted)
        foreach (var (id, bytes) in before) Assert.Equal(bytes, File.ReadAllBytes(Store.PathFor(id)));
    }

    [Fact]
    public void AHoldThatEnded_TakesItsUsageIntoTheSaveThatEndsIt_AndTheSideFileGoes()
    {
        HoldUsage.Sampler = _ => Tree(100, 640);
        var h = Hold();
        Store.Save(h);
        HoldUsage.SampleDetached([h]);
        Assert.Equal(640, HoldUsage.Reported(Store.Load(h.Id)!).PeakMemMb);
        // ended by whoever ends it (a release, the sweep): that one save is also the one that archives it, so the figures go in there
        var done = Store.Load(h.Id)!;
        done.State = RunState.Exited;
        done.HeartbeatUtc = DateTime.UtcNow;
        Store.Save(done);
        Assert.False(File.Exists(Store.PathFor(h.Id)));                // archived by that save
        Assert.Equal(640, Store.Load(h.Id)!.PeakMemMb);
        Assert.False(File.Exists(Store.MarkerPath($"hold-usage.{h.Id}.use")));
    }

    [Fact]
    public void ASideFileWhoseHoldIsGone_IsRemovedByASweep()
    {
        HoldUsage.Sampler = _ => Tree(100, 640);
        var h = Hold();
        Store.Save(h);
        HoldUsage.SampleDetached([h]);
        var side = Store.MarkerPath($"hold-usage.{h.Id}.use");
        Assert.True(File.Exists(side));
        File.Delete(Store.PathFor(h.Id));                              // ended and archived by a tman that predates the side file
        File.Delete(Store.MarkerPath("hold-usage.orphans"));           // the ten minutes have passed
        HoldUsage.SampleDetached([]);
        Assert.False(File.Exists(side));
    }

    [Fact]
    public void AForegroundHoldReadsItsOwnerInItsLoop_AtTheSamePace()
    {
        var calls = 0;
        HoldUsage.Sampler = _ => { calls++; return Tree(100, 100); };
        var r = Hold();
        r.Detached = false;
        HoldUsage.SampleOwn(r);
        HoldUsage.SampleOwn(r);                                        // under the minimum gap: not read again
        Assert.Equal(1, calls);
        Assert.Equal(100, r.PeakMemMb);
    }

    static void SweepAgain(params RunRecord[] live)
    {
        File.Delete(Store.MarkerPath("hold-usage.swept"));
        HoldUsage.SampleDetached(live);
    }

    /// <summary>A sample five hours after the last one: 60 CPU-seconds in between are 0.3% of a core over the gap, and a minute of work.</summary>
    [Fact]
    public void ALongGapBetweenSamples_HidesNoWork()
    {
        DateTime? IdleAfterAGap(long jiffies)
        {
            var r = Hold();
            var now = SampleFor(r, 125, _ => 1_000);
            Assert.NotNull(HoldUsage.IdleSince(r, now));
            HoldUsage.Sampler = _ => Tree(1_000 + jiffies, 300);
            HoldUsage.Sample(r, now.AddHours(5));
            return HoldUsage.IdleSince(r, now.AddHours(5));
        }
        Assert.Null(IdleAfterAGap(6_000));
        Assert.NotNull(IdleAfterAGap(1_100));                          // 11 seconds: what ten minutes under 2% allow
    }

    [Fact]
    public void AnIdleRunsCores_GoToARunThatEnds_AndToNoServiceOrHold()
    {
        HoldUsage.Sampler = _ => Tree(2_500, 20);
        var server = Server();
        Store.Save(server);
        SweptQuietFor(server, 3);
        var queue = new NamedQueue("default", 1, 8192, TimeSpan.FromHours(8), 1, 1024);
        RunRecord Asks(string id, Action<RunRecord>? change = null)
        {
            var w = Server(id);
            (w.State, w.AdmittedUtc, w.Pid, w.CurrentCores, w.CurrentMemMb) = (RunState.Queued, null, 0, null, null);
            w.QueuedUtc = DateTime.UtcNow;
            change?.Invoke(w);
            return w;
        }
        bool Starts(RunRecord w) => Admission.Admits(w, queue, Admission.CostOf(w), false, [server, w], [server], null);
        DateTime? Eta(RunRecord w) => Admission.StartEta(Admission.CostOf(w), [server], null, queue, DateTime.UtcNow, out _, out _, waiter: w);
        var run = Asks("run");
        var service = Asks("service", r => r.Service = true);
        Assert.True(Starts(run));
        // the server wakes: a run beside it ends and gives the room back; a service would keep the queue over its budget for good
        Assert.False(Starts(service));
        Assert.False(Starts(Asks("hold", r => r.Hold = true)));
        Assert.True(Eta(run) <= DateTime.UtcNow);                      // and the estimate a waiter is given says the same
        Assert.False(Eta(service) <= DateTime.UtcNow);
        // an idle hold lends to anything, as before
        var idle = Hold("idle");
        Store.Save(idle);
        SweptQuietFor(idle, 3);
        Assert.Equal(0, Admission.ChargeFor(service, idle).Cores);
        Assert.Equal(1, Admission.ChargeFor(service, server).Cores);
        Assert.Equal(0, Admission.ChargeFor(run, server).Cores);
    }

    [Fact]
    public void WhereTheHostsLoadIsNotMeasured_NoRunIsIdle_AndNoneIsSampled()
    {
        HoldUsage.Sampler = _ => Tree(2_500, 20);
        var r = Server();
        Store.Save(r);
        SweptQuietFor(r, 3);
        Assert.NotNull(HoldUsage.IdleSince(r, DateTime.UtcNow));
        HoldUsage.RunsLend = () => false;
        Assert.Null(HoldUsage.IdleSince(r, DateTime.UtcNow));
        File.Delete(Side(r));
        SweepAgain(r);
        Assert.False(File.Exists(Side(r)));
        if (!OperatingSystem.IsLinux()) Assert.False(_prevLend());
    }

    [Fact]
    public void WorkThatCannotBeRead_GivesItsPlaceInTheNextSweep()
    {
        var dead = Enumerable.Range(0, 8).Select(i => Hold($"dead{i}")).ToList();
        for (var i = 0; i < dead.Count; i++) dead[i].OwnerPid = 900_000 + i;
        var alive = Hold("alive");
        RunRecord[] all = [.. dead, alive];
        foreach (var r in all) Store.Save(r);
        HoldUsage.Sampler = pid => pid == Environment.ProcessId ? Tree(100, 250) : null;
        HoldUsage.SampleDetached(all);
        Assert.False(File.Exists(Side(alive)));                        // eight tried, all of them unreadable
        SweepAgain(all);
        Assert.True(File.Exists(Side(alive)));
        Assert.Null(HoldUsage.IdleSince(dead[0], DateTime.UtcNow));    // tried is not read
    }

    [Fact]
    public void AProofFromBeforeTheFirstReading_IsAskedAgainWhenThatReadingLands()
    {
        var r = Server();
        Store.Save(r);
        HoldUsage.ScopeCpuSeconds = (_, _) => 25;
        HoldUsage.Sampler = _ => null;
        HoldUsage.SampleDetached([r]);                                 // measured quiet, and its tree could not be read
        Assert.Null(HoldUsage.IdleSince(r, DateTime.UtcNow));
        File.WriteAllText(Side(r), System.Text.RegularExpressions.Regex.Replace(File.ReadAllText(Side(r)), "\"triedAt\":\"[^\"]*\"", $"\"triedAt\":\"{DateTime.UtcNow.AddMinutes(-5):o}\""));
        HoldUsage.ScopeCpuSeconds = (_, _) => 300;                     // it worked since
        HoldUsage.Sampler = _ => Tree(30_000, 20);
        SweepAgain(r);
        Assert.Contains("\"jiffies\":30000", File.ReadAllText(Side(r)));
        Assert.Null(HoldUsage.IdleSince(r, DateTime.UtcNow));
    }

    [Fact]
    public void ASideFileThatCannotBeWrittenOrRead_CostsItsOwnReadingOnly_AndStartsNoNewRecord()
    {
        HoldUsage.Sampler = _ => Tree(100, 250);
        var unwritable = Hold("a-unwritable");
        var unreadable = Hold("b-unreadable");
        var fine = Hold("c-fine");
        foreach (var r in new[] { unwritable, unreadable, fine }) Store.Save(r);
        Directory.CreateDirectory($"{Side(unwritable)}.{Environment.ProcessId}.tmp");
        Directory.CreateDirectory(Side(unreadable));                   // there, and no bytes to be had from it
        HoldUsage.SampleDetached([unwritable, unreadable, fine]);
        Assert.False(File.Exists(Side(unwritable)));
        Assert.True(Directory.Exists(Side(unreadable)));
        Assert.True(File.Exists(Side(fine)));
    }

    [Fact]
    public void ASideFileHalfWrittenByATmanThatEnded_IsRemovedByASweep()
    {
        HoldUsage.Sampler = _ => Tree(100, 250);
        var h = Hold();
        Store.Save(h);
        var old = $"{Side(h)}.4242.tmp";
        var fresh = $"{Side(h)}.4243.tmp";
        File.WriteAllText(old, "{");
        File.WriteAllText(fresh, "{");
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddHours(-1));
        HoldUsage.SampleDetached([h]);
        Assert.False(File.Exists(old));
        Assert.True(File.Exists(fresh));                               // somebody may be writing it now
        Assert.True(File.Exists(Side(h)));
    }

    [Fact]
    public void AStarvingRunThatEnds_DoesNotWaitForAnIdleRunToEnd_ThoughItDoesNotFitOnTheCoresLent()
    {
        HoldUsage.Sampler = _ => Tree(2_500, 20);
        var queue = new NamedQueue("default", 2, 8192, TimeSpan.FromHours(8), 1, 1024);
        var server = Server();
        var sessions = Enumerable.Range(0, 11).Select(i => { var h = Hold($"agent{i:00}"); h.Queue = "default"; h.AdmittedCores = 0.1; h.AdmittedMemMb = 64; h.OwnerPid = null; return h; }).ToList();
        RunRecord Waiter(string id, double minutes) => new()
        {
            Id = id, Command = "true", Args = [], State = RunState.Queued, Queue = "default", Cwd = "/tmp",
            QueuedUtc = DateTime.UtcNow.AddMinutes(-minutes), AdmittedCores = 1, AdmittedMemMb = 512, RunnerPid = Environment.ProcessId,
        };
        bool Admits(RunRecord w, params RunRecord[] more)
        {
            var all = new List<RunRecord>([server, .. sessions, .. more, w]);
            return Admission.Admits(w, queue, Admission.CostOf(w), false, all, [server, .. sessions, .. more], null);
        }
        foreach (var r in sessions.Append(server)) Store.Save(r);
        Assert.False(Admits(Waiter("w", 10)));                         // the server works, as far as anybody measured: it may end
        SweptQuietFor(server, 3);
        Assert.NotNull(HoldUsage.IdleSince(server, DateTime.UtcNow));
        Assert.True(Admits(Waiter("w", 10)));
        Assert.False(Admits(Waiter("w", 1)));                          // 0.9 cores free, and not past the bound
        var service = Waiter("w", 10);
        service.Service = true;
        Assert.False(Admits(service));                                 // it would keep the queue past its budget once the server works
        var first = Waiter("first", 10);
        first.State = RunState.Running;
        first.AdmittedUtc = DateTime.UtcNow;
        Assert.False(Admits(Waiter("w", 10), first));                  // one past the budget at a time
    }

    static RunRecord Waits(string id, double minutes, double cores = 1, long memMb = 512, Action<RunRecord>? change = null)
    {
        var w = new RunRecord
        {
            Id = id, Command = "true", Args = [], State = RunState.Queued, Queue = "default", Cwd = "/tmp",
            QueuedUtc = DateTime.UtcNow.AddMinutes(-minutes), AdmittedCores = cores, AdmittedMemMb = memMb, RunnerPid = Environment.ProcessId,
        };
        change?.Invoke(w);
        return w;
    }

    static RunRecord Agents(double cores)
    {
        var h = Hold("agents");
        (h.Queue, h.AdmittedCores, h.AdmittedMemMb, h.OwnerPid) = ("default", cores, 64, null);
        Store.Save(h);
        return h;
    }

    RunRecord IdleServer(long memMb = 512)
    {
        HoldUsage.Sampler = _ => Tree(2_500, 20);
        var server = Server();
        server.AdmittedMemMb = memMb;
        Store.Save(server);
        SweptQuietFor(server, 3);
        Assert.NotNull(HoldUsage.IdleSince(server, DateTime.UtcNow));
        return server;
    }

    static readonly NamedQueue TwoCores = new("default", 2, 8192, TimeSpan.FromHours(8), 1, 1024);

    static bool Starts(RunRecord w, RunRecord[] admitted, RunRecord[]? line = null, bool measured = false, NamedQueue? queue = null) =>
        Admission.Admits(w, queue ?? TwoCores, Admission.CostOf(w), false, [.. admitted, .. line ?? [], w], [.. admitted], null, measured ? (_, _, _) => true : null);

    /// <summary>A hold or a service is charged the idle server's booking, so neither can start while it lasts: the line does not wait for them.</summary>
    [Fact]
    public void AHoldOrServiceThatAnIdleRunKeepsOut_KeepsNoPlaceInLine()
    {
        RunRecord[] admitted = [IdleServer(), Agents(1.15)];
        var starving = Waits("w", 10);
        Assert.True(Starts(starving, admitted));
        Assert.True(Starts(starving, admitted, [Waits("hold", 20, 0.1, 64, r => r.Hold = true)]));
        Assert.True(Starts(starving, admitted, [Waits("service", 20, 1, 512, r => r.Service = true)]));
        Assert.False(Starts(starving, admitted, [Waits("run", 20)]));      // one that can start keeps its place

        admitted = [IdleServer(), Agents(0.2)];
        var big = Waits("hold", 20, 1.5, 512, r => r.Hold = true);
        var service = Waits("service", 20, 1.5, 512, r => r.Service = true);
        Assert.False(Starts(big, admitted));
        Assert.False(Starts(service, admitted));
        Assert.True(Starts(Waits("later", 1, 0.5, 64, r => r.Hold = true), admitted, [big]));      // INV-D3
        Assert.True(Starts(Waits("later", 1, 0.5, 64, r => r.Hold = true), admitted, [service]));
        Assert.True(Starts(Waits("later", 1, 0.5), admitted, [service]));
        // the server works: it may end, and the hold keeps its place against one that would delay it
        var working = Server("s2");
        Store.Save(working);
        Assert.False(Starts(Waits("later", 1, 0.5, 64, r => r.Hold = true), [working, admitted[1]], [big]));
    }

    /// <summary>Projected to end at its age again, the server was days from it, and every run with a history ended first.</summary>
    [Fact]
    public void RunsThatEndSooner_DoNotPassAStarvingRunForAsLongAsAnIdleRunLasts()
    {
        var server = IdleServer();
        var running = Waits("running", 30, 0.2, 512, r => (r.State, r.AdmittedUtc, r.Prediction) =
            (RunState.Running, DateTime.UtcNow.AddMinutes(-1), new History.Prediction { WallSeconds = 180, MedianWallSeconds = 180 }));
        RunRecord[] admitted = [server, Agents(0.9), running];
        var head = Waits("head", 20, 1.2);
        RunRecord Later(double seconds) => Waits("later", 1, 0.2, 512, r => r.Prediction = new() { WallSeconds = seconds, MedianWallSeconds = seconds });
        Assert.False(Starts(head, admitted));
        Assert.False(Starts(Later(600), admitted, [head]));                // it would run on past the moment the head can start
        Assert.True(Starts(Later(60), admitted, [head]));
        var eta = Admission.StartEta(Admission.CostOf(head), [.. admitted], null, TwoCores, DateTime.UtcNow, out var on, out var fits, waiter: head);
        Assert.InRange(eta!.Value, DateTime.UtcNow, DateTime.UtcNow.AddMinutes(3));
        Assert.Equal(["running"], on.Select(r => r.Id));
        Assert.False(fits);                                                // the starvation rule starts it then, past the cores
        _ = Admission.Under(Admission.PassLimits.Cutoff, () =>
            Admission.StartEta(Admission.CostOf(head), [.. admitted], null, TwoCores, DateTime.UtcNow, out _, out fits, waiter: head));
        Assert.True(fits);                                                 // and the cutoff's projection (S3) says so
        Assert.True(Starts(head, [server, admitted[1]]));                  // and it does
    }

    /// <summary>The hub, 2026-12-22: `tman queue --json` gave four runs of `true` a start on 25 December, when an idle web server was projected to end.</summary>
    [Fact]
    public void TheQueueReport_GivesNoStartDaysAway_ForARunNoBusyRunHoldsUp()
    {
        RunRecord[] admitted = [IdleServer(), Agents(1.15)];
        // the two ahead leave no room for w until the server has ended, so a projection that counts on its end finds that end
        var snap = QueueReport.Take(TwoCores, [.. admitted, Waits("first", 3, 1, 4000), Waits("second", 2, 1, 4000), Waits("w", 1)], null, null, DateTime.UtcNow);
        using var json = System.Text.Json.JsonDocument.Parse(QueueReport.Json([snap], new Dictionary<string, string>(), DateTime.UtcNow));
        var w = json.RootElement.GetProperty("queues")[0].GetProperty("waiting").EnumerateArray().Single(r => r.GetProperty("id").GetString() == "w");
        Assert.Equal(System.Text.Json.JsonValueKind.Null, w.GetProperty("predictedStartAt").ValueKind);
    }

    [Fact]
    public void AStarvingRunWaitsForTheMemoryAnIdleRunHolds()
    {
        RunRecord[] admitted = [IdleServer(6000), Agents(1.5)];
        Assert.True(Starts(Waits("w", 10, 1, 2000), admitted));
        var large = Waits("w", 10, 1, 4000);
        Assert.False(Starts(large, admitted));
        // it waits for the idle run to end, which a hung test does: projected as any run past its history
        Assert.True(Admission.StartEta(Admission.CostOf(large), [admitted[0]], null, TwoCores, DateTime.UtcNow, out _, out _, waiter: large) > DateTime.UtcNow.AddHours(1));
    }

    /// <summary>An idle server's slot is not lent, so the rule does not start the waiter beside it, and no projection may say it does.</summary>
    [Fact]
    public void ARunWaitingForTheSlotAnIdleRunHolds_IsProjectedToWaitForItsEnd()
    {
        var one = TwoCores with { Slots = 1 };
        var server = IdleServer();
        server.AdmittedSlots = 1;
        RunRecord[] admitted = [server, Agents(0.2)];
        var head = Waits("head", 20, 1, 512, r => r.AdmittedSlots = 1);
        Assert.False(Starts(head, admitted, queue: one));
        Assert.True(Admission.StartEta(Admission.CostOf(head), [.. admitted], null, one, DateTime.UtcNow, out _, out _, waiter: head) > DateTime.UtcNow.AddHours(1));
        // a run that ends long before the server does, and takes no slot, passes it
        var later = Waits("later", 1, 0.5, 512, r => r.Prediction = new() { WallSeconds = 60, MedianWallSeconds = 60 });
        Assert.True(Starts(later, admitted, [head], queue: one));
        // the measured room is closed to it as long
        var room = new Measured.Room { FreeCores = 2, LastingCores = 2, FreeMemMb = 100 };
        server.CurrentMemMb = 2000;
        Assert.True(Measured.StartEta(room, head, null, admitted, one, DateTime.UtcNow) > DateTime.UtcNow.AddHours(1));
        Assert.True(Measured.ExpectedStart(room, head, [head], admitted, one, DateTime.UtcNow) > DateTime.UtcNow.AddHours(1));
    }

    /// <summary>By the measured room too an idle server's end, days away, is not when a run starts that the starvation rule starts beside it.</summary>
    [Fact]
    public void TheMeasuredRoom_ProjectsNoStartAtAnIdleRunsEnd()
    {
        var server = IdleServer();
        server.CurrentMemMb = 2000;                                        // what it would give back lets the head in
        var now = DateTime.UtcNow;
        var room = new Measured.Room { FreeCores = 2, LastingCores = 2, FreeMemMb = 100 };
        RunRecord[] admitted = [server, Agents(1.15)];
        var head = Waits("head", 10);
        Assert.Null(Measured.StartEta(room, head, null, admitted, TwoCores, now));
        var later = Waits("later", 1, 0.2, 64, r => r.Prediction = new() { WallSeconds = 600, MedianWallSeconds = 600 });
        Assert.False(Admission.KeepsTheHeadsStart(later, head, [.. admitted], null, TwoCores, now, (h, beside) => Measured.StartEta(room, h, beside, admitted, TwoCores, now)));
        // for the report, behind others too
        RunRecord[] line = [Waits("a", 12, 1, 512, r => r.Prediction = later.Prediction), Waits("b", 11, 1, 512, r => r.Prediction = later.Prediction), head];
        Assert.All(line, w => Assert.Null(Measured.ExpectedStart(room, w, line, admitted, TwoCores, now)));
        // a busy run in the way ends first, whatever the idle one's age
        var busy = Waits("busy", 30, 0.2, 1000, r => (r.State, r.AdmittedUtc, r.CurrentCores, r.CurrentMemMb, r.Prediction) =
            (RunState.Running, now.AddMinutes(-2), 0.2, 1000, new History.Prediction { WallSeconds = 300, MedianWallSeconds = 300 }));
        Assert.InRange(Measured.StartEta(room, head, null, [server, busy], TwoCores, now)!.Value, now, now.AddMinutes(4));
        // one whose memory does not fit beside the idle run waits for its end
        var large = Waits("large", 10, 1, 7900);
        room.FreeMemMb = 7000;
        Assert.True(Measured.StartEta(room, large, null, admitted, TwoCores, now) > now.AddHours(1));
    }

    /// <summary>`--also-queue`: an idle server booking a slot here is as idle here as in its own queue.</summary>
    [Fact]
    public void AnIdleRunOfAnotherQueue_IsNotWaitedForInTheQueueItAlsoBooks()
    {
        var server = IdleServer();
        (server.Queue, server.AlsoQueues) = ("web", [new AlsoQueue { Name = "default" }]);
        Store.Save(server);
        var agents = Agents(1.15);
        var here = Admission.AdmittedRuns("default", [server, agents]);
        Assert.Equal(2, here.Count);
        Assert.True(Starts(Waits("w", 10), [.. here]));
        var working = Server("s2");
        (working.Queue, working.AlsoQueues) = ("web", [new AlsoQueue { Name = "default" }]);
        Store.Save(working);
        Assert.False(Starts(Waits("w", 10), [.. Admission.AdmittedRuns("default", [working, agents])]));   // that one ends
    }

    /// <summary>A clock set back leaves readings and marks in the future: they are taken anew, not trusted until the clock has caught up.</summary>
    [Fact]
    public void AReadingFromTheFuture_ProvesNothing_AndIsTakenAgain()
    {
        var server = IdleServer();
        Assert.NotNull(HoldUsage.IdleSince(server, DateTime.UtcNow.AddSeconds(-30)));      // another tman's sweep during this pass
        Assert.Null(HoldUsage.IdleSince(server, DateTime.UtcNow.AddMinutes(-5)));
        var calls = 0;
        HoldUsage.Sampler = _ => { calls++; return Tree(2_500, 20); };
        var ahead = DateTime.UtcNow.AddHours(1);
        File.WriteAllText(Side(server), System.Text.RegularExpressions.Regex.Replace(File.ReadAllText(Side(server)), "\"at\":\"[^\"]*\"", $"\"at\":\"{ahead:o}\""));
        File.SetLastWriteTimeUtc(Store.MarkerPath("hold-usage.swept"), ahead);
        HoldUsage.SampleDetached([server]);
        Assert.Equal(1, calls);
        HoldUsage.SampleDetached([server]);
        Assert.Equal(1, calls);                                            // and then it is not due again
        var own = Server("own");                                           // a foreground hold reads its own work by the same rule
        (own.Hold, own.OwnerPid, own.UsageAtUtc) = (true, Environment.ProcessId, ahead);
        HoldUsage.SampleOwn(own);
        Assert.Equal(2, calls);
    }

    [Fact]
    public void AStarvingRunThatFitsTheMeasuredRoom_StartsAsOneThatIsNotStarvingDoes()
    {
        RunRecord[] admitted = [Agents(2.5)];                              // the bookings are past the budget
        Assert.True(Starts(Waits("w", 1), admitted, measured: true));
        Assert.True(Starts(Waits("w", 10), admitted, measured: true));
        Assert.False(Starts(Waits("w", 10), admitted));
    }

    [Fact]
    public void ASweepWithNothingDue_IsStillASweep()
    {
        HoldUsage.SampleLive();
        Assert.True(File.Exists(Store.MarkerPath("hold-usage.swept")));    // or every pass would read the whole store again
    }

    [Fact]
    public void AWaitersPassSamples_WithNobodyRunningATmanCommand()
    {
        _home.WriteFile("tman.kdl", """queue "default" { cores 2; mem "4g" }""");
        HoldUsage.Sampler = _ => Tree(2_500, 20);
        var server = Server();
        Store.Save(server);
        Assert.Equal(Arbiter.Outcome.Done, Arbiter.Pass("default", null, TimeSpan.FromSeconds(5)));
        Assert.True(File.Exists(Side(server)));
    }

    [Fact]
    public void APassJudgesIdleOnce_SoEveryRuleOfItChargesTheSame()
    {
        HoldUsage.Sampler = _ => Tree(2_500, 20);
        var r = Server();
        Store.Save(r);
        SweptQuietFor(r, 3);
        HoldUsage.JudgeOnce([r], DateTime.UtcNow);
        File.Delete(Side(r));                                          // another tman's sweep, in the middle of the pass
        Assert.Equal(0, Admission.ChargeOf(r).Cores);
        Store.Save(r);
        Assert.Equal(1, Admission.ChargeOf(Store.Load(r.Id)!).Cores);  // and it is never stored
    }

    [Fact]
    public void TheQueueReport_SaysWhoMayHaveAnIdleRunsCores_AndNeverThatItUsesLessThanNothing()
    {
        HoldUsage.Sampler = _ => Tree(2_500, 20);
        var r = Server();
        r.CurrentMemMb = 2000;                                         // over its memory, idle on its core
        Store.Save(r);
        SweptQuietFor(r, 3);
        Assert.Equal(new Admission.AdmissionCost(0, 1488), Admission.OverBooking(r));
        string Text()
        {
            var snap = QueueReport.Take(new NamedQueue("default", 2, 8192, TimeSpan.FromHours(8), 1, 1024), [r], null, null, DateTime.UtcNow);
            return QueueReport.Text([snap], new Dictionary<string, string>(), DateTime.UtcNow);
        }
        Assert.Contains("free for runs that end (not for holds or services)", Text());
        r.Exclusive = true;                                            // nothing starts beside it
        Assert.Contains("idle for", Text());
        Assert.DoesNotContain("are free for", Text());
    }

    static RunRecord JobHold(string id, string runner, long peak, DateTime at, string kind = "ci") => new()
    {
        Id = id, Name = "hold", Command = "hold", Args = [], Hold = true, Detached = true, HeldRunning = false, State = RunState.Exited,
        Labels = new SortedDictionary<string, string> { ["kind"] = kind, ["agent"] = $"{kind}:{runner}:acme/app:Checks/frontend" },
        AdmittedMemMb = 5376, AdmittedCores = 3, AdmittedUtc = at, HeartbeatUtc = at.AddMinutes(4), PeakMemMb = peak, OwnerPid = 1,
    };

    [Fact]
    public void ACiJobsHoldIsTakenAtWhatThatJobHasUsedOnAnyRunner()
    {
        for (var i = 0; i < 3; i++)
        {
            Assert.Null(History.PredictJob(JobHold("n", "r1", 0, T0), 5376));
            History.RecordJob(JobHold("h" + i, "r" + i, 2000 + 200 * i, T0.AddMinutes(i * 10)));
        }
        var now = T0.AddHours(1);
        var fresh = JobHold("f", "r9", 0, now);
        fresh.State = RunState.Running; fresh.HeartbeatUtc = now;
        fresh.Prediction = History.PredictJob(fresh, 5376);
        Assert.Equal(3000, fresh.Prediction!.MemMb);                             // 2400 x 1.25
        Assert.Equal(3000, Measured.ToComeMb(fresh, now.AddMinutes(1)));         // not the 5376 it booked
        Assert.Equal(20_000, History.PredictJob(fresh, 80_000)!.MemMb);          // a quarter of the booking at least
        Assert.Null(History.PredictJob(JobHold("a", "r1", 0, now, kind: "agent"), 5376));
    }

    [Fact]
    public void AHoldWhoseMemoryIsLevelForAnHourGrowsNoMoreUntilItRisesAgain()
    {
        var r = JobHold("c", "x", 0, T0, kind: "container");
        (r.State, r.HeldRunning, r.AdmittedMemMb) = (RunState.Running, true, 2000);
        HoldUsage.Sampler = _ => Tree(1_000, 1_000);
        for (var m = 0; m <= 55; m += 5) HoldUsage.Sample(r, T0.AddMinutes(m));
        Assert.Equal(250, Measured.ToComeMb(r, T0.AddMinutes(55)));              // a quarter of the 1000 it has not used
        HoldUsage.Sampler = _ => Tree(1_000, 1_060);                             // a few MB more is level still
        HoldUsage.Sample(r, T0.AddMinutes(60));
        Assert.Equal(0, Measured.ToComeMb(r, T0.AddMinutes(60)));
        Assert.Equal(235, Measured.ToComeMb(r, T0.AddMinutes(75)));              // no fresh sample: not known to be level
        HoldUsage.Sampler = _ => Tree(1_000, 1_400);
        HoldUsage.Sample(r, T0.AddMinutes(76));
        Assert.Equal(150, Measured.ToComeMb(r, T0.AddMinutes(76)));
    }

    static RunRecord VmHold()
    {
        var r = Hold("vm1");
        r.Labels = new SortedDictionary<string, string> { ["kind"] = "vm", ["vm"] = "win-a1" };
        (r.AdmittedCores, r.AdmittedMemMb) = (4, 6144);
        return r;
    }

    /// <summary>What the sweep stored for <paramref name="r"/> after one reading at <paramref name="now"/>, with the machine's process and its use given.</summary>
    static void VmSample(RunRecord r, DateTime now, int? pid, long jiffies = 0, long mb = 0)
    {
        HoldUsage.VmPid = (name, _) => name == "win-a1" ? pid : null;
        HoldUsage.Sampler = p => p == pid ? Tree(jiffies, mb) : Tree(1_000, 3);   // the owner: a script that waits
        HoldUsage.Sample(r, now);
    }

    [Fact]
    public void AVirtualMachinesMemoryIsReadFromTheMachine_SoOnlyTheRestIsStillToCome()
    {
        var r = VmHold();
        VmSample(r, T0, null);                                                   // still being made, or not to be found
        Assert.Equal(6144, Measured.ToComeMb(r, T0));
        VmSample(r, T0.AddMinutes(1), 4242, 5_000, 5_900);
        Assert.Equal(244, Measured.ToComeMb(r, T0.AddMinutes(1)));               // 5900 of it is in the host's use already
        Assert.Equal(5_900, HoldUsage.Reported(r).PeakMemMb);
        Assert.Equal(6144, Measured.ToComeMb(r, T0.AddMinutes(12)));             // no fresh reading: nothing is known
        VmSample(r, T0.AddMinutes(13), 4242, 5_100, 6_400);                      // QEMU's own memory comes on top of the machine's
        Assert.Equal(0, Measured.ToComeMb(r, T0.AddMinutes(13)));
    }

    [Fact]
    public void AVirtualMachineStartedAgain_StillHasItsMemoryToTake_AndNoCpuOfTheLastOneIsCounted()
    {
        var r = VmHold();
        for (var m = 0; m <= 70; m += 5) VmSample(r, T0.AddMinutes(m), 4242, 50_000, 6_000);
        Assert.Equal(0, Measured.ToComeMb(r, T0.AddMinutes(70)));                // level for an hour
        var (cores, cpu) = (r.PeakCores, r.CpuSeconds);
        VmSample(r, T0.AddMinutes(71), 5151, 900_000, 400);
        Assert.Equal(5_744, Measured.ToComeMb(r, T0.AddMinutes(71)));
        Assert.Equal((cores, cpu), (r.PeakCores, r.CpuSeconds));
    }

    [Fact]
    public void AHoldAnOlderTmanReadFromItsOwner_IsReadFromTheMachineWithoutAJumpInCpu()
    {
        var r = VmHold();
        (r.UsageJiffies, r.UsageAtUtc, r.UsageBusyUtc, r.UsagePeakUtc, r.PeakMemMb) = (1_000, T0, T0, T0, 3);
        Assert.Equal(6144, Measured.ToComeMb(r, T0));
        VmSample(r, T0.AddSeconds(30), 4242, 900_000, 5_000);
        Assert.Equal(0, r.PeakCores);
        Assert.Equal(1_144, Measured.ToComeMb(r, T0.AddSeconds(30)));
    }

    [Fact]
    public void AWorkingVirtualMachine_KeepsItsCoresThoughItsOwnerOnlyWaits()
    {
        var r = VmHold();
        var j = 0L;
        for (var m = 0; m <= 180; m += 5) VmSample(r, T0.AddMinutes(m), 4242, j += 30_000, 5_000);
        Assert.Null(HoldUsage.IdleSince(r, T0.AddMinutes(180)));
        var lost = VmHold();
        for (var m = 0; m <= 180; m += 5) VmSample(lost, T0.AddMinutes(m), null);
        Assert.Null(HoldUsage.IdleSince(lost, T0.AddMinutes(180)));              // never seen is not idle
    }

    [Fact]
    public void AVirtualMachineThatIsGone_IsChargedItsWholeBookingAtOnce()
    {
        var r = VmHold();
        for (var m = 0; m <= 70; m += 5) VmSample(r, T0.AddMinutes(m), 4242, 50_000, 6_000);
        Assert.Equal(0, Measured.ToComeMb(r, T0.AddMinutes(70)));
        VmSample(r, T0.AddMinutes(71), null);
        Assert.Equal(6144, Measured.ToComeMb(r, T0.AddMinutes(71)));
        Assert.Equal(6_000, r.PeakMemMb);                                        // what the hold reports in the end stays
    }

    [Fact]
    public void AVirtualMachineStartedAgain_ThatStillGrows_IsNotLevel()
    {
        var r = VmHold();
        VmSample(r, T0, 4242, 50_000, 6_000);
        // ten seconds apart, a few MB each: no two readings differ by what counts as a rise
        for (var t = 0; t <= 3 * 360; t++) VmSample(r, T0.AddMinutes(5).AddSeconds(10 * t), 5151, 1_000, 1_000 + 25 * t / 6);
        Assert.Equal(6144 - 5_500, Measured.ToComeMb(r, T0.AddMinutes(185)));    // under the last one's peak, and rising
    }

    [Fact]
    public void AnOlderTmansReadingOfTheOwner_SaysNothingOfTheMachine()
    {
        var r = VmHold();
        (r.PeakMemMb, r.UsageAtUtc, r.UsagePeakUtc, r.UsageBusyUtc) = (3, T0.AddHours(3), T0, T0);
        Assert.Null(HoldUsage.IdleSince(r, T0.AddHours(3)));
        Assert.Equal(6144, Measured.ToComeMb(r, T0.AddHours(3)));
        Assert.Null(HoldUsage.ActiveAt(r, T0.AddHours(3)));            // the owner's work, not the machine's
        r.UsageVmPid = 4242;
        Assert.Equal(T0, HoldUsage.ActiveAt(r, T0.AddHours(3)));
    }

    [Fact]
    public void ASweepStoresWhatItReadOfAVirtualMachine()
    {
        var r = VmHold();
        r.AdmittedUtc = DateTime.UtcNow.AddMinutes(-20);
        Store.Save(r);
        HoldUsage.VmPid = (_, _) => 4242;
        HoldUsage.Sampler = p => p == 4242 ? Tree(100, 5_000) : Tree(1, 3);
        HoldUsage.SampleDetached([r]);
        Assert.Equal(1_144, Measured.ToComeMb(r, DateTime.UtcNow));
        var side = HoldUsage.ReadSide(r.Id)!;
        Assert.Equal((4242, 5_000L, 5_000L), (side.UsageVmPid, side.UsageVmMemMb, side.UsageVmLevelMb));
    }

    [Fact]
    public void QemusArgumentsNameTheMachine()
    {
        string[] Argv(params string[] rest) => ["/opt/qemu-system-x86_64", "-S", .. rest, ""];
        Assert.True(HoldUsage.RunsVm(Argv("-name", "win-a1"), "win-a1"));
        Assert.True(HoldUsage.RunsVm(Argv("-name", "guest=win-a1,debug-threads=on"), "win-a1"));
        Assert.True(HoldUsage.RunsVm(Argv("-name", "win-a1,process=x"), "win-a1"));
        Assert.False(HoldUsage.RunsVm(Argv("-name", "win-a12"), "win-a1"));
        Assert.False(HoldUsage.RunsVm(Argv("-drive", "win-a1"), "win-a1"));
        Assert.False(HoldUsage.RunsVm(Argv("-name"), "win-a1"));
        Assert.True(HoldUsage.RunsVm(["/usr/bin/kvm", "-name", "win-a1"], "win-a1"));
        Assert.False(HoldUsage.RunsVm(["/usr/bin/tail", "-name", "win-a1"], "win-a1"));
        Assert.False(HoldUsage.RunsVm([], "win-a1"));
    }
}
