using System.Text.Json;
using Tman;
using Xunit;

namespace Tman.Tests;

/// <summary>A live parent record in the test's store, owned by the test host, as a supervising tman's would be.</summary>
static class LiveParent
{
    public static RunRecord Save(string id, double cores = 1, long memMb = 1024, bool hold = false, string? queue = "compile",
        RunState state = RunState.Running, int slots = 0, string? parentId = null)
    {
        var me = ProcUtil.OwnStart();
        var r = new RunRecord
        {
            Id = id, Command = hold ? "hold" : "/bin/sh", Args = [], State = state, Queue = queue, Hold = hold, ParentId = parentId,
            AdmittedUtc = state == RunState.Queued ? null : DateTime.UtcNow,
            AdmittedCores = state == RunState.Queued ? null : cores, AdmittedMemMb = state == RunState.Queued ? null : memMb,
            AdmittedSlots = slots > 0 ? slots : null,
            QueuedUtc = DateTime.UtcNow, StartedUtc = DateTime.UtcNow, HeartbeatUtc = DateTime.UtcNow, Cwd = "/tmp",
            Pid = Environment.ProcessId, ChildStartUtc = me.Utc, ChildStartTicks = me.Ticks,
            RunnerPid = Environment.ProcessId, RunnerStartUtc = me.Utc, RunnerStartTicks = me.Ticks,
        };
        Store.Save(r);
        return r;
    }

    /// <summary>
    /// The same live booking run, written into another tman's home: for a test that drives the built tman as a
    /// subprocess with its own TMAN_HOME, which this process's <see cref="Store"/> does not point at.
    /// </summary>
    public static void SaveIn(string home, string id, double cores = 1, long memMb = 1024)
    {
        var me = ProcUtil.OwnStart();
        var r = new RunRecord
        {
            Id = id, Command = "/bin/sh", Args = [], State = RunState.Running, Queue = "compile",
            AdmittedUtc = DateTime.UtcNow, AdmittedCores = cores, AdmittedMemMb = memMb,
            QueuedUtc = DateTime.UtcNow, StartedUtc = DateTime.UtcNow, HeartbeatUtc = DateTime.UtcNow, Cwd = "/tmp",
            Pid = Environment.ProcessId, ChildStartUtc = me.Utc, ChildStartTicks = me.Ticks,
            RunnerPid = Environment.ProcessId, RunnerStartUtc = me.Utc, RunnerStartTicks = me.Ticks,
        };
        var runs = Path.Combine(home, "runs");
        Directory.CreateDirectory(runs);
        File.WriteAllText(Path.Combine(runs, id + ".json"), JsonSerializer.Serialize(r, RunRecordJsonContext.Default.RunRecord));
    }
}

/// <summary>
/// TMAN_RUN_ID buys a run nothing unless it names a live run that books cost (design §8 I1, gaps 9 and 12).
/// Any value used to nest: a made-up id skipped every queue, booking and the run-ceiling.
/// </summary>
public class NestingDecideTests
{
    static RunRecord Rec(string id, double cores = 0, long mem = 0, bool hold = false, RunState state = RunState.Running,
        string? parent = null, string? queue = "q") =>
        new() { Id = id, Command = "x", Args = [], State = state, Hold = hold, ParentId = parent, Queue = queue,
                AdmittedCores = cores, AdmittedMemMb = mem };

    static Func<string, RunRecord?> Store(params RunRecord[] rs) => id => rs.FirstOrDefault(r => r.Id == id);

    [Fact]
    public void NoParent_IsNotNested() => Assert.Equal(Nesting.Kind.None, Nesting.Decide(null, Store()).Kind);

    [Theory]
    [InlineData("ci-wsl-linux-org")]
    [InlineData("00000000deadbeef")]
    [InlineData("")]
    public void AMadeUpParent_IsUnknown_AndBooksAsItsOwn(string id)
    {
        var v = Nesting.Decide(id, Store(Rec("real", cores: 2)));
        Assert.Equal(Nesting.Kind.UnknownParent, v.Kind);
        Assert.False(v.Nested);
        Assert.Contains("unknown-parent", Nesting.Note(v, id));
    }

    [Fact]
    public void AnEndedParent_IsUnknown() =>
        Assert.Equal(Nesting.Kind.UnknownParent, Nesting.Decide("p", Store(Rec("p", cores: 2, state: RunState.Exited))).Kind);

    [Theory]
    [InlineData(2, 0)]
    [InlineData(0, 512)]
    public void ALiveParentThatBooksCost_Nests(double cores, long mem)
    {
        var v = Nesting.Decide("p", Store(Rec("p", cores: cores, mem: mem)));
        Assert.Equal(Nesting.Kind.UnderBooking, v.Kind);
        Assert.True(v.Nested);
        Assert.Null(Nesting.Note(v, "p"));
    }

    [Fact]
    public void ACostBookingHold_Nests() =>
        Assert.True(Nesting.Decide("h", Store(Rec("h", cores: 4, mem: 8192, hold: true))).Nested);

    [Fact]
    public void ASlotsOnlyHold_DoesNotNest_ItsWorkBooksItsOwnCoresAndMemory()
    {
        var hold = Rec("h", hold: true, queue: "agents");
        hold.AdmittedSlots = 1;
        var v = Nesting.Decide("h", Store(hold));
        Assert.Equal(Nesting.Kind.UnderSlotsHold, v.Kind);
        Assert.False(v.Nested);
        Assert.Equal(0, Nesting.SlotsFor(v, "agents", 1));   // the hold has that slot already
        Assert.Equal(1, Nesting.SlotsFor(v, "default", 1));  // any other queue's slot is the run's to book
        // a zero-cost hold that holds no slot (`tman hold` with neither) has none to give: its work books the slot it asks for
        var none = Nesting.Decide("h", Store(Rec("h", hold: true, queue: "agents")));
        Assert.Equal(Nesting.Kind.UnderSlotsHold, none.Kind);
        Assert.Equal(1, Nesting.SlotsFor(none, "agents", 1));
    }

    [Fact]
    public void ASlotsOnlyHoldsWork_ThatNeedsASlotItsHoldLacks_IsRefused_NeverWaitsWhileTheHoldKeepsItsOwn()
    {
        // D5 for a hold's work: hold h1 keeps a slot of 'a', its work waits for 'b'; hold h2 keeps 'b', its work waits for 'a'
        var hold = Rec("h", hold: true, queue: "a");
        hold.AdmittedSlots = 1;
        var v = Nesting.Decide("h", Store(hold));
        var refused = Nesting.SlotRefusal(v, "b", 1, null);
        Assert.NotNull(refused);
        Assert.Equal(Runner.ExitRefused, refused.ExitCode);
        Assert.StartsWith("nested-needs-slot:", refused.Message);
        Assert.NotNull(Nesting.SlotRefusal(v, "default", 0, [new AlsoQueue { Name = "b" }]));
        // its own hold's slot, or no slot at all: it books its cores and memory and may wait for them
        Assert.Null(Nesting.SlotRefusal(v, "a", 1, null));
        Assert.Null(Nesting.SlotRefusal(v, "default", 0, null));
        // a hold that keeps no slot cannot be half of the cycle
        Assert.Null(Nesting.SlotRefusal(Nesting.Decide("h", Store(Rec("h", hold: true, queue: "a"))), "b", 1, null));
        // and nothing else is this rule's to refuse
        Assert.Null(Nesting.SlotRefusal(Nesting.Decide("x", Store()), "b", 1, null));
    }

