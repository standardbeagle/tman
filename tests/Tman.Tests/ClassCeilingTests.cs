using System.Text.Json;
using Tman;
using Xunit;

namespace Tman.Tests;

/// <summary>
/// A memory ceiling for a class of runs (<c>class "ci" { match-label "kind" "ci"; mem-ceiling "8g" }</c>), the machine config's drop-in
/// directory it is written in (<c>tman.d/*.kdl</c>), and the <c>size.learned=1</c> label of a CI hold sized by its caller. CI runner jobs
/// run in a systemd slice whose MemoryMax is N, and their holds were admitted against the whole host: tman admitted more CI holds than
/// the slice could hold. Model: tests/Statewalk/models/class-ceiling.kdl.
/// </summary>
[Collection("cwd")]
public sealed class ClassCeilingTests : IDisposable
{
    readonly TempDir _home = new();
    readonly TempDir _cwd = new();
    readonly string? _prevHome = Environment.GetEnvironmentVariable("TMAN_HOME");
    readonly string? _prevParent = Environment.GetEnvironmentVariable(Runner.ParentIdEnvVar);
    readonly Func<Host.Usage?> _prevHost = Admission.MeasureHost;

    const string Queue = "queue \"q\" { cores 16; mem \"64g\" }\n";
    const string Ci = "class \"ci\" { match-label \"kind\" \"ci\"; mem-ceiling \"8g\" }\n";

    public ClassCeilingTests()
    {
        Environment.SetEnvironmentVariable("TMAN_HOME", _home.Path);
        Environment.SetEnvironmentVariable(Runner.ParentIdEnvVar, null);
        // the host has room: outside load never holds a waiter here, only the class can
        Admission.MeasureHost = () => null;
        _home.WriteFile("tman.kdl", Queue + Ci);
    }

    public void Dispose()
    {
        Admission.MeasureHost = _prevHost;
        Environment.SetEnvironmentVariable("TMAN_HOME", _prevHome);
        Environment.SetEnvironmentVariable(Runner.ParentIdEnvVar, _prevParent);
        _home.Dispose();
        _cwd.Dispose();
    }

    static readonly TimeSpan Gate = TimeSpan.FromSeconds(5);

    static RunRecord Rec(string id, long memMb, bool admitted, string? kind = "ci", TimeSpan? joinedAgo = null, bool reserve = false, bool hold = false,
        string queue = "q")
    {
        var me = ProcUtil.OwnStart();
        var at = DateTime.UtcNow - (joinedAgo ?? TimeSpan.FromSeconds(1));
        var r = new RunRecord
        {
            Id = id, Name = id, Command = "/bin/sh", Args = [], Group = "g@" + id, Queue = queue, Cwd = "/tmp",
            State = admitted ? RunState.Running : RunState.Queued, AdmittedCores = 1, AdmittedMemMb = memMb,
            QueuedUtc = at, StartedUtc = at, HeartbeatUtc = DateTime.UtcNow, AdmittedUtc = admitted ? at : null, Arbitrated = true,
            Reserve = reserve, Hold = hold,
            Pid = admitted && !hold ? Environment.ProcessId : 0, ChildStartUtc = admitted && !hold ? me.Utc : null, ChildStartTicks = admitted && !hold ? me.Ticks : null,
            RunnerPid = Environment.ProcessId, RunnerStartUtc = me.Utc, RunnerStartTicks = me.Ticks,
            OwnerPid = hold ? Environment.ProcessId : null, OwnerStartUtc = hold ? me.Utc : null, OwnerStartTicks = hold ? me.Ticks : null,
            Labels = kind is null ? null : new(StringComparer.Ordinal) { ["kind"] = kind },
        };
        Store.Save(r);
        return r;
    }

    static RunRecord Reload(RunRecord r) => Store.Load(r.Id)!;

    static void Pass() => Assert.Equal(Arbiter.Outcome.Done, Arbiter.Pass("q", null, Gate));

    // ---- drop-ins

    [Fact]
    public void DropIns_AreReadAfterTheMainConfig_InFileNameOrder_AndOnlyKdlFiles()
    {
        _home.WriteFile("tman.kdl", "queue \"a\" { cores 1; mem 1g }\n");
        _home.WriteFile(Path.Combine("tman.d", "20-c.kdl"), "queue \"c\" { cores 1; mem 1g }\n");
        _home.WriteFile(Path.Combine("tman.d", "10-b.kdl"), "queue \"b\" { cores 1; mem 1g }\n");
        _home.WriteFile(Path.Combine("tman.d", "README.txt"), "queue \"no\" { cores 1; mem 1g }\n");

        Assert.Equal(["a", "b", "c"], Config.MachineQueues().Select(q => q.Name));
    }

