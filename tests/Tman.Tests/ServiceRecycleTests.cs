using System.Text.Json;
using Tman;
using Xunit;

namespace Tman.Tests;

/// <summary>When a service is recycled: arithmetic, on a clock that is set by hand.</summary>
[Collection("cwd")]
public class ServiceRecycleRuleTests
{
    sealed class HandClock(DateTimeOffset start) : TimeProvider
    {
        long _ticks;
        internal void Pass(TimeSpan t) => _ticks += t.Ticks;
        public override long GetTimestamp() => _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override DateTimeOffset GetUtcNow() => start + TimeSpan.FromTicks(_ticks);
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    static HandClock At(int hour, int minute = 0) => new(new DateTimeOffset(2026, 3, 4, hour, minute, 0, TimeSpan.Zero));
    static readonly TimeSpan Busy = TimeSpan.Zero, Quiet = TimeSpan.FromMinutes(2);
    static TimeSpan Min(double m) => TimeSpan.FromMinutes(m);

    static RecycleWatch Watch(RecycleRules rules, TimeProvider? clock = null, HealthCheck? health = null) =>
        // the shares agree with the sum, at the first look
        new(rules, health, clock ?? At(12), new TreeMemory((_, _) => null));

    [Fact]
    public void Age_WaitsForAQuietMoment_AndNotLongerThanTheWait()
    {
        var watch = Watch(new RecycleRules { After = TimeSpan.FromHours(2) });
        Assert.Null(watch.Look(Min(119), 1, 100, Quiet));
        Assert.Null(watch.Look(Min(120), 1, 100, Busy));
        Assert.Null(watch.Look(Min(179), 1, 100, Busy));
        Assert.Equal(RecycleWatch.Age, watch.Look(Min(180), 1, 100, Busy)?.Reason);

        watch = Watch(new RecycleRules { After = TimeSpan.FromHours(2) });
        Assert.Equal(RecycleWatch.Age, watch.Look(Min(121), 1, 100, Quiet)?.Reason);
    }

    [Fact]
    public void TheWindowIsWaitedFor_AndItsLastMinuteIsTheLastChance()
    {
        var clock = At(1);
        var watch = Watch(new RecycleRules { After = Min(10), Window = DailyWindow.Parse("02:00-05:00"), Wait = TimeSpan.FromHours(6) }, clock);
        (string, string)? LookAfter(double minutes, TimeSpan quiet)
        {
            clock.Pass(Min(minutes));
            return watch.Look(TimeSpan.FromTicks(clock.GetTimestamp()), 1, 100, quiet);
        }
        Assert.Null(LookAfter(59, Quiet));     // 1:59
        Assert.Null(LookAfter(1, Busy));       // 2:00
        Assert.Null(LookAfter(178, Busy));     // 4:58
        Assert.NotNull(LookAfter(1, Busy));    // 4:59
    }

    [Theory]
    [InlineData("22:00-04:00", 23, true)]
    [InlineData("22:00-04:00", 3, true)]
    [InlineData("22:00-04:00", 12, false)]
    [InlineData("2:00-05:00", 5, false)]
    public void AWindowCanGoOverMidnight(string raw, int hour, bool open) =>
        Assert.Equal(open, DailyWindow.Parse(raw)!.Left(new TimeOnly(hour, 0)) is not null);

    [Fact]
    public void Memory_ActsAtOnce_WithTheServiceAtWorkAndTheWindowClosed()
    {
        var watch = Watch(new RecycleRules { MemMb = 500, After = TimeSpan.FromDays(1), Window = DailyWindow.Parse("02:00-05:00") });
        Assert.Null(watch.Look(Min(20), 1, 500, Busy));
        // one sample over it can be a moment's
        Assert.Null(watch.Look(Min(21), 1, 501, Busy));
        Assert.Equal(RecycleWatch.Memory, watch.Look(Min(22), 1, 501, Busy)?.Reason);
    }

