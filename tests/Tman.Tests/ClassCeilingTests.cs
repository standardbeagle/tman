using System.Diagnostics;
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

    /// <summary>
    /// A limit declared in two files binds at its strictest, never at none: applied from neither, a reserve, a run ceiling or a class's
    /// ceiling vanished, failing open. Model: class-ceiling-config.kdl, limit-dropped.
    /// </summary>
    [Fact]
    public void ALimitDeclaredInTwoDropIns_BindsAtItsStrictest()
    {
        _home.WriteFile(Path.Combine("tman.d", "a.kdl"), "user-reserve { cores 1; mem 3g }\nrun-ceiling { mem 4g; cores 2 }\n");
        _home.WriteFile(Path.Combine("tman.d", "b.kdl"), "user-reserve { cores 2; mem 2g }\nrun-ceiling { mem 6g; cores 1 }\n");
        Assert.Equal(new UserReserve(2, 3 * 1024), Config.MachineUserReserve());   // the larger of each: less for the queues
        var ceiling = Config.MachineRunCeiling()!;
        Assert.Equal(4 * 1024, ceiling.MemMb);                                     // the lower of each
        Assert.Equal(1, ceiling.Cores);
        Assert.Contains(Config.MachineConfigErrors(), e => e.Contains("user-reserve") && e.Contains("strictest"));
        Assert.Single(Config.MachineQueues());
    }

    /// <summary>
    /// The CI hook's drop-in and a hand edit of tman.kdl both declare the class: both copies apply, so the lower ceiling binds. Applied from
    /// neither, every member was admitted on the host's room alone. Model: class-ceiling-config.kdl, limit-dropped.
    /// </summary>
    [Fact]
    public void AClassInTmanKdlAndInADropIn_BothApply_TheLowerCeilingBinds()
    {
        _home.WriteFile("tman.kdl", Queue + "class \"ci\" { match-label \"kind\" \"ci\"; mem-ceiling \"6g\" }\n");
        _home.WriteFile(Path.Combine("tman.d", "ci.kdl"), Ci);
        Rec("held00000001", 4 * 1024, admitted: true);
        var w = Rec("member000001", 3 * 1024, admitted: false);   // fits the drop-in's 8g, not tman.kdl's 6g
        Pass();
        Assert.Null(Reload(w).AdmittedUtc);
        Assert.Contains("class 'ci'", Reload(w).Waiting?.Gate);
        Assert.Contains(Config.MachineConfigErrors(), e => e.Contains("class \"ci\""));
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
    /// fit, so the next small member of y passed it every time room came back. Model: class-ceiling-passes.kdl, cross-queue-drain (owed-member-fits).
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

    (Process Proc, Task<string> Err) StartTman(IReadOnlyDictionary<string, string?> env, params string[] args)
    {
        var psi = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "tman"))
        {
            RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = _home.Path,
        };
        psi.Environment["TMAN_HOME"] = _home.Path;
        psi.Environment["TMAN_HOST_LOAD"] = "off";
        psi.Environment.Remove(Runner.ParentIdEnvVar);
        psi.Environment.Remove(Labels.EnvVar);
        foreach (var (k, v) in env)
            if (v is null) psi.Environment.Remove(k); else psi.Environment[k] = v;
        foreach (var a in args) psi.ArgumentList.Add(a);
        var proc = Process.Start(psi)!;
        _ = proc.StandardOutput.ReadToEndAsync();
        return (proc, proc.StandardError.ReadToEndAsync());
    }

    static RunRecord Labelled(RunRecord r, params (string Key, string Value)[] labels)
    {
        foreach (var (k, v) in labels) r.Labels![k] = v;
        Store.Save(r);
        return r;
    }

    /// <summary>
    /// An admitted hold of a CI job (task, step and run labels) is charged its booking, and a retry of it waits on the ceiling: the hold
    /// of the same work was the hold itself, which charged every such hold nothing and let its retries need nothing.
    /// Model: class-ceiling-charge.kdl, self-booked.
    /// </summary>
    [Fact]
    public void HoldsOfOneJob_AreEachChargedTheirBooking_AndARetryWaitsOnTheCeiling()
    {
        var job = new[] { ("task", "build"), ("step", "compile"), ("run", "r17") };
        Labelled(Rec("taskhold0001", 4 * 1024, admitted: true, hold: true), job);
        Labelled(Rec("taskhold0002", 4 * 1024, admitted: true, hold: true), job);
        var retry = Labelled(Rec("taskhold0003", 4 * 1024, admitted: false, hold: true), job);
        var ci = Assert.Single(Config.MachineClasses());
        Assert.Equal(8 * 1024, ci.HeldMb(Store.LoadLive()));
        Pass();
        Assert.Null(Reload(retry).AdmittedUtc);
        Assert.Contains("class 'ci'", Reload(retry).Waiting?.Gate);
    }

    /// <summary>
    /// A run its hold books is charged with its hold: the two together at the larger of the hold's booking and what its runs take. The
    /// run was charged nothing and the hold only its booking, so a job's run grown past its hold's booking was counted nowhere, and the
    /// class admitted more beside it. Model: class-ceiling-charge.kdl, overage-dropped.
    /// </summary>
    [Fact]
    public void AHoldsWorkGrownPastItsBooking_IsCharged_AndAnotherMemberWaits()
    {
        var hold = Labelled(Rec("jobhold00001", 2 * 1024, admitted: true, hold: true), ("agent", "ci:r1:acme/app:Checks/frontend"));
        var run = Labelled(Rec("jobrun000001", 1024, admitted: true), ("agent", "ci:r1:acme/app:Checks/frontend"));
        run.CurrentMemMb = 7 * 1024;
        Store.Save(run);
        var ci = Assert.Single(Config.MachineClasses());
        Assert.Equal(7 * 1024, ci.HeldMb(Store.LoadLive()));
        var w = Rec("member000001", 2 * 1024, admitted: false);
        Pass();
        Assert.Null(Reload(w).AdmittedUtc);
        Assert.NotNull(Reload(hold).AdmittedUtc);
    }

    /// <summary>The word a project sizes its work by says nothing of whose work it is: a hold with it and a run without are still charged once.</summary>
    [Fact]
    public void AHoldAndItsWork_AreChargedTogether_WhenOnlyOneSaysSizeSince()
    {
        Labelled(Rec("jobhold00001", 2 * 1024, admitted: true, hold: true), ("agent", "ci:r1:acme/app:Checks/frontend"), ("size.since", "smaller-pages"));
        var run = Labelled(Rec("jobrun000001", 1024, admitted: true), ("agent", "ci:r1:acme/app:Checks/frontend"));
        run.CurrentMemMb = 7 * 1024;
        Store.Save(run);
        Assert.Equal(7 * 1024, Assert.Single(Config.MachineClasses()).HeldMb(Store.LoadLive()));
    }

    /// <summary>
    /// A member that books no memory, and that no admitted run books, is held by a class already past its ceiling: a need of 0 was let
    /// through whatever the class held. Model: class-ceiling-charge.kdl, need-zero-exempt.
    /// </summary>
    [Fact]
    public void AMemberBookingNoMemory_IsHeldByAClassPastItsCeiling()
    {
        Rec("member000001", 5 * 1024, admitted: true);
        Rec("member000002", 5 * 1024, admitted: true);   // 10g of an 8g ceiling: each grew after its admission
        var w = Rec("zero00000001", 0, admitted: false);
        Pass();
        Assert.Null(Reload(w).AdmittedUtc);
        Assert.Contains("class 'ci'", Reload(w).Waiting?.Gate);
    }

    /// <summary>
    /// A member booking no memory is held by a class charged exactly its ceiling: have + 0 > ceiling never holds it there, and a charge
    /// cut to the ceiling sits exactly at it. Model: class-ceiling-charge.kdl, need-zero-at-ceiling.
    /// </summary>
    [Fact]
    public void AMemberBookingNoMemory_IsHeldByAClassAtExactlyItsCeiling()
    {
        Rec("member000001", 4 * 1024, admitted: true);
        Rec("member000002", 4 * 1024, admitted: true);
        var w = Rec("zero00000001", 0, admitted: false);
        Pass();
        Assert.Null(Reload(w).AdmittedUtc);
        Assert.Contains("class 'ci'", Reload(w).Waiting?.Gate);
    }

    static readonly (string, string)[] Job = [("task", "build"), ("step", "compile"), ("run", "r17")];

    static RunRecord Work(string id, long memMb, bool admitted)
    {
        var r = Rec(id, memMb, admitted, kind: null);
        r.Labels = new SortedDictionary<string, string>(StringComparer.Ordinal) { ["task"] = "build", ["step"] = "compile", ["run"] = "r17" };
        Store.Save(r);
        return r;
    }

    /// <summary>
    /// A pass whose line holds work a member hold books (a run of its task, step and run; not a member itself) takes the class lock: its
    /// admission raises the hold's charge, and taken without the lock it could land under another queue's pass that read the charge
    /// before it. Model: class-ceiling-charge.kdl, booked-lockless.
    /// </summary>
    [Fact]
    public void APassWithBookedWorkInItsLine_IsBusy_WhileTheClassLockIsHeld()
    {
        Labelled(Rec("taskhold0001", 2 * 1024, admitted: true, hold: true), Job);
        var w = Work("jobwork0001", 4 * 1024, admitted: false);
        using var held = Admission.ClaimGate(Arbiter.ClassesGate, TimeSpan.FromSeconds(2));
        Assert.NotNull(held);
        Assert.Equal(Arbiter.Outcome.GateBusy, Arbiter.Pass("q", null, TimeSpan.FromMilliseconds(200)));
        Assert.Null(Reload(w).AdmittedUtc);
    }

    /// <summary>
    /// A run of an admitted hold's task, step and run starts on the hold's booking without a pass, so it is running and never admitted:
    /// it is charged with the hold all the same. Counting only admitted work charged it to nobody.
    /// Model: class-ceiling-charge.kdl, direct-work-uncharged.
    /// </summary>
    [Fact]
    public void ARunStartedOnItsHoldsBooking_IsChargedWithTheHold()
    {
        Labelled(Rec("taskhold0001", 2 * 1024, admitted: true, hold: true), Job);
        var run = Work("jobwork0001", 0, admitted: true);
        run.AdmittedUtc = null;
        run.AdmittedMemMb = null;
        run.CurrentMemMb = 7 * 1024;
        Store.Save(run);
        Assert.Equal(7 * 1024, Assert.Single(Config.MachineClasses()).HeldMb(Store.LoadLive()));
    }

    /// <summary>A drop-in whose name holds a line break is read like any other: in the bundle it split its own marker line, refusing the config.</summary>
    [UnixFact("a file name with a line break")]
    public void ADropInNamedWithALineBreak_IsRead()
    {
        _home.WriteFile("tman.kdl", Queue);
        _home.WriteFile(Path.Combine("tman.d", "ci.kdl"), Ci);
        File.WriteAllText(Path.Combine(_home.Path, "tman.d", "odd\nname.kdl"), "user-reserve { cores 1; mem 1g }\n");
        Assert.Equal(8 * 1024, Assert.Single(Config.MachineClasses()).CeilingMb);
        Assert.Equal(new UserReserve(1, 1024), Config.MachineUserReserve());
    }

    static RunRecord RunningUnadmitted(string id, string? parent, long currentMb, params (string, string)[] labels) =>
        RunningUnadmitted(id, parent, currentMb, "ci", labels);

    static RunRecord RunningUnadmitted(string id, string? parent, long currentMb, string? kind, params (string, string)[] labels)
    {
        var r = Rec(id, 0, admitted: true, kind: kind);
        r.AdmittedUtc = null;
        r.AdmittedMemMb = null;
        r.ParentId = parent;
        r.CurrentMemMb = currentMb;
        foreach (var (k, v) in labels) r.Labels![k] = v;
        Store.Save(r);
        return r;
    }

    /// <summary>
    /// A run nested in work its hold books, where that work started on the hold's booking (running, never admitted), is charged once,
    /// in its parent's measured tree: only an admitted parent booked its nested run, so it matched the hold by the labels it inherited
    /// and was charged beside the tree that holds it. Model: class-ceiling-tree.kdl, tree-counted-twice.
    /// </summary>
    [Fact]
    public void ARunNestedInWorkStartedOnABooking_IsChargedOnce()
    {
        var hold = Labelled(Rec("taskhold0001", 2 * 1024, admitted: true, hold: true), Job);
        var a = RunningUnadmitted("jobwork0001", hold.Id, 6 * 1024, Job);   // its tree: itself and b
        RunningUnadmitted("jobwork0002", a.Id, 3 * 1024, Job);
        Assert.Equal(6 * 1024, Assert.Single(Config.MachineClasses()).HeldMb(Store.LoadLive()));
    }

    /// <summary>A member's grandchild (nested in its nested run) is in the member's measured tree, charged once with it.</summary>
    [Fact]
    public void AMembersGrandchild_IsChargedOnce_InTheMembersTree()
    {
        var member = Rec("member000001", 4 * 1024, admitted: true);
        member.CurrentMemMb = 5 * 1024;
        Store.Save(member);
        var child = RunningUnadmitted("nested000001", member.Id, 1024);
        RunningUnadmitted("nested000002", child.Id, 1024);
        Assert.Equal(5 * 1024, Assert.Single(Config.MachineClasses()).HeldMb(Store.LoadLive()));
    }

    /// <summary>
    /// A drop-in named with a line break and one named with a backslash and an n are two files: escaped alike, they read as one file
    /// declaring its block twice, which refused the config.
    /// </summary>
    [UnixFact("file names with a line break and a backslash")]
    public void DropInsWhoseNamesEscapeAlike_AreTwoFiles()
    {
        _home.WriteFile("tman.kdl", Queue);
        Directory.CreateDirectory(Path.Combine(_home.Path, "tman.d"));
        File.WriteAllText(Path.Combine(_home.Path, "tman.d", "a\nb.kdl"), "user-reserve { cores 1; mem 1g }\n");
        File.WriteAllText(Path.Combine(_home.Path, "tman.d", "a\\nb.kdl"), "user-reserve { cores 2; mem 2g }\n");
        Assert.Equal(new UserReserve(2, 2 * 1024), Config.MachineUserReserve());
        Assert.Contains(Config.MachineConfigErrors(), e => e.Contains("user-reserve") && e.Contains("strictest"));
    }

    /// <summary>
    /// Work started on a hold's booking has no booking of its own, so its tree is charged at least what its nested runs are charged: a
    /// parent not sampled yet (or whose tree sampler failed) left its nested run, measured at its full size, charged nothing beside the
    /// hold's booking (the re-review of #113 at 62c4c18). Model: class-ceiling-tree.kdl, unsampled-parent.
    /// </summary>
    [Fact]
    public void ARunNestedInUnsampledWork_IsChargedItsOwnMeasure()
    {
        var hold = Labelled(Rec("taskhold0001", 2 * 1024, admitted: true, hold: true), Job);
        var a = RunningUnadmitted("jobwork0001", null, 0, Job);   // not sampled yet
        RunningUnadmitted("jobwork0002", a.Id, 6 * 1024, Job);
        Assert.Equal(6 * 1024, Assert.Single(Config.MachineClasses()).HeldMb(Store.LoadLive()));
    }

    /// <summary>A member's tree is charged at least what its nested runs are charged, when they measure more than its own sample says.</summary>
    [Fact]
    public void AMembersNestedRun_GrownPastItsParentsMeasure_IsCharged()
    {
        var member = Rec("member000001", 2 * 1024, admitted: true);
        RunningUnadmitted("nested000001", member.Id, 5 * 1024);
        Assert.Equal(5 * 1024, Assert.Single(Config.MachineClasses()).HeldMb(Store.LoadLive()));
    }

    /// <summary>
    /// A member nested any depth below a member is booked by it, never held while its ancestors wait on it: a chain of parent ids was
    /// followed 16 deep, and past that a nested member was judged as a newcomer.
    /// </summary>
    [Fact]
    public void AMemberNestedDeeperThanSixteen_IsBookedByItsAncestor()
    {
        var parent = Rec("member000001", 2 * 1024, admitted: true);
        for (var i = 0; i < 20; i++) parent = RunningUnadmitted($"chain{i:0000000}", parent.Id, 0, kind: null);
        var waiter = Rec("waiter000001", 3 * 1024, admitted: false);
        waiter.ParentId = parent.Id;
        Store.Save(waiter);
        Assert.Equal(0, Assert.Single(Config.MachineClasses()).NeedMb(waiter, Store.LoadLive()));
    }

    /// <summary>
    /// A drop-in's name is read back as it is on disk, backslashes included: the bundle escaped a backslash and never decoded it, so every
    /// Windows path showed doubled backslashes in errors and in `tman queue --json`'s source.
    /// </summary>
    [UnixFact("a backslash in a file name")]
    public void ADropInNamedWithABackslash_IsNamedAsItIs()
    {
        _home.WriteFile("tman.kdl", Queue);
        var file = Path.Combine(_home.Path, "tman.d", "a\\b.kdl");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, Ci);
        Assert.Equal(file, Assert.Single(Config.MachineClasses()).Source);
    }

    /// <summary>A bundle naming a Windows path reads it back with single backslashes, and a line break and a carriage return in a name too.</summary>
    [Fact]
    public void ABundlesNames_RoundTripBackslashesAndLineBreaks()
    {
        foreach (var name in new[] { @"C:\Users\me\.config\tman\tman.d\ci.kdl", "/x/tman.d/odd\nna\\me\r.kdl" })
        {
            var written = name.Replace("\\", "\\\\").Replace("\n", "\\n").Replace("\r", "\\r");
            var bundle = $"//tman-machine-config 3\n//tman-source {Ci.Length} {written}\n{Ci}";
            Assert.Equal(name, Assert.Single(Config.ParseMachine(bundle, "/x/tman.kdl").Classes!).Source);
        }
    }

    /// <summary>
    /// Runs whose parent ids name each other (a corrupt store) are charged as unbooked: each one's booker was the other, a non-hold, so
    /// neither was charged and the class under-counted (the re-review of #113 at 32449b0).
    /// </summary>
    [Fact]
    public void RunsNamingEachOtherAsParent_AreChargedAsUnbooked()
    {
        RunningUnadmitted("cycle0000001", "cycle0000002", 3 * 1024);
        RunningUnadmitted("cycle0000002", "cycle0000001", 2 * 1024, kind: null);
        Assert.Equal(3 * 1024, Assert.Single(Config.MachineClasses()).HeldMb(Store.LoadLive()));
    }

    /// <summary>A bundle of format 2 (never released) is read with its names as they were written: it did not decode them.</summary>
    [Fact]
    public void AFormat2Bundle_IsReadWithItsNamesAsWritten()
    {
        const string name = @"C:\\Users\\me\\tman.d\\ci.kdl";
        var bundle = $"//tman-machine-config 2\n//tman-source {Ci.Length} {name}\n{Ci}";
        Assert.Equal(name, Assert.Single(Config.ParseMachine(bundle, "/x/tman.kdl").Classes!).Source);
    }

    /// <summary>A format-3 bundle whose name holds an escape its writer never makes, or ends in a lone backslash, does not read back.</summary>
    [Theory]
    [InlineData(@"/x/tman.d/a\xb.kdl")]
    [InlineData(@"/x/tman.d/ab.kdl\")]
    public void AFormat3BundleWithABadEscape_IsRefused(string written)
    {
        var bundle = $"//tman-machine-config 3\n//tman-source {Ci.Length} {written}\n{Ci}";
        Assert.Throws<FormatException>(() => Config.ParseMachine(bundle, "/x/tman.kdl"));
    }

    /// <summary>size.learned is the caller's word about the run it labels, so it is not passed down: a job's own runs are booked by their history.</summary>
    [UnixFact("runs a real tman apphost")]
    public async Task SizeLearned_IsNotInheritedByTheRunsARunStarts()
    {
        _home.WriteFile("tman.kdl", "queue \"q\" { cores 16; mem \"64g\" }\n");
        var psi = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "tman"))
        {
            RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = _home.Path,
        };
        psi.Environment["TMAN_HOME"] = _home.Path;
        psi.Environment["TMAN_HOST_LOAD"] = "off";
        psi.Environment.Remove(Runner.ParentIdEnvVar);
        psi.Environment.Remove(Labels.EnvVar);
        foreach (var a in new[] { "run", "--queue", "q", "--label", "kind=ci", "--label", History.SizeLearnedLabel + "=1", "--", "sh", "-c", "printf '%s' \"$" + Labels.EnvVar + "\"" })
            psi.ArgumentList.Add(a);
        using var proc = Process.Start(psi)!;
        var stdout = proc.StandardOutput.ReadToEndAsync();
        var stderr = proc.StandardError.ReadToEndAsync();
        try
        {
            Assert.True(proc.WaitForExit(40_000), "the run did not finish");
            Assert.True(proc.ExitCode == 0, await stderr);
            var passed = await stdout.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Contains("kind=ci", passed);
            Assert.DoesNotContain(History.SizeLearnedLabel, passed);
        }
        finally { Finish(proc); }
    }

    /// <summary>Two copies of a class are told apart in the report by the file each came from.</summary>
    [Fact]
    public async Task TwoCopiesOfAClass_AreReportedWithTheFileEachCameFrom()
    {
        _home.WriteFile("tman.kdl", Queue + "class \"ci\" { match-label \"kind\" \"ci\"; mem-ceiling \"6g\" }\n");
        var dropIn = _home.WriteFile(Path.Combine("tman.d", "ci.kdl"), Ci);
        var classes = (await Queues()).GetProperty("classes").EnumerateArray().ToList();
        Assert.Equal(2, classes.Count);
        Assert.Contains(classes, c => c.GetProperty("source").GetString() == Path.Combine(_home.Path, "tman.kdl"));
        Assert.Contains(classes, c => c.GetProperty("source").GetString() == dropIn);
    }

    /// <summary>
    /// A drop-in whose text has a line like the bundle's file marker is read as one file: split there, the rest of it was read as the
    /// file the line names, so a queue it shares with tman.kdl read as declared twice in tman.kdl and refused the whole config.
    /// </summary>
    [Fact]
    public void ADropInLineLikeTheBundlesMarker_DoesNotSplitIt()
    {
        var main = _home.WriteFile("tman.kdl", Queue + "queue \"keep\" { cores 1; mem 1g }\n");
        var dropIn = _home.WriteFile(Path.Combine("tman.d", "ci.kdl"), "//tman-source " + main + "\nqueue \"keep\" { cores 2; mem 2g }\n" + Ci);
        Assert.Contains(Config.MachineConfigErrors(), e => e.Contains(dropIn) && e.Contains("queue \"keep\""));
        Assert.Equal(8 * 1024, Assert.Single(Config.MachineClasses()).CeilingMb);
    }

    static void Finish(Process proc)
    {
        if (!proc.HasExited) { try { proc.Kill(entireProcessTree: true); } catch (InvalidOperationException) { } }
    }

    /// <summary>
    /// A CI job's own `tman run`, as the runner makes it: it inherits its admitted member hold's labels (TMAN_LABELS) and no run id, and
    /// queues as an ordinary member. It is the hold's work, which the hold books: the class neither charges it nor holds it for a past-B
    /// member. Held for one, as it was, it waited on the past-B member, which waited on the hold's room, which waited on it.
    /// Model: class-ceiling-children.kdl, job-run-drained.
    /// </summary>
    [UnixFact("runs a real tman apphost")]
    public async Task AJobsOwnRun_InheritingItsHoldsLabels_IsNotHeldForAPastBMember()
    {
        var hold = Rec("jobhold00001", 4 * 1024, admitted: true, hold: true);
        hold.Labels = new SortedDictionary<string, string>(StringComparer.Ordinal) { ["kind"] = "ci", ["agent"] = "ci:r1:acme/app:Checks/frontend" };
        Store.Save(hold);
        Rec("member00big1", 6 * 1024, admitted: false, joinedAgo: TimeSpan.FromMinutes(40), hold: true);
        var (proc, err) = StartTman(new Dictionary<string, string?> { [Labels.EnvVar] = "agent=ci:r1:acme/app:Checks/frontend,kind=ci" },
            "run", "--queue", "q", "--mem", "2g", "--queue-timeout", "20s", "--", "true");
        try
        {
            Assert.True(proc.WaitForExit(40_000), "the job's run did not finish");
            Assert.True(proc.ExitCode == 0, await err);
        }
        finally { Finish(proc); }
    }

    /// <summary>
    /// A nested run (TMAN_RUN_ID) that books a slot of another queue, as the runner makes it: need 0 (a slot, no memory), a member by the
    /// labels it inherited. Its parent and another member are over the ceiling by growth; held by the ceiling check (have + 0 >
    /// ceiling), as it was, it held its parent for ever. Model: class-ceiling-children.kdl, zero-need-held.
    /// </summary>
    [UnixFact("runs a real tman apphost")]
    public async Task ANestedSlotRunOfNeedZero_IsNotHeldByACeilingItsClassGrewPast()
    {
        _home.WriteFile("tman.kdl", Queue + "queue \"pg\" { slots 2 }\n" + Ci);
        var parent = Rec("parent000001", 6 * 1024, admitted: true);
        Rec("member000002", 6 * 1024, admitted: true);   // the two together are 12g of an 8g ceiling: growth, not an admission
        var (proc, err) = StartTman(new Dictionary<string, string?> { [Runner.ParentIdEnvVar] = parent.Id, [Labels.EnvVar] = "kind=ci" },
            "run", "--queue", "q", "--also-queue", "pg", "--queue-timeout", "20s", "--", "true");
        try
        {
            Assert.True(proc.WaitForExit(40_000), "the nested run did not finish");
            Assert.True(proc.ExitCode == 0, await err);
        }
        finally { Finish(proc); }
    }

    /// <summary>A nested run is charged nothing in its class: its memory is in its parent's tree, which its parent's charge counts.</summary>
    [Fact]
    public void ANestedRun_IsChargedNothing_ItsMemoryIsItsParents()
    {
        var parent = Rec("parent000001", 4 * 1024, admitted: true);
        var nested = Rec("nested000001", 0, admitted: true);
        nested.ParentId = parent.Id;
        nested.CurrentMemMb = 3 * 1024;
        Store.Save(nested);
        var ci = Assert.Single(Config.MachineClasses());
        Assert.Equal(4 * 1024, ci.HeldMb(Store.LoadLive()));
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

    /// <summary>With a member in its line, a pass that cannot get the class lock is a busy gate: it admits nothing unjudged.</summary>
    [Fact]
    public void APassWithAMemberInItsLine_IsBusy_WhileTheClassLockIsHeld()
    {
        var w = Rec("member000001", 1024, admitted: false);
        using var held = Admission.ClaimGate(Arbiter.ClassesGate, TimeSpan.FromSeconds(2));
        Assert.NotNull(held);
        Assert.Equal(Arbiter.Outcome.GateBusy, Arbiter.Pass("q", null, TimeSpan.FromMilliseconds(200)));
        Assert.Null(Reload(w).AdmittedUtc);
    }

    /// <summary>The light lane is one more door: tiny control work passes the line and the bookings, never the class's ceiling.</summary>
    [Fact]
    public void TheLightLane_DoesNotPassTheCeiling()
    {
        _home.WriteFile("tman.kdl", Queue + Ci + "scheduler { light \"sh\" }\n");
        Rec("held00000001", 6 * 1024, admitted: true);
        var w = Rec("member000001", 4 * 1024, admitted: false);
        var other = Rec("other0000001", 4 * 1024, admitted: false, kind: null);
        Pass();
        Assert.Null(Reload(w).AdmittedUtc);
        Assert.Contains("class 'ci'", Reload(w).Waiting?.Gate);
        Assert.True(Reload(other).OnLightLane);   // the lane is open: only the class keeps the member out
    }

    /// <summary>A member past the starvation bound is still held by the ceiling: starvation passes the queue's line, never the class.</summary>
    [Fact]
    public void AMemberPastTheStarvationBound_IsStillHeldByTheCeiling()
    {
        Rec("held00000001", 6 * 1024, admitted: true);
        var w = Rec("member000001", 4 * 1024, admitted: false, joinedAgo: TimeSpan.FromHours(3));
        Pass();
        Assert.Null(Reload(w).AdmittedUtc);
    }

    /// <summary>
    /// A run whose caller learned its size (size.learned=1) is booked at what it asks, never raised by its group's history: a prediction
    /// with no cores fell through to the group's records, which booked it at their peak.
    /// </summary>
    [Fact]
    public void ASizeLearnedRun_IsBookedAtWhatItAsks_NotAtItsGroupsHistory()
    {
        var at = DateTime.UtcNow.AddHours(-1);
        for (var i = 0; i < 3; i++)
            Store.Save(new RunRecord
            {
                Id = $"past0000000{i}", Command = "/bin/sh", Args = [], Group = "g@learned", Queue = "q", State = RunState.Exited, ExitCode = 0,
                StartedUtc = at.AddMinutes(i), HeartbeatUtc = at.AddMinutes(i + 1), PeakMemMb = 9 * 1024, PeakCores = 2, WallSeconds = 60,
            });
        var w = new RunRecord
        {
            Id = "learned00001", Command = "/bin/sh", Args = [], Group = "g@learned", Queue = "q",
            Labels = new SortedDictionary<string, string>(StringComparer.Ordinal) { [History.SizeLearnedLabel] = "1" },
        };
        var cost = Admission.ExpectedCost(w, Config.Queue("q"), 1, 2 * 1024);
        Assert.Equal(2 * 1024, cost.MemMb);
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
