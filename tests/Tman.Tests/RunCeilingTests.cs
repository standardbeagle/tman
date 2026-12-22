using System.Text.Json.Nodes;
using Tman;
using Xunit;

namespace Tman.Tests;

/// <summary>
/// <c>run-ceiling</c>: the machine config's bound on every run, the figures it reads, what it lowers in a
/// run's caps, which runs count as long-lived, and — through <see cref="Program.Main"/> — that a run is
/// supervised under the lowered caps, that the override lifts it with a record, and that a run the ceiling
/// ends says so with the machine's advice.
/// </summary>
[Collection("cwd")]
public class RunCeilingTests : IDisposable
{
    readonly TempDir _home = new();
    readonly TempDir _work = new();
    readonly string? _prevHome = Environment.GetEnvironmentVariable("TMAN_HOME");
    readonly string? _prevParent = Environment.GetEnvironmentVariable(Runner.ParentIdEnvVar);
    readonly string? _prevScope = Environment.GetEnvironmentVariable(Confinement.MemScopeEnvVar);
    readonly string? _prevOverride = Environment.GetEnvironmentVariable(OverrideVar);
    readonly string _prevCwd = Directory.GetCurrentDirectory();

    const string OverrideVar = "TMAN_TEST_CEILING_OK";

    public RunCeilingTests()
    {
        Environment.SetEnvironmentVariable("TMAN_HOME", _home.Path);
        Environment.SetEnvironmentVariable(Runner.ParentIdEnvVar, null);
        Environment.SetEnvironmentVariable(Confinement.MemScopeEnvVar, null);
        Environment.SetEnvironmentVariable(OverrideVar, null);
        Directory.SetCurrentDirectory(_work.Path);
    }

    public void Dispose()
    {
        Directory.SetCurrentDirectory(_prevCwd);
        Environment.SetEnvironmentVariable("TMAN_HOME", _prevHome);
        Environment.SetEnvironmentVariable(Runner.ParentIdEnvVar, _prevParent);
        Environment.SetEnvironmentVariable(Confinement.MemScopeEnvVar, _prevScope);
        Environment.SetEnvironmentVariable(OverrideVar, _prevOverride);
        _work.Dispose();
        _home.Dispose();
    }

    static async Task<(int Exit, string Stderr)> Tman(params string[] argv)
    {
        var err = new StringWriter();
        var prev = Console.Error;
        Console.SetError(err);
        try { return (await Program.Main(argv).WaitAsync(TimeSpan.FromSeconds(60)), err.ToString()); }
        finally { Console.SetError(prev); }
    }

    void Ceiling(string body) => _home.WriteFile("tman.kdl", "run-ceiling {\n" + body + "\n}\n");

    [Fact]
    public void TheMachineConfig_DeclaresTheCeiling()
    {
        Ceiling("""
            mem "2g"
            cores 2
            service-mem "3g"
            override-env "FLEET_HUB_OK"
            advice "use fleet-run"
            """);
        var c = Config.MachineRunCeiling()!;
        Assert.Equal(2048, c.MemMb);
        Assert.Equal(2, c.Cores);
        Assert.Equal(3072, c.ServiceMemMb);
        // service-cores defaults to cores
        Assert.Equal(2, c.ServiceCores);
        Assert.Equal("FLEET_HUB_OK", c.OverrideEnv);
        Assert.Equal("use fleet-run", c.Advice);
    }

    [Fact]
    public void AMachineWithoutOne_HasNoCeiling()
    {
        _home.WriteFile("tman.kdl", "queue \"default\" { cores 2; mem \"2g\" }\n");
        Assert.Null(Config.MachineRunCeiling());
    }

    [Theory]
    [InlineData("cores 2", "mem is required")]
    [InlineData("mem \"2g\"\ndisk 3", "unknown setting \"disk\"")]
    [InlineData("mem \"2g\"\nmem \"3g\"", "mem is set twice")]
    [InlineData("mem \"2g\"\noverride-env \"NOT OK\"", "override-env takes one environment variable name")]
    [InlineData("mem \"nope\"", "bad mem")]
    public void ABadCeiling_IsRefusedNamingIt(string body, string says)
    {
        Ceiling(body);
        var e = Assert.Throws<FormatException>(() => Config.MachineRunCeiling());
        Assert.Contains("run-ceiling", e.Message);
        Assert.Contains(says, e.Message);
    }

    static readonly RunCeiling Hub = new(MemMb: 2048, Cores: 2, ServiceMemMb: 3072, ServiceCores: 2, "OK", "use fleet-run");