    /// <param name="leaked">added to the floor over each ten minutes; the ups and downs above it are always there</param>
    [Theory]
    [InlineData(0, false)]
    [InlineData(20, true)]
    public void Growth_IsWhatNeverComesBackDown(int leaked, bool recycled)
    {
        var watch = Watch(new RecycleRules { Growth = 0.5 });
        var due = false;
        for (var minute = 0; minute <= 120; minute++)
            due |= watch.Look(Min(minute), 1, 200 + leaked * minute / 10 + (minute % 5) * 100, Quiet) is { Reason: RecycleWatch.Growth };
        Assert.Equal(recycled, due);
    }

    [Fact]
    public void GrowthOfASmallProgram_IsNotARecyclingEach20MB()
    {
        var watch = Watch(new RecycleRules { Growth = 0.5 });
        for (var minute = 0; minute <= 60; minute++) Assert.Null(watch.Look(Min(minute), 1, minute < 20 ? 10 : 30, Quiet));
    }

    [Fact]
    public async Task Health_ActsOnFailuresInARow_AskedOneAtATime()
    {
        var answers = new Queue<string?>(["exit 1", "exit 1", null, "exit 1", "exit 1", "exit 7"]);
        var asked = 0;
        using var health = new HealthCheck(_ => { asked++; return Task.FromResult(answers.Dequeue()); }, TimeSpan.FromSeconds(30), 3);
        string? wrong = null;
        for (var second = 0; second <= 210 && wrong is null; second += 10)
        {
            wrong = health.Look(TimeSpan.FromSeconds(second));
            // its answer comes from another thread; the clock of the test stands still for it
            for (var i = 0; i < 200 && health.IsAsking; i++) await Task.Delay(10);
        }
        Assert.Equal(6, asked);
        Assert.Contains("3 times in a row", wrong);
        Assert.EndsWith("exit 7", wrong);
    }

    [Theory]
    [InlineData(RecycleWatch.Memory, 11, true, 0)]
    [InlineData(RecycleWatch.Health, 1, false, 3)]    // one that never passes ends as a crash loop
    [InlineData(RecycleWatch.Memory, 1, false, 3)]
    [InlineData(RecycleWatch.Age, 1, true, 0)]
    public void ARecyclingIsNoCrash_UnlessTheStartWasYoung(string reason, int upMinutes, bool goesOn, int crashes)
    {
        foreach (var rule in (string[])[ServiceKeeper.Never, ServiceKeeper.Always])
        {
            var clock = At(12);
            var kept = new Supervised { Restart = rule };
            var keeper = new ServiceKeeper(kept, clock);
            var again = true;
            for (var i = 0; i < 3; i++)
            {
                Assert.True(again);
                clock.Pass(Min(upMinutes));
                again = keeper.Judge(asked: false, failed: true, Min(upMinutes), clock.GetUtcNow().UtcDateTime, reason);
            }
            Assert.Equal((goesOn, crashes), (again, kept.CrashesUtc.Count));
        }
    }

    [Fact]
    public void AHealthCommandThatNeverPasses_IsALoop_HoweverSlowlyItIsAsked()
    {
        var clock = At(12);
        var keeper = new ServiceKeeper(new Supervised { Restart = ServiceKeeper.Never }, clock);
        bool Recycle(bool wasWell)
        {
            clock.Pass(Min(30));
            return keeper.Judge(asked: false, failed: true, Min(30), clock.GetUtcNow().UtcDateTime, RecycleWatch.Health, wasWell);
        }
        Assert.True(Recycle(false) && Recycle(false) && Recycle(true));
        Assert.True(Recycle(false) && Recycle(false));
        Assert.False(Recycle(false));
    }

