using System.Text.Json;
using Tman;
using Xunit;

namespace Tman.Tests;

/// <summary>Whose room would be taken back while memory is short, and that saying so changes nothing.</summary>
[Collection("cwd")]
[Trait("Tier", "long")]
public class TakeBackTests : IDisposable
{
    static readonly DateTime T0 = new(2026, 12, 25, 12, 0, 0, DateTimeKind.Utc);
    readonly TempDir _home = new();
    readonly string? _prevHome = Environment.GetEnvironmentVariable("TMAN_HOME");
    readonly string? _prevParent = Environment.GetEnvironmentVariable(Runner.ParentIdEnvVar);

    public TakeBackTests()
    {
        Environment.SetEnvironmentVariable("TMAN_HOME", _home.Path);
        Environment.SetEnvironmentVariable(Runner.ParentIdEnvVar, null);
        Store.EnsureDirs();
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("TMAN_HOME", _prevHome);
        Environment.SetEnvironmentVariable(Runner.ParentIdEnvVar, _prevParent);
        _home.Dispose();
    }

    static RunRecord Run(string id, long held, double cpu = 100, string? kind = "test", string? agent = "a", Action<RunRecord>? but = null)
    {
        var labels = new SortedDictionary<string, string>(StringComparer.Ordinal);
        if (kind is not null) labels["kind"] = kind;
        if (agent is not null) labels["agent"] = agent;
        var r = new RunRecord
        {
            Id = id, Command = "x", Args = [], State = RunState.Running, AdmittedUtc = T0.AddMinutes(-5), Labels = labels,
            MemNeedNowMb = held, CpuSeconds = cpu,
        };
        but?.Invoke(r);
        return r;
    }

    static PressureState Short(long expected = 10_000, long limit = 10_000)
    {
        var s = new PressureState { ExpectedMb = expected, LimitMb = limit };
        s.Floor.State = Gate.Phase.Closed;
        return s;
    }

    /// <summary>The floor is shut, and jobs wait on memory as well.</summary>
    static PressureState Waiting()
    {
        var s = Short();
        s.Memory = true;
        return s;
    }

    static readonly Config.Switches Observing = new(TakeBack: Config.Switch.Observe), Off = new(TakeBack: Config.Switch.Off);

    static string? Chosen(long shortMb, params RunRecord[] runs) => TakeBack.Choose(runs, [], shortMb)?.Run.Id;

    JsonElement[] Lines() => File.Exists(Path.Combine(_home.Path, Watcher.LogName))
        ? [.. File.ReadAllLines(Path.Combine(_home.Path, Watcher.LogName)).Select(l => JsonDocument.Parse(l).RootElement)] : [];

    [Fact]
    public void OfTheRunsThatHoldEnough_TheOneThatWorkedLeast_ElseTheLargest_AndAMergeBatchLast()
    {
        Assert.Equal("little", Chosen(1000, Run("much", 4000, cpu: 900), Run("little", 1000, cpu: 50), Run("small", 999, cpu: 1)));
        Assert.Equal("large", Chosen(5000, Run("large", 4000, cpu: 900), Run("little", 1000, cpu: 50)));
        Assert.Equal("agent", Chosen(1000, Run("batch", 4000, cpu: 1, kind: "ci"), Run("agent", 500, cpu: 900)));
        Assert.Equal("batch", Chosen(1000, Run("batch", 4000, kind: "ci")));
        Assert.Null(Chosen(1000, Run("tiny", TakeBack.WorthMb - 1)));
    }

    public static TheoryData<string, Action<RunRecord>> Never => new()
    {
        { "a hold", r => r.Hold = true },
        { "a service", r => r.Service = true },
        { "waiting", r => r.State = RunState.Queued },
        { "ended", r => r.State = RunState.Exited },
        { "not booked", r => r.AdmittedUtc = null },
        { "nested", r => r.ParentId = "p" },
        { "exclusive", r => r.Exclusive = true },
        { "asked to be reserved for", r => r.Reserve = true },
        { "reserved for", r => r.ReservedUtc = T0 },
        { "started now by the user", r => r.StartNowGranted = true },
        { "being killed already", r => r.KillRequested = true },
        { "a build", r => r.Labels!["kind"] = "build" },
        { "of no known kind", r => r.Labels!.Remove("kind") },
        { "nobody's agent", r => r.Labels!.Remove("agent") },
    };

    [Theory]
    [MemberData(nameof(Never))]
    public void NeverNamed(string what, Action<RunRecord> but)
    {
        Assert.Equal("r", Chosen(1000, Run("r", 4000)));
        Assert.True(Chosen(1000, Run("r", 4000, but: but)) is null, what);
    }

