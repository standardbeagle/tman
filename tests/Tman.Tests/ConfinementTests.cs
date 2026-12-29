using System.Diagnostics;
using Tman;
using Xunit;

namespace Tman.Tests;

/// <summary>Choosing which CPUs a limit-cpus run gets, and reading what stops a memory scope.</summary>
public class ConfinementChoiceTests
{
    static readonly int[] Sixteen = [.. Enumerable.Range(0, 16)];

    [Fact]
    public void ChooseCpus_PrefersTheCpusFewestLiveRunsHold()
    {
        Assert.Equal([4, 5, 6, 7], Confinement.ChooseCpus(Sixteen, 4, [[0, 1, 2, 3]]));
        // the second run of a pair lands beside the first, not on top of it
        Assert.Equal([8, 9, 10, 11], Confinement.ChooseCpus(Sixteen, 4, [[0, 1, 2, 3], [4, 5, 6, 7]]));
        // held twice is held more than held once
        Assert.Equal([1, 2], Confinement.ChooseCpus([0, 1, 2], 2, [[0, 1], [0]]));
    }

    [Fact]
    public void ChooseCpus_TiesGoToTheLowerCpu_AndOnlyAllowedCpusCount()
    {
        Assert.Equal([0, 1], Confinement.ChooseCpus(Sixteen, 2, []));
        // a run nested under limit-cpus narrows its parent's set, never widens it
        Assert.Equal([5, 9], Confinement.ChooseCpus([3, 5, 9], 2, [[3], [40, 41]]));
    }

    [Fact]
    public void ChooseCpus_AskingForAtLeastWhatIsAllowed_IsEveryAllowedCpu()
    {
        Assert.Equal([2, 3], Confinement.ChooseCpus([2, 3], 2, [[2]]));
        Assert.Equal([2, 3], Confinement.ChooseCpus([2, 3], 8, []));
    }

    [Fact]
    public void LinuxMemScopeRefusal_NamesTheMissingPiece()
    {
        using var runtime = new TempDir();
        Assert.Contains("systemd-run is not on PATH",
            Confinement.LinuxMemScopeRefusal(runtime.Path, 1000, systemdRun: null));
        Assert.Contains("no systemd user manager is running",
            Confinement.LinuxMemScopeRefusal(runtime.Path, 1000, "/usr/bin/systemd-run"));
        Assert.Contains("no systemd user manager is running",
            Confinement.LinuxMemScopeRefusal(null, 1000, "/usr/bin/systemd-run"));
    }

    [Theory]
    [InlineData("limit-cpus", "0")]
    [InlineData("limit-cpus", "-2")]
    [InlineData("limit-cpus", "half")]
    [InlineData("limit-mem", "0")]
    [InlineData("limit-mem", "lots")]
    public void ALimitTmanCannotRead_IsRefused(string key, string value)
    {
        var e = Assert.Throws<FormatException>(() => Caps.With(new Caps(), key, value, key));
        Assert.Contains($"bad {key}", e.Message);
    }

    [Theory]
    [InlineData("/sys/fs/cgroup/a/b", "/sys/fs/cgroup/a/c", "/sys/fs/cgroup/a")]
    [InlineData("/sys/fs/cgroup/tman/runs", "/sys/fs/cgroup/tman", "/sys/fs/cgroup/tman")]
    [InlineData("/sys/fs/cgroup/user.slice/x", "/sys/fs/cgroup/non-systemd", "/sys/fs/cgroup")]
    // a shared prefix of a name is not a shared directory
    [InlineData("/sys/fs/cgroup/tman", "/sys/fs/cgroup/tmanx", "/sys/fs/cgroup")]
    public void NearestCommonDir_IsTheDeepestDirectoryHoldingBoth(string a, string b, string expected) =>
        Assert.Equal(expected, Confinement.NearestCommonDir(a, b));