    [Fact]
    public void TheThirdRecyclingForMemoryInADay_IsALeak_ToldOnce_UntilAPersonRestarts()
    {
        var clock = At(0);
        var run = Runner.NewRecord("x", [], new Caps(), null, null, null, "/");
        var kept = run.Supervised = new Supervised { Restart = ServiceKeeper.Never };
        var keeper = new ServiceKeeper(kept, clock);
        void Recycle(string? reason, int hours)
        {
            clock.Pass(TimeSpan.FromHours(hours));
            var now = clock.GetUtcNow().UtcDateTime;
            run.CurrentMemMb = 900;
            keeper.Judge(asked: reason is null, failed: true, TimeSpan.FromHours(hours), now, reason);
            keeper.Write(run, asked: reason is null, TimeSpan.FromHours(hours), now, reason, settledMb: 100);
        }
        Recycle(RecycleWatch.Memory, 4);
        Recycle(RecycleWatch.Age, 4);
        Recycle(RecycleWatch.Growth, 4);
        Assert.Null(kept.Leak);
        Recycle(RecycleWatch.Memory, 4);
        Assert.Equal((RecycleWatch.Memory, 200d), (kept.Leak!.Reason, kept.Leak.MbPerHour));
        var first = kept.Leak.AtUtc;
        Recycle(RecycleWatch.Memory, 4);
        Assert.Equal(first, kept.Leak.AtUtc);
        Recycle(null, 1);
        Assert.Null(kept.Leak);
        Recycle(RecycleWatch.Memory, 4);
        Assert.Null(kept.Leak);
    }

    [Theory]
    [InlineData(1, true, true)]      // a missing program behind a wrapper ends like this
    [InlineData(1, false, false)]
    [InlineData(90, true, false)]    // it was up: its own end, and the rule's word
    public async Task AFailureRightAfterARecycling_IsTriedAgain_WithTheRuleNever(int seconds, bool failed, bool again)
    {
        var (run, keeper, clock) = Kept();
        Recycle(run, keeper, clock, hours: 1);
        Assert.Null(await keeper.NextStart(run, null, default));
        bool End()
        {
            clock.Pass(TimeSpan.FromSeconds(seconds));
            return keeper.Judge(asked: false, failed, TimeSpan.FromSeconds(seconds), clock.GetUtcNow().UtcDateTime);
        }
        Assert.Equal(again, End());
        // still owed after the first try, and no more than a crash loop's three
        if (again) Assert.Equal((true, false), (End(), End()));
    }

    [Fact]
    public async Task AStopBeforeTheNextStart_LeavesTheReportAsItWasBeforeTheRecycling()
    {
        using var home = new TempDir();
        var before = Environment.GetEnvironmentVariable("TMAN_HOME");
        Environment.SetEnvironmentVariable("TMAN_HOME", home.Path);
        try
        {
            var (run, keeper, clock) = Kept();
            for (var i = 0; i < 2; i++)
            {
                Recycle(run, keeper, clock, hours: 1);
                Assert.Null(await keeper.NextStart(run, null, default));
            }
            var second = run.Supervised!.LastRecycle;
            Recycle(run, keeper, clock, hours: 1);
            Assert.NotNull(run.Supervised.Leak);
            using var stopped = new CancellationTokenSource();
            stopped.Cancel();
            Assert.NotNull(await keeper.NextStart(run, null, stopped.Token));
            Assert.Equal((2, second, null), (run.Supervised.Recycles, run.Supervised.LastRecycle, run.Supervised.Leak));
        }
        finally { Environment.SetEnvironmentVariable("TMAN_HOME", before); }
    }

    static (RunRecord, ServiceKeeper, HandClock) Kept()
    {
        var clock = At(0);
        var run = Runner.NewRecord("x", [], new Caps(), null, null, null, "/");
        run.Supervised = new Supervised { Restart = ServiceKeeper.Never };
        return (run, new ServiceKeeper(run.Supervised, clock), clock);
    }

    static void Recycle(RunRecord run, ServiceKeeper keeper, HandClock clock, int hours)
    {
        var ran = TimeSpan.FromHours(hours);
        clock.Pass(ran);
        run.CurrentMemMb = 900;
        Assert.True(keeper.Judge(asked: false, failed: true, ran, clock.GetUtcNow().UtcDateTime, RecycleWatch.Memory));
        keeper.Write(run, asked: false, ran, clock.GetUtcNow().UtcDateTime, RecycleWatch.Memory, settledMb: 100);
    }

    [Theory]
    [InlineData("recycle-after", "10s")]
    [InlineData("recycle-mem", "0")]
    [InlineData("recycle-growth", "50")]
    [InlineData("recycle-growth", "-5%")]
    [InlineData("recycle-stall", "soon")]
    [InlineData("health", " ")]
    [InlineData("health-fails", "0")]
    [InlineData("recycle-window", "02:00")]
    [InlineData("recycle-window", "02:00-02:00")]
    [InlineData("recycle-window", "02:00-25:00")]
    public void AValueThatCannotBeRead_IsRefused(string key, string value) =>
        Assert.Contains($"bad --{key}", Assert.Throws<FormatException>(() => RecycleRules.With(new RecycleRules(), key, value, "--" + key)).Message);