    [Fact]
    public void AnUnbookedParentThatHoldsASlot_ItsChildIsRefusedASlotItLacks()
    {
        // a run that books no cores or memory but a slot, with no scope of its own: its child books as its own, and may not wait for 'b'
        var parent = Rec("p", queue: "a");
        parent.AdmittedSlots = 1;
        var v = Nesting.Decide("p", Store(parent));
        Assert.Equal(Nesting.Kind.UnboundedParent, v.Kind);
        Assert.Contains("which holds a slot of 'a' but none of 'b'", Nesting.SlotRefusal(v, "b", 1, null)?.Message);
        // its own queue's slot is the child's to book here (the parent is no hold), and the parent already has one of 'a'
        Assert.Null(Nesting.SlotRefusal(v, "a", 1, null));
        Assert.Null(Nesting.SlotRefusal(Nesting.Decide("p", Store(Rec("p", queue: "a"))), "b", 1, null));
    }

    [Fact]
    public void AQueuedParent_BooksNothingYet_SoItsChildBooksAsItsOwn() =>
        Assert.Equal(Nesting.Kind.ParentNotAdmitted,
            Nesting.Decide("p", Store(Rec("p", state: RunState.Queued))).Kind);

    [Theory]
    [InlineData("tman-p.scope")]
    [InlineData("/sys/fs/cgroup/user.slice/tman/tman-p")]
    public void AnUnbookedRunTmanStarted_Nests_OnlyFromInsideItsOwnScope(string scope)
    {
        // its tree stays in that scope (a nested run never leaves it), so the scope's ceiling bounds the whole tree
        Assert.Equal(Nesting.Kind.UnderBooking, Nesting.Decide("p", Store(Rec("p")), scope).Kind);
        Assert.Equal(Nesting.Kind.UnderBooking, Nesting.Decide("c", Store(Rec("c", parent: "p"), Rec("p")), scope).Kind);
    }

    [Theory]
    [InlineData(null)]                  // no limit, no systemd user session, Windows: nothing holds its tree
    [InlineData("")]
    [InlineData("tman-other.scope")]    // another run's scope is no bound on this one's tree
    [InlineData("tman-pp.scope")]
    public void ARunThatJoinedNoQueue_WithNoScopeOfItsOwn_NestsItsChild(string? scope)
    {
        // 0.28.4 queued the child, which `--no-queue` on the child would have avoided: refusing it protected nothing, and bt-e2e's servers
        // waited behind the room its own reservation held
        var v = Nesting.Decide("p", Store(Rec("p", queue: null)), scope);
        Assert.True(v.Nested);
        Assert.Null(Nesting.Note(v, "p"));
        Assert.True(Nesting.Decide("c", Store(Rec("c", parent: "p", queue: null), Rec("p", queue: null)), scope).Nested);
    }

    [Fact]
    public void AStepOfAnUnqueuedRun_WhoseReservationOnTheSilentPeerCannotBeRead_StillNests()
    {
        // frontend -> e2e (no queue, TMAN_RUN_ID=peer:<hold>) -> a hold in a store that does not answer
        var pause = Nesting.PeerAskAgainAfter;
        Nesting.PeerAskAgainAfter = TimeSpan.Zero;
        try
        {
            var asked = 0;
            RunRecord? Silent(string id) { asked++; Nesting.PeerUnanswered = true; return null; }
            var e2e = Rec("e2e", parent: "peer:abc123", queue: null);
            var v = Nesting.Decide("e2e", Store(e2e), loadPeer: Silent);
            Assert.True(v.Nested);
            Assert.False(v.Bounded);
            Assert.Equal("e2e", v.Parent?.Id);
            Assert.True(asked >= Nesting.PeerAsks);
            // the run that names the silent peer itself has nothing here to nest under, and an answer that the hold is over is an answer
            Assert.Equal(Nesting.Kind.UnknownParent, Nesting.Decide("peer:abc123", Store(), loadPeer: Silent).Kind);
            Nesting.PeerUnanswered = false;
            Assert.Equal(Nesting.Kind.UnknownParent, Nesting.Decide("e2e", Store(e2e), loadPeer: _ => null).Kind);
        }
        finally { Nesting.PeerAskAgainAfter = pause; }
    }

    [Fact]
    public void ARunInAQueueThatBooksNoCoresOrMemory_IsNoParent()
    {
        // it did join a queue, for a slot alone: its child's cores and memory are booked by nobody
        var v = Nesting.Decide("p", Store(Rec("p", queue: "a")));
        Assert.Equal(Nesting.Kind.UnboundedParent, v.Kind);
        Assert.Contains("parent-unbounded", Nesting.Note(v, "p"));
    }

    [Fact]
    public void ANestedParent_IsJudgedByWhatItNestsUnder()
    {
        Assert.Equal(Nesting.Kind.UnderBooking,
            Nesting.Decide("c", Store(Rec("c", parent: "p"), Rec("p", cores: 2))).Kind);
        Assert.Equal(Nesting.Kind.UnknownParent,
            Nesting.Decide("c", Store(Rec("c", parent: "gone"))).Kind);
        Assert.Equal(Nesting.Kind.UnderSlotsHold,
            Nesting.Decide("c", Store(Rec("c", parent: "h"), Rec("h", hold: true))).Kind);
    }

    // ---- a parent on the physical-host peer surface (a Windows runner's CI hold, booked in the WSL surface's tman)

    [Fact]
    public void APeerParentThatBooksCost_Nests_ReadFromThePeerAlone()
    {
        var v = Nesting.Decide("peer:abc123", Store(), loadPeer: Store(Rec("abc123", cores: 4, mem: 8192, hold: true)));
        Assert.Equal(Nesting.Kind.UnderBooking, v.Kind);
        Assert.True(v.OnPeer && v.Nested);
        // the same id here is not the peer's record, and a bare id is never asked of the peer
        Assert.Equal(Nesting.Kind.UnknownParent,
            Nesting.Decide("abc123", Store(), loadPeer: Store(Rec("abc123", cores: 4, hold: true))).Kind);
    }

    [Fact]
    public void APeerParentThatCannotBeAsked_IsUnknown_AndBooksAsItsOwn()
    {
        var noPeer = Nesting.Decide("peer:abc123", Store(Rec("abc123", cores: 4)));
        Assert.Equal(Nesting.Kind.UnknownParent, noPeer.Kind);
        Assert.Contains("peer surface", Nesting.Note(noPeer, "peer:abc123"));
        Assert.Equal(Nesting.Kind.UnknownParent, Nesting.Decide("peer:abc123", Store(), loadPeer: Store()).Kind);
        Assert.Equal(Nesting.Kind.UnknownParent,
            Nesting.Decide("peer:abc123", Store(), loadPeer: Store(Rec("abc123", cores: 4, state: RunState.Exited))).Kind);
    }

    [Theory]
    [InlineData("peer:../../etc/x")]
    [InlineData("peer:")]
    [InlineData("peer:abc/def")]
    public void APeerIdThatIsNotARecordId_IsNeverRead(string id)
    {
        var asked = false;
        var v = Nesting.Decide(id, Store(), loadPeer: _ => { asked = true; return Rec("x", cores: 4); });
        Assert.Equal(Nesting.Kind.UnknownParent, v.Kind);
        Assert.False(asked);
    }

    [Fact]
    public void APeerSlotsOnlyHold_ItsSlotIsThePeersQueue_NotOneHereOfTheSameName()
    {
        var hold = Rec("abc123", hold: true, queue: "agents");
        hold.AdmittedSlots = 1;
        var v = Nesting.Decide("peer:abc123", Store(), loadPeer: Store(hold));
        Assert.Equal(Nesting.Kind.UnderSlotsHold, v.Kind);
        Assert.Equal(1, Nesting.SlotsFor(v, "agents", 1));
        var refused = Nesting.SlotRefusal(v, "agents", 1, null);
        Assert.NotNull(refused);
        // the refusal names the hold and what it holds as the peer's, never as this surface's
        Assert.Contains("run peer:abc123, which holds a slot of 'peer:agents' but none of 'agents'", refused.Message);
    }

