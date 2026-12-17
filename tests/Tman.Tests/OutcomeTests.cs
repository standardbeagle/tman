using System.Text.Json;
using Tman;
using Xunit;

namespace Tman.Tests;

/// <summary>
/// The run outcome (<see cref="RunOutcome"/>): a failing test is a verdict the fleet delivered, never a fault of the fleet.
/// <c>outcome-vectors.json</c> is the rule's contract. BeagleTerm's fleet stats and dev-setup's fleet-run classify records
/// an older tman wrote with the same rule and hold the same file: change the rule, the vectors and all three together.
/// </summary>
public class OutcomeTests
{
    public static IEnumerable<object[]> Vectors()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "outcome-vectors.json");
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        foreach (var v in doc.RootElement.EnumerateArray())
            yield return [v.GetProperty("name").GetString()!, v.GetRawText()];
    }

    static string? Str(JsonElement e, string n) => e.GetProperty(n) is { ValueKind: JsonValueKind.String } s ? s.GetString() : null;

    [Theory]
    [MemberData(nameof(Vectors))]
    public void EveryVector_ClassifiesAsTheSharedRuleSays(string name, string json)
    {
        var v = JsonDocument.Parse(json).RootElement;
        var i = v.GetProperty("input");
        var got = RunOutcome.Classify(
            Str(i, "endReason"),
            i.GetProperty("started").GetBoolean(),
            i.GetProperty("exitCode") is { ValueKind: JsonValueKind.Number } c ? c.GetInt32() : null,
            Str(i, "killReason"),
            i.GetProperty("hold").GetBoolean(),
            i.GetProperty("testwalk").GetBoolean());
        Assert.True(Str(v, "outcome") == got.Outcome && Str(v, "cause") == got.Cause && Str(v, "cancelledBy") == got.CancelledBy,
            $"{name}: expected {Str(v, "outcome")}/{Str(v, "cause")}/{Str(v, "cancelledBy")}, got {got.Outcome}/{got.Cause}/{got.CancelledBy}");
    }

    [Fact]
    public void TheVectors_AreShipped_AndCoverEveryOutcome()
    {
        var outcomes = Vectors().Select(v => Str(JsonDocument.Parse((string)v[1]).RootElement, "outcome")).ToHashSet();
        Assert.Equal(["cancelled", "failed-verdict", "infra-failed", "passed", "unknown"], outcomes.Order());
    }

    static RunRecord Finished(RunState state, int? exit = null, string command = "/usr/bin/sh") => new()
    {
        Id = "0123456789abcdef",
        Command = command,
        Args = [],
        Pid = 42,
        State = state,
        ExitCode = exit,
        StartedUtc = DateTime.UtcNow,
        HeartbeatUtc = DateTime.UtcNow,
    };

    [Fact]
    public void ALiveRun_HasNoOutcome()
    {
        var r = Finished(RunState.Running);
        Assert.Null(RunOutcome.Of(r));
        Assert.Null(r.Outcome);
    }

    [Theory]
    [InlineData("/usr/local/bin/testwalk", 1, "failed-verdict", "tests-failed")]
    [InlineData("testwalk.exe", 6, "infra-failed", "host-busy")]
    [InlineData("/usr/local/bin/testwalk", 2, "infra-failed", "harness-unreadable")]
    // any other program's exit 2 is its own verdict (a usage error, a lint finding)
    [InlineData("/usr/bin/dotnet", 2, "failed-verdict", "exit-2")]
    public void TestwalksExitCodes_AreReadOnlyForTestwalk(string command, int exit, string outcome, string cause)
    {
        var r = Finished(RunState.Exited, exit, command);
        Assert.Equal(outcome, r.Outcome);
        Assert.Equal(cause, r.OutcomeCause);
    }

    [Fact]
    public void AReleasedHold_Passed()
    {
        var r = Finished(RunState.Exited, 0);
        r.Hold = true;
        r.Released = true;
        Assert.Equal("passed", r.Outcome);
        Assert.Equal("released", r.OutcomeCause);
    }

    [Fact]
    public void AQueuedRunFleetRunMoved_IsRelocated_NotTheOwnersNorAFault()
    {
        var r = Finished(RunState.Queued);
        r.Pid = 0;
        r.EndOnKillRequest("killed via tman kill: fleet-run: moved to a runner");
        Assert.Equal("cancelled", r.Outcome);
        Assert.Equal("relocated", r.CancelledBy);
    }

    [Fact]
    public void AQueuedRunWhoseRunnerDied_IsCancelledByTheSystem()
    {
        var r = Finished(RunState.Queued);
        r.Pid = 0;
        r.EndCancelled("runner died while queued");
        Assert.Equal("cancelled", r.Outcome);
        Assert.Equal("system", r.CancelledBy);
    }

    [Fact]
    public void AQueueTimeout_IsTheFleets()
    {
        var r = Finished(RunState.Queued);
        r.Pid = 0;
        r.EndOnQueueTimeout("queue timeout waiting for queue 'default'", TimeSpan.FromSeconds(100));
        Assert.Equal("infra-failed", r.Outcome);
        Assert.Equal("queue-timeout", r.OutcomeCause);
    }
}