    [Fact]
    public void SettingsThatCouldNeverAct_AreRefused()
    {
        Assert.Null(new RecycleRules().Checked(service: false));
        Assert.Throws<FormatException>(() => new RecycleRules { MemMb = 1 }.Checked(service: false));
        Assert.Throws<FormatException>(() => new RecycleRules { HealthFails = 2 }.Checked(service: true));
        Assert.Throws<FormatException>(() => new RecycleRules { MemMb = 1, Wait = Min(1) }.Checked(service: true));
        Assert.NotNull(new RecycleRules { After = Min(60), Wait = Min(1) }.Checked(service: true));
    }

    [Fact]
    public void AFlagGoesBeforeTheAliassOwnSetting_OneByOne()
    {
        var alias = new RecycleRules { After = Min(60), MemMb = 500 };
        Assert.Equal(new RecycleRules { After = Min(60), MemMb = 900 }, new RecycleRules { MemMb = 900 }.Over(alias));
        // each setting is merged: one that is forgotten would be dropped in silence
        var all = new RecycleRules
        {
            After = Min(1), MemMb = 1, Growth = 1, Stall = Min(1), Health = "x", HealthEvery = Min(1), HealthFails = 1, Window = DailyWindow.Parse("1:00-2:00"), Wait = Min(1),
        };
        Assert.Equal(all, new RecycleRules().Over(all));
        Assert.All(typeof(RecycleRules).GetProperties().Where(p => p.CanWrite), p => Assert.NotNull(p.GetValue(all)));
    }
}

/// <summary>Services that are recycled: real programs, the steps of tests/Statewalk/models/service-restart.kdl.</summary>
[Collection("cwd")]
[Trait("Tier", "long")]
public class ServiceRecycleTests : IDisposable
{
    readonly TempDir _home = new();
    readonly TempDir _dir = new();
    readonly string? _prevHome = Environment.GetEnvironmentVariable("TMAN_HOME");
    readonly string? _prevParent = Environment.GetEnvironmentVariable(Runner.ParentIdEnvVar);

    public ServiceRecycleTests()
    {
        Environment.SetEnvironmentVariable("TMAN_HOME", _home.Path);
        Environment.SetEnvironmentVariable(Runner.ParentIdEnvVar, null);
    }

    public void Dispose()
    {
        ServiceKeeper.TimesForTest = null;
        RecycleWatch.TimesForTest = null;
        Environment.SetEnvironmentVariable("TMAN_HOME", _prevHome);
        Environment.SetEnvironmentVariable(Runner.ParentIdEnvVar, _prevParent);
        _home.Dispose();
        _dir.Dispose();
    }

    string Starts => Path.Combine(_dir.Path, "starts");
    string[] Started => File.Exists(Starts) ? File.ReadAllLines(Starts) : [];
    string StaysUp => $"echo start >> {Starts}; while :; do sleep 0.1; done";

    static Task<int> Serve(string command, RecycleRules rules, double graceSeconds = 3) =>
        Program.GatedRun("sh", ["-c", command], new Caps { StopGrace = TimeSpan.FromSeconds(graceSeconds) }, "svc", null,
            replace: false, Directory.GetCurrentDirectory(), service: true, recycle: rules);

    static async Task<RunRecord> When(Func<RunRecord, bool> isSo, string what)
    {
        for (var i = 0; i < 400; i++)
        {
            if (Store.LoadAll().FirstOrDefault(isSo) is { } r) return r;
            await Task.Delay(50);
        }
        throw new TimeoutException($"never {what}");
    }

    static JsonElement Supervised(RunRecord r) =>
        JsonDocument.Parse(JsonReport.Runs([r], [r])).RootElement.GetProperty("runs")[0].GetProperty("supervised").Clone();

