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
    public void ASweepReadsAtMostEightDueHolds_NotAHoldReadLessThanTenSecondsAgo_AndNotOftenerThanFiveSeconds()
    {
        HoldUsage.Sampler = _ => Tree(100, 250);
        var holds = Enumerable.Range(0, 12).Select(i => Hold($"h{i:00}")).ToList();
        foreach (var h in holds) Store.Save(h);
        HoldUsage.SampleDetached(holds);
        Assert.Equal(8, Store.LoadLive().Count(r => r.PeakMemMb == 250));
        HoldUsage.SampleDetached(Store.LoadLive());                    // within the five seconds: nothing more is read
        Assert.Equal(8, Store.LoadLive().Count(r => r.PeakMemMb == 250));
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
}