    [Fact]
    public void NamesOneEveryHalfMinute_UntilTheyCoverIt_AndBeginsAgainWithTheNextShortage()
    {
        RunRecord[] runs = [Run("a", 600, cpu: 1), Run("b", 600, cpu: 2), Run("c", 600, cpu: 3)];
        var s = Short(); // 1,000 MB over what it is to come down to
        for (var t = 0; t <= 120; t += 5) TakeBack.See(s, runs, Observing, T0.AddSeconds(t));

        var lines = Lines();
        Assert.Equal(["a", "b"], lines.Select(l => l.GetProperty("run").GetString()));
        Assert.Equal([1000, 400], lines.Select(l => l.GetProperty("shortMb").GetInt64()));
        Assert.Equal(TimeSpan.FromSeconds(30), lines[1].GetProperty("at").GetDateTime() - lines[0].GetProperty("at").GetDateTime());
        Assert.All(lines, l => Assert.Equal(("take-back", "would ask", false), (l.GetProperty("gate").GetString(), l.GetProperty("event").GetString(), l.GetProperty("enforced").GetBoolean())));

        s.Floor.State = Gate.Phase.Reopening;
        TakeBack.See(s, runs, Observing, T0.AddSeconds(125));
        Assert.Null(s.Shortage);
        s.Floor.State = Gate.Phase.Closed;
        TakeBack.See(s, runs, Observing, T0.AddSeconds(130));
        Assert.Equal("a", Lines()[^1].GetProperty("run").GetString());
        // nothing was done to any of them
        Assert.All(runs, r => Assert.True(r is { State: RunState.Running, KillRequested: false, KillReason: null }));
    }

    [Fact]
    public void ANamedRunThatEnded_CoversNothingMore()
    {
        RunRecord a = Run("a", 1000, cpu: 1), b = Run("b", 600, cpu: 2);
        var s = Short(); // 1,000 MB over what it is to come down to: a covers it alone
        TakeBack.See(s, [a, b], Observing, T0);
        TakeBack.See(s, [a, b], Observing, T0.AddSeconds(40));
        Assert.Equal(["a"], Lines().Select(l => l.GetProperty("run").GetString()));

        // a ends and its memory is out of the sum, but others have grown: still 600 MB over
        s.ExpectedMb = 9_600;
        TakeBack.See(s, [b], Observing, T0.AddSeconds(80));
        Assert.Equal(["a", "b"], Lines().Select(l => l.GetProperty("run").GetString()));
        Assert.Equal(600, Lines()[^1].GetProperty("shortMb").GetInt64());
    }

    [Fact]
    public void OneThatKeepsACountedSlotWouldBeStopped_AndNobodyToNameIsSaidOnce()
    {
        TakeBack.See(Short(), [Run("db", 4000, but: r => r.AdmittedSlots = 1)], Observing, T0);
        Assert.Equal("would stop", Lines()[^1].GetProperty("event").GetString());

        var s = Short();
        for (var t = 0; t <= 120; t += 5) TakeBack.See(s, [], Observing, T0.AddSeconds(t));
        Assert.Equal(1, Lines().Count(l => l.GetProperty("event").GetString() == "nobody"));
    }

    [Fact]
    public void SaysNothing_WhileMemoryIsEnough_OrItIsOff()
    {
        TakeBack.See(new PressureState { ExpectedMb = 100, LimitMb = 10_000 }, [Run("r", 4000)], Observing, T0);
        TakeBack.See(Short(), [Run("r", 4000)], Off, T0);
        Assert.Empty(Lines());

        _home.WriteFile("tman.kdl", "scheduler {\n    take-back \"off\"\n}\n");
        Assert.Equal(Config.Switch.Off, Config.MachineSwitches().TakeBack);
        _home.WriteFile("tman.kdl", "scheduler {\n    take-back \"on\"\n}\n");
        Assert.Contains("expected off, observe, ask, stop or pause", Assert.Throws<FormatException>(() => Config.MachineSwitches()).Message);
        _home.WriteFile("tman.kdl", "");
        Assert.Equal(Config.Switch.Observe, Config.MachineSwitches().TakeBack);
    }

    // ── take-back "ask" ──────────────────────────────────────────────────────────────────────

    static readonly Config.Switches Asking = new(TakeBack: Config.Switch.On, TakeBackRepos: new HashSet<string> { "mine" });

    /// <summary>A run of an agent, in a listed repository, that this test process stands for and which says it follows its file.</summary>
    static RunRecord Follower(string id, long held, double cpu = 100, Action<RunRecord>? but = null)
    {
        var r = Run(id, held, cpu, but: but);
        (r.Labels!["by"], r.Labels["repo"], r.Pid) = ("agent", "mine", Environment.ProcessId);
        SaysItFollows(id, Environment.ProcessId, ProcUtil.OwnStart().Ticks);
        return r;
    }

    static void SaysItFollows(string id, int pid, long? ticks) =>
        File.WriteAllText(Store.MarkerPath(id + RoomFile.FollowsExtension), $"{{\"pid\":{pid},\"startTicks\":{ticks ?? 0}}}");

    string?[] Events() => [.. Lines().Select(l => l.GetProperty("event").GetString())];