    [Fact]
    public void APeersUnbookedRun_IsNeverThisSurfacesScope() =>
        Assert.Equal(Nesting.Kind.UnboundedParent,
            Nesting.Decide("peer:abc123", Store(), "tman-abc123.scope", Store(Rec("abc123"))).Kind);

    [Fact]
    public void AParentAdmittedButNotYetSavedAsRunning_IsAdmitted()
    {
        // the arbiter stamps AdmittedUtc and leaves State Queued; the runner saves Running only after its child has started, so a
        // child that re-enters tman at once reads that shape
        var p = Rec("p", cores: 2, mem: 2048, state: RunState.Queued);
        p.AdmittedUtc = DateTime.UtcNow;
        Assert.Equal(Nesting.Kind.UnderBooking, Nesting.Decide("p", Store(p)).Kind);
        Assert.Equal(Nesting.Kind.ParentNotAdmitted, Nesting.Decide("p", Store(Rec("p", cores: 2, state: RunState.Queued))).Kind);
    }

    [Fact]
    public void AStepUnderAPeerHold_ItsOwnChildWalksToThePeer()
    {
        // step s nested under TMAN_RUN_ID=peer:abc123 keeps that as its ParentId: s's child walks from s across to the peer at that hop
        var v = Nesting.Decide("s", Store(Rec("s", parent: "peer:abc123")), loadPeer: Store(Rec("abc123", cores: 4, mem: 8192, hold: true)));
        Assert.Equal(Nesting.Kind.UnderBooking, v.Kind);
        Assert.True(v.OnPeer);
        Assert.Equal("abc123", v.Parent?.Id);
        // and a peer record naming a peer of the peer is not followed: it leaves both surfaces
        Assert.Equal(Nesting.Kind.UnknownParent,
            Nesting.Decide("peer:abc123", Store(), loadPeer: Store(Rec("abc123", parent: "peer:def456"))).Kind);
    }

    [Theory]
    // cgroup v2: the unified line is the memory hierarchy
    [InlineData("0::/user.slice/user-1000.slice/user@1000.service/app.slice/tman-abc.scope/sub\n", true)]
    // v1 hybrid: the memory line decides, never a named hierarchy anyone can be moved in
    [InlineData("12:memory:/user.slice/tman-abc.scope\n1:name=systemd:/user.slice/tman-abc.scope\n0::/user.slice\n", true)]
    [InlineData("12:memory:/user.slice\n1:name=systemd:/user.slice/tman-abc.scope\n0::/user.slice/tman-abc.scope\n", false)]
    [InlineData("4:cpu,memory:/tman-abc.scope\n", true)]
    [InlineData("0::/\n", false)]
    [InlineData("0::/other.scope\n", false)]
    public void AScopeIsProvenOnlyByTheMemoryHierarchy(string cgroup, bool proven) =>
        Assert.Equal(proven, Nesting.ProvenScope("tman-abc.scope", cgroup) is not null);

    // review of #97 (4): the scope was matched by its last segment alone, so a directory of that name made anywhere this user may
    // write (inside another unit's delegated cgroup, or a leaf's name under some other parent) passed for the parent's scope
    [Theory]
    [InlineData("tman-abc.scope", "0::/user.slice/user-1000.slice/user@1000.service/app.slice/agent.service/tman-abc.scope\n", false)]
    [InlineData("tman-abc.scope", "0::/user.slice/user-1000.slice/user@1000.service/app.slice/tman-abc.scope\n", true)]
    [InlineData("/sys/fs/cgroup/tman/run-0123456789abcdef", "0::/elsewhere/run-0123456789abcdef\n", false)]
    [InlineData("/sys/fs/cgroup/tman/run-0123456789abcdef", "0::/tman/run-0123456789abcdef\n", true)]
    [InlineData("/sys/fs/cgroup/tman/run-0123456789abcdef", "0::/tman/run-0123456789abcdef/sub\n", true)]
    [InlineData("/sys/fs/cgroup/tman/run-0123456789abcdef", "0::/tman/run-0123456789abcdef-other\n", false)]
    public void AScopeIsMatchedByItsWholePath_NeverByItsLastSegment(string scope, string cgroup, bool proven) =>
        Assert.Equal(proven, Nesting.ProvenScope(scope, cgroup) is not null);

    [Fact]
    public void InsideACgroupNamespace_TheScopeCannotBeShown_AndTheNoteSaysSo()
    {
        Assert.Null(Nesting.ProvenScope("tman-abc.scope", "0::/\n", out var why));
        Assert.Contains("cgroup namespace", why);
        Assert.Null(Nesting.ProvenScope("tman-abc.scope", "0::/elsewhere\n", out var none));
        Assert.Null(none);
    }

    [Fact]
    public void AChainLongerThanTheWalk_IsNotKnownComplete_AndASlotWaitIsRefused()
    {
        // twenty runs above, each nested in the next: the walk stops at its bound and says it did, never a short list as if whole
        var chain = Enumerable.Range(0, 20).Select(i => Rec($"r{i}", parent: i < 19 ? $"r{i + 1}" : null)).ToArray();
        chain[19].AdmittedSlots = 1;
        var held = Nesting.HeldAlong("r0", Store(chain), null, out var complete);
        Assert.False(complete);
        Assert.Empty(held);
        var hold = Rec("h", hold: true, queue: "a");
        var v = new Nesting.Verdict(Nesting.Kind.UnderSlotsHold, hold) { HeldComplete = false };
        Assert.Contains("under more than", Nesting.SlotRefusal(v, "b", 1, null)?.Message);
        Assert.True(Nesting.HeldAlong("r15", Store(chain), null, out var whole).Count == 1 && whole);
    }

    [Fact]
    public void TheNotes_SayWhatTheRecordsSay()
    {
        // a hold with no slot books none, and the note does not say it does
        var none = Nesting.Decide("h", Store(Rec("h", hold: true, queue: "agents")));
        Assert.DoesNotContain("books a slot", Nesting.Note(none, "h"));
        var hold = Rec("h", hold: true, queue: "agents");
        hold.AdmittedSlots = 1;
        Assert.Contains("'agents'", Nesting.Note(Nesting.Decide("h", Store(hold)), "h"));
        // a peer parent's queue is the peer's
        var queued = Nesting.Decide("peer:abc123", Store(), loadPeer: Store(Rec("abc123", queue: "default", state: RunState.Queued)));
        Assert.Contains("'peer:default'", Nesting.Note(queued, "peer:abc123"));
    }

    [Fact]
    public void ACycle_EndsAsUnknown() =>
        Assert.Equal(Nesting.Kind.UnknownParent,
            Nesting.Decide("a", Store(Rec("a", parent: "b"), Rec("b", parent: "a"))).Kind);
}

/// <summary>The rule, end to end through GatedRun: what each kind of parent makes a run book.</summary>
[Collection("cwd")]
[Trait("Tier", "long")]
public class NestingRunTests : IDisposable
{
    readonly TempDir _home = new();
    readonly string? _prevHome = Environment.GetEnvironmentVariable("TMAN_HOME");
    readonly string? _prevParent = Environment.GetEnvironmentVariable(Runner.ParentIdEnvVar);
    readonly string? _prevScope = Environment.GetEnvironmentVariable(Confinement.MemScopeEnvVar);
    // restored, never cleared: the suite runs every tman it starts unmeasured (AssumeAnIdleHost), and a cleared value
    // left later tests judging the CI machine's real load
    readonly string? _prevLoad = Environment.GetEnvironmentVariable(Host.LoadEnvVar);
    static readonly NamedQueue Q = new("q", Cores: 4, MemMb: 4096, TimeSpan.FromSeconds(2), 1, 1024);