    [UnixFact("reads permission bits through access(2)")]
    public void MemCgroupRefusal_NamesWhatStopsTmanUsingTheConfiguredCgroup()
    {
        // a cgroup tree in miniature: tman in a/self, runs to go in a/runs, a the nearest of both
        using var tree = new TempDir();
        var root = tree.Mkdir("a/runs");
        var own = tree.Mkdir("a/self");
        var procs = tree.WriteFile("a/cgroup.procs", "");
        tree.WriteFile("a/runs/cgroup.subtree_control", "");

        Assert.Contains("is not a cgroup v2 directory", Confinement.MemCgroupRefusal(root, own));
        tree.WriteFile("a/runs/cgroup.controllers", "cpu pids\n");
        Assert.Contains("the memory controller is not enabled", Confinement.MemCgroupRefusal(root, own));
        tree.WriteFile("a/runs/cgroup.controllers", "cpu memory pids\n");
        Assert.Null(Confinement.MemCgroupRefusal(root, own));

        File.SetUnixFileMode(procs, UnixFileMode.UserRead);
        // root writes anything; the refusal is only observable for a user the bits bind
        Assert.Throws<UnauthorizedAccessException>(() => File.OpenWrite(procs).Dispose());
        var refusal = Confinement.MemCgroupRefusal(root, own);
        Assert.Contains($"tman runs in {own}", refusal);
        Assert.Contains($"write access to {procs}", refusal);

        Assert.Contains("does not exist", Confinement.MemCgroupRefusal(Path.Combine(tree.Path, "gone"), own));
    }

    [Fact]
    public void Limits_AreReadFromConfig_AndMergeLikeEveryOtherCap()
    {
        using var proj = new TempDir();
        proj.WriteFile(Config.FileName, """
            defaults {
                limit-cpus 4
                limit-mem "8g"
            }
            alias "t" {
                command "true"
                limit-mem 512
            }
            """);
        var config = Config.Load(proj.Path)!;
        var caps = Config.EffectiveCaps(config.Aliases["t"], new Caps { LimitCpus = 2 }, config);
        Assert.Equal(2, caps.LimitCpus);
        Assert.Equal(512, caps.LimitMemMb);
        Assert.Equal(8192, Config.EffectiveCaps(null, new Caps(), config).LimitMemMb);
    }
}

/// <summary>
/// A fact that needs a systemd user manager with the memory controller delegated — the one thing
/// limit-mem on Linux is made of. Skipped, naming what is missing, where there is none: a CI runner
/// with no user session has nothing to test it against, and a body that returned early would be a
/// green that exercised nothing.
/// </summary>
public sealed class MemScopeFactAttribute : FactAttribute
{
    public MemScopeFactAttribute()
    {
        if (!OperatingSystem.IsLinux()) Skip = "limit-mem's systemd scope only exists on Linux";
        else if (Confinement.SystemdScopeRefusal() is { } refusal) Skip = refusal;
    }
}

/// <summary>The same for a test with cases.</summary>
public sealed class MemScopeTheoryAttribute : TheoryAttribute
{
    public MemScopeTheoryAttribute() => Skip = new MemScopeFactAttribute().Skip;
}

/// <summary>
/// A fact that needs a systemd user manager with the cpu controller delegated — what max-cpu's
/// limit is made of on Linux. Skipped, naming what is missing, where there is none.
/// </summary>
public sealed class CpuScopeFactAttribute : FactAttribute
{
    public CpuScopeFactAttribute()
    {
        if (!OperatingSystem.IsLinux()) Skip = "max-cpu's systemd scope only exists on Linux";
        else if (Confinement.SystemdScopeRefusal("cpu") is { } refusal) Skip = refusal;
    }
}

/// <summary>
/// The limits through <see cref="Program.Main"/>, so the flag, the caps chain, and the start all run
/// as a user's `tman run --limit-* -- cmd` does. Each asserts what the child itself sees — its own
/// affinity, its own cgroup's memory.max — since that is the only proof the kernel holds the limit.
/// </summary>
[Collection("cwd")]
[Trait("Tier", "long")]
public class ConfinementRunTests : IDisposable
{
    readonly TempDir _home = new();
    readonly TempDir _work = new();
    readonly string? _prevHome = Environment.GetEnvironmentVariable("TMAN_HOME");
    readonly string? _prevParent = Environment.GetEnvironmentVariable(Runner.ParentIdEnvVar);
    readonly string? _prevScope = Environment.GetEnvironmentVariable(Confinement.MemScopeEnvVar);
    readonly string? _prevRuntime = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
    readonly string _prevCwd = Directory.GetCurrentDirectory();

    public ConfinementRunTests()
    {
        Environment.SetEnvironmentVariable("TMAN_HOME", _home.Path);
        Environment.SetEnvironmentVariable(Runner.ParentIdEnvVar, null);
        // the suite may itself run inside a tman memory scope; this test's runs are not nested in it
        Environment.SetEnvironmentVariable(Confinement.MemScopeEnvVar, null);
        Directory.SetCurrentDirectory(_work.Path);
    }

