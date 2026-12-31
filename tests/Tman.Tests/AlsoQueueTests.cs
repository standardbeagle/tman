using System.Diagnostics;
using Tman;
using Xunit;

namespace Tman.Tests;

/// <summary>
/// A run that books a slot in another queue besides its own (<c>--also-queue</c>): admitted in all of them in one step or in none, and
/// holding nothing while it waits. The gates of the queues are taken in one fixed order, with a bound, so passes for A+B and B+A cannot
/// wait on each other; the slots are counted from the records, so a crash leaves the whole admission or none of it.
/// </summary>
[Collection("cwd")]
public sealed class AlsoQueueTests : IDisposable
{
    readonly TempDir _home = new();
    readonly string? _prevHome = Environment.GetEnvironmentVariable("TMAN_HOME");
    readonly string? _prevParent = Environment.GetEnvironmentVariable(Runner.ParentIdEnvVar);

    public AlsoQueueTests()
    {
        Environment.SetEnvironmentVariable("TMAN_HOME", _home.Path);
        Environment.SetEnvironmentVariable(Runner.ParentIdEnvVar, null);
        _home.WriteFile("tman.kdl", """
            queue "default" { cores 4; mem "4g" }
            queue "pg" { slots 2 }
            queue "alpha" { slots 1 }
            queue "beta" { slots 1 }
            """);
    }

    public void Dispose()
    {
        foreach (var r in Store.LoadAll().Where(r => !r.IsFinished && r.Pid != Environment.ProcessId && r.RunnerPid != Environment.ProcessId))
            Reaper.KillRun(r, "test cleanup");
        Environment.SetEnvironmentVariable("TMAN_HOME", _prevHome);
        Environment.SetEnvironmentVariable(Runner.ParentIdEnvVar, _prevParent);
        _home.Dispose();
    }

    static readonly TimeSpan Gate = TimeSpan.FromSeconds(5);

    RunRecord Waiter(string id, string queue, string[] also, double cores = 1, long memMb = 256, TimeSpan? joinedAgo = null)
    {
        var me = ProcUtil.OwnStart();
        var at = DateTime.UtcNow - (joinedAgo ?? TimeSpan.Zero);
        var r = new RunRecord
        {
            Id = id, Command = "/bin/sh", Args = [], Group = id + "@" + _home.Path, State = RunState.Queued, Queue = queue,
            AdmittedCores = cores, AdmittedMemMb = memMb, AdmittedSlots = Config.Queue(queue).DefaultSlots > 0 ? Config.Queue(queue).DefaultSlots : null,
            QueuedUtc = at, StartedUtc = at, HeartbeatUtc = DateTime.UtcNow, Arbitrated = true, Cwd = "/tmp",
            Pid = Environment.ProcessId, RunnerPid = Environment.ProcessId, RunnerStartUtc = me.Utc, RunnerStartTicks = me.Ticks,
            AlsoQueues = also.Length == 0 ? null : [.. also.Select(n => new AlsoQueue { Name = n })],
        };
        Store.Save(r);
        return r;
    }

    /// <summary>A running run that holds a slot of each queue it names beside its own.</summary>
    RunRecord Holder(string id, string queue, string[] also, double cores = 1, long memMb = 256)
    {
        var r = Waiter(id, queue, also, cores, memMb);
        r.State = RunState.Running;
        r.AdmittedUtc = DateTime.UtcNow;
        Store.Save(r);
        return r;
    }

    static RunRecord Reload(RunRecord r) => Store.Load(r.Id)!;

    static int Held(string queue) => Admission.AdmittedRuns(queue, Store.LoadLive()).Sum(r => r.AdmittedSlots ?? 0);

    // ---- one step, all queues

    [Fact]
    public void ARunWaitingInTwoQueues_IsAdmittedInBothByOnePassHoldingBothGates_AndIsSavedAsAnOrdinaryRunThen()
    {
        var w = Waiter("joint0000001", "default", ["pg"]);
        Assert.Equal(RunRecord.JointWaitingSchema, Reload(w).Schema);

        Assert.Equal(Arbiter.Outcome.Done, Arbiter.Pass("default", null, Gate, ["pg"]));

        var admitted = Reload(w);
        Assert.NotNull(admitted.AdmittedUtc);
        Assert.Equal(RunRecord.CurrentSchema, admitted.Schema);   // from here an older tman reads it as it reads any run
        Assert.Equal(1, Held("pg"));
        Assert.Equal(0, Admission.AdmittedRuns("pg", Store.LoadLive()).Sum(r => r.AdmittedCores ?? 0));   // the slot counts, its cores are default's
    }

    [Fact]
    public void ARunWaitingInTwoQueues_IsNotAdmittedByAPassThatHoldsOnlyItsOwnQueue()
    {
        var w = Waiter("joint0000001", "default", ["pg"]);

        Assert.Equal(Arbiter.Outcome.Done, Arbiter.Pass("default", null, Gate));

        Assert.Null(Reload(w).AdmittedUtc);   // a pass of one queue never books the other
        Assert.Equal(0, Held("pg"));
    }

    [Fact]
    public void ARunWhoseOtherQueueIsFull_WaitsHoldingNothing_AndSaysWhichQueueItWaitsFor()
    {
        Holder("holdera00001", "default", ["pg"]);
        Holder("holderb00001", "default", ["pg"]);
        var w = Waiter("joint0000001", "default", ["pg"]);

        Arbiter.Pass("default", null, Gate, ["pg"]);

        var waiting = Reload(w);
        Assert.Null(waiting.AdmittedUtc);
        Assert.Equal("pg", waiting.Waiting?.AlsoQueue);
        Assert.Equal(2, Held("pg"));   // it took none
    }

    [Fact]
    public void ARunThatWaitsOnlyForAnotherQueue_IsNotAheadOfTheRunsBehindIt()
    {
        Holder("holdera00001", "default", ["pg"]);
        Holder("holderb00001", "default", ["pg"]);
        var blocked = Waiter("joint0000001", "default", ["pg"], joinedAgo: TimeSpan.FromMinutes(1));
        var plain = Waiter("plain0000001", "default", [], joinedAgo: TimeSpan.FromSeconds(1));

        Arbiter.Pass("default", null, Gate, ["pg"]);

        Assert.Null(Reload(blocked).AdmittedUtc);
        Assert.NotNull(Reload(plain).AdmittedUtc);   // pg being full holds back neither the cores nor the line of the default queue
    }