    [Fact]
    public void Apply_LowersWhatARunLeftUnbounded()
    {
        var (caps, applied) = Hub.Apply(new Caps(), service: false, machineCpus: 8);
        Assert.Equal(2048, caps.LimitMemMb);
        Assert.Equal(2, caps.LimitCpus);
        Assert.Equal(25, caps.MaxCpuPct);
        Assert.Equal("limit", caps.MaxCpuAction);
        Assert.Equal("limit-mem 2.0GB, limit-cpus 2, max-cpu 25% (2 cores)", applied);
    }

    [Fact]
    public void Apply_KeepsARunsOwnTighterLimits_AndSaysItLoweredNothing()
    {
        var own = new Caps { LimitMemMb = 512, LimitCpus = 1, MaxCpuPct = 10 };
        var (caps, applied) = Hub.Apply(own, service: false, machineCpus: 8);
        Assert.Equal(own, caps);
        Assert.Null(applied);
    }

    [Fact]
    public void Apply_LowersALooserLimit_AndTurnsACpuKillIntoTheQuota()
    {
        var (caps, _) = Hub.Apply(new Caps { LimitMemMb = 8192, MaxCpuPct = 10, MaxCpuAction = "kill" }, service: false, machineCpus: 8);
        Assert.Equal(2048, caps.LimitMemMb);
        Assert.Equal(25, caps.MaxCpuPct);
        Assert.False(caps.KillsOnCpu());
    }

    [Fact]
    public void Apply_GivesALongLivedRunTheServiceFigures()
    {
        var (caps, _) = Hub.Apply(new Caps(), service: true, machineCpus: 8);
        Assert.Equal(3072, caps.LimitMemMb);
    }

    [Fact]
    public void Apply_SetsNoCpuLimit_WhenTheCeilingIsTheWholeMachine()
    {
        var (caps, applied) = Hub.Apply(new Caps(), service: false, machineCpus: 2);
        Assert.Null(caps.LimitCpus);
        Assert.Null(caps.MaxCpuPct);
        Assert.Equal("limit-mem 2.0GB", applied);
    }

    [Theory]
    [InlineData("pnpm dev", true)]
    [InlineData("pnpm dev:fixed", true)]
    [InlineData("npm run dev", true)]
    [InlineData("/usr/bin/npm run start -- --port 3000", true)]
    [InlineData("yarn preview", true)]
    [InlineData("npx next dev", true)]
    [InlineData("pnpm exec vite --host 127.0.0.1", true)]
    [InlineData("vite", true)]
    [InlineData("astro dev", true)]
    [InlineData("dotnet watch run", true)]
    [InlineData("webpack serve", true)]
    [InlineData("pnpm test", false)]
    [InlineData("pnpm typecheck", false)]
    [InlineData("npm run build", false)]
    [InlineData("next build", false)]
    [InlineData("vite build", false)]
    [InlineData("dotnet test", false)]
    [InlineData("jest src/a.test.ts", false)]
    [InlineData("pnpm", false)]
    public void LooksLikeServer_RecognisesDevServers(string line, bool server)
    {
        var words = line.Split(' ');
        Assert.Equal(server, RunCeiling.LooksLikeServer(words[0], words[1..]));
    }

    [UnixFact("drives `tman run -- true`")]
    public async Task TheOverride_LiftsTheCeilingForOneRun_AndRecordsIt()
    {
        Ceiling($"""
            mem "2g"
            cores 1
            override-env "{OverrideVar}"
            """);
        Environment.SetEnvironmentVariable(OverrideVar, "1");

        var (exit, stderr) = await Tman("run", "--", "true");

        Assert.True(exit == 0, stderr);
        Assert.Contains($"{OverrideVar}=1: this run is not held to the machine's run-ceiling", stderr);
        var record = Assert.Single(Store.LoadAll());
        Assert.Null(record.Caps.LimitMemMb);
        Assert.Null(record.Ceiling);
        var line = JsonNode.Parse(Assert.Single(File.ReadAllLines(RunCeiling.OverrideLogPath)))!;
        Assert.Equal(OverrideVar, (string?)line["env"]);
        Assert.Equal("true", (string?)line["command"]);
    }

    [UnixFact("drives `tman run -- true`")]
    public async Task ANestedRun_IsNotLoweredAgain()
    {
        Ceiling("mem \"2g\"");
        // a live parent that books cost: a made-up id is no parent at all (Nesting), and its run is lowered like any other
        LiveParent.Save("outerrun");
        Environment.SetEnvironmentVariable(Runner.ParentIdEnvVar, "outerrun");

        var (exit, stderr) = await Tman("run", "--", "true");

        Assert.True(exit == 0, stderr);
        var record = Assert.Single(Store.LoadAll(), r => r.Id != "outerrun");
        Assert.Null(record.Caps.LimitMemMb);
        Assert.Null(record.Ceiling);
    }

