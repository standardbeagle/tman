using Tman;
using Xunit;

namespace Tman.Tests;

public class MachineCpusTests
{
    [Fact]
    public void ProcStat_CountsOneLinePerOnlineCpu_NotTheAggregateLine()
    {
        const string stat = "cpu  10 0 5 100 0 0 0 0 0 0\ncpu0 5 0 2 50 0 0 0 0 0 0\ncpu1 5 0 3 50 0 0 0 0 0 0\n" +
                            "cpu7 1 0 0 1 0 0 0 0 0 0\nintr 1 2 3\nctxt 99\nbtime 1\nprocesses 4\n";
        Assert.Equal(3, Host.CountProcStatCpus(stat));
    }

    [Fact]
    public void ProcStat_WithNoPerCpuLines_IsUnknown() => Assert.Null(Host.CountProcStatCpus("cpu  1 2 3\nintr 0\n"));

    [Fact]
    public void TheMachine_IsNeverSmallerThanWhatThisProcessIsHeldTo() =>
        // A quota or DOTNET_PROCESSOR_COUNT can only narrow ProcessorCount below the machine, never widen it.
        Assert.True(Host.MachineCpus >= Environment.ProcessorCount);
}