    /// <summary>
    /// A scheduler asks before it sends a run. build3 told it "full" with 24 of 32 cores free for as long as one run waited for a slot, while
    /// runs started there directly went in at once (2026-12-29). So the answer is held to what the pass then does.
    /// </summary>
    [Theory]
    [InlineData(2, 1, true)]    // no slot is left: the waiter is in no line here
    [InlineData(2, 3, true)]    // nor does it keep the room it would need
    [InlineData(1, 1, false)]   // a slot is left: it starts first, and the answer is that of a line with a waiter that fits
    public void WhatARunArrivingNowIsTold_IsWhatThePassDoes_BehindOneThatWaitsForAnotherQueuesSlot(int slotsHeld, double waiterCores, bool admits)
    {
        var measure = Admission.MeasureHost;
        Admission.MeasureHost = () => new Host.Usage(0, 0);
        // no start is expected where the load is unknown (AssumeAnIdleHost) or nobody watches the machine
        PressureState.Write(new PressureState { AtUtc = DateTime.UtcNow, Busy = [new(DateTime.UtcNow.AddSeconds(-80), 0), new(DateTime.UtcNow, 0)] });
        try
        {
            for (var i = 0; i < slotsHeld; i++) Holder($"holder{i}00001", "default", ["pg"], cores: 0.5);
            var ahead = Waiter("joint0000001", "default", ["pg"], waiterCores, joinedAgo: TimeSpan.FromMinutes(20));
            var now = DateTime.UtcNow;

            var told = QueueReport.Take(Config.Queue("default"), Store.LoadLive(), 1, 256, now);

            Assert.Equal(admits, told.AdmitsProbe);
            if (!admits) return;
            Assert.Equal(now, told.ProbeStart);
            var arrival = Waiter("later0000001", "default", []);
            Arbiter.Pass("default", null, Gate, ["pg"]);
            Assert.NotNull(Reload(arrival).AdmittedUtc);
            Assert.Null(Reload(ahead).AdmittedUtc);
        }
        finally { Admission.MeasureHost = measure; }
    }