    public void Dispose()
    {
        Directory.SetCurrentDirectory(_prevCwd);
        Environment.SetEnvironmentVariable("TMAN_HOME", _prevHome);
        Environment.SetEnvironmentVariable(Runner.ParentIdEnvVar, _prevParent);
        Environment.SetEnvironmentVariable(Confinement.MemScopeEnvVar, _prevScope);
        Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", _prevRuntime);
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

    /// <summary>`Cpus_allowed_list` as the kernel reports it for a process, as a set of CPUs.</summary>
    static int[] ParseCpuList(string list) =>
        [.. list.Trim().Split(',').SelectMany(part =>
        {
            var ends = part.Split('-').Select(int.Parse).ToArray();
            return Enumerable.Range(ends[0], ends[^1] - ends[0] + 1);
        })];

    static int[] OwnAllowedCpus()
    {
        var line = File.ReadLines("/proc/thread-self/status").Single(l => l.StartsWith("Cpus_allowed_list:"));
        return ParseCpuList(line["Cpus_allowed_list:".Length..]);
    }

    [LinuxFact("reads affinity from /proc")]
    public async Task LimitCpus_ConfinesTheChildAndWhatItStarts_AndLeavesTmansThreadAsItWas()
    {
        var before = OwnAllowedCpus();
        // with one CPU there is nothing to narrow, and a one-CPU child would pass by default
        Assert.True(before.Length >= 2, $"needs at least 2 allowed CPUs to observe narrowing, has {before.Length}");

        var (exit, stderr) = await Tman("run", "--limit-cpus", "1", "--", "sh", "-c",
            "grep Cpus_allowed_list /proc/self/status > root; sh -c 'grep Cpus_allowed_list /proc/self/status' > grandchild");

        Assert.True(exit == 0, stderr);
        var record = Assert.Single(Store.LoadAll());
        var cpu = Assert.Single(record.Cpus!);
        Assert.Contains(cpu, before);
        foreach (var file in new[] { "root", "grandchild" })
            Assert.Equal([cpu], ParseCpuList(File.ReadAllText(Path.Combine(_work.Path, file)).Split(':')[1]));
        Assert.Equal(before, OwnAllowedCpus());
    }

    [LinuxFact("reads affinity from /proc")]
    public async Task LimitCpus_StaysOffACpuALiveRunHolds()
    {
        var allowed = OwnAllowedCpus();
        Assert.True(allowed.Length >= 2, $"needs at least 2 allowed CPUs to see a choice, has {allowed.Length}");
        // its runner is this process, stamped as itself, so the run's own sweep agrees it is alive
        var me = ProcUtil.OwnStart();
        Store.Save(new RunRecord
        {
            Id = "holdsfirstcpu", Command = "/bin/sh", Args = [], State = RunState.Running,
            StartedUtc = DateTime.UtcNow, HeartbeatUtc = DateTime.UtcNow, Cpus = [allowed[0]],
            RunnerPid = Environment.ProcessId, RunnerStartUtc = me.Utc, RunnerStartTicks = me.Ticks,
        });

        var (exit, stderr) = await Tman("run", "--limit-cpus", "1", "--", "true");

        Assert.True(exit == 0, stderr);
        Assert.Equal([allowed[1]], Store.LoadAll().Single(r => r.Id != "holdsfirstcpu").Cpus!);
    }

    [MemScopeFact]
    public async Task LimitMem_RunsTheChildInAScopeWhoseMemoryMaxIsTheLimit()
    {
        var (exit, stderr) = await Tman("run", "--limit-mem", "96m", "--", "sh", "-c",
            "d=/sys/fs/cgroup$(cut -d: -f3 /proc/self/cgroup); echo $d > cgroup; cat $d/memory.max $d/memory.swap.max > limits");

        Assert.True(exit == 0, stderr);
        var record = Assert.Single(Store.LoadAll());
        Assert.EndsWith($"/tman-{record.Id}.scope", File.ReadAllText(Path.Combine(_work.Path, "cgroup")).Trim());
        Assert.Equal(["100663296", "0"], File.ReadAllLines(Path.Combine(_work.Path, "limits")));
        // the pid tman watched is the command's own: systemd-run execs it in place
        Assert.Equal(RunState.Exited, record.State);
    }

    [MemScopeFact]
    public async Task LimitMem_PassesTheCommandLineThroughUnexpanded()
    {
        // systemd 259 (Ubuntu 26.04) expands a scope's command line as it does a unit's ExecStart:
        // `$$` reached the command as "$" and `${HOME}` as the user manager's value. The command must
        // see exactly the arguments it was given.
        var (exit, stderr) = await Tman("run", "--limit-mem", "96m", "--", "sh", "-c",
            "echo \"$$\" > pid; printf '%s\\n' \"$1\" > arg", "sh", "${HOME}");

        Assert.True(exit == 0, stderr);
        Assert.Matches("^[0-9]+$", File.ReadAllText(Path.Combine(_work.Path, "pid")).Trim());
        Assert.Equal("${HOME}", File.ReadAllText(Path.Combine(_work.Path, "arg")).Trim());
    }

    [MemScopeFact]
    public async Task LimitMem_TheKernelEndsTheWholeTree_AndTheRunIsCulled()
    {
        Assert.NotNull(Confinement_FindOnPath("python3"));
        var (exit, stderr) = await Tman("run", "--limit-mem", "64m", "--", "sh", "-c",
            "sleep 60 & echo $! > sibling; python3 -c 'a = bytearray(400 * 1024 * 1024)'");

        Assert.True(exit == Runner.ExitCulled, $"exit {exit}: {stderr}");
        var record = Assert.Single(Store.LoadAll());
        Assert.Equal(RunState.Culled, record.State);
        Assert.Contains("limit-mem 64MB", record.KillReason);
        var sibling = int.Parse(File.ReadAllText(Path.Combine(_work.Path, "sibling")));
        Assert.False(IsLive(sibling), "the scope's OOM kill left the sleep sibling running");
        // asking the scope what happened is also what clears it
        Assert.Equal("not-found", Systemctl("show", $"tman-{record.Id}.scope", "-p", "LoadState", "--value"));
    }

    [MemScopeFact]
    public async Task ANestedRun_StaysInItsParentsScope()
    {
        // nested for real: TMAN_RUN_ID names a live parent that books cost, as tman sets it for the parent's children
        LiveParent.Save("0123456789abcdef", cores: 2, memMb: 2048);
        Environment.SetEnvironmentVariable(Runner.ParentIdEnvVar, "0123456789abcdef");
        Environment.SetEnvironmentVariable(Confinement.MemScopeEnvVar, "tman-outer.scope");
        // no user manager to ask: a nested run must not need one, since it makes no scope
        Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", _home.Path);

        var (exit, stderr) = await Tman("run", "--limit-mem", "96m", "--", "sh", "-c", "cut -d: -f3 /proc/self/cgroup > cgroup");

        Assert.True(exit == 0, stderr);
        Assert.Contains("stays in its parent's memory scope tman-outer.scope", stderr);
        Assert.DoesNotContain("/tman-", File.ReadAllText(Path.Combine(_work.Path, "cgroup")));
    }

    [LinuxFact("refuses limit-mem where no systemd user manager answers")]
    public async Task AMemoryScopeNamedWithNoParent_IsNotTrusted_AndLimitMemStillNeedsItsOwnScope()
    {
        // TMAN_MEM_SCOPE alone is a string any caller can set: a run that books as its own keeps its own limit-mem
        Environment.SetEnvironmentVariable(Confinement.MemScopeEnvVar, "tman-outer.scope");
        Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", _home.Path);

        var (exit, stderr) = await Tman("run", "--limit-mem", "96m", "--", "true");

        Assert.Equal(Runner.ExitNotFound, exit);
        Assert.Contains("no systemd user manager is running", stderr);
        Assert.DoesNotContain("stays in its parent's memory scope", stderr);
    }

    [LinuxFact("refuses limit-mem where no systemd user manager answers")]
    public async Task LimitMem_WithNoUserManager_IsRefusedBeforeTheRunExists()
    {
        Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", _home.Path);

        var (exit, stderr) = await Tman("run", "--limit-mem", "96m", "--", "true");

        Assert.Equal(Runner.ExitNotFound, exit);
        Assert.Contains("no systemd user manager is running", stderr);
        Assert.Empty(Store.LoadAll());
    }

    [MacFact("macOS has neither affinity nor a tree memory ceiling to enforce with")]
    public async Task LimitCpusAndLimitMem_OnMacOS_AreRefusedBeforeTheRunExists()
    {
        foreach (var limit in new[] { new[] { "--limit-cpus", "1" }, ["--limit-mem", "96m"] })
        {
            var (exit, stderr) = await Tman(["run", .. limit, "--", "true"]);

            Assert.Equal(Runner.ExitNotFound, exit);
            Assert.Contains("cannot be enforced on macOS", stderr);
            Assert.Empty(Store.LoadAll());
        }
    }

    [WindowsFact("sets a Job Object's affinity")]
    public async Task LimitCpus_OnWindows_ConfinesTheChildsChildren()
    {
        Assert.True(Environment.ProcessorCount >= 2, "needs at least 2 CPUs to observe narrowing");
        var (exit, stderr) = await Tman("run", "--limit-cpus", "1", "--", "cmd", "/c",
            WindowsCommand.PowerShell("[Diagnostics.Process]::GetCurrentProcess().ProcessorAffinity.ToInt64() | Out-File -Encoding ascii affinity"));

        Assert.True(exit == 0, stderr);
        var cpu = Assert.Single(Assert.Single(Store.LoadAll()).Cpus!);
        Assert.Equal(1L << cpu, long.Parse(File.ReadAllText(Path.Combine(_work.Path, "affinity")).Trim()));
    }

    [WindowsFact("sets a Job Object's memory limit")]
    public async Task LimitMem_OnWindows_TheJobRefusesTheAllocation_AndTheRunIsCulled()
    {
        var (exit, stderr) = await Tman("run", "--limit-mem", "256m", "--", "cmd", "/c",
            WindowsCommand.PowerShell("$a = New-Object byte[] (1024MB); $a[0] = 1; Start-Sleep 5"));

        Assert.True(exit == Runner.ExitCulled, $"exit {exit}: {stderr}");
        var record = Assert.Single(Store.LoadAll());
        Assert.Equal(RunState.Culled, record.State);
        Assert.Contains("limit-mem 256MB", record.KillReason);
    }

    [LinuxFact("a cgroup directory is a Linux path, and /sys/fs/cgroup is not fully qualified on Windows")]
    public void TheMachineConfig_NamesTheDelegatedCgroup()
    {
        Assert.Null(Config.MemCgroup());
        _home.WriteFile("tman.kdl", "cgroup \"/sys/fs/cgroup/tman/\"\nqueue \"compile\" {\n    cores 4\n    mem 4g\n}\n");
        Assert.Equal("/sys/fs/cgroup/tman", Config.MemCgroup());
        Assert.Equal(4, Config.Queue("compile").Cores);

        foreach (var (text, expected) in new[]
                 {
                     ("cgroup \"tman\"\n", "cgroup takes exactly one absolute directory"),
                     ("cgroup\n", "cgroup takes exactly one absolute directory"),
                     ("cgroup \"/a\"\ncgroup \"/b\"\n", "cgroup is declared twice"),
                 })
        {
            _home.WriteFile("tman.kdl", text);
            Assert.Contains(expected, Assert.Throws<FormatException>(() => Config.MemCgroup()).Message);
        }
    }

    /// <summary>
    /// Runs the real tman apphost the way it runs in a container that owns its cgroup: inside a
    /// delegated cgroup D (made here by a systemd scope with Delegate=yes, the one delegation a test
    /// can ask for unprivileged), with tman in the leaf D/self and the machine config naming the
    /// sibling D/runs. D is the nearest cgroup holding both, and it is this user's — the layout that
    /// lets tman move its child without systemd. tman itself never asks systemd for anything here.
    /// </summary>
    async Task<(int Exit, string Stderr)> TmanInDelegatedCgroup(params string[] argv)
    {
        const string setup = """
            set -e
            d=/sys/fs/cgroup$(cut -d: -f3 /proc/self/cgroup)
            mkdir "$d/self" "$d/runs"
            echo $$ > "$d/self/cgroup.procs"
            echo +memory > "$d/cgroup.subtree_control"
            printf 'cgroup "%s"\n' "$d/runs" > "$TMAN_HOME/tman.kdl"
            set +e
            "$0" "$@"
            rc=$?
            # read while the scope still exists: once it ends, systemd removes everything under it,
            # and a leaf tman failed to remove would vanish with it
            find "$d/runs" -mindepth 1 -type d > leftover-cgroups
            exit $rc
            """;
        var psi = new ProcessStartInfo("systemd-run")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = _work.Path,
        };
        psi.Environment["TMAN_HOME"] = _home.Path;
        psi.Environment.Remove(Runner.ParentIdEnvVar);
        psi.Environment.Remove(Confinement.MemScopeEnvVar);
        // --expand-environment=no: systemd 259 (Ubuntu 26.04) expands a scope's command line as it
        // does a unit's ExecStart, so the script's $$ reached sh as a literal "$" and writing it to
        // cgroup.procs failed with an I/O error. The flag exists since systemd 254.
        foreach (var a in new[] { "--user", "--scope", "--quiet", "--expand-environment=no", "-p", "Delegate=yes", "--", "sh", "-c", setup,
                     Path.Combine(AppContext.BaseDirectory, "tman") }.Concat(argv))
            psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var stderr = p.StandardError.ReadToEndAsync();
        await p.StandardOutput.ReadToEndAsync();
        await p.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
        return (p.ExitCode, await stderr);
    }

