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
        AdmittedCores = 1, AdmittedMemMb = 512, Arbitrated = true, RunnerPid = tman.Id, RunnerStartUtc = tman.StartTime.ToUniversalTime(),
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
        using (Look.Open()) together = [.. all.Select(r => Admission.Position(r, all))];
        Assert.InRange(asked(), 1, Waiting);
        Assert.Equal(apart, together);
        Assert.Equal(Enumerable.Range(1, Waiting).Select(i => (int?)i), together);
    }

    [UnixFact("starts sleep as another tman")]
    public void WhatEndsARun_IsAskedAfreshWithinALook_AndTheNextLookAsksAgain()
    {
        var tman = Another();
        var r = Line(1, tman)[0];
        using (Look.Open())
        {
            Assert.True(Look.Alive(r));
            tman.Kill();
            tman.WaitForExit();
            using (Look.Open()) Assert.True(Look.Alive(r)); // the outer look's answer
            Assert.True(Look.Alive(r));                          // which the inner one's end leaves
            Assert.False(Reaper.RunnerAlive(r));
        }
        Assert.False(Look.Alive(r));
        using (Look.Open()) Assert.False(Look.Alive(r));
    }

    [Fact]
    public void AReportGoesByTheRecordsItRead_WhileAPassReadsThemAnew()
    {
        Store.EnsureDirs();
        var read = new RunRecord
        {
            Id = "read00000000", Command = "x", Args = [], State = RunState.Running, Queue = "compile", AdmittedUtc = DateTime.UtcNow,
        };
        using (Look.Open([read])) Assert.Same(read, Assert.Single(MachineMemory.OwnAdmitted()));
        using (Look.Open()) Assert.Empty(MachineMemory.OwnAdmitted());
        Assert.Empty(MachineMemory.OwnAdmitted());
    }

    [Fact]
    public void AHoldsFigures_AreReadOnceALook_AndAgainOnceItWroteThem()
    {
        Store.EnsureDirs();
        void Used(int mb) => File.WriteAllText(Store.MarkerPath("hold-usage.h1.use"), $"{{\"peakMemMb\":{mb},\"peakCores\":1,\"cpuSeconds\":1}}");
        Used(100);
        using (Look.Open())
        {
            Assert.Equal(100, HoldUsage.ReadSide("h1")?.PeakMemMb);
            Used(200);
            Assert.Equal(100, HoldUsage.ReadSide("h1")?.PeakMemMb);
            Assert.Equal(200, HoldUsage.ReadSide("h1", out _)?.PeakMemMb); // what writes it never goes by the look
            Look.SideChanged("h1");
            Assert.Equal(200, HoldUsage.ReadSide("h1")?.PeakMemMb);
            Used(300);
        }
        Assert.Equal(300, HoldUsage.ReadSide("h1")?.PeakMemMb);
    }

    [Fact]
    public void TheMachinesPriority_IsOneForALook_AndReadAgainAfterIt()
    {
        var r = new RunRecord
        {
            Id = "ci1", Command = "x", Args = [], State = RunState.Queued, Queue = "compile", QueuedUtc = DateTime.UtcNow,
            Labels = new() { ["kind"] = "ci" },
        };
        void HeadStart(string minutes) => _home.WriteFile("tman.kdl",
            $"queue \"compile\" {{\n    cores 1\n    mem 1g\n}}\npriority {{ kind \"ci\"; head-start \"{minutes}\" }}\n");
        TimeSpan Ahead() => r.QueuedUtc!.Value - Admission.LineTime(r);
        HeadStart("5m");
        Assert.Equal(TimeSpan.FromMinutes(5), Ahead());
        using (Look.Open())
        {
            HeadStart("7m");
            Assert.Equal(TimeSpan.FromMinutes(5), Ahead());
        }
        Assert.Equal(TimeSpan.FromMinutes(7), Ahead());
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
        var tman = Another();
        // the queue is full, so each stays in line and is given its place
        var full = Line(1, tman, "holds")[0];
        (full.State, full.AdmittedUtc, full.Hold, full.OwnerPid) = (RunState.Running, DateTime.UtcNow, true, tman.Id);
        Store.Save(full);
        foreach (var r in Line(Waiting, tman)) Store.Save(r);
        var asked = Asked();
        Assert.Equal(Arbiter.Outcome.Done, Arbiter.Pass("compile", null, TimeSpan.FromSeconds(5)));
        var count = asked();
        Assert.Equal(Enumerable.Range(1, Waiting).Select(i => (int?)i),
            Store.LoadLive().Where(r => r.State == RunState.Queued).OrderBy(r => r.Id, StringComparer.Ordinal).Select(r => r.Waiting?.Position));
        Assert.InRange(count, Waiting, 4 * Waiting);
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