    [Fact]
    public void AServiceTakesNoSlotAYoungWaiterOfItsOtherQueueNeeds()
    {
        var admitted = Holder("holdera00001", "default", ["pg"]);
        var both = Waiter("needsboth001", "pg", [], cores: 0, memMb: 0, joinedAgo: TimeSpan.FromMinutes(3));
        both.AdmittedSlots = 2;   // it starts when the admitted run ends
        Store.Save(both);
        var joint = Waiter("joint0000001", "default", ["pg"]);
        Assert.Null(Admission.AlsoBlocker(joint, [admitted, both, joint]));
        joint.Service = true;
        Assert.Equal("pg", Admission.AlsoBlocker(joint, [admitted, both, joint]));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AJointHoldAnAdmittedRunsWorkTook_KeepsNoPlaceInItsOtherQueueEither(bool waiterIsAHold)
    {
        // pg counts 2 slots: an admitted run holds one, a waiter past backfill-until needs both, so it waits for that run to end. A hold the
        // run's own work took needs the free one: kept behind the waiter in pg, the run would wait on itself, as it would in its own queue
        // (Admission.TakenByAdmittedWork; final review of #117)
        var parent = Holder("holdera00001", "default", ["pg"]);
        var both = Waiter("needsboth001", "pg", [], cores: 0, memMb: 0, joinedAgo: TimeSpan.FromMinutes(20));
        both.AdmittedSlots = 2;
        both.Hold = waiterIsAHold;
        Store.Save(both);
        var joint = Waiter("jointhold001", "default", ["pg"]);
        joint.Hold = true;
        joint.WithinRun = "endedrun0001";
        Assert.Equal("pg", Admission.AlsoBlocker(joint, [parent, both, joint]));   // no admitted run's work: it keeps its place
        joint.WithinRun = parent.Id;
        Assert.Null(Admission.AlsoBlocker(joint, [parent, both, joint]));
    }

    [Fact]
    public void ASlotFreedInTheOtherQueue_AdmitsTheWaiter_WithNoEventOtherThanTheReleaseItself()
    {
        var a = Holder("holdera00001", "default", ["pg"]);
        Holder("holderb00001", "default", ["pg"]);
        var w = Waiter("joint0000001", "default", ["pg"]);
        Arbiter.Pass("default", null, Gate, ["pg"]);
        Assert.Null(Reload(w).AdmittedUtc);

        a = Reload(a);
        a.State = RunState.Exited;   // the release: its slot is only ever counted from its record
        Store.Save(a);
        Arbiter.Pass("default", null, Gate, ["pg"]);

        Assert.NotNull(Reload(w).AdmittedUtc);
        Assert.Equal(2, Held("pg"));
    }

    // ---- no deadlock, one winner

    [Fact]
    public void PassesForAPlusB_AndBPlusA_TakeTheGatesInOneOrder_AndNeverAdmitTwoHoldersOfASingleSlotQueue()
    {
        for (var round = 0; round < 8; round++)
        {
            foreach (var r in Store.LoadLive()) { var x = Reload(r); x.State = RunState.Killed; Store.Save(x); }
            var one = Waiter("one" + round.ToString("D9"), "alpha", ["beta"]);
            var two = Waiter("two" + round.ToString("D9"), "beta", ["alpha"]);
            var passes = new[]
            {
                Task.Run(() => Arbiter.Pass("alpha", null, Gate, ["beta"])),
                Task.Run(() => Arbiter.Pass("beta", null, Gate, ["alpha"])),
                Task.Run(() => Arbiter.Pass("alpha", null, Gate, ["beta"])),
                Task.Run(() => Arbiter.Pass("beta", null, Gate, ["alpha"])),
            };
            Assert.True(Task.WaitAll(passes.Cast<Task>().ToArray(), TimeSpan.FromSeconds(60)), "passes waited on each other's gates");
            var admitted = new[] { one, two }.Count(r => Reload(r).AdmittedUtc is not null);
            Assert.Equal(1, admitted);   // both need both single slots: exactly one of them gets them
            Assert.Equal(1, Held("alpha"));
            Assert.Equal(1, Held("beta"));
        }
    }

    [Fact]
    public void TheSameRunRacingManyJointPasses_IsAdmittedOnce_AndHoldsOneSlot()
    {
        var w = Waiter("joint0000001", "default", ["pg"]);
        var passes = Enumerable.Range(0, 16).Select(_ => Task.Run(() => Arbiter.Pass("default", null, Gate, ["pg"]))).ToArray();
        Assert.True(Task.WaitAll(passes.Cast<Task>().ToArray(), TimeSpan.FromSeconds(60)));
        Assert.NotNull(Reload(w).AdmittedUtc);
        Assert.Equal(1, Held("pg"));
        Assert.Single(Store.LoadLive(), r => r.Id == w.Id);
    }

    // ---- a gate that is not got, and the retry nothing announces

    [Fact]
    public async Task AGateHeldLongerThanTheBound_GivesBackEveryGate_AndTheNextWakeAdmitsWithNoEventBetween()
    {
        var w = Waiter("joint0000001", "default", ["pg"]);
        Arbiter.PassHost = () => null;   // passes run in this process
        // the other queue's gate is held by someone else (a pass of pg, say) when this pass comes for it
        using (var other = Admission.ClaimGate(Admission.QueueKey("pg"), Gate))
        {
            Assert.NotNull(other);
            Assert.Equal(Arbiter.Outcome.GateBusy, Arbiter.Pass("default", null, TimeSpan.FromMilliseconds(100), ["pg"]));
            // it gave back the gate of its own queue it had taken before it found this one held
            using var own = Admission.ClaimGate(Admission.QueueKey("default"), TimeSpan.FromMilliseconds(100));
            Assert.NotNull(own);
        }
        Assert.Null(Reload(w).AdmittedUtc);

        // the holder let go and nothing was touched: the waiter's next wake still finds the pass owed, because the failed one marked nothing
        await Arbiter.Request("default", CancellationToken.None, also: ["pg"]);

        Assert.NotNull(Reload(w).AdmittedUtc);
    }

    // ---- a crash

    [Fact]
    public void AnAdmissionThatCouldNotBeWritten_LeavesTheRunWaitingAndNoSlotHeld()
    {
        var w = Waiter("joint0000001", "default", ["pg"]);
        // the one write that admits it fails, as a crash before the rename would: the record on disk is the old one
        var r = Reload(w);
        Admit(r);
        Assert.ThrowsAny<Exception>(() => Store.Save(r, (_, _) => throw new IOException("crash"), TimeSpan.Zero));
        Assert.Null(Reload(w).AdmittedUtc);
        Assert.Equal(RunRecord.JointWaitingSchema, Reload(w).Schema);
        Assert.Equal(0, Held("pg"));
        Arbiter.Pass("default", null, Gate, ["pg"]);
        Assert.NotNull(Reload(w).AdmittedUtc);
        Assert.Equal(1, Held("pg"));
    }

    static bool Admit(RunRecord r)
    {
        r.AdmittedUtc = DateTime.UtcNow;
        return true;
    }

    // ---- the schema follows the state, whoever saves the record

    static int OnDisk(RunRecord r) =>
        System.Text.Json.JsonDocument.Parse(File.ReadAllText(Store.PathFor(r.Id))).RootElement.GetProperty("Schema").GetInt32();

    [Fact]
    public void EverySavePathWritesTheSchemaOfTheStateItSaves()
    {
        var w = Waiter("joint0000001", "default", ["pg"]);
        Assert.Equal(RunRecord.JointWaitingSchema, OnDisk(w));                 // waiting jointly: an older tman leaves it alone
        Store.SaveLive(w);                                                      // the waiter's own heartbeat while it waits
        Assert.Equal(RunRecord.JointWaitingSchema, OnDisk(w));
        Arbiter.SaveOwn(w, own => own.HeartbeatUtc = DateTime.UtcNow, mustLand: true);
        Assert.Equal(RunRecord.JointWaitingSchema, OnDisk(w));

        // the stale copy the run holds, saved after the arbiter admitted it, must not bring the waiting schema back
        var stale = Reload(w);
        Arbiter.Pass("default", null, Gate, ["pg"]);
        Assert.Equal(RunRecord.CurrentSchema, OnDisk(w));                       // admitted
        stale.State = RunState.Running;
        stale.AdmittedUtc = DateTime.UtcNow;
        Store.Save(stale);                                                      // start
        Assert.Equal(RunRecord.CurrentSchema, OnDisk(w));
        Store.SaveLive(stale);                                                  // a heartbeat
        Assert.Equal(RunRecord.CurrentSchema, OnDisk(w));
        stale.PeakMemMb = 99;
        Arbiter.SaveOwn(stale, own => own.HeartbeatUtc = DateTime.UtcNow, mustLand: false);   // a peak update through the gate
        Assert.Equal(RunRecord.CurrentSchema, OnDisk(w));
        stale.State = RunState.Exited;
        Store.Save(stale);                                                      // its end
        Assert.Equal(RunRecord.CurrentSchema, OnDisk(w));
    }

    [Fact]
    public void AJointWaiterThatEndsInTheLine_IsSavedAsTheSchemaOfAnyFinishedRun()
    {
        var w = Waiter("joint0000001", "default", ["pg"]);
        var left = Reload(w);
        left.State = RunState.Killed;
        Store.Save(left);
        Assert.Equal(RunRecord.CurrentSchema, OnDisk(w));
    }

    [Fact]
    public void TheOtherQueuesAreCarriedByALabel_AnOlderTmanKeepsWhenItRewritesTheRecord_AndNotByAFieldItDrops()
    {
        var h = Holder("holdera00001", "default", ["pg"]);
        var text = File.ReadAllText(Store.PathFor(h.Id));
        Assert.DoesNotContain("AlsoQueues", text);                              // no field an older reader would drop
        Assert.Contains("\"" + RunRecord.AlsoLabel + "\":\"" + h.Id + ":pg=1\"", text);   // a label, which every reader keeps
        // an older tman reads this record and writes it back whole: its Labels are what it writes, and the slot is still counted
        var roundTripped = System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.Nodes.JsonObject>(text)!;
        var labels = roundTripped["Labels"]!.AsObject().ToDictionary(kv => kv.Key, kv => (string)kv.Value!);
        Assert.Equal(h.Id + ":pg=1", labels[RunRecord.AlsoLabel]);
        Assert.Equal(1, Held("pg"));
    }

    [Fact]
    public void ARunWhoseRunnerIsGone_GivesItsSlotBack_AsItsOwnQueueBookingIsGivenBack()
    {
        var h = Holder("holdera00001", "default", ["pg"]);
        h = Reload(h);
        h.RunnerPid = 2_000_000_000;   // no such process
        h.Pid = 2_000_000_000;
        h.RunnerStartTicks = 1;
        Store.Save(h);
        Assert.Equal(1, Held("pg"));

        Reaper.ReapOrphans(quiet: true);

        Assert.Equal(0, Held("pg"));
    }

    // ---- what an older tman does with it

    [Fact]
    public void AWaitingJointRunIsASchemaAnOlderTmanLeavesAlone_AndAnAdmittedOneIsAnOrdinaryRun()
    {
        var w = Waiter("joint0000001", "default", ["pg"]);
        var text = File.ReadAllText(Store.PathFor(w.Id));
        Assert.Contains("\"Schema\":" + RunRecord.JointWaitingSchema, text);   // the older reader accepts only 2: it does not admit, count, reap or list it
        Arbiter.Pass("default", null, Gate, ["pg"]);
        Assert.Contains("\"Schema\":" + RunRecord.CurrentSchema, File.ReadAllText(Store.PathFor(w.Id)));
        Assert.Contains("\"AdmittedCores\":1", File.ReadAllText(Store.PathFor(w.Id)));   // what an older pass counts of default is right
    }

    // ---- the label is tman's own

    [Fact]
    public void ALabelOfTheReservedNameIsRefusedFromOutside_DroppedWhenInherited_AndNeverPassedOn()
    {
        var into = new SortedDictionary<string, string>();
        Assert.Contains("tman's own", Assert.Throws<FormatException>(() => Labels.AddFlag(into, RunRecord.AlsoLabel + "=x:pg=1")).Message);

        var prev = Environment.GetEnvironmentVariable(Labels.EnvVar);
        try
        {
            Environment.SetEnvironmentVariable(Labels.EnvVar, $"task=t1,{RunRecord.AlsoLabel}=other:pg=1,step=s");
            var inherited = Labels.ForNewRun(null)!;
            Assert.False(inherited.ContainsKey(RunRecord.AlsoLabel));   // an inherited copy is not this run's
            Assert.Equal("t1", inherited["task"]);
        }
        finally { Environment.SetEnvironmentVariable(Labels.EnvVar, prev); }

        var h = Holder("holdera00001", "default", ["pg", "alpha"]);
        Assert.DoesNotContain(RunRecord.AlsoLabel, Labels.Format(Reload(h).Labels!));   // the child's TMAN_LABELS never carries it (and its value has no comma to break the format)
    }

    [Fact]
    public void ACopiedLabelMakesNoRunCountInAnotherQueue_ItNamesTheRunItWasWrittenFor()
    {
        var h = Holder("holdera00001", "default", ["pg"]);
        var copied = Waiter("copy00000001", "default", []);
        var c = Reload(copied);
        c.Labels ??= new SortedDictionary<string, string>();
        c.Labels[RunRecord.AlsoLabel] = Reload(h).Labels![RunRecord.AlsoLabel];   // as a tool copying one run's labels onto another would
        c.State = RunState.Running;
        c.AdmittedUtc = DateTime.UtcNow;
        Store.Save(c);
        Assert.Null(Reload(copied).AlsoQueues);
        Assert.Equal(1, Held("pg"));   // the original only
    }

    // ---- the wait for another queue is not a wait in this one

    [Fact]
    public void ARunThatWaitedLongForTheOtherQueue_DoesNotDrainItsOwnQueueTheMomentTheSlotComesFree_AndDoesAfterItsOwnBound()
    {
        Holder("busy00000001", "default", [], cores: 3, memMb: 3072);               // default has 1 core, 1 GB left
        var pgHolder = Holder("pgholder0001", "default", ["pg"], cores: 0, memMb: 0);
        Holder("pgholder0002", "default", ["pg"], cores: 0, memMb: 0);               // pg has two slots: both taken
        // a joint run that needs more than is left, and waited twenty minutes for pg: past backfill-until by its join time
        var big = Waiter("joint0000001", "default", ["pg"], cores: 2, memMb: 2048, joinedAgo: TimeSpan.FromMinutes(20));
        Arbiter.Pass("default", null, Gate, ["pg"]);
        Assert.Null(Reload(big).AdmittedUtc);
        Assert.Null(Reload(big).AlsoFreeUtc);                                        // pg is full: its clocks here have not started

        var ended = Reload(pgHolder);
        ended.State = RunState.Exited;
        Store.Save(ended);                                                           // pg frees
        var small = Waiter("small0000001", "default", [], cores: 0.5, memMb: 256, joinedAgo: TimeSpan.FromMinutes(1));
        Arbiter.Pass("default", null, Gate, ["pg"]);

        Assert.NotNull(Reload(big).AlsoFreeUtc);                                     // from here its clocks run
        Assert.Null(Reload(big).AdmittedUtc);                                        // default has no room for it yet
        Assert.NotNull(Reload(small).AdmittedUtc);                                   // and it drains nothing: a run that fits passes it

        // after its own bound in default it drains the queue, as any run that long in line does
        var b = Reload(big);
        b.AlsoFreeUtc = DateTime.UtcNow - TimeSpan.FromMinutes(16);
        Store.SaveLive(b);
        var later = Waiter("small0000002", "default", [], cores: 0.25, memMb: 128, joinedAgo: TimeSpan.FromMinutes(1));
        Arbiter.Pass("default", null, Gate, ["pg"]);
        Assert.Null(Reload(later).AdmittedUtc);                                      // held behind the run that has waited its bound
    }

    [Fact]
    public void TheClocksOfItsOwnQueue_Stop_WhenTheOtherQueueClosesForTheRunAgain()
    {
        var holder = Holder("pgholder0001", "default", ["pg"]);
        Holder("pgholder0003", "default", ["pg"]);                                   // both slots of pg taken
        var w = Waiter("joint0000001", "default", ["pg"]);
        Arbiter.Pass("default", null, Gate, ["pg"]);
        Assert.Null(Reload(w).AlsoFreeUtc);
        var ended = Reload(holder);
        ended.State = RunState.Exited;
        Store.Save(ended);
        // admission would follow: block it by something else this pass can see, and look at the stamp the pass wrote while pg was free
        var stamp = Reload(w);
        stamp.AlsoFreeUtc = DateTime.UtcNow - TimeSpan.FromMinutes(30);
        Store.SaveLive(stamp);
        Holder("pgholder0002", "default", ["pg"]);                                   // pg is taken again
        Arbiter.Pass("default", null, Gate, ["pg"]);
        Assert.Null(Reload(w).AlsoFreeUtc);                                          // blocked again: cleared
    }

    [Fact]
    public void TheTimeARunWaitedInItsOwnQueue_IsKeptWhileTheOtherQueueIsFull_AndGoesOnAfterwards()
    {
        Holder("busy00000001", "default", [], cores: 3, memMb: 3072);               // default has 1 core, 1 GB left
        Holder("pgholder0001", "default", ["pg"], cores: 0, memMb: 0);
        var big = Waiter("joint0000001", "default", ["pg"], cores: 2, memMb: 2048, joinedAgo: TimeSpan.FromMinutes(60));
        FreeFor(big, TimeSpan.FromMinutes(10));                                      // pg could take it for ten minutes: it waited for room here
        var pgHolder = Holder("pgholder0002", "default", ["pg"], cores: 0, memMb: 0);
        Arbiter.Pass("default", null, Gate, ["pg"]);
        Assert.Equal(TimeSpan.Zero, Admission.InLine(Reload(big), DateTime.UtcNow)); // pg is full: it is in no line here, and drains nothing

        var ended = Reload(pgHolder);
        ended.State = RunState.Exited;
        Store.Save(ended);
        Arbiter.Pass("default", null, Gate, ["pg"]);
        Assert.Null(Reload(big).AdmittedUtc);
        Assert.InRange(Admission.InLine(Reload(big), DateTime.UtcNow), TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(11));

        FreeFor(big, TimeSpan.FromMinutes(6));                                       // 10 and 6 are past backfill-until, neither is alone
        var later = Waiter("small0000001", "default", [], cores: 0.25, memMb: 128, joinedAgo: TimeSpan.FromMinutes(1));
        Arbiter.Pass("default", null, Gate, ["pg"]);
        Assert.Null(Reload(later).AdmittedUtc);

        static void FreeFor(RunRecord r, TimeSpan time)
        {
            var on = Reload(r);
            on.AlsoFreeUtc = DateTime.UtcNow - time;
            Store.SaveLive(on);
        }
    }

    [Fact]
    public void WhatARunWaitedInItsOwnQueue_AddsUpOverEveryTimeTheOtherQueueWasFree()
    {
        Holder("busy00000001", "default", [], cores: 3, memMb: 3072);
        Holder("pgholder0000", "default", ["pg"], cores: 0, memMb: 0);
        var big = Waiter("joint0000001", "default", ["pg"], cores: 2, memMb: 2048, joinedAgo: TimeSpan.FromMinutes(60));
        for (var i = 1; i <= 2; i++)
        {
            var on = Reload(big);
            on.AlsoFreeUtc = DateTime.UtcNow - TimeSpan.FromMinutes(6);
            Store.SaveLive(on);
            var full = Holder($"pgholder000{i}", "default", ["pg"], cores: 0, memMb: 0);
            Arbiter.Pass("default", null, Gate, ["pg"]);
            Assert.Null(Reload(big).AlsoFreeUtc);
            full.State = RunState.Exited;
            Store.Save(full);
            Arbiter.Pass("default", null, Gate, ["pg"]);
        }
        Assert.InRange(Admission.InLine(Reload(big), DateTime.UtcNow), TimeSpan.FromMinutes(12), TimeSpan.FromMinutes(13));
        // its own process saves the copy it holds, so that one has to learn it as well
        Assert.Null(big.AlsoLineSeconds);
        Assert.True(Arbiter.Adopt(big));
        Assert.InRange(big.AlsoLineSeconds!.Value, 720, 780);
    }

    // ---- two runs that need the same slot (tests/Statewalk/models/slot-turn.kdl)

    /// <summary>Default has 3 cores and 1 GB left until a run ends in about 10 minutes; `big` needs 2 cores, 2 GB and one of pg's slots, of which `left` are free.</summary>
    RunRecord BigWaitsForRoomAndASlot(TimeSpan joinedAgo, int left = 1)
    {
        var busy = Holder("busy00000001", "default", [], cores: 1, memMb: 3072);
        busy.AdmittedUtc = DateTime.UtcNow - TimeSpan.FromMinutes(60);   // before the older run joined: it did not pass it
        busy.Prediction = new() { WallSeconds = 5000, MedianWallSeconds = 4200 };
        Store.Save(busy);
        if (left == 1) Holder("pgholder0001", "default", ["pg"], cores: 0, memMb: 0);
        return Waiter("joint0000001", "default", ["pg"], cores: 2, memMb: 2048, joinedAgo: joinedAgo);
    }

    /// <summary>A later run that fits now. 0 seconds: it has no history, so nobody knows when it ends.</summary>
    RunRecord Small(string[] also, double wallSeconds, double cores = 0.25)
    {
        var r = Waiter("small0000001", "default", also, cores: cores, memMb: 128, joinedAgo: TimeSpan.FromMinutes(1));
        if (wallSeconds > 0) r.Prediction = new() { WallSeconds = wallSeconds, MedianWallSeconds = wallSeconds };
        Store.Save(r);
        return r;
    }

    [Theory]
    [InlineData(20, 1, "pg", 0, false)]      // it may have the slot still when the older run could start
    [InlineData(20, 1, "pg", 120, true)]     // it is done with it by then
    [InlineData(20, 1, "", 0, true)]         // it needs no slot: a run that waited for one holds back nobody else
    [InlineData(20, 2, "pg", 0, true)]       // there is a slot for each
    [InlineData(5, 1, "pg", 0, true)]        // the older run has not waited long
    public void ASlotThatComesFree_GoesPastARunThatWaitedLongForIt_OnlyToOneThatEndsFirst(int waitedMinutes, int left, string also, double wallSeconds, bool starts)
    {
        var big = BigWaitsForRoomAndASlot(TimeSpan.FromMinutes(waitedMinutes), left);
        var small = Small(also.Length == 0 ? [] : [also], wallSeconds);
        Arbiter.Pass("default", null, Gate, ["pg"]);
        Assert.Null(Reload(big).AdmittedUtc);
        Assert.NotNull(Reload(big).AlsoFreeUtc);   // the slot is free for it: only the room is missing
        Assert.Equal(starts, Reload(small).AdmittedUtc is not null);
    }

    [Fact]
    public void ARunTheQueueDrainsFor_IsNotPassedForItsSlot_ByOneThatFitsBesideIt()
    {
        var big = BigWaitsForRoomAndASlot(TimeSpan.FromMinutes(40));
        var on = Reload(big);
        on.AlsoFreeUtc = DateTime.UtcNow - TimeSpan.FromMinutes(20);
        Store.SaveLive(on);
        var small = Small(["pg"], 0);              // beside it in cores and memory, but there is one slot
        var plain = Waiter("plain0000001", "default", [], cores: 0.25, memMb: 128, joinedAgo: TimeSpan.FromMinutes(1));
        Arbiter.Pass("default", null, Gate, ["pg"]);
        Assert.Null(Reload(small).AdmittedUtc);
        Assert.NotNull(Reload(plain).AdmittedUtc); // as large, and beside it in everything it needs
    }

    [Fact]
    public void TheSlotsOfAllRunsWhoseTurnItIs_CountTogether()
    {
        BigWaitsForRoomAndASlot(TimeSpan.FromMinutes(20), left: 2);
        Waiter("joint0000002", "default", ["pg"], cores: 2, memMb: 2048, joinedAgo: TimeSpan.FromMinutes(18));
        var small = Small(["pg"], 0);              // there is one beside either of them, and none beside both
        Arbiter.Pass("default", null, Gate, ["pg"]);
        Assert.Null(Reload(small).AdmittedUtc);
    }

    [Fact]
    public void ARunThatNeedsNoSlot_StartsEvenWhenItDelaysOneThatWaitsForASlot()
    {
        BigWaitsForRoomAndASlot(TimeSpan.FromMinutes(20));
        var wide = Small([], 0, cores: 3);         // with it there is 1 core when the busy one ends, and the older run needs 2
        Arbiter.Pass("default", null, Gate, ["pg"]);
        Assert.NotNull(Reload(wide).AdmittedUtc);
    }

    [Fact]
    public void WorkOfAnAdmittedRun_WaitsForNobodysTurnAtASlot()
    {
        BigWaitsForRoomAndASlot(TimeSpan.FromMinutes(20));
        var small = Small(["pg"], 0, cores: 3);
        small.OuterId = "busy00000001";            // the run that must end before the older one starts may be waiting for this
        Store.Save(small);
        Arbiter.Pass("default", null, Gate, ["pg"]);
        Assert.NotNull(Reload(small).AdmittedUtc);
    }

    // ---- work inside an admitted run, in the line of the queue with the slots (tests/Statewalk/models/slot-turn-nested.kdl)

    /// <summary>A run started inside `busy00000001` that books nothing but a slot of pg, as the runner queues it (NestedSlot).</summary>
    RunRecord Nested(TimeSpan joinedAgo)
    {
        var r = Waiter("nested000001", "pg", [], cores: 0, memMb: 0, joinedAgo: joinedAgo);
        r.AdmittedSlots = 1;
        r.ParentId = "busy00000001";
        Store.Save(r);
        return r;
    }

    [Theory]
    [InlineData(20, 1, 1, false)]    // the older run has waited past backfill-until: the slot is left to it
    [InlineData(20, 1, 6, true)]     // only until the nested run has waited the starvation bound: its parent may hold the room the older one lacks
    [InlineData(20, 2, 1, true)]     // there is a slot for each
    [InlineData(5, 1, 1, true)]      // the older run has not waited long
    public void NestedWork_LeavesAFreeSlotToAnOlderRunOfAnotherLine_UpToItsOwnBound(int olderMinutes, int left, int nestedMinutes, bool starts)
    {
        var big = BigWaitsForRoomAndASlot(TimeSpan.FromMinutes(olderMinutes), left);
        var nested = Nested(TimeSpan.FromMinutes(nestedMinutes));
        Arbiter.Pass("pg", null, Gate);
        Assert.Equal(starts, Reload(nested).AdmittedUtc is not null);
        Arbiter.Pass("default", null, Gate, ["pg"]);
        Assert.Null(Reload(big).AdmittedUtc);                              // it lacks room, not only the slot
        Assert.Equal(!starts || left == 2, Reload(big).AlsoFreeUtc is not null);   // while the slot is left to it, its own line counts its wait
    }

    [Fact]
    public void NestedWork_IsNotHeld_ByAnOlderRunWhoseRunnerIsGone()
    {
        var big = BigWaitsForRoomAndASlot(TimeSpan.FromMinutes(20));
        var on = Reload(big);
        on.RunnerPid = int.MaxValue;                                       // no such process
        Store.SaveLive(on);
        var nested = Nested(TimeSpan.FromMinutes(1));
        Arbiter.Pass("pg", null, Gate);
        Assert.NotNull(Reload(nested).AdmittedUtc);
    }

    [Fact]
    public void TheSlotLeftToAnOlderRun_IsTakenByIt_OnceItHasItsRoom()
    {
        var big = BigWaitsForRoomAndASlot(TimeSpan.FromMinutes(20));
        var nested = Nested(TimeSpan.FromMinutes(1));
        Arbiter.Pass("pg", null, Gate);
        var busy = Reload(new RunRecord { Id = "busy00000001", Command = "", Args = [] });
        busy.State = RunState.Exited;
        Store.Save(busy);
        Arbiter.Pass("default", null, Gate, ["pg"]);
        Assert.NotNull(Reload(big).AdmittedUtc);
        Arbiter.Pass("pg", null, Gate);
        Assert.Null(Reload(nested).AdmittedUtc);                           // now the slot is taken
    }

    // ---- what else keeps the other queue from admitting it

    [Fact]
    public void ARunWaits_WhenAnExclusiveRunHoldsTheOtherQueue_WhateverItsSlots()
    {
        var held = Holder("exclusive001", "pg", []);
        held.Exclusive = true;
        held.AdmittedSlots = null;
        Store.Save(held);
        var w = Waiter("joint0000001", "default", ["pg"]);
        Arbiter.Pass("default", null, Gate, ["pg"]);
        Assert.Null(Reload(w).AdmittedUtc);
        Assert.Equal("pg", Reload(w).Waiting?.AlsoQueue);
    }

    [Fact]
    public void ARunWaits_WhenAnotherRunReservesTheOtherQueueAheadOfIt()
    {
        var reserver = Waiter("reserver0001", "pg", [], joinedAgo: TimeSpan.FromMinutes(2));
        reserver.Reserve = true;
        Store.Save(reserver);
        var w = Waiter("joint0000001", "default", ["pg"]);
        Arbiter.Pass("default", null, Gate, ["pg"]);
        Assert.Null(Reload(w).AdmittedUtc);
        Assert.Equal("pg", Reload(w).Waiting?.AlsoQueue);
    }

    [Fact]
    public void ARunWaits_WhenTheMachineNoLongerDeclaresTheOtherQueue()
    {
        var w = Waiter("joint0000001", "default", ["pg"]);
        _home.WriteFile("tman.kdl", "queue \"default\" { cores 4; mem \"4g\" }\n");
        Arbiter.Pass("default", null, Gate, ["pg"]);
        Assert.Null(Reload(w).AdmittedUtc);
        Assert.Equal("pg", Reload(w).Waiting?.AlsoQueue);
    }

    [Fact]
    public void ARunWaits_WhenAnEarlierWaiterOfTheOtherQueueIsAheadOfIt()
    {
        Waiter("earlier00001", "pg", [], joinedAgo: TimeSpan.FromMinutes(5));       // a plain run of pg, queued first (pg has its slot free but not for it yet)
        var w = Waiter("joint0000001", "default", ["pg"], joinedAgo: TimeSpan.FromMinutes(1));
        Holder("pgholder0001", "default", ["pg"]);                                   // and the slot is taken: both wait, the joint one behind
        Arbiter.Pass("default", null, Gate, ["pg"]);
        Assert.Null(Reload(w).AdmittedUtc);
    }

    // ---- the flag

    [Fact]
    public void TheFlagNamesDeclaredQueuesThatCountSlots()
    {
        Assert.Equal([("pg", 1)], Program.AlsoQueues("default", ["pg"])!.Select(a => (a.Name, a.Slots)));
        Assert.Equal([("pg", 2), ("alpha", 1)], Program.AlsoQueues("default", ["pg=2", "alpha"])!.Select(a => (a.Name, a.Slots)));
        Assert.Contains("declares no queue", Assert.Throws<FormatException>(() => Program.AlsoQueues("default", ["nope"])).Message);
        Assert.Contains("does not count slots", Assert.Throws<FormatException>(() => Program.AlsoQueues("pg", ["default"])).Message);
        Assert.Contains("own queue", Assert.Throws<FormatException>(() => Program.AlsoQueues("pg", ["pg"])).Message);
        Assert.Contains("twice", Assert.Throws<FormatException>(() => Program.AlsoQueues("default", ["pg", "pg"])).Message);
        Assert.Contains("name=slots", Assert.Throws<FormatException>(() => Program.AlsoQueues("default", ["pg=x"])).Message);
        Assert.Null(Program.AlsoQueues("default", null));
    }

    // ---- what the reports say

    [Fact]
    public void TheOtherQueuesReport_ListsTheRunsHoldingItsSlots_AndTheOnesWaitingForThem()
    {
        var h = Holder("holdera00001", "default", ["pg"]);
        var w = Waiter("joint0000001", "default", ["pg"]);
        var snap = QueueReport.Take(Config.Queue("pg"), Store.LoadLive(), null, null, DateTime.UtcNow);
        Assert.Contains(snap.Admitted, r => r.Id == h.Id);
        Assert.Equal(1, snap.Booked.Slots);
        Assert.Equal(0, snap.Booked.Cores);
        Assert.Contains(snap.Waiting, r => r.Id == w.Id);
        var json = JsonReport.Runs([Reload(h)], Store.LoadLive());
        Assert.Contains("\"alsoQueues\":[{\"name\":\"pg\",\"slots\":1}]", json.Replace(" ", "").Replace("\n", "").Replace("\r", ""));
    }

    // ---- nested runs: the parent's slot is inherited; one it lacks is booked, and said

    (Process Proc, Task<string> Err) StartTman(string parentId, params string[] args)
    {
        var psi = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "tman"))
        {
            RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = _home.Path,
        };
        psi.Environment["TMAN_HOME"] = _home.Path;
        // only the tman's own bookings count here: the machine the suite runs on has load of its own
        psi.Environment["TMAN_HOST_LOAD"] = "off";
        if (parentId.Length == 0) psi.Environment.Remove(Runner.ParentIdEnvVar);
        else psi.Environment[Runner.ParentIdEnvVar] = parentId;
        foreach (var a in args) psi.ArgumentList.Add(a);
        var proc = Process.Start(psi)!;
        _ = proc.StandardOutput.ReadToEndAsync();
        return (proc, proc.StandardError.ReadToEndAsync());
    }

    [UnixFact("runs a real tman apphost")]
    public async Task ANestedRunInheritsTheSlotItsParentHolds_AndBooksNoneOfItsOwn()
    {
        Holder("parent000001", "default", ["pg"]);
        Holder("holderb00001", "default", ["pg"]);   // pg is now full: a second slot would have to wait
        var (proc, err) = StartTman("parent000001", "run", "--queue", "default", "--also-queue", "pg", "--", "true");
        Assert.True(proc.WaitForExit(30_000), "the nested run waited for a slot its parent already holds");
        Assert.Equal(0, proc.ExitCode);
        Assert.DoesNotContain("books its own", await err);
        Assert.Equal(2, Held("pg"));
    }

    [UnixFact("runs a real tman apphost")]
    public async Task ANestedRunWhoseParentHoldsNoSlot_BooksItsOwn_WarnsNamingTheParent_AndWaitsForIt()
    {
        Holder("parent000001", "default", []);
        var one = Holder("holdera00001", "default", ["pg"]);
        Holder("holderb00001", "default", ["pg"]);
        var (proc, err) = StartTman("parent000001", "run", "--queue", "default", "--also-queue", "pg", "--", "true");
        try
        {
            var deadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 20;
            while (Stopwatch.GetTimestamp() < deadline && !Store.LoadLive().Any(r => r.State == RunState.Queued && r.Queue == "pg")) await Task.Delay(50);
            Assert.Contains(Store.LoadLive(), r => r.State == RunState.Queued && r.Queue == "pg");   // it waits for pg, as a run of that queue
            Assert.False(proc.HasExited);

            var freed = Reload(one);
            freed.State = RunState.Exited;
            Store.Save(freed);
            Assert.True(proc.WaitForExit(30_000), "the nested run did not start when the slot came free");
            Assert.Equal(0, proc.ExitCode);
            var said = await err;
            Assert.Contains("run parent000001, which holds no slot of 'pg'", said);
            Assert.Contains("the parent keeps 1 cores and", said);
        }
        finally
        {
            if (!proc.HasExited) proc.Kill(entireProcessTree: true);
        }
    }

    // docs/design/scheduling.md §8, D5: two parents holding alpha and beta, each with a nested run waiting for the other's slot, would wait for
    // ever. A parent that holds a slot is refused that wait at once; one that holds none may still wait (above), since slot holders wait for nothing.
    [UnixFact("runs a real tman apphost")]
    public async Task ANestedRunWhoseParentHoldsASlot_IsRefusedASlotItLacks_AtOnce()
    {
        Holder("parenta00001", "default", ["alpha"]);
        Holder("parentb00001", "default", ["beta"]);
        var (proc, err) = StartTman("parenta00001", "run", "--queue", "default", "--also-queue", "beta", "--", "true");
        try
        {
            Assert.True(proc.WaitForExit(30_000), "the nested run waited for beta while its parent held alpha");
            Assert.Equal(Runner.ExitRefused, proc.ExitCode);
            var said = await err;
            Assert.Contains("nested-needs-slot", said);
            Assert.Contains("run parenta00001, which holds a slot of 'alpha' but none of 'beta'", said);
            Assert.DoesNotContain(Store.LoadLive(), r => r.State == RunState.Queued && r.Queue == "beta");
            Assert.Equal(1, Held("beta"));
        }
        finally
        {
            if (!proc.HasExited) proc.Kill(entireProcessTree: true);
        }
    }

    // A run nested two deep: its own parent is a nested run that books nothing, and the run whose booking covers both holds alpha. The
    // slot rule asks that run, as nesting does, so the grandchild is refused beta as its parent would be, never left waiting for it.
    [UnixFact("runs a real tman apphost")]
    public async Task ANestedRunUnderANestedRun_IsRefusedASlotItLacks_WhenTheRunThatBooksForBothHoldsOne()
    {
        Holder("parenta00001", "default", ["alpha"]);
        Holder("parentb00001", "default", ["beta"]);
        var middle = Holder("middle000001", "default", [], cores: 0, memMb: 0);
        middle.AdmittedSlots = null;
        middle.ParentId = "parenta00001";
        Store.Save(middle);
        var (proc, err) = StartTman("middle000001", "run", "--queue", "default", "--also-queue", "beta", "--", "true");
        try
        {
            Assert.True(proc.WaitForExit(30_000), "the nested run waited for beta while the run that books for it held alpha");
            Assert.Equal(Runner.ExitRefused, proc.ExitCode);
            var said = await err;
            Assert.Contains("run parenta00001, which holds a slot of 'alpha' but none of 'beta'", said);
            Assert.DoesNotContain(Store.LoadLive(), r => r.State == RunState.Queued && r.Queue == "beta");
        }
        finally
        {
            if (!proc.HasExited) proc.Kill(entireProcessTree: true);
        }
    }

    [UnixFact("runs a real tman apphost")]
    public async Task ANestedRunWhoseParentsOnlySlotIsInItsMainQueue_IsRefusedASlotItLacks_AtOnce()
    {
        // an agent hold books its slot in its main queue (`tman hold --queue agents --slots 1`), with no also-queue: it holds a slot all the same
        var parent = Holder("parenta00002", "alpha", [], cores: 0, memMb: 0);
        parent.AdmittedSlots = 1;
        Store.Save(parent);
        Holder("parentb00002", "default", ["beta"]);
        var (proc, err) = StartTman("parenta00002", "run", "--queue", "default", "--also-queue", "beta", "--", "true");
        try
        {
            Assert.True(proc.WaitForExit(30_000), "the nested run waited for beta while its parent held a slot of alpha");
            Assert.Equal(Runner.ExitRefused, proc.ExitCode);
            Assert.Contains("which holds a slot of 'alpha' but none of 'beta'", await err);
        }
        finally
        {
            if (!proc.HasExited) proc.Kill(entireProcessTree: true);
        }
    }

    [Fact]
    public void WhatAParentHolds_IsItsMainQueuesSlot_AndEachAlsoQueue()
    {
        Assert.Empty(NestedSlot.HeldBy(null));
        Assert.Empty(NestedSlot.HeldBy(new RunRecord { Id = "a", Command = "x", Args = [], Queue = "default", AdmittedCores = 2 }));
        Assert.Equal(["agents"], NestedSlot.HeldBy(new RunRecord { Id = "b", Command = "x", Args = [], Queue = "agents", AdmittedSlots = 1 }));
        var joint = Waiter("joint0000009", "default", ["pg", "beta"]);
        Assert.Equal(["pg", "beta"], NestedSlot.HeldBy(joint));
        Assert.Null(NestedSlot.Refusal(new RunRecord { Id = "c", Command = "x", Args = [], Queue = "default", AdmittedCores = 2 }, [new AlsoQueue { Name = "pg" }]));
    }

    [UnixFact("runs a real tman apphost")]
    public async Task ARealJointRunIsSavedAsAnOrdinaryRunWhileItRuns_SoAnOlderTmanCountsItsCoresAndMemory()
    {
        // found by running the older binary beside the new one: the run's own copy of its record still said "waiting" and every heartbeat
        // put that back, so the older tman saw nothing booked in the run's own queue
        var (proc, err) = StartTman("", "run", "--queue", "default", "--also-queue", "pg", "--cores", "1", "--mem", "256m", "--", "sleep", "6");
        try
        {
            var deadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 20;
            RunRecord? r = null;
            while (Stopwatch.GetTimestamp() < deadline && (r = Store.LoadLive().FirstOrDefault(x => x.State == RunState.Running && x.AlsoQueues is { Count: > 0 })) is null)
                await Task.Delay(50);
            Assert.NotNull(r);
            await Task.Delay(3000);   // past the runner's heartbeats
            Assert.Equal(RunRecord.CurrentSchema, Reload(r!).Schema);
            Assert.Contains("\"Schema\":" + RunRecord.CurrentSchema, File.ReadAllText(Store.PathFor(r!.Id)));
        }
        finally
        {
            if (!proc.HasExited) proc.Kill(entireProcessTree: true);
            _ = await err;
        }
    }
}
