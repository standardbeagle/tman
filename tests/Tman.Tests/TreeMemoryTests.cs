using Xunit;

namespace Tman.Tests;

/// <summary>max-mem is judged on what a tree holds, not on the sum of what its processes map (tests/Statewalk/models/max-mem-cull.kdl).</summary>
public class TreeMemoryTests
{
    static TreeMemory Reads(params TreeMemory.Held?[] looks)
    {
        var next = 0;
        return new TreeMemory((_, _) => looks[next++]);
    }

    [Fact]
    public void ASumWithinTheLimit_IsNotLookedAt() =>
        Assert.Null(new TreeMemory((_, _) => throw new InvalidOperationException("looked")).Above(1, 8192, 8192));

    [Fact]
    public void ARunWhoseCgroupHoldsLess_GoesOn_HoweverOftenTheSumIsOver()
    {
        var m = Reads(new(4170, true), new(4200, true), new(4300, true));
        for (var i = 0; i < 3; i++) Assert.Null(m.Above(1, 8226, 8192));
        Assert.Equal(4300, m.Spared);
    }

    [Fact]
    public void ARunWhoseOwnCgroupHoldsMore_EndsAtTheFirstLook() => Assert.Equal(8500, Reads(new TreeMemory.Held(8500, true)).Above(1, 9000, 8192));

    [Fact]
    public void WithoutTheKernelsFigure_TwoLooksInARow_EndIt()
    {
        var m = Reads(new(9000, false), new(5000, true), new(9000, false), new(9100, false));
        Assert.Null(m.Above(1, 9200, 8192));     // over once
        Assert.Null(m.Above(1, 9200, 8192));     // and under again: the count starts over
        Assert.Null(m.Above(1, 9200, 8192));
        Assert.Equal(9100, m.Above(1, 9200, 8192));
    }

    [Fact]
    public void ASumBackWithinTheLimit_StartsTheCountOver()
    {
        var m = Reads(null, null);
        Assert.Null(m.Above(1, 9000, 8192));
        Assert.Null(m.Above(1, 5000, 8192));
        Assert.Null(m.Above(1, 9000, 8192));
    }

    [Fact]
    public void ASampleThatFailed_DoesNotStartTheCountOver()
    {
        var m = Reads(new(9000, false), new(9000, false));
        Assert.Null(m.Above(1, 9000, 8192));
        Assert.Null(m.Above(1, 40, 8192, wholeTree: false));
        Assert.Equal(9000, m.Above(1, 9000, 8192));
    }

    [Fact]
    public void ARunSparedByItsShares_IsAskedAgainAfterFiveSamples_OrOnceItsSumHasGrown()
    {
        var looks = 0;
        var m = new TreeMemory((_, _) => { looks++; return new(5000, false); });
        for (var i = 0; i < 6; i++) Assert.Null(m.Above(1, 9000, 8192));
        Assert.Equal(2, looks);
        Assert.Null(m.Above(1, 9800, 8192));
        Assert.Equal(2, looks);
        Assert.Null(m.Above(1, 10000, 8192));
        Assert.Equal(3, looks);
    }

    [Fact]
    public void AShareThatCannotBeRead_IsNoShare_NotNothing()
    {
        using var dir = new TempDir();
        Assert.Null(TreeMemory.PssKb(Path.Combine(dir.Path, "absent")));
        var file = Path.Combine(dir.Path, "rollup");
        File.WriteAllText(file, "Rss:   313344 kB\n");
        Assert.Null(TreeMemory.PssKb(file));
    }

    [Fact]
    public void WithNoOtherFigure_TheSumItselfTwiceInARow_EndsIt()
    {
        var m = Reads(null, null);
        Assert.Null(m.Above(1, 9000, 8192));
        Assert.Equal(9001, m.Above(1, 9001, 8192));
    }

    [Fact]
    public void ACgroupsMappedMemory_IsItsAnonymousAndItsMappedFilePages()
    {
        const long mb = 1024 * 1024;
        Assert.Equal(350, TreeMemory.ParseMappedMb([$"anon {300 * mb}", $"file {900 * mb}", $"file_mapped {50 * mb}", $"anon_thp {200 * mb}", $"shmem {70 * mb}"]));
        Assert.Null(TreeMemory.ParseMappedMb([$"file_mapped {50 * mb}"]));
    }

    [Fact]
    public void AProcessesShare_IsPss_NotItsParts() =>
        Assert.Equal(104448, TreeMemory.ParsePssKb(["55e0-7ffe ---p 00000000 00:00 0  [rollup]", "Rss:   313344 kB", "Pss:   104448 kB", "Pss_Anon: 1 kB"]));
}

/// <summary>The same against real processes: 160 MB of heap shared by a parent and two forked children is 480 MB as a sum.</summary>
[Collection("cwd")] // changes TMAN_HOME
public class TreeMemoryRunTests : IDisposable
{
    readonly TempDir _home = new();
    readonly string? _prevHome = Environment.GetEnvironmentVariable("TMAN_HOME");
    readonly string? _prevParent = Environment.GetEnvironmentVariable(Runner.ParentIdEnvVar);

    public TreeMemoryRunTests()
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

    const string Forks = "import os,time\nb=bytearray(160<<20)\nfor i in range(0,len(b),4096): b[i]=1\n"
                         + "k=[]\nfor _ in range(2):\n p=os.fork()\n if p==0:\n  time.sleep(5); os._exit(0)\n k.append(p)\n"
                         + "time.sleep(5)\nfor p in k: os.waitpid(p,0)";
    const string Holds = "import time\nb=bytearray(400<<20)\nfor i in range(0,len(b),4096): b[i]=1\ntime.sleep(20)";

    [LinuxFact("the sum over forked processes is checked against /proc and the cgroup")]
    public async Task ForksOfOneHeap_AreNotCulled_ForMemoryCountedTwice()
    {
        var exit = await Runner.RunAsync("python3", ["-I", "-c", Forks], new Caps { MaxMemMb = 300 }, null, null);
        var r = Assert.Single(Store.LoadAll());
        Assert.True(r.PeakMemMb > 300, $"the sum never went over the limit ({r.PeakMemMb}MB): nothing was tested");
        Assert.Null(r.CulledBy);
        Assert.Equal(0, exit);
    }

    [MemScopeFact]
    public async Task ForksOfOneHeap_InACgroupOfTheirOwn_AreJudgedByTheKernelsFigure()
    {
        var exit = await Runner.RunAsync("python3", ["-I", "-c", Forks], new Caps { MaxMemMb = 300, LimitMemMb = 2048 }, null, null);
        var r = Assert.Single(Store.LoadAll());
        Assert.True(r.PeakMemMb > 300, $"the sum never went over the limit ({r.PeakMemMb}MB): nothing was tested");
        Assert.Null(r.CulledBy);
        Assert.Equal(0, exit);
    }

    [LinuxFact("the sum over forked processes is checked against /proc and the cgroup")]
    public async Task AHeapReallyOverTheLimit_IsStillCulled()
    {
        var exit = await Runner.RunAsync("python3", ["-I", "-c", Holds], new Caps { MaxMemMb = 300 }, null, null);
        Assert.Equal(126, exit);
        Assert.Equal("max-mem", Assert.Single(Store.LoadAll()).CulledBy);
    }
}