    [Fact]
    public void ADropInIsReadWithNoMainConfig()
    {
        File.Delete(Path.Combine(_home.Path, "tman.kdl"));
        _home.WriteFile(Path.Combine("tman.d", "ci.kdl"), Queue);
        Assert.Equal(64 * 1024, Config.Queue("q").MemMb);
    }

    [Fact]
    public async Task ANodeDeclaredInTwoFiles_IsAppliedFromNeither_TheErrorNamesBoth_AndTheRestStillApplies()
    {
        _home.WriteFile("tman.kdl", Queue + "queue \"keep\" { cores 1; mem 1g }\n");
        var dropIn = _home.WriteFile(Path.Combine("tman.d", "ci.kdl"), "queue \"q\" { cores 2; mem 2g }\n" + Ci);

        Assert.Throws<FormatException>(() => Config.Queue("q"));            // neither copy wins
        Assert.Equal(["keep"], Config.MachineQueues().Select(q => q.Name)); // the main file's other node applies
        Assert.Equal(8 * 1024, ClassCeiling(await Queues()));               // and so does the drop-in's

        var report = await Queues();
        var error = Assert.Single(report.GetProperty("configErrors").EnumerateArray()).GetString()!;
        Assert.Contains(Path.Combine(_home.Path, "tman.kdl"), error);
        Assert.Contains(dropIn, error);
        Assert.Contains("queue \"q\"", error);
    }

    [Fact]
    public void ABlockDeclaredInTwoDropIns_IsAppliedFromNeither()
    {
        _home.WriteFile(Path.Combine("tman.d", "a.kdl"), "user-reserve { cores 1; mem 1g }\n");
        _home.WriteFile(Path.Combine("tman.d", "b.kdl"), "user-reserve { cores 2; mem 2g }\n");
        Assert.Null(Config.MachineUserReserve());
        Assert.Single(Config.MachineQueues());
    }

    [Fact]
    public void AClassWithoutAMemCeiling_OrWithoutALabelToMatch_IsRefused()
    {
        _home.WriteFile("tman.kdl", Queue + "class \"ci\" { match-label \"kind\" \"ci\" }\n");
        Assert.Contains("mem-ceiling", Assert.Throws<FormatException>(() => Config.MachineQueues()).Message);
        _home.WriteFile("tman.kdl", Queue + "class \"ci\" { mem-ceiling \"8g\" }\n");
        Assert.Contains("match-label", Assert.Throws<FormatException>(() => Config.MachineQueues()).Message);
    }

    // ---- the ceiling

    [Fact]
    public void AMemberThatWouldPassTheCeiling_Waits_WithRoomOnTheHost_AndSaysWhichClassAndCeiling()
    {
        Rec("held00000001", 6 * 1024, admitted: true);
        var w = Rec("member000001", 4 * 1024, admitted: false);

        Pass();

        var after = Reload(w);
        Assert.Null(after.AdmittedUtc);
        Assert.Contains("class 'ci'", after.Waiting?.Gate);
        Assert.Contains(Canon.Mem(8 * 1024), after.Waiting?.Gate);
    }

    [Fact]
    public void AMemberThatFitsUnderTheCeiling_IsAdmitted_UpToTheCeilingExactly()
    {
        Rec("held00000001", 4 * 1024, admitted: true);
        var w = Rec("member000001", 4 * 1024, admitted: false);
        Pass();
        Assert.NotNull(Reload(w).AdmittedUtc);
    }

    [Fact]
    public void MembersAdmittedInOnePass_AreCountedTogether()
    {
        var a = Rec("member00000a", 5 * 1024, admitted: false, joinedAgo: TimeSpan.FromSeconds(3));
        var b = Rec("member00000b", 5 * 1024, admitted: false, joinedAgo: TimeSpan.FromSeconds(2));
        Pass();
        Assert.NotNull(Reload(a).AdmittedUtc);
        Assert.Null(Reload(b).AdmittedUtc);
    }

    [Fact]
    public void NonMembersAreNotCharged_AndAreAdmittedPastTheCeiling()
    {
        Rec("held00000001", 8 * 1024, admitted: true);
        var other = Rec("other0000001", 20 * 1024, admitted: false, kind: "test");
        Pass();
        Assert.NotNull(Reload(other).AdmittedUtc);
    }

