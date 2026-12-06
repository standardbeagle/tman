using System.Diagnostics;
using System.Text.RegularExpressions;
using Tman;
using Xunit;

namespace Tman.Tests;

/// <summary>
/// A run's child gets its own TMPDIR under the inherited temp root, removed when the run ends
/// however it ends, and a dead tman's leftover is swept (see <see cref="PrivateTmp"/>).
/// </summary>
public sealed class PrivateTmpTests : IDisposable
{
    readonly TempDir _home = new();
    readonly TempDir _cwd = new();
    readonly TempDir _root = new();   // the inherited temp root each test hands tman

    public void Dispose()
    {
        _home.Dispose();
        _cwd.Dispose();
        _root.Dispose();
    }

    const string Probe = "echo \"tmp=$TMPDIR tmp2=$TMP temp=$TEMP\"; touch \"$TMPDIR/left\"; mkdir \"$TMPDIR/playwright_chromiumdev_profile-x\"";

    Dictionary<string, string> Env(string? root = null, params (string, string)[] extra)
    {
        var env = new Dictionary<string, string> { ["TMPDIR"] = root ?? _root.Path };
        foreach (var (k, v) in extra) env[k] = v;
        return env;
    }

    static string TmpOf(string stdout) => Regex.Match(stdout, @"tmp=(\S+)").Groups[1].Value;

    [UnixFact("TMPDIR is a Unix temp root; Windows keeps the caller's TEMP")]
    public async Task TheChildSeesItsOwnTmpdir_AndItIsGoneAfterTheRun()
    {
        var r = await TmanProcess.Run(_home.Path, _cwd.Path, Env(), "run", "--no-queue", "--", "sh", "-c", Probe);

        Assert.True(r.Exit == 0, r.Err);
        var tmp = TmpOf(r.Out);
        Assert.Matches("^" + Regex.Escape(_root.Path) + @"/tman-[^/]+/t$", tmp);
        Assert.Contains($"tmp2={tmp} temp={tmp}", r.Out);
        Assert.Empty(Directory.EnumerateFileSystemEntries(_root.Path));
    }

    [UnixFact("TMPDIR is a Unix temp root; Windows keeps the caller's TEMP")]
    public async Task AFailingChild_StillLeavesNothing()
    {
        var r = await TmanProcess.Run(_home.Path, _cwd.Path, Env(), "run", "--no-queue", "--", "sh", "-c", Probe + "; exit 3");

        Assert.Equal(3, r.Exit);
        Assert.Empty(Directory.EnumerateFileSystemEntries(_root.Path));
    }

    [UnixFact("TMPDIR is a Unix temp root; Windows keeps the caller's TEMP")]
    public async Task AKilledChild_StillLeavesNothing()
    {
        var r = await TmanProcess.Run(_home.Path, _cwd.Path, Env(), "run", "--no-queue", "--", "sh", "-c", Probe + "; kill -9 $$");

        Assert.NotEqual(0, r.Exit);
        Assert.Matches(@"/tman-[^/]+/t$", TmpOf(r.Out));
        Assert.Empty(Directory.EnumerateFileSystemEntries(_root.Path));
    }

    [UnixFact("TMPDIR is a Unix temp root; Windows keeps the caller's TEMP")]
    public async Task ARunEndedByTmanKill_LeavesNothing()
    {
        var running = TmanProcess.Run(_home.Path, _cwd.Path, Env(), "run", "--no-queue", "--name", "victim",
            "--", "sh", "-c", "touch \"$TMPDIR/started\"; exec sleep 60");
        await WaitFor(() => Directory.EnumerateFiles(_root.Path, "started", SearchOption.AllDirectories).Any());

        // the child can start before tman has saved the run's record, and a kill then matches nothing
        TmanProcess.Result killed = null!;
        await WaitFor(() =>
        {
            killed = TmanProcess.Run(_home.Path, _cwd.Path, Env(), "kill", "victim").GetAwaiter().GetResult();
            return killed.Out.Contains("killing", StringComparison.Ordinal);
        });
        Assert.True(killed.Exit == 0, killed.Err);
        var r = await running;

        Assert.NotEqual(0, r.Exit);
        Assert.Empty(Directory.EnumerateFileSystemEntries(_root.Path));
    }

