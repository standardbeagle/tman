using Tman;
using Xunit;

namespace Tman.Tests;

/// <summary>
/// Why a waiting run does not start, as `tman queue` and the "still queued" line say it (<see cref="WaitReason"/>). On three machines at once, on
/// 2026-12-24, runs waited up to an hour with cores free and nothing said what they waited for.
/// </summary>
public class WaitReasonTests
{
    static readonly DateTime Now = new(2026, 12, 24, 20, 3, 0, DateTimeKind.Utc);
    static readonly NamedQueue Queue = new("q", 10, 24 * 1024, TimeSpan.FromHours(8), 1, 1024);

    static RunRecord Run(string id, double cores, long memMb, double? medianMinutes = null) => new()
    {
        Id = id, Name = id, Command = "/bin/sh", Args = [], Queue = "q", State = RunState.Running, AdmittedUtc = Now.AddMinutes(-10), QueuedUtc = Now.AddMinutes(-10),
        AdmittedCores = cores, AdmittedMemMb = memMb,
        Prediction = medianMinutes is { } m ? new() { Key = "k", Source = "key", Runs = 9, MedianWallSeconds = m * 60, WallSeconds = m * 90 } : null,
    };

    static RunRecord Waiter(string id, double cores, long memMb, int minutes = 30)
    {
        var r = Run(id, cores, memMb);
        (r.State, r.AdmittedUtc, r.QueuedUtc) = (RunState.Queued, null, Now.AddMinutes(-minutes));
        return r;
    }

    static QueueReport.Snapshot Snap(double freeCores, long freeMemMb, RunRecord[] admitted, params RunRecord[] waiting) =>
        new(Queue, [.. admitted], [.. waiting], new(10 - freeCores, 0), null, new(freeCores, freeMemMb), false, new(1, 1024), false, Queue);

    static Capacity.Surface Beside(double cores, long memMb, string os = "windows") =>
        new(null, new PhysicalHost("box", 12, 48 * 1024, 0.5, "peer"),
            new Capacity.PeerReading("peer", true, 0, 0, null, null, new HostLoad.Reading(Now, os, cores, memMb, 0, 0), new(cores, memMb)), 10, 24 * 1024);

    static string Why(QueueReport.Snapshot q, RunRecord r, Capacity.Surface? surface = null) => WaitReason.Of(q, r, surface, Now);

    [Fact]
    public void ShortOfCores_SaysHowMany_WhatTheOtherSideUses_AndWhoHoldsTheMostUntilWhen()
    {
        var me = Waiter("me", 4, 1024);
        Assert.Equal("short of cores: needs 4, 1.5 of 10 free; Windows uses 8 of 12 cores outside bookings; wide (wide) holds the most, 6 cores, and should end in ~12 min",
            Why(Snap(1.5, 9000, [Run("long", 2.5, 9000, 60), Run("wide", 6, 512, 22)], me), me, Beside(8, 0)));
        // the other side read from Windows, and next to nothing there
        Assert.Contains("; WSL uses 8 of 12 cores", Why(Snap(1.5, 9000, [], me), me, Beside(8, 0, "linux")));
        Assert.Equal("short of cores: needs 4, 1.5 of 10 free", Why(Snap(1.5, 9000, [], me), me, Beside(0.4, 900)));
    }

    [Fact]
    public void ABookingAboveTheBudgetOfTheMoment_SaysSo_AndOnlyThen()
    {
        var me = Waiter("me", 4.5, 1024);
        var q = Snap(1.5, 9000, [], me);
        // the other side of the machine took cores while it waited
        Assert.Equal("short of cores: needs 4.5, 1.5 of 4.2 free; that is more than the 4.2 cores there are here now, so it waits for the budget to grow or for the other work to end",
            Why(q with { Queue = Queue with { Cores = 4.2 } }, me));
        Assert.DoesNotContain("more than", Why(q with { Queue = Queue with { Cores = 4.5 } }, me));
        Assert.DoesNotContain("more than", Why(q, me));
    }

    [Fact]
    public void ShortOfMemory_NamesTheRunThatHoldsTheMostOfIt_AndNeverNegativeRoom()
    {
        var me = Waiter("me", 1, 4096);
        var service = Run("server", 0.5, 12 * 1024);
        service.Service = true;
        Assert.Equal("short of memory: needs 4.0GB, none free of 24.0GB, 26.9GB taken; server (server) holds the most, 12.0GB, with no predicted end",
            Why(Snap(5, -3000, [Run("wide", 4, 512, 22), service], me), me, Beside(8, 0)));
    }

