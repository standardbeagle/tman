using Tman;
using Xunit;

namespace Tman.Tests;

/// <summary>
/// The parallel-slot gate. These assert on recorded facts — which run records overlap in time,
/// which run won a name — rather than on how long a wave took, so they do not depend on the
/// machine being fast enough for a timing window to hold.
/// </summary>
[Collection("cwd")]
[Trait("Tier", "long")]
public class SlotGateTests : IDisposable
{
    readonly TempDir _home = new();
    readonly string? _prevHome = Environment.GetEnvironmentVariable("TMAN_HOME");
    readonly string? _prevParent = Environment.GetEnvironmentVariable(Runner.ParentIdEnvVar);
    readonly string _scope;

    public SlotGateTests()
    {
        Environment.SetEnvironmentVariable("TMAN_HOME", _home.Path);
        Environment.SetEnvironmentVariable(Runner.ParentIdEnvVar, null);
        _scope = _home.Mkdir("proj");
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("TMAN_HOME", _prevHome);
        Environment.SetEnvironmentVariable(Runner.ParentIdEnvVar, _prevParent);
        _home.Dispose();
    }

    string Group(string command) => RunKey.For(null, Canon.ResolveCommand(command, Directory.GetCurrentDirectory()), _scope);

    Task<int> Sleep(string seconds, Caps caps, string? name = null) =>
        Program.GatedRun("sleep", new[] { seconds }, caps, name, null, replace: false, _scope);

    /// <summary>
    /// Starts n runs that all reach the gate at the same instant. Awaiting the calls directly would
    /// not do it: GatedRun runs synchronously into Runner.RunAsync, so the first caller has already
    /// written its record before the second one looks — exactly the interleaving the gate must not
    /// rely on.
    /// </summary>
    Task<int[]> RaceToTheGate(int n, Func<Task<int>> start)
    {
        var atTheGate = new Barrier(n);
        return Task.WhenAll(Enumerable.Range(0, n).Select(_ => Task.Run(() =>
        {
            atTheGate.SignalAndWait();
            return start();
        })));
    }

    /// <summary>
    /// Highest number of run records whose lifetimes overlapped at any instant. A record's lifetime
    /// is its start through its <see cref="End"/>; the end edge is ordered before the start edge at equal
    /// timestamps so a run that ends exactly when another begins is not counted as overlapping it —
    /// which is what the name lock does: it hands the name on the instant its holder lets go. A record
    /// with no width would then end before its own start and cancel itself, so it is given one tick.
    /// </summary>
    static int PeakOverlap(IEnumerable<RunRecord> runs)
    {
        var edges = runs
            .SelectMany(r => new[] { (At: r.StartedUtc, Delta: 1), (At: End(r) > r.StartedUtc ? End(r) : r.StartedUtc.AddTicks(1), Delta: -1) })
            .OrderBy(e => e.At).ThenBy(e => e.Delta)
            .ToList();
        int current = 0, peak = 0;
        foreach (var e in edges) peak = Math.Max(peak, current += e.Delta);
        return peak;
    }

    /// <summary>
    /// Whether a round is good. A round is bad when it left no run record at all, or when two of
    /// its records overlap: a.StartedUtc &lt; End(b) &amp;&amp; b.StartedUtc &lt; End(a), where End
    /// is the later of a record's heartbeat and its start. End is taken as the later of the two
    /// because a record whose heartbeat is not after its start — its child finished inside one clock
    /// tick, or the wall clock stepped back — has no measurable width; falling back to its start
    /// keeps it from reading as no run, or as an overlap of 0. Two runs one after the other are
    /// good: the name is free again the moment the first lets go, so the round is not scored on a run
    /// count. This is stated as a classifier so its cases can be built by hand rather than only
    /// observed under load; PeakOverlap's edge sweep is for measuring how many ran at once, not this.
    /// </summary>
    static bool IsGoodRound(IReadOnlyCollection<RunRecord> runs)
    {
        if (runs.Count == 0) return false;
        var records = runs.ToList();
        for (var i = 0; i < records.Count; i++)
            for (var j = i + 1; j < records.Count; j++)
                if (records[i].StartedUtc < End(records[j]) && records[j].StartedUtc < End(records[i]))
                    return false;
        return true;
    }

