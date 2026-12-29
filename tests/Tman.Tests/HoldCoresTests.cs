using Tman;
using Xunit;

namespace Tman.Tests;

/// <summary>What runs inside a hold, held to about the hold's cores while the machine is short of them (<see cref="HoldCores"/>).</summary>
[Collection("cwd")]
public sealed class HoldCoresTests : IDisposable
{
    readonly TempDir _home = new();
    readonly string? _prevHome = Environment.GetEnvironmentVariable("TMAN_HOME");

    public HoldCoresTests() => Environment.SetEnvironmentVariable("TMAN_HOME", _home.Path);

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("TMAN_HOME", _prevHome);
        _home.Dispose();
    }

    static readonly DateTime T0 = new(2026, 12, 29, 21, 8, 48, DateTimeKind.Utc);

    static RunRecord Record(string id, string? parent = null, bool hold = false, double? cores = null, string? kind = null) => new()
    {
        Id = id, Command = "x", Args = [], RunnerPid = Environment.ProcessId, ParentId = parent, Hold = hold, AdmittedCores = cores,
        AdmittedUtc = cores is null ? null : T0, State = RunState.Running, Labels = kind is null ? null : new() { ["kind"] = kind },
    };

    static double? LimitUnder(RunRecord outer, string? parent = null) =>
        HoldCores.For(Record("run", parent ?? outer.Id), id => id == outer.Id ? outer : null);

    [Theory]
    [InlineData(0.5, 2)]
    [InlineData(1, 2)]
    [InlineData(2, 3)]
    [InlineData(6, 9)]
    public void ARunInAHold_IsHeldToOneAndAHalfTimesItsCores_TwoAtLeast(double hold, double limit) =>
        Assert.Equal(limit, LimitUnder(Record("hold", hold: true, cores: hold)));

    [Fact]
    public void OnlyARunDirectlyInALiveHoldThatBooksCores_HasALimit()
    {
        Assert.Null(HoldCores.For(Record("run"), _ => throw new InvalidOperationException("no parent to ask for")));
        Assert.Null(LimitUnder(Record("outer", cores: 2)));                          // an ordinary run: deeper runs share its scope
        Assert.Null(LimitUnder(Record("hold", hold: true)));                         // a slot alone
        Assert.Null(LimitUnder(Record("hold", hold: true, cores: 0)));
        Assert.Null(LimitUnder(Record("hold", hold: true, cores: 2, kind: "ci")));
        Assert.Equal(3, LimitUnder(Record("hold", hold: true, cores: 2, kind: "test")));
        Assert.Null(LimitUnder(Record("hold", hold: true, cores: 2), "peer:hold"));  // booked on the other side of the machine
        var ended = Record("hold", hold: true, cores: 2);
        ended.State = RunState.Exited;
        Assert.True(ended.IsFinished);
        Assert.Null(LimitUnder(ended));
    }

    [Theory]
    // not held yet: only a shortage holds it
    [InlineData(null, 1.49, false)]
    [InlineData(null, 1.5, true)]
    // held for less than a minute: the queue falls because of the limit, so a low one says nothing yet
    [InlineData(0, 0.2, true)]
    [InlineData(59, 0.2, true)]
    // after it: until fewer than one thread per CPU is left
    [InlineData(60, 1.0, true)]
    [InlineData(60, 0.99, false)]
    [InlineData(600, 1.2, true)]
    // nobody has judged the machine lately
    [InlineData(null, null, false)]
    [InlineData(5, null, false)]
    public void AShortageHoldsARun_AndLetsItGoWhenItIsOver(int? heldForSeconds, double? queued, bool holds) =>
        Assert.Equal(holds, HoldCores.Holds(heldForSeconds is { } s ? T0.AddSeconds(-s) : null, queued, T0));

    [Theory]
    [InlineData("", false)]
    [InlineData("scheduler { hold-cores \"off\" }", false)]
    [InlineData("scheduler { hold-cores \"on\" }", true)]
    [InlineData("scheduler { hold-cores \"maybe\" }", false)]   // a file that cannot be read keeps no run from starting
    public void TheMachineSaysWhether(string scheduler, bool on)
    {
        _home.WriteFile("tman.kdl", scheduler);
        Assert.Equal(on, HoldCores.On());
    }

    [Fact]
    public void AnUnknownWord_IsRefusedByName()
    {
        _home.WriteFile("tman.kdl", "scheduler { hold-cores \"maybe\" }");
        Assert.Contains("bad hold-cores \"maybe\"", Assert.Throws<FormatException>(() => Config.MachineSwitches()).Message);
    }

    [LinuxFact("cgroups")]
    public void WhereItIsOff_OrTheRunIsInNoHold_NothingChanges()
    {
        Store.Save(Record("00000000000000aa", hold: true, cores: 2));
        var nested = Record("00000000000000bb", "00000000000000aa");
        nested.Caps = new Caps();
        using (var off = Confinement.For(nested)) Assert.Null(off.HoldLimitCores);
        _home.WriteFile("tman.kdl", "scheduler { hold-cores \"on\" }");
        var alone = Record("00000000000000cc");
        alone.Caps = new Caps();
        using var none = Confinement.For(alone);
        Assert.Null(none.HoldLimitCores);
        Assert.False(none.HoldTo(true));
    }
}