    [Fact]
    public void Asked_ThenItsRoomBackAtTheEndOfTheShortage_WhoeverAskedIt_AndNotAskedAgainAtOnce()
    {
        if (!OperatingSystem.IsLinux()) return; // only there does a runner say that it follows
        var r = Follower("r", 4000);
        TakeBack.See(Short(), [r], Asking, T0);
        Assert.Equal((T0, (DateTime?)null, 4000L), (RoomFile.Read("r")!.AskedUtc!.Value, RoomFile.Read("r")!.GivenUtc, RoomFile.Read("r")!.HeldMb));
        var said = JsonDocument.Parse(File.ReadAllText(RoomFile.PathFor("r"))).RootElement;
        Assert.Equal((0, 0, false), (said.GetProperty("cores").GetInt32(), said.GetProperty("memMb").GetInt32(), said.GetProperty("now").GetBoolean()));

        // another watcher, which remembers nothing, finds memory enough
        r.MemNeedNowMb = 50;
        TakeBack.See(new PressureState { ExpectedMb = 100, LimitMb = 10_000 }, [r], Asking, T0.AddSeconds(60));
        Assert.Equal((null, T0.AddSeconds(60)), (RoomFile.Read("r")!.AskedUtc, RoomFile.Read("r")!.GivenUtc!.Value));
        Assert.False(JsonDocument.Parse(File.ReadAllText(RoomFile.PathFor("r"))).RootElement.TryGetProperty("cores", out _));
        Assert.Equal(["asked", "room back"], Events());

        r.MemNeedNowMb = 4000;
        TakeBack.See(Short(), [r], Asking, T0.AddSeconds(70));
        Assert.Null(RoomFile.Read("r")!.AskedUtc);
        TakeBack.See(Short(), [r], Asking, T0.AddSeconds(60) + RoomFile.Rest);
        Assert.NotNull(RoomFile.Read("r")!.AskedUtc);
    }

    [Fact]
    public void SwitchedOff_ItGivesTheRoomBack()
    {
        var r = Run("r", 4000);
        foreach (var off in new[] { Observing, Off })
        {
            RoomFile.Ask("r", 4000, T0);
            TakeBack.See(Short(), [r], off, T0.AddSeconds(5));
            Assert.Null(RoomFile.Read("r")!.AskedUtc);
        }
    }

    public static TheoryData<string, Action<RunRecord>> NotAskable => new()
    {
        { "the user's own", r => r.Labels!.Remove("by") },
        { "of another repository", r => r.Labels!["repo"] = "other" },
        { "with a counted slot", r => r.AdmittedSlots = 1 },
        { "its owner on this side waits for it", r => r.OuterId = "owner" },
        { "its owner on the other side waits for it", r => r.OuterId = Nesting.PeerPrefix + "x" },
        { "proven within a live run", r => r.ProvenWithin = "owner" },
        { "reserved for", r => r.ReservedUtc = T0 },
        { "a hold", r => r.Hold = true },
        { "an e2e run", r => r.Labels!["kind"] = "e2e" },
        { "nobody follows", r => File.Delete(Store.MarkerPath(r.Id + RoomFile.FollowsExtension)) },
        { "the follower's pid is another process now", r => SaysItFollows(r.Id, Environment.ProcessId, 1) },
        { "the follower is not of this run", r => r.Pid = int.MaxValue },
    };

    [Theory]
    [MemberData(nameof(NotAskable))]
    public void LeftAlone(string what, Action<RunRecord> but)
    {
        if (!OperatingSystem.IsLinux()) return;
        var owner = Run("owner", 10, kind: "build");
        TakeBack.See(Short(), [Follower("ok", 4000), owner], Asking, T0);
        Assert.NotNull(RoomFile.Read("ok"));

        var r = Follower("r", 4000);
        but(r);
        TakeBack.See(Short(), [r, owner], Asking, T0);
        Assert.True(RoomFile.Read("r") is null, what);
        var line = Lines()[^1];
        Assert.Equal("nobody", line.GetProperty("event").GetString());
        Assert.Equal(10, line.GetProperty("heldByKind").GetProperty("build").GetInt64());
    }

    [Fact]
    public void OneThatGivesNoAnswer_IsWaitedForNoMore_AndAnotherIsAsked()
    {
        if (!OperatingSystem.IsLinux()) return;
        RunRecord a = Follower("a", 4000, cpu: 1), b = Follower("b", 4000, cpu: 2);
        var s = Short();
        TakeBack.See(s, [a, b], Asking, T0);
        TakeBack.See(s, [a, b], Asking, T0.AddSeconds(115));
        Assert.Equal(["asked"], Events());
        TakeBack.See(s, [a, b], Asking, T0 + TakeBack.PieceTime);
        Assert.Equal(["asked", "no answer", "asked"], Events());
        Assert.NotNull(RoomFile.Read("b"));
    }

    // ── take-back "pause": who may be held still. That a run is, and goes on, PauseRunTests shows on real ones ──

    static readonly Config.Switches Pausing = Asking with { TakeBackStops = true, TakeBackPauses = true, Pressure = Config.Switch.On, Floor = Config.Switch.On };

    /// <summary>A run that grows and could be paused, but for its process: this one sits in a group with others, so the pause itself is refused.</summary>
    static RunRecord Growing(string id, double cpu = 100, Action<RunRecord>? but = null) =>
        Follower(id, 4000, cpu, r => { (r.MemGrowthNowMbPerMin, r.EndsAPause) = (500, true); but?.Invoke(r); });

    /// <summary>The same as a build, which is never asked for its room: a run that was asked is not paused as well.</summary>
    static RunRecord Building(string id) => Growing(id, but: r => r.Labels!["kind"] = "build");

    /// <summary>The runs a pause was tried on, in that order.</summary>
    string[] Tried(Config.Switches on, params RunRecord[] runs)
    {
        TakeBack.See(Short(), runs, on, T0);
        return [.. Lines().Where(l => l.GetProperty("event").GetString() is "paused" or "not paused").Select(l => l.GetProperty("run").GetString()!)];
    }

