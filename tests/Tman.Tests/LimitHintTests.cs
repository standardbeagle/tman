using System.Diagnostics;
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

    const string Outer = "00000000000000aa";
    const string Inner = "0000000000000001";

    static RunRecord Ended(RunState state, string? culledBy, string reason, string? parent = Outer) => new()
    {
        Id = Inner,
        ParentId = parent,
        Command = "dotnet",
        Args = ["build"],
        State = state,
        CulledBy = culledBy,
        KillReason = reason,
        Pid = 4242,
        StartedUtc = DateTime.UtcNow.AddMinutes(-1),
    };

    static RunRecord OuterRecord() => new()
    {
        Id = Outer,
        Command = "sh",
        Args = ["-c", "tman run -- make"],
        State = RunState.Exited,
        Pid = 4241,
        StartedUtc = DateTime.UtcNow.AddMinutes(-2),
    };

    void WriteHint(string word) => File.WriteAllText(Store.ExitHintPathFor(Outer), word);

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
        NestUnder(Outer);
        var inner = Ended(state, culledBy, "a limit");
        Runner.TellParentWhyItEnded(inner);
        Store.Save(inner);

        // the word names the run that wrote it, so the outer run can check it is the run that ended it
        Assert.Equal($"{cause}-{Inner}", File.ReadAllText(Store.ExitHintPathFor(Outer)));
        var hint = Runner.TakeExitHintFor(OuterRecord(), DateTime.UtcNow);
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

    /// <summary>
    /// A limit word is taken only from a run nested in this one that ended by that limit just now. One written by a nested run that
    /// ended a while before (`tman run --stall 5m -- probe || true`, then a later step exits 125) is not why the outer run ended, and
    /// taking it turned a real failure into an infra fault.
    /// </summary>
    [Fact]
    public void AStaleLimitHint_IsNotTaken_SoTheOuterExitKeepsItsOwnOutcome()
    {
        NestUnder(Outer);
        var inner = Ended(RunState.Stalled, null, "no output");
        Runner.TellParentWhyItEnded(inner);
        Store.Save(inner);

        var hint = Runner.TakeExitHintFor(OuterRecord(), DateTime.UtcNow + Runner.LimitHintFreshFor + TimeSpan.FromSeconds(1));

        Assert.Null(hint);
        Assert.Equal(RunOutcome.Classify("exit", started: true, 125, killReason: null, hold: false, testwalk: false),
            RunOutcome.Classify("exit", started: true, 125, killReason: null, hold: false, testwalk: false, exitHint: hint));
    }

    [Fact]
    public void ALimitHintNamingARunNotNestedInThisOne_IsNotTaken()
    {
        Store.Save(Ended(RunState.Culled, "max-cpu", "cpu", parent: "00000000000000bb"));
        WriteHint($"limit-cpu-{Inner}");

        Assert.Null(Runner.TakeExitHintFor(OuterRecord(), DateTime.UtcNow));
    }

    [Fact]
    public void ALimitThatEndedTheWorkOfAnUnbookedRun_IsToldAndTaken_ThoughItIsNotNestedInIt()
    {
        // as Program.GatedRun leaves a run that books as its own: TMAN_RUN_ID cleared, the outer run in OuterId
        NestUnder(Outer);
        Environment.SetEnvironmentVariable(Runner.ParentIdEnvVar, null);
        var work = Ended(RunState.Culled, "max-mem", "memory", parent: null);
        work.OuterId = Outer;
        Runner.TellParentWhyItEnded(work);
        Store.Save(work);

        Assert.Equal("limit-mem", Runner.TakeExitHintFor(OuterRecord(), DateTime.UtcNow));
    }

    [Fact]
    public void ALimitHintNamingARunThatEndedOtherwise_IsNotTaken()
    {
        Store.Save(Ended(RunState.TimedOut, null, "max-time"));
        WriteHint($"limit-cpu-{Inner}");

        Assert.Null(Runner.TakeExitHintFor(OuterRecord(), DateTime.UtcNow));
    }

    [Fact]
    public void AProgramsOwnWord_IsTakenAsItIs()
    {
        WriteHint("busy");

        Assert.Equal("busy", Runner.TakeExitHintFor(OuterRecord(), DateTime.UtcNow));
    }

    /// <summary>
    /// Three deep (fleet-run's tman run -> an alias run -> a nested run): the middle run, ended by the hint it took, passes the cause on,
    /// so the top run's outcome names the limit too, not the bare exit.
    /// </summary>
    [UnixFact("runs real tman apphosts, three deep")]
    public async Task ALimitThreeDeep_IsNamedInTheTopRunsOutcome()
    {
        using var scope = new TempDir();
        var psi = new ProcessStartInfo(AppHost.Path) { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = scope.Path };
        psi.Environment["TMAN_HOME"] = _home.Path;
        psi.Environment.Remove(Runner.ParentIdEnvVar);
        psi.Environment.Remove(Runner.ExitHintEnvVar);
        foreach (var a in new[] { "run", "--name", "top", "--", AppHost.Path, "run", "--name", "middle", "--", AppHost.Path, "run", "--name", "inner",
                     "--max-time", "1s", "--", "sleep", "30" })
            psi.ArgumentList.Add(a);
        using var top = AppHost.Start(psi);
        var stdout = top.StandardOutput.ReadToEndAsync();
        var stderr = top.StandardError.ReadToEndAsync();
        await top.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
        var err = await stderr;
        await stdout;

        Assert.True(Runner.ExitTimeout == top.ExitCode, $"exit {top.ExitCode}: {err}");
        var runs = Store.LoadAll();
        var topRecord = Assert.Single(runs, r => r.Name == "top");
        var middle = Assert.Single(runs, r => r.Name == "middle");
        // top books nothing and has no scope, so middle does not nest under it: it is named as top's work (Nesting.Kind.UnboundedParent)
        Assert.Equal(topRecord.Id, middle.ParentId ?? middle.OuterId);
        Assert.Equal("limit-max-time", RunOutcome.Of(middle)?.Cause);
        Assert.Equal("limit-max-time", RunOutcome.Of(topRecord)?.Cause);
    }
}
