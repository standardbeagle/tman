using Tman;
using Xunit;

namespace Tman.Tests;

/// <summary>The admission decision over one machine's state (LineView.Decide): by which door a waiter enters, and what it then books.</summary>
[Collection("cwd")] // reads Admission.StarvationBound, which tests of that collection change, and TMAN_HOME
public sealed class LineViewTests : IDisposable
{
    readonly string? _homeBefore = Environment.GetEnvironmentVariable("TMAN_HOME");
    readonly TempDir _home = new();

    public LineViewTests() => Environment.SetEnvironmentVariable("TMAN_HOME", _home.Path);

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("TMAN_HOME", _homeBefore);
        _home.Dispose();
    }

    static readonly NamedQueue Box = new("q", 16, 24 * 1024, TimeSpan.FromHours(8), 1, 1024) { CapsCpu = true };

    static RunRecord Run(string id, double cores, long memMb, bool admitted = false, History.Prediction? p = null) => new()
    {
        Id = id, Command = "x", Args = [], Queue = "q", RunnerPid = Environment.ProcessId, AdmittedCores = cores, AdmittedMemMb = memMb,
        QueuedUtc = Clock.UtcNow.AddMinutes(admitted ? -2 : -1), AdmittedUtc = admitted ? Clock.UtcNow.AddMinutes(-2) : null,
        State = admitted ? RunState.Running : RunState.Queued, Prediction = p,
    };

    static LineView View(RunRecord running, RunRecord waiter, Measured.Room? room, bool admits = true) =>
        new(Box, [running, waiter], [running]) { Room = room, RoomAdmits = admits, StartInRoom = room is null ? null : (_, _) => null };

    static Measured.Room Free(double cores, long memMb) => new() { FreeCores = cores, LastingCores = cores, FreeMemMb = memMb };

    [Fact]
    public void ABookingThatFitsIsAskedForBeforeTheRoom()
    {
        var (running, w) = (Run("a", 8, 8 * 1024, admitted: true), Run("w", 4, 4 * 1024));
        Assert.Equal(Door.Bookings, View(running, w, Free(0, 0)).Decide(w, Admission.CostOf(w)).Door);
        Assert.Equal(Door.Bookings, View(running, w, null).Decide(w, Admission.CostOf(w)).Door);
    }

    [Fact]
    public void TheRoomAdmitsWhereItIsOnAndOnlySaysSoWhereItWatches()
    {
        var running = Run("a", 8, 23 * 1024, admitted: true);
        var w = Run("w", 4, 4 * 1024, p: new History.Prediction { MemMb = 2 * 1024, Cores = 2 });
        var on = View(running, w, Free(2, 2 * 1024)).Decide(w, Admission.CostOf(w));
        Assert.Equal(Door.Room, on.Door);
        Assert.Equal((4, 2, 2 * 1024), (on.Cost.Cores, on.Takes.Cores, on.Takes.MemMb));   // it books what it asked for and takes what it is known to need
        var watching = View(running, w, Free(2, 2 * 1024), admits: false).Decide(w, Admission.CostOf(w));
        Assert.Equal((Door.None, true), (watching.Door, watching.RoomWould));
        Assert.Equal((Door.None, false), (View(running, w, Free(2, 1024)).Decide(w, Admission.CostOf(w)) is var no ? no.Door : default, no.RoomWould));
    }

    [Fact]
    public void WhatACoreTargetAddsOpensTheRoomOnlyToWorkThatCanGiveWay()
    {
        var running = Run("a", 14, 4 * 1024, admitted: true);
        Measured.Room Raised(double cores, double added) => new() { FreeCores = cores, LastingCores = cores, AddedCores = added, AddedLastingCores = added, FreeMemMb = 8 * 1024 };
        // no config here lists a repository, so nobody can be made to give way
        var w = Run("w", 4, 1024);
        w.Labels = new() { ["by"] = "agent", ["repo"] = "mine" };
        Assert.Equal(Door.Room, View(running, w, Raised(6, 2)).Decide(w, Admission.CostOf(w)).Door);
        Assert.Equal(Door.None, View(running, w, Raised(6, 4)).Decide(w, Admission.CostOf(w)).Door);
        // at fewer cores: 5 past the 2 the bookings leave, of the 6 free 1 is only added
        var big = Run("b", 7, 1024);
        Assert.Equal((Door.FewerCores, 5), View(running, big, Raised(6, 1)).Decide(big, Admission.CostOf(big), fewerCores: true) is var d ? (d.Door, d.Cost.Cores) : default);
    }

    // the head may not start into what a target adds, the agent's run behind it may: judged by that run's room, the head "fits now" and both wait
    [Fact]
    public void AHeadIsJudgedByItsOwnRoomNotByThatOfTheRunBehindIt()
    {
        _home.WriteFile("tman.kdl", "scheduler { take-back-repos \"mine\" }\n");
        var running = Run("a", 14, 4 * 1024, admitted: true);
        var (head, agents) = (Run("h", 8, 1024), Run("w", 3, 1024));
        head.QueuedUtc = Clock.UtcNow.AddMinutes(-2);
        agents.Labels = new() { ["by"] = "agent", ["repo"] = "mine" };
        LineView With(double added) => new(Box, [running, head, agents], [running])
        {
            Room = new() { FreeCores = 10, LastingCores = 10, AddedCores = added, AddedLastingCores = added, FreeMemMb = 8 * 1024 }, RoomAdmits = true, StartInRoom = (_, _) => null,
        };
        Assert.Equal(Door.None, With(6).Decide(head, Admission.CostOf(head)).Door);
        Assert.Equal(Door.Room, With(6).Decide(agents, Admission.CostOf(agents)).Door);
        Assert.Equal(Door.Room, With(0).Decide(head, Admission.CostOf(head)).Door);      // a head that does fit goes first
        Assert.Equal(Door.None, With(0).Decide(agents, Admission.CostOf(agents)).Door);
    }

    // what the history of the run behind says it needs says nothing of the head
    [Fact]
    public void AHeadIsNotJudgedByTheHistoryOfARunThatStartsAtFewerCores()
    {
        var running = Run("a", 14, 16 * 1024, admitted: true);
        var (head, small) = (Run("h", 4, 10 * 1024), Run("w", 6, 1024, p: new History.Prediction { MemMb = 1024, Cores = 6 }));
        head.QueuedUtc = Clock.UtcNow.AddMinutes(-2);
        var view = new LineView(Box, [running, head, small], [running]) { Room = Free(4, 6 * 1024), RoomAdmits = true, StartInRoom = (_, _) => null };
        Assert.Equal(Door.None, view.Decide(head, Admission.CostOf(head)).Door);
        Assert.Equal((Door.FewerCores, 4), view.Decide(small, Admission.CostOf(small), fewerCores: true) is var d ? (d.Door, d.Cost.Cores) : default);
    }

    [Fact]
    public void RoomTheMachineDoesNotHaveIsNoRoom()
    {
        var (running, w) = (Run("a", 8, 23 * 1024, admitted: true), Run("w", 4, 4 * 1024));
        var view = View(running, w, Free(8, 8 * 1024));
        Assert.Equal(Door.Room, view.Decide(w, Admission.CostOf(w)).Door);
        Assert.Equal(Door.None, (view with { FreeOnTheMachine = (_, _) => false }).Decide(w, Admission.CostOf(w)).Door);
    }

    [Fact]
    public void FewerCoresAreTheLastDoorAndOnlyWhereAsked()
    {
        var (running, w) = (Run("a", 12, 4 * 1024, admitted: true), Run("w", 6, 4 * 1024));
        var view = View(running, w, null);
        Assert.Equal(Door.None, view.Decide(w, Admission.CostOf(w)).Door);
        var fewer = view.Decide(w, Admission.CostOf(w), fewerCores: true);
        Assert.Equal((Door.FewerCores, 4), (fewer.Door, fewer.Cost.Cores));
        Assert.Equal(6, w.AdmittedCores);   // deciding writes nothing
    }

    [Fact]
    public void RoomKeptForAnotherLineIsLeftAloneAndNamedAsWhatHolds()
    {
        var (running, w) = (Run("a", 8, 8 * 1024, admitted: true), Run("w", 6, 4 * 1024));
        var free = View(running, w, null);
        var kept = free with { Kept = new(Box with { Cores = 12 }, 4, _ => true, free.Line) };
        Assert.False(free.OnlyKeptRoomHolds(w, Admission.CostOf(w)));
        Assert.Equal(Door.None, kept.Decide(w, Admission.CostOf(w)).Door);
        Assert.True(kept.OnlyKeptRoomHolds(w, Admission.CostOf(w)));
        var small = Run("s", 4, 1024);
        Assert.Equal(Door.Bookings, (kept with { Line = [running, small], Kept = kept.Kept! with { Line = [running, small] } }).Decide(small, Admission.CostOf(small)).Door);
        Assert.Equal(Door.None, (kept with { Line = [running, small], Kept = kept.Kept! with { Line = [running, small], Leaves = _ => false } }).Decide(small, Admission.CostOf(small)).Door);
    }

    // a passer must leave the start of a waiter that drains; by the room that start also needs the machine's own memory (A10)
    [Fact]
    public void AStartByTheRoomNeedsTheMachinesMemoryForTheHeadToo()
    {
        var running = Run("a", 8, 20 * 1024, admitted: true);
        running.QueuedUtc = running.AdmittedUtc = Clock.UtcNow.AddMinutes(-30);  // before the queue began to drain: it did not pass the head
        var head = Run("h", 4, 10 * 1024);
        head.QueuedUtc = Clock.UtcNow.AddMinutes(-20);                             // past backfill-until: the queue drains for it
        var w = Run("w", 2, 5 * 1024);
        var asked = new List<string>();
        var soon = Clock.UtcNow.AddMinutes(5);                                    // one moment: a tick later is a later start
        LineView With(Func<Admission.AdmissionCost, bool> free) => new(Box, [running, head, w], [running])
        {
            Room = Free(4, 6 * 1024), RoomAdmits = true, StartInRoom = (h, _) => { asked.Add(h.Id); return soon; },
            FreeOnTheMachine = (c, _) => free(c),
        };
        Assert.Equal(Door.Room, With(_ => true).Decide(w, Admission.CostOf(w)).Door);
        Assert.Contains("h", asked);
        asked.Clear();
        var view = With(c => c.MemMb < 10 * 1024);                               // the machine holds the passer and not the head
        Assert.True(view.ByRoom(w, Admission.CostOf(w)));
        Assert.Empty(asked);                                                      // the room gives the head no start: the bookings' projection alone speaks for it
    }

    [Fact]
    public void KeptCoresAreTakenOffTheMeasuredRoomToo()
    {
        var (running, w) = (Run("a", 14, 4 * 1024, admitted: true), Run("w", 4, 1024));
        LineView Kept(double cores, double free) => View(running, w, Free(free, 8 * 1024)) is var v ? v with { Kept = new(Box, cores, _ => true, v.Line) } : null!;
        Assert.Equal(Door.Room, Kept(3, 7).Decide(w, Admission.CostOf(w)).Door);
        Assert.Equal(Door.None, Kept(3, 6).Decide(w, Admission.CostOf(w)).Door);
        Assert.True(Kept(3, 6).OnlyKeptRoomHolds(w, Admission.CostOf(w)));
        Assert.False((Kept(3, 6) with { RoomAdmits = false }).OnlyKeptRoomHolds(w, Admission.CostOf(w)));
    }

    // a waiter that only kept room holds keeps no place in the full queue, and its ordinary place beyond it
    [Fact]
    public void AWaiterThatOnlyKeptRoomHoldsHoldsNobodyElse()
    {
        var running = Run("a", 8, 8 * 1024, admitted: true);
        var (first, small) = (Run("h", 6, 4 * 1024), Run("s", 2, 1024));
        first.QueuedUtc = Clock.UtcNow.AddMinutes(-2);
        List<RunRecord> line = [running, first, small];
        LineView Kept(List<RunRecord> full) => new(Box, line, [running]) { Kept = new(Box with { Cores = 12 }, 4, _ => true, full) };
        Assert.Equal(Door.None, Kept(line).Decide(small, Admission.CostOf(small)).Door);
        Assert.Equal(Door.Bookings, Kept([running, small]).Decide(small, Admission.CostOf(small)).Door);
    }

    [Fact]
    public void AClosedRoomAdmitsNothingAndTheBookingsMayStillCap()
    {
        var (running, w) = (Run("a", 12, 4 * 1024, admitted: true), Run("w", 6, 4 * 1024));
        var closed = Free(16, 20 * 1024);
        closed.Closed = "pressure";
        var view = View(running, w, closed);
        Assert.Equal(Door.None, view.Decide(w, Admission.CostOf(w)).Door);
        Assert.Equal((Door.FewerCores, 4), (view.Decide(w, Admission.CostOf(w), fewerCores: true) is var d ? d.Door : default, d.Cost.Cores));
    }
}
