using Tman;
using Xunit;

namespace Tman.Tests;

/// <summary>
/// <c>limits</c>: a kernel limit on every booked run as a factor of its booking. Off unless the machine config has the block;
/// record mode holds only to a loose stop and records what enforcing would have ended; enforce mode holds to the proposed
/// limit; a run it ends says what it used, booked and was held to, and counts as "at least this much".
/// </summary>
[Collection("cwd")]
public class BookingLimitsTests : IDisposable
{
    readonly TempDir _home = new();
    readonly TempDir _work = new();
    readonly string? _prevHome = Environment.GetEnvironmentVariable("TMAN_HOME");
    readonly string? _prevParent = Environment.GetEnvironmentVariable(Runner.ParentIdEnvVar);
    readonly string? _prevScope = Environment.GetEnvironmentVariable(Confinement.MemScopeEnvVar);
    readonly string _prevCwd = Directory.GetCurrentDirectory();

    public BookingLimitsTests()
    {
        Environment.SetEnvironmentVariable("TMAN_HOME", _home.Path);
        Environment.SetEnvironmentVariable(Runner.ParentIdEnvVar, null);
        Environment.SetEnvironmentVariable(Confinement.MemScopeEnvVar, null);
        Directory.SetCurrentDirectory(_work.Path);
    }

    public void Dispose()
    {
        Directory.SetCurrentDirectory(_prevCwd);
        Environment.SetEnvironmentVariable("TMAN_HOME", _prevHome);
        Environment.SetEnvironmentVariable(Runner.ParentIdEnvVar, _prevParent);
        Environment.SetEnvironmentVariable(Confinement.MemScopeEnvVar, _prevScope);
        _work.Dispose();
        _home.Dispose();
    }

    static async Task<(int Exit, string Stderr)> Tman(params string[] argv)
    {
        var err = new StringWriter();
        var prev = Console.Error;
        Console.SetError(err);
        try { return (await Program.Main(argv).WaitAsync(TimeSpan.FromSeconds(90)), err.ToString()); }
        finally { Console.SetError(prev); }
    }

    void Config(string limits) => _home.WriteFile("tman.kdl", $$"""
        queue "default" { cores "100%"; mem "90%"; mem-default "100m" }
        {{limits}}
        """);

    static RunRecord Booked(long memMb, double cores = 2, Action<RunRecord>? tweak = null)
    {
        var r = new RunRecord { Id = "t1", Command = "true", Args = [], AdmittedMemMb = memMb, AdmittedCores = cores, Caps = new Caps() };
        tweak?.Invoke(r);
        return r;
    }

    // ---- the figures ----

    [Fact]
    public void WithNoBlock_NoRunIsLimitedByItsBooking()
    {
        _home.WriteFile("tman.kdl", "queue \"default\" { cores \"100%\"; mem \"90%\" }\n");
        Assert.Null(global::global::Tman.Config.MachineBookingLimits());
    }

    [Fact]
    public void TheBlock_IsReadWithItsDefaults_AndEverySettingIsOptional()
    {
        Config("limits { }");
        var l = global::global::Tman.Config.MachineBookingLimits()!;
        Assert.False(l.Enforce);
        Assert.Equal((2.5, 4096L, 0.5), (l.MemMax, l.HeadroomMb, l.LooseRam));
        Assert.Null(l.MemHigh);   // no soft limit unless asked for
        Config("limits { mode \"enforce\"; mem-max 2.5; mem-headroom \"4g\"; loose-ram 0.5; cpu 1.5 }");
        l = global::global::Tman.Config.MachineBookingLimits()!;
        Assert.True(l.Enforce);
        Assert.Equal(1.5, l.Cpu);
    }

