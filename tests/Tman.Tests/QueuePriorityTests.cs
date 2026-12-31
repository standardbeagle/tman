using Tman;
using Xunit;

namespace Tman.Tests;

/// <summary>
/// <c>priority</c>: a class of run (a label's value) joins the line as if it had joined a head start earlier. Aging, not a lane:
/// anything that waited longer than the head start is ahead of the class's newcomers.
/// </summary>
[Collection("cwd")]
public class QueuePriorityTests : IDisposable
{
    readonly TempDir _home = new();
    readonly string? _prevHome = Environment.GetEnvironmentVariable("TMAN_HOME");
    static readonly DateTime T0 = new(2027, 1, 15, 7, 0, 0, DateTimeKind.Utc);

    public QueuePriorityTests() => Environment.SetEnvironmentVariable("TMAN_HOME", _home.Path);

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("TMAN_HOME", _prevHome);
        _home.Dispose();
    }

    void Config(string priority) => _home.WriteFile("tman.kdl", "queue \"q\" { cores 4; mem \"4g\" }\n" + priority);

    static RunRecord Waiter(string id, double minutes, string? kind = null)
    {
        var me = ProcUtil.OwnStart();
        return new RunRecord
        {
            Id = id, Command = "/bin/sh", Args = [], State = RunState.Queued, Queue = "q", QueuedUtc = T0.AddMinutes(minutes),
            Labels = kind is null ? null : new SortedDictionary<string, string> { ["kind"] = kind },
            RunnerPid = Environment.ProcessId, RunnerStartUtc = me.Utc, RunnerStartTicks = me.Ticks,
        };
    }

    static List<string> Order(params RunRecord[] rs) => [.. rs.OrderBy(r => Admission.Position(r, rs)).Select(r => r.Id)];

    [Fact]
    public void WithNoBlock_TheLineIsFirstComeFirstServed()
    {
        Config("");
        Assert.Null(global::Tman.Config.MachinePriority());
        Assert.Equal(["agent", "ci"], Order(Waiter("ci", 5, "ci"), Waiter("agent", 0)));
    }

    [Fact]
    public void ARunOfTheClass_GoesAheadOfOneThatJoinedLessThanTheHeadStartBefore()
    {
        Config("priority { kind \"ci\"; head-start \"10m\" }");
        Assert.Equal(["ci", "agent"], Order(Waiter("agent", 0), Waiter("ci", 5, "ci")));
    }

    [Fact]
    public void AnAgentThatWaitedLongerThanTheHeadStart_IsNeverStarvedByTheClass()
    {
        Config("priority { kind \"ci\"; head-start \"10m\" }");
        // joined 11 minutes before the CI run: the CI run's head start is 10
        Assert.Equal(["agent", "ci"], Order(Waiter("agent", 0), Waiter("ci", 11, "ci")));
        // and the class's newcomers do not pass each other
        Assert.Equal(["ci1", "ci2"], Order(Waiter("ci1", 0, "ci"), Waiter("ci2", 1, "ci")));
    }

    [Theory]
    [InlineData("priority { kind \"ci\" }", "needs kind and head-start")]
    [InlineData("priority { kind \"ci\"; head-start \"5h\" }", "up to 2h")]
    [InlineData("priority { frob 1 }", "unknown setting")]
    public void ABadBlock_IsRefusedNamingIt(string block, string says)
    {
        Config(block);
        var e = Assert.Throws<FormatException>(() => global::Tman.Config.MachinePriority());
        Assert.Contains("priority", e.Message);
        Assert.Contains(says, e.Message);
    }

    [Theory]
    [InlineData(20)]
    [InlineData(100)]
    public void AnAdmissionPass_ReadsTheMachineConfigAConstantNumberOfTimes_WhateverTheLengthOfTheLine(int waiters)  // measured: 2 for 20 and for 100
    {
        Config("priority { kind \"ci\"; head-start \"10m\" }");
        for (var i = 0; i < waiters; i++)
        {
            var w = Waiter($"w{i:000}", i / 10.0, i % 3 == 0 ? "ci" : null);
            w.AdmittedCores = 8;                          // more than the queue's 4 cores: every one of them waits, and is told where it stands
            w.Arbitrated = true;
            w.Cwd = "/tmp";
            Store.Save(w);
        }
        var before = global::Tman.Config.MachineParsesForTest;
        Arbiter.Pass("q", null, TimeSpan.FromSeconds(5));
        var parses = global::Tman.Config.MachineParsesForTest - before;
        // a small constant: the arbiter's own reading, the last-good copy; the sort and every comparison in it use the pass's reading
        Assert.InRange(parses, 1, 3);
        // and a pass is the same cost whatever the line: the second measure is the proof of the first
        Assert.True(parses <= 6, $"{parses} parses for {waiters} waiters");
    }

    static RunRecord OfAgent(string id, double minutes, string? agent, string by = "agent", string? kind = null, bool hold = false)
    {
        var r = Waiter(id, minutes);
        r.Labels = new SortedDictionary<string, string> { ["by"] = by };
        if (agent is not null) r.Labels["agent"] = agent;
        if (kind is not null) r.Labels["kind"] = kind;
        r.Hold = hold;
        return r;
    }

    /// <summary>The line as it forms: each run is stamped as it joins, against those that are there.</summary>
    static RunRecord[] Join(params RunRecord[] rs)
    {
        for (var i = 0; i < rs.Length; i++)
            if (Admission.TurnBack(rs[i], rs[..i]) is { Ticks: > 0 } back) rs[i].TurnBackSeconds = back.TotalSeconds;
        return rs;
    }

    [Fact]
    public void AnAgentsSecondRun_GoesBehindAnotherAgentsFirst_ThatJoinedALittleLater()
    {
        Config("");
        Assert.Equal(["a1", "b1", "a2", "b2", "a3"], Order(Join(OfAgent("a1", 0, "a"), OfAgent("a2", 0, "a"), OfAgent("a3", 0, "a"), OfAgent("b1", 1, "b"), OfAgent("b2", 1, "b"))));
    }

    [Fact]
    public void ARunIsMovedBackByTenMinutesAtMost_HoweverManyItsAgentHas()
    {
        Config("");
        var line = Join([.. Enumerable.Range(0, 40).Select(i => OfAgent($"a{i:00}", 0, "a")), OfAgent("in", 9.9, "b"), OfAgent("out", 10.1, "c")]);
        Assert.Equal(TimeSpan.FromMinutes(10), Admission.TurnBack(OfAgent("next", 0, "a"), line));
        var order = Order(line);
        Assert.True(order.IndexOf("in") < order.IndexOf("a39"), "one that joins inside the bound goes ahead of the last of them");
        Assert.Equal("out", order[^1]);
    }

    [Fact]
    public void OnlyRunsOfTheSameAgentInTheSameQueueThatAreNotOver_AreCounted()
    {
        var me = OfAgent("me", 0, "a");
        RunRecord With(Action<RunRecord> change) { var r = OfAgent("o", 0, "a"); change(r); return r; }
        Assert.Equal(TimeSpan.FromMinutes(2), Admission.TurnBack(me, [With(_ => { })]));
        Assert.Equal(TimeSpan.FromMinutes(2), Admission.TurnBack(me, [With(r => { r.State = RunState.Running; r.AdmittedUtc = T0; })]));
        Assert.Equal(TimeSpan.Zero, Admission.TurnBack(me, [me]));
        Assert.Equal(TimeSpan.Zero, Admission.TurnBack(me, [With(r => r.State = RunState.Exited)]));
        Assert.Equal(TimeSpan.Zero, Admission.TurnBack(me, [With(r => r.Queue = "other")]));
        Assert.Equal(TimeSpan.Zero, Admission.TurnBack(me, [With(r => r.Hold = true)]));
        Assert.Equal(TimeSpan.Zero, Admission.TurnBack(me, [OfAgent("o", 0, "b")]));
    }

    [Fact]
    public void AnAgentsRunsUnderNamesOfTheirOwn_AreCountedByItsSession()
    {
        static RunRecord Named(string name, string? session)
        {
            var r = OfAgent(name, 0, name);
            if (session is not null) r.Labels!["session"] = session;
            return r;
        }
        Assert.Equal(TimeSpan.FromMinutes(4), Admission.TurnBack(Named("n3", "s1"), [Named("n1", "s1"), Named("n2", "s1"), Named("n4", "s2"), Named("n5", null)]));
        Assert.Equal(TimeSpan.Zero, Admission.TurnBack(Named("s1", null), [Named("n1", "s1")]));   // an agent called as a session is not that session
        Assert.Equal(TimeSpan.Zero, Admission.TurnBack(Named("n1", ""), [Named("n2", "")]));      // an empty session is none
    }

    [Theory]
    [InlineData("a", "user", null, false)]   // the user's own
    [InlineData("a", "agent", "ci", false)]
    [InlineData("a", "agent", null, true)]
    [InlineData(null, "agent", null, false)]
    public void WhatIsNoAgentsRun_IsNeverMovedBack(string? agent, string by, string? kind, bool hold) =>
        Assert.Equal(TimeSpan.Zero, Admission.TurnBack(OfAgent("me", 0, agent, by, kind, hold), [OfAgent("o1", 0, agent, by, kind, hold), OfAgent("o2", 0, "a")]));

    [Theory]
    [InlineData("", null)]
    [InlineData("scheduler { fair-turns \"off\" }", null)]
    [InlineData("scheduler { fair-turns \"on\" }", 120.0)]
    public async Task ARunThatJoins_IsStampedOnlyWhereTheMachineSaysSo(string scheduler, double? stamped)
    {
        Config(scheduler);
        var first = OfAgent("first", 0, "a");
        first.AdmittedCores = 1;
        Store.Save(first);
        var run = OfAgent("second", 0, "a");
        run.QueuedUtc = null;
        run.Cwd = "/tmp";
        using var over = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try { await Admission.ClaimAdmission(run, global::Tman.Config.Queue("q"), new Admission.AdmissionCost(1, 64), false, null, null, over.Token, (_, _) => over.Cancel()); }
        catch (OperationCanceledException) { }
        Assert.Equal(stamped, Store.LoadAll().Single(r => r.Id == "second").TurnBackSeconds);
    }

    static RunRecord Lasting(string id, double minutes, double? seconds, string source = "key", bool hold = false)
    {
        var r = OfAgent(id, minutes, id, hold: hold);
        if (seconds is { } s) r.Prediction = new History.Prediction { Source = source, MemMb = 64, Cores = 1, MedianWallSeconds = s, WallSeconds = 10 * s };
        return r;
    }

    [Theory]
    [InlineData(12.0, "key", false, true)]
    [InlineData(180.0, "pooled", false, true)]
    [InlineData(181.0, "key", false, false)]
    [InlineData(12.0, "few", false, false)]    // two runs say too little
    [InlineData(12.0, "job", true, false)]     // a hold lasts as long as its owner likes
    [InlineData(null, "key", false, false)]
    public void OnlyARunKnownToBeOverSoon_StandsFurtherForward(double? seconds, string source, bool hold, bool ahead) =>
        Assert.Equal(ahead ? TimeSpan.FromMinutes(10) : TimeSpan.Zero, Admission.ShortHead(Lasting("me", 0, seconds, source, hold), TimeSpan.FromMinutes(10)));

    // the bound: a long run is passed by the short ones of the ten minutes after it, and by no later one, however many there are
    [Fact]
    public void ALongRun_IsPassedOnlyByShortOnesThatJoinWithinTheBoundAfterIt()
    {
        Config("");
        var line = new[] { Lasting("long", 0, 3000) }.Concat(Enumerable.Range(1, 40).Select(m => Lasting($"s{m:00}", m - 0.5, 20))).ToArray();
        foreach (var r in line) if (Admission.ShortHead(r, TimeSpan.FromMinutes(10)) is { Ticks: > 0 } head) r.TurnBackSeconds = -head.TotalSeconds;
        Assert.Equal(10, Order(line).IndexOf("long"));
    }

    [Theory]
    [InlineData("", null)]
    [InlineData("scheduler { short-first \"off\" }", null)]
    [InlineData("scheduler { short-first \"10m\" }", -600.0)]
    [InlineData("scheduler { short-first \"10m\"; fair-turns \"on\" }", -480.0)]   // its agent's second run: one takes from the other
    public async Task AShortRunThatJoins_IsStampedOnlyWhereTheMachineSaysSo(string scheduler, double? stamped)
    {
        Config(scheduler);
        var first = OfAgent("first", 0, "a");
        first.AdmittedCores = 1;
        Store.Save(first);
        var run = OfAgent("second", 0, "a");
        run.Prediction = Lasting("p", 0, 20).Prediction;
        (run.QueuedUtc, run.Cwd) = (null, "/tmp");
        using var over = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try { await Admission.ClaimAdmission(run, global::Tman.Config.Queue("q"), new Admission.AdmissionCost(1, 64), false, null, null, over.Token, (_, _) => over.Cancel()); }
        catch (OperationCanceledException) { }
        Assert.Equal(stamped, Store.LoadAll().Single(r => r.Id == "second").TurnBackSeconds);
    }

    [Theory]
    [InlineData("on")]
    [InlineData("0m")]
    [InlineData("61m")]
    public void AWrongTimeForShortRuns_IsRefused(string value)
    {
        Config($"scheduler {{ short-first \"{value}\" }}");
        Assert.Contains("short-first", Assert.Throws<FormatException>(global::Tman.Config.MachineSwitches).Message);
    }

    [Fact]
    public void AWrongWord_IsRefused()
    {
        Config("scheduler { fair-turns \"yes\" }");
        Assert.Contains("fair-turns", Assert.Throws<FormatException>(global::Tman.Config.MachineSwitches).Message);
    }
}
