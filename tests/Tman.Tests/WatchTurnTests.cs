using Xunit;

namespace Tman.Tests;

public class WatchTurnTests
{
    static readonly DateTime T0 = new(2027, 1, 2, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void TheProgramInPlace_KeepsTheWatch()
    {
        var t = new WatchTurn(() => "new");
        Assert.False(t.LetsGo(T0));
        Assert.True(t.MayClaim(T0, () => true));
    }

    [Fact]
    public void AReplacedProgram_LetsTheWatchGo_AndTakesItAgainOnlyWhereNobodyWatches()
    {
        var inPlace = "old";
        var t = new WatchTurn(() => inPlace);
        Assert.False(t.LetsGo(T0));
        inPlace = "new";
        Assert.True(t.LetsGo(T0));
        Assert.False(t.MayClaim(T0, () => true));
        Assert.True(t.MayClaim(T0.AddSeconds(40), () => false));
        Assert.False(t.LetsGo(T0.AddMinutes(9)));   // nobody else came: it does not leave a gap at every look
        Assert.True(t.LetsGo(T0.AddMinutes(10)));
        inPlace = "old";   // the way back
        Assert.False(t.LetsGo(T0.AddMinutes(30)));
        Assert.True(t.MayClaim(T0.AddMinutes(30), () => true));
    }

    [Fact]
    public void AProgramFileThatCannotBeRead_ReplacesNobody()
    {
        string? inPlace = "old";
        var t = new WatchTurn(() => inPlace);
        inPlace = null;
        Assert.False(t.LetsGo(T0));
        Assert.NotNull(WatchTurn.ProgramInPlace());
    }

    static PressureState Closed(bool memory, Gate.Phase phase = Gate.Phase.Closed) => new()
    {
        AtUtc = T0, Cpu = !memory, Memory = memory,
        Pressure = new Gate { State = phase, Enforced = true, Why = "x", MayTry = !memory, SinceUtc = T0, StepUtc = T0, Allow = 1 },
    };

    [Theory]
    [InlineData(Gate.Phase.Closed)]
    [InlineData(Gate.Phase.Reopening)]
    public void WhatAnOlderWatcherClosedForSwitching_HoldsNobodyBack_WhereTheSettingSaysSo(Gate.Phase phase)
    {
        var s = Closed(memory: false, phase).ByTheSetting(switchingHolds: false);
        Assert.Equal((false, true, false, Gate.Phase.Open, true), (s.Cpu, s.Switching, s.Slowed, s.Pressure.State, s.Pressure.Enforced));
        s = Closed(memory: false, phase).ByTheSetting(switchingHolds: true);
        Assert.Equal((true, phase), (s.Cpu, s.Pressure.State));
    }

    [Theory]
    [InlineData(Gate.Phase.Closed)]
    [InlineData(Gate.Phase.Reopening)]
    public void WhatIsClosedForMemory_StaysClosed(Gate.Phase phase) =>
        Assert.Equal((true, phase), (Closed(memory: true, phase).ByTheSetting(switchingHolds: false) is var s && s.Memory, s.Pressure.State));
}
