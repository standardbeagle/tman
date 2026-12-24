using Tman;
using Xunit;

namespace Tman.Tests;

/// <summary>
/// tman's own output going to a reader that has stopped reading: a paused pager, a stalled ssh session. What the run
/// wrote last is in its log and digest all the same, and its outcome is on record.
/// </summary>
[Collection("cwd")]
public sealed class OutputEndTests : IDisposable
{
    readonly TempDir _home = new();
    readonly TempDir _repo = new();
    readonly string? _prevHome = Environment.GetEnvironmentVariable("TMAN_HOME");
    readonly string? _prevParent = Environment.GetEnvironmentVariable(Runner.ParentIdEnvVar);

    public OutputEndTests()
    {
        Environment.SetEnvironmentVariable("TMAN_HOME", _home.Path);
        Environment.SetEnvironmentVariable(Runner.ParentIdEnvVar, null);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("TMAN_HOME", _prevHome);
        Environment.SetEnvironmentVariable(Runner.ParentIdEnvVar, _prevParent);
        _home.Dispose();
        _repo.Dispose();
    }

    /// <summary>A stream nobody reads: every write waits until the test is over.</summary>
    sealed class Unread(ManualResetEventSlim over) : StringWriter
    {
        public override void Write(char value) => over.Wait();
        public override void Write(ReadOnlySpan<char> buffer) => over.Wait();
        public override void Write(char[] buffer, int index, int count) => over.Wait();
        public override void Write(string? value) => over.Wait();
        public override void WriteLine(string? value) => over.Wait();
    }

    // more than a pump reads at once and less than a pipe holds: the child exits with its last lines still in the pipe
    const string Script = "i=0; while [ $i -lt 1500 ]; do echo \"line $i\"; i=$((i+1)); done; echo 'FAILED tests/b.py::test_last'; exit 1";

    async Task<(int Exit, string Log, string Digest, RunRecord Record)> RunWith(bool stderrToo)
    {
        using var over = new ManualResetEventSlim();
        var (prevOut, prevErr) = (Console.Out, Console.Error);
        Console.SetOut(new Unread(over));
        if (stderrToo) Console.SetError(new Unread(over));
        try
        {
            using var log = RunLog.Open(_repo.Path, "test", "test", "sh")!;
            var exit = await Task.Run(() => Runner.RunAsync("sh", ["-c", Script], new Caps(), "test", "test", log: log))
                .WaitAsync(TimeSpan.FromSeconds(60));
            var dir = Path.Combine(_repo.Path, RunLog.DirName);
            return (exit, File.ReadAllText(Path.Combine(dir, "test" + RunLog.LogSuffix)),
                File.ReadAllText(Path.Combine(dir, "test" + RunLog.DigestSuffix)), Assert.Single(Store.LoadAll()));
        }
        finally
        {
            over.Set();
            Console.SetOut(prevOut);
            Console.SetError(prevErr);
        }
    }

    [UnixTheory("drives a real child through sh -c")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheEndOfTheOutput_IsInTheLogAndTheDigest_WhenNobodyReadsTmans(bool stderrToo)
    {
        var (exit, log, digest, record) = await RunWith(stderrToo);
        Assert.Equal(1, exit);
        Assert.Contains("line 0\n", log);
        Assert.Contains("line 1499\nFAILED tests/b.py::test_last\n", log);
        Assert.Contains("test_last", digest);
        Assert.Equal(1, record.ExitCode);
    }
}
