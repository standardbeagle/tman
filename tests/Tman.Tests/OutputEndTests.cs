using Tman;
using Xunit;

namespace Tman.Tests;

/// <summary>
/// tman's own output going to a reader that has stopped reading: a paused pager, a stalled ssh session. What the run
/// wrote last is in its log and digest all the same, and its outcome is on record.
/// </summary>
[Collection("cwd")]
[Trait("Tier", "long")]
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

    /// <summary>A sink whose every write waits to be let through, and says that it is there.</summary>
    sealed class Gated : StringWriter
    {
        public SemaphoreSlim Entered { get; } = new(0);
        public SemaphoreSlim LetOne { get; } = new(0);
        public override void Write(ReadOnlySpan<char> buffer)
        {
            Entered.Release();
            LetOne.Wait();
            base.Write(buffer);
        }
    }

    /// <summary>More than the pump takes in two reads of at most 4096 characters.</summary>
    static readonly string s_someReads = new string('a', 4096) + new string('b', 4096) + new string('c', 4096);

    static StreamReader Stream(string text) => new(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(text)));

    static async Task Within(Task task) => await task.WaitAsync(TimeSpan.FromSeconds(60));

    [Fact]
    public async Task ASlowReader_GetsTheRest_AndOneThatStoppedIsGivenUp()
    {
        using var log = RunLog.Open(_repo.Path, "test", "test", "sh")!;
        var sink = new Gated();
        using var stop = new CancellationTokenSource();
        var pump = new OutputPump(Stream(s_someReads), sink, log, _ => { }, stop.Token).Start();
        await Within(sink.Entered.WaitAsync());
        pump.StartGrace();
        sink.LetOne.Release();
        await Within(sink.Entered.WaitAsync());

        // it took the first read in this grace, and stands in the second
        Assert.True(pump.GoesOnAfterGrace(waitForSlowReader: true));
        Assert.False(pump.SinkStuck);

        // nothing in the next. A run stopped by its user still has the end of its output logged
        stop.Cancel();
        Assert.True(pump.GoesOnAfterGrace(waitForSlowReader: true));
        Assert.True(pump.SinkStuck);
        await Within(pump.Read);
        log.Dispose();
        Assert.Equal(s_someReads, File.ReadAllText(log.LogPath));
        sink.LetOne.Release(3);
    }

    /// <summary>A sink that fails, as a file on a full disk does.</summary>
    sealed class Broken : StringWriter
    {
        public override void Write(ReadOnlySpan<char> buffer) => throw new IOException("No space left on device");
    }

    [Fact]
    public async Task ASinkThatFails_DoesNotEndTheReading()
    {
        using var log = RunLog.Open(_repo.Path, "test", "test", "sh")!;
        var pump = new OutputPump(Stream(s_someReads), new Broken(), log, _ => { }, CancellationToken.None).Start();
        await Within(pump.Read);
        log.Dispose();
        Assert.Equal(s_someReads, File.ReadAllText(log.LogPath));
        Assert.False(pump.SinkStuck);
    }
}
