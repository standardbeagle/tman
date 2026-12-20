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
    static readonly DateTime T0 = new(2027, 1, 15, 7, 0, 0, DateTimeKind.Utc);

    public HoldUsageTests() => Environment.SetEnvironmentVariable("TMAN_HOME", _home.Path);

    public void Dispose()
    {
        HoldUsage.Sampler = _prevSampler;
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
}