    [MemScopeFact]
    public async Task ARun_IsSupervisedUnderTheLoweredCaps()
    {
        Ceiling("mem \"96m\"");

        var (exit, stderr) = await Tman("run", "--", "sh", "-c",
            "d=/sys/fs/cgroup$(cut -d: -f3 /proc/self/cgroup); cat $d/memory.max > limit");

        Assert.True(exit == 0, stderr);
        var record = Assert.Single(Store.LoadAll());
        Assert.Equal(96, record.Caps.LimitMemMb);
        Assert.Equal("limit-mem 96MB", record.Ceiling);
        Assert.Equal("100663296", File.ReadAllText(Path.Combine(_work.Path, "limit")).Trim());
    }

    [MemScopeFact]
    public async Task AnUnqueuedParentsChild_AskingForMoreThanTheParentsCeiling_StaysInsideIt()
    {
        // an unqueued run books nothing, so its child nests only because the parent's scope holds the whole tree (Nesting, I1a)
        Ceiling("mem \"96m\"");
        var tman = Path.Combine(AppContext.BaseDirectory, "tman");

        var (exit, stderr) = await Tman("run", "--", tman, "run", "--limit-mem", "1g", "--", "sh", "-c",
            "d=/sys/fs/cgroup$(cut -d: -f3 /proc/self/cgroup); cat $d/memory.max > inner");

        Assert.True(exit == 0, stderr);
        var outer = Assert.Single(Store.LoadAll(), r => r.ParentId is null);
        var inner = Assert.Single(Store.LoadAll(), r => r.ParentId is not null);
        Assert.Equal(outer.Id, inner.ParentId);
        Assert.Null(inner.Queue);
        Assert.Equal("100663296", File.ReadAllText(Path.Combine(_work.Path, "inner")).Trim());   // 96m, never the 1g it asked for
    }

    [UnixFact("drives `tman run -- tman run -- true`")]
    public async Task AnUnqueuedParentWithNoScope_NestsItsChild()
    {
        // no ceiling and no limit: the outer run makes no scope. It joined no queue, and its child joins none either
        var tman = Path.Combine(AppContext.BaseDirectory, "tman");

        var (exit, stderr) = await Tman("run", "--", tman, "run", "--", "true");

        Assert.True(exit == 0, stderr);
        var outer = Assert.Single(Store.LoadAll(), r => r.ParentId is null);
        Assert.Equal(outer.Id, Assert.Single(Store.LoadAll(), r => r.Id != outer.Id).ParentId);
    }

    [UnixFact("drives a run whose parent joined no queue")]
    public async Task AChildOfARunThatJoinedNoQueue_AndHasNoScope_KeepsTheCeiling()
    {
        // the parent's scope does not hold it (here there is none), so the machine's ceiling is its own to keep
        Ceiling("cores 2");
        LiveParent.Save("outer00000000a1", cores: 0, memMb: 0, queue: null);
        Environment.SetEnvironmentVariable(Runner.ParentIdEnvVar, "outer00000000a1");
        var (exit, stderr) = await Tman("run", "--", "true");
        Assert.True(exit == 0, stderr);
        var mine = Assert.Single(Store.LoadAll(), r => r.Id != "outer00000000a1");
        Assert.Equal("outer00000000a1", mine.ParentId);
        Assert.NotNull(mine.Ceiling);
    }

    [MemScopeFact]
    public async Task ARunTheCeilingEnds_SaysWhichCeilingAndWhatToDoInstead()
    {
        Ceiling($"""
            mem "64m"
            override-env "{OverrideVar}"
            advice "run it on a runner: fleet-run -- '<command>'"
            """);

        var (exit, stderr) = await Tman("run", "--", "python3", "-c", "a = bytearray(400 * 1024 * 1024)");

        Assert.True(exit == Runner.ExitCulled, $"exit {exit}: {stderr}");
        var record = Assert.Single(Store.LoadAll());
        Assert.Equal(RunState.Culled, record.State);
        Assert.Contains("limit-mem 64MB", record.KillReason);
        Assert.Contains("this machine's run-ceiling", record.KillReason);
        Assert.Contains($"{OverrideVar}=1 lifts it", record.KillReason);
        Assert.Contains("fleet-run -- '<command>'", stderr);
    }
}
