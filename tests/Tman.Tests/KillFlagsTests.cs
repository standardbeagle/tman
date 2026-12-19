using Tman;
using Xunit;

namespace Tman.Tests;

/// <summary>
/// `tman kill --stale-only` never matched anything: every command sweeps first, so a run whose
/// runner is dead has been reaped before the kill looks, and the flag then compared a possibly
/// recycled pid with IsAlive. It is gone. What must not happen in its place is the flag being
/// dropped on the floor — `kill all --stale-only` read as `kill all` kills the runs the caller
/// asked to keep. An unknown flag refuses the command, as it does for `run`.
/// </summary>
[Collection("cwd")]
public class KillFlagsTests : IDisposable
{
    readonly TempDir _home = new();
    readonly string? _prevHome = Environment.GetEnvironmentVariable("TMAN_HOME");
    readonly string? _prevParent = Environment.GetEnvironmentVariable(Runner.ParentIdEnvVar);

    public KillFlagsTests()
    {
        Environment.SetEnvironmentVariable("TMAN_HOME", _home.Path);
        Environment.SetEnvironmentVariable(Runner.ParentIdEnvVar, null);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("TMAN_HOME", _prevHome);
        Environment.SetEnvironmentVariable(Runner.ParentIdEnvVar, _prevParent);
        _home.Dispose();
    }

    /// <summary>The record of the one run in the store once its child is up, waiting at most 10s.</summary>
    static async Task<RunRecord> Started()
    {
        for (var i = 0; i < 200; i++)
        {
            if (Store.LoadAll().SingleOrDefault() is { ChildStartUtc: not null } r) return r;
            await Task.Delay(50);
        }
        throw new TimeoutException("the run never recorded a started child");
    }

    [UnixFact("supervises the sleep binary")]
    public async Task KillingALiveRun_EndsItKilledOnRequestWithItsOwnExit_NotWithItsSignalStatus()
    {
        // The runner and `tman kill` both wrote the record; the runner's final save of its own stale
        // copy landed last, so the run returned 137 and read as exited with no kill reason.
        // Its own exit, not 130: a caller (worktrack's landing gate) read a deploy's kill as the
        // gate failing, because 130 is also Ctrl+C and a child dying of SIGINT.
        var run = Runner.RunAsync("sleep", ["30"], new Caps(), "victim", null);
        var r = await Started();

        Assert.Equal(0, await Program.Main(["kill", r.Id]));
        var exit = await run.WaitAsync(TimeSpan.FromSeconds(15));

        Assert.Equal(Runner.ExitStoppedByTman, exit);
        Assert.NotEqual(Runner.ExitKilled, Runner.ExitStoppedByTman);
        var saved = Store.Load(r.Id)!;
        Assert.Equal(RunState.Killed, saved.State);
        Assert.True(saved.KillRequested);
        Assert.Equal("killed via tman kill", saved.KillReason);
        Assert.Null(saved.ExitCode);
    }

    [UnixFact("supervises the sleep binary")]
    public async Task AKillsReason_IsRecordedWithTheKill()
    {
        var run = Runner.RunAsync("sleep", ["30"], new Caps(), "victim", null);
        var r = await Started();

        Assert.Equal(0, await Program.Main(["kill", r.Id, "--reason", "fleet deploy of tman 0.7.6"]));

        Assert.Equal(Runner.ExitStoppedByTman, await run.WaitAsync(TimeSpan.FromSeconds(15)));
        Assert.Equal("killed via tman kill: fleet deploy of tman 0.7.6", Store.Load(r.Id)!.KillReason);
    }

    /// <summary>Runs `tman kill` with stdout and stderr captured.</summary>
    static async Task<(int Exit, string Out, string Err)> Kill(params string[] args)
    {
        var (prevOut, prevErr) = (Console.Out, Console.Error);
        var (o, e) = (new StringWriter(), new StringWriter());
        Console.SetOut(o);
        Console.SetError(e);
        try { return (await Program.Main(["kill", .. args]), o.ToString(), e.ToString()); }
        finally { Console.SetOut(prevOut); Console.SetError(prevErr); }
    }

    [Fact]
    public async Task KillingARunThatIsNotLive_Exits3_SoATypoNeverReadsAsKilled()
    {
        // It printed "no matching live runs" and exited 0, so a script could not tell killed from nothing
        // to kill, while `tman release` of an ended hold already exited nonzero (found by the statewalk pilot).
        var (exit, stdout, _) = await Kill("nosuchrun0001");

        Assert.Equal(3, exit);
        Assert.Contains("no matching live runs", stdout);
    }

    [Fact]
    public async Task IfExists_MakesAnAbsentRunSuccess_ForACallerThatOnlyWantsItGone()
    {
        Assert.Equal(0, (await Kill("nosuchrun0001", "--if-exists")).Exit);
        Assert.Equal(0, (await Kill("--if-exists", "nosuchrun0001", "--reason", "moved")).Exit);
    }

    [Fact]
    public async Task KillAll_MatchingNothing_StillExits0_ItNamesNoRun()
    {
        Assert.Equal(0, (await Kill("all")).Exit);
    }

    [Fact]
    public async Task IfExists_DoesNotGoWithQueued_WhoseExit3IsItsAnswer()
    {
        var (exit, _, err) = await Kill("nosuchrun0001", "--queued", "--if-exists");

        Assert.Equal(Runner.ExitNotFound, exit);
        Assert.Contains("--if-exists does not go with --queued", err);
    }

    [UnixFact("supervises the sleep binary")]
    public async Task KillingALiveRunAndAnAbsentOne_KillsTheLiveOne_AndExits3NamingTheOther()
    {
        var run = Runner.RunAsync("sleep", ["30"], new Caps(), "victim", null);
        var r = await Started();

        var (exit, _, err) = await Kill(r.Id, "nosuchrun0001");

        Assert.Equal(3, exit);
        Assert.Contains("no live run matches 'nosuchrun0001'", err);
        Assert.Equal(Runner.ExitStoppedByTman, await run.WaitAsync(TimeSpan.FromSeconds(15)));
        Assert.Equal(RunState.Killed, Store.Load(r.Id)!.State);
    }

    [Fact]
    public async Task KillWithAnUnknownFlag_RefusesRatherThanKillingEverythingElseNamed()
    {
        var err = new StringWriter();
        var prevErr = Console.Error;
        Console.SetError(err);
        int exit;
        try
        {
            exit = await Program.Main(new[] { "kill", "all", "--stale-only" });
        }
        finally
        {
            Console.SetError(prevErr);
        }

        Assert.Equal(Runner.ExitNotFound, exit);
        Assert.Contains("unknown flag --stale-only", err.ToString());
    }

    [Fact]
    public async Task Help_NoLongerOffersStaleOnly()
    {
        var prevOut = Console.Out;
        var captured = new StringWriter();
        Console.SetOut(captured);
        try
        {
            Assert.Equal(0, await Program.Main(new[] { "--help" }));
        }
        finally
        {
            Console.SetOut(prevOut);
        }

        Assert.DoesNotContain("--stale-only", captured.ToString());
    }
}
