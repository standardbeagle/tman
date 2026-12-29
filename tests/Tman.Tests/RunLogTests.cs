using Tman;
using Xunit;

namespace Tman.Tests;

/// <summary>
/// The property under test throughout: what is in <c>.tman/</c> describes the LAST run of that
/// alias and nothing older. A digest that outlives the failure it reports is the failure mode this
/// whole feature would otherwise introduce — it reads exactly like a real one.
/// </summary>
[Collection("cwd")]
[Trait("Tier", "long")]
public class RunLogTests : IDisposable
{
    readonly TempDir _home = new();
    readonly TempDir _repo = new();
    readonly string? _prevHome = Environment.GetEnvironmentVariable("TMAN_HOME");
    readonly string? _prevParent = Environment.GetEnvironmentVariable(Runner.ParentIdEnvVar);

    public RunLogTests()
    {
        Environment.SetEnvironmentVariable("TMAN_HOME", _home.Path);
        // the suite itself runs under tman, so without this every test here would be a nested run
        Environment.SetEnvironmentVariable(Runner.ParentIdEnvVar, null);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("TMAN_HOME", _prevHome);
        Environment.SetEnvironmentVariable(Runner.ParentIdEnvVar, _prevParent);
        _home.Dispose();
        _repo.Dispose();
    }

    string LogPath(string slug) => Path.Combine(_repo.Path, RunLog.DirName, slug + RunLog.LogSuffix);
    string DigestPath(string slug) => Path.Combine(_repo.Path, RunLog.DirName, slug + RunLog.DigestSuffix);

    async Task<int> Run(string script, string alias = "test")
    {
        using var log = RunLog.Open(_repo.Path, alias, alias, "sh");
        return await Runner.RunAsync("sh", new[] { "-c", script }, new Caps(), alias, alias, log: log);
    }

    [UnixFact("drives a real child through sh -c")]
    public async Task FailingRun_WritesADigestNamingTheFailedTest()
    {
        var exit = await Run("echo 'ok  tests/a'; echo 'FAILED tests/b.py::test_widget - AssertionError: 1 != 2'; exit 1");

        Assert.Equal(1, exit);
        var digest = File.ReadAllText(DigestPath("test"));
        Assert.Contains("test_widget", digest);
        Assert.Contains("AssertionError: 1 != 2", digest);
        Assert.Contains("exit 1", digest);
        // the digest points into the full log rather than standing in for it
        Assert.Contains(LogPath("test"), digest);
    }

    [UnixFact("drives a real child through sh -c")]
    public async Task PassingRun_LeavesNoDigestBehindFromTheFailureBeforeIt()
    {
        await Run("echo 'FAILED tests/b.py::test_widget'; exit 1");
        Assert.True(File.Exists(DigestPath("test")));

        var exit = await Run("echo 'all green'; exit 0");

        Assert.Equal(0, exit);
        Assert.False(File.Exists(DigestPath("test")),
            "a digest surviving a passing run reports a failure that is already fixed");
    }

