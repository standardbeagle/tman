using System.Diagnostics;
using System.Text.Json;
using Tman;
using Xunit;

namespace Tman.Tests;

/// <summary>max-cpu as a limit: how it is read, the quotas it becomes, and how a throttled run is reported.</summary>
public class CpuLimitTests
{
    [Theory]
    [InlineData("limit")]
    [InlineData("kill")]
    public void MaxCpuAction_ReadsLimitOrKill(string value)
    {
        var caps = Caps.With(new Caps(), "max-cpu-action", value, "max-cpu-action");
        Assert.Equal(value, caps.MaxCpuAction);
        Assert.Equal(value == "kill", caps.KillsOnCpu());
    }

    [Theory]
    [InlineData("cull")]
    [InlineData("Kill")]
    [InlineData("")]
    public void MaxCpuAction_RefusesAnythingElse(string value)
    {
        var e = Assert.Throws<FormatException>(() => Caps.With(new Caps(), "max-cpu-action", value, "--max-cpu-action"));
        Assert.Contains("bad --max-cpu-action", e.Message);
        Assert.Contains("limit or kill", e.Message);
    }

    [Fact]
    public void MaxCpu_LimitsByDefault_AndTheActionMergesLikeEveryOtherCap()
    {
        Assert.False(new Caps { MaxCpuPct = 98 }.KillsOnCpu());
        var merged = new Caps { MaxCpuPct = 50 }.MergeOver(new Caps { MaxCpuPct = 98, MaxCpuAction = "kill" });
        Assert.Equal(50, merged.MaxCpuPct);
        Assert.True(merged.KillsOnCpu());
        Assert.False(new Caps { MaxCpuAction = "limit" }.MergeOver(merged).KillsOnCpu());
    }

    [Fact]
    public void MaxCpuAction_IsAKey_AndReadFromConfig()
    {
        Assert.Contains("max-cpu-action", Caps.Keys);
        using var proj = new TempDir();
        proj.WriteFile(Config.FileName, """
            defaults {
                max-cpu 98
            }
            alias "t" {
                command "true"
                max-cpu-action "kill"
            }
            """);
        var config = Config.Load(proj.Path)!;
        Assert.True(Config.EffectiveCaps(config.Aliases["t"], new Caps(), config).KillsOnCpu());
        Assert.False(Config.EffectiveCaps(null, new Caps(), config).KillsOnCpu());
    }

    [Theory]
    [InlineData("max 100000", null)]
    [InlineData("400000 100000", 4.0)]
    [InlineData("20000 100000\n", 0.2)]
    [InlineData("50000 50000", 1.0)]
    [InlineData("garbage", null)]
    [InlineData("", null)]
    public void ParseCpuMax_ReadsQuotaOverPeriodAsCores(string text, double? cores) =>
        Assert.Equal(cores, Confinement.ParseCpuMax(text));

    [Fact]
    public void ParseCpuStat_ReadsTheThrottleCounters()
    {
        Assert.Equal(new CpuStat(17, 2_500_000), Confinement.ParseCpuStat(
            "usage_usec 9000\nuser_usec 8000\nsystem_usec 1000\nnr_periods 40\nnr_throttled 17\nthrottled_usec 2500000\nnr_bursts 0\n"));
        // a cgroup without the cpu controller reports usage only
        Assert.Null(Confinement.ParseCpuStat("usage_usec 9000\nuser_usec 8000\nsystem_usec 1000\n"));
    }

    [Fact]
    public void ReadEnclosing_FindsTheTightestQuotaAndCeilingAboveTheProcess()
    {
        using var tree = new TempDir();
        var root = tree.Mkdir("cg");
        // the root's own files are the machine's and are never read
        tree.WriteFile("cg/cpu.max", "10000 100000");
        tree.Mkdir("cg/user.slice/fleet.scope/inner");
        tree.WriteFile("cg/user.slice/cpu.max", "max 100000");
        tree.WriteFile("cg/user.slice/memory.max", "8589934592");
        tree.WriteFile("cg/user.slice/fleet.scope/cpu.max", "400000 100000");
        tree.WriteFile("cg/user.slice/fleet.scope/memory.max", "max");
        tree.WriteFile("cg/user.slice/fleet.scope/inner/cpu.max", "800000 100000");

        var limits = Confinement.ReadEnclosing(root, Path.Combine(root, "user.slice/fleet.scope/inner"));

        Assert.Equal(4.0, limits.Cpus);
        Assert.Equal(Path.Combine(root, "user.slice/fleet.scope"), limits.CpuDir);
        Assert.Equal(8589934592, limits.MemBytes);
        Assert.Equal(default, Confinement.ReadEnclosing(root, Path.Combine(root, "elsewhere")));
    }

    [Theory]
    [InlineData(15.68, 1568)]
    [InlineData(0.2, 20)]
    [InlineData(0.001, 1)]
    [InlineData(0.155, 16)]
    // --max-cpu 1.666667 (a fifth of a core) on a 12-CPU machine: 0.20000004 cores, the noise of a percentage written with six decimals
    [InlineData(1.666667 / 100 * 12, 20)]
    [InlineData(0.2001, 21)]
    public void ScopeQuota_IsAWholePercentOfOneCpu_RoundedUp(double cores, long pct) =>
        Assert.Equal(pct, Confinement.ScopeQuotaPercent(cores));