    [UnixFact("runs a shell")]
    public async Task AnOldService_IsStartedAnew_InTheSameRun_AndItsReportSaysSo()
    {
        RecycleWatch.TimesForTest = RecycleWatch.Times.Default with { Settled = TimeSpan.Zero };
        // busy all the time, and nothing to wait for
        var run = Serve(StaysUp, new RecycleRules { After = TimeSpan.FromSeconds(3), Wait = TimeSpan.Zero });
        var second = await When(r => r is { Pid: > 0, Supervised: { Recycles: 1, LastRecycle.MemAfterMb: not null } }, "recycled");
        var json = Supervised(second);
        Assert.Equal(("running", 0, 1, 0), (json.GetProperty("state").GetString(), json.GetProperty("restarts").GetInt32(),
            json.GetProperty("recycles").GetInt32(), json.GetProperty("crashes").GetInt32()));
        Assert.Equal("age", json.GetProperty("lastRecycle").GetProperty("reason").GetString());
        Assert.StartsWith("recycled: ", json.GetProperty("lastExit").GetProperty("reason").GetString());
        Assert.Equal(JsonValueKind.Null, json.GetProperty("leak").ValueKind);
        Assert.Equal(0, await Program.Main(["kill", second.Id]));
        Assert.Equal(Runner.ExitStoppedByTman, await run);
        Assert.Single(Store.LoadAll());
        Assert.Equal("stopped", ServiceKeeper.StateOf(Store.Load(second.Id)!));
    }

    [UnixFact("runs a shell")]
    public async Task AHealthCommandThatNeverPasses_EndsTheRunAsACrashLoop()
    {
        ServiceKeeper.TimesForTest = ServiceKeeper.Times.Default with { First = TimeSpan.FromSeconds(0.2), Most = TimeSpan.FromSeconds(0.2) };
        await Serve(StaysUp, new RecycleRules { Health = "exit 9", HealthEvery = TimeSpan.FromSeconds(4), HealthFails = 1 });
        Assert.Equal(3, Started.Length);
        var ended = Assert.Single(Store.LoadAll());
        Assert.Equal("crash-looping", ServiceKeeper.StateOf(ended));
        Assert.EndsWith("exit 9", ended.Supervised!.LastExit!.Reason);
    }

    [UnixFact("runs a shell")]
    public async Task ASilentService_IsRecycled_WithItsRestartRuleNever()
    {
        ServiceKeeper.TimesForTest = ServiceKeeper.Times.Default with { Stable = TimeSpan.Zero };
        var run = Serve($"echo start >> {Starts}; exec sleep 60", new RecycleRules { Stall = TimeSpan.FromSeconds(2) });
        var second = await When(r => r is { Pid: > 0, Supervised.Recycles: 1 }, "recycled");
        Assert.Equal((RecycleWatch.Stall, 0), (second.Supervised!.LastRecycle!.Reason, second.Supervised.CrashesUtc.Count));
        Assert.Equal(0, await Program.Main(["kill", "--now", second.Id]));
        await run;
    }

    [UnixFact("ignores SIGTERM in a shell")]
    public async Task AStopGivenWhileItIsRecycled_Wins()
    {
        var run = Serve("trap '' TERM; " + StaysUp, new RecycleRules { After = TimeSpan.FromSeconds(2), Wait = TimeSpan.Zero }, graceSeconds: 60);
        var going = await When(r => ServiceKeeper.StateOf(r) == "recycling", "recycling");
        Assert.True(going.Pid > 0);
        Assert.Equal(0, await Program.Main(["kill", "--now", going.Id]));
        Assert.Equal(Runner.ExitStoppedByTman, await run);
        Assert.Single(Started);
        var ended = Store.Load(going.Id)!;
        Assert.Equal(("stopped", 0), (ServiceKeeper.StateOf(ended), ended.Supervised!.Recycles));
        Assert.Null(ended.Supervised.LastRecycle);
    }

    [UnixTheory("runs a shell")]
    [InlineData("exit 0", 20, null)]
    [InlineData("exit 4", 20, "exit 4")]
    [InlineData("sleep 60", 1, "no answer within 1s")]
    [InlineData("sleep 60 & exit 0", 20, null)]    // what it leaves behind holds its output, and is not waited for
    [InlineData("head -c 1000000 /dev/zero", 20, null)]
    public async Task TheHealthCommandIsJudgedByItsExit(string command, int seconds, string? wrong) =>
        Assert.Equal(wrong, await HealthCheck.Ask(command, _dir.Path, "a1", TimeSpan.FromSeconds(seconds), default));