    static DateTime End(RunRecord r) => r.HeartbeatUtc > r.StartedUtc ? r.HeartbeatUtc : r.StartedUtc;

    static RunRecord Record(DateTime at, TimeSpan life)
    {
        var start = at;
        return new RunRecord
        {
            Id = Guid.NewGuid().ToString("N")[..12],
            Command = "sleep",
            Args = [],
            State = RunState.Exited,
            Group = "g",
            StartedUtc = start,
            HeartbeatUtc = start + life,
        };
    }

    [Fact]
    public void TryAcquireSlot_HandsOutExactlyMaxParallelSlots()
    {
        const string group = "test@/repo";

        var first = Store.TryAcquireSlot(group, 2);
        var second = Store.TryAcquireSlot(group, 2);

        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.NotEqual(first.Name, second.Name);
        Assert.Null(Store.TryAcquireSlot(group, 2));

        Store.ReleaseLock(second);
        // a released slot goes straight back into circulation
        var reused = Store.TryAcquireSlot(group, 2);
        Assert.NotNull(reused);
        Store.ReleaseLock(first);
        Store.ReleaseLock(reused);
    }

    [Fact]
    public void TryAcquireSlot_ReclaimsTheSlotOfADeadRunner()
    {
        const string group = "test@/repo";
        var held = Store.TryAcquireSlot(group, 1);
        Assert.NotNull(held);
        var path = held.Name;
        held.Dispose();
        // the runner died holding its slot: the file outlives the process that stamped it
        File.WriteAllText(path, $"2147483646 {DateTime.UtcNow:O}\n");

        var reclaimed = Store.TryAcquireSlot(group, 1);

        Assert.NotNull(reclaimed);
        Store.ReleaseLock(reclaimed);
    }

    /// <summary>
    /// Two runners reclaiming the same dead runner's slot at once. Breaking a stale lock and then
    /// creating a fresh one is two steps, and each racer can perform the break between the other's
    /// break and create — leaving both holding a file they created and believing they own the slot.
    /// The window is a handful of instructions wide, so the race is driven to it repeatedly rather
    /// than assumed to be hit once.
    /// </summary>
    [Fact]
    public void ConcurrentReclaimOfADeadRunnersSlot_AdmitsOnlyOne()
    {
        const string group = "test@/repo";
        Store.EnsureDirs();
        var path = Store.SlotPathFor(group, 0);
        var doubleClaims = 0;

        for (var i = 0; i < 400; i++)
        {
            // the slot of a runner that was killed while holding it
            File.WriteAllText(path, $"2147483646 {DateTime.UtcNow:O}\n");

            var atTheGate = new Barrier(2);
            var claims = new FileStream?[2];
            var racers = Enumerable.Range(0, 2)
                .Select(t => new Thread(() =>
                {
                    atTheGate.SignalAndWait();
                    claims[t] = Store.TryAcquireSlot(group, 1);
                }))
                .ToList();
            foreach (var r in racers) r.Start();
            foreach (var r in racers) r.Join();

            if (claims.Count(c => c is not null) > 1) doubleClaims++;
            foreach (var c in claims) c?.Dispose();
        }

        Assert.Equal(0, doubleClaims);
    }

    /// <summary>
    /// A slot that cannot be opened for a real reason — no space, no directory, bad IO — is not a
    /// busy slot. Reporting it as one buries the fault behind a full queue timeout and a "all N
    /// slots busy" message that names the wrong problem.
    /// </summary>
    [UnixFact("dangles the slot through a symlink, which needs POSIX symlink semantics without elevation")]
    public void SlotThatCannotBeOpenedAtAll_ReportsTheIoFaultRatherThanBusy()
    {
        const string group = "test@/repo";
        Store.EnsureDirs();
        File.CreateSymbolicLink(Store.SlotPathFor(group, 0), Path.Combine(_home.Path, "gone", "slot"));

        var e = Assert.Throws<KnownError>(() => Store.TryAcquireSlot(group, 1));
        Assert.IsType<FileNotFoundException>(e.InnerException);
    }

