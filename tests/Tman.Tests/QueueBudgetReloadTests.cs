using System.Diagnostics;
using Tman;
using Xunit;

namespace Tman.Tests;

/// <summary>
/// A run waiting for admission judges every attempt against the machine config as it is, not as it
/// was when the run joined. The case that found it: the hub's `agents` queue went from `slots 4` to
/// `slots 5`, `tman queue` showed a free slot, and a `hold --wait` that had joined twenty minutes
/// earlier waited on indefinitely. The edits here are made as the deploy makes them — a new file
/// renamed over the old one — and touch no queue event, so only the config watch can wake the waiter.
/// </summary>
[Collection("cwd")]
public class QueueBudgetReloadTests : IDisposable
{
    readonly TempDir _home = new();
    readonly string? _prevHome = Environment.GetEnvironmentVariable("TMAN_HOME");
    readonly string? _prevParent = Environment.GetEnvironmentVariable(Runner.ParentIdEnvVar);

    /// <summary>The waiter's re-check when no event wakes it; "promptly" means well inside it.</summary>
    static readonly TimeSpan WellInsideTheBackstop = TimeSpan.FromSeconds(5);

    public QueueBudgetReloadTests()
    {
        Environment.SetEnvironmentVariable("TMAN_HOME", _home.Path);
        Environment.SetEnvironmentVariable(Runner.ParentIdEnvVar, null);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("TMAN_HOME", _prevHome);
        Environment.SetEnvironmentVariable(Runner.ParentIdEnvVar, _prevParent);
        _home.Dispose();
    }

    /// <summary>Replaces the machine config the way a deploy does: a whole new file renamed over it.</summary>
    void Deploy(string kdl)
    {
        var path = Path.Combine(_home.Path, "tman.kdl");
        var tmp = path + ".new";
        File.WriteAllText(tmp, kdl);
        File.Move(tmp, path, overwrite: true);
    }

    void Occupy(string id, string queue, double cores = 0, long memMb = 0, int? slots = null, bool hold = false)
    {
        var me = ProcUtil.OwnStart();
        Store.Save(new RunRecord
        {
            Id = id, Command = "/bin/sh", Args = [], Group = "hold@" + _home.Path, State = RunState.Running,
            Hold = hold, Queue = queue, AdmittedUtc = DateTime.UtcNow, AdmittedCores = cores, AdmittedMemMb = memMb,
            AdmittedSlots = slots,
            QueuedUtc = DateTime.UtcNow, StartedUtc = DateTime.UtcNow, HeartbeatUtc = DateTime.UtcNow,
            Cwd = "/tmp", Pid = Environment.ProcessId, ChildStartUtc = me.Utc, ChildStartTicks = me.Ticks,
            RunnerPid = Environment.ProcessId, RunnerStartUtc = me.Utc, RunnerStartTicks = me.Ticks,
        });
    }

    void Clear(string id)
    {
        var r = Store.Load(id)!;
        r.State = RunState.Killed;
        r.KillReason = "test";
        Store.Save(r);
    }

    /// <summary>Waits until <paramref name="run"/> is in line, so an edit lands mid-wait, not before it.</summary>
    static async Task InLine(RunRecord run)
    {
        for (var i = 0; i < 200; i++)
        {
            if (Store.Load(run.Id) is { State: RunState.Queued, AdmittedUtc: null }) break;
            await Task.Delay(25);
        }
        // past the first attempt and parked on the backstop
        await Task.Delay(300);
    }