    [Fact]
    public void ALiveRunsLog_HoldsWhatItHasPrintedSoFar()
    {
        using var log = RunLog.Open(_repo.Path, "test", "test", "sh")!;
        log.Write("the last line before the hang");

        using var reader = new StreamReader(new FileStream(LogPath("test"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
        Assert.Equal("the last line before the hang", reader.ReadToEnd());
    }

    [UnixFact("drives a real child through sh -c")]
    public async Task EachRun_StartsFromAnEmptyLog()
    {
        await Run("echo 'output from the first run'");

        await Run("echo 'output from the second run'");

        var log = File.ReadAllText(LogPath("test"));
        Assert.Contains("second run", log);
        Assert.DoesNotContain("first run", log);
    }

    [UnixFact("drives a real child through sh -c")]
    public async Task Log_CapturesBothStreams()
    {
        await Run("echo to-stdout; echo to-stderr 1>&2; exit 3");

        var log = File.ReadAllText(LogPath("test"));
        Assert.Contains("to-stdout", log);
        Assert.Contains("to-stderr", log);
    }

    [UnixFact("needs a real child to hold the stall window open")]
    public async Task KilledRun_GetsADigestSayingWhyItWasKilled()
    {
        // A stalled run is exactly the case where the console has nothing useful in it: the reason
        // the run died is a tman decision, and the evidence for it is the last output before the
        // silence started. Both belong in the digest.
        using var log = RunLog.Open(_repo.Path, "test", "test", "sh");
        var err = new StringWriter();
        var prevErr = Console.Error;
        Console.SetError(err);
        try
        {
            await Runner.RunAsync("sh", new[] { "-c", "echo 'last thing printed'; sleep 30" },
                new Caps { Stall = TimeSpan.FromSeconds(1) }, "test", "test", log: log);
        }
        finally
        {
            Console.SetError(prevErr);
        }

        var digest = File.ReadAllText(DigestPath("test"));
        Assert.Contains("stalled", digest);
        Assert.Contains("last thing printed", digest);
    }

    [UnixFact("drives a real child through sh -c")]
    public async Task AliasesDoNotShareALog()
    {
        await Run("echo from-test", alias: "test");
        await Run("echo from-lint", alias: "lint");

        Assert.Contains("from-test", File.ReadAllText(LogPath("test")));
        Assert.Contains("from-lint", File.ReadAllText(LogPath("lint")));
    }

    [UnixFact("drives a real child through sh -c")]
    public async Task RunWithNoConfig_WritesNoLogDirectory()
    {
        // No .tman.kdl means no project to put a log in. Creating .tman/ in whatever directory the
        // caller happened to be standing in — $HOME included, where tman's own store lives — is a
        // side effect a supervisor has no business having.
        var cwd = Directory.GetCurrentDirectory();
        Directory.SetCurrentDirectory(_repo.Path);
        try
        {
            var exit = await Program.GatedRun("sh", new[] { "-c", "exit 1" }, new Caps(),
                null, null, replace: false, _repo.Path, logDir: null);
            Assert.Equal(1, exit);
        }
        finally
        {
            Directory.SetCurrentDirectory(cwd);
        }

        Assert.False(Directory.Exists(Path.Combine(_repo.Path, RunLog.DirName)));
    }

    [UnixFact("drives a real child through sh -c")]
    public async Task NestedRun_WritesNoLog()
    {
        // A supervised process that re-enters tman is the same work as its parent: it takes no
        // slot, and it must not open a log of its own either. Observed: `tman test` runs
        // `dotnet test`, a machine-level PATH shim re-issues that as `tman run -- dotnet ...`, and
        // the inner run wrote .tman/dotnet.log beside the outer run's .tman/test.log — one suite,
        // two logs, and the second one is the one an agent reads by mistake.
        _repo.WriteFile(Config.FileName, "");
        var logDir = Path.Combine(_repo.Path, RunLog.DirName);

        // precondition: the same call, not nested, does capture — otherwise "no log" is vacuous
        Assert.Equal(1, await Gated());
        Assert.True(File.Exists(Path.Combine(logDir, "sh" + RunLog.LogSuffix)));
        Directory.Delete(logDir, recursive: true);

        LiveParent.Save("parent-run-id");   // a live parent that books cost: a made-up id is no parent at all (Nesting)
        Environment.SetEnvironmentVariable(Runner.ParentIdEnvVar, "parent-run-id");
        Assert.Equal(1, await Gated());

        Assert.False(Directory.Exists(logDir), "a nested run opened its own log");

        Task<int> Gated() => Program.GatedRun("sh", new[] { "-c", "exit 1" }, new Caps(),
            null, null, replace: false, _repo.Path, logDir: _repo.Path);
    }

    /// <summary>
    /// Named runs cannot share a log because the name lock admits one of them. Unnamed runs have
    /// no such lock: `max-parallel 2` admits two `tman run -- npm test` at once, both keyed to
    /// npm.log, and the second one truncated the first one's capture mid-run. The log itself has
    /// to be the claim — the second opener gets no log and says so, rather than a file two runs
    /// are interleaving into.
    /// </summary>
    [Fact]
    public void ASecondOpenOfTheSameLog_GetsNullAndSaysSo_WhileReadersStillRead()
    {
        using var held = RunLog.Open(_repo.Path, null, null, "npm");
        Assert.NotNull(held);
        held.Write("captured by the first run");

        var err = new StringWriter();
        var prevErr = Console.Error;
        Console.SetError(err);
        RunLog? second;
        try
        {
            second = RunLog.Open(_repo.Path, null, null, "npm");
        }
        finally
        {
            Console.SetError(prevErr);
        }

        Assert.Null(second);
        Assert.Contains("npm.log is held by a concurrent run", err.ToString());
        Assert.Contains("not captured", err.ToString());
        // a held log is still a readable one: an agent tailing the run must not be locked out.
        // What it sees is whatever the writer has flushed so far — the hold is the point here. The
        // reader shares write access, as a tail must: File.ReadAllText shares only Read, which
        // Windows refuses while the run's writer has the file open
        using (var tailer = new StreamReader(new FileStream(held.LogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)))
            Assert.NotNull(tailer.ReadToEnd());

        held.Dispose();
        Assert.Contains("captured by the first run", File.ReadAllText(held.LogPath));
        // and the hold ends with the run: the next run of the key opens it again
        using var next = RunLog.Open(_repo.Path, null, null, "npm");
        Assert.NotNull(next);
    }

    [Fact]
    public async Task AProgramThatCannotStart_LeavesADigestAndARecordSayingWhy()
    {
        // the previous run's digest is cleared when the log opens; a start that fails after that used
        // to leave no digest at all, which is what a pass looks like
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(_repo.Path, RunLog.DirName)).FullName,
            "test" + RunLog.DigestSuffix), "stale");
        const string missing = "definitely-not-a-real-command-xyz";
        int exit;
        using (var log = RunLog.Open(_repo.Path, "test", "test", missing))
            exit = await Runner.RunAsync(missing, [], new Caps(), "test", "test", log: log);

        Assert.Equal(Runner.ExitNotFound, exit);
        var digest = File.ReadAllText(DigestPath("test"));
        Assert.Contains($"cannot start '{missing}'", digest);
        Assert.Contains("startfailed", digest);
        var record = Assert.Single(Store.LoadAll());
        Assert.Equal(RunState.StartFailed, record.State);
        Assert.Contains($"cannot start '{missing}'", record.KillReason);
        Assert.Equal(0, record.Pid);
    }