    [UnixFact("TMPDIR is a Unix temp root; Windows keeps the caller's TEMP")]
    public async Task ANestedRun_NestsInsideTheCallersPrivateTmpdir()
    {
        // fleet-run's /tmp/fr.XXXXXX/t; a worktrack run's runs/<id>/tmp; an outer tman run's own
        var outer = _root.Mkdir("fr.abcdef/t");

        var r = await TmanProcess.Run(_home.Path, _cwd.Path, Env(outer), "run", "--no-queue", "--", "sh", "-c", Probe);

        Assert.True(r.Exit == 0, r.Err);
        Assert.Matches("^" + Regex.Escape(outer) + @"/tman-[^/]+/t$", TmpOf(r.Out));
        Assert.Empty(Directory.EnumerateFileSystemEntries(outer));
    }

    [UnixFact("TMPDIR is a Unix temp root; Windows keeps the caller's TEMP")]
    public async Task OptedOut_TheChildKeepsTheCallersTmpdir()
    {
        var r = await TmanProcess.Run(_home.Path, _cwd.Path, Env(null, (PrivateTmp.OptOutEnvVar, "0")),
            "run", "--no-queue", "--", "sh", "-c", "echo \"tmp=$TMPDIR\"");

        Assert.True(r.Exit == 0, r.Err);
        Assert.Equal(_root.Path, TmpOf(r.Out));
    }

    [UnixFact("a SIGKILLed tman is a Unix process signal")]
    public async Task AKilledTmansTmpdir_IsSweptByTheNextTman_AndALiveOnesIsKept()
    {
        var psi = new ProcessStartInfo
        {
            FileName = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet",
            WorkingDirectory = _cwd.Path,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.ArgumentList.Add(typeof(Tman.Program).Assembly.Location);
        foreach (var a in new[] { "run", "--no-queue", "--", "sh", "-c", "echo $$ > \"$TMPDIR/pid\"; exec sleep 60" }) psi.ArgumentList.Add(a);
        foreach (var name in new[] { "TMAN_RUN_ID", "TMAN_LABELS", "CLAUDE_CODE_SESSION_ID" }) psi.Environment.Remove(name);
        psi.Environment["TMAN_HOME"] = _home.Path;
        psi.Environment["TMPDIR"] = _root.Path;

        using var tman = Process.Start(psi)!;
        string? pidFile = null;
        await WaitFor(() => (pidFile = Directory.EnumerateFiles(_root.Path, "pid", SearchOption.AllDirectories).FirstOrDefault()) is not null);
        var dir = Path.GetDirectoryName(Path.GetDirectoryName(pidFile!))!;
        var child = int.Parse(File.ReadAllText(pidFile!).Trim());

        // while its tman lives, a sweep keeps it
        Assert.Equal(0, PrivateTmp.Sweep(_root.Path));
        Assert.True(Directory.Exists(dir));

        tman.Kill();   // SIGKILL: no chance to remove anything
        await tman.WaitForExitAsync();
        try { Process.GetProcessById(child).Kill(); } catch (ArgumentException) { }
        Assert.True(Directory.Exists(dir), "the dir a killed tman leaves is the sweep's to remove");

        // any tman command sweeps; ls is the cheapest
        var ls = await TmanProcess.Run(_home.Path, _cwd.Path, Env(), "ls");
        Assert.True(ls.Exit == 0, ls.Err);
        Assert.False(Directory.Exists(dir), "the next tman's sweep left a dead tman's temp dir");
    }

    [UnixFact("the sweep runs on Unix only")]
    public void TheSweep_KeepsAYoungOwnerlessDir_AndRemovesAnOldOne_AndIgnoresOtherNames()
    {
        var young = _root.Mkdir("tman-young");
        var old = _root.Mkdir("tman-old");
        var other = _root.Mkdir("someone-else");
        Directory.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddHours(-2));
        Directory.SetLastWriteTimeUtc(other, DateTime.UtcNow.AddHours(-2));

        Assert.Equal(1, PrivateTmp.Sweep(_root.Path));
        Assert.True(Directory.Exists(young));
        Assert.False(Directory.Exists(old));
        Assert.True(Directory.Exists(other));
    }

    static async Task WaitFor(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("condition not met within 30s");
            await Task.Delay(50);
        }
    }
}