    [Fact]
    public void ASlotLeftByADeadRunner_IsReclaimedInPlaceRatherThanSwept()
    {
        var slot = Store.TryAcquireSlot("test@/repo", 1);
        Assert.NotNull(slot);
        var path = slot.Name;
        slot.Dispose();
        File.WriteAllText(path, $"2147483646 {DateTime.UtcNow:O}\n");

        var reclaimed = Store.TryAcquireSlot("test@/repo", 1);

        Assert.NotNull(reclaimed);
        Assert.Equal(path, reclaimed.Name);
        Assert.True(File.Exists(path));
        Store.ReleaseLock(reclaimed);
    }

    [UnixFact("gates real runs of the sleep binary")]
    public async Task NestedRun_TakesNoSlot()
    {
        var held = Store.TryAcquireSlot(Group("sleep"), 1);
        Assert.NotNull(held);
        var caps = new Caps { MaxParallel = 1, QueueTimeout = TimeSpan.Zero };

        // the slot is held and the run may not wait: it times out in the queue, tman's stop
        Assert.Equal(Runner.ExitStoppedByTman, await Sleep("0", caps));
        // a supervised process re-entering tman would otherwise queue behind its own parent
        LiveParent.Save("parent-run-id");   // a live parent that books cost: a made-up id is no parent at all (Nesting)
        Environment.SetEnvironmentVariable(Runner.ParentIdEnvVar, "parent-run-id");
        Assert.Equal(0, await Sleep("0", caps));

        Store.ReleaseLock(held);
    }

    /// <summary>
    /// A queued run says once that it is waiting and once that it got through. It used to say
    /// "slots busy, waiting..." on every poll — 150 lines over a full five-minute queue, drowning
    /// the one line that mattered, the child's own output, once the run started.
    /// </summary>
    [UnixFact("gates real runs of the sleep binary")]
    public async Task AQueuedRun_ReportsTheWaitOnceAndTheAdmissionOnce()
    {
        var held = Store.TryAcquireSlot(Group("sleep"), 1);
        Assert.NotNull(held);
        var caps = new Caps { MaxParallel = 1, QueueTimeout = TimeSpan.FromSeconds(30) };
        var err = new StringWriter();
        var prevErr = Console.Error;
        Console.SetError(err);
        try
        {
            // released after the run has polled more than once: a message printed per poll would
            // then appear twice, and one printed on the first wait only appears once
            var release = Task.Delay(3500).ContinueWith(_ => Store.ReleaseLock(held));
            Assert.Equal(0, await Sleep("0", caps));
            await release;
        }
        finally
        {
            Console.SetError(prevErr);
        }

        var lines = err.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var waiting = lines.Where(l => l.Contains("slot", StringComparison.Ordinal) && l.Contains("busy", StringComparison.Ordinal)).ToList();
        Assert.Single(waiting);
        Assert.Contains("queue-timeout 30s", waiting[0]);
        Assert.Single(lines.Where(l => l.Contains("slot acquired after", StringComparison.Ordinal)));
    }

