using Tman;
using Xunit;

namespace Tman.Tests;

/// <summary>A watch outlives the runs it reports: what ends it is its reader, never a run that ended while it looked.</summary>
[Collection("cwd")] // changes TMAN_HOME
public class WatchTests : IDisposable
{
    readonly TempDir _home = new();
    readonly string? _before = Environment.GetEnvironmentVariable("TMAN_HOME");

    public WatchTests() => Environment.SetEnvironmentVariable("TMAN_HOME", _home.Path);

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("TMAN_HOME", _before);
        _home.Dispose();
    }

    // Watch.Follow, not Run: Run also ends when stdin closes, and a CI job's test host has a closed one
    static readonly IReadOnlyDictionary<string, string> NoLabels = new Dictionary<string, string>();

    /// <summary>Windows refuses it for a file the watch has open at that moment; the next round has other files.</summary>
    static void UnlessRead(Action change)
    {
        try { change(); }
        catch (Exception e) when (OperatingSystem.IsWindows() && (e is IOException or UnauthorizedAccessException)) { }
    }

    [Fact]
    public async Task RecordsThatComeAndGoWhileItLooks_DoNotEndIt()
    {
        Store.EnsureDirs();
        using var stop = new CancellationTokenSource();
        var watch = Task.Run(() => Watch.Follow(null, NoLabels, TextWriter.Null, stop.Token));
        // each record is there for a moment only, so some are gone between their name and their size being read
        var churn = Enumerable.Range(0, 2).Select(t => Task.Run(() =>
        {
            for (var i = 0; !stop.IsCancellationRequested; i++)
            {
                var files = Enumerable.Range(0, 40).Select(n => Store.RecordPathFor($"gone{t}x{i}x{n}")).ToList();
                foreach (var f in files) UnlessRead(() => File.WriteAllText(f, "not a record"));
                foreach (var f in files) UnlessRead(() => File.Delete(f));
            }
        })).ToArray();
        var ended = await Task.WhenAny(watch, Task.Delay(TimeSpan.FromSeconds(6)));
        var early = ended == watch;
        stop.Cancel();
        await Task.WhenAll(churn);
        Assert.Equal(0, await watch.WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.False(early, "the watch ended by itself while its reader was there");
    }

    [Fact]
    public void AFileGoneBeforeItsSizeWasRead_HasNoFingerprint()
    {
        Store.EnsureDirs();
        var path = Store.RecordPathFor("gone");
        // the listing gives the name and reads the size after it: a file gone in between is one that cannot be looked at
        Assert.Null(Watch.Fingerprint(new FileInfo(path)));
        File.WriteAllText(path, "12345");
        Assert.Equal(5, Watch.Fingerprint(new FileInfo(path))?.Length);
    }

    sealed class ClosedPipe : StringWriter
    {
        public override void WriteLine(string? value) => throw new IOException("Broken pipe");
    }

    [Fact]
    public async Task AReaderThatWentAway_EndsIt_WithoutAFailure() =>
        Assert.Equal(0, await Watch.Follow(null, NoLabels, new ClosedPipe(), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30)));
}