    [Fact]
    public void ThePauseTakesTheOneThatWorkedLeast_AndAMergeBatchLast()
    {
        if (!OperatingSystem.IsLinux()) return;
        Assert.Equal(["little", "much", "batch"], Tried(Pausing, Growing("batch", cpu: 1, r => r.Labels!["kind"] = "ci"), Growing("much", cpu: 900), Growing("little", cpu: 50)));
        Assert.All(new[] { "little", "much", "batch" }, id => Assert.Null(Pause.Since(id)));
    }

    [Fact]
    public void ABuildIsHeld_ThoughItFollowsNoFile()
    {
        if (!OperatingSystem.IsLinux()) return;
        var build = Growing("build", but: r => r.Labels!["kind"] = "build");
        File.Delete(Store.MarkerPath("build" + RoomFile.FollowsExtension));
        Assert.Equal(["build"], Tried(Pausing, build));
    }

    public static TheoryData<string, Action<RunRecord>> NotPausable => new()
    {
        { "it does not grow", r => r.MemGrowthNowMbPerMin = 0 },
        { "nothing says how it grows", r => r.MemGrowthNowMbPerMin = null },
        { "an older tman runs it, which ends no pause", r => r.EndsAPause = null },
        { "the user's own", r => r.Labels!.Remove("by") },
        { "of another repository", r => r.Labels!["repo"] = "other" },
        { "an e2e run", r => r.Labels!["kind"] = "e2e" },
        { "a service", r => r.Service = true },
        { "a hold", r => r.Hold = true },
        { "reserved for", r => r.ReservedUtc = T0 },
        { "with a counted slot", r => r.AdmittedSlots = 1 },
        { "its owner waits for it", r => r.OuterId = Nesting.PeerPrefix + "x" },
        { "it went on a moment ago", r => r.PauseEndedUtc = T0.AddMinutes(-1) },
        { "it is to stop", r => StopOrder.Give(r.Id, "x") },
    };

    [Fact]
    public void ARunWithACountedSlotSomewhereInsideIt_IsNotPaused()
    {
        if (!OperatingSystem.IsLinux()) return;
        var (step, inner) = (Run("step", 10, but: r => r.ParentId = "outer"), Run("inner", 10, but: r => (r.ParentId, r.AdmittedSlots) = ("step", 1)));
        Assert.Empty(Tried(Pausing, Building("outer"), step, inner));
        inner.AdmittedSlots = null;
        Assert.Equal(["outer"], Tried(Pausing, Building("outer"), step, inner));
    }

    [Fact]
    public void ARunThatCouldNotBeHeld_IsLeftAloneForAMinute()
    {
        if (!OperatingSystem.IsLinux()) return;
        var s = Short();
        TakeBack.See(s, [Building("r")], Pausing, T0);
        TakeBack.See(s, [Building("r")], Pausing, T0.AddSeconds(59));
        Assert.Equal(T0, s.Shortage!.NotPaused["r"]);
        TakeBack.See(s, [Building("r")], Pausing, T0.AddSeconds(61));
        Assert.Equal(T0.AddSeconds(61), s.Shortage.NotPaused["r"]);
    }

    [Theory]
    [MemberData(nameof(NotPausable))]
    public void NotPaused(string what, Action<RunRecord> but)
    {
        if (!OperatingSystem.IsLinux()) return;
        var r = Growing("r");
        but(r);
        Assert.True(Tried(Pausing, r) is [], what);
    }

    [Fact]
    public void ATestWhoseRunnerKnowsOfNoPause_IsNotPaused()
    {
        if (!OperatingSystem.IsLinux()) return;
        var r = Growing("r");
        File.Delete(Store.MarkerPath("r" + RoomFile.FollowsExtension));
        Assert.Empty(Tried(Pausing, r));
    }

    [Fact]
    public void WhereItOnlyStops_NothingIsPaused()
    {
        if (!OperatingSystem.IsLinux()) return;
        Assert.Empty(Tried(Stopping, Growing("r")));
    }

    [Fact]
    public void WhileARunStandsStill_NobodyElseIsAsked_AndNothingStartsByMeasuredRoom()
    {
        if (!OperatingSystem.IsLinux()) return;
        var still = Growing("still");
        File.WriteAllText(Store.MarkerPath("still" + Pause.Extension), T0.ToString("o"));
        var s = Short();
        TakeBack.See(s, [still, Follower("other", 3000)], Pausing, T0);
        Assert.Equal(["still"], s.Paused);
        Assert.Null(RoomFile.Read("other"));

        s.Floor.State = Gate.Phase.Open;
        var room = Measured.RoomOf(new NamedQueue("q", 8, 32_000, TimeSpan.FromHours(1), 1, 1024), [], s, new Host.Usage(1, 1000), 0.05, T0);
        Assert.Contains("stands still", room.Closed);
    }

    // ── take-back "stop" ─────────────────────────────────────────────────────────────────────

    static readonly Config.Switches Stopping = Asking with { TakeBackStops = true, Pressure = Config.Switch.On, Floor = Config.Switch.On };

    string?[] Stops() => File.Exists(Path.Combine(_home.Path, StopOrder.LogName))
        ? [.. File.ReadAllLines(Path.Combine(_home.Path, StopOrder.LogName)).Select(l => JsonDocument.Parse(l).RootElement).Select(l => $"{l.GetProperty("event")} {l.GetProperty("run")}")] : [];