    /// <summary>
    /// Three runs reach a gate of two at once. Each one admitted says so with a file and then holds its slot until
    /// it is released, so who is running is read from the runs themselves: the records' wall-clock times said "one at
    /// a time" of two runs that did overlap, when the clock stepped (a WSL resync) between their start and heartbeat.
    /// The third must also stay out while it waits, so the two are held over several of its claims.
    /// </summary>
    [UnixFact("races real runs of sh")]
    public async Task RunsStartedAtTheSameInstant_NeverExceedMaxParallel()
    {
        var caps = new Caps { MaxParallel = 2, QueueTimeout = TimeSpan.FromMinutes(2) };
        var running = _home.Mkdir("running");
        var release = Path.Combine(_home.Path, "release");
        // the bound ends a run whose test is gone, and its folder with the release file
        var script = $"echo > '{running}'/$$; n=0; while [ ! -e '{release}' ] && [ $n -lt 3000 ]; do sleep 0.1; n=$((n+1)); done";
        int Announced() => Directory.GetFiles(running).Length;
        List<RunRecord> Records() => Store.LoadAll().Where(r => r.Group == Group("sh")).ToList();

        var race = RaceToTheGate(3, () => Program.GatedRun("sh", ["-c", script], caps, null, null, replace: false, _scope));
        try
        {
            // settled: two hold a slot and the third is on record as waiting for one
            await Until(() => Announced() >= 2 && Records().Count(r => r.State == RunState.Queued) == 1);

            // every save of the waiting run's record is one more claim that was refused
            var saves = new HashSet<DateTime>();
            await Until(() =>
            {
                Assert.Equal(2, Announced());
                saves.Add(Assert.Single(Records(), r => r.State == RunState.Queued).HeartbeatUtc);
                return saves.Count > 3;
            });

            Assert.Equal(2, Announced());
            Assert.Null(Store.TryAcquireSlot(Group("sh"), 2));
        }
        finally
        {
            // no run may outlive the test: the store it writes to is the real one once Dispose restores TMAN_HOME
            File.WriteAllText(release, "");
            await Task.WhenAny(race, Task.Delay(TimeSpan.FromMinutes(1)));
        }

        Assert.All(await race.WaitAsync(TimeSpan.FromSeconds(1)), e => Assert.Equal(0, e));
        Assert.Equal(3, Announced());

        async Task Until(Func<bool> done)
        {
            var waited = System.Diagnostics.Stopwatch.StartNew();
            while (!done())
            {
                if (waited.Elapsed > TimeSpan.FromMinutes(1))
                {
                    var seen = $"{Announced()} runs announced; records: {string.Join(", ", Records().Select(r => r.State))}";
                    File.WriteAllText(release, "");
                    await race.WaitAsync(TimeSpan.FromMinutes(1));   // a run that threw says why
                    Assert.Fail(seen);
                }
                await Task.Delay(50);
            }
        }
    }

    [UnixFact("races real runs of the sleep binary")]
    public async Task ConcurrentRunsOfOneName_LeaveExactlyOneWinner()
    {
        var caps = new Caps { QueueTimeout = TimeSpan.FromSeconds(30) };
        var exits = await RaceToTheGate(5, () => Sleep("1", caps, name: "dedup"));

        Assert.Equal(1, exits.Count(e => e == 0));
        Assert.Equal(4, exits.Count(e => e == Runner.ExitKilled));
    }

    /// <summary>
    /// A child that outlived the runner which started it. The kernel handed the name back when
    /// that runner died, so the lock says the name is free while the work it stood for is still
    /// running — the one thing a lock cannot see. The run is refused, and the name it briefly held
    /// is left free for the sweep's reaping to hand on rather than pinned by the refusal.
    /// </summary>
    [UnixFact("needs a real orphaned sleep child and its /proc start time")]
    public async Task ARunWhoseChildOutlivedItsRunner_IsRefusedAndLeavesTheNameFree()
    {
        var group = RunKey.For("dedup", Canon.ResolveCommand("sleep", Directory.GetCurrentDirectory()), _scope);
        using var orphan = System.Diagnostics.Process.Start("sleep", "30")
            ?? throw new IOException("could not start sleep");
        try
        {
            var orphanStart = ProcUtil.StartStamp(orphan);
            Store.Save(new RunRecord
            {
                Id = "orphanchild1",
                Name = "dedup",
                Pid = orphan.Id,
                ChildStartUtc = orphanStart.Utc,
                ChildStartTicks = orphanStart.Ticks,
                Command = Canon.ResolveCommand("sleep", Directory.GetCurrentDirectory()),
                Args = new[] { "30" },
                Group = group,
                StartedUtc = DateTime.UtcNow,
                HeartbeatUtc = DateTime.UtcNow,
            });

            Assert.Equal(Runner.ExitKilled, await Sleep("0", new Caps(), name: "dedup"));

            var free = Store.TryAcquireNameLock(group);
            Assert.NotNull(free);
            Store.ReleaseLock(free);
        }
        finally
        {
            orphan.Kill(entireProcessTree: true);
            orphan.WaitForExit();
        }
    }