    [Fact]
    public void ANonMemberBehindAClassBlockedMember_IsNotHeldBehindIt_EvenPastBackfillUntil()
    {
        Rec("held00000001", 6 * 1024, admitted: true);
        // past backfill-until: an ordinary waiter of its age drains the queue; one waiting on its class must not
        var blocked = Rec("member000001", 4 * 1024, admitted: false, joinedAgo: TimeSpan.FromMinutes(40));
        var other = Rec("other0000001", 4 * 1024, admitted: false, kind: null, joinedAgo: TimeSpan.FromMinutes(1));

        Pass();

        Assert.Null(Reload(blocked).AdmittedUtc);
        Assert.NotNull(Reload(other).AdmittedUtc);
    }

    [Fact]
    public void AClassBlockedReserver_DoesNotHoldTheQueuesReservation()
    {
        Rec("held00000001", 6 * 1024, admitted: true);
        Rec("member000001", 4 * 1024, admitted: false, joinedAgo: TimeSpan.FromMinutes(2), reserve: true);
        var other = Rec("other0000001", 1024, admitted: false, kind: null);
        Pass();
        Assert.NotNull(Reload(other).AdmittedUtc);
    }

    [Fact]
    public void AMemberPastBackfillUntilThatTheCeilingHolds_IsNotPassedByALaterMember()
    {
        Rec("held00000001", 4 * 1024, admitted: true);
        var big = Rec("member00big1", 6 * 1024, admitted: false, joinedAgo: TimeSpan.FromMinutes(40));
        var small = Rec("member0small", 2 * 1024, admitted: false, joinedAgo: TimeSpan.FromMinutes(1));
        var other = Rec("other0000001", 2 * 1024, admitted: false, kind: null);

        Pass();

        Assert.Null(Reload(big).AdmittedUtc);
        Assert.Null(Reload(small).AdmittedUtc);           // the class drains for the member that has waited past the bound
        Assert.Contains("member00big1", Reload(small).Waiting?.Gate);
        Assert.NotNull(Reload(other).AdmittedUtc);        // the queue does not
    }

    [Fact]
    public void ALaterMemberPassesAYoungMemberTheCeilingHolds()
    {
        Rec("held00000001", 4 * 1024, admitted: true);
        var big = Rec("member00big1", 6 * 1024, admitted: false, joinedAgo: TimeSpan.FromMinutes(2));
        var small = Rec("member0small", 2 * 1024, admitted: false, joinedAgo: TimeSpan.FromMinutes(1));
        Pass();
        Assert.Null(Reload(big).AdmittedUtc);
        Assert.NotNull(Reload(small).AdmittedUtc);
    }

    [Fact]
    public void AMemberLargerThanTheCeiling_StartsAlone_ChargedAsTheWholeCeiling()
    {
        var huge = Rec("member0huge1", 12 * 1024, admitted: false, joinedAgo: TimeSpan.FromSeconds(3));
        var next = Rec("member0next1", 512, admitted: false, joinedAgo: TimeSpan.FromSeconds(2));
        Pass();
        Assert.NotNull(Reload(huge).AdmittedUtc);
        Assert.Null(Reload(next).AdmittedUtc);
    }

    [Fact]
    public void AWaitingHoldIsAMemberByItsLabels()
    {
        Rec("held00000001", 6 * 1024, admitted: true, hold: true);
        var w = Rec("member000001", 4 * 1024, admitted: false, hold: true);
        Pass();
        Assert.Null(Reload(w).AdmittedUtc);
        Assert.Contains("class 'ci'", Reload(w).Waiting?.Gate);
    }

    // ---- the review of #113: the guarantees C3, C4 and INV-C2 held only in one queue, and only for a waiter the pass judged

    /// <summary>
    /// C4 across queues: a member past backfill-until in queue x keeps the class's room once it fits, and a later member in queue y does
    /// not take it on the pass y's own release wakes (x passes only on its backstop). The drainer used to count only while it did not
    /// fit, so the next small member of y passed it every time room came back. Model: class-ceiling-passes.kdl, cross-queue-drain.
    /// </summary>
    [Fact]
    public void AMemberPastBackfillUntilInAnotherQueue_KeepsTheRoomItFits_FromALaterMember()
    {
        _home.WriteFile("tman.kdl", Queue + "queue \"y\" { cores 16; mem \"64g\" }\n" + Ci);
        var big = Rec("member00big1", 6 * 1024, admitted: false, joinedAgo: TimeSpan.FromMinutes(40));
        var small = Rec("member0small", 4 * 1024, admitted: false, queue: "y");

        Assert.Equal(Arbiter.Outcome.Done, Arbiter.Pass("y", null, Gate));

        Assert.Null(Reload(small).AdmittedUtc);
        Assert.Contains("member00big1", Reload(small).Waiting?.Gate);
        Assert.Null(Reload(big).AdmittedUtc);   // y's pass does not admit x's waiter: x's pass does, when it is woken
    }