    /// <summary>r is asked at T0, gives no answer, and the watcher looks again when its time is up.</summary>
    static RunRecord Unanswered(Config.Switches on, Action<RunRecord>? then = null, params RunRecord[] others)
    {
        var r = Follower("r", 4000, but: x => x.CanGoOnLater = true);
        var s = Waiting();
        TakeBack.See(s, [r, .. others], on, T0);
        Assert.NotNull(RoomFile.Read("r")!.AskedUtc);
        then?.Invoke(r);
        TakeBack.See(s, [r, .. others], on, T0 + TakeBack.PieceTime);
        return r;
    }

    [Fact]
    public void OneThatGivesNoAnswer_IsStopped_BeforeAnotherIsAsked_AndTheLogSaysSoFirst()
    {
        if (!OperatingSystem.IsLinux()) return;
        var other = Follower("other", 3000, cpu: 900, but: x => x.CanGoOnLater = true);
        Unanswered(Stopping, null, other);
        Assert.NotNull(StopOrder.Read("r"));
        Assert.Equal(["stopping r"], Stops());
        Assert.Equal(["asked", "no answer", "stopped"], Events());
        Assert.Null(RoomFile.Read("other"));
    }

    public static TheoryData<string, Action<RunRecord>> NotStoppable => new()
    {
        { "stopped twice already", r => r.Stops = StopOrder.Most },
        { "its tman cannot take it back into line", r => r.CanGoOnLater = null },
        { "nobody follows any more: the tests are over", r => File.Delete(Store.MarkerPath(r.Id + RoomFile.FollowsExtension)) },
        { "it gave its room", r => r.MemNeedNowMb = 1000 },
        { "it is being killed", r => r.KillRequested = true },
        { "its owner waits for it", r => r.OuterId = Nesting.PeerPrefix + "x" },
        { "it has its room again", r => RoomFile.GiveBack(r.Id, T0.AddSeconds(60)) },
    };

    [Theory]
    [MemberData(nameof(NotStoppable))]
    public void NotStopped(string what, Action<RunRecord> then)
    {
        if (!OperatingSystem.IsLinux()) return;
        Unanswered(Stopping, then);
        Assert.True(StopOrder.Read("r") is null, what);
        Assert.Empty(Stops());
    }

    [Fact]
    public void NothingIsStopped_WhereItIsOnlyAsked_OrWhereTheLineStaysOpenInAShortage()
    {
        if (!OperatingSystem.IsLinux()) return;
        foreach (var on in new[] { Asking, Stopping with { Floor = Config.Switch.Observe }, Stopping with { Pressure = Config.Switch.Observe } })
        {
            Unanswered(on);
            Assert.Null(StopOrder.Read("r"));
            RoomFile.Forget("r");
        }
        Assert.Empty(Stops());
    }

    [Fact]
    public void AShutFloorAlone_Asks_AndStopsOnlyOnceJobsWaitOnMemory()
    {
        if (!OperatingSystem.IsLinux()) return;
        var r = Follower("r", 4000, but: x => x.CanGoOnLater = true);
        var s = Short();
        TakeBack.See(s, [r], Stopping, T0);
        TakeBack.See(s, [r], Stopping, T0 + TakeBack.PieceTime);
        TakeBack.See(s, [r], Stopping, T0.AddMinutes(5));
        Assert.Equal(["asked", "no answer"], Events());
        Assert.Null(StopOrder.Read("r"));
        s.Memory = true;
        TakeBack.See(s, [r], Stopping, T0.AddMinutes(6));
        Assert.NotNull(StopOrder.Read("r"));
        Assert.Equal(["stopping r"], Stops());
    }

    /// <summary>More memory is in use than the stop line allows, though nothing waits on it yet.</summary>
    static PressureState AlmostFull()
    {
        var s = Short();
        s.OverStopLineMb = 500;
        return s;
    }

    static RunRecord Stoppable(string id, double cpu = 100) => Follower(id, 4000, cpu: cpu, but: x => x.CanGoOnLater = true);

    [Theory]
    [InlineData(9_600, null)]
    [InlineData(9_601, 1)]
    [InlineData(null, null)]
    public void TheStopLine(int? used, int? over) => Assert.Equal(over, TakeBack.OverStopLine(used, 10_000));

    [Fact]
    public void WhereMemoryIsAlmostFull_OneIsStoppedAtOnce_AndTheNextOnlyAfterItsTime()
    {
        if (!OperatingSystem.IsLinux()) return;
        RunRecord[] runs = [Stoppable("much", 900), Stoppable("little", 50)];
        var s = AlmostFull();
        TakeBack.See(s, runs, Stopping, T0);
        Assert.Equal(["stopping little"], Stops());
        TakeBack.See(s, runs, Stopping, T0 + TakeBack.AnswerTime - TimeSpan.FromSeconds(1));
        Assert.Null(StopOrder.Read("much"));
        TakeBack.See(s, runs, Stopping, T0 + TakeBack.AnswerTime);
        Assert.Equal(["stopping little", "stopping much"], Stops());
    }

