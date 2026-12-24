using System.Diagnostics;
using Tman;
using Xunit;

namespace Tman.Tests;

/// <summary>
/// A failed run's digest is on disk before its record says it failed: the record is what sends a reader to
/// `<alias>.fail.log`, and none there reads as a pass.
/// </summary>
[Collection("cwd")]
public sealed class DigestOrderTests : IDisposable
{
    readonly TempDir _home = new();
    readonly TempDir _repo = new();
    readonly string? _prevHome = Environment.GetEnvironmentVariable("TMAN_HOME");
    readonly string? _prevParent = Environment.GetEnvironmentVariable(Runner.ParentIdEnvVar);

    public DigestOrderTests()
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

    string DigestPath => Path.Combine(_repo.Path, RunLog.DirName, "test" + RunLog.DigestSuffix);

    /// <summary>
    /// The log the digest is made from is a FIFO here: opening it to write returns when the digest opens it to read,
    /// and the digest then waits for what this test writes. So the run is held exactly while its digest is made.
    /// </summary>
    [UnixFact("holds the digest's read of the log on a FIFO")]
    public async Task ARunStillMakingItsDigest_IsNotYetOnRecordAsEnded()
    {
        string? fifo = null;
        using var log = RunLog.Open(_repo.Path, "test", "test", "sh", path =>
        {
            using var mk = Process.Start("mkfifo", [path])!;
            mk.WaitForExit();
            Assert.Equal(0, mk.ExitCode);
            fifo = path;
            return new MemoryStream();
        })!;
        var run = Task.Run(() => Runner.RunAsync("sh", ["-c", "exit 1"], new Caps(), "test", "test", log: log));
        var opening = Task.Run(() => new FileStream(fifo!, FileMode.Open, FileAccess.Write, FileShare.ReadWrite));
        await using (var feed = await opening.WaitAsync(TimeSpan.FromSeconds(60)))
        {
            var during = Assert.Single(Store.LoadAll());
            feed.Write("FAILED tests/b.py::test_widget\n"u8);
            Assert.False(during.IsFinished, "the run read as ended before its digest was written");
        }

        Assert.Equal(1, await run.WaitAsync(TimeSpan.FromSeconds(60)));
        Assert.Contains("test_widget", File.ReadAllText(DigestPath));
        Assert.Equal(1, Assert.Single(Store.LoadAll()).ExitCode);
    }

    [Fact]
    public void ARecordThatCannotBeSaved_StillLeavesTheDigest_AndFreesTheLog()
    {
        var log = RunLog.Open(_repo.Path, "test", "test", "sh")!;
        var record = new RunRecord { Id = "abc123", Command = "sh", Args = [], State = RunState.Exited, ExitCode = 1 };
        Assert.Throws<IOException>(() => log.Complete(record, () => throw new IOException("the store is full")));
        Assert.Contains("exit 1", File.ReadAllText(DigestPath));
        using var next = RunLog.Open(_repo.Path, "test", "test", "sh");
        Assert.NotNull(next);
    }

    /// <summary>A log file on a disk that is full by the time the log is closed.</summary>
    sealed class FillingDisk : MemoryStream
    {
        public bool Full { get; set; }
        void Check() { if (Full) throw new IOException("No space left on device"); }
        public override void Write(byte[] buffer, int offset, int count) { Check(); base.Write(buffer, offset, count); }
        public override void Write(ReadOnlySpan<byte> buffer) { Check(); base.Write(buffer); }
        public override void Flush() { Check(); base.Flush(); }
    }

    /// <summary>A stderr that cannot be written, and that says whether the outcome was saved when it was tried.</summary>
    sealed class BrokenStderr(Func<bool> saved) : StringWriter
    {
        public List<(string Line, bool Saved)> Tried { get; } = [];
        public override void WriteLine(string? value)
        {
            Tried.Add((value ?? "", saved()));
            throw new IOException("Broken pipe");
        }
    }

    [Fact]
    public void WhatWentWrongWithTheLog_IsSaidOnceTheOutcomeIsSaved_AndAStderrThatFailsCostsNothing()
    {
        var disk = new FillingDisk();
        var log = RunLog.Open(_repo.Path, "test", "test", "sh", path =>
        {
            File.WriteAllText(path, "");
            return disk;
        })!;
        log.Write("the last line");
        disk.Full = true;
        var saved = false;
        var stderr = new BrokenStderr(() => saved);
        var prevErr = Console.Error;
        Console.SetError(stderr);
        try
        {
            log.Complete(new RunRecord { Id = "abc123", Command = "sh", Args = [], State = RunState.Exited, ExitCode = 1 }, () => saved = true);
        }
        finally { Console.SetError(prevErr); }

        Assert.Collection(stderr.Tried,
            t => { Assert.Contains("No space left on device", t.Line); Assert.True(t.Saved); },
            t => { Assert.Contains("failures logged to", t.Line); Assert.True(t.Saved); });
        Assert.Contains("capture:  failed", File.ReadAllText(DigestPath));
        using var next = RunLog.Open(_repo.Path, "test", "test", "sh");
        Assert.NotNull(next);
    }
}