    /// <summary>
    /// --replace kills the run holding a name and then waits for that run's runner to let the name
    /// go, because taking it any other way is the unlink this gate was fixed to stop making. When
    /// it is not given up in time, the replacement does not happen — running anyway would be two
    /// runs of the name, which is what --replace exists to prevent.
    /// </summary>
    [UnixFact("drives the production gate against the sleep binary")]
    public async Task AReplaceThatIsNeverGivenTheName_DoesNotRun()
    {
        var group = RunKey.For("dedup", Canon.ResolveCommand("sleep", Directory.GetCurrentDirectory()), _scope);
        var heldByAnotherRunner = Store.TryAcquireNameLock(group);
        Assert.NotNull(heldByAnotherRunner);

        var exit = await Program.GatedRun(
            "sleep", new[] { "0" }, new Caps { QueueTimeout = TimeSpan.Zero },
            "dedup", null, replace: true, _scope);

        Assert.Equal(Runner.ExitKilled, exit);
        Assert.Empty(Store.LoadAll());
        Store.ReleaseLock(heldByAnotherRunner);
    }

    /// <summary>
    /// The deterministic half of the race below. A lock name is only exclusive while every runner
    /// reaching it opens the same file: unlink the name and create it again, and two runners hold
    /// two different files that answer to it. The probe is a hard link, which follows the inode
    /// rather than the name, so it says which of the two happened without depending on a window
    /// being hit — on POSIX an unlink goes through whether or not somebody holds the file, so no
    /// exclusive hold makes break-then-create safe.
    /// </summary>
    [UnixFact("the inode probe is a hard link made with ln, and the unlink it rules out is POSIX")]
    public async Task ReclaimingADeadRunnersName_TakesOverItsLockFileRatherThanReplacingIt()
    {
        Store.EnsureDirs();
        var lockPath = Store.LockPathFor(RunKey.For("dedup", Canon.ResolveCommand("sleep", Directory.GetCurrentDirectory()), _scope));
        // the dedup lock of a runner that was killed while holding it
        File.WriteAllText(lockPath, $"2147483646 {DateTime.UtcNow:O}\n");
        var sameInode = Path.Combine(_home.Path, "reclaimed-lock-inode");
        HardLink(lockPath, sameInode);

        Assert.Equal(0, await Sleep("0", new Caps(), name: "dedup"));

        // a claim that unlinked the name and created a fresh file stamped that other file instead
        Assert.StartsWith($"{Environment.ProcessId} ", File.ReadAllText(sameInode));
    }

    /// <summary>A second name for one inode. .NET can create symlinks but not hard links.</summary>
    static void HardLink(string target, string link)
    {
        using var ln = System.Diagnostics.Process.Start("ln", new[] { target, link })
            ?? throw new IOException("could not start ln");
        ln.WaitForExit();
        if (ln.ExitCode != 0) throw new IOException($"ln exited {ln.ExitCode}");
    }

    /// <summary>
    /// The dedup gate's counterpart to <see cref="ConcurrentReclaimOfADeadRunnersSlot_AdmitsOnlyOne"/>,
    /// driven through the production entry point because that is where the name lock is taken. Two
    /// runs and a stale sweep arrive at one dead runner's name at the same instant: whoever unlinks
    /// that name without holding it strips it from under whoever just claimed it, and the next
    /// arrival creates it again — two runs of one name. The window is a few instructions wide, so
    /// the race is driven to it repeatedly rather than assumed to be hit once.
    /// </summary>
    [UnixFact("races real runs of the sleep binary through the production gate")]
    public void ConcurrentRunsOfOneName_ReclaimingADeadRunnersLockWhileSwept_AdmitOnlyOne()
    {
        // enough arrivals and enough rounds that a window this narrow shows up on every run
        const int rounds = 400;
        const int racerCount = 4;

        Store.EnsureDirs();
        var caps = new Caps { QueueTimeout = TimeSpan.FromSeconds(30) };
        var lockPath = Store.LockPathFor(RunKey.For("dedup", Canon.ResolveCommand("sleep", Directory.GetCurrentDirectory()), _scope));
        var runsDir = Path.Combine(_home.Path, "runs");
        var bad = new List<string>();

        for (var i = 0; i < rounds; i++)
        {
            // the dedup lock of a runner that was killed while holding it
            File.WriteAllText(lockPath, $"2147483646 {DateTime.UtcNow:O}\n");

            var atTheGate = new Barrier(racerCount + 1);
            var racers = Enumerable.Range(0, racerCount)
                .Select(_ => new Thread(() =>
                {
                    atTheGate.SignalAndWait();
                    Sleep("0", caps, name: "dedup").GetAwaiter().GetResult();
                }))
                .ToList();
            // every tman command sweeps before it does anything else, so a sweep is one of the
            // arrivals at this name
            var sweeper = new Thread(() =>
            {
                atTheGate.SignalAndWait();
                Reaper.Sweep(TimeSpan.FromHours(24), quiet: true);
            });
            sweeper.Start();
            foreach (var r in racers) r.Start();
            foreach (var r in racers) r.Join();
            sweeper.Join();

            // a good round is one that left a record and no two records that overlap in time — two
            // runs one after the other are not a violation, since the name is free again the moment
            // the first releases it. A round the lock admitted nobody through left no record and is
            // bad: the lock this round starts from is a dead runner's, so some racer has to get
            // through it, and a round where nobody did must not pass as one that admitted somebody
            var runs = Store.LoadAll().ToList();
            if (!IsGoodRound(runs))
                bad.Add($"round {i}: {Describe(runs)}");
            // records are per-round evidence; keeping them all would make every round scan the last
            foreach (var f in Directory.EnumerateFiles(runsDir, "*.json")) File.Delete(f);
        }

        Assert.True(bad.Count == 0, $"{bad.Count} of {rounds} rounds were bad:\n{string.Join("\n", bad)}");
    }