    [Fact]
    public void AfterAStop_NobodyIsStoppedOrAsked_BeforeItsRoomCanHaveShown()
    {
        if (!OperatingSystem.IsLinux()) return;
        RunRecord[] runs = [Stoppable("a", 1), Stoppable("b", 2), Stoppable("c", 3)];
        var s = Short();
        TakeBack.See(s, runs, Stopping, T0);
        TakeBack.See(s, runs, Stopping, T0.AddSeconds(30));
        TakeBack.See(s, runs, Stopping, T0.AddMinutes(4)); // a gave no answer, and with a shut floor alone nobody is stopped
        Assert.Equal(["a"], s.Shortage!.Silent);
        Assert.Empty(Stops());
        var asked = Events().Count(e => e == "asked");

        s.OverStopLineMb = 500;
        TakeBack.See(s, runs, Stopping, T0.AddMinutes(6));
        Assert.Single(Stops());
        s.Memory = true;
        TakeBack.See(s, runs, Stopping, T0.AddMinutes(6).AddSeconds(29));
        s.OverStopLineMb = null;
        TakeBack.See(s, runs, Stopping, T0.AddMinutes(6).AddSeconds(29));
        Assert.Single(Stops());
        Assert.Equal(asked, Events().Count(e => e == "asked"));
    }

    [Fact]
    public void WhereMemoryIsAlmostFull_ByLittle_ARunThatFreesEnoughIsStopped_NotASmallOne()
    {
        if (!OperatingSystem.IsLinux()) return;
        var s = AlmostFull();
        s.OverStopLineMb = 10;
        var small = Stoppable("small", 1);
        small.MemNeedNowMb = 150;
        TakeBack.See(s, [small, Stoppable("large", 900)], Stopping, T0);
        Assert.Equal(["stopping large"], Stops());
    }

    [Fact]
    public void WhereMemoryIsAlmostFull_OneThatStandsStill_IsStoppedFirst()
    {
        if (!OperatingSystem.IsLinux()) return;
        File.WriteAllText(Store.MarkerPath("still" + Pause.Extension), T0.ToString("o"));
        TakeBack.See(AlmostFull(), [Stoppable("still", 900), Stoppable("little", 50)], Pausing, T0);
        Assert.Equal(["stopping still"], Stops());
    }

    [Fact]
    public void WhereMemoryIsAlmostFull_ASmallOneThatStandsStill_DoesNotGoBeforeALargeOne()
    {
        if (!OperatingSystem.IsLinux()) return;
        File.WriteAllText(Store.MarkerPath("still" + Pause.Extension), T0.ToString("o"));
        var still = Stoppable("still", 1);
        still.MemNeedNowMb = 200;
        TakeBack.See(AlmostFull(), [still, Stoppable("large", 900)], Pausing, T0);
        Assert.Equal(["stopping large"], Stops());
    }

    [Theory]
    [MemberData(nameof(NotStoppable))]
    public void WhereMemoryIsAlmostFull_NobodyIsStoppedWhoCouldNotGoOn(string what, Action<RunRecord> but)
    {
        if (!OperatingSystem.IsLinux()) return;
        // these two only take back what was asked: nobody was
        if (what is "it gave its room" or "it has its room again") return;
        var r = Stoppable("r");
        but(r);
        TakeBack.See(AlmostFull(), [r], Stopping, T0);
        Assert.True(StopOrder.Read("r") is null, what);
    }

    [Fact]
    public void WhereMemoryIsAlmostFull_NothingIsStopped_WhereTheMachineOnlyAsks_OrItsLineStaysOpen()
    {
        if (!OperatingSystem.IsLinux()) return;
        foreach (var on in new[] { Asking, Stopping with { Floor = Config.Switch.Observe }, Stopping with { Pressure = Config.Switch.Observe } })
        {
            TakeBack.See(AlmostFull(), [Stoppable("r")], on, T0);
            RoomFile.Forget("r");
        }
        Assert.Empty(Stops());
    }

    [Fact]
    public void AStopThatCannotBeWrittenDown_IsNotOrdered()
    {
        if (!OperatingSystem.IsLinux()) return;
        Directory.CreateDirectory(Path.Combine(_home.Path, StopOrder.LogName));
        Unanswered(Stopping);
        Assert.Null(StopOrder.Read("r"));
    }

    [Fact]
    public void AnOrderNobodyTookUp_IsWithdrawnWhenTheShortageEnds()
    {
        if (!OperatingSystem.IsLinux()) return;
        var r = Unanswered(Stopping);
        TakeBack.See(new PressureState { ExpectedMb = 100, LimitMb = 10_000 }, [r], Stopping, T0.AddSeconds(125));
        Assert.Null(StopOrder.Read("r"));
        Assert.Equal(["stopping r", "not stopped r"], Stops());
    }

    [Fact]
    public void AStoppedRunThatIsBack_IsAskedBeforeItIsStoppedAgain()
    {
        if (!OperatingSystem.IsLinux()) return;
        var s = Waiting();
        var r = Follower("r", 4000, but: x => x.CanGoOnLater = true);
        TakeBack.See(s, [r], Stopping, T0);
        TakeBack.See(s, [r], Stopping, T0 + TakeBack.PieceTime);
        // it was stopped and has started again, all in one shortage
        StopOrder.Forget("r");
        RoomFile.Forget("r");
        r.Stops = 1;
        SaysItFollows("r", Environment.ProcessId, ProcUtil.OwnStart().Ticks);
        TakeBack.See(s, [r], Stopping, T0.AddSeconds(200));
        Assert.Null(StopOrder.Read("r"));
        Assert.NotNull(RoomFile.Read("r")!.AskedUtc);
        TakeBack.See(s, [r], Stopping, T0.AddSeconds(200) + TakeBack.PieceTime);
        Assert.Equal(["stopping r", "stopping r"], Stops());
    }