    public NestingRunTests()
    {
        Environment.SetEnvironmentVariable("TMAN_HOME", _home.Path);
        Environment.SetEnvironmentVariable(Runner.ParentIdEnvVar, null);
        Environment.SetEnvironmentVariable(Confinement.MemScopeEnvVar, null);
        Environment.SetEnvironmentVariable(Host.LoadEnvVar, "off");
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("TMAN_HOME", _prevHome);
        Environment.SetEnvironmentVariable(Runner.ParentIdEnvVar, _prevParent);
        Environment.SetEnvironmentVariable(Confinement.MemScopeEnvVar, _prevScope);
        Environment.SetEnvironmentVariable(Host.LoadEnvVar, _prevLoad);
        _home.Dispose();
    }

    async Task<(int Exit, string Err, RunRecord Mine)> Run(string parentId, Program.QueueJoin? queue = null)
    {
        Environment.SetEnvironmentVariable(Runner.ParentIdEnvVar, parentId);
        var err = new StringWriter();
        var prev = Console.Error;
        Console.SetError(err);
        int exit;
        try
        {
            exit = await Program.GatedRun("true", [], new Caps { QueueTimeout = TimeSpan.FromSeconds(2) }, null, null, replace: false,
                _home.Path, queue: queue ?? new Program.QueueJoin(Q, false)).WaitAsync(TimeSpan.FromSeconds(20));
        }
        finally { Console.SetError(prev); }
        var mine = Store.LoadAll().Single(r => r.Command != "hold" && r.Id != parentId && r.Command != "/bin/sh");
        return (exit, err.ToString(), mine);
    }

    [UnixFact("runs the true binary")]
    public async Task AMadeUpParent_BooksItsOwnAdmission_AndSaysUnknownParent()
    {
        var (exit, err, mine) = await Run("ci-wsl-linux-org");
        Assert.True(exit == 0, err);
        Assert.Contains("unknown-parent", err);
        Assert.Equal("q", mine.Queue);
        Assert.NotNull(mine.AdmittedUtc);
        Assert.Null(mine.ParentId);
    }

    [UnixFact("runs the true binary")]
    public async Task ALiveBookingParent_StillNests_AndBooksNothing()
    {
        LiveParent.Save("parent00000001", cores: 2, memMb: 2048, queue: "q");
        var (exit, err, mine) = await Run("parent00000001");
        Assert.True(exit == 0, err);
        Assert.Equal("parent00000001", mine.ParentId);
        Assert.Null(mine.Queue);
        Assert.Null(mine.AdmittedUtc);
    }

    [UnixFact("runs the true binary")]
    public async Task ASlotsOnlyHold_ItsWorkBooksItsOwnCoresAndMemory_ButNotTheHoldsSlot()
    {
        var agents = new NamedQueue("agents", Cores: 4, MemMb: 4096, TimeSpan.FromSeconds(2), 1, 1024) { Slots = 1 };
        LiveParent.Save("hold0000000001", cores: 0, memMb: 0, hold: true, queue: "agents", slots: 1);
        var (exit, err, mine) = await Run("hold0000000001", new Program.QueueJoin(agents, false, Slots: 1));
        Assert.True(exit == 0, err);   // with the hold's one slot booked, a run that also asked for it would wait out its timeout
        Assert.Equal("agents", mine.Queue);
        Assert.True(mine.AdmittedCores > 0 || mine.AdmittedMemMb > 0, "the hold's work books its own cost");
        Assert.Null(mine.AdmittedSlots);
        Assert.Null(mine.ParentId);
        Assert.Equal("hold0000000001", mine.OuterId);
    }

    [UnixFact("runs the true binary")]
    public async Task ASlotsOnlyHoldsWork_ThatNeedsAnotherQueuesSlot_IsRefusedAtOnce()
    {
        var pg = new NamedQueue("pg", Cores: 4, MemMb: 4096, TimeSpan.FromSeconds(2), 1, 1024) { Slots = 1 };
        LiveParent.Save("hold0000000002", cores: 0, memMb: 0, hold: true, queue: "agents", slots: 1);
        Environment.SetEnvironmentVariable(Runner.ParentIdEnvVar, "hold0000000002");
        var e = await Assert.ThrowsAsync<KnownError>(() => Program.GatedRun("true", [], new Caps { QueueTimeout = TimeSpan.FromSeconds(2) },
            null, null, replace: false, _home.Path, queue: new Program.QueueJoin(pg, false, Slots: 1)).WaitAsync(TimeSpan.FromSeconds(20)));
        Assert.Equal(Runner.ExitRefused, e.ExitCode);
        Assert.Contains("nested-needs-slot", e.Message);
        Assert.DoesNotContain(Store.LoadAll(), r => r.Queue == "pg");
    }

    void PeerConfig(string peerStore) => _home.WriteFile("tman.kdl", $$"""
        physical-host "box" {
            cores 64
            mem "64g"
            peer "{{peerStore.Replace("\\", "/")}}"
        }
        """);

    [UnixFact("runs the true binary")]
    public async Task AWindowsStepUnderItsJobsHoldOnThePeerSurface_Nests()
    {
        using var peer = new TempDir();
        PeerConfig(peer.Path);
        var me = ProcUtil.OwnStart();
        var hold = new RunRecord
        {
            Id = "0123456789abcdef", Command = "hold", Args = [], State = RunState.Running, Queue = "default", Hold = true,
            AdmittedUtc = DateTime.UtcNow, AdmittedCores = 4, AdmittedMemMb = 8192,
            QueuedUtc = DateTime.UtcNow, StartedUtc = DateTime.UtcNow, HeartbeatUtc = DateTime.UtcNow, Cwd = "/tmp",
            Pid = 1, ChildStartUtc = me.Utc, ChildStartTicks = me.Ticks, RunnerPid = 1, RunnerStartUtc = me.Utc, RunnerStartTicks = me.Ticks,
        };
        Directory.CreateDirectory(Path.Combine(peer.Path, "runs"));
        File.WriteAllText(Path.Combine(peer.Path, "runs", hold.Id + ".json"),
            System.Text.Json.JsonSerializer.Serialize(hold, RunRecordJsonContext.Default.RunRecord));

        var (exit, err, mine) = await Run("peer:0123456789abcdef");
        Assert.True(exit == 0, err);
        Assert.Equal("peer:0123456789abcdef", mine.ParentId);
        Assert.Null(mine.Queue);
        Assert.Null(mine.AdmittedUtc);
    }

    [UnixFact("runs the true binary")]
    public async Task APeerParentThatCannotBeRead_BooksAsItsOwn_AndSaysSo()
    {
        PeerConfig(Path.Combine(_home.Path, "no-such-peer"));
        var (exit, err, mine) = await Run("peer:0123456789abcdef");
        Assert.True(exit == 0, err);
        Assert.Contains("unknown-parent", err);
        Assert.Contains("peer surface", err);
        Assert.Equal("q", mine.Queue);
        Assert.Contains("asked 3 times", err);
        Assert.Contains("asked 3 times", mine.NotNested);   // and where a run in a hidden window can still be asked
        Assert.Null(mine.ParentId);
    }

