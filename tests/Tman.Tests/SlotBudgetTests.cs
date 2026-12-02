using Tman;
using Xunit;

namespace Tman.Tests;

/// <summary>
/// A queue's count budget (`slots N`): at most N slot-costing admissions at once, whatever they cost
/// in cores and memory — four agents are four slots however little CPU they use. Asked of
/// <see cref="Admission.Admits"/> directly, the one rule both admission and `tman queue` read, with
/// records this test owns (its own pid is every waiter's runner, so each waiter is live).
/// </summary>
[Collection("cwd")]
public class SlotBudgetTests
{
    static readonly NamedQueue Agents = new("agents", Cores: 8, MemMb: 16384, TimeSpan.FromHours(1), 0, 0, Slots: 2);
    static readonly NamedQueue Plain = new("plain", Cores: 8, MemMb: 16384, TimeSpan.FromHours(1), 1, 1024);

    static int _seq;

    static RunRecord Record(NamedQueue q, bool admitted, TimeSpan ago, int? slots, double cores = 0, long mem = 0, bool hold = true)
    {
        var me = ProcUtil.OwnStart();
        var at = DateTime.UtcNow - ago;
        return new RunRecord
        {
            Id = $"r{Interlocked.Increment(ref _seq):D15}", Command = "hold", Args = [],
            State = admitted ? RunState.Running : RunState.Queued, Queue = q.Name,
            QueuedUtc = at, AdmittedUtc = admitted ? at : null,
            AdmittedCores = cores, AdmittedMemMb = mem, AdmittedSlots = slots, Hold = hold,
            StartedUtc = at, HeartbeatUtc = DateTime.UtcNow,
            RunnerPid = Environment.ProcessId, RunnerStartUtc = me.Utc, RunnerStartTicks = me.Ticks,
        };
    }

    static bool Admits(NamedQueue q, RunRecord candidate, List<RunRecord> all) =>
        Admission.Admits(candidate, q, Admission.CostOf(candidate), exclusive: false, all,
            Admission.AdmittedRuns(q.Name, all), outside: null);

    [Fact]
    public void ZeroCostBookings_AreCappedByTheSlotBudget()
    {
        var a = Record(Agents, admitted: true, TimeSpan.FromMinutes(3), slots: 1);
        var b = Record(Agents, admitted: true, TimeSpan.FromMinutes(2), slots: 1);
        var c = Record(Agents, admitted: false, TimeSpan.FromMinutes(1), slots: 1);
        // the lone-run rule admits anything beside nothing booked in cores and memory; the slot
        // count must not be waved through by it
        Assert.False(Admits(Agents, c, [a, b, c]));
        Assert.True(Admits(Agents, c, [a, c]));
    }

    [Fact]
    public void ABookingThatTakesNoSlot_IsNotCountedAgainstTheBudget()
    {
        var a = Record(Agents, admitted: true, TimeSpan.FromMinutes(3), slots: 1);
        var b = Record(Agents, admitted: true, TimeSpan.FromMinutes(2), slots: 1);
        var free = Record(Agents, admitted: false, TimeSpan.FromMinutes(1), slots: null);
        Assert.True(Admits(Agents, free, [a, b, free]));
    }

    [Fact]
    public void ALoneBookingLargerThanTheBudget_IsAdmitted_AsALoneRunIsForCores()
    {
        var big = Record(Agents, admitted: false, TimeSpan.FromMinutes(1), slots: 5);
        Assert.True(Admits(Agents, big, [big]));
        var a = Record(Agents, admitted: true, TimeSpan.FromMinutes(2), slots: 1);
        Assert.False(Admits(Agents, big, [a, big]));
    }