    [Fact]
    public void WhatARunKeepsAfterItsAnswer_IsNotWaitedFor()
    {
        if (!OperatingSystem.IsLinux()) return;
        RunRecord a = Follower("a", 4000, cpu: 1), b = Follower("b", 4000, cpu: 2);
        var s = Short(); // 1,000 MB over what it is to come down to
        TakeBack.See(s, [a, b], Asking, T0);
        a.MemNeedNowMb = 1600; // its build servers stay
        TakeBack.See(s, [a, b], Asking, T0.AddSeconds(115));
        Assert.Equal(["asked"], Events());
        TakeBack.See(s, [a, b], Asking, T0 + TakeBack.PieceTime);
        Assert.Equal(["a", "b"], Lines().Select(l => l.GetProperty("run").GetString()));
        Assert.Equal(["asked", "asked"], Events());
    }

    [Fact]
    public void TheRoomOfARunThatGaveWay_IsNotOfferedToTheLine_WhenItComesBack()
    {
        // past 1.5 times its median it is charged only its growth: here nothing
        var r = Run("r", 4000, but: x => (x.AdmittedUtc, x.AdmittedCores, x.AdmittedMemMb, x.CurrentCores, x.Prediction) =
            (T0.AddMinutes(-8), 4, 5000, 4, new History.Prediction { MemMb = 5000, MedianWallSeconds = 300, WallSeconds = 400 }));
        Assert.Equal(0, Measured.ToComeMb(r, T0));
        var watch = new RoomWatch(RoomFile.PathFor("r"), r);
        RoomFile.Ask("r", 4000, T0);
        watch.See(TimeSpan.FromSeconds(1), T0, _ => { });
        (r.MemNeedNowMb, r.CurrentCores) = (50, 0);
        watch.See(TimeSpan.FromMinutes(4), T0.AddMinutes(4), _ => { });

        // the look that gives the room back, before the run's own tman has seen it, and after; the floor was never closed
        var queue = new NamedQueue("q", Cores: 8, MemMb: 10_000, TimeSpan.FromHours(1), 1, 1024);
        var back = T0.AddMinutes(4);
        Measured.Room RoomAt(DateTime at) => Measured.RoomOf(queue, [r], new PressureState { AtUtc = at }, new Host.Usage(0, 5000), 0, at);
        void NotOffered(DateTime at)
        {
            Assert.Null(RoomAt(at).Closed);
            Assert.Equal((3950L, 4.0), (RoomAt(at).ToComeMb, RoomAt(at).ToComeCores));
            Assert.False(RoomAt(at).Fits(new Admission.AdmissionCost(1, 2000)));
        }
        TakeBack.See(new PressureState { ExpectedMb = 100, LimitMb = 10_000 }, [r], Asking, back);
        NotOffered(back);
        watch.See(TimeSpan.FromSeconds(1), back.AddSeconds(1), _ => { });
        NotOffered(back.AddSeconds(1));

        // it is kept until the run has it again, or its rest is over
        Assert.True(RoomAt(back.AddSeconds(1) + RoomFile.Rest).Fits(new Admission.AdmissionCost(1, 2000)));
        r.MemNeedNowMb = 4000;
        watch.See(TimeSpan.FromSeconds(1), back.AddSeconds(30), _ => { });
        r.MemNeedNowMb = 3000;
        Assert.Equal(0, Measured.ToComeMb(r, back.AddSeconds(31)));
    }

    [Fact]
    public void TheTimeWithoutRoom_IsNoPartOfTheRunsAge()
    {
        var r = Run("r", 4000, but: x => (x.AdmittedMemMb, x.Prediction) = (6000, new History.Prediction { MemMb = 6000, MedianWallSeconds = 300, WallSeconds = 400 }));
        Assert.Equal(2000, Measured.ToComeMb(r, T0));
        Assert.Equal(0, Measured.ToComeMb(r, T0.AddMinutes(4)));
        r.RoomWaitedSeconds = 240;
        Assert.Equal(TimeSpan.FromMinutes(5), Measured.WorkedFor(r, T0.AddMinutes(4)));
        Assert.Equal(2000, Measured.ToComeMb(r, T0.AddMinutes(4)));
    }

    [Theory]
    [InlineData(null, 0)]   // no history: its age again
    [InlineData(600, 900)]  // before its median
    [InlineData(200, 900)]  // past its median, before its p90
    [InlineData(200, 250)]  // past its p90
    public void ARunThatWaitedWithoutRoom_IsExpectedToEndAsMuchLater(int? median, int wall)
    {
        // asked for its room at minute 4 of its life, for 4 minutes: it ends when a run that started 4 minutes later does
        RunRecord Admitted(int minutesAgo) => Run("r", 4000, but: x => (x.AdmittedUtc, x.Prediction) =
            (T0.AddMinutes(-minutesAgo), median is { } m ? new History.Prediction { MemMb = 4000, MedianWallSeconds = m, WallSeconds = wall } : null));
        var (waited, later) = (Admitted(9), Admitted(5));
        waited.RoomWaitedSeconds = 240;

        Assert.NotNull(Admission.PredictedEnd(waited, T0));
        Assert.Equal(Admission.PredictedEnd(later, T0), Admission.PredictedEnd(waited, T0));
        Assert.Equal(Measured.EndOf(later, T0), Measured.EndOf(waited, T0));
        Assert.NotEqual(Admission.PredictedEnd(Admitted(9), T0), Admission.PredictedEnd(waited, T0));
    }

