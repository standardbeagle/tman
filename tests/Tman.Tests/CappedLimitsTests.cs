using System.Globalization;
using Tman;
using Xunit;

namespace Tman.Tests;

/// <summary>
/// The limits of a run started at fewer cores than it asked for (<see cref="Admission.LimitStretch"/>), and the runs that take no fewer
/// cores. Model: tests/Statewalk/models/capped-limits.kdl.
/// </summary>
[Collection("cwd")] // changes TMAN_HOME and the variables a nested run reads
[Trait("Tier", "long")]
public sealed class CappedLimitsTests : IDisposable
{
    static readonly NamedQueue Box = new("q", 6, 20 * 1024, TimeSpan.FromHours(1), 1, 1024) { CapsCpu = true };

    readonly TempDir _home = new();
    readonly Dictionary<string, string?> _before = new[] { "TMAN_HOME", Runner.ParentIdEnvVar, Runner.LimitStretchEnvVar, Confinement.CpuLimitEnvVar }
        .ToDictionary(n => n, Environment.GetEnvironmentVariable);

    public CappedLimitsTests()
    {
        foreach (var name in _before.Keys) Environment.SetEnvironmentVariable(name, null);
        Environment.SetEnvironmentVariable("TMAN_HOME", _home.Path);
        Store.EnsureDirs();
    }

    public void Dispose()
    {
        foreach (var (name, value) in _before) Environment.SetEnvironmentVariable(name, value);
        _home.Dispose();
    }

    static RunRecord Waiter(params (string Key, string Value)[] labels) => new()
    {
        Id = "w", Command = "x", Args = [], Queue = "q", RunnerPid = Environment.ProcessId, AdmittedCores = 4, AdmittedMemMb = 1024,
        QueuedUtc = Clock.UtcNow.AddMinutes(-1), State = RunState.Queued,
        Labels = new SortedDictionary<string, string>(labels.ToDictionary(l => l.Key, l => l.Value), StringComparer.Ordinal),
    };

    static bool Capped(RunRecord w, NamedQueue queue)
    {
        var busy = new RunRecord
        {
            Id = "busy", Command = "x", Args = [], Queue = "q", RunnerPid = Environment.ProcessId, AdmittedCores = 3.5, AdmittedMemMb = 1024,
            QueuedUtc = Clock.UtcNow.AddMinutes(-2), AdmittedUtc = Clock.UtcNow.AddMinutes(-2), State = RunState.Running,
        };
        var starts = Admission.CoreCapped(w, queue, Admission.CostOf(w), [busy, w], [busy], null) is not null;
        // whoever passes it is judged by the starts it can really have
        Assert.Equal(starts, Admission.AtFewestCores(w, queue) is not null);
        return starts;
    }

    [Fact]
    public void ARunThatTakesNoFewerCoresIsNotCapped()
    {
        var listed = Box with { NeverCapped = new HashSet<string> { "timing" } };
        Assert.True(Capped(Waiter(), Box));
        Assert.False(Capped(Waiter(("cores", "whole")), Box));
        Assert.True(Capped(Waiter(("cores", "any")), Box));
        Assert.False(Capped(Waiter(("repo", "timing")), listed));
        Assert.True(Capped(Waiter(("repo", "other")), listed));
        Assert.True(Capped(Waiter(("repo", "timing")), Box));
    }

    [Fact]
    public void TheListIsReadFromTheMachineConfig_AndABadNameIsRefused()
    {
        _home.WriteFile("tman.kdl", "scheduler {\n    cpu-capped-not \"timing\" \"owner/other\"\n    take-back-repos \"mine\"\n}\n");
        Assert.Equal(["owner/other", "timing"], Arbiter.NeverCapped()!.Order(StringComparer.Ordinal));
        Assert.Equal(["mine"], Config.MachineSwitches().TakeBackRepos!);
        _home.WriteFile("tman.kdl", "scheduler {\n    cpu-capped-not \"not a repo\"\n}\n");
        Assert.Contains("bad cpu-capped-not", Assert.Throws<FormatException>(() => Config.MachineSwitches()).Message);
    }