    [Fact]
    public void WithRoom_TheRunTheQueueIsKeptFreeFor_IsTheReason()
    {
        var (head, me, last) = (Waiter("head", 9, 1024, 40), Waiter("me", 1, 1024), Waiter("last", 1, 1024, 5));
        var q = Snap(6, 9000, [Run("wide", 4, 512, 22)], head, me, last) with { DrainingFor = (head, false) };
        Assert.StartsWith("the queue is kept free for head (head), ahead of it in line", Why(q, me));
        // the run it is kept free for waits for room, not for itself
        Assert.StartsWith("short of cores: needs 9, 6 of 10 free", Why(q, head));
        Assert.DoesNotContain("kept free", Why(q, head));
        // the "still queued" line has named it already
        Assert.Equal("there is room for it now, and 1 run ahead of it in line", WaitReason.Of(q, me, null, Now, drain: false));
        Assert.Equal("there is room for it now, and 2 runs ahead of it in line", Why(q with { DrainingFor = null }, last));
    }

    [Fact]
    public void WhereTheMeasuredRoomDecides_ItsNumbersAreTheReason_NotTheBookings()
    {
        var me = Waiter("me", 4, 4096);
        var room = new Measured.Room { FreeCores = 20, LastingCores = 3, FreeMemMb = 2048 };
        // short by the bookings too: what fits those starts whatever the room is (below)
        var q = Snap(1, 1000, [], me) with { Room = room, MeasuredMode = Config.Switch.On };
        Assert.Equal("short of cores: needs 4, 3 of 10 free; short of memory: needs 4.0GB, 2.0GB free of 24.0GB", Why(q, me));
        (room.LastingCores, room.NotLasting, room.FreeMemMb) = (null, "it was busy a moment ago", 9000);
        Assert.Equal("short of cores: needs 4, 1 of 10 free, and none may start past the booked cores now: it was busy a moment ago", Why(q, me));
        // cores free by the bookings need none that last
        Assert.StartsWith("there is room", Why(q with { Free = new(5, 0) }, me));
        room.Closed = "memory pressure";
        Assert.Equal("short of cores: needs 4, 1 of 10 free; short of memory: needs 4.0GB, 1000MB free of 24.0GB; and nothing starts past the bookings now: memory pressure", Why(q, me));
        // only watched: the bookings decide
        Assert.Equal("short of cores: needs 4, 1 of 10 free; short of memory: needs 4.0GB, 1000MB free of 24.0GB", Why(q with { MeasuredMode = Config.Switch.Observe }, me));
    }

    /// <summary>A start past the bookings also has to fit the machine both surfaces share (scheduling.md §7, A10); one the bookings allow does not.</summary>
    [Fact]
    public void TheMachinesOwnMemory_IsAReason_ForAStartPastTheBookingsOnly()
    {
        var me = Waiter("me", 4, 3072);
        var room = new Measured.Room { FreeCores = 5, LastingCores = 5, FreeMemMb = 5000 };
        var q = Snap(1, 9000, [], me) with { Room = room, MeasuredMode = Config.Switch.On, Machine = new(10, 8000, CountsAll: true, FreeMb: 1024) };
        const string short3 = "needs 3.0GB of this machine's memory; 1.0GB is free beyond the user's reserve and what running work may still take";
        Assert.Equal(short3, Why(q, me));
        (room.FreeCores, room.LastingCores) = (3.5, 3.5);
        Assert.Equal("short of cores: needs 4, 3.5 of 10 free; " + short3, Why(q, me));
        (room.FreeCores, room.LastingCores) = (5, 5);
        // no fresh figure is no room
        Assert.Equal("nothing starts past the bookings now: this machine's memory is not known (no word from Windows)", Why(q with { Machine = q.Machine! with { Unreadable = "no word from Windows" } }, me));
        Assert.Equal("there is room for it now", Why(q with { Machine = q.Machine! with { FreeMb = 3072 } }, me));
        Assert.Equal("there is room for it now", Why(q with { Machine = q.Machine! with { CountsAll = false } }, me));
        Assert.Equal("there is room for it now", Why(q with { Free = new(5, 9000) }, me));
        // measured admission only watches: the bookings alone are what it is short of
        Assert.Equal("short of cores: needs 4, 1 of 10 free", Why(q with { MeasuredMode = Config.Switch.Observe }, me));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("memory pressure")]
    public void WhatTheBookingsAllow_IsNotShortOfAnything_WhateverTheMeasuredRoomSays(string? closed)
    {
        var (head, me) = (Waiter("head", 9, 1024, 40), Waiter("me", 4, 4096));
        var q = Snap(5, 20000, [], head, me) with
        {
            Room = new() { FreeCores = 1, LastingCores = 1, FreeMemMb = 2048, Closed = closed }, MeasuredMode = Config.Switch.On, DrainingFor = (head, false),
        };
        Assert.StartsWith("the queue is kept free for head (head)", Why(q, me));
        Assert.Equal("there is room for it now, and 1 run ahead of it in line", Why(q with { DrainingFor = null }, me));
    }