    [UnixFact("writes records this process's runner owns")]
    public async Task ARaisedSlotBudget_AdmitsAWaiter_WithoutARelease_AndPromptly()
    {
        _home.WriteFile("tman.kdl", "queue \"agents\" {\n    slots 1\n}\n");
        var q = Config.Queue("agents") with { Timeout = TimeSpan.FromSeconds(30) };
        Occupy("agentocc0001", "agents", slots: 1, hold: true);

        var waiter = Runner.NewRecord("hold", [], new Caps(), "w", null, "hold@/w", "/tmp");
        waiter.Hold = true;
        var budgets = new List<NamedQueue>();
        var claim = Admission.ClaimAdmission(waiter, q, new Admission.AdmissionCost(0, 0, 1), false, null, null, default,
            (_, budget) => { lock (budgets) budgets.Add(budget); });
        await InLine(waiter);
        Assert.False(claim.IsCompleted, "the waiter was admitted while its one slot was held");

        var edited = Stopwatch.GetTimestamp();
        Deploy("queue \"agents\" {\n    slots 2\n}\n");

        // the occupant is still admitted and nothing touched the queue's event file: only the edit
        // can admit the waiter, and it must do so well before the 10 s backstop would
        Assert.Same(claim, await Task.WhenAny(claim, Task.Delay(WellInsideTheBackstop)));
        Assert.True(await claim);
        Assert.True(Stopwatch.GetElapsedTime(edited) < WellInsideTheBackstop);
        Assert.NotNull(Store.Load(waiter.Id)!.AdmittedUtc);
        // the progress the waiter reported judged by the budget it joined with
        lock (budgets) Assert.All(budgets, b => Assert.Equal(1, b.Slots));
    }

    [UnixFact("writes records this process's runner owns")]
    public async Task ALoweredBudget_IsWhatTheNextAttemptJudgesBy()
    {
        _home.WriteFile("tman.kdl", "queue \"q\" {\n    cores 3\n    mem 8g\n}\n");
        // the queue-timeout is the run's own and stays as it joined: the file's (8h by default) does
        // not replace it, so this wait still ends in about two seconds
        var q = Config.Queue("q") with { Timeout = TimeSpan.FromSeconds(2) };
        // 1.2 cores each: what is left free stays under the 1 core of 2 a run may start capped at (Admission.CapFloor)
        // under the budget in force, and is over it under the one the waiter joined with
        Occupy("finiteocc001", "q", cores: 1.2, memMb: 512);
        Occupy("finiteocc002", "q", cores: 1.2, memMb: 512);

        var waiter = Runner.NewRecord("go", ["test"], new Caps(), "x", null, "x@/x", "/tmp");
        var claim = Admission.ClaimAdmission(waiter, q, new Admission.AdmissionCost(2, 512), false, null, null, default);
        await InLine(waiter);
        Assert.False(claim.IsCompleted, "the waiter fit beside 2.4 of 3 cores booked");

        Deploy("queue \"q\" {\n    cores 2\n    mem 8g\n}\n");
        await Task.Delay(300);
        // under the budget it joined with, 1.8 of 3 cores are free, enough to start it capped; under the one in force 0.8 of 2
        Clear("finiteocc002");

        Assert.False(await claim.WaitAsync(TimeSpan.FromSeconds(10)), "the waiter was admitted against the budget it joined with");
        var ended = Store.Load(waiter.Id)!;
        Assert.True(ended.QueueTimedOut);
        Assert.Null(ended.AdmittedUtc);
        Assert.InRange(ended.QueuedSeconds ?? 0, 1, 6);
    }

    [UnixFact("writes records this process's runner owns")]
    public async Task AnInvalidEditMidWait_LeavesTheWaiterOnItsLastGoodDefinition()
    {
        _home.WriteFile("tman.kdl", "queue \"agents\" {\n    slots 1\n}\n");
        var q = Config.Queue("agents") with { Timeout = TimeSpan.FromSeconds(30) };
        Occupy("agentocc0001", "agents", slots: 1, hold: true);

        var waiter = Runner.NewRecord("hold", [], new Caps(), "w", null, "hold@/w", "/tmp");
        waiter.Hold = true;
        var claim = Admission.ClaimAdmission(waiter, q, new Admission.AdmissionCost(0, 0, 1), false, null, null, default);
        await InLine(waiter);

        // half an edit: a value that does not parse, then a file that does not even close its block.
        // Each wakes the waiter, which must neither throw nor give up its place
        Deploy("queue \"agents\" {\n    slots \"lots\"\n}\n");
        await Task.Delay(500);
        Assert.False(claim.IsCompleted, $"the waiter ended on an invalid config: {claim.Exception?.InnerException?.Message}");
        Deploy("queue \"agents\" {\n    slots 3\n");
        await Task.Delay(500);
        Assert.False(claim.IsCompleted, $"the waiter ended on an unparseable config: {claim.Exception?.InnerException?.Message}");
        Assert.Equal(RunState.Queued, Store.Load(waiter.Id)!.State);

        // the last good definition still admits it once its slot is free
        Clear("agentocc0001");
        Assert.True(await claim.WaitAsync(WellInsideTheBackstop));
        Assert.NotNull(Store.Load(waiter.Id)!.AdmittedUtc);
    }