    /// <summary>
    /// The measurement behind the ownership invariant, rerun against the lock sweep. Runs race for
    /// one dead runner's name while the sweep unlinks unheld lock files in a tight loop, with no
    /// retention and with the live-run courtesy off, so the name under contention is the one it
    /// removes. An unlink between a claimant's open and its flock ran two runs of one name in 2% of
    /// rounds; the guard every claim shares across those two steps must make that zero. Measured on
    /// build3 at 4,000 rounds: 37 bad with the guard taken out, 0 with it (7,700 unlinks).
    /// </summary>
    [UnixFact("races real runs of the sleep binary against the lock sweep, which runs on Linux and macOS")]
    public void ConcurrentRunsOfOneName_WhileTheLockSweepUnlinksInATightLoop_AdmitOnlyOne()
    {
        const int rounds = 400;
        const int racerCount = 4;

        Store.EnsureDirs();
        var caps = new Caps { QueueTimeout = TimeSpan.FromSeconds(30) };
        var lockPath = Store.LockPathFor(RunKey.For("dedup", Canon.ResolveCommand("sleep", Directory.GetCurrentDirectory()), _scope));
        var runsDir = Path.Combine(_home.Path, "runs");
        var bad = new List<string>();
        var unlinked = 0;

        for (var i = 0; i < rounds; i++)
        {
            // the dedup lock of a runner that was killed while holding it
            File.WriteAllText(lockPath, $"2147483646 {DateTime.UtcNow:O}\n");

            var atTheGate = new Barrier(racerCount + 1);
            var racing = racerCount;
            var racers = Enumerable.Range(0, racerCount)
                .Select(_ => new Thread(() =>
                {
                    atTheGate.SignalAndWait();
                    try { Sleep("0", caps, name: "dedup").GetAwaiter().GetResult(); }
                    finally { Interlocked.Decrement(ref racing); }
                }))
                .ToList();
            var sweeper = new Thread(() =>
            {
                atTheGate.SignalAndWait();
                while (Volatile.Read(ref racing) > 0)
                    Interlocked.Add(ref unlinked, Store.PruneLocks(TimeSpan.Zero, spareLiveRuns: false));
            });
            sweeper.Start();
            foreach (var r in racers) r.Start();
            foreach (var r in racers) r.Join();
            sweeper.Join();

            var runs = Store.LoadAll().ToList();
            if (!IsGoodRound(runs))
                bad.Add($"round {i}: {Describe(runs)}");
            foreach (var f in Directory.EnumerateFiles(runsDir, "*.json")) File.Delete(f);
        }

        Assert.True(bad.Count == 0, $"{bad.Count} of {rounds} rounds were bad ({unlinked} unlinks):\n{string.Join("\n", bad)}");
        // a sweep that never removed the name would pass without testing anything
        Assert.True(unlinked >= rounds / 4, $"the sweep unlinked only {unlinked} lock files in {rounds} rounds");
    }

    static string Describe(IEnumerable<RunRecord> runs) =>
        string.Join("; ", runs.Select(r => $"{r.StartedUtc:O}..{r.HeartbeatUtc:O}"));