    void PeerRecord(string peerStore, string id, int schema, RunState state)
    {
        var me = ProcUtil.OwnStart();
        var hold = new RunRecord
        {
            Id = id, Command = "hold", Args = [], State = state, Queue = "default", Hold = true, Schema = schema,
            AdmittedUtc = state == RunState.Queued ? null : DateTime.UtcNow, AdmittedCores = 4, AdmittedMemMb = 8192,
            QueuedUtc = DateTime.UtcNow, StartedUtc = DateTime.UtcNow, HeartbeatUtc = DateTime.UtcNow, Cwd = "/tmp",
            Pid = 1, ChildStartUtc = me.Utc, ChildStartTicks = me.Ticks, RunnerPid = 1, RunnerStartUtc = me.Utc, RunnerStartTicks = me.Ticks,
        };
        Directory.CreateDirectory(Path.Combine(peerStore, "runs"));
        File.WriteAllText(Path.Combine(peerStore, "runs", id + ".json"),
            System.Text.Json.JsonSerializer.Serialize(hold, RunRecordJsonContext.Default.RunRecord));
    }

    [UnixFact("runs the true binary")]
    public async Task APeerRecordOfAnotherSchema_BooksAsItsOwn_AndTheNoteSaysWhy()
    {
        using var peer = new TempDir();
        PeerConfig(peer.Path);
        PeerRecord(peer.Path, "0123456789abcdef", schema: 99, RunState.Running);
        var (exit, err, mine) = await Run("peer:0123456789abcdef");
        Assert.True(exit == 0, err);
        Assert.Contains("unknown-parent", err);
        Assert.Contains("schema 99", err);
        Assert.Equal("q", mine.Queue);
    }

    [UnixFact("runs the true binary")]
    public async Task APeerHoldWaitingJointly_IsReadAsAQueuedParent()
    {
        // a joint waiter is saved as JointWaitingSchema while it waits: a parent not admitted yet, not an unreadable record
        using var peer = new TempDir();
        PeerConfig(peer.Path);
        PeerRecord(peer.Path, "0123456789abcdee", schema: RunRecord.JointWaitingSchema, RunState.Queued);
        var (exit, err, mine) = await Run("peer:0123456789abcdee");
        Assert.True(exit == 0, err);
        Assert.Contains("parent-not-admitted", err);
        Assert.Equal("q", mine.Queue);
    }

    [Fact]
    public async Task AParentWhoseRecordIsSavedJustAfterItsChildStarts_IsWaitedFor()
    {
        // an unqueued parent saves its record only once its child is running, and a child that re-enters tman at once looked
        // first: CI's nested-container run booked as its own beside a live parent
        var id = RunRecord.NewId();
        var saved = Task.Run(async () => { await Task.Delay(200); LiveParent.Save(id); });
        var found = await Task.Run(() => Nesting.LoadLive(id, TimeSpan.FromSeconds(30))).WaitAsync(TimeSpan.FromSeconds(20));
        await saved;
        Assert.Equal(id, found?.Id);
    }

    [Fact]
    public async Task AnIdThisStoreNeverIssued_IsNotWaitedFor()
    {
        // a made-up or foreign id has no run of this store about to save it: it costs nothing, however long the wait allowed
        var foreign = "0123456789" + (Store.Tag[0] == '0' ? '1' : '0') + Store.Tag[1..];
        Assert.False(Store.Issued(foreign));
        var found = await Task.Run(() => Nesting.LoadLive(foreign, TimeSpan.FromMinutes(5))).WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Null(found);
    }

    [UnixFact("runs the true binary")]
    public async Task AQueuedParent_ItsChildBooksAsItsOwn()
    {
        // in another queue: a waiter ahead of it in its own would make it wait its turn, which is the queue's rule, not this one
        LiveParent.Save("parent00000002", queue: "elsewhere", state: RunState.Queued);
        var (exit, err, mine) = await Run("parent00000002");
        Assert.True(exit == 0, err);
        Assert.Contains("parent-not-admitted", err);
        Assert.Equal("q", mine.Queue);
        Assert.Null(mine.ParentId);
    }

    // queues with one slot each, for the slot tests: what a parent holds is counted from the records, as admission counts it
    void SlotQueues() => _home.WriteFile("tman.kdl", """
        queue "q" { cores 4; mem "4g" }
        queue "alpha" { slots 1 }
        queue "beta" { slots 1 }
        """);

    static NamedQueue Alpha => new("alpha", Cores: 4, MemMb: 4096, TimeSpan.FromSeconds(2), 1, 1024) { Slots = 1 };

    [UnixFact("runs the true binary")]
    public async Task AParentAdmittedButNotYetSavedAsRunning_ItsChildNests()
    {
        // Arbiter admits by stamping AdmittedUtc; the record says Running only once the runner has started the child and saved
        var p = LiveParent.Save("parent00000003", queue: "q", state: RunState.Queued);
        p.AdmittedUtc = DateTime.UtcNow;
        p.AdmittedCores = 2;
        p.AdmittedMemMb = 2048;
        Store.Save(p);
        var (exit, err, mine) = await Run("parent00000003");
        Assert.True(exit == 0, err);
        Assert.DoesNotContain("parent-not-admitted", err);
        Assert.Equal("parent00000003", mine.ParentId);
        Assert.Null(mine.Queue);
    }

    [UnixFact("runs the true binary")]
    public async Task ASlotsOnlyHoldsWork_BooksNoSlotTheHoldHolds_InAnAlsoQueueEither()
    {
        // the hold keeps alpha and beta (one slot each); its work asks for both: waiting on either is waiting on its own hold
        SlotQueues();
        var hold = LiveParent.Save("hold0000000003", cores: 0, memMb: 0, hold: true, queue: "alpha", slots: 1);
        hold.AlsoQueues = [new AlsoQueue { Name = "beta" }];
        Store.Save(hold);
        var (exit, err, mine) = await Run("hold0000000003", new Program.QueueJoin(Alpha, false, Slots: 1, Also: [new AlsoQueue { Name = "beta" }]));
        Assert.True(exit == 0, err);
        Assert.Null(mine.AdmittedSlots);
        Assert.True(mine.AlsoQueues is null or { Count: 0 }, "the work booked a slot of beta, which its hold holds");
        Assert.Equal("hold0000000003", mine.OuterId);
    }

    [UnixFact("runs the true binary")]
    public async Task AnUnbookedParentsChild_BooksNoSlotTheParentHolds()
    {
        // a run admitted in a slots-only queue books 0 cores and 0 memory and one slot: its child books as its own, never that slot
        SlotQueues();
        LiveParent.Save("parent00000004", cores: 0, memMb: 0, queue: "alpha", slots: 1);
        var (exit, err, mine) = await Run("parent00000004", new Program.QueueJoin(Alpha, false, Slots: 1));
        Assert.True(exit == 0, err);
        Assert.Contains("parent-unbounded", err);
        Assert.Null(mine.AdmittedSlots);
    }

    [UnixFact("runs the true binary")]
    public async Task ANestedRunUnderAHoldsWork_IsRefusedASlotTheHoldLacks()
    {
        // h1 keeps alpha, h2 keeps beta; w1 is h1's work (its own cores, no slot). w1's nested run asking for beta would wait while h1
        // keeps alpha, and h2's side the other way round: the slot check follows w1 to the hold it is the work of
        SlotQueues();
        LiveParent.Save("hold0000000004", cores: 0, memMb: 0, hold: true, queue: "alpha", slots: 1);
        LiveParent.Save("hold0000000005", cores: 0, memMb: 0, hold: true, queue: "beta", slots: 1);
        var work = LiveParent.Save("work0000000001", cores: 1, memMb: 256, queue: "q");
        work.OuterId = "hold0000000004";
        Store.Save(work);
        Environment.SetEnvironmentVariable(Runner.ParentIdEnvVar, "work0000000001");
        var e = await Assert.ThrowsAsync<KnownError>(() => Program.GatedRun("true", [], new Caps { QueueTimeout = TimeSpan.FromSeconds(2) },
            null, null, replace: false, _home.Path, queue: new Program.QueueJoin(Q, false, Also: [new AlsoQueue { Name = "beta" }]))
            .WaitAsync(TimeSpan.FromSeconds(20)));
        Assert.Equal(Runner.ExitRefused, e.ExitCode);
        Assert.Contains("which holds a slot of 'alpha' but none of 'beta'", e.Message);
    }