    [WindowsFact("cmd.exe takes the line as it is written")]
    public async Task OnWindowsTheHealthCommandIsCmds()
    {
        Assert.Null(await HealthCheck.Ask("if \"a b\"==\"a b\" (exit 0) else (exit 5)", _dir.Path, "a1", TimeSpan.FromSeconds(20), default));
        Assert.Equal("exit 5", await HealthCheck.Ask("exit 5", _dir.Path, "a1", TimeSpan.FromSeconds(20), default));
    }

    [UnixFact("runs a shell")]
    public async Task AStartThatFailsAfterARecycling_IsTriedAgain_WithTheRuleNever()
    {
        ServiceKeeper.TimesForTest = ServiceKeeper.Times.Default with { First = TimeSpan.FromSeconds(5), Most = TimeSpan.FromSeconds(5) };
        var program = Path.Combine(_dir.Path, "program");
        void Install()
        {
            File.WriteAllText(program + ".new", $"#!/bin/sh\n{StaysUp}\n");
            File.SetUnixFileMode(program + ".new", UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.Move(program + ".new", program);
        }
        Install();
        var run = Program.GatedRun(program, [], new Caps { StopGrace = TimeSpan.FromSeconds(3) }, "svc", null, replace: false, _dir.Path, service: true,
            recycle: new RecycleRules { After = TimeSpan.FromSeconds(3), Wait = TimeSpan.Zero });
        await When(r => r.Pid > 0 && Started.Length == 1, "up");
        File.Delete(program);
        var failed = await When(r => r.Supervised?.LastExit?.Reason.StartsWith("cannot start") == true, "failed to start");
        Assert.Equal(("waiting-to-restart", 1), (ServiceKeeper.StateOf(failed), failed.Supervised!.CrashesUtc.Count));
        Install();
        var up = await When(r => r is { Pid: > 0, Supervised.Restarts: >= 2 }, "up again");
        Assert.Equal(1, up.Supervised!.Recycles);
        Assert.Equal(0, await Program.Main(["kill", "--now", up.Id]));
        await run;
    }

    [UnixFact("ignores SIGTERM in a shell")]
    public async Task ARestartAPersonAsksForWhileItIsRecycled_IsGiven_AndIsNoRecycling()
    {
        var once = Path.Combine(_dir.Path, "once");
        // only the first start gets old
        var run = Serve($"[ -e {once} ] || trap '' TERM; touch {once}; " + StaysUp, new RecycleRules { After = TimeSpan.FromSeconds(2), Wait = TimeSpan.Zero });
        var going = await When(r => ServiceKeeper.StateOf(r) == "recycling", "recycling");
        Assert.Equal(0, await Program.Main(["restart", going.Id]));
        var up = Store.Load(going.Id)!;
        Assert.Equal((1, 0), (up.Supervised!.Restarts, up.Supervised.Recycles));
        Assert.Equal(0, await Program.Main(["kill", "--now", going.Id]));
        await run;
    }

    [Fact]
    public void AnAliasTakesTheSameWords()
    {
        TmanConfig Read(string body)
        {
            File.WriteAllText(Path.Combine(_dir.Path, ".tman.kdl"), $"alias \"web\" {{\n command \"x\"\n {body}\n}}\n");
            return Config.Load(_dir.Path)!;
        }
        var rules = Read("service true\n recycle-after \"24h\"\n recycle-mem \"1g\"\n health \"curl -f localhost\"\n recycle-window \"02:00-05:00\"").Aliases["web"].Recycle!;
        Assert.Equal((TimeSpan.FromHours(24), 1024L, "curl -f localhost"), (rules.After, rules.MemMb, rules.Health));
        Assert.Contains("service", Assert.Throws<FormatException>(() => Read("recycle-mem \"1g\"")).Message);
        Assert.Null(Read("service true").Aliases["web"].Recycle);
    }
}