    [MemScopeFact]
    public async Task LimitMem_InTheConfiguredCgroup_RunsTheChildInALeafOfItsOwn_AndRemovesIt()
    {
        var (exit, stderr) = await TmanInDelegatedCgroup("run", "--limit-mem", "96m", "--", "sh", "-c",
            "d=/sys/fs/cgroup$(cut -d: -f3 /proc/self/cgroup); echo $d > cgroup; " +
            "cat $d/memory.max $d/memory.swap.max $d/memory.oom.group > limits");

        Assert.True(exit == 0, stderr);
        var record = Assert.Single(Store.LoadAll());
        var leaf = File.ReadAllText(Path.Combine(_work.Path, "cgroup")).Trim();
        Assert.EndsWith($"/runs/tman-{record.Id}", leaf);
        Assert.Equal(["100663296", "0", "1"], File.ReadAllLines(Path.Combine(_work.Path, "limits")));
        Assert.Equal(RunState.Exited, record.State);
        Assert.Equal("", File.ReadAllText(Path.Combine(_work.Path, "leftover-cgroups")));
    }

    [MemScopeFact]
    public async Task LimitMem_InTheConfiguredCgroup_TheKernelEndsTheWholeTree_AndTheRunIsCulled()
    {
        Assert.NotNull(Confinement_FindOnPath("python3"));
        var (exit, stderr) = await TmanInDelegatedCgroup("run", "--limit-mem", "64m", "--", "sh", "-c",
            "sleep 60 & echo $! > sibling; python3 -c 'a = bytearray(400 * 1024 * 1024)'");

        Assert.True(exit == Runner.ExitCulled, $"exit {exit}: {stderr}");
        var record = Assert.Single(Store.LoadAll());
        Assert.Equal(RunState.Culled, record.State);
        Assert.Contains("limit-mem 64MB", record.KillReason);
        var sibling = int.Parse(File.ReadAllText(Path.Combine(_work.Path, "sibling")));
        Assert.False(IsLive(sibling), "the OOM kill left the sleep sibling running");
    }

