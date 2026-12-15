using System.Text.Json;
using Tman;
using Xunit;

namespace Tman.Tests;

/// <summary>When a machine would finish a run that joined its queue now (<see cref="Offer"/>).</summary>
[Collection("cwd")]
public sealed class OfferTests
{
    static readonly DateTime Now = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
    static readonly NamedQueue Q = new("q", Cores: 8, MemMb: 8192, TimeSpan.FromHours(1), 1, 1024);

    static RunRecord Run(string id, long mem, int? admittedAgo = null, int queuedAgo = 0, bool hold = false, double cores = 1) => new()
    {
        Id = id, Command = "sh", Args = [], Queue = "q", Hold = hold, State = admittedAgo is null ? RunState.Queued : RunState.Running,
        QueuedUtc = Now.AddSeconds(-(admittedAgo ?? queuedAgo)), AdmittedUtc = admittedAgo is { } a ? Now.AddSeconds(-a) : null,
        AdmittedCores = cores, AdmittedMemMb = mem,
    };

    static Offer.Answer Ask(RunRecord run, List<RunRecord> live, Dictionary<string, double[]> walls) =>
        Offer.Of(run, Q, live, null, r => walls.TryGetValue(r.Id, out var w) ? w : [], 5, Now);

    [Fact]
    public void AnEmptyMachineStartsItNow()
    {
        var a = Ask(Run("me", 4096), [], new() { ["me"] = [60] });
        Assert.Equal((new Offer.Range(0, 0), new Offer.Range(60, 60)), (a.Start, a.Finish));
        Assert.Equal((0, 0, 0.125, 0.5), (a.CoresShareBefore, a.MemShareBefore, a.CoresShareAfter, a.MemShareAfter));
    }

    [Fact]
    public void ItWaitsForWhatRuns_AndForTheLineAheadOfIt()
    {
        var live = new List<RunRecord> { Run("running", 6000, admittedAgo: 40), Run("ahead", 6000, queuedAgo: 10) };
        var a = Ask(Run("me", 6000), live, new() { ["running"] = [100], ["ahead"] = [30], ["me"] = [5] });
        Assert.Equal(90, a.Start.Likely);    // 60 s left of the one, then 30 of the other
        Assert.Equal(95, a.Finish.Likely);
        // the line it was asked about is as it was
        Assert.Null(live[1].AdmittedUtc);
        Assert.Equal(RunState.Queued, live[1].State);
    }

    [Fact]
    public void ASpreadOfDurationsGivesALikelyAndALateTime()
    {
        var a = Ask(Run("me", 6000), [Run("running", 6000, admittedAgo: 0)],
            new() { ["running"] = [10, 10, 10, 10, 10, 10, 10, 1000, 1000, 1000], ["me"] = [5] });
        Assert.Equal(10, a.Start.Likely);
        Assert.Equal(1000, a.Start.Late);
    }

    [Fact]
    public void BesideAServiceThatNeverEnds_ItStartsAtTheStarvationBound_AndAHoldNever()
    {
        var service = Run("service", 6000, admittedAgo: 5000, hold: true);
        var a = Ask(Run("me", 6000), [service], new() { ["me"] = [5] });
        Assert.Equal(Admission.StarvationBound.TotalSeconds, a.Start.Likely);
        Assert.Equal(Offer.Horizon.TotalSeconds, Ask(Run("me", 6000, hold: true), [service], new() { ["me"] = [5] }).Start.Likely);
    }

    [Fact]
    public void ARunThatOutlastedItsHistoryIsNotAboutToEnd()
    {
        // 40 s in, one of the two it may still be; 60 s in, only the longer one
        Assert.Contains(Offer.Remaining([50, 100], TimeSpan.FromSeconds(40), new Random(1)).TotalSeconds, new double[] { 10, 60 });
        Assert.Equal(40, Offer.Remaining([50, 100], TimeSpan.FromSeconds(60), new Random(1)).TotalSeconds);
        Assert.Equal(60, Offer.Remaining([50, 100], TimeSpan.FromSeconds(120), new Random(1)).TotalSeconds);
    }

    [Fact]
    public async Task TheCommandAnswersForThisMachine()
    {
        using var home = new TempDir();
        using var cwd = new TempDir();
        home.WriteFile("tman.kdl", "queue \"default\" {\n    cores 4\n    mem 4g\n}\n");
        var p = await TmanProcess.Run(home.Path, cwd.Path, null, "offer", "--json", "--cores", "2", "--mem", "8g");
        Assert.Equal(0, p.Exit);
        using var doc = JsonDocument.Parse(p.Out);
        Assert.False(doc.RootElement.GetProperty("fits").GetBoolean());
        Assert.Equal(0, doc.RootElement.GetProperty("runsKnown").GetInt32());
        Assert.True(doc.RootElement.GetProperty("finishSeconds").GetProperty("late").GetDouble() >= 600);
    }
}
