using System.Diagnostics;
using Tman;
using Xunit;

namespace Tman.Tests;

/// <summary>A look at a line asks the system once about each run's tman, however many of the line's readers want to know it.</summary>
[Collection("cwd")] // changes TMAN_HOME
public class OneLookTests : IDisposable
{
    const int Waiting = 40;
    readonly TempDir _home = new();
    readonly string? _before = Environment.GetEnvironmentVariable("TMAN_HOME");
    readonly List<Process> _started = [];
    static readonly IReadOnlyDictionary<string, string> NoLabels = new Dictionary<string, string>();

    public OneLookTests()
    {
        Environment.SetEnvironmentVariable("TMAN_HOME", _home.Path);
        _home.WriteFile("tman.kdl", "queue \"compile\" {\n    cores 1\n    mem 1g\n}\n");
    }

    public void Dispose()
    {
        Reaper.LifeCheckForTest.Value = null;
        foreach (var p in _started) { p.Kill(); p.WaitForExit(); p.Dispose(); }
        Environment.SetEnvironmentVariable("TMAN_HOME", _before);
        _home.Dispose();
    }

    /// <summary>A process that is not this one, whose life must therefore be asked for.</summary>
    Process Another()
    {
        var p = Process.Start("sleep", "300");
        _started.Add(p);
        return p;
    }

    static List<RunRecord> Line(int n, Process tman, string prefix = "waits") => [.. Enumerable.Range(0, n).Select(i => new RunRecord
    {
        Id = $"{prefix}{i:0000}", Command = "/bin/sh", Args = [], State = RunState.Queued, Queue = "compile", Cwd = "/",
        QueuedUtc = DateTime.UtcNow.AddSeconds(i - n), StartedUtc = DateTime.UtcNow, HeartbeatUtc = DateTime.UtcNow,
        AdmittedCores = 1, AdmittedMemMb = 512, RunnerPid = tman.Id, RunnerStartUtc = tman.StartTime.ToUniversalTime(),
    })];

    /// <summary>Counts the questions from here on, in this test and what it starts.</summary>
    static Func<int> Asked()
    {
        var n = 0;
        Reaper.LifeCheckForTest.Value = _ => Interlocked.Increment(ref n);
        return () => Volatile.Read(ref n);
    }

    [UnixFact("starts sleep as another tman")]
    public void ThePlacesOfALine_AskAboutEachRunOnce_AndAreTheSame()
    {
        var all = Line(Waiting, Another());
        var asked = Asked();
        var apart = all.Select(r => Admission.Position(r, all)).ToList();
        Assert.Equal(Waiting * (Waiting - 1) / 2, asked());

        asked = Asked();
        List<int?> together;
        using (Reaper.OneLook()) together = [.. all.Select(r => Admission.Position(r, all))];
        Assert.InRange(asked(), 1, Waiting);
        Assert.Equal(apart, together);
        Assert.Equal(Enumerable.Range(1, Waiting).Select(i => (int?)i), together);
    }

    [UnixFact("starts sleep as another tman")]
    public void WhatEndsARun_IsAskedAfreshWithinALook_AndTheNextLookAsksAgain()
    {
        var tman = Another();
        var r = Line(1, tman)[0];
        using (Reaper.OneLook())
        {
            Assert.True(Reaper.SeenAlive(r));
            tman.Kill();
            tman.WaitForExit();
            using (Reaper.OneLook()) Assert.True(Reaper.SeenAlive(r)); // the outer look's answer
            Assert.True(Reaper.SeenAlive(r));                          // which the inner one's end leaves
            Assert.False(Reaper.RunnerAlive(r));
        }
        Assert.False(Reaper.SeenAlive(r));
        using (Reaper.OneLook()) Assert.False(Reaper.SeenAlive(r));
    }

