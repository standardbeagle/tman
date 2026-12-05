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

    [Fact]
    public void HostCores_FollowTheAffinityMask_NotProcessorCount()
    {
        // ProcessorCount is what DOTNET_PROCESSOR_COUNT or a quota says; the budget must not take it from there
        if (Host.AffinityCpus() is not { } affinity) return;
        Assert.Equal(affinity, Host.Cores);
        Assert.True(Host.Cores <= Host.MachineCpus);
    }

    [Fact]
    public async Task A_tman_launched_with_DOTNET_PROCESSOR_COUNT_budgets_the_machine_not_the_variable()
    {
        if (Host.AffinityCpus() is not { } affinity || affinity < 3) return;
        using var home = new TempDir();
        using var cwd = new TempDir();
        var env = new Dictionary<string, string> { ["DOTNET_PROCESSOR_COUNT"] = "2", ["TMAN_HOST_LOAD"] = "off" };
        var r = await TmanProcess.Run(home.Path, cwd.Path, env, "queue", "--json");
        Assert.Equal(0, r.Exit);
        using var doc = System.Text.Json.JsonDocument.Parse(r.Out);
        Assert.Equal(affinity, doc.RootElement.GetProperty("host").GetProperty("cores").GetDouble());
    }
}
