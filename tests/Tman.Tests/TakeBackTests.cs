using System.Text.Json;
using Tman;
using Xunit;

namespace Tman.Tests;

/// <summary>Whose room would be taken back while memory is short, and that saying so changes nothing.</summary>
[Collection("cwd")]
public class TakeBackTests : IDisposable
{
    static readonly DateTime T0 = new(2026, 12, 25, 12, 0, 0, DateTimeKind.Utc);
    readonly TempDir _home = new();
    readonly string? _prevHome = Environment.GetEnvironmentVariable("TMAN_HOME");

    public TakeBackTests()
    {
        Environment.SetEnvironmentVariable("TMAN_HOME", _home.Path);
        Store.EnsureDirs();
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("TMAN_HOME", _prevHome);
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
        for (var t = 0; t <= 120; t += 5) TakeBack.See(s, runs, Config.Switch.Observe, T0.AddSeconds(t));

        var lines = Lines();
        Assert.Equal(["a", "b"], lines.Select(l => l.GetProperty("run").GetString()));
        Assert.Equal([1000, 400], lines.Select(l => l.GetProperty("shortMb").GetInt64()));
        Assert.Equal(TimeSpan.FromSeconds(30), lines[1].GetProperty("at").GetDateTime() - lines[0].GetProperty("at").GetDateTime());
        Assert.All(lines, l => Assert.Equal(("take-back", "would ask", false), (l.GetProperty("gate").GetString(), l.GetProperty("event").GetString(), l.GetProperty("enforced").GetBoolean())));

        s.Floor.State = Gate.Phase.Reopening;
        TakeBack.See(s, runs, Config.Switch.Observe, T0.AddSeconds(125));
        Assert.Null(s.Shortage);
        s.Floor.State = Gate.Phase.Closed;
        TakeBack.See(s, runs, Config.Switch.Observe, T0.AddSeconds(130));
        Assert.Equal("a", Lines()[^1].GetProperty("run").GetString());
        // nothing was done to any of them
        Assert.All(runs, r => Assert.True(r is { State: RunState.Running, KillRequested: false, KillReason: null }));
    }

    [Fact]
    public void ANamedRunThatEnded_CoversNothingMore()
    {
        RunRecord a = Run("a", 1000, cpu: 1), b = Run("b", 600, cpu: 2);
        var s = Short(); // 1,000 MB over what it is to come down to: a covers it alone
        TakeBack.See(s, [a, b], Config.Switch.Observe, T0);
        TakeBack.See(s, [a, b], Config.Switch.Observe, T0.AddSeconds(40));
        Assert.Equal(["a"], Lines().Select(l => l.GetProperty("run").GetString()));

        // a ends and its memory is out of the sum, but others have grown: still 600 MB over
        s.ExpectedMb = 9_600;
        TakeBack.See(s, [b], Config.Switch.Observe, T0.AddSeconds(80));
        Assert.Equal(["a", "b"], Lines().Select(l => l.GetProperty("run").GetString()));
        Assert.Equal(600, Lines()[^1].GetProperty("shortMb").GetInt64());
    }

    [Fact]
    public void OneThatKeepsACountedSlotWouldBeStopped_AndNobodyToNameIsSaidOnce()
    {
        TakeBack.See(Short(), [Run("db", 4000, but: r => r.AdmittedSlots = 1)], Config.Switch.Observe, T0);
        Assert.Equal("would stop", Lines()[^1].GetProperty("event").GetString());

        var s = Short();
        for (var t = 0; t <= 120; t += 5) TakeBack.See(s, [], Config.Switch.Observe, T0.AddSeconds(t));
        Assert.Equal(1, Lines().Count(l => l.GetProperty("event").GetString() == "nobody"));
    }

    [Fact]
    public void SaysNothing_WhileMemoryIsEnough_OrItIsOff()
    {
        TakeBack.See(new PressureState { ExpectedMb = 100, LimitMb = 10_000 }, [Run("r", 4000)], Config.Switch.Observe, T0);
        TakeBack.See(Short(), [Run("r", 4000)], Config.Switch.Off, T0);
        Assert.Empty(Lines());

        _home.WriteFile("tman.kdl", "scheduler {\n    take-back \"off\"\n}\n");
        Assert.Equal(Config.Switch.Off, Config.MachineSwitches().TakeBack);
        _home.WriteFile("tman.kdl", "scheduler {\n    take-back \"on\"\n}\n");
        Assert.Contains("expected off or observe", Assert.Throws<FormatException>(() => Config.MachineSwitches()).Message);
        _home.WriteFile("tman.kdl", "");
        Assert.Equal(Config.Switch.Observe, Config.MachineSwitches().TakeBack);
    }
}