    /// <summary>The machine share, in percent, that is <paramref name="cores"/> cores — max-cpu's unit.</summary>
    static string PctOf(double cores) =>
        (cores / Host.MachineCpus * 100).ToString("0.######", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>A command that writes its own cgroup's path and cpu.max, then burns one core for <paramref name="seconds"/>.</summary>
    static string[] BusyFor(int seconds) =>
        ["sh", "-c",
         "d=/sys/fs/cgroup$(cut -d: -f3 /proc/self/cgroup); echo $d > cgroup; cat $d/cpu.max > cpumax; " +
         $"exec timeout {seconds} sh -c 'while :; do :; done'"];

    [CpuScopeFact]
    public async Task MaxCpu_HoldsABusyTreeNearTheLimit_AndItFinishes()
    {
        // a fifth of a core, below any quota the suite may itself run under (fleet-run's is whole cores)
        var (exit, stderr) = await Tman(["run", "--no-queue", "--max-cpu", PctOf(0.2), "--stall", "2s", "--", .. BusyFor(5)]);

        // timeout's own 124: the loop ran out its time; neither a cull (126) nor a stall (125) ended it
        Assert.True(exit == 124, $"exit {exit}: {stderr}");
        var record = Assert.Single(Store.LoadAll());
        Assert.Equal(RunState.Exited, record.State);
        Assert.Equal(124, record.ExitCode);
        Assert.Null(record.CulledBy);
        Assert.EndsWith($"/tman-{record.Id}.scope", File.ReadAllText(Path.Combine(_work.Path, "cgroup")).Trim());
        Assert.Equal("20000 100000", File.ReadAllText(Path.Combine(_work.Path, "cpumax")).Trim());
        Assert.Equal("scope", record.CpuLimitedBy);
        Assert.Equal(0.2, record.CpuLimitCores!.Value, 2);
        Assert.True(record.ThrottledPeriods > 0, $"throttled {record.ThrottledPeriods} periods");
        Assert.True(record.ThrottledSeconds > 0, $"throttled {record.ThrottledSeconds}s");
        // ~0.2 core over ~4 s of samples: held near the quota, far from the core a free loop burns
        Assert.InRange(record.CpuSeconds, 0.3, 1.6);
        Assert.False(record.ThrottledNow);
    }

    [CpuScopeFact]
    public async Task MaxCpuActionKill_CullsAsBefore_AndMakesNoScope()
    {
        var (exit, stderr) = await Tman(["run", "--no-queue", "--max-cpu", PctOf(0.2), "--max-cpu-action", "kill", "--", .. BusyFor(30)]);

        Assert.True(exit == Runner.ExitCulled, $"exit {exit}: {stderr}");
        var record = Assert.Single(Store.LoadAll());
        Assert.Equal("max-cpu", record.CulledBy);
        Assert.Null(record.CpuLimitCores);
        Assert.DoesNotContain("/tman-", File.ReadAllText(Path.Combine(_work.Path, "cgroup")));
    }

    [LinuxFact("needs a Linux host to reach the no-user-manager fallback")]
    public async Task MaxCpu_WithNoUserManager_GoesOnWithoutIt_SaysSoOnce_AndIsNeverCulled()
    {
        Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", _home.Path);

        var (exit, stderr) = await Tman(["run", "--no-queue", "--max-cpu", PctOf(0.2), "--", .. BusyFor(5)]);

        // timeout's own 124: the loop ran its whole time above the limit. 0.28.2 culled it at 126 (CpuHold.Unheld)
        AssertWentOnUnheld(exit, stderr);
    }

    [LinuxFact("needs a Linux host to place a nested run")]
    public async Task MaxCpu_NestedInAParentsMemoryScope_GoesOnWithoutIt_AndIsNeverCulled()
    {
        // beagle-ab2, 2026-12-22: a .tman.kdl alias with max-cpu 98, run nested in fleet-run's tman memory scope, was culled at exit
        // 126 for using the cores it had. A nested run may not leave its parent's scope, and a scope cannot be made inside one
        NestUnderALiveParent();

        var (exit, stderr) = await Tman(["run", "--no-queue", "--max-cpu", PctOf(0.2), "--", .. BusyFor(5)]);

        AssertWentOnUnheld(exit, stderr);
        Assert.Contains("may not leave", stderr);
    }

    [LinuxFact("needs a Linux host to place a nested run")]
    public async Task MaxCpuActionKill_NestedInAParentsMemoryScope_StillCulls()
    {
        NestUnderALiveParent();

        var (exit, stderr) = await Tman(["run", "--no-queue", "--max-cpu", PctOf(0.2), "--max-cpu-action", "kill", "--", .. BusyFor(30)]);

        Assert.True(exit == Runner.ExitCulled, $"exit {exit}: {stderr}");
        Assert.Equal("max-cpu", Assert.Single(Store.LoadAll(), r => r.Id != ScopedParent).CulledBy);
    }

    const string ScopedParent = "0123456789abcdef";

    /// <summary>Nested for real: a live parent that books, whose scope the environment names. The scope alone nests nothing, and is dropped (Nesting).</summary>
    static void NestUnderALiveParent()
    {
        LiveParent.Save(ScopedParent);
        Environment.SetEnvironmentVariable(Runner.ParentIdEnvVar, ScopedParent);
        Environment.SetEnvironmentVariable(Confinement.MemScopeEnvVar, $"tman-{ScopedParent}.scope");
    }

    void AssertWentOnUnheld(int exit, string stderr)
    {
        Assert.True(exit == 124, $"exit {exit}: {stderr}");
        var record = Assert.Single(Store.LoadAll(), r => r.Id != ScopedParent);
        Assert.Equal(RunState.Exited, record.State);
        Assert.Null(record.CulledBy);
        Assert.Null(record.CpuLimitCores);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(stderr, "cannot be held here"));
        Assert.Contains("the run goes on without it", stderr);
        Assert.DoesNotContain("killing pid", stderr);
    }