    [Fact]
    public async Task SilenceBeforeAndAfterTheAsking_IsAStallWhenItIsTooLongTogether()
    {
        if (!OperatingSystem.IsLinux()) return;
        _home.WriteFile("tman.kdl", "scheduler {\n    take-back \"ask\"\n    take-back-repos \"mine\"\n}\n");
        var labels = new SortedDictionary<string, string>(StringComparer.Ordinal) { ["by"] = "agent", ["kind"] = "test", ["repo"] = "mine" };
        var run = Runner.NewRecord("sleep", ["15"], new Caps { Stall = TimeSpan.FromSeconds(6) }, null, null, null, _home.Path, labels);
        var over = Runner.Supervise(run);
        // 4 s of silence, 6 s in which it is asked, and 2 s more are a stall of 6; counted anew from the end of the asking it would outlive the sleep
        await Task.Delay(TimeSpan.FromSeconds(4));
        RoomFile.Ask(run.Id, 100, DateTime.UtcNow);
        await Task.Delay(TimeSpan.FromSeconds(6));
        Assert.False(over.IsCompleted);
        RoomFile.GiveBack(run.Id, DateTime.UtcNow);
        await over;
        Assert.Equal(RunState.Stalled, run.State);
    }

    [Fact]
    public async Task WhoFollows_IsAProcessOfTheRun_NotOneThatEnded()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var child = System.Diagnostics.Process.Start("sleep", "30");
        try
        {
            var r = Run("r", 4000, but: x => x.Pid = Environment.ProcessId);
            SaysItFollows("r", child.Id, ProcUtil.Start(child.Id)!.Value.Ticks);
            Assert.True(RoomFile.Follows(r));
        }
        finally { child.Kill(); }
        await child.WaitForExitAsync();
        Assert.False(RoomFile.Follows(Run("r", 4000, but: x => x.Pid = Environment.ProcessId)));
    }

    [Fact]
    public void ItsOwnTmanGivesTheRoomBack_WhenNobodyElseDoes()
    {
        var own = Run("r", 4000);
        var said = new List<string>();
        var watch = new RoomWatch(RoomFile.PathFor("r"), own);
        Assert.False(watch.See(TimeSpan.FromSeconds(1), T0, said.Add));
        RoomFile.Ask("r", 4000, T0);
        Assert.True(watch.See(TimeSpan.FromSeconds(1), T0, said.Add));
        Assert.True(watch.See(RoomFile.Longest - TimeSpan.FromSeconds(1), T0, said.Add));
        // a nested run's tman only looks: the room is the outer run's
        Assert.True(new RoomWatch(RoomFile.PathFor("r"), null).See(TimeSpan.FromHours(1), T0, said.Add));
        Assert.False(watch.See(TimeSpan.FromSeconds(1), T0, said.Add));
        Assert.NotNull(RoomFile.Read("r")!.GivenUtc);
        Assert.Equal(RoomFile.Longest, watch.Waited);
        Assert.Equal(2, said.Count);
        Assert.Equal(["room back"], Events());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARunThatWasAskedIsNotEndedForDoingNothing(bool asked)
    {
        if (!OperatingSystem.IsLinux()) return;
        _home.WriteFile("tman.kdl", "scheduler {\n    take-back \"ask\"\n    take-back-repos \"mine\" \"owner/other\"\n}\n");
        Assert.Equal(["mine", "owner/other"], Config.MachineSwitches().TakeBackRepos!.Order());
        var labels = new SortedDictionary<string, string>(StringComparer.Ordinal) { ["by"] = "agent", ["kind"] = "test", ["repo"] = "mine" };
        // it is asked from its first moment on, by itself, and does nothing for longer than either limit
        var ask = asked ? "printf '{\"cores\":0,\"memMb\":0,\"askedAt\":\"2026-12-25T12:00:00Z\"}' > \"$TMAN_ROOM_FILE\"; " : "test -n \"$TMAN_ROOM_FILE\" && ";
        // not asked, only the stall may end it: a slow machine looks late, and would find a max-time close to the stall passed as well
        var (sleep, maxTime) = asked ? (7, 5) : (120, 100);
        var run = Runner.NewRecord("sh", ["-c", ask + $"exec sleep {sleep}"], new Caps { Stall = TimeSpan.FromSeconds(3), MaxTime = TimeSpan.FromSeconds(maxTime) }, null, null, null, _home.Path, labels);
        var exit = await Runner.Supervise(run);
        Assert.Equal(asked ? RunState.Exited : RunState.Stalled, run.State);
        if (asked) Assert.Equal(0, exit);
        Assert.False(File.Exists(RoomFile.PathFor(run.Id)));
    }

    [Fact]
    public void ARepositoryThatIsNoLabelIsRefused()
    {
        _home.WriteFile("tman.kdl", "scheduler {\n    take-back-repos \"not a repo\"\n}\n");
        Assert.Contains("bad take-back-repos", Assert.Throws<FormatException>(() => Config.MachineSwitches()).Message);
    }
}
