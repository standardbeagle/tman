using Tman;
using Xunit;

namespace Tman.Tests;

/// <summary>
/// A live run whose record another process holds open is not a run tman can no longer record. On
/// beagle-ab-win (2026-12-13) a script that reads every live record with Get-Content once a minute
/// held a running build's record past the save's one-second retry, and the build was killed 3.7
/// minutes in with exit 74. A heartbeat that cannot land now waits for the next one; only a record
/// held for the whole grace ends the run, and then as before.
/// </summary>
[Collection("cwd")]
[Trait("Tier", "long")]
public class HeldRecordTests : IDisposable
{
    readonly TempDir _home = new();
    readonly string? _prevHome = Environment.GetEnvironmentVariable("TMAN_HOME");
    readonly string? _prevParent = Environment.GetEnvironmentVariable(Runner.ParentIdEnvVar);

    public HeldRecordTests()
    {
        Environment.SetEnvironmentVariable("TMAN_HOME", _home.Path);
        Environment.SetEnvironmentVariable(Runner.ParentIdEnvVar, null);
    }

    public void Dispose()
    {
        Store.RenameForTest = null;
        Runner.HeldRecordGraceForTest = null;
        Environment.SetEnvironmentVariable("TMAN_HOME", _prevHome);
        Environment.SetEnvironmentVariable(Runner.ParentIdEnvVar, _prevParent);
        _home.Dispose();
    }

    static IOException SharingViolation() =>
        new("The process cannot access the file because it is being used by another process.");

    /// <summary>A child that runs for about <paramref name="seconds"/> seconds and exits 0.</summary>
    static (string Command, string[] Args) Sleeper(int seconds) => OperatingSystem.IsWindows()
        ? ("cmd.exe", ["/c", $"ping -n {seconds + 1} 127.0.0.1 >nul"])
        : ("sleep", [seconds.ToString()]);

    static bool IsRunningRecord(string tmp) => File.ReadAllText(tmp).Contains("\"State\":0,");

    static async Task<(int Exit, string Err)> Supervise(string command, string[] args)
    {
        var err = new StringWriter();
        var prevErr = Console.Error;
        Console.SetError(err);
        try { return (await Runner.RunAsync(command, args, new Caps(), null, null), err.ToString()); }
        finally { Console.SetError(prevErr); }
    }

    [Fact]
    public async Task ARecordHeldForSeveralHeartbeats_DoesNotKillTheRun()
    {
        // the start save lands; then every rename of the running record is refused for 3.5 s — past a
        // heartbeat's own budget, so at least one tick gives up and the next one tries again
        DateTime? heldUntil = null;
        var refused = 0;
        Store.RenameForTest = (from, to) =>
        {
            if (File.Exists(to) && IsRunningRecord(from))
            {
                heldUntil ??= DateTime.UtcNow.AddSeconds(3.5);
                if (DateTime.UtcNow < heldUntil) { refused++; throw SharingViolation(); }
            }
            File.Move(from, to, overwrite: true);
        };
        var (command, args) = Sleeper(7);

        var (exit, err) = await Supervise(command, args);

        Assert.True(exit == 0, $"exit={exit} stderr: {err}");
        Assert.True(refused > 1, $"refused {refused}");
        Assert.Contains("record is held by another process", err);
        Assert.Contains("record is saved again", err);
        Assert.DoesNotContain("can no longer record", err);
        var r = Assert.Single(Store.LoadAll());
        Assert.Equal(RunState.Exited, r.State);
        Assert.Equal(0, r.ExitCode);
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(_home.Path, "runs"), "*.tmp"));
    }

    [Fact]
    public async Task ARecordHeldForTheWholeGrace_EndsTheRunAsUnrecorded_WithinTheGrace()
    {
        // a holder of running records that never lets go: every heartbeat is refused, the final
        // (killed) record is let through so what happened is on disk
        Runner.HeldRecordGraceForTest = TimeSpan.FromSeconds(3);
        Store.RenameForTest = (from, to) =>
        {
            if (File.Exists(to) && IsRunningRecord(from)) throw SharingViolation();
            File.Move(from, to, overwrite: true);
        };
        var (command, args) = Sleeper(120);
        var started = DateTime.UtcNow;

        var e = await Assert.ThrowsAsync<KnownError>(() => Supervise(command, args));

        Assert.Equal(Runner.ExitStoreUnwritable, e.ExitCode);
        Assert.Contains("cannot write its run store", e.Message);
        // the grace, plus at most a heartbeat's own budget and a tick, never the child's 120 s
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(60), $"took {DateTime.UtcNow - started}");
        Assert.True(DateTime.UtcNow - started >= TimeSpan.FromSeconds(3), $"gave up after {DateTime.UtcNow - started}");
        var r = Assert.Single(Store.LoadAll());
        Assert.Equal(RunState.Killed, r.State);
        Assert.Equal("tman can no longer record this run", r.KillReason);
        Assert.False(Alive(r.Pid), $"child {r.Pid} still running");
    }

    static bool Alive(int pid)
    {
        try { using var p = System.Diagnostics.Process.GetProcessById(pid); return !p.HasExited; }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
    }
}