    /// <summary>A member that fits beside the past-B member's need still passes it: only what would take its room is held.</summary>
    [Fact]
    public void ALaterMemberThatLeavesThePastBMemberItsRoom_StillPasses()
    {
        _home.WriteFile("tman.kdl", Queue + "queue \"y\" { cores 16; mem \"64g\" }\n" + Ci);
        Rec("member00big1", 6 * 1024, admitted: false, joinedAgo: TimeSpan.FromMinutes(40));
        var small = Rec("member0small", 2 * 1024, admitted: false, queue: "y");
        Assert.Equal(Arbiter.Outcome.Done, Arbiter.Pass("y", null, Gate));
        Assert.NotNull(Reload(small).AdmittedUtc);
    }

    /// <summary>A member ending wakes every queue, so a member waiting in another queue is judged at once, not at its backstop.</summary>
    [Fact]
    public void AMemberEnding_WakesTheOtherQueues()
    {
        _home.WriteFile("tman.kdl", Queue + "queue \"y\" { cores 16; mem \"64g\" }\n" + Ci);
        var ending = Rec("member000001", 2 * 1024, admitted: true, queue: "y");
        var evt = Store.QueueEventPath(Admission.QueueKey("q"));
        var before = File.Exists(evt) ? File.ReadAllText(evt) : null;
        Thread.Sleep(20);
        ending.State = RunState.Exited;
        ending.ExitCode = 0;
        Store.Save(ending);
        Assert.True(File.Exists(evt));
        Assert.NotEqual(before, File.ReadAllText(evt));
    }

    /// <summary>
    /// INV-C2 with a joint member: a pass for its own queue alone leaves the joint member to the joint pass, and used to leave it in the
    /// line too, unjudged by its class, so a non-member behind it waited for a member the class holds. Model: class-ceiling-passes.kdl,
    /// joint-unjudged.
    /// </summary>
    [Fact]
    public void ANonMemberBehindAJointMemberTheClassHolds_IsNotHeldBehindIt_InAPassOfItsOwnQueue()
    {
        _home.WriteFile("tman.kdl", Queue + "queue \"r\" { slots 2 }\n" + Ci);
        Rec("held00000001", 6 * 1024, admitted: true);
        var joint = Rec("member0joint", 4 * 1024, admitted: false, joinedAgo: TimeSpan.FromMinutes(2));
        joint.AlsoQueues = [new AlsoQueue { Name = "r" }];
        Store.Save(joint);
        var other = Rec("other0000001", 4 * 1024, admitted: false, kind: null);

        Pass();   // the queue's own pass, not the joint one

        Assert.Null(Reload(joint).AdmittedUtc);
        Assert.NotNull(Reload(other).AdmittedUtc);
    }

    /// <summary>
    /// C3: a reserver its class holds does not hold the queue's reservation, so its lapse clock is not started and no waiter's note names
    /// it as the holder. Model: class-ceiling-passes.kdl, held-reserver.
    /// </summary>
    [Fact]
    public void AClassBlockedReserver_IsNotStampedAsTheReservationsHolder_NorNamedAsIt()
    {
        Rec("held00000001", 6 * 1024, admitted: true);
        var reserver = Rec("member000001", 4 * 1024, admitted: false, joinedAgo: TimeSpan.FromMinutes(2), reserve: true);
        // a non-member that waits on the queue's own budget, so its note is written
        var other = Rec("other0000001", 60 * 1024, admitted: false, kind: null);
        Pass();
        Assert.Null(Reload(reserver).ReservedUtc);
        Assert.NotEqual(reserver.Id, Reload(other).Waiting?.ReservationHolder);
    }

