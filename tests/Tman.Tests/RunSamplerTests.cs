using System.Text.Json;
using Tman;
using Xunit;

namespace Tman.Tests;

/// <summary>What a run needed, and whether it had room to show it.</summary>
[Collection("cwd")]
public class RunSamplerTests : IDisposable
{
    readonly TempDir _home = new();
    readonly string? _prevHome = Environment.GetEnvironmentVariable("TMAN_HOME");
    readonly string? _prevParent = Environment.GetEnvironmentVariable(Runner.ParentIdEnvVar);

    public RunSamplerTests()
    {
        Environment.SetEnvironmentVariable("TMAN_HOME", _home.Path);
        Environment.SetEnvironmentVariable(Runner.ParentIdEnvVar, null);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("TMAN_HOME", _prevHome);
        Environment.SetEnvironmentVariable(Runner.ParentIdEnvVar, _prevParent);
        _home.Dispose();
    }

    static RunRecord Run(double wall = 0) => new() { Id = "r", Command = "cc", Args = [], Pid = 1, WallSeconds = wall };

    /// <summary>A run that looks like <paramref name="at"/> says, sampled once a second.</summary>
    static RunRecord Sampled(int seconds, Func<int, RunSampler.Look?> at)
    {
        var (r, t) = (Run(seconds), 0);
        var sampler = new RunSampler(_ => at(t));
        for (t = 1; t <= seconds; t++) sampler.Tick(r, t);
        sampler.Finish(r);
        return r;
    }

    static RunSampler.Look Own(long need, long cache = 0, long? peak = null, double mem = 0, double cpu = 0, long? limit = null) =>
        new(need, cache, peak, mem, cpu, limit, "cgroup");

    [Fact]
    public void TheHighestNeed_TheMedianCache_AndTheKernelsPeak()
    {
        // cache: 10 samples at 160 MB, 11 at 1600 MB, so the median is the larger
        var r = Sampled(21, t => Own(need: t == 7 ? 900 : 300, cache: t <= 10 ? 160 : 1600, peak: 2500, limit: t < 5 ? null : 4096));
        Assert.Equal(900, r.MemNeedMb);
        Assert.Equal(1600, r.ActiveCacheMb);
        Assert.Equal(2500, r.MemPeakMb);
        Assert.Equal(4096, r.MemLimitMb);
        Assert.Equal("cgroup", r.ConditionsFrom);
        Assert.Equal((true, true), (r.MemClean, r.CpuClean));
    }

    [Fact]
    public void Growth_IsSmoothed_SoOneAllocationIsNotATrend()
    {
        var steady = Sampled(120, t => Own(100 + 10 * t));
        Assert.InRange(steady.MemGrowthMbPerMin!.Value, 590, 601);
        var step = Sampled(120, t => Own(t < 60 ? 100 : 700));
        // 600 MB in one second would be 36,000 MB a minute
        Assert.InRange(step.MemGrowthMbPerMin!.Value, 1000, 3000);
        Assert.Equal(0, Sampled(60, _ => Own(500)).MemGrowthMbPerMin);
    }

    [Fact]
    public void AStalledRun_IsNotMemoryClean_ButItsCpuIsJudgedApart()
    {
        var r = Sampled(100, t => Own(300, mem: 0.02 * t));
        Assert.Equal(2, r.MemStallSeconds!.Value, 2);
        Assert.Equal((false, true), (r.MemClean, r.CpuClean));
        var crowded = Sampled(100, t => Own(300, cpu: 0.3 * t));
        Assert.Equal((true, false), (crowded.MemClean, crowded.CpuClean));
    }

    [Fact]
    public void ARunShapedByItsLimitOrItsQuota_IsNotClean()
    {
        Assert.False(Sampled(60, _ => Own(980, limit: 1000)).MemClean);
        Assert.True(Sampled(60, _ => Own(900, limit: 1000)).MemClean);
        // cache filling the limit is what cache does
        Assert.True(Sampled(60, _ => Own(400, cache: 590, peak: 1000, limit: 1000)).MemClean);
        var r = Run(wall: 100);
        (r.CpuStallSeconds, r.ThrottledSeconds) = (1, 30);
        Assert.False(RunSampler.Clean(r).Cpu);
        // a quota somebody else set, on a run that shows little CPU stall for it
        Assert.True(Sampled(60, _ => Own(300) with { ThrottledShare = 0.05 }).CpuClean);
        Assert.False(Sampled(60, _ => Own(300) with { ThrottledShare = 0.06 }).CpuClean);
        var quota = Sampled(60, t => Own(300, cpu: 0.02 * t) with { ThrottledShare = 0.4 });
        Assert.Equal((true, false, 40.0), (quota.MemClean, quota.CpuClean, quota.CpuThrottledPct));
    }

    [Fact]
    public void TheHostsCounters_AreReadFromWhenTheRunBegan_AndNeverMixedWithItsCgroups()
    {
        var host = Sampled(50, t => new(200, MemStallSeconds: 9000 + 0.1 * t, CpuStallSeconds: 40_000, From: "host"));
        Assert.Equal(4.9, host.MemStallSeconds!.Value, 1);
        Assert.Equal("host", host.ConditionsFrom);
        // the first look finds the child still in tman's cgroup
        var moved = Sampled(50, t => t == 1 ? new(200, MemStallSeconds: 9000, CpuStallSeconds: 40_000, From: "host") : Own(200, mem: 0.2));
        Assert.Equal(0.2, moved.MemStallSeconds!.Value, 2);
        Assert.True(moved.MemClean);
    }

