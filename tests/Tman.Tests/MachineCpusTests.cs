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

    [Theory]
    [InlineData("0", 1)]
    [InlineData("0-7\n", 8)]
    [InlineData("0,2,4-5", 4)]
    [InlineData("", null)]
    [InlineData("3-1", null)]
    [InlineData("x", null)]
    public void A_cpu_list_is_counted(string list, int? cpus) => Assert.Equal(cpus, Host.CpuList(list)?.Count);

    [Theory]
    [InlineData("0-7", "0-7\n", 8)]          // an ordinary machine
    [InlineData("2-3,6", null, 3)]           // a container on cgroup v1
    [InlineData("0-3", "0-31\n", 4)]         // a container in the host's cgroup namespace
    [InlineData("0-31", "4-7\n", 4)]         // a container in the host's PID namespace
    [InlineData("0-1,8-127", "0-7\n", 2)]    // CPUs 2-7 isolated, 8-127 not there
    [InlineData(null, "0-3\n", 4)]           // /proc/1 hidden
    [InlineData(null, null, null)]
    [InlineData("0-1", "2-3\n", null)]
    public void The_systems_cpus_are_those_pid_1_and_the_cgroup_root_both_name(string? pid1, string? root, int? cpus) =>
        Assert.Equal(cpus, Host.SystemCpus(pid1 is null ? null : $"Name:\tinit\nCpus_allowed:\tff\nCpus_allowed_list:\t{pid1}\nMems_allowed_list:\t0\n", root));

    [Fact]
    public void A_status_file_without_the_line_names_no_cpus() => Assert.Null(Host.SystemCpus("Name:\tsh\n", null));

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
    public async Task Two_tmans_held_to_different_cpus_read_the_same_budget()
    {
        if (OperatingSystem.IsMacOS()) return;   // has no limit-cpus
        Assert.True(Host.Cores >= 2, $"needs at least 2 CPUs to tell the machine from one of them, has {Host.Cores}");
        using var home = new TempDir();
        using var cwd = new TempDir();
        // all but one core is the user's: held to one CPU, the old reading left a budget of 0
        home.WriteFile("tman.kdl", $"user-reserve {{ cores {Host.Cores - 1:0} }}\nqueue \"build\" {{ cores {Host.Cores:0}; mem \"1g\" }}\n");
        var env = new Dictionary<string, string> { ["TMAN_HOST_LOAD"] = "off" };
        var dotnet = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet";
        var free = await TmanProcess.Run(home.Path, cwd.Path, env, "queue", "--json");
        var held = await TmanProcess.Run(home.Path, cwd.Path, env, "run", "--no-queue", "--limit-cpus", "1", "--",
            dotnet, typeof(Tman.Program).Assembly.Location, "queue", "--json");
        Assert.True(free.Exit == 0, free.Err);
        Assert.True(held.Exit == 0, held.Err);
        Assert.Equal(Host.Cores, HostCoresIn(held.Out));
        Assert.Equal(1, BudgetCoresIn(free.Out));
        Assert.Equal(1, BudgetCoresIn(held.Out));
    }

    // Under limit-mem the runtime reports the job object's limit as the machine's memory.
    [Fact]
    public async Task A_tman_held_to_less_memory_on_Windows_reads_the_machines()
    {
        if (!OperatingSystem.IsWindows()) return;   // Linux reads /proc/meminfo, which no run's limit changes
        using var home = new TempDir();
        using var cwd = new TempDir();
        var env = new Dictionary<string, string> { ["TMAN_HOST_LOAD"] = "off" };
        var dotnet = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet";
        var free = await TmanProcess.Run(home.Path, cwd.Path, env, "queue", "--json");
        var held = await TmanProcess.Run(home.Path, cwd.Path, env, "run", "--no-queue", "--limit-mem", "1g", "--",
            dotnet, typeof(Tman.Program).Assembly.Location, "queue", "--json");
        Assert.True(free.Exit == 0, free.Err);
        Assert.True(held.Exit == 0, held.Err);
        Assert.True(HostMemIn(free.Out) > 1024, $"needs more than the limit of 1 GB to tell them apart, has {HostMemIn(free.Out)} MB");
        Assert.Equal(HostMemIn(free.Out), HostMemIn(held.Out));
    }

    static long HostMemIn(string json)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(json[json.IndexOf('{')..(json.LastIndexOf('}') + 1)]);
        return doc.RootElement.GetProperty("host").GetProperty("memMb").GetInt64();
    }

    static double BudgetCoresIn(string json)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(json[json.IndexOf('{')..(json.LastIndexOf('}') + 1)]);
        return doc.RootElement.GetProperty("queues").EnumerateArray().Single(q => q.GetProperty("name").GetString() == "build")
            .GetProperty("budget").GetProperty("cores").GetDouble();
    }

    static double HostCoresIn(string json)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(json[json.IndexOf('{')..(json.LastIndexOf('}') + 1)]);
        return doc.RootElement.GetProperty("host").GetProperty("cores").GetDouble();
    }
}