    [UnixFact("runs the true binary")]
    public async Task AMemoryScopeNamedOnlyInTheEnvironment_IsNotTheParentsScope()
    {
        // TMAN_MEM_SCOPE is a string anyone can set: this process is not in tman-<id>.scope, so the run is that parent's work, which joined
        // no queue, and not one its scope holds: the name goes, or the run's own limit-mem would be left to a scope it is not in
        LiveParent.Save("parent00000005", cores: 0, memMb: 0, queue: null);
        Environment.SetEnvironmentVariable(Confinement.MemScopeEnvVar, "tman-parent00000005.scope");
        var (exit, err, mine) = await Run("parent00000005");
        Assert.True(exit == 0, err);
        Assert.Equal("parent00000005", mine.ParentId);
        Assert.Null(mine.Queue);
        Assert.Null(Environment.GetEnvironmentVariable(Confinement.MemScopeEnvVar));
    }

    [UnixFact("runs the true binary")]
    public async Task AStepInsideARunThatChoseNoQueue_WaitsForNothing_ThoughTheQueueIsFull()
    {
        // bt-e2e on Windows (2026-12-22): the run joins no queue, since its room is a hold on the other surface, and that room is what fills
        // the queue its frontend then waited in
        LiveParent.Save("fills000000001", cores: 4, memMb: 4096, queue: "q");
        LiveParent.Save("e2erun00000001", cores: 0, memMb: 0, queue: null);
        var (exit, err, mine) = await Run("e2erun00000001");
        Assert.True(exit == 0, $"exit {exit}: {err}");
        Assert.Equal("e2erun00000001", mine.ParentId);
        Assert.Null(mine.Queue);
        // and one inside that step the same
        LiveParent.Save("step0000000009", cores: 0, memMb: 0, queue: null, parentId: "e2erun00000001");
        Store.Remove(mine.Id);
        (exit, err, mine) = await Run("step0000000009");
        Assert.True(exit == 0, $"exit {exit}: {err}");
        Assert.Null(mine.Queue);
    }

    [UnixFact("runs the true binary")]
    public async Task APeerThatAnswersLate_IsAskedAgain_AndTheStepNests()
    {
        // the store is not there at the first look (a distro waking, a share that failed) and is a second later
        using var where = new TempDir();
        var peer = Path.Combine(where.Path, "late");
        PeerConfig(peer);
        var late = Task.Run(async () => { await Task.Delay(400); PeerRecord(peer, "0123456789abcdea", RunRecord.CurrentSchema, RunState.Running); });
        var (exit, err, mine) = await Run("peer:0123456789abcdea");
        await late;
        Assert.True(exit == 0, err);
        Assert.Equal("peer:0123456789abcdea", mine.ParentId);
        Assert.Null(mine.Queue);
    }

    [UnixFact("runs the true binary")]
    public async Task TwoLevelsUnderAPeerHold_TheInnerRunNestsToo()
    {
        // a Windows step nested under its job's WSL hold, and a run the step starts: both are the job's work, paid by the hold
        using var peer = new TempDir();
        PeerConfig(peer.Path);
        PeerRecord(peer.Path, "0123456789abcde0", schema: RunRecord.CurrentSchema, RunState.Running);
        LiveParent.Save("step0000000001", cores: 0, memMb: 0, queue: null, parentId: "peer:0123456789abcde0");
        var (exit, err, mine) = await Run("step0000000001");
        Assert.True(exit == 0, err);
        Assert.DoesNotContain("unknown-parent", err);
        Assert.Equal("step0000000001", mine.ParentId);
        Assert.Null(mine.Queue);
    }

    static SortedDictionary<string, string> WorkLabels() => new() { ["task"] = "T1", ["run"] = "R1", ["step"] = "test" };

    [UnixFact("runs the true binary")]
    public async Task ARunNamingASlotsOnlyHold_WhoseLabelsMatchItToo_BooksItsOwn()
    {
        // what an agent or a CI hook does once it exports its hold's id: TMAN_RUN_ID and the labels both name the hold
        var agents = new NamedQueue("agents", Cores: 4, MemMb: 4096, TimeSpan.FromSeconds(2), 1, 1024) { Slots = 1 };
        var hold = LiveParent.Save("hold0000000006", cores: 0, memMb: 0, hold: true, queue: "agents", slots: 1);
        hold.Labels = WorkLabels();
        Store.Save(hold);
        Environment.SetEnvironmentVariable(Runner.ParentIdEnvVar, "hold0000000006");
        var exit = await Program.GatedRun("true", [], new Caps { QueueTimeout = TimeSpan.FromSeconds(2) }, null, null, replace: false,
            _home.Path, queue: new Program.QueueJoin(agents, false, Slots: 1), labels: WorkLabels()).WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(0, exit);
        var mine = Store.LoadAll().Single(r => r.Id != "hold0000000006");
        Assert.Null(mine.ParentId);
        Assert.Equal("hold0000000006", mine.OuterId);
        Assert.True(mine.AdmittedCores > 0 || mine.AdmittedMemMb > 0, "the run booked nothing under a hold that pays for nothing");
    }

    [UnixFact("runs the true binary")]
    public async Task ARunNamingASlotsOnlyHold_WhoseLabelsMatchAnotherHold_IsStillRefusedASlotItsHoldLacks()
    {
        // h1 (slots only) keeps alpha; the labels match h2, which books cores: the run is h1's, and may not wait for beta while h1 keeps alpha
        SlotQueues();
        LiveParent.Save("hold0000000007", cores: 0, memMb: 0, hold: true, queue: "alpha", slots: 1);
        var other = LiveParent.Save("hold0000000008", cores: 2, memMb: 1024, hold: true, queue: "q");
        other.Labels = WorkLabels();
        Store.Save(other);
        LiveParent.Save("hold0000000009", cores: 0, memMb: 0, hold: true, queue: "beta", slots: 1);
        Environment.SetEnvironmentVariable(Runner.ParentIdEnvVar, "hold0000000007");
        var e = await Assert.ThrowsAsync<KnownError>(() => Program.GatedRun("true", [], new Caps { QueueTimeout = TimeSpan.FromSeconds(2) },
            null, null, replace: false, _home.Path, queue: new Program.QueueJoin(Q, false, Also: [new AlsoQueue { Name = "beta" }]),
            labels: WorkLabels()).WaitAsync(TimeSpan.FromSeconds(20)));
        Assert.Equal(Runner.ExitRefused, e.ExitCode);
        Assert.Contains("nested-needs-slot", e.Message);
    }

    [Fact]
    public async Task AParentThatSaysItIsStarting_IsWaitedForPastTheShortWait()
    {
        // an unqueued parent marks its start before its record exists; a thread-pool stall can hold the save past the short wait
        var id = RunRecord.NewId();
        Directory.CreateDirectory(Path.Combine(_home.Path, "runs"));
        File.WriteAllText(Path.Combine(_home.Path, "runs", id + ".starting"), "");
        var saved = Task.Run(async () => { await Task.Delay(1500); LiveParent.Save(id); });
        var found = await Task.Run(() => Nesting.LoadLive(id, TimeSpan.FromMilliseconds(200))).WaitAsync(TimeSpan.FromSeconds(20));
        await saved;
        Assert.Equal(id, found?.Id);
    }