    [Fact]
    public void WhatANewerTmanKeepsAsGood_IsNotWhatThisOneFallsBackTo()
    {
        const string readable = "queue \"agents\" {\n    slots 3\n}\n", newer = "queue \"agents\" {\n    slots \"as-a-newer-tman-says\"\n}\n";
        _home.WriteFile("tman.kdl", readable);
        Store.EnsureDirs();
        LiveQueue.RememberGood("agents");
        Assert.NotEmpty(Directory.GetFiles(_home.Path, "*-gate*.kdl", SearchOption.AllDirectories));   // it kept one
        // the newer tman reads its own setting, and keeps it as good: in its copy, and in the one file every version up to 0.29 shares
        Deploy(newer);
        var stem = RunKey.LockStem(Admission.QueueKey("agents")) + "-gate";
        foreach (var kept in new[] { stem + ".kdl", stem + "-99.0.0.kdl" }) File.WriteAllText(Store.MarkerPath(kept), newer);

        Assert.Equal(3, LiveQueue.ForArbiter("agents")?.Queue.Slots);
    }

    [Fact]
    public void OfTheKeptCopies_TheLatestReadableOneCounts_WhicheverVersionKeptIt()
    {
        static string Slots(int n) => $"queue \"agents\" {{\n    slots {n}\n}}\n";
        _home.WriteFile("tman.kdl", Slots(4));
        Store.EnsureDirs();
        LiveQueue.RememberGood("agents");
        var own = Directory.GetFiles(_home.Path, "*-gate-*.kdl", SearchOption.AllDirectories).Single();
        File.SetLastWriteTimeUtc(own, DateTime.UtcNow.AddMinutes(-2));
        var others = Store.MarkerPath(RunKey.LockStem(Admission.QueueKey("agents")) + "-gate-99.0.0.kdl");
        File.WriteAllText(others, Slots(2));
        File.SetLastWriteTimeUtc(others, DateTime.UtcNow.AddMinutes(-1));

        // the budget was lowered since this version last passed, then the file was broken
        Deploy("queue \"agents\" {\n    slots \"half an edit");
        Assert.Equal(2, LiveQueue.ForArbiter("agents")?.Queue.Slots);

        // it was set back, this version passed, and the file was broken again
        Deploy(Slots(4));
        LiveQueue.RememberGood("agents");
        Deploy("queue \"agents\" {\n    slots \"half an edit");
        Assert.Equal(4, LiveQueue.ForArbiter("agents")?.Queue.Slots);
    }

    [Fact]
    public void ATmanJustSwappedIn_FallsBackToTheCopyAnOlderOneKept()
    {
        _home.WriteFile("tman.kdl", "queue \"agents\" {\n    slots \"half an edit");
        Store.EnsureDirs();
        File.WriteAllText(Store.MarkerPath(RunKey.LockStem(Admission.QueueKey("agents")) + "-gate.kdl"), "queue \"agents\" {\n    slots 3\n}\n");

        Assert.Equal(3, LiveQueue.ForArbiter("agents")?.Queue.Slots);
    }

    [UnixFact("writes records this process's runner owns")]
    public async Task AQueueRemovedMidWait_KeepsItsWaiter_AndADeclarationThatReturnsIsFollowed()
    {
        _home.WriteFile("tman.kdl", "queue \"agents\" {\n    slots 1\n}\n");
        var q = Config.Queue("agents") with { Timeout = TimeSpan.FromSeconds(30) };
        Occupy("agentocc0001", "agents", slots: 1, hold: true);

        var waiter = Runner.NewRecord("hold", [], new Caps(), "w", null, "hold@/w", "/tmp");
        waiter.Hold = true;
        var claim = Admission.ClaimAdmission(waiter, q, new Admission.AdmissionCost(0, 0, 1), false, null, null, default);
        await InLine(waiter);

        Deploy("queue \"compile\" {\n    cores 2\n    mem 2g\n}\n");
        await Task.Delay(500);
        Assert.False(claim.IsCompleted, "the waiter ended when its queue left the config");
        // a fresh run naming it is still refused
        Assert.Throws<FormatException>(() => Config.Queue("agents"));

        Deploy("queue \"agents\" {\n    slots 2\n}\n");
        Assert.True(await claim.WaitAsync(WellInsideTheBackstop), "the waiter missed its queue's return with a larger budget");
    }