    [Fact]
    public void WhatWasNotMeasured_IsNull_NeverZeroOrClean()
    {
        var windows = Sampled(30, _ => new(700));
        Assert.Equal(700, windows.MemNeedMb);
        Assert.Null(windows.MemStallSeconds);
        Assert.Equal(((bool?)null, (bool?)null), (windows.MemClean, windows.CpuClean));
        var nothing = Sampled(30, _ => null);
        Assert.Null(nothing.MemNeedMb);
        Assert.Null(nothing.MemClean);
    }

    [Fact]
    public void ParsesTheKernelsFiles()
    {
        const long mb = 1024 * 1024;
        var (need, cache) = RunSampler.ParseStat(
        [
            $"anon {100 * mb}", $"file {900 * mb}", $"shmem {20 * mb}", $"kernel {50 * mb}", $"kernel_stack {2 * mb}", $"pagetables {3 * mb}",
            $"slab_reclaimable {40 * mb}", $"slab_unreclaimable {5 * mb}", $"active_file {600 * mb}", $"inactive_file {280 * mb}", "pgfault 12345",
        ]);
        Assert.Equal((130, 600), (need, cache));
        Assert.Equal(60, RunSampler.ParseStatusKb(["VmRSS:\t     999 kB", "RssAnon:\t      10 kB", "RssFile:\t     400 kB", "RssShmem:\t      20 kB", "VmSwap:\t      30 kB"]));
        Assert.Equal(1077.852637, RunSampler.ParseSome("some avg10=0.84 avg60=0.41 avg300=0.29 total=1077852637\nfull avg10=0.84 total=956358447\n")!.Value, 6);
        Assert.Equal(0.25, RunSampler.ParseThrottled(["usage_usec 5", "nr_periods 200", "nr_throttled 50", "throttled_usec 9"]));
        Assert.Equal(0, RunSampler.ParseThrottled(["nr_periods 0", "nr_throttled 0"]));
        Assert.True(RunSampler.ParseGenerational("0x0007\n"));
        Assert.False(RunSampler.ParseGenerational("0x0000\n"));
        Assert.Null(RunSampler.ParseThrottled(["usage_usec 5"]));
        Assert.Null(RunSampler.ParseSome("full avg10=0 total=1\n"));
    }

    [Fact]
    public void TheSummary_KeepsWhatAReplayOfTheQueueNeeds()
    {
        var r = Run(wall: 5);
        (r.State, r.Hold, r.HeldRunning) = (RunState.Exited, true, true);
        r.Waiting = new Arbiter.WaitNote { BudgetCores = 7.5, BudgetMemMb = 9000, Position = 3 };
        var back = RunSummary.FromLine(RunSummary.From(r).ToLine())!.ToRecord();
        Assert.True(back.HeldRunning);
        Assert.Equal((null, null), (back.Stops, back.FirstStartUtc));
        Assert.Equal((7.5, 9000L), (back.Waiting!.BudgetCores, back.Waiting.BudgetMemMb));
        Assert.Null(RunSummary.From(Run()).ToRecord().Waiting);
    }

    // ---- through a real run ----

    static Task<int> Wait4Seconds() => OperatingSystem.IsWindows()
        ? Runner.RunAsync("ping", ["-n", "5", "127.0.0.1"], new Caps(), "s", null)
        : Runner.RunAsync("sleep", ["4"], new Caps(), "s", null);

    [Fact]
    public async Task ARun_CarriesWhatItNeeded_IntoItsSummaryItsHistoryAndTheReport()
    {
        Assert.Equal(0, await Wait4Seconds());
        var r = Store.LoadHistory().Single();
        // macOS offers no figure without file cache, and says so by saying nothing
        Assert.Equal(!OperatingSystem.IsMacOS(), r.MemNeedMb is not null);
        Assert.Equal(OperatingSystem.IsLinux() && File.Exists("/proc/pressure/memory"), r.MemStallSeconds is not null);
        if (Directory.Exists(History.Dir) && Directory.EnumerateFiles(History.Dir, "*.jsonl").SingleOrDefault() is { } sample)
        {
            using var entry = JsonDocument.Parse(File.ReadAllText(sample));
            Assert.Equal(r.MemNeedMb is not null, entry.RootElement.TryGetProperty("memNeedMb", out _));
        }
        using var report = JsonDocument.Parse(JsonReport.Runs([r], [r]));
        var needs = report.RootElement.GetProperty("runs")[0].GetProperty("needs");
        Assert.Equal(OperatingSystem.IsMacOS() ? JsonValueKind.Null : JsonValueKind.Object, needs.ValueKind);
        if (needs.ValueKind == JsonValueKind.Object) Assert.Equal(r.MemNeedMb, needs.GetProperty("memNeedMb").GetInt64());
    }

    [Fact]
    public async Task SwitchedOff_NothingIsSampled()
    {
        _home.WriteFile("tman.kdl", "scheduler {\n    samples \"off\"\n}\n");
        Assert.Equal(0, await Wait4Seconds());
        Assert.Null(Store.LoadHistory().Single().MemNeedMb);
    }

    [Fact]
    public void TheSwitch_ObservesByDefault_AndRefusesWhatItDoesNotKnow()
    {
        Assert.True(Config.MachineSamples());
        _home.WriteFile("tman.kdl", "scheduler {\n    samples \"on\"\n}\n");
        Assert.True(Config.MachineSamples());
        foreach (var bad in new[] { "samples \"yes\"", "samples", "samples \"on\"\n    samples \"off\"" })
        {
            _home.WriteFile("tman.kdl", $"scheduler {{\n    {bad}\n}}\n");
            Assert.Throws<FormatException>(() => Config.MachineSamples());
        }
    }
}