    /// <summary>
    /// A run whose parent is admitted is not held for a past-B member of its class: its parent waits on it, and holding it keeps the
    /// parent's booking, and so the class's room, for as long as the parent waits (a deadlock when the parent is a member hold whose job's
    /// runs inherit its labels). The ceiling still holds it. Model: class-ceiling-passes.kdl, child-drained.
    /// </summary>
    [Fact]
    public void AChildOfAnAdmittedRun_IsNotHeldForAPastBMember_OnlyByTheCeiling()
    {
        var parent = Rec("parenthold01", 4 * 1024, admitted: true, hold: true);
        Rec("member00big1", 6 * 1024, admitted: false, joinedAgo: TimeSpan.FromMinutes(40), hold: true);
        var child = Rec("child0000001", 2 * 1024, admitted: false);
        child.ParentId = parent.Id;
        Store.Save(child);
        Pass();
        Assert.NotNull(Reload(child).AdmittedUtc);
    }

    /// <summary>A pass whose line holds no member does not wait for the class lock: the class cannot change by it.</summary>
    [Fact]
    public void APassWithNoMemberInItsLine_DoesNotWaitForTheClassLock()
    {
        var other = Rec("other0000001", 1024, admitted: false, kind: null);
        using var held = Admission.ClaimGate(Arbiter.ClassesGate, TimeSpan.FromSeconds(2));
        Assert.NotNull(held);
        Assert.Equal(Arbiter.Outcome.Done, Arbiter.Pass("q", null, TimeSpan.FromMilliseconds(200)));
        Assert.NotNull(Reload(other).AdmittedUtc);
    }

    /// <summary>start-now is one more door: it passes the line and the bookings, never the class's ceiling.</summary>
    [Fact]
    public void StartNow_DoesNotPassTheCeiling()
    {
        Rec("held00000001", 6 * 1024, admitted: true);
        var w = Rec("member000001", 4 * 1024, admitted: false);
        w.StartNowUtc = DateTime.UtcNow;
        Store.Save(w);
        Pass();
        Assert.Null(Reload(w).AdmittedUtc);
        Assert.Contains("class 'ci'", Reload(w).Waiting?.Gate);
    }

    /// <summary>A member over its booking is charged what it uses: the class's room is what the slice really holds.</summary>
    [Fact]
    public void AMemberOverItsBooking_IsChargedWhatItUses()
    {
        var over = Rec("held00000001", 2 * 1024, admitted: true);
        over.CurrentMemMb = 7 * 1024;
        Store.Save(over);
        var w = Rec("member000001", 2 * 1024, admitted: false);
        Pass();
        Assert.Null(Reload(w).AdmittedUtc);
    }

    /// <summary>The report's count of members waiting on the class leaves out holds of running work, which no pass holds.</summary>
    [Fact]
    public void TheReport_DoesNotCountAHoldOfRunningWork_AsWaitingOnTheClass()
    {
        Rec("held00000001", 6 * 1024, admitted: true);
        var running = Rec("member000001", 4 * 1024, admitted: false, hold: true);
        running.HeldRunning = true;
        Store.Save(running);
        var all = Store.LoadLive();
        var report = RunClass.Report(Config.MachineClasses(), all, DateTime.UtcNow, TimeSpan.FromMinutes(30));
        Assert.Equal(0, Assert.Single(report).Waiting);
    }

    // ---- size.learned

    static RunRecord JobHold(string id, long peak, DateTime at, bool learned = false) => new()
    {
        Id = id, Name = "hold", Command = "hold", Args = [], Hold = true, Detached = true, State = RunState.Exited,
        Labels = learned
            ? new SortedDictionary<string, string> { ["kind"] = "ci", ["agent"] = "ci:r1:acme/app:Checks/frontend", ["size.learned"] = "1" }
            : new SortedDictionary<string, string> { ["kind"] = "ci", ["agent"] = "ci:r1:acme/app:Checks/frontend" },
        AdmittedMemMb = 5376, AdmittedCores = 3, AdmittedUtc = at, HeartbeatUtc = at.AddMinutes(4), PeakMemMb = peak, OwnerPid = 1,
    };

