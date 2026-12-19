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
}
