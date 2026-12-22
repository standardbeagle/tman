using Tman;
using Xunit;

namespace Tman.Tests;

/// <summary>
/// A nested run ended by one of tman's own limits tells its outer run why (<see cref="Runner.TellParentWhyItEnded"/>), so the outer
/// run's outcome names the limit instead of reading exit 126 as <c>tool-missing</c> (beagle-ab2, 2026-12-22).
/// </summary>
[Collection("cwd")]
public sealed class LimitHintTests : IDisposable
{
    readonly TempDir _home = new();
    readonly string? _prevHome = Environment.GetEnvironmentVariable("TMAN_HOME");
    readonly string? _prevParent = Environment.GetEnvironmentVariable(Runner.ParentIdEnvVar);
    readonly string? _prevHint = Environment.GetEnvironmentVariable(Runner.ExitHintEnvVar);

    public LimitHintTests()
    {
        Environment.SetEnvironmentVariable("TMAN_HOME", _home.Path);
        Directory.CreateDirectory(Path.GetDirectoryName(Store.ExitHintPathFor("x"))!);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("TMAN_HOME", _prevHome);
        Environment.SetEnvironmentVariable(Runner.ParentIdEnvVar, _prevParent);
        Environment.SetEnvironmentVariable(Runner.ExitHintEnvVar, _prevHint);
        _home.Dispose();
    }

    static RunRecord Ended(RunState state, string? culledBy, string reason) => new()
    {
        Id = "0000000000000001",
        Command = "dotnet",
        Args = ["build"],
        State = state,
        CulledBy = culledBy,
        KillReason = reason,
        Pid = 4242,
        StartedUtc = DateTime.UtcNow.AddMinutes(-1),
    };

    void NestUnder(string parent, string? hintPath = null)
    {
        Environment.SetEnvironmentVariable(Runner.ParentIdEnvVar, parent);
        Environment.SetEnvironmentVariable(Runner.ExitHintEnvVar, hintPath ?? Store.ExitHintPathFor(parent));
    }

    [Theory]
    [InlineData(RunState.Culled, "max-cpu", "limit-cpu", Runner.ExitCulled)]
    [InlineData(RunState.Culled, "max-mem", "limit-mem", Runner.ExitCulled)]
    [InlineData(RunState.TimedOut, null, "limit-max-time", Runner.ExitTimeout)]
    [InlineData(RunState.Stalled, null, "limit-stall", Runner.ExitStalled)]
    public void ANestedRunEndedByALimit_TellsItsOuterRun_WhoseOutcomeNamesIt(RunState state, string? culledBy, string cause, int exit)
    {
        NestUnder("00000000000000aa");

        Runner.TellParentWhyItEnded(Ended(state, culledBy, "a limit"));

        var hint = Store.TakeExitHint("00000000000000aa");
        Assert.Equal(cause, hint);
        // the outer run exits with the nested run's code; read with the hint, its outcome is the limit, not tool-missing
        Assert.Equal(new RunOutcome.Verdict(RunOutcome.InfraFailed, cause, null),
            RunOutcome.Classify("exit", started: true, exit, killReason: null, hold: false, testwalk: false, exitHint: hint));
        Assert.NotEqual(cause, RunOutcome.Classify("exit", started: true, exit, killReason: null, hold: false, testwalk: false).Cause);
    }

    [Fact]
    public void ARunNotNested_WritesNoHint()
    {
        Environment.SetEnvironmentVariable(Runner.ParentIdEnvVar, null);
        Environment.SetEnvironmentVariable(Runner.ExitHintEnvVar, Store.ExitHintPathFor("00000000000000aa"));

        Runner.TellParentWhyItEnded(Ended(RunState.Culled, "max-cpu", "cpu"));

        Assert.False(File.Exists(Store.ExitHintPathFor("00000000000000aa")));
    }

    [Fact]
    public void AHintFileThatIsNotTheParentsInThisStore_IsNotWritten()
    {
        var elsewhere = Path.Combine(_home.Path, "elsewhere.exit-hint");
        NestUnder("00000000000000aa", elsewhere);

        Runner.TellParentWhyItEnded(Ended(RunState.Culled, "max-cpu", "cpu"));

        Assert.False(File.Exists(elsewhere));
        Assert.False(File.Exists(Store.ExitHintPathFor("00000000000000aa")));
    }

    [Fact]
    public void AKilledRun_IsNoLimit_AndWritesNoHint()
    {
        NestUnder("00000000000000aa");

        Runner.TellParentWhyItEnded(Ended(RunState.Killed, null, "killed via tman kill"));

        Assert.False(File.Exists(Store.ExitHintPathFor("00000000000000aa")));
    }
}