    [Fact]
    public void AHoldWhoseSizeItsCallerLearned_IsTakenAtItsBooking_NotAtItsJobsHistory_AndItsUseIsStillRecorded()
    {
        var t0 = new DateTime(2027, 1, 15, 7, 0, 0, DateTimeKind.Utc);
        for (var i = 0; i < 3; i++) History.RecordJob(JobHold("h" + i, 2000 + 200 * i, t0.AddMinutes(i * 10)));
        var now = t0.AddHours(1);

        Assert.Equal(3000, History.PredictJob(JobHold("plain", 0, now), 5376)!.MemMb);   // 2400 x 1.25: the job's own history
        var learned = History.PredictJob(JobHold("learned", 0, now, learned: true), 5376);
        Assert.Equal(5376, learned!.MemMb);                                                // the booking as given
        var waiter = JobHold("learned", 0, now, learned: true);
        waiter.Prediction = learned;
        Assert.Equal(5376, Measured.CandidateCost(waiter, new Admission.AdmissionCost(3, 5376)).MemMb);   // what measured admission judges it by

        History.RecordJob(JobHold("h3", 2600, t0.AddMinutes(30), learned: true));
        Assert.Equal(4, History.PredictJob(JobHold("plain", 0, now), 5376)!.Runs);       // its use joins the job's history
    }

    // ---- tman queue

    [Fact]
    public async Task TheQueueReport_SaysPerClassItsCeilingWhatItHoldsAndWhoWaitsOnIt()
    {
        Rec("held00000001", 6 * 1024, admitted: true);
        Rec("member000001", 4 * 1024, admitted: false);
        Rec("member000002", 1024, admitted: false);
        Rec("other0000001", 4 * 1024, admitted: true, kind: null);

        var report = await Queues();
        var ci = Assert.Single(report.GetProperty("classes").EnumerateArray());
        Assert.Equal("ci", ci.GetProperty("name").GetString());
        Assert.Equal(8 * 1024, ci.GetProperty("ceilingMb").GetInt64());
        Assert.Equal(6 * 1024, ci.GetProperty("heldMb").GetInt64());
        Assert.Equal(1, ci.GetProperty("waiting").GetInt32());   // the 1 GB member fits under the ceiling: it waits on nothing of the class
        Assert.Empty(report.GetProperty("configErrors").EnumerateArray());

        var text = await TmanProcess.Run(_home.Path, _cwd.Path, null, "queue");
        Assert.Equal(0, text.Exit);
        Assert.Contains($"class \"ci\": ceiling {Canon.Mem(8 * 1024)}; held {Canon.Mem(6 * 1024)}; 1 waiting on the ceiling", text.Out);
    }

    async Task<JsonElement> Queues()
    {
        var result = await TmanProcess.Run(_home.Path, _cwd.Path, null, "queue", "--json");
        Assert.True(result.Exit == 0, result.Err);
        return JsonDocument.Parse(result.Out).RootElement.Clone();
    }

    /// <summary>
    /// CPU-capped admission is one more door (design §6.1 C6): a waiter short only of cores starts capped when nothing else holds it,
    /// and a member its class holds does not, however the cores stand. The non-member twin proves the cap would have taken it.
    /// </summary>
    [LinuxFact("identifies runners through /proc, and nothing is admitted capped on macOS")]
    public void CpuCappedAdmission_DoesNotPassTheClass() => CpuCapped("ci", startsCapped: false);

    [LinuxFact("identifies runners through /proc, and nothing is admitted capped on macOS")]
    public void CpuCappedAdmission_StartsTheNonMemberTwinCapped() => CpuCapped("other", startsCapped: true);

    void CpuCapped(string kind, bool startsCapped)
    {
        _home.WriteFile("tman.kdl", "queue \"q\" { cores 6; mem \"20g\" }\nscheduler { pressure \"observe\"; floor \"observe\"; cpu-capped \"on\" }\n"
            + "class \"ci\" { match-label \"kind\" \"ci\"; mem-ceiling \"8g\" }\n");
        Admission.MeasureHost = () => new Host.Usage(3.3, 4000);
        var held = Rec("ci0000000001", 4096, admitted: true);
        held.AdmittedCores = 3.5;
        Store.Save(held);
        var w = Rec("test00000001", 6144, admitted: false, kind: kind);
        w.AdmittedCores = 4;
        Store.Save(w);
        Pass();
        var after = Reload(w);
        if (startsCapped)
        {
            Assert.NotNull(after.AdmittedUtc);
            Assert.Equal(4, after.CappedFromCores!.Value, 2);
        }
        else
        {
            Assert.Null(after.AdmittedUtc);
            Assert.Null(after.CappedFromCores);
            Assert.Equal("ci", after.Waiting?.Class);
        }
    }

    static long ClassCeiling(JsonElement report) =>
        report.GetProperty("classes").EnumerateArray().Single(c => c.GetProperty("name").GetString() == "ci").GetProperty("ceilingMb").GetInt64();
}