    /// <summary>
    /// Runs the real tman apphost inside a systemd user scope holding <paramref name="cpuQuotaPct"/>
    /// of one CPU — the shape fleet-run wraps its runs in — so a run is nested in a quota it did not make.
    /// </summary>
    async Task<(int Exit, string Stderr)> TmanInCpuQuota(int cpuQuotaPct, params string[] argv)
    {
        var psi = new ProcessStartInfo("systemd-run")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = _work.Path,
        };
        psi.Environment["TMAN_HOME"] = _home.Path;
        psi.Environment.Remove(Runner.ParentIdEnvVar);
        psi.Environment.Remove(Confinement.MemScopeEnvVar);
        foreach (var a in new[] { "--user", "--scope", "--quiet", "--collect", "--expand-environment=no",
                     "-p", $"CPUQuota={cpuQuotaPct}%", "--", Path.Combine(AppContext.BaseDirectory, "tman") }.Concat(argv))
            psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var stderr = p.StandardError.ReadToEndAsync();
        await p.StandardOutput.ReadToEndAsync();
        await p.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
        return (p.ExitCode, await stderr);
    }

    [CpuScopeFact]
    public async Task ANestedRun_HeldByItsEnclosingQuota_StaysInIt()
    {
        // max-cpu of half a core, inside a scope of three tenths: the outer quota already holds it
        var (exit, stderr) = await TmanInCpuQuota(30, ["run", "--no-queue", "--max-cpu", PctOf(0.5), "--", .. BusyFor(3)]);

        Assert.True(exit == 124, $"exit {exit}: {stderr}");
        var record = Assert.Single(Store.LoadAll());
        Assert.Equal("enclosing", record.CpuLimitedBy);
        Assert.Equal(0.3, record.CpuLimitCores!.Value, 2);
        Assert.DoesNotContain("/tman-", File.ReadAllText(Path.Combine(_work.Path, "cgroup")));
        Assert.Equal("30000 100000", File.ReadAllText(Path.Combine(_work.Path, "cpumax")).Trim());
    }

    [CpuScopeFact]
    public async Task ANestedRun_TighterThanItsEnclosingQuota_GetsItsOwnScope()
    {
        var (exit, stderr) = await TmanInCpuQuota(50, ["run", "--no-queue", "--max-cpu", PctOf(0.2), "--", .. BusyFor(3)]);

        Assert.True(exit == 124, $"exit {exit}: {stderr}");
        var record = Assert.Single(Store.LoadAll());
        Assert.Equal("scope", record.CpuLimitedBy);
        Assert.EndsWith($"/tman-{record.Id}.scope", File.ReadAllText(Path.Combine(_work.Path, "cgroup")).Trim());
        Assert.Equal("20000 100000", File.ReadAllText(Path.Combine(_work.Path, "cpumax")).Trim());
    }

    [MemScopeFact]
    public async Task ALimitMemScope_CarriesTheCpuQuotaOfTheCgroupItLeaves()
    {
        // before, limit-mem's scope moved the tree out of the outer quota and out from under it
        var (exit, stderr) = await TmanInCpuQuota(40, ["run", "--no-queue", "--limit-mem", "96m", "--", .. BusyFor(1)]);

        Assert.True(exit == 124, $"exit {exit}: {stderr}");
        var record = Assert.Single(Store.LoadAll());
        Assert.EndsWith($"/tman-{record.Id}.scope", File.ReadAllText(Path.Combine(_work.Path, "cgroup")).Trim());
        Assert.Equal("40000 100000", File.ReadAllText(Path.Combine(_work.Path, "cpumax")).Trim());
        // the outer quota is carried, not the run's own: nothing reports it as max-cpu's
        Assert.Null(record.CpuLimitCores);
    }

    // A killed process whose parent died is a zombie of the nearest child subreaper until that reaps it, and a
    // zombie keeps its /proc entry: under a runner that is a subreaper (testwalk is one, and reaps only at its
    // teardown) the OOM-killed sibling is dead but still listed. Dead means gone or a zombie.
    static bool IsLive(int pid)
    {
        try { return !File.ReadAllText($"/proc/{pid}/stat").Contains(") Z ", StringComparison.Ordinal); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return false; }
    }

    static string? Confinement_FindOnPath(string program) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "").Split(':', StringSplitOptions.RemoveEmptyEntries)
            .Select(dir => Path.Combine(dir, program)).FirstOrDefault(File.Exists);

    static string Systemctl(params string[] args)
    {
        var psi = new ProcessStartInfo("systemctl") { RedirectStandardOutput = true };
        psi.ArgumentList.Add("--user");
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEnd().Trim();
        p.WaitForExit();
        return output;
    }
}