    [Fact]
    public void TheMeasuredRoom_IsAskedForWhatTheHistorySaysItNeeds_NotForTheBooking()
    {
        var me = Waiter("me", 4, 4096);
        me.Prediction = new() { Key = "k", Source = "key", Runs = 9, MemMb = 1024, Cores = 1, MedianWallSeconds = 60, WallSeconds = 90 };
        var q = Snap(1, 1000, [], me) with { Room = new() { FreeCores = 2, LastingCores = 2, FreeMemMb = 2048 }, MeasuredMode = Config.Switch.On };
        Assert.Equal("there is room for it now", Why(q, me));
    }

    [Fact]
    public void AStarvingRun_BesideWorkThatNeverEnds_WaitsForTheOtherSideToBeIdle()
    {
        var me = Waiter("me", 4, 1024);
        me.QueuedUtc = DateTime.UtcNow.AddMinutes(-30);
        var hold = Run("hold", 8, 512);
        hold.Hold = true;
        var q = Snap(2, 9000, [hold], me);
        Assert.EndsWith("once the other side of the machine is idle", Why(q with { Queue = Queue with { PeerBusy = true } }, me));
        Assert.DoesNotContain("is idle", Why(q, me));
        // work that ends makes room by ending
        Assert.DoesNotContain("is idle", Why(q with { Queue = Queue with { PeerBusy = true }, Admitted = [hold, Run("build", 1, 1)] }, me));
    }

    [Fact]
    public void AGate_AnExclusiveRun_AndASlot_AreSaidAsTheyAre()
    {
        var me = Waiter("me", 1, 1024);
        var alone = Run("alone", 1, 512, 22);
        alone.Exclusive = true;
        Assert.Equal("alone (alone) runs alone here (--exclusive), and should end in ~12 min", Why(Snap(9, 9000, [alone], me), me));
        var waitingHold = Waiter("hold", 1, 1024);
        waitingHold.Hold = true;
        Assert.DoesNotContain("--exclusive", Why(Snap(9, 9000, [alone], waitingHold), waitingHold));
        me.Exclusive = true;
        me.QueuedUtc = DateTime.UtcNow;
        var hold = Run("never-ends", 1, 1);
        hold.Hold = true;
        Assert.Equal("it runs alone (--exclusive), so it waits for the 2 runs admitted here to end", Why(Snap(9, 9000, [Run("a", 1, 1), Run("b", 1, 1), hold], me), me));
        Assert.Equal("there is room for it now", Why(Snap(0, 0, [hold], me), me));

        var slot = Waiter("slot", 1, 1024);
        slot.AdmittedSlots = 1;
        Assert.Equal("short of slots: needs 1, 0 of 4 free", Why(Snap(9, 9000, [], slot) with { Queue = Queue with { Slots = 4 } }, slot));
        slot.Exclusive = true;
        Assert.Equal("short of slots: needs 1, 0 of 4 free", Why(Snap(0, 0, [hold], slot) with { Queue = Queue with { Slots = 4 } }, slot));
        slot.Exclusive = false;
        slot.Waiting = new() { AlsoQueue = "agents" };
        Assert.Equal("waits for a slot in 'agents'", Why(Snap(9, 9000, [], slot), slot));
        slot.Waiting = new() { Gate = "class 'ci' is at its memory ceiling" };
        Assert.Equal("class 'ci' is at its memory ceiling", Why(Snap(9, 9000, [], slot), slot));
    }
}
