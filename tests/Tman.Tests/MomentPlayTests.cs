using Tman;
using Tman.Replay;
using Xunit;

namespace Tman.Tests;

/// <summary>
/// `tman-replay moment` once judged a whole window by the core budget of its last queued record. On a machine that shares its cores with its other
/// side the budget moves within minutes, so the replay started runs the machine had no budget for, and the two rules it compared differed on them.
/// </summary>
[Collection("cwd")] // the play moves tman's clock
public sealed class MomentPlayTests
{
    static readonly DateTime From = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc), To = From.AddMinutes(30);

    static RunRecord Run(string id, double queued, double? admitted, double cores) => new()
    {
        Id = id, Command = "sh", Args = [], Group = "g", Queue = "default", AdmittedCores = cores, AdmittedMemMb = 512, AdmittedSlots = 1,
        State = admitted is null ? RunState.Killed : RunState.Exited, QueuedUtc = From.AddMinutes(queued),
        AdmittedUtc = admitted is { } a ? From.AddMinutes(a) : null, HeartbeatUtc = From.AddMinutes(60),
    };

    // one core is taken for the whole window; the other run asks for four
    static List<RunRecord> Records() => [Run("running", -10, -10, 1), Run("waiting", 0, 20, 4)];

    static double StartOf(string id, params MomentPlay.Sample[] samples)
    {
        var recorded = Records().ToDictionary(r => r.Id);
        var play = new MomentPlay(new NamedQueue("default", 10, 32768, TimeSpan.FromDays(1), 1, 1024), recorded,
            recorded.Values.ToDictionary(r => r.Id, r => r.HeartbeatUtc), samples, From, To);
        return play.Starts(rule: false, Records(), []).TryGetValue(id, out var at) ? (at - From).TotalMinutes : -1;
    }

    static MomentPlay.Sample At(double minute, double free, double? budget) => new(From.AddMinutes(minute), free, 16384, null, budget);

    [Fact]
    public void ARunStartsByTheBudgetOfItsMoment_NotByTheOneOfTheLastRecord()
    {
        // the other side holds the machine down to 2 cores up to minute 12, then gives them back; the nearest sample changes at minute 11
        var start = StartOf("waiting", At(0, 0, 2), At(5, 0, 2), At(10, 0, 2), At(12, 9, 10), At(20, 9, 10));
        Assert.InRange(start, 11, 11.2);
    }

    [Fact]
    public void WithoutABudgetInTheSamples_TheLastRecordsBudgetHolds() => Assert.Equal(0, StartOf("waiting", At(0, 9, null)));
}