    [Theory]
    [InlineData("limits { mode \"bogus\" }", "record")]
    [InlineData("limits { mem-max 0.5 }", "at least 1")]
    [InlineData("limits { mem-high 3; mem-max 2 }", "mem-high")]
    [InlineData("limits { mem-high 1.5; mem-max 2.5 }", "crawl")]
    [InlineData("limits { frob 1 }", "unknown setting")]
    [InlineData("limits { mem-max 2\n mem-max 3 }", "twice")]
    public void ABadBlock_IsRefusedNamingIt(string block, string says)
    {
        Config(block);
        var e = Assert.Throws<FormatException>(() => global::global::Tman.Config.MachineBookingLimits());
        Assert.Contains("limits", e.Message);
        Assert.Contains(says, e.Message);
    }

    [Theory]
    // booked, RAM -> proposed (max(2.5x, +4 GB)), loose (max(proposed, min(0.5 RAM, max(3x, +10 GB))))
    [InlineData(6144, 29220, 15360, 15360)]       // the 17 GB runaway on a 29 GB machine: the proposed limit already stops it
    [InlineData(1024, 29220, 5120, 11264)]        // a 1 GB default: +4 GB, loose 1+10 GB
    [InlineData(512, 4096, 4608, 4608)]           // a small machine: 0.5 RAM is below the proposed, which wins
    [InlineData(20000, 29220, 50000, 50000)]      // the proposed can exceed RAM; the loose stop never goes below it
    public void TheLimitIs_TheLargerOfAFactorAndAHeadroom_AndTheLooseStopNeverBelowIt(long booked, long ram, long proposed, long loose)
    {
        var (p, l) = BookingLimits.Defaults.MemoryMax(booked, ram);
        Assert.Equal(proposed, p);
        Assert.Equal(loose, l);
    }

    [Theory]
    // booked, RAM, ceiling 0.6 -> proposed: the multiple, held to 60% of the machine, never under booking + 2 GB
    [InlineData(8704, 29220, 17532)]      // 21,760 -> 60% of 29 GB
    [InlineData(6144, 29220, 15360)]      // 15,360 is under 17,532: untouched
    [InlineData(12288, 29220, 17532)]     // 30,720 -> 17,532
    [InlineData(4096, 5927, 6144)]        // a small machine: 60% would be 3,556, under booking + 2 GB
    public void TheCeiling_HoldsALimitToAShareOfTheMachine_NeverUnderTheBookingPlusTwoGb(long booked, long ram, long proposed)
    {
        var l = BookingLimits.Defaults with { MemCeiling = 0.6 };
        Assert.Equal(proposed, l.MemoryMax(booked, ram).ProposedMb);
        Assert.True(l.MemoryMax(booked, ram).LooseMb >= proposed);
    }

    [Fact]
    public void AnEditOfTheSameLengthAndTheSameFileTime_IsStillSeen()
    {
        Config("limits { mem-ceiling 0.5 }");
        Assert.Equal(0.5, global::Tman.Config.MachineBookingLimits()!.MemCeiling);
        var at = File.GetLastWriteTimeUtc(global::Tman.Config.MachineConfigPath);
        Config("limits { mem-ceiling 0.6 }");
        File.SetLastWriteTimeUtc(global::Tman.Config.MachineConfigPath, at);
        Assert.Equal(0.6, global::Tman.Config.MachineBookingLimits()!.MemCeiling);
    }

    [Fact]
    public void TheCeilingIsASetting_OffByDefault_AndABadOneIsRefused()
    {
        Config("limits { }");
        Assert.Null(global::global::Tman.Config.MachineBookingLimits()!.MemCeiling);
        Config("limits { mem-ceiling 0.6 }");
        Assert.Equal(0.6, global::global::Tman.Config.MachineBookingLimits()!.MemCeiling);
        Config("limits { mem-ceiling 1.5 }");
        Assert.Throws<FormatException>(() => global::global::Tman.Config.MachineBookingLimits());
    }

    // ---- which runs ----