    /// <summary>A log file whose every write fails, as one does on a full disk.</summary>
    sealed class FailingStream : MemoryStream
    {
        public override void Write(byte[] buffer, int offset, int count) => throw new IOException("No space left on device");
        public override void Write(ReadOnlySpan<byte> buffer) => throw new IOException("No space left on device");
    }

    [Fact]
    public void ALogWriteThatFails_StillWritesTheDigestAndReleasesTheLock()
    {
        var log = RunLog.Open(_repo.Path, "test", "test", "sh", path =>
        {
            File.WriteAllText(path, "");
            return new FailingStream();
        })!;
        var err = new StringWriter();
        var prevErr = Console.Error;
        Console.SetError(err);
        try
        {
            // larger than the writer's buffer, so the write reaches the stream and fails there
            log.Write(new string('x', 64 * 1024));
            log.Complete(new RunRecord
            {
                Id = "abc123", Command = "sh", Args = [], State = RunState.Exited, ExitCode = 1,
            });
        }
        finally
        {
            Console.SetError(prevErr);
        }

        Assert.Contains("No space left on device", err.ToString());
        var digest = File.ReadAllText(DigestPath("test"));
        Assert.Contains("exit 1", digest);
        Assert.Contains("capture:  failed — No space left on device", digest);
        // released: the next run of the key can open its log
        using var next = RunLog.Open(_repo.Path, "test", "test", "sh");
        Assert.NotNull(next);
    }

    [Fact]
    public void OpenOnAnUnwritableParent_ReturnsNullRatherThanThrowing()
    {
        // Capture is a convenience; a run must not fail because the convenience is unavailable.
        var log = RunLog.Open(Path.Combine(_repo.Path, "no-such-file", "deeper"), null, null, "sh");
        if (log is null) return;                // a platform that happily creates the tree: fine
        log.Dispose();
    }
}