    [Theory]
    [InlineData(2, 4, null, 2)]
    [InlineData(3, 4, 2.0, 2)]     // the start before it was slower, and its time still counts
    [InlineData(4, 4, null, 1)]
    [InlineData(0, 4, null, 1)]
    public void TheLimitsGrowByWhatTheGrantIsSmaller(double granted, double predicted, double? before, double expected) =>
        Assert.Equal(expected, Admission.LimitStretch(granted, predicted, before), 3);

    [Fact]
    public void AStoppedRunKeepsItsLongerLimits()
    {
        var r = Waiter();
        (r.CappedFromCores, r.CappedAtCores, r.AdmittedCores, r.LimitStretch) = (4, 2, 2, 2);
        StopOrder.GoesOnLater(r, TimeSpan.FromMinutes(3), DateTime.UtcNow);
        Assert.Null(r.CappedFromCores);
        Assert.Equal(2, r.LimitStretch);
    }

    [MemScopeFact]
    public async Task ACappedRunsChildIsToldTheCoresItIsHeldTo()
    {
        if (Host.MachineCpus < 2) return;   // no fewer cores than the machine has to hold it to
        var run = Runner.NewRecord("sh", ["-c", "printf %s \"$TMAN_CPU_LIMIT_CORES\" > cores"], new Caps(), null, null, null, _home.Path);
        // below any limit this test run is under itself: at that one or above, the child is held by it and told nothing
        var cap = Math.Round(Math.Min(1.5, (Confinement.ReadEnclosing().Cpus ?? double.MaxValue) * 0.75), 2);
        (run.CappedFromCores, run.CappedAtCores, run.AdmittedCores) = (Host.MachineCpus, cap, cap);
        Assert.Equal(0, await Runner.Supervise(run));
        Assert.Equal(cap.ToString("0.##", CultureInfo.InvariantCulture), File.ReadAllText(Path.Combine(_home.Path, "cores")));
        Assert.Equal(cap, run.CpuLimitCores!.Value, 2);
    }

    // it sleeps 5 s: past both limits as asked, within them at four times as long
    [UnixTheory("runs sh")]
    [InlineData(null, false, RunState.TimedOut, 2)]
    [InlineData(4.0, false, RunState.Exited, 2)]
    [InlineData(null, false, RunState.Stalled, 60)]
    [InlineData(4.0, false, RunState.Exited, 60)]
    [InlineData(null, true, RunState.Exited, 2)]     // inside a capped run, which says it in its environment
    public async Task ACappedRunIsNotEndedByTheLimitItWasGivenForAllItsCores(double? stretch, bool nested, RunState end, int maxTimeSeconds)
    {
        var run = Runner.NewRecord("sh", ["-c", "printf %s \"$TMAN_LIMIT_STRETCH\" > told; printf %s \"$TMAN_CPU_LIMIT_CORES\" > cores; exec sleep 5"],
            new Caps { MaxTime = TimeSpan.FromSeconds(maxTimeSeconds), Stall = TimeSpan.FromSeconds(maxTimeSeconds == 2 ? 60 : 2) }, null, null, null, _home.Path);
        run.LimitStretch = stretch;
        Environment.SetEnvironmentVariable(Runner.LimitStretchEnvVar, "4");   // of an outer run: says nothing to a run that is not nested
        Environment.SetEnvironmentVariable(Confinement.CpuLimitEnvVar, "1.5");   // nor does this
        if (nested) run.ParentId = "outer";
        await Runner.Supervise(run);
        Assert.Equal(end, run.State);
        Assert.Equal(stretch is null && !nested ? "" : 4.ToString(CultureInfo.InvariantCulture), File.ReadAllText(Path.Combine(_home.Path, "told")));
        Assert.Equal(nested ? "1.5" : "", File.ReadAllText(Path.Combine(_home.Path, "cores")));
    }
}
