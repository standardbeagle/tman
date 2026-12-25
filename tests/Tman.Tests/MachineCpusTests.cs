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

    const string InAScope = "0::/user.slice/user-1000.slice/tman-1.scope\n";

    static Func<string, string?> Files(params (string Dir, string Cpus)[] files) => path =>
        files.Where(f => $"/sys/fs/cgroup{f.Dir}/cpuset.cpus.effective" == path).Select(f => f.Cpus).FirstOrDefault();

    [Fact]
    public void A_cpuset_is_read_from_the_nearest_cgroup_that_has_one() =>
        Assert.Equal(5, Host.CpusetCpus(InAScope, Files(("/user.slice", "0-3,8\n"), ("", "0-15\n"))));

    [Fact]
    public void A_containers_cpuset_at_the_root_narrows() => Assert.Equal(2, Host.CpusetCpus("0::/\n", Files(("", "2-3\n"))));

    [Theory]
    [InlineData(null)]
    [InlineData("4:cpuset:/docker/x\n")]
    [InlineData(InAScope)]
    public void No_cpuset_that_can_be_read_narrows_nothing(string? cgroup) => Assert.Null(Host.CpusetCpus(cgroup, _ => null));

    [Theory]
    [InlineData("0", 1)]
    [InlineData("0-7\n", 8)]
    [InlineData("0,2,4-5", 4)]
    [InlineData("", null)]
    [InlineData("3-1", null)]
    [InlineData("x", null)]
    public void A_cpu_list_is_counted(string list, int? cpus) => Assert.Equal(cpus, Host.CountCpuList(list));

    [Fact]
    public async Task A_tman_launched_with_DOTNET_PROCESSOR_COUNT_budgets_the_machine_not_the_variable()
    {
        if (Host.Cores < 3) return;
        using var home = new TempDir();
        using var cwd = new TempDir();
        var env = new Dictionary<string, string> { ["DOTNET_PROCESSOR_COUNT"] = "2", ["TMAN_HOST_LOAD"] = "off" };
        var r = await TmanProcess.Run(home.Path, cwd.Path, env, "queue", "--json");
        Assert.Equal(0, r.Exit);
        Assert.Equal(Host.Cores, HostCoresIn(r.Out));
    }

    // Every tman in a run under limit-cpus inherits its affinity. One of them budgeted the CPUs it was held to, less the user's reserve
    // for the whole machine: 0 cores, and its passes over the shared queue started nobody (2026-12-25).
    [Fact]
    public async Task A_tman_inside_a_run_held_to_one_cpu_budgets_the_machine()
    {
        if (OperatingSystem.IsMacOS()) return;   // has no limit-cpus
        Assert.True(Host.Cores >= 2, $"needs at least 2 CPUs to tell the machine from one of them, has {Host.Cores}");
        using var home = new TempDir();
        using var cwd = new TempDir();
        var env = new Dictionary<string, string> { ["TMAN_HOST_LOAD"] = "off" };
        var dotnet = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet";
        var r = await TmanProcess.Run(home.Path, cwd.Path, env, "run", "--no-queue", "--limit-cpus", "1", "--",
            dotnet, typeof(Tman.Program).Assembly.Location, "queue", "--json");
        Assert.True(r.Exit == 0, r.Err);
        Assert.Equal(Host.Cores, HostCoresIn(r.Out));
    }

    static double HostCoresIn(string json)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(json[json.IndexOf('{')..(json.LastIndexOf('}') + 1)]);
        return doc.RootElement.GetProperty("host").GetProperty("cores").GetDouble();
    }
}