    [UnixTheory("starts sleep as another tman")]
    [InlineData("queue", "--json")]
    [InlineData("queue", "compile")]
    [InlineData("list", "--json")]
    [InlineData("list", null)]
    public async Task AReportOfALine_AsksAboutEachRunAtMostTwice(string command, string? argument)
    {
        Store.EnsureDirs();
        foreach (var r in Line(Waiting, Another())) Store.Save(r);
        var asked = Asked();
        Assert.Equal(0, await Program.Main(argument is null ? [command] : [command, argument]));
        // once by the sweep before it, which may end a run and so asks for itself, and once for the report
        Assert.InRange(asked(), Waiting, 2 * Waiting);
    }

    [UnixFact("starts sleep as another tman")]
    public void APassOfTheArbiter_AsksAboutEachRunAFewTimes()
    {
        Store.EnsureDirs();
        // more than the queue has, so that each stays in line and is given its reason
        foreach (var r in Line(Waiting, Another())) { r.AdmittedCores = 1; r.AdmittedMemMb = 4096; Store.Save(r); }
        var asked = Asked();
        Arbiter.Pass("compile", null, TimeSpan.FromSeconds(5));
        Assert.Equal(Waiting, Store.LoadLive().Count(r => r is { State: RunState.Queued, AdmittedUtc: null }));
        Assert.InRange(asked(), Waiting, 4 * Waiting);
    }

    sealed class Told : StringWriter
    {
        public readonly TaskCompletionSource Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int AskedAtReady;
        public required Func<int> Asked;
        public required string Awaited;
        public readonly TaskCompletionSource Seen = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override void WriteLine(string? value)
        {
            if (value!.Contains("\"event\":\"ready\"")) { AskedAtReady = Asked(); Ready.TrySetResult(); }
            if (value.Contains(Awaited)) Seen.TrySetResult();
        }
    }

    [UnixFact("starts sleep as another tman")]
    public async Task APassOfAWatch_AsksAboutEachRunOnce()
    {
        Store.EnsureDirs();
        foreach (var r in Line(Waiting, Another())) Store.Save(r);
        using var stop = new CancellationTokenSource();
        var told = new Told { Asked = Asked(), Awaited = "\"id\":\"waits0039\"" };
        var watch = Task.Run(() => Watch.Follow(null, NoLabels, told, stop.Token));
        await told.Ready.Task.WaitAsync(TimeSpan.FromSeconds(30));
        stop.Cancel();
        Assert.Equal(0, await watch.WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.True(told.Seen.Task.IsCompleted);
        Assert.InRange(told.AskedAtReady, 1, Waiting);
    }

    [UnixFact("starts sleep as another tman")]
    public async Task ALineThatNeverRests_IsLookedAtFourTimesASecond_AndItsLastChangeIsTold()
    {
        Store.EnsureDirs();
        var tman = Another();
        var two = Line(2, tman); // the second's place asks about the first: one question a pass
        foreach (var r in two) Store.Save(r);
        using var stop = new CancellationTokenSource();
        var told = new Told { Asked = Asked(), Awaited = "\"id\":\"last0000\"" };
        var watch = Task.Run(() => Watch.Follow(null, NoLabels, told, stop.Token));
        await told.Ready.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var (before, since) = (told.Asked(), Stopwatch.StartNew());
        while (since.Elapsed < TimeSpan.FromSeconds(3))
        {
            two[0].HeartbeatUtc = DateTime.UtcNow;
            Store.Save(two[0]);
            await Task.Delay(5);
        }
        var (passes, took) = (told.Asked() - before, since.Elapsed.TotalSeconds);
        var last = Line(1, tman, "last")[0];
        last.QueuedUtc = DateTime.UtcNow;
        Store.Save(last);
        await told.Seen.Task.WaitAsync(TimeSpan.FromSeconds(30));
        stop.Cancel();
        Assert.Equal(0, await watch.WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.InRange(passes, 2, (int)(took * 4) + 2);
    }

    [Theory]
    [InlineData(0, 250)]
    [InlineData(60, 190)]
    [InlineData(200, 50)]
    [InlineData(5000, 50)] // a pass that took long, or a watch woken after a rest: only a burst is waited for
    public void TheNextPassBeginsAQuarterSecondAfterTheLast(int since, int waits) =>
        Assert.Equal(TimeSpan.FromMilliseconds(waits), Watch.Pause(TimeSpan.FromMilliseconds(since)));
}
