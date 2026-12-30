using Tman;
using Xunit;

namespace Tman.Tests;

/// <summary>A run whose queue-timeout ran out finds its place again when it asks again soon (<see cref="KeptPlace"/>).</summary>
[Collection("cwd")]
public class KeptPlaceTests : IDisposable
{
    readonly TempDir _home = new();
    readonly string? _prevHome = Environment.GetEnvironmentVariable("TMAN_HOME");
    readonly string? _prevParent = Environment.GetEnvironmentVariable(Runner.ParentIdEnvVar);
    readonly NamedQueue _q;

    public KeptPlaceTests()
    {
        Environment.SetEnvironmentVariable("TMAN_HOME", _home.Path);
        Environment.SetEnvironmentVariable(Runner.ParentIdEnvVar, null);
        _home.WriteFile("tman.kdl", "queue \"q\" {\n    cores 8\n    mem 8g\n}\nqueue \"other\" {\n    cores 8\n    mem 8g\n}\n");
        _q = Config.Queue("q") with { Timeout = TimeSpan.FromMilliseconds(300) };
        // the queue is full, so whoever asks gives up
        var full = Run("full", "/full");
        (full.State, full.AdmittedUtc, full.AdmittedCores, full.AdmittedMemMb, full.QueuedUtc) = (RunState.Running, DateTime.UtcNow, 8, 500, DateTime.UtcNow);
        Store.Save(full);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("TMAN_HOME", _prevHome);
        Environment.SetEnvironmentVariable(Runner.ParentIdEnvVar, _prevParent);
        _home.Dispose();
    }

    static RunRecord Run(string name, string cwd = "/work")
    {
        var me = ProcUtil.OwnStart();
        return new RunRecord
        {
            Id = Guid.NewGuid().ToString("N")[..12], Name = name, Command = "/bin/sh", Args = [], Group = name + "@" + cwd, Queue = "q", Cwd = cwd,
            StartedUtc = DateTime.UtcNow, HeartbeatUtc = DateTime.UtcNow, Pid = Environment.ProcessId, ChildStartUtc = me.Utc, ChildStartTicks = me.Ticks,
            RunnerPid = Environment.ProcessId, RunnerStartUtc = me.Utc, RunnerStartTicks = me.Ticks,
        };
    }

    async Task<RunRecord> GivesUp(RunRecord r, DateTime? lineSince = null, NamedQueue? queue = null, bool exclusive = false)
    {
        Assert.False(await Admission.ClaimAdmission(r, queue ?? _q, new Admission.AdmissionCost(8, 500), exclusive, null, null, default, lineSince: lineSince));
        return r;
    }

    string[] Marks() => Directory.GetFiles(Path.Combine(_home.Path, "runs"), "*" + KeptPlace.Extension + "*");

    [UnixFact("writes records this process's runner owns")]
    public async Task TryAfterTry_ItWaitsSinceTheFirst()
    {
        var first = await GivesUp(Run("suite"));
        Assert.True(first.QueueTimedOut);
        var second = await GivesUp(Run("suite"));
        var third = await GivesUp(Run("suite"));
        Assert.Equal(first.QueuedUtc, second.QueuedUtc);
        Assert.Equal(first.QueuedUtc, third.QueuedUtc);
        Assert.Single(Marks());
    }

    [UnixFact("writes records this process's runner owns")]
    public async Task ItStandsAheadOfOneThatJoinedWhileItWasAway()
    {
        await GivesUp(Run("suite"));
        var younger = Run("younger");
        (younger.State, younger.QueuedUtc, younger.AdmittedCores, younger.AdmittedMemMb, younger.Arbitrated) = (RunState.Queued, DateTime.UtcNow, 8, 500, true);
        Store.Save(younger);
        Assert.Equal(1, (await GivesUp(Run("suite"))).Waiting!.Position);
        Assert.Equal(2, (await GivesUp(Run("stranger"))).Waiting!.Position);
    }

    [UnixFact("writes records this process's runner owns")]
    public async Task ThePlaceIsThatRunsOwn_InThatQueueAndDirectory()
    {
        var first = await GivesUp(Run("suite"));
        foreach (var r in new[] { Run("another"), Run("suite", "/elsewhere") }) Assert.True((await GivesUp(r)).QueuedUtc > first.QueuedUtc);
        var full = Run("full too", "/full");
        (full.Queue, full.State, full.AdmittedUtc, full.AdmittedCores, full.AdmittedMemMb, full.QueuedUtc) = ("other", RunState.Running, DateTime.UtcNow, 8, 500, DateTime.UtcNow);
        Store.Save(full);
        Assert.True((await GivesUp(Run("suite"), queue: Config.Queue("other") with { Timeout = _q.Timeout })).QueuedUtc > first.QueuedUtc);
        Assert.Equal(first.QueuedUtc, (await GivesUp(Run("suite"))).QueuedUtc);
    }

    [Fact]
    public void OneGetsIt_Once_AndOnlyInTime()
    {
        var now = DateTime.UtcNow;
        RunRecord Waited() { var r = Run("suite"); r.QueuedUtc = now.AddMinutes(-9); return r; }
        KeptPlace.Keep(Waited(), now);
        Assert.Equal(now.AddMinutes(-9), KeptPlace.Take(Run("suite"), now + KeptPlace.For));
        Assert.Null(KeptPlace.Take(Run("suite"), now));
        KeptPlace.Keep(Waited(), now);
        Assert.Null(KeptPlace.Take(Run("suite"), now + KeptPlace.For + TimeSpan.FromSeconds(1)));
        Assert.Empty(Marks());
    }

    [Fact]
    public void OfManyThatAskAtOnce_OneGetsIt()
    {
        var now = DateTime.UtcNow;
        var r = Run("suite");
        r.QueuedUtc = now.AddMinutes(-9);
        for (var round = 0; round < 20; round++)
        {
            KeptPlace.Keep(r, now);
            var asking = Enumerable.Range(0, 8).Select(_ => Run("suite")).ToList();
            Assert.Equal(1, asking.AsParallel().WithDegreeOfParallelism(8).Count(a => KeptPlace.Take(a, now) is not null));
        }
    }

    [UnixFact("writes records this process's runner owns")]
    public async Task AHold_AndARunAlone_KeepNone_AndAPlaceBroughtAlongIsTheOneThatCounts()
    {
        var hold = Run("job");
        hold.Hold = true;
        await GivesUp(hold);
        await GivesUp(Run("alone"), exclusive: true);
        Assert.Empty(Marks());
        await GivesUp(Run("suite"));
        var since = DateTime.UtcNow.AddMinutes(-3);
        Assert.Equal(since, (await GivesUp(Run("suite"), lineSince: since)).QueuedUtc);
    }

    [UnixFact("writes records this process's runner owns")]
    public async Task AMarkNobodyCanRead_IsNoPlace_AndStopsNothing()
    {
        var first = await GivesUp(Run("suite"));
        File.WriteAllText(Marks().Single(), "half a li");
        Assert.True((await GivesUp(Run("suite"))).QueuedUtc > first.QueuedUtc);
    }
}