    [Theory]
    [InlineData("hold", "a hold")]
    [InlineData("service", "a service")]
    [InlineData("nested", "nested")]
    [InlineData("unbooked", "unbooked")]
    [InlineData("own", "its own limit-mem stands")]
    public void OnlyAnAdmittedRunWithABookingAndNoLimitOfItsOwn_IsLimited(string kind, string why)
    {
        if (!OperatingSystem.IsLinux()) return;
        var r = kind switch
        {
            "hold" => Booked(1024, tweak: x => x.Hold = true),
            "service" => Booked(1024, tweak: x => x.Service = true),
            "nested" => Booked(1024, tweak: x => x.ParentId = "outer"),
            "unbooked" => Booked(0),
            _ => Booked(1024, tweak: x => x.Caps = new Caps { LimitMemMb = 512 }),
        };
        Assert.Equal(why, BookingLimits.NotApplicable(r));
        Assert.Null(BookingLimits.Defaults.For(r, 29220));
    }

    [Fact]
    public void ARecordModeRun_IsHeldToTheLooseStop_AndRecordsWhatEnforcingWouldSet()
    {
        if (!OperatingSystem.IsLinux()) return;
        var d = BookingLimits.Defaults.For(Booked(6144), 29220)!;
        Assert.Equal(15360, d.LimitMb);                  // loose == proposed here
        var d2 = BookingLimits.Defaults.For(Booked(1024), 29220)!;
        Assert.Equal(11264, d2.LimitMb);
        Assert.Equal(5120, d2.ProposedMb);
        Assert.Null(d2.HighMb);
        Assert.Contains("record mode", d2.Note);
    }

    [Fact]
    public void AnEnforcingRun_GetsTheProposedLimit_ASoftHigh_AndACpuQuota()
    {
        if (!OperatingSystem.IsLinux()) return;
        var l = BookingLimits.Defaults with { Enforce = true, Cpu = 1.5 };
        var d = l.For(Booked(2000, cores: 2), 29220)!;
        Assert.Equal(6096, d.LimitMb);                   // 2000 + 4096
        Assert.Null(d.HighMb);                           // MemoryHigh below the max only throttles a run that cannot swap
        Assert.NotNull(d.Caps.MaxCpuPct);
        Assert.Equal("limit", d.Caps.MaxCpuAction);
    }

    [Fact]
    public void ASoftLimitWithinTenPercentOfTheMax_IsAllowed_AndSitsBelowIt()
    {
        if (!OperatingSystem.IsLinux()) return;
        Config("limits { mode \"enforce\"; mem-max 2; mem-high 1.9; mem-headroom \"1m\" }");
        var l = global::global::Tman.Config.MachineBookingLimits()!;
        var d = l.For(Booked(1000), 29220)!;
        Assert.Equal(2000, d.LimitMb);
        Assert.Equal(1900, d.HighMb);
    }

    [Fact]
    public void AKillMessage_SaysWhatItUsedBookedAndWasHeldTo_AndWhatToDo()
    {
        var r = Booked(6144, tweak: x => { x.PeakMemMb = 9000; x.LimitMb = 15360; });
        var m = BookingLimits.KillMessage(r);
        Assert.Contains("used 15.0GB", m);               // at least the limit it was ended at, never the lower sampled peak
        Assert.Contains("booked 6.0GB", m);
        Assert.Contains("limit 15.0GB", m);
        Assert.Contains("cap its workers or book more", m);
    }

    // ---- through Program.Main, with a real scope ----

    [MemScopeFact]
    public async Task InRecordMode_ARunPastTheProposedLimitIsRecordedAsOneThatWouldHaveEnded_ButIsNotEnded()
    {
        Config("limits { mem-max 2.5; mem-headroom \"32m\"; loose-factor 3; loose-headroom \"32m\"; loose-ram 0.5 }");
        // booked 100m: proposed max(250, 132) = 250 MB, loose 300 MB; the run takes ~270
        var (exit, stderr) = await Tman("run", "--", "python3", "-c", "import time; a = bytearray(270 * 1024 * 1024); a[::4096] = b'x' * len(a[::4096]); time.sleep(3)");
        Assert.True(exit == 0, stderr);
        var r = Assert.Single(Store.LoadAll());
        Assert.Equal(RunState.Exited, r.State);
        Assert.Equal(250, r.LimitProposedMb);
        Assert.Equal(300, r.LimitMb);
        Assert.True(r.LimitWouldKill, $"peak {r.PeakMemMb}");
        Assert.Contains("would have ended it", stderr);
    }