    [Fact]
    public async Task AParentThatNeverSavesAfterSayingItStarts_StopsTheRunAsAnInfrastructureFault()
    {
        var id = RunRecord.NewId();
        Directory.CreateDirectory(Path.Combine(_home.Path, "runs"));
        File.WriteAllText(Path.Combine(_home.Path, "runs", id + ".starting"), "");
        var e = await Assert.ThrowsAsync<KnownError>(() => Task.Run(() => Nesting.LoadLive(id, TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(500)))
            .WaitAsync(TimeSpan.FromSeconds(20)));
        Assert.Equal(Runner.ExitStoppedByTman, e.ExitCode);
        Assert.Contains("parent-unsaved", e.Message);
    }

    [UnixFact("runs the true binary")]
    public async Task AMemoryScopeWithNoParentNamed_IsDroppedForARunOfItsOwn()
    {
        // Confinement drops limit-mem, the run-ceiling's included, for a run it thinks is inside a scope: an unnested run is not
        Environment.SetEnvironmentVariable(Confinement.MemScopeEnvVar, "tman-0123456789abcdef.scope");
        Environment.SetEnvironmentVariable(Runner.ParentIdEnvVar, null);
        var exit = await Program.GatedRun("true", [], new Caps { QueueTimeout = TimeSpan.FromSeconds(2) }, null, null, replace: false,
            _home.Path, queue: new Program.QueueJoin(Q, false)).WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(0, exit);
        Assert.Null(Environment.GetEnvironmentVariable(Confinement.MemScopeEnvVar));
    }

