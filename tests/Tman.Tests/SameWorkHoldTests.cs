using Tman;
using Xunit;

namespace Tman.Tests;

/// <summary>
/// A supervisor that books a step with a hold and then runs the step's command, whose own `tman run` does not carry
/// the hold's run id, used to book the same work twice: the run queued behind memory its own hold took, and neither
/// could move. A run whose task, step and run labels all equal an admitted hold's in the same queue is that hold's
/// work and books nothing more; anything short of that books for itself.
/// </summary>
[Collection("cwd")]
public class SameWorkHoldTests : IDisposable
{
    readonly TempDir _home = new();
    readonly string _scope;
    readonly string? _prevHome = Environment.GetEnvironmentVariable("TMAN_HOME");
    readonly string? _prevParent = Environment.GetEnvironmentVariable(Runner.ParentIdEnvVar);

    public SameWorkHoldTests()
    {
        Environment.SetEnvironmentVariable("TMAN_HOME", _home.Path);
        Environment.SetEnvironmentVariable(Runner.ParentIdEnvVar, null);
        _scope = TempDir.RealPath(_home.Mkdir("proj"));
    }

    public void Dispose()
    {
        // no KillRun here: the hold records carry this process's own pid, so a kill would take the test host with it
        Environment.SetEnvironmentVariable("TMAN_HOME", _prevHome);
        Environment.SetEnvironmentVariable(Runner.ParentIdEnvVar, _prevParent);
        _home.Dispose();
    }

    // The whole queue: a run that books for itself has to wait behind the hold.
    // The queue's own timeout ends that wait: the caps' QueueTimeout is only for the name lock and the per-directory slot.
    static readonly NamedQueue Whole = new("q", Cores: 4, MemMb: 4096, TimeSpan.FromSeconds(2), 1, 1024);
    static readonly Caps Brief = new() { QueueTimeout = TimeSpan.FromSeconds(2) };

    static SortedDictionary<string, string> Work(string run = "R1", bool step = true)
    {
        var l = new SortedDictionary<string, string> { ["task"] = "T1", ["run"] = run };
        if (step) l["step"] = "test";
        return l;
    }

    static RunRecord Hold(SortedDictionary<string, string> labels, bool finished = false, bool admitted = true)
    {
        var me = ProcUtil.OwnStart();
        return new RunRecord
        {
            Id = "hold" + Guid.NewGuid().ToString("N")[..8], Command = "hold", Args = [], Group = "g@hold", Queue = "q", Hold = true,
            State = finished ? RunState.Exited : RunState.Running, Labels = labels,
            AdmittedCores = 4, AdmittedMemMb = 4096, AdmittedUtc = admitted ? DateTime.UtcNow : null,
            QueuedUtc = DateTime.UtcNow, StartedUtc = DateTime.UtcNow, HeartbeatUtc = DateTime.UtcNow, Cwd = "/tmp",
            Pid = Environment.ProcessId, ChildStartUtc = me.Utc, ChildStartTicks = me.Ticks,
            RunnerPid = Environment.ProcessId, RunnerStartUtc = me.Utc, RunnerStartTicks = me.Ticks,
        };
    }

    Task<int> Run(SortedDictionary<string, string> labels) =>
        Program.GatedRun("true", [], Brief, null, null, replace: false, _scope, queue: new Program.QueueJoin(Whole, false), labels: labels);

    RunRecord Mine(string hold) => Store.LoadAll().Single(r => !r.Hold && r.Id != hold);

    [Fact]
    public async Task The_same_work_of_a_slots_only_hold_books_its_own_cores_and_memory_but_not_the_holds_slot()
    {
        // a hold that books only a slot pays for no cores or memory: its work books its own, as under TMAN_RUN_ID, and skips the slot
        var slotQueue = new NamedQueue("agents", Cores: 4, MemMb: 4096, TimeSpan.FromSeconds(2), 1, 1024) { Slots = 1 };
        var hold = Hold(Work());
        hold.Queue = "agents";
        hold.AdmittedCores = 0;
        hold.AdmittedMemMb = 0;
        hold.AdmittedSlots = 1;
        Store.SaveLive(hold);
        Assert.Equal(0, await Program.GatedRun("true", [], Brief, null, null, replace: false, _scope,
            queue: new Program.QueueJoin(slotQueue, false, Slots: 1), labels: Work()));
        var mine = Mine(hold.Id);
        Assert.Null(mine.ParentId);
        Assert.Equal(hold.Id, mine.OuterId);
        Assert.Equal("agents", mine.Queue);
        Assert.True(mine.AdmittedCores > 0 || mine.AdmittedMemMb > 0, "the slots-only hold's work booked nothing");
        Assert.Null(mine.AdmittedSlots);
    }

    [Fact]
    public async Task A_run_with_the_same_task_step_and_run_is_the_holds_work_and_books_nothing()
    {
        var hold = Hold(Work());
        Store.SaveLive(hold);
        Assert.Equal(0, await Run(Work()));
        var mine = Mine(hold.Id);
        Assert.Equal(hold.Id, mine.ParentId);      // listed under the hold
        Assert.Null(mine.Queue);                   // never claimed an admission
        Assert.Null(mine.AdmittedUtc);
    }

    [Fact]
    public async Task A_different_run_id_is_other_work_and_has_to_wait_for_its_own_room()
    {
        Store.SaveLive(Hold(Work("R1")));
        Assert.NotEqual(0, await Run(Work("R2")));       // the hold took the whole queue; queue timeout 2s
        Assert.All(Store.LoadAll().Where(r => !r.Hold), r => Assert.Null(r.ParentId));
    }

    [Fact]
    public async Task A_missing_label_is_not_enough_to_be_the_holds_work()
    {
        Store.SaveLive(Hold(Work()));
        Assert.NotEqual(0, await Run(Work(step: false)));
        Assert.All(Store.LoadAll().Where(r => !r.Hold), r => Assert.Null(r.ParentId));
    }

    [Fact]
    public async Task An_empty_run_label_matches_nothing()
    {
        Store.SaveLive(Hold(Work(run: "")));
        Assert.NotEqual(0, await Run(Work(run: "")));
    }

    [Fact]
    public async Task A_released_hold_is_not_a_booking_so_the_run_books_for_itself()
    {
        var hold = Hold(Work(), finished: true);
        Store.SaveLive(hold);
        Assert.Equal(0, await Run(Work()));              // the queue is free again: admitted on its own
        var mine = Mine(hold.Id);
        Assert.Null(mine.ParentId);
        Assert.Equal("q", mine.Queue);
        Assert.NotNull(mine.AdmittedUtc);
    }

    [Fact]
    public async Task A_hold_that_is_only_queued_is_not_a_booking_either()
    {
        var hold = Hold(Work(), admitted: false);
        Store.SaveLive(hold);
        Assert.Equal(0, await Run(Work()));
        Assert.Null(Mine(hold.Id).ParentId);
    }
}