    /// <summary>
    /// A record whose heartbeat is not after its start (its child finished inside one clock tick, or the wall
    /// clock stepped back) ran all the same. It counts as one run, and as two beside a run it started within.
    /// </summary>
    [Fact]
    public void PeakOverlap_MeasuresARecordByTheLaterOfItsHeartbeatAndItsStart()
    {
        var at = new DateTime(2026, 10, 13, 0, 0, 0, DateTimeKind.Utc);
        var inside = at + TimeSpan.FromMilliseconds(500);
        var second = TimeSpan.FromSeconds(1);
        Assert.Equal(1, PeakOverlap([Record(at, TimeSpan.Zero)]));
        Assert.Equal(1, PeakOverlap([Record(at, TimeSpan.FromSeconds(-1))]));
        Assert.Equal(2, PeakOverlap([Record(at, second), Record(inside, TimeSpan.Zero)]));
        Assert.Equal(2, PeakOverlap([Record(at, second), Record(inside, TimeSpan.FromMilliseconds(-200))]));
        // one after the other is still no overlap
        Assert.Equal(1, PeakOverlap([Record(at, second), Record(at + second, second)]));
    }

    /// <summary>
    /// The recorded gate failure: one run whose child finished inside one clock tick has no width
    /// at all (heartbeat not after start), and the edge sweep that reads overlap orders the end edge
    /// before the start edge at equal timestamps — so such a lone run once read as an overlap of 0
    /// and the round was scored as "nobody got through". It is the one run that did.
    /// </summary>
    [Fact]
    public void OneRunWhoseRecordHasNoWidth_IsTheOneRunThatGotThrough()
    {
        var at = new DateTime(2026, 10, 13, 0, 0, 0, DateTimeKind.Utc);
        Assert.True(IsGoodRound([Record(at, TimeSpan.Zero)]));
        Assert.True(IsGoodRound([Record(at, TimeSpan.FromSeconds(-1))]));
    }

    /// <summary>
    /// A round that left no run record at all admitted nobody; it must stay a failure, or a round
    /// where the lock admitted no one would pass as one that admitted exactly one.
    /// </summary>
    [Fact]
    public void ARoundWithNoRecord_IsBad()
    {
        Assert.False(IsGoodRound([]));
    }

    /// <summary>
    /// The violation the race exists to catch: two records whose lifetimes overlap. A no-width
    /// record that falls inside another's lifetime is one of them, so the widthless record must be
    /// measured by its start, not its heartbeat.
    /// </summary>
    [Fact]
    public void TwoRunsOfOneNameThatOverlap_AreAViolation_HoweverNarrowOneIs()
    {
        var at = new DateTime(2026, 10, 13, 0, 0, 0, DateTimeKind.Utc);
        Assert.False(IsGoodRound([Record(at, TimeSpan.FromSeconds(1)), Record(at, TimeSpan.FromSeconds(1))]));
        Assert.False(IsGoodRound([Record(at, TimeSpan.FromSeconds(1)), Record(at + TimeSpan.FromMilliseconds(500), TimeSpan.Zero)]));
        // a heartbeat-before-start record inside another's lifetime is a backward clock step's shape
        Assert.False(IsGoodRound([Record(at, TimeSpan.FromSeconds(1)), Record(at + TimeSpan.FromMilliseconds(500), TimeSpan.FromMilliseconds(-200))]));
    }

    /// <summary>
    /// Two runs one after the other are legal: the name is free again the moment the first releases
    /// it, and a loaded host deschedules a racer past the winner. End == start is not an overlap.
    /// </summary>
    [Fact]
    public void TwoRunsOfOneNameThatDidNotOverlap_AreNotAViolation()
    {
        var at = new DateTime(2026, 10, 13, 0, 0, 0, DateTimeKind.Utc);
        Assert.True(IsGoodRound([Record(at, TimeSpan.FromSeconds(1)), Record(at + TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(1))]));
        var adjacent = at + TimeSpan.FromSeconds(1);
        Assert.True(IsGoodRound([Record(at, TimeSpan.FromSeconds(1)), Record(adjacent, TimeSpan.FromSeconds(1))]));
    }
}