    [MemScopeFact]
    public async Task WhenEnforcing_ARunPastTheLimitIsEnded_SaysSo_AndItsPeakIsFlooredAtTheLimit()
    {
        Config("limits { mode \"enforce\"; mem-max 2; mem-headroom \"32m\" }");
        // booked 100m: limit max(200, 132) = 200 MB
        var (exit, stderr) = await Tman("run", "--", "python3", "-c", "a = bytearray(600 * 1024 * 1024)");
        Assert.Equal(Runner.ExitCulled, exit);
        var r = Assert.Single(Store.LoadAll());
        Assert.Equal(RunState.Culled, r.State);
        Assert.Contains("booked 100MB", r.KillReason);
        Assert.Contains("limit 200MB", r.KillReason);
        Assert.Contains("cap its workers or book more", stderr);
        Assert.True(r.PeakMemMb >= 200, $"peak {r.PeakMemMb}");   // at least this much: the next booking goes up by itself
    }

    [MemScopeFact]
    public async Task ARunWithItsOwnLimitMem_IsNotTouched()
    {
        Config("limits { mode \"enforce\"; mem-max 1; mem-headroom \"1m\" }");
        var (exit, stderr) = await Tman("run", "--limit-mem", "400m", "--", "python3", "-c", "a = bytearray(150 * 1024 * 1024)");
        Assert.True(exit == 0, stderr);
        var r = Assert.Single(Store.LoadAll());
        Assert.Null(r.BookingLimit);
        Assert.Equal(400, r.Caps.LimitMemMb);
    }

    [UnixFact("drives `tman run -- true`")]
    public async Task WhereTheScopeCannotBeMade_TheRunGoesOnWithoutTheLimit_AndSaysSo()
    {
        if (!OperatingSystem.IsLinux()) return;   // the limits apply on Linux only, so elsewhere nothing is said
        if (Confinement.SystemdScopeRefusal() is null) return;   // a machine that can make one: nothing to show
        Config("limits { mode \"enforce\" }");
        var (exit, stderr) = await Tman("run", "--", "true");
        Assert.True(exit == 0, stderr);
        Assert.Contains("limits are not applied to this run, which goes on without them", stderr);
        Assert.Null(Assert.Single(Store.LoadAll()).BookingLimit);
    }

    [MemScopeFact]
    public async Task TheChildIsToldTheCeilingItIsHeldTo_AndTheBookingItCameFrom()
    {
        Config("limits { mode \"enforce\"; mem-max 2.5; mem-headroom \"1g\" }");
        var (exit, stderr) = await Tman("run", "--", "sh", "-c", "echo \"$TMAN_MEM_LIMIT_MB $TMAN_MEM_BOOKED_MB\" > env.txt; d=/sys/fs/cgroup$(cut -d: -f3 /proc/self/cgroup); cat $d/memory.max > max.txt");
        Assert.True(exit == 0, stderr);
        Assert.Equal("1124 100", File.ReadAllText(Path.Combine(_work.Path, "env.txt")).Trim());   // booked 100 MB: max(250, 100 + 1024) = 1124
        Assert.Equal((1124L * 1024 * 1024).ToString(), File.ReadAllText(Path.Combine(_work.Path, "max.txt")).Trim());   // and the cgroup says the same
    }

    [UnixFact("drives `tman run -- true`")]
    public async Task ARunWithNoLimitsIsToldNoCeiling()
    {
        _home.WriteFile("tman.kdl", "queue \"default\" { cores \"100%\"; mem \"90%\"; mem-default \"100m\" }\n");
        var (exit, stderr) = await Tman("run", "--", "sh", "-c", "echo \"[$TMAN_MEM_LIMIT_MB]\" > env.txt");
        Assert.True(exit == 0, stderr);
        Assert.Equal("[]", File.ReadAllText(Path.Combine(_work.Path, "env.txt")).Trim());
    }
}