    /// <summary>A pid no process holds any more: a child started and reaped.</summary>
    static (int Pid, DateTime Utc, long? Ticks) GonePid()
    {
        // a process that lives until its start is read, then is ended: `true` could exit before StartStamp, which then threw
        using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("sleep", "30") { UseShellExecute = false })!;
        var start = ProcUtil.StartStamp(p);
        p.Kill();
        p.WaitForExit();
        return (p.Id, start.Utc, start.Ticks);
    }

    static string MarkPath(string home, string id) => Path.Combine(home, "runs", id + ".starting");

    static void WriteMark(string home, string id, int pid, DateTime startUtc, long? ticks, string? parent = null)
    {
        Directory.CreateDirectory(Path.Combine(home, "runs"));
        File.WriteAllText(MarkPath(home, id), $"pid={pid}\nstart={startUtc.Ticks}\nticks={ticks}\nparent={parent}\nouter=\n");
    }

    // review of #97 (4): a runner that died between its mark and its save left the mark for good, and every child naming its id
    // waited out ParentStartDeadline and stopped as parent-unsaved: the mark names its runner now, and a dead one starts nothing
    [UnixFact("starts and reaps the true binary")]
    public async Task AMarkWhoseRunnerDied_IsNoStartUnderWay_AndTheChildIsNotStopped()
    {
        var id = RunRecord.NewId();
        var (pid, utc, ticks) = GonePid();
        WriteMark(_home.Path, id, pid, utc, ticks);
        var found = await Task.Run(() => Nesting.LoadLive(id, TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(1500)))
            .WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Null(found);
    }

    [Fact]
    public async Task AnUnnamedMarkOlderThanAStartTakes_IsALeftover_AndTheChildIsNotStopped()
    {
        // an older tman's mark names no runner: past the life of a start it is a leftover, not a parent still starting
        var id = RunRecord.NewId();
        Directory.CreateDirectory(Path.Combine(_home.Path, "runs"));
        File.WriteAllText(MarkPath(_home.Path, id), "");
        File.SetLastWriteTimeUtc(MarkPath(_home.Path, id), DateTime.UtcNow - TimeSpan.FromMinutes(10));
        var found = await Task.Run(() => Nesting.LoadLive(id, TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(1500)))
            .WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Null(found);
    }

    [UnixFact("starts and reaps the true binary")]
    public void TheSweep_RemovesAMarkWhoseRunnerDied_AndKeepsOneWhoseRunnerLives()
    {
        var dead = RunRecord.NewId();
        var (pid, utc, ticks) = GonePid();
        WriteMark(_home.Path, dead, pid, utc, ticks);
        var live = RunRecord.NewId();
        var me = ProcUtil.OwnStart();
        WriteMark(_home.Path, live, Environment.ProcessId, me.Utc, me.Ticks);
        Reaper.Sweep(TimeSpan.FromDays(1), quiet: true);
        Assert.False(File.Exists(MarkPath(_home.Path, dead)));
        Assert.True(File.Exists(MarkPath(_home.Path, live)));
    }

    // review of #97 (4): a run decided it nests, then its hold was released before the run's record was saved, and it ran with
    // nothing paying for it. The run marks itself and looks again; a release under way stops it
    [UnixFact("runs the true binary")]
    public async Task ARunAboutToNestUnderAHoldBeingReleased_StopsAsAnInfrastructureFault()
    {
        LiveParent.Save("hold00000000a1", cores: 2, memMb: 2048, hold: true, queue: "q");
        Store.MarkReleasing("hold00000000a1");
        var e = await Assert.ThrowsAsync<KnownError>(() => Run("hold00000000a1"));
        Assert.Equal(Runner.ExitStoppedByTman, e.ExitCode);
        Assert.Contains("parent-released", e.Message);
        Assert.Empty(Directory.GetFiles(Path.Combine(_home.Path, "runs"), "*.starting"));
    }

    // review of #97 (4): the slot walk paid ParentSaveWait for every ancestor that had ended and been compacted (an issued id
    // with no record): the short waits of one walk now end together
    [Fact]
    public async Task TheSlotWalk_PaysTheShortWaitOnce_NotOncePerEndedAncestor()
    {
        string Gone() => RunRecord.NewId();
        var top = LiveParent.Save(RunRecord.NewId(), hold: true, queue: "q");
        top.ParentId = Gone(); top.OuterId = Gone(); Store.Save(top);
        var mid = LiveParent.Save(RunRecord.NewId(), parentId: top.Id);
        mid.OuterId = Gone(); Store.Save(mid);
        var low = LiveParent.Save(RunRecord.NewId(), parentId: mid.Id);
        low.OuterId = Gone(); Store.Save(low);
        var took = System.Diagnostics.Stopwatch.StartNew();
        await Task.Run(() => Nesting.HeldAlong(low.Id, Nesting.LoadLive, null, out _)).WaitAsync(TimeSpan.FromSeconds(60));
        // four ended ancestors at ParentSaveWait (2 s) each took 8 s; one shared wait takes 2 s
        Assert.True(took.Elapsed < TimeSpan.FromSeconds(5), $"took {took.Elapsed}");
    }

    void PeerHold(string peerStore, string id)
    {
        var me = ProcUtil.OwnStart();
        var hold = new RunRecord
        {
            Id = id, Command = "hold", Args = [], State = RunState.Running, Queue = "default", Hold = true,
            AdmittedUtc = DateTime.UtcNow, AdmittedCores = 4, AdmittedMemMb = 8192,
            QueuedUtc = DateTime.UtcNow, StartedUtc = DateTime.UtcNow, HeartbeatUtc = DateTime.UtcNow, Cwd = "/tmp",
            Pid = 1, ChildStartUtc = me.Utc, ChildStartTicks = me.Ticks, RunnerPid = 1, RunnerStartUtc = me.Utc, RunnerStartTicks = me.Ticks,
        };
        Directory.CreateDirectory(Path.Combine(peerStore, "runs"));
        File.WriteAllText(Path.Combine(peerStore, "runs", id + ".json"),
            System.Text.Json.JsonSerializer.Serialize(hold, RunRecordJsonContext.Default.RunRecord));
    }

    // review of #97 (5): a run under `peer:<hold>` never looked at the hold again after its mark, so it raced the peer's release
    [UnixFact("runs the true binary")]
    public async Task ARunUnderAPeerHoldBeingReleased_StopsAsAnInfrastructureFault()
    {
        using var peer = new TempDir();
        PeerConfig(peer.Path);
        PeerHold(peer.Path, "0123456789abcdef");
        File.WriteAllText(Path.Combine(peer.Path, "runs", "0123456789abcdef.0a1b2c.releasing"), "");
        var e = await Assert.ThrowsAsync<KnownError>(() => Run("peer:0123456789abcdef"));
        Assert.Equal(Runner.ExitStoppedByTman, e.ExitCode);
        Assert.Contains("parent-released", e.Message);
    }

    // review of #97 (5): a release killed mid-scan left its mark, and every run under the live hold stopped for the hold's life
    [UnixFact("runs the true binary")]
    public async Task AReleaseMarkWhoseReleaserDied_StopsNoRun_AndTheSweepRemovesIt()
    {
        LiveParent.Save("00000000000000a2", cores: 2, memMb: 2048, hold: true, queue: "q");
        var (pid, utc, ticks) = GonePid();
        var mark = Path.Combine(_home.Path, "runs", "00000000000000a2.0a1b2c.releasing");
        File.WriteAllText(mark, $"pid={pid}\nstart={utc.Ticks}\nticks={ticks}\n");
        var (exit, err, mine) = await Run("00000000000000a2");
        Assert.True(exit == 0, err);
        Assert.Equal("00000000000000a2", mine.ParentId);
        Reaper.Sweep(TimeSpan.FromDays(1), quiet: true);
        Assert.False(File.Exists(mark));
    }

    // review of #97 (5): a mark naming this process's pid was taken as live without its start, though a runner that died may
    // have left that pid to this process
    [Fact]
    public async Task AMarkNamingThisPidWithAnotherStart_IsNoStartUnderWay()
    {
        var id = RunRecord.NewId();
        var me = ProcUtil.OwnStart();
        WriteMark(_home.Path, id, Environment.ProcessId, me.Utc - TimeSpan.FromHours(1), me.Ticks is { } t ? t - 1000 : null);
        var found = await Task.Run(() => Nesting.LoadLive(id, TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(1500)))
            .WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Null(found);
    }

    // review of #97 (5): a mark that could not be written was ignored, and a run nested under a hold whose release could not see it
    [Fact]
    public void AStartingMarkThatCannotBeWritten_RefusesTheRun()
    {
        var id = RunRecord.NewId();
        Directory.CreateDirectory(MarkPath(_home.Path, id));
        // by reflection, so the same test compiles against the code before the fix, whose MarkStarting had no way to refuse
        var mark = typeof(Store).GetMethod(nameof(Store.MarkStarting), System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        object?[] args = mark.GetParameters().Length == 4 ? [id, "00000000000000a3", null, true] : [id, "00000000000000a3", null];
        var e = Assert.Throws<System.Reflection.TargetInvocationException>(() => mark.Invoke(null, args));
        Assert.IsType<KnownError>(e.InnerException);
    }

    // review of #97 (5): the runner rewrote its mark in place, truncate then write, and a release scanning in between read a mark
    // naming no parent. Written whole, a reader always finds the parent
    [Fact]
    public async Task AStartingMarkRewritten_IsNeverReadWithoutItsParent()
    {
        var id = RunRecord.NewId();
        Directory.CreateDirectory(Path.Combine(_home.Path, "runs"));
        Store.MarkStarting(id, "00000000000000a4");
        using var stop = new CancellationTokenSource();
        var writer = Task.Run(() => { while (!stop.IsCancellationRequested) Store.MarkStarting(id, "00000000000000a4"); });
        var missed = 0;
        for (var i = 0; i < 3000; i++)
            if (!Store.StartingUnder("00000000000000a4").Contains(id)) missed++;
        stop.Cancel();
        await writer.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(0, missed);
    }

    // review of #97 (6): every release wrote one name, `runs/<hold>.releasing`. The sweep reads a mark, finds its releaser dead,
    // then deletes it: a release that renamed its own mark over that one in between lost it, and a run about to nest saw no
    // release and ran unbooked under a hold being released. Played here step by step, as the sweep and the release interleave
    [UnixFact("runs the sleep binary")]
    public void AReleaseMarkIsNeverWrittenOverAnother_SoASweepDeletesOnlyTheDeadOne()
    {
        const string hold = "00000000000000a5";
        var runs = Path.Combine(_home.Path, "runs");
        Directory.CreateDirectory(runs);
        // release 1 marks the hold, and is killed mid-scan: its mark names a process that is gone
        Store.MarkReleasing(hold);
        var (pid, utc, ticks) = GonePid();
        var dead = Directory.GetFiles(runs, hold + "*releasing");
        foreach (var path in dead) File.WriteAllText(path, $"pid={pid}\nstart={utc.Ticks}\nticks={ticks}\n");
        Assert.False(Store.IsReleasing(hold));
        // the sweep has read those marks and found their releaser dead; release 2 marks the hold before the sweep deletes
        Store.MarkReleasing(hold);
        foreach (var path in dead) File.Delete(path);
        Assert.True(Store.IsReleasing(hold));
        Store.SweepReleasingMarks();
        Assert.True(Store.IsReleasing(hold));
    }

    // review of #97 (6): `required: true` is what refuses a nested run whose starting mark cannot be written; dropped, the mark
    // fails silently, the release of its hold cannot see it, and only the record's save fails later, after the command started
    [UnixFact("unix file modes")]
    public async Task ANestedRunWhoseStartingMarkCannotBeWritten_IsRefusedBeforeItStarts()
    {
        LiveParent.Save("00000000000000a6", cores: 2, memMb: 2048, hold: true, queue: "q");
        var runs = Path.Combine(_home.Path, "runs");
        File.SetUnixFileMode(runs, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            // a test user who can write it anyway (root) would pass without reaching the refusal
            Assert.Throws<UnauthorizedAccessException>(() => File.WriteAllText(Path.Combine(runs, "probe"), ""));
            Environment.SetEnvironmentVariable(Runner.ParentIdEnvVar, "00000000000000a6");
            var err = new StringWriter();
            var prev = Console.Error;
            Console.SetError(err);
            string said;
            try
            {
                var exit = await Program.GatedRun("true", [], new Caps { QueueTimeout = TimeSpan.FromSeconds(2) }, null, null, replace: false,
                    _home.Path, queue: new Program.QueueJoin(Q, false)).WaitAsync(TimeSpan.FromSeconds(20));
                said = $"exit {exit}: {err}";
            }
            catch (KnownError e) { said = e.Message; }
            finally { Console.SetError(prev); }
            Assert.Contains("cannot write its run store", said);
            // the refusal named is the starting mark's, so the mark, not the record's later save, is what refused the run
            Assert.Contains(".starting", said);
        }
        finally { File.SetUnixFileMode(runs, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
    }

    // review of #97 (6): the runner rewrote its mark with File.Move, which Windows refuses while anyone has the mark open, and a
    // sweep or a run looking at its parent reads it; the rewrite is a POSIX rename now, as a record's save is
    [WindowsFact("the refusal is Windows's")]
    public void AStartingMarkRewrittenWhileItIsBeingRead_IsReplaced()
    {
        var id = RunRecord.NewId();
        Directory.CreateDirectory(Path.Combine(_home.Path, "runs"));
        Store.MarkStarting(id, "00000000000000a7");
        using (Store.OpenForRead(MarkPath(_home.Path, id)))
            Store.MarkStarting(id, "00000000000000a8");
        Assert.Equal("00000000000000a8", Store.ReadStarting(id)?.ParentId);
    }
}