    [Fact]
    public void AQueueWithoutSlots_AdmitsExactlyAsBefore_WhateverSlotsARecordCarries()
    {
        // without a budget the count is never read: ten admitted zero-cost holds and one more
        var all = Enumerable.Range(0, 10).Select(i => Record(Plain, admitted: true, TimeSpan.FromMinutes(20 - i), slots: 1)).ToList();
        var next = Record(Plain, admitted: false, TimeSpan.FromMinutes(1), slots: 1);
        all.Add(next);
        Assert.True(Admits(Plain, next, all));
        Assert.Equal(0, Plain.DefaultSlots);
        Assert.Equal(1, Agents.DefaultSlots);
        // and Fits is the old arithmetic: cores bound as before
        var heavy = new Admission.AdmissionCost(6, 1024, 1);
        Assert.False(Admission.Fits(heavy, [new Admission.AdmissionCost(4, 1024, 0)], Plain));
        Assert.True(Admission.Fits(heavy, [new Admission.AdmissionCost(2, 1024, 0)], Plain));
    }

    [Fact]
    public void AStarvingWaiter_DoesNotPassTheSlotBudget()
    {
        var saved = Admission.StarvationBound;
        Admission.StarvationBound = TimeSpan.FromMinutes(1);
        try
        {
            // every admitted booking is a hold, so the starvation rule would start a starving run
            // "whatever holds remain" — but a slot cap that starvation passes is no cap
            var a = Record(Agents, admitted: true, TimeSpan.FromMinutes(30), slots: 1);
            var b = Record(Agents, admitted: true, TimeSpan.FromMinutes(29), slots: 1);
            var starving = Record(Agents, admitted: false, TimeSpan.FromMinutes(10), slots: 1, hold: false);
            Assert.False(Admits(Agents, starving, [a, b, starving]));
            Assert.True(Admits(Agents, starving, [a, starving]));
        }
        finally { Admission.StarvationBound = saved; }
    }

    [Fact]
    public void AStarvingSlotWaiter_TakesTheNextSlotAheadOfALaterHold()
    {
        var saved = Admission.StarvationBound;
        Admission.StarvationBound = TimeSpan.FromMinutes(1);
        try
        {
            var a = Record(Agents, admitted: true, TimeSpan.FromMinutes(30), slots: 1);
            var starving = Record(Agents, admitted: false, TimeSpan.FromMinutes(10), slots: 1, hold: false);
            var later = Record(Agents, admitted: false, TimeSpan.FromSeconds(5), slots: 1);
            // a hold ordinarily passes a starving waiter, which starts beside holds anyway; in a
            // slot queue the hold would take the starving waiter's slot, so it waits behind it
            Assert.False(Admits(Agents, later, [a, starving, later]));
            Assert.True(Admits(Agents, starving, [a, starving, later]));
        }
        finally { Admission.StarvationBound = saved; }
    }

    [Fact]
    public void SlotWaiters_KeepArrivalOrder()
    {
        var a = Record(Agents, admitted: true, TimeSpan.FromMinutes(30), slots: 1);
        var first = Record(Agents, admitted: false, TimeSpan.FromMinutes(2), slots: 1);
        var second = Record(Agents, admitted: false, TimeSpan.FromMinutes(1), slots: 1);
        Assert.False(Admits(Agents, second, [a, first, second]));
        Assert.True(Admits(Agents, first, [a, first, second]));
    }

    [Fact]
    public void AnExclusiveRun_NeedsAFreeSlotToo()
    {
        var a = Record(Agents, admitted: true, TimeSpan.FromMinutes(3), slots: 1);
        var b = Record(Agents, admitted: true, TimeSpan.FromMinutes(2), slots: 1);
        var ex = Record(Agents, admitted: false, TimeSpan.FromMinutes(1), slots: 1, hold: false);
        ex.Exclusive = true;
        var all = new List<RunRecord> { a, b, ex };
        Assert.False(Admission.Admits(ex, Agents, Admission.CostOf(ex), exclusive: true, all, Admission.AdmittedRuns("agents", all), null));
        all = [a, ex];
        Assert.True(Admission.Admits(ex, Agents, Admission.CostOf(ex), exclusive: true, all, Admission.AdmittedRuns("agents", all), null));
    }
}