    [Theory]
    [InlineData(0.2, 20000)]
    [InlineData(4, 400000)]
    // below the kernel's 1 ms floor
    [InlineData(0.001, 1000)]
    [InlineData(1.666667 / 100 * 12, 20000)]
    [InlineData(0.200011, 20002)]
    public void CgroupQuota_IsMicrosPerPeriod(double cores, long micros) =>
        Assert.Equal(micros, Confinement.QuotaMicros(cores));

    [Theory]
    [InlineData(15.68, 16, 9800u)]
    [InlineData(1, 8, 1250u)]
    [InlineData(0.00001, 64, 1u)]
    [InlineData(32, 16, 10000u)]
    public void JobCpuRate_IsHundredthsOfAPercentOfTheMachine(double cores, int cpus, uint rate) =>
        Assert.Equal(rate, Confinement.CpuRateOf(cores, cpus));

    [Fact]
    public void ARunHeldToItsQuota_IsReportedThrottled_InJsonAndInStatus()
    {
        var held = new RunRecord
        {
            Id = "heldrun", Command = "/bin/sh", Args = [], State = RunState.Running, ProjectRoot = "/w", Cwd = "/w",
            CpuLimitCores = 1.6, CpuLimitedBy = "scope", ThrottledPeriods = 412, ThrottledSeconds = 31.2, ThrottledNow = true,
        };
        var free = new RunRecord { Id = "freerun", Command = "/bin/sh", Args = [], State = RunState.Running, ProjectRoot = "/w", Cwd = "/w" };

        using var doc = JsonDocument.Parse(JsonReport.Runs([held, free], [held, free]));
        var runs = doc.RootElement.GetProperty("runs");
        var limit = runs[0].GetProperty("cpuLimit");
        Assert.Equal(1.6, limit.GetProperty("cores").GetDouble());
        Assert.Equal("scope", limit.GetProperty("by").GetString());
        Assert.Equal(412, limit.GetProperty("throttledPeriods").GetInt64());
        Assert.Equal(31.2, limit.GetProperty("throttledSeconds").GetDouble());
        Assert.True(limit.GetProperty("throttledNow").GetBoolean());
        Assert.Equal(JsonValueKind.Null, runs[1].GetProperty("cpuLimit").ValueKind);

        var label = Program.CpuLimitLabel(held);
        Assert.Contains("1.6 cores (systemd scope)", label);
        Assert.Contains("throttled 412 periods", label);
        Assert.Contains("throttled now", label);
        Assert.Null(Program.CpuLimitLabel(free));
        // a Windows job counts no periods
        Assert.Equal("2 cores (job object)", Program.CpuLimitLabel(new RunRecord
        {
            Id = "job", Command = "x", Args = [], CpuLimitCores = 2, CpuLimitedBy = "job",
        }));
    }

    [Fact]
    public void DescribeCaps_SaysWhenMaxCpuKills()
    {
        Assert.Equal("max-cpu 98%", Program.DescribeCaps(new Caps { MaxCpuPct = 98 }));
        Assert.Equal("max-cpu 98% (kill)", Program.DescribeCaps(new Caps { MaxCpuPct = 98, MaxCpuAction = "kill" }));
    }

    [Fact]
    public void Help_SaysMaxCpuLimits_AndNamesTheKillAction()
    {
        Assert.Contains("--max-cpu-action A  limit (the default) or kill", Help.RunFlags);
        Assert.Contains("throttled and finishes, never killed", Help.RunFlags);
        Assert.DoesNotContain("kill above P%", Help.RunFlags);
    }

    [LinuxFact("builds a systemd-run command line")]
    public void AScope_CarriesItsQuota_AndIsCollectedUnlessItHasAMemoryCeilingToAskAbout()
    {
        if (Environment.GetEnvironmentVariable("PATH")!.Split(':').All(d => !File.Exists(Path.Combine(d, "systemd-run"))))
            Assert.Fail("needs systemd-run on PATH to build its command line");

        var cpuOnly = new ProcessStartInfo("make");
        cpuOnly.ArgumentList.Add("-j8");
        Confinement.WrapInScope(cpuOnly, "tman-x.scope", memBytes: null, cpuCores: 15.68, ownsMem: false);
        var args = cpuOnly.ArgumentList.ToList();
        Assert.Contains("--collect", args);
        Assert.Contains("CPUQuota=1568%", args);
        Assert.DoesNotContain(args, a => a.StartsWith("MemoryMax="));
        Assert.Equal(["--", "make", "-j8"], args[^3..]);
        Assert.False(cpuOnly.Environment.ContainsKey(Confinement.MemScopeEnvVar));

        var both = new ProcessStartInfo("make");
        Confinement.WrapInScope(both, "tman-y.scope", memBytes: 96 * 1024 * 1024, cpuCores: 0.5, ownsMem: true);
        Assert.DoesNotContain("--collect", both.ArgumentList);
        Assert.Contains("MemoryMax=100663296", both.ArgumentList);
        Assert.Contains("CPUQuota=50%", both.ArgumentList);
        Assert.Equal("tman-y.scope", both.Environment[Confinement.MemScopeEnvVar]);
    }
}