    [Fact]
    public void TheFollower_SaysABudgetChange_KeepsTheTimeout_AndSaysAProblemOnce()
    {
        _home.WriteFile("tman.kdl", "queue \"agents\" {\n    slots 4\n}\n");
        var live = new LiveQueue(Config.Queue("agents") with { Timeout = TimeSpan.FromMinutes(7) });
        Assert.Null(live.Refresh());

        Deploy("queue \"agents\" {\n    slots 5\n    queue-timeout \"1m\"\n}\n");
        var changed = live.Refresh();
        Assert.NotNull(changed);
        Assert.Contains("5 slots (was", changed);
        Assert.EndsWith("4 slots)", changed);
        Assert.Equal(5, live.Queue.Slots);
        Assert.Equal(TimeSpan.FromMinutes(7), live.Queue.Timeout);
        Assert.Null(live.Refresh());

        Deploy("queue \"agents\" {\n    slots 0\n}\n");
        var said = live.Refresh();
        Assert.NotNull(said);
        Assert.Contains("still waiting for queue 'agents'", said);
        Assert.Null(live.Refresh());
        Assert.Equal(5, live.Queue.Slots);

        // a good file again, with the budget the waiter already has: nothing to say
        Deploy("queue \"agents\" {\n    slots 5\n}\n");
        Assert.Null(live.Refresh());
        Assert.Equal(5, live.Queue.Slots);
        // and the same problem after a good reading is a new problem to say
        Deploy("queue \"agents\" {\n    slots 0\n}\n");
        Assert.NotNull(live.Refresh());
    }

    /// <summary>
    /// The rollout fault of 2026-12-16 (build3): the binary and the machine config are swapped while runs wait under the old binary, and the
    /// new config carries a setting the old binary cannot read. Three waiters re-read it at admission and failed to start on `mem-ceiling`.
    /// A run already in line keeps the config it was judged by; a command that only reads the config still refuses the file.
    /// </summary>
    [UnixFact("writes records this process's runner owns")]
    public async Task ASettingThisTmanCannotRead_WrittenWhileARunWaits_DoesNotFailTheRun()
    {
        _home.WriteFile("tman.kdl", "queue \"q\" {\n    cores 1\n    mem 1g\n}\n");
        Occupy("newerocc0001", "q", cores: 1, memMb: 512);
        var err = new StringWriter();
        var prevErr = Console.Error;
        Console.SetError(TextWriter.Synchronized(err));
        try
        {
            var run = Program.Main(["run", "--queue", "q", "--cores", "1", "--mem", "256m", "--", "true"]);
            RunRecord? waiting = null;
            for (var i = 0; i < 200 && waiting is null; i++)
            {
                waiting = Store.LoadLive().FirstOrDefault(r => r is { State: RunState.Queued, Hold: false });
                if (waiting is null) await Task.Delay(25);
            }
            Assert.NotNull(waiting);
            await InLine(waiting!);
            Assert.False(run.IsCompleted, "the run was admitted while its queue was full");

            Deploy("queue \"q\" {\n    cores 1\n    mem 1g\n}\nlimits {\n    a-setting-from-a-newer-tman 0.6\n}\n");
            await Task.Delay(300);
            Clear("newerocc0001");

            Assert.Equal(0, await run.WaitAsync(TimeSpan.FromSeconds(30)));
            Assert.Equal(RunState.Exited, Store.Load(waiting!.Id)!.State);
            Assert.Contains("keeps the machine config it was admitted by", err.ToString());
        }
        finally { Console.SetError(prevErr); }
        // a command that is not in line is judged by the file as it is
        Assert.Throws<FormatException>(() => Config.MachineQueues());
    }
}
