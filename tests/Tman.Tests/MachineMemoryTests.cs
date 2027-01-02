using Tman;
using Xunit;

namespace Tman.Tests;

/// <summary>
/// The one memory account of a machine Windows and WSL share (docs/design/scheduling.md §7, A7). Windows CI jobs book in WSL; they were
/// judged by the VM's memory, so on build4 (32 GB, a 4 GB VM) a second 2.8 GB job waited beside 20 GB free.
/// </summary>
[Collection("cwd")]
public sealed class MachineMemoryTests : IDisposable
{
    const long Gb = 1024;
    static readonly TimeSpan Gate = TimeSpan.FromSeconds(5);

    readonly TempDir _home = new();
    readonly TempDir _peer = new();
    readonly string? _prevHome = Environment.GetEnvironmentVariable("TMAN_HOME");
    readonly string? _prevParent = Environment.GetEnvironmentVariable(Runner.ParentIdEnvVar);
    readonly TimeSpan _prevPeerTimeout = Capacity.PeerTimeout;
    readonly Func<MachineMemory.Setting> _settings = MachineMemory.Settings;
    readonly Func<bool> _onWindows = MachineMemory.OnWindows;
    readonly Func<long?> _vmSize = MachineMemory.MeasureVmSizeMb;
    readonly Func<(long, long)?> _windowsMemory = MachineMemory.MeasureWindowsMemory;
    readonly Func<long?> _vmHolds = Capacity.MeasureWslVmMemMb;
    readonly Func<Host.Usage?> _host = Admission.MeasureHost;

    public MachineMemoryTests()
    {
        Environment.SetEnvironmentVariable("TMAN_HOME", _home.Path);
        Environment.SetEnvironmentVariable(Runner.ParentIdEnvVar, null);
        // a store without runs/ is no store: the peer would count as unreachable
        Directory.CreateDirectory(Path.Combine(_home.Path, "runs"));
        Directory.CreateDirectory(Path.Combine(_peer.Path, "runs"));
        Capacity.PeerTimeout = TimeSpan.FromSeconds(30);
        MachineMemory.OnWindows = () => false;
        MachineMemory.MeasureVmSizeMb = () => 4 * Gb;
        MachineMemory.MeasureWindowsMemory = () => null;
        Configure("on");
    }

    public void Dispose()
    {
        (MachineMemory.Settings, MachineMemory.OnWindows, MachineMemory.MeasureVmSizeMb, MachineMemory.MeasureWindowsMemory) =
            (_settings, _onWindows, _vmSize, _windowsMemory);
        Capacity.MeasureWslVmMemMb = _vmHolds;
        Admission.MeasureHost = _host;
        Capacity.PeerTimeout = _prevPeerTimeout;
        Environment.SetEnvironmentVariable("TMAN_HOME", _prevHome);
        Environment.SetEnvironmentVariable(Runner.ParentIdEnvVar, _prevParent);
        _home.Dispose();
        _peer.Dispose();
    }

    /// <summary>build4: 32 GB, a 4 GB VM whose queue is 3 GB, 6 GB kept for the user.</summary>
    void Configure(string mode, string vm = "size") => _home.WriteFile("tman.kdl", $$"""
        queue "default" { cores 64; mem "3g" }
        queue "other" { cores 64; mem "3g" }
        user-reserve { mem "6g" }
        physical-host "box" { cores 64; mem "32g"; share "50%"; peer "{{_peer.Path.Replace('\\', '/')}}" }
        scheduler { machine-memory "{{mode}}"; machine-memory-vm "{{vm}}" }
        """);

    /// <summary>What Windows last wrote into its own store.</summary>
    void WindowsSays(long freeMb, long vmMb = 2 * Gb, TimeSpan? ago = null, HostLoad.RunnerMemory? runners = null) =>
        HostLoad.Write(_peer.Path, new HostLoad.Reading(DateTime.UtcNow - (ago ?? TimeSpan.Zero), "windows", 0, 0, 0, 0,
            TotalMb: 32 * Gb, FreeMb: freeMb, VmMb: vmMb, RunnerMem: runners));

    static RunRecord Run(string id, long memMb, bool onPeer, bool admitted = false, string queue = "default", TimeSpan? ago = null, string? runner = null)
    {
        var me = ProcUtil.OwnStart();
        var at = DateTime.UtcNow - (ago ?? TimeSpan.Zero);
        var labels = new SortedDictionary<string, string>();
        if (onPeer) labels["on"] = "peer";
        if (runner is not null) labels["runner"] = runner;
        var r = new RunRecord
        {
            Id = id, Command = "/bin/sh", Args = [], Group = id, State = admitted ? RunState.Running : RunState.Queued, Queue = queue,
            AdmittedCores = 0.1, AdmittedMemMb = memMb, Hold = true, Labels = labels,
            QueuedUtc = at, StartedUtc = at, HeartbeatUtc = DateTime.UtcNow, Arbitrated = true, Cwd = "/tmp",
            Pid = Environment.ProcessId, RunnerPid = Environment.ProcessId, RunnerStartUtc = me.Utc, RunnerStartTicks = me.Ticks,
        };
        if (admitted) r.AdmittedUtc = at;
        Store.Save(r);
        return r;
    }

    static void Pass(string queue = "default") => Assert.Equal(Arbiter.Outcome.Done, Arbiter.Pass(queue, null, Gate));
    static bool Started(RunRecord r) => Store.Load(r.Id)!.AdmittedUtc is not null;
    static string? Why(RunRecord r) => Store.Load(r.Id)!.Waiting?.Gate;

    // ---- the fault

    [Fact]
    public void TheVmsSize_IsCountedOnceAMinute()
    {
        var counts = 0;
        MachineMemory.ForgetVmSizeForTest();
        try
        {
            for (var i = 0; i < 3; i++) Assert.Equal(48_000, MachineMemory.KeptVmSize(() => { counts++; return 48_000; }));
            Assert.Equal(1, counts);
        }
        finally { MachineMemory.ForgetVmSizeForTest(); }
    }

    [Fact]
    public void ASecondWindowsJob_StartsOnTheMachinesMemory_NotOnTheVMs()
    {
        WindowsSays(freeMb: 20 * Gb);
        Run("a001", 2800, onPeer: true, admitted: true);
        var second = Run("a002", 2800, onPeer: true);
        var smoke = Run("a003", 4096, onPeer: true);
        Pass();
        Assert.True(Started(second));
        Assert.True(Started(smoke));
    }

    [Fact]
    public void WorkInTheVM_IsStillJudgedByTheQueue()
    {
        WindowsSays(freeMb: 20 * Gb);
        Run("a001", 2 * Gb, onPeer: false, admitted: true);
        var second = Run("a002", 2 * Gb, onPeer: false);
        Pass();
        Assert.False(Started(second));
    }

    // ---- the account, with the VM at its full size

    [Fact]
    public void TheVM_CountsAtItsFullSize_NotAtWhatItHoldsNow()
    {
        WindowsSays(freeMb: 28 * Gb, vmMb: 1 * Gb);
        // 32 - 6 - 4 = 22
        Run("a001", 12 * Gb, onPeer: true, admitted: true);
        var over = Run("a002", 11 * Gb, onPeer: true);
        Pass();
        Assert.False(Started(over));
    }

    [Fact]
    public void WindowsOwnBookings_ComeOffTheAccount()
    {
        WindowsSays(freeMb: 26 * Gb, vmMb: 4 * Gb);
        var state = State(peerMem: 15 * Gb);
        Assert.Equal(26 * Gb - 6 * Gb - 15 * Gb, MachineMemory.Account(state, "default", DateTime.UtcNow).MemMb);
    }

    static MachineMemory.State State(long peerMem = 0, bool vmByUse = false, long free = 26 * Gb, long vm = 4 * Gb, bool windows = false,
        long guest = 0, params RunRecord[] own) =>
        new(new(Config.Switch.On, vmByUse), windows, null, new(DateTime.UtcNow, 32 * Gb, free, vm), 4 * Gb, 6 * Gb, 64, own, null, peerMem, 0, null, guest);

    // ---- what is free now decides last

    [Fact]
    public void WhatIsFreeNow_KeepsAJobWaiting_WhateverTheAccountSays()
    {
        WindowsSays(freeMb: 10 * Gb, vmMb: 4 * Gb);        // 4 GB beyond the reserve
        var big = Run("a001", 5 * Gb, onPeer: true);
        Pass();
        Assert.False(Started(big));
        Assert.Contains("of this machine's memory", Why(big));
        WindowsSays(freeMb: 12 * Gb, vmMb: 4 * Gb);
        Pass();
        Assert.True(Started(big));
    }

    [Fact]
    public void WhatOnePassStarts_ComesOffWhatWasFreeWhenItBegan()
    {
        WindowsSays(freeMb: 14 * Gb, vmMb: 4 * Gb);        // 8 GB beyond the reserve
        var a = Run("a001", 5 * Gb, onPeer: true, ago: TimeSpan.FromSeconds(3));
        var b = Run("a002", 5 * Gb, onPeer: true);
        Pass();
        Assert.True(Started(a));
        Assert.False(Started(b));
        Pass();                                            // nor in the next one, whose reading is older than the start
        Assert.False(Started(b));
    }

    [Theory]
    [InlineData(1000, 1800)]                               // its runner was seen to hold 1000 of 2800
    [InlineData(4000, 0)]
    public void AJobsBooking_IsStillToCome_LessWhatItsRunnerHolds(long used, long toCome)
    {
        var now = DateTime.UtcNow;
        var job = Run("a001", 2800, onPeer: true, admitted: true, ago: TimeSpan.FromMinutes(5), runner: "win-1");
        Assert.Equal(toCome, MachineMemory.ToCome(job, now, new(now, new() { ["win-1"] = used }), now));
        Assert.Equal(2800, MachineMemory.ToCome(job, now, new(now, new() { ["win-2"] = used }), now));
        Assert.Equal(2800, MachineMemory.ToCome(job, now, new(now - TimeSpan.FromMinutes(5), new() { ["win-1"] = used }), now));
        Assert.Equal(2800, MachineMemory.ToCome(job, job.AdmittedUtc!.Value - TimeSpan.FromSeconds(1), null, now));
    }

    // ---- figures that cannot be read

    [Fact]
    public void WithoutWindowsFigures_AWindowsJobWaitsAndSaysSo_AndWorkInTheVMGoesOn()
    {
        var job = Run("a001", 512, onPeer: true);
        var here = Run("a002", 512, onPeer: false);
        Pass();
        Assert.False(Started(job));
        Assert.Contains("has not reported its free memory", Why(job));
        Assert.True(Started(here));

        WindowsSays(freeMb: 20 * Gb, ago: TimeSpan.FromMinutes(10));
        Pass();
        Assert.False(Started(job));
        Assert.Contains("ago", Why(job));

        WindowsSays(freeMb: 20 * Gb);
        Pass();
        Assert.True(Started(job));
    }

    [Fact]
    public void OnWindows_UnreadableFigures_KeepEverythingWaiting()
    {
        var a = MachineMemory.Account(State(windows: true) with { Unreadable = "no answer", Now = null }, "default", DateTime.UtcNow);
        Assert.NotNull(MachineMemory.Block(new(1, 100), a, 0));
        var inVm = MachineMemory.Account(State() with { Unreadable = "no answer", Now = null }, "default", DateTime.UtcNow);
        Assert.Null(MachineMemory.Block(new(1, 100), inVm, 0));
        Assert.NotNull(MachineMemory.Block(new(1, 100, OnPeer: true), inVm, 0));
    }

    /// <summary>A VM that cannot be read is not a VM that holds nothing: its memory would be given away twice.</summary>
    [Fact]
    public void WhatTheVMHolds_Unread_IsUnknown_OnBothSides()
    {
        HostLoad.Write(_peer.Path, new HostLoad.Reading(DateTime.UtcNow, "windows", 0, 0, 0, 0, TotalMb: 32 * Gb, FreeMb: 20 * Gb));
        var job = Run("a001", 512, onPeer: true);
        Pass();
        Assert.False(Started(job));
        Assert.Contains("what the WSL VM holds", Why(job));

        MachineMemory.OnWindows = () => true;
        MachineMemory.MeasureWindowsMemory = () => (32 * Gb, 20 * Gb);
        Capacity.MeasureWslVmMemMb = () => null;
        Assert.Contains("WSL VM's memory", MachineMemory.Of(Box(_peer.Path), 6 * Gb, null, 8)!.Unreadable);
        Capacity.MeasureWslVmMemMb = () => 0;                                  // none runs: its bookings are not needed
        Assert.Null(MachineMemory.Of(Box(_peer.Path), 6 * Gb, null, 8)!.Unreadable);
    }

    // ---- the most a booking can be

    [Fact]
    public void AWindowsBooking_IsCutToWhatTheMachineCouldEverGive()
    {
        MachineMemory.OnWindows = () => true;
        Capacity.MeasureWslVmMemMb = () => 2 * Gb;
        var queue = new NamedQueue("default", 64, 30 * Gb, TimeSpan.FromHours(1), 1, 512);
        Assert.Equal(30 * Gb, Admission.WithinBudget(new(1, 40 * Gb), queue).MemMb);           // WSL has not said how large its VM is
        HostLoad.Write(Store.Root, new HostLoad.Reading(DateTime.UtcNow, "linux", 0, 0, 0, 0, VmSizeMb: 4 * Gb), HostLoad.PeerFileName);
        Assert.Equal(22 * Gb, Admission.WithinBudget(new(1, 40 * Gb), queue).MemMb);           // 32 - 6 - 4
        Configure("on", vm: "use");
        Assert.Equal(26 * Gb, Admission.WithinBudget(new(1, 40 * Gb), queue).MemMb);
        Configure("observe");
        Assert.Equal(30 * Gb, Admission.WithinBudget(new(1, 40 * Gb), queue).MemMb);
    }

    // ---- what can never fit

    /// <summary>Waits in line as `tman hold --wait` and `tman run` do, for at most <paramref name="timeout"/>.</summary>
    static async Task<(bool Admitted, RunRecord Record)> Claim(string id, long memMb, bool onPeer = true, bool hold = true, bool running = false, double timeout = 1)
    {
        var me = ProcUtil.OwnStart();
        var r = new RunRecord
        {
            Id = id, Command = "/bin/sh", Args = [], Group = id, Hold = hold, HeldRunning = running, Cwd = "/tmp",
            Labels = onPeer ? new() { ["on"] = "peer" } : [], StartedUtc = DateTime.UtcNow, HeartbeatUtc = DateTime.UtcNow,
            Pid = Environment.ProcessId, RunnerPid = Environment.ProcessId, RunnerStartUtc = me.Utc, RunnerStartTicks = me.Ticks,
        };
        var queue = new NamedQueue("default", 64, 3 * Gb, TimeSpan.FromSeconds(timeout), 1, 512);
        var admitted = await Admission.ClaimAdmission(r, queue, new(1, memMb, OnPeer: onPeer), false, null, null, default);
        return (admitted, Store.Load(id)!);
    }

    /// <summary>32 GB less the user's 6 and the VM's 4 is 22: a Windows job's hold of 23 waited out its queue timeout beside an idle machine.</summary>
    [Fact]
    public async Task AHoldLargerThanTheMachineCouldEverGive_IsRefusedAtOnce()
    {
        WindowsSays(freeMb: 28 * Gb);
        var (admitted, r) = await Claim("a001", 23 * Gb);
        Assert.False(admitted);
        Assert.Equal("too-large", JsonReport.EndReason(r));
        Assert.Equal(Runner.ExitStoppedByTman, Runner.ExitCodeFor(r));
        Assert.Contains("needs 23.0GB", r.KillReason);
        Assert.Contains("22.0GB", r.KillReason);
    }

    [Fact]
    public async Task AHoldThatFitsTheIdleMachine_IsNeverRefusedForItsSize()
    {
        WindowsSays(freeMb: 10 * Gb);                      // 4 GB beyond the reserve now, 22 when the user's programs end
        var (admitted, r) = await Claim("a001", 22 * Gb);
        Assert.False(admitted);
        Assert.Equal("queue-timeout", JsonReport.EndReason(r));
    }

    [Fact]
    public async Task AHoldOfWorkThatRuns_IsRecordedWhateverItsSize()
    {
        WindowsSays(freeMb: 28 * Gb);
        Assert.True((await Claim("a001", 23 * Gb, running: true)).Admitted);
    }

    [Theory]
    [InlineData("on", false)]                              // the VM's size is not known, so neither is what is left beside it
    [InlineData("observe", true)]                          // the account only records
    public async Task WhereTheMostIsNotKnown_NothingIsRefusedForItsSize(string mode, bool sizeKnown)
    {
        Configure(mode);
        if (!sizeKnown) MachineMemory.MeasureVmSizeMb = () => null;
        WindowsSays(freeMb: 28 * Gb);
        var (_, r) = await Claim("a001", 23 * Gb);
        Assert.NotEqual("too-large", JsonReport.EndReason(r));
    }

    /// <summary>Counted by use, the VM's own work is on the account too; counted at its size, the queue alone judges it.</summary>
    [Fact]
    public async Task WorkInTheVM_IsRefusedOnlyWhereTheAccountCountsIt()
    {
        WindowsSays(freeMb: 28 * Gb);
        Assert.NotEqual("too-large", JsonReport.EndReason((await Claim("a001", 27 * Gb, onPeer: false)).Record));
        Configure("on", vm: "use");
        Assert.Equal("too-large", JsonReport.EndReason((await Claim("a002", 27 * Gb, onPeer: false)).Record));
    }

    /// <summary>On Windows the VM takes what the account charges for it: nothing while none runs, and an old size is not a size.</summary>
    [Theory]
    [InlineData(2, 0, true)]                               // 32 - 6 - 16: the VM runs and said so just now
    [InlineData(0, 0, false)]                              // WSL was shut down since
    [InlineData(2, 10, false)]                             // it may have been started again smaller
    [InlineData(null, 0, false)]                           // whether one runs could not be read
    public async Task OnWindows_OnlyTheVMsSizeOfNow_RefusesAHold(int? vmHoldsGb, int minutesOld, bool refused)
    {
        MachineMemory.OnWindows = () => true;
        Capacity.MeasureWslVmMemMb = () => vmHoldsGb * Gb;
        HostLoad.Write(Store.Root, new HostLoad.Reading(DateTime.UtcNow.AddMinutes(-minutesOld), "linux", 0, 0, 0, 0, VmSizeMb: 16 * Gb), HostLoad.PeerFileName);
        var (_, r) = await Claim("a001", 20 * Gb, onPeer: false);
        Assert.Equal(refused, JsonReport.EndReason(r) == "too-large");
    }

    /// <summary>A run books no more than the machine could give (<see cref="Admission.WithinBudget"/>); one that joined before that was known is cut in line.</summary>
    [Fact]
    public async Task ARunThatJoinedLarger_IsCutAndStartsAlone()
    {
        WindowsSays(freeMb: 30 * Gb);                      // an idle machine: only the VM's 2 GB are taken
        var (admitted, r) = await Claim("a001", 23 * Gb, hold: false, timeout: 30);
        Assert.True(admitted);
        Assert.Equal(22 * Gb, r.AdmittedMemMb);
    }

    // ---- the VM counted by its use

    /// <summary>What WSL's runs hold is inside what the VM holds, and its page cache is room the VM has already taken.</summary>
    [Fact]
    public void OnWindows_TheVMByUse_GrowsByWhatItsRunsMayStillTake_AndNotByWhatTheyHold()
    {
        var run = Run("a001", 3 * Gb, onPeer: false, admitted: true, ago: TimeSpan.FromMinutes(30));
        (run.Hold, run.CurrentMemMb, run.MemNeedNowMb) = (false, 3 * Gb, 3 * Gb);
        MachineMemory.State S(long guest) => State(windows: true, vmByUse: true, vm: 3 * Gb, guest: guest) with { Peer = [run] };
        // the VM holds 3 GB and that is the run: nothing to come but what the run's own growth says
        var toCome = Measured.ToComeMb(run, DateTime.UtcNow);
        Assert.Equal(26 * Gb - 6 * Gb - Math.Min(1 * Gb, toCome), MachineMemory.Account(S(3 * Gb), "default", DateTime.UtcNow).FreeMb);
        // 2 GB of the 3 are page cache: the VM reuses them first
        var hold = Run("a002", 2 * Gb, onPeer: false, admitted: true);
        Assert.Equal(20 * Gb, MachineMemory.Account(S(1 * Gb) with { Peer = [hold] }, "default", DateTime.UtcNow).FreeMb);
        // and a hold WSL took for work on Windows is no work in the VM
        var forHere = Run("a003", 2 * Gb, onPeer: true, admitted: true);
        Assert.Equal(32 * Gb - 6 * Gb - 3 * Gb - 2 * Gb, MachineMemory.Account(S(1 * Gb) with { Peer = [forHere], PeerHereMemMb = 2 * Gb, Now = new(DateTime.UtcNow, 32 * Gb, 32 * Gb, 3 * Gb) },
            "default", DateTime.UtcNow).MemMb);
    }

    [Fact]
    public void WithTheVMCountedByUse_WorkOnBothSidesIsOneSum()
    {
        var vmRun = Run("a001", 3 * Gb, onPeer: false, admitted: true);
        var winRun = Run("a002", 5 * Gb, onPeer: true, admitted: true);
        var s = State(vmByUse: true, vm: 2 * Gb, guest: 2 * Gb, own: [vmRun, winRun]);
        var a = MachineMemory.Account(s, "default", DateTime.UtcNow);
        Assert.True(a.CountsAll);
        // the queue's own bookings are the queue's to count, so the account leaves them in
        Assert.True(a.MemMb <= 26 * Gb);
        Assert.NotNull(MachineMemory.Block(new(1, a.FreeMb + 1), a, 0));   // VM work too waits for the machine's free memory
        Assert.Null(MachineMemory.Block(new(1, a.FreeMb), a, 0));
    }

    [Fact]
    public void ARunPastItsBooking_CountsWithWhatItHolds()
    {
        var r = Run("a001", 1 * Gb, onPeer: false, admitted: true, queue: "other", ago: TimeSpan.FromMinutes(30));
        var before = MachineMemory.Account(State(vmByUse: true, vm: 0, free: 40 * Gb, own: [r]), "default", DateTime.UtcNow);
        r.Hold = false;
        r.CurrentMemMb = 6 * Gb;
        var after = MachineMemory.Account(State(vmByUse: true, vm: 0, free: 40 * Gb, own: [r]), "default", DateTime.UtcNow);
        Assert.True(after.MemMb < before.MemMb, $"{after.MemMb} < {before.MemMb}");
    }

    // ---- off and observe

    [Theory]
    [InlineData("off")]
    [InlineData("observe")]
    public void OffAndObserve_ChangeNoAdmission(string mode)
    {
        Configure(mode);
        WindowsSays(freeMb: 20 * Gb);
        Run("a001", 2800, onPeer: true, admitted: true);
        var second = Run("a002", 2800, onPeer: true);
        Pass();
        Assert.False(Started(second));
        var log = Path.Combine(_home.Path, Measured.LogName);
        var said = File.Exists(log) && File.ReadAllText(log).Contains("machine-would-start");
        Assert.Equal(mode == "observe", said);
    }

    [Fact]
    public void Observe_LogsAStartTheMachineWouldRefuse()
    {
        Configure("observe");
        WindowsSays(freeMb: 6 * Gb);
        var job = Run("a001", 1 * Gb, onPeer: true);
        Pass();
        Assert.True(Started(job));
        Assert.Contains("machine-would-wait", File.ReadAllText(Path.Combine(_home.Path, Measured.LogName)));
    }

    // ---- a start past the bookings, by the measured room (A10)

    /// <summary>
    /// The account only watches and measured admission is on. A run that books 2.8 GB of the 3 GB queue and has needed 0.5 so far leaves about 1.5 GB
    /// of the VM really free: a second run of 1 GB fits that room, and not the bookings.
    /// </summary>
    RunRecord ARoomWithoutBookings(string mode = "observe", int cores = 8)
    {
        _home.WriteFile("tman.kdl", $$"""
            queue "default" { cores {{cores}}; mem "3g" }
            user-reserve { mem "6g" }
            physical-host "box" { cores {{cores}}; mem "32g"; share "50%"; peer "{{_peer.Path.Replace('\\', '/')}}" }
            scheduler { machine-memory "{{mode}}"; machine-memory-vm "use"; measured "on"; young-charge "on"; pressure "observe"; floor "observe" }
            """);
        Admission.MeasureHost = () => new Host.Usage(1, 500);
        PressureState.Write(new PressureState { AtUtc = DateTime.UtcNow, Busy = [new(DateTime.UtcNow.AddSeconds(-80), 0), new(DateTime.UtcNow, 0)] });
        var booked = Run("a001", 2800, onPeer: false, admitted: true, ago: TimeSpan.FromMinutes(10));
        (booked.Hold, booked.MemNeedMb, booked.MemNeedNowMb, booked.CurrentMemMb) = (false, 500, 500, 500);
        Store.Save(booked);
        var next = Run("b001", 1000, onPeer: false, ago: TimeSpan.FromMinutes(1));
        next.Hold = false;
        Store.Save(next);
        return next;
    }

    /// <summary>What `tman queue` says of a run that would arrive now, were <paramref name="but"/> not in line.</summary>
    static QueueReport.Snapshot Probe(long memMb, RunRecord but) =>
        QueueReport.Take(Config.Queue("default"), [.. Store.LoadLive().Where(r => r.Id != but.Id)], 0.1, memMb, DateTime.UtcNow, surface: Capacity.Current());

    [Theory]
    [InlineData("observe", 20, 0, true)]
    [InlineData("observe", 7, 0, false)]                   // 1 GB beyond the user's reserve, and the VM may still grow by more
    [InlineData("observe", 20, 10, false)]                 // no fresh figure: not known is not free
    [InlineData("on", 20, 0, true)]
    [InlineData("on", 7, 0, false)]
    [InlineData("on", 20, 10, false)]                      // work in the VM goes on by its queue then, which does not hold this one
    public void AStartByMeasuredRoom_AlsoFitsTheMachinesMemory_WhetherItsAccountWatchesOrDecides(string mode, int windowsFreeGb, int minutesOld, bool starts)
    {
        var next = ARoomWithoutBookings(mode);
        WindowsSays(freeMb: windowsFreeGb * Gb, ago: TimeSpan.FromMinutes(minutesOld));
        // the report says of a run that would arrive now what a pass does with one that waits alone
        Assert.Equal(starts, Probe(1000, but: next).AdmitsProbe);
        Pass();
        Assert.Equal(starts, Started(next));
    }

    /// <summary>What may pass a waiter is judged for a start by the bookings as it always was: the machine's memory is asked of starts past them only.</summary>
    [Fact]
    public void AStartTheBookingsAllow_PassesAWaiterTheMachineDoesNotHold_AsBefore()
    {
        var next = ARoomWithoutBookings();
        // never projected to end, so only the measured room says when the reserver ahead could start: beside it, the small one costs it nothing
        var booked = Store.Load("a001")!;
        booked.Service = true;
        Store.Save(booked);
        var ahead = Run("a002", 900, onPeer: false, ago: TimeSpan.FromMinutes(2));
        (ahead.Hold, ahead.Reserve) = (false, true);
        Store.Save(ahead);
        next.AdmittedMemMb = 200;
        Store.Save(next);
        WindowsSays(freeMb: 6 * Gb);
        Pass();
        Assert.False(Started(ahead));
        Assert.True(Started(next));
    }

    /// <summary>The report lets a run in by either door, as a pass does: a young CI job's hold keeps the measured room from it, and not the bookings.</summary>
    [Fact]
    public void TheReport_AdmitsWhatTheBookingsAllow_WhereTheMeasuredRoomKeepsAPlace()
    {
        var next = ARoomWithoutBookings();
        WindowsSays(freeMb: 20 * Gb);
        var job = Run("a002", 2900, onPeer: false, ago: TimeSpan.FromMinutes(2));
        (job.Labels!["kind"], job.Labels["job"]) = ("ci", "test-build");
        Store.Save(job);
        Assert.True(Probe(200, but: next).AdmitsProbe);
        Assert.False(Probe(1000, but: next).AdmitsProbe);
        next.AdmittedMemMb = 200;
        Store.Save(next);
        Pass();
        Assert.True(Started(next));
    }

    /// <summary>
    /// A start held to the cores that are free takes the whole of its memory, so it leaves a waiting CI job its start as any other does. The job waits
    /// for cores; when the first run ends there is room for both, and Windows' memory holds one of the two or both.
    /// </summary>
    [LinuxTheory("nothing is admitted capped on macOS, and the pass identifies runners through /proc")]
    [InlineData(900, false)]
    [InlineData(4000, true)]
    public void AStartHeldToFewerCores_LeavesAWaitingJobItsPlaceInWindowsMemory(long machineFreeMb, bool starts)
    {
        // a machine this test runs on has at least four cores, and the queue is never larger than the machine
        var next = ARoomWithoutBookings(cores: 4);
        Admission.MeasureHost = () => new Host.Usage(2.5, 500);
        PressureState.Write(new PressureState { AtUtc = DateTime.UtcNow, Busy = [new(DateTime.UtcNow.AddSeconds(-80), 2.5), new(DateTime.UtcNow, 2.5)] });
        var first = Store.Load("a001")!;
        (first.AdmittedCores, first.CurrentCores) = (2.5, 2.5);
        first.Prediction = new() { Key = "k", Source = "key", Runs = 9, MemMb = 500, RestPeakMb = [500], Cores = 2.5, MedianWallSeconds = 1200, WallSeconds = 1200 };
        Store.Save(first);
        var job = Run("a002", 600, onPeer: false, ago: TimeSpan.FromMinutes(2));
        (job.Labels!["kind"], job.Labels["job"], job.AdmittedCores) = ("ci", "test-build", 2.5);
        Store.Save(job);
        (next.AdmittedCores, next.AdmittedMemMb) = (3, 600);
        Store.Save(next);
        QueueReport.Snapshot Asked() => QueueReport.Take(Config.Queue("default"), [.. Store.LoadLive().Where(r => r.Id != next.Id)], 3, 600, DateTime.UtcNow, surface: Capacity.Current());
        WindowsSays(freeMb: 20 * Gb);
        WindowsSays(freeMb: 20 * Gb - Asked().Machine!.FreeMb + machineFreeMb);
        Assert.Equal(machineFreeMb, Asked().Machine!.FreeMb);

        Assert.Equal(starts ? (double?)1.5 : null, Asked().CappedProbeCores);
        Pass();
        Assert.False(Started(job));
        Assert.Equal(starts, Started(next));
        if (starts) Assert.Equal(1.5, Store.Load(next.Id)!.CappedAtCores!.Value, 2);
    }

    /// <summary>
    /// A machine of 3 cores, 2.2 of them booked by work that uses <paramref name="busy"/>. In line: a run of 2 cores and 900 MB, one of 1.8 cores and
    /// 200 MB, and a hold that reserves the queue. No run has a history. No booking fits, at fewer cores neither: 0.8 cores are under each one's half.
    /// Three cores, because the queue is never larger than the machine and the smallest one CI tests on (macOS on arm64) has three.
    /// </summary>
    (RunRecord Head, RunRecord Small, RunRecord Reserver) ALineBesideIdleCores(double busy, long machineFreeMb)
    {
        var small = ARoomWithoutBookings(cores: 3);
        Admission.MeasureHost = () => new Host.Usage(busy, 500);
        PressureState.Write(new PressureState { AtUtc = DateTime.UtcNow, Busy = [new(DateTime.UtcNow.AddSeconds(-80), busy), new(DateTime.UtcNow, busy)] });
        var first = Store.Load("a001")!;
        (first.AdmittedCores, first.CurrentCores, first.AdmittedMemMb) = (2.2, busy, 1000);
        Store.Save(first);
        var head = Run("a002", 900, onPeer: false, ago: TimeSpan.FromMinutes(2));
        (head.Hold, head.AdmittedCores) = (false, 2);
        Store.Save(head);
        (small.AdmittedCores, small.AdmittedMemMb) = (1.8, 200);
        Store.Save(small);
        var reserver = Run("c001", 2900, onPeer: false, ago: TimeSpan.FromSeconds(30));
        (reserver.AdmittedCores, reserver.Reserve) = (2, true);
        Store.Save(reserver);
        WindowsSays(freeMb: 20 * Gb);
        WindowsSays(freeMb: 20 * Gb - Report().Machine!.FreeMb + machineFreeMb);
        Assert.InRange(Report().Machine!.FreeMb, machineFreeMb - 50, machineFreeMb + 50);
        return (head, small, reserver);
    }

    static QueueReport.Snapshot Report() => QueueReport.Take(Config.Queue("default"), Store.LoadLive(), null, null, DateTime.UtcNow, surface: Capacity.Current());

    /// <summary>
    /// Four cores idle and nothing starts (a machine of 6 cores, 2026-12-29): Windows' memory held none of the first runs in line, then a smaller one behind them.
    /// With that memory the head starts, at fewer cores where some are missing, with no history and a reservation behind it: neither keeps it waiting.
    /// </summary>
    [LinuxTheory("nothing is admitted capped on macOS, and the pass identifies runners through /proc")]
    [InlineData(0.4, 4000, 2.0, false)]                    // all its cores last
    [InlineData(1.2, 4000, 2.0, false)]                    // 0.2 cores short: nine tenths are enough
    [InlineData(1.4, 4000, 1.6, false)]                    // 0.4 cores short
    [InlineData(0.4, 500, null, true)]                     // Windows' memory holds the small one only
    [InlineData(1.2, 500, null, true)]
    [InlineData(0.4, 100, null, false)]                    // and neither of them
    public void WithCoresIdle_TheMachinesMemoryAloneKeepsTheHeadWaiting(double busy, long machineFreeMb, double? headCores, bool smallStarts)
    {
        var (head, small, reserver) = ALineBesideIdleCores(busy, machineFreeMb);
        Pass();
        Assert.Equal(headCores, Started(head) ? Store.Load(head.Id)!.AdmittedCores : null);
        Assert.Equal(smallStarts, Started(small));
        Assert.False(Started(reserver));
    }

    [Theory]
    [InlineData(4000, true)]
    [InlineData(100, false)]
    public void TheReportExpectsNoStartNow_OfWhatTheMachinesMemoryKeepsWaiting(long machineFreeMb, bool now)
    {
        var (head, _, _) = ALineBesideIdleCores(0.4, machineFreeMb);
        using var json = System.Text.Json.JsonDocument.Parse(QueueReport.Json([Report()], new Dictionary<string, string>(), DateTime.UtcNow));
        var said = json.RootElement.GetProperty("queues")[0].GetProperty("waiting").EnumerateArray().Single(w => w.GetProperty("id").GetString() == head.Id).GetProperty("expectedStartInSeconds");
        Assert.Equal(now, said.ValueKind == System.Text.Json.JsonValueKind.Number && said.GetDouble() <= 1);
        // and of a run that is only asked about: 2 cores and 900 MB, behind nobody
        var alone = QueueReport.Take(Config.Queue("default"), [Store.Load("a001")!], 2, 900, DateTime.UtcNow, surface: Capacity.Current());
        Assert.Equal(now, alone.ProbeStart is { } at && at <= DateTime.UtcNow);
    }

    [Theory]
    [InlineData(0.4, "needs 900MB of this machine's memory; ")]
    [InlineData(1.2, "needs 900MB of this machine's memory; ")]   // 0.2 cores short
    [InlineData(1.4, "short of cores: needs 2, 1.6 of 3 free; ")]
    public void ARunTheMachinesMemoryKeepsWaiting_IsToldSo(double busy, string starts)
    {
        var (head, _, _) = ALineBesideIdleCores(busy, machineFreeMb: 100);
        Pass();
        Assert.False(Started(head));
        var why = WaitReason.Of(Report(), Store.Load(head.Id)!, Capacity.Current(), DateTime.UtcNow);
        Assert.StartsWith(starts, why);
        Assert.Contains("needs 900MB of this machine's memory; ", why);
    }

    [Theory]
    [InlineData(true, 0, true, true)]
    [InlineData(true, 1000, true, false)]                  // what starts beside it takes the same memory
    [InlineData(true, 1000, false, true)]                  // or none of it, where the account does not count work in the VM
    [InlineData(false, 0, false, true)]                    // nor this work itself
    public void AStartBesideAnother_CountsOnlyWhatTheAccountCounts(bool onPeer, long besideMb, bool besideOnPeer, bool holds)
    {
        var account = new HostAccount(4, 8000, CountsAll: false, FreeMb: 1500);
        Assert.Equal(holds, MachineMemory.HoldsUnbooked(new(1, 1000, OnPeer: onPeer), account, known: true, 0, new(1, besideMb, OnPeer: besideOnPeer)));
    }

    [Fact]
    public void AnAccountThatCouldNotBeRead_LeavesNoRoomForWhatNobodyBooked()
    {
        var c = new Admission.AdmissionCost(1, 1000);
        Assert.True(MachineMemory.HoldsUnbooked(c, null, known: true, 0));                      // no account here at all
        Assert.False(MachineMemory.HoldsUnbooked(c, null, known: false, 0));                    // there is one, and reading it failed
        Assert.False(MachineMemory.HoldsUnbooked(c, new HostAccount(4, 0, CountsAll: true, "no reading"), known: true, 0));
    }

    [Fact]
    public void AStartTheBookingsAllow_IsNotHeldByAnAccountThatOnlyWatches()
    {
        var next = ARoomWithoutBookings();
        next.AdmittedMemMb = 200;
        Store.Save(next);
        WindowsSays(freeMb: 5 * Gb);
        Pass();
        Assert.True(Started(next));
    }

    [Theory]
    [InlineData(true, false)]                              // a CI job that waits before it keeps its start from the first minute
    [InlineData(false, true)]                              // any other young waiter is passed as before
    public void AStartByMeasuredRoom_DoesNotDelayAWaitingCiJob(bool ciJob, bool starts)
    {
        var next = ARoomWithoutBookings();
        WindowsSays(freeMb: 20 * Gb);
        var waiting = Run("a002", 2500, onPeer: false, ago: TimeSpan.FromMinutes(2));
        if (ciJob) (waiting.Labels!["kind"], waiting.Labels["job"]) = ("ci", "test-build");
        Store.Save(waiting);
        Pass();
        Assert.False(Started(waiting));
        Assert.Equal(starts, Started(next));
    }

    /// <summary>What observe records of one waiter changes nothing for the next: both start, as with the switch off.</summary>
    [Fact]
    public void Observe_StartsEveryWaiterThatOffWould()
    {
        Configure("observe");
        WindowsSays(freeMb: 6 * Gb);
        WindowsKeeps(1, 10 * Gb, Twenty);
        RunRecord[] waiting = [Run("a001", 1 * Gb, onPeer: true), Run("a002", 1 * Gb, onPeer: false), Run("a003", 512, onPeer: true)];
        Pass();
        Assert.All(waiting, w => Assert.True(Started(w)));
    }

    // ---- the lock both surfaces share

    static PhysicalHost Box(string peer) => new("box", 64, 32 * Gb, 0.5, peer);

    [Fact]
    public void TheSharedLock_IsBusyWhileTheOtherSideHoldsIt()
    {
        using var other = new FileStream(Path.Combine(_peer.Path, MachineGate.FileName), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        using (var refused = MachineGate.Claim(Box(_peer.Path), TimeSpan.FromMilliseconds(50))) Assert.True(refused.Busy);
        other.Dispose();
        using var got = MachineGate.Claim(Box(_peer.Path), Gate);
        Assert.True(got.Held);
        using var again = MachineGate.Claim(Box(_peer.Path), TimeSpan.FromMilliseconds(50));
        Assert.True(again.Busy);
    }

    [Fact]
    public void ARunThatMovesHere_LearnsWhomEitherSideKeepsRoomFor_OrThatNobodyCanSay()
    {
        var now = DateTime.UtcNow;
        Assert.Empty(MachineGate.KeptLines(null, now)!);
        using (var gate = MachineGate.Claim(Box(_peer.Path), Gate)) gate.Reserve(new MachineGate.Keep(now, now.AddMinutes(-18), 4, 1000, false, "kept", "other"), "other", now);
        Assert.Equal([now.AddMinutes(-18)], MachineGate.KeptLines(Box(_peer.Path), now));
        Assert.Empty(MachineGate.KeptLines(Box(_peer.Path), now + HostLoad.Fresh * 2)!);   // whoever kept it is gone
        using var other = MachineGate.Claim(Box(_peer.Path), Gate);
        Assert.Null(MachineGate.KeptLines(Box(_peer.Path), now));
    }

    [Fact]
    public void APassThatCannotGetTheLock_StartsNothingAndStaysOwed()
    {
        WindowsSays(freeMb: 20 * Gb);
        var job = Run("a001", 512, onPeer: true);
        using var other = new FileStream(Path.Combine(_peer.Path, MachineGate.FileName), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        Assert.Equal(Arbiter.Outcome.GateBusy, Arbiter.Pass("default", null, TimeSpan.FromMilliseconds(50)));
        Assert.False(Started(job));
    }

    [Fact]
    public void AMissingStore_MakesTheLockUnreachable_AndNothingIsCreatedThere()
    {
        var missing = Path.Combine(_peer.Path, "not", "mounted");
        using var gate = MachineGate.Claim(Box(missing), Gate);
        Assert.False(gate.Held);
        Assert.False(gate.Busy);
        Assert.NotNull(gate.Unreachable);
        Assert.False(Directory.Exists(missing));
    }

    /// <summary>Taken for the other side's pass, a file this user may not write would keep every queue waiting and name no reason.</summary>
    [Fact]
    public void ALockThatMayNotBeWritten_IsUnreachable_NotBusy()
    {
        File.WriteAllText(LockFile, "");
        File.SetAttributes(LockFile, FileAttributes.ReadOnly);
        try
        {
            if (Environment.IsPrivilegedProcess && !OperatingSystem.IsWindows()) return;     // root writes it all the same
            using (var gate = MachineGate.Claim(Box(_peer.Path), TimeSpan.FromMilliseconds(50)))
            {
                Assert.False(gate.Busy);
                Assert.Contains("could not be opened", gate.Unreachable);
            }
            WindowsSays(freeMb: 20 * Gb);
            var (job, here) = (Run("a001", 512, onPeer: true), Run("a002", 512, onPeer: false));
            Assert.Equal(Arbiter.Outcome.Done, Arbiter.Pass("default", null, TimeSpan.FromMilliseconds(50)));
            Assert.False(Started(job));
            Assert.Contains("could not be opened", Why(job));
            Assert.True(Started(here));
        }
        finally { File.SetAttributes(LockFile, FileAttributes.Normal); }
    }

    /// <summary>The limit passes while a refused open is being judged: the lock is not given up as busy before the file's rights were looked at.</summary>
    [Fact]
    public void ALockThatMayNotBeWritten_IsUnreachable_WhenTheWaitEndsWithinARound()
    {
        File.WriteAllText(LockFile, "");
        File.SetAttributes(LockFile, FileAttributes.ReadOnly);
        try
        {
            if (Environment.IsPrivilegedProcess && !OperatingSystem.IsWindows()) return;     // root writes it all the same
            var readings = 0;
            using var gate = MachineGate.Claim(Box(_peer.Path), TimeSpan.FromMilliseconds(50), () => TimeSpan.FromMilliseconds(readings++ == 0 ? 49 : 51));
            Assert.False(gate.Busy);
            Assert.Contains("could not be opened", gate.Unreachable);
        }
        finally { File.SetAttributes(LockFile, FileAttributes.Normal); }
    }

    [Fact]
    public void AnAdmission_IsInTheReadingTheOtherSideGets_BeforeTheLockIsGivenBack()
    {
        WindowsSays(freeMb: 20 * Gb);
        Run("a001", 2800, onPeer: true);
        Pass();
        Assert.Equal(2800, HostLoad.Read(_peer.Path, HostLoad.PeerFileName)!.ForPeerMemMb);
    }

    /// <summary>
    /// A first pass has no CPU reading. The bookings go out all the same where the machine keeps one account, and what is not known of the host
    /// is not read as an idle host, by the peer or by this surface's next pass.
    /// </summary>
    [Fact]
    public void BookingsSentWithoutAMeasurement_SaySo_AndTheirHostCountsAsUnknown()
    {
        var measure = HostLoad.Measure;
        var peerStore = HostLoad.PeerStore;
        try
        {
            HostLoad.PeerStore = () => null;
            HostLoad.Measure = () => null;
            var mine = Run("a001", 512, onPeer: false, admitted: true);
            var now = DateTime.UtcNow;
            HostLoad.Publish([mine], now);
            var sent = HostLoad.Read(Store.Root)!;
            Assert.True(sent.HostUnknown);
            Assert.Equal(512, sent.BookedMemMb);
            Assert.Null(HostLoad.Unattributed(sent, now, null));

            HostLoad.Measure = () => new Host.Usage(3, 2048);
            HostLoad.Publish([mine], now);
            HostLoad.Measure = () => null;
            HostLoad.Publish([], now.AddSeconds(30));                           // the measurement is fresh: it stays, the bookings do not
            sent = HostLoad.Read(Store.Root)!;
            Assert.Null(sent.HostUnknown);
            Assert.Equal((3.0, 2048L, 0L), (sent.HostCores, sent.HostMemMb, sent.BookedMemMb));
            Assert.Equal((now, now.AddSeconds(30), "on"), (sent.MeasuredAt, sent.At, sent.MachineMemory));
            HostLoad.Publish([], now.AddSeconds(100));
            Assert.Equal(now, HostLoad.Read(Store.Root)!.MeasuredAt);           // it keeps its age, however often it is sent on
            HostLoad.Publish([], now.AddSeconds(150));
            Assert.True(HostLoad.Read(Store.Root)!.HostUnknown);

            Configure("observe");
            var last = HostLoad.Read(Store.Root)!.At;
            HostLoad.Publish([mine], now.AddMinutes(3));
            Assert.Equal(last, HostLoad.Read(Store.Root)!.At);               // as before the shared account: no measurement, no reading
        }
        finally { (HostLoad.Measure, HostLoad.PeerStore) = (measure, peerStore); }
    }

    /// <summary>Windows seen from a session that cannot reach WSL's store: WSL's bookings are what WSL last sent.</summary>
    [Fact]
    public void BookingsSentBeforeTheOtherSideLastAdmitted_AreNotJudgedBy()
    {
        var at = new DateTime(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc);
        using (var wsl = MachineGate.Claim(Box(_peer.Path), Gate)) Assert.True(wsl.Announce(at));
        MachineMemory.OnWindows = () => true;
        File.Copy(Path.Combine(_peer.Path, MachineGate.FileName), Path.Combine(Store.Root, MachineGate.FileName), overwrite: true);
        using var gate = MachineGate.Claim(Box(_peer.Path), Gate);
        Assert.True(gate.Held);
        Capacity.Surface Sent(DateTime when, IReadOnlyList<RunRecord>? runs = null) => new(null, Box(_peer.Path),
            new Capacity.PeerReading(_peer.Path, true, 0, 0, null, null, new HostLoad.Reading(when, "linux", 0, 0, 0, 0), Runs: runs), 8, 8 * Gb)
            { Machine = State() };
        Assert.Contains("since it last sent", gate.Judge(Sent(at)).Machine!.Unreadable);
        Assert.Null(gate.Judge(Sent(at.AddMilliseconds(1))).Machine!.Unreadable);
        Assert.Null(gate.Judge(Sent(at, runs: [])).Machine!.Unreadable);      // its records were read themselves
        // and what Windows writes leaves WSL's time as it was
        Assert.True(gate.Announce(at.AddMinutes(1)));
        Assert.Contains("since it last sent", gate.Judge(Sent(at)).Machine!.Unreadable);
    }

    [Fact]
    public void AnAdmittingPass_SaysSoInTheLock_BeforeTheReadingItSends()
    {
        WindowsSays(freeMb: 20 * Gb);
        Run("a001", 2800, onPeer: true);
        Pass();
        var said = File.ReadAllLines(Path.Combine(_peer.Path, MachineGate.FileName)).Single(l => l.StartsWith("wsl="));
        Assert.InRange(long.Parse(said[4..]), 1, HostLoad.Read(_peer.Path, HostLoad.PeerFileName)!.At.Ticks - 1);
    }

    // ---- cores, the line and the report

    static NamedQueue Vm(double cores, HostAccount machine) => new("default", cores, 14 * Gb, TimeSpan.FromHours(1), 1, 512) { Machine = machine, PeerBusy = true };

    // ---- a fault in the account

    static string Faults(TempDir home) => File.Exists(Path.Combine(home.Path, "measured.jsonl"))
        ? string.Join('\n', File.ReadAllLines(Path.Combine(home.Path, "measured.jsonl")).Where(l => l.Contains("\"fault\"") && l.Contains("\"machine-memory\""))) : "";

    /// <summary>Observe is the default of every machine with two surfaces: a fault there must not end the pass.</summary>
    [Fact]
    public void AFaultWhileOnlyWatching_StartsWhatOffWould_AndIsLoggedOnce()
    {
        Configure("observe");
        WindowsSays(freeMb: 20 * Gb);
        MachineMemory.MeasureVmSizeMb = () => throw new InvalidOperationException("broken");
        var a = Run("a001", 2 * Gb, onPeer: false);
        Pass();
        Assert.True(Started(a));
        Run("a002", 2 * Gb, onPeer: false);
        Pass();
        Assert.Contains("broken", Faults(_home));
        Assert.DoesNotContain('\n', Faults(_home));
    }

    [Fact]
    public void AFaultInTheAccountThatDecides_KeepsWindowsJobsWaiting_AndSaysSo_WhileTheVMsWorkGoesOn()
    {
        WindowsSays(freeMb: 20 * Gb);
        MachineMemory.MeasureVmSizeMb = () => throw new InvalidOperationException("broken");
        var windows = Run("a001", 1 * Gb, onPeer: true);
        var inside = Run("a002", 1 * Gb, onPeer: false);
        Pass();
        Assert.False(Started(windows));
        Assert.Contains("InvalidOperationException", Why(windows));
        Assert.True(Started(inside));
    }

    /// <summary>What a writer other than tman left in the file: a reading whose runners carry no figures.</summary>
    [Theory]
    [InlineData("observe")]
    [InlineData("on")]
    public void RunnersWithoutFigures_CountAsNotSeen(string mode)
    {
        Configure(mode);
        WindowsSays(freeMb: 20 * Gb, runners: new(DateTime.UtcNow, null!));
        Run("a001", 2 * Gb, onPeer: true, admitted: true, ago: TimeSpan.FromMinutes(5), runner: "win-1");
        var next = Run("a002", 1 * Gb, onPeer: true);
        Pass();
        Assert.True(Started(next));
        Assert.Equal("", Faults(_home));
    }

    /// <summary>16 cores with 2 for the user: another queue's holds have 10, so 8 more do not fit, though the run is alone in its own queue.</summary>
    [Theory]
    [InlineData(false, 8, false)]
    [InlineData(false, 4, true)]
    [InlineData(true, 8, true)]                            // a service never ends: a run larger than what it leaves would wait for ever
    public void ARunAloneInItsQueue_IsNotAloneOnTheMachine(bool service, double cores, bool fits)
    {
        var other = Run("a001", 1 * Gb, onPeer: false, admitted: true, queue: "other");
        (other.AdmittedCores, other.Hold, other.Service) = (10, !service, service);
        var state = State(own: other) with { Cores = 14 };
        var queue = new NamedQueue("default", 14, 14 * Gb, TimeSpan.FromHours(1), 1, 512);
        var judged = Capacity.OnTheMachine(queue, queue, new Capacity.Surface(null, null, null, 14, 26 * Gb) { Machine = state }, state);
        Assert.Equal(fits, Admission.Fits(new(cores, 1 * Gb), [], judged));
        Assert.Equal(fits, Admission.FitsBesideOutside(new(cores, 1 * Gb), new(0, 0), judged));
    }

    /// <summary>A container there and a job in this surface's other queue: the job is what the run waits for, and the container is not blamed for it.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ARunHeldByAnotherQueueHere_IsNotSaidToWaitForTheOtherSurface(bool jobHere)
    {
        var container = Run("c001", 1 * Gb, onPeer: false);
        (container.AdmittedCores, container.AdmittedMemMb, container.Hold) = (1, 1 * Gb, true);
        container.Labels = new SortedDictionary<string, string> { ["kind"] = "container" };
        var other = Run("a001", 1 * Gb, onPeer: false, admitted: true, queue: "other");
        other.AdmittedCores = 1;
        var state = State(peerMem: 1 * Gb, own: jobHere ? [other] : []) with { Cores = 13 };
        var surface = new Capacity.Surface(null, null, new Capacity.PeerReading("/peer", true, 1, 1 * Gb, null, null, Runs: [container]), 13, 25 * Gb) { Machine = state };
        var queue = new NamedQueue("default", 14, 14 * Gb, TimeSpan.FromHours(1), 1, 512);
        var judged = Capacity.Effective(queue, surface);
        Assert.Equal(jobHere, judged.PeerBusy);
        Assert.Equal(!jobHere, Admission.Fits(new(20, 1 * Gb), [], judged));
        Assert.Null(Capacity.HeldByPeer(new(20, 1 * Gb), [], judged, queue, surface));
    }

    [Fact]
    public void WithoutWindowsFigures_OtherQueuesCoresStillComeOff()
    {
        var other = Run("a001", 1 * Gb, onPeer: false, admitted: true, queue: "other");
        other.AdmittedCores = 10;
        var account = MachineMemory.Account(State(own: other) with { Cores = 14, Unreadable = "no answer" }, "default", DateTime.UtcNow);
        Assert.Equal((4, "no answer"), (account.Cores, account.Unreadable));
    }

    /// <summary>beagle-ab2: 8 cores with 2 kept for the user, and a VM that would see all 8.</summary>
    [Fact]
    public void Cores_AreOneSumOverBothSides_HoweverManyTheVMHas()
    {
        var queue = Vm(6, new HostAccount(6, 20 * Gb, CountsAll: true, FreeMb: 20 * Gb));
        var windows = new Admission.AdmissionCost(4, 1 * Gb, OnPeer: true);
        Assert.True(Admission.Fits(new(2, 1 * Gb), [windows], queue));
        Assert.False(Admission.Fits(new(2.5, 1 * Gb), [windows], queue));
        Assert.False(Admission.Fits(windows, [new(2.5, 1 * Gb)], queue));
    }

    /// <summary>Two queues of 6 cores on a machine with 6 to give admitted 12.</summary>
    [Fact]
    public void Cores_AreOneSumOverThisSidesQueuesToo()
    {
        var other = Run("a001", 1 * Gb, onPeer: true, admitted: true, queue: "other");
        (other.AdmittedCores, other.Hold) = (4, false);
        var a = MachineMemory.Account(State(own: other) with { Cores = 6 }, "default", DateTime.UtcNow);
        Assert.Equal((2.0, 6.0), (a.Cores, a.ReachCores));                         // the run ends, so its cores come back
        other.Hold = true;
        a = MachineMemory.Account(State(own: other) with { Cores = 6 }, "default", DateTime.UtcNow);
        Assert.Equal((2.0, 2.0), (a.Cores, a.ReachCores));
        Assert.Equal(6, MachineMemory.Account(State(own: other) with { Cores = 6 }, "other", DateTime.UtcNow).Cores);   // its own queue counts it
    }

    [Fact]
    public void TheVMsOwnCores_BoundOnlyWhatRunsInIt()
    {
        var queue = Vm(4, new HostAccount(10, 20 * Gb, CountsAll: true, FreeMb: 20 * Gb));
        Admission.AdmissionCost[] vmFull = [new(4, 1 * Gb)];
        Assert.True(Admission.Fits(new(6, 1 * Gb, OnPeer: true), vmFull, queue));
        Assert.False(Admission.Fits(new(1, 1 * Gb), vmFull, queue));
    }

    /// <summary>12 GB beyond the reserve, 10 of it booked in another queue by a run that ends; a job of 8 GB drains this queue.</summary>
    (RunRecord Other, RunRecord Big) ABigJobBehindAnotherQueuesRun()
    {
        WindowsSays(freeMb: 18 * Gb, vmMb: 4 * Gb);
        var other = Run("a000", 10 * Gb, onPeer: true, admitted: true, queue: "other", ago: TimeSpan.FromMinutes(1));
        other.Hold = false;
        Store.Save(other);
        return (other, Run("a001", 8 * Gb, onPeer: true, ago: TimeSpan.FromMinutes(25)));
    }

    /// <summary>INV-S2: a big job held up by our own work in another queue is still the one later work waits behind.</summary>
    [Fact]
    public void ABigJobHeldUpByAnotherQueuesRun_KeepsItsPlaceBeforeLaterOnes()
    {
        var (other, big) = ABigJobBehindAnotherQueuesRun();
        var small = Run("a002", 1 * Gb, onPeer: true);
        Pass();
        Assert.False(Started(big));
        Assert.False(Started(small));
        (other.State, other.HeartbeatUtc) = (RunState.Exited, DateTime.UtcNow);
        Store.Save(other);
        Pass();
        Assert.True(Started(big));
    }

    /// <summary>INV-D3: nothing says when the user's own programs end, so a job only they keep out holds nobody back.</summary>
    [Fact]
    public void ABigJobHeldUpByTheUsersOwnLoad_LetsLaterOnesStart_AndKeepsNoRoom()
    {
        WindowsSays(freeMb: 10 * Gb, vmMb: 4 * Gb);        // 4 GB beyond the reserve
        var big = Run("a001", 8 * Gb, onPeer: true, ago: TimeSpan.FromMinutes(25));
        var small = Run("a002", 1 * Gb, onPeer: true);
        Pass();
        Assert.False(Started(big));
        Assert.True(Started(small));
        Assert.Null(KeepLine());
        WindowsSays(freeMb: 18 * Gb, vmMb: 4 * Gb);
        Pass();
        Assert.True(Started(big));
    }

    /// <summary>The same for a finite run, which no hold has to be kept out for: a finite one behind it starts too.</summary>
    [Fact]
    public void AFiniteRunHeldUpByTheUsersOwnLoad_LetsLaterFiniteOnesStart()
    {
        WindowsSays(freeMb: 10 * Gb, vmMb: 4 * Gb);        // 4 GB beyond the reserve
        var big = Run("a001", 8 * Gb, onPeer: true, ago: TimeSpan.FromMinutes(25));
        var small = Run("a002", 1 * Gb, onPeer: true);
        foreach (var r in new[] { big, small })
        {
            r.Hold = false;
            Store.Save(r);
        }
        Pass();
        Assert.False(Started(big));
        Assert.True(Started(small));
    }

    /// <summary>A newcomer that would stay is judged on the memory it takes: on the machine's, not on the VM's.</summary>
    [Theory]
    [InlineData(4, false)]
    [InlineData(1, true)]
    public void WhoPassesADrainingWindowsJob_IsCountedOnTheMachine(int gb, bool passes)
    {
        var now = DateTime.UtcNow;
        var runs = Run("a000", 8 * Gb, onPeer: true, admitted: true, ago: TimeSpan.FromMinutes(26));     // before the head joined
        (runs.Hold, runs.Prediction) = (false, new() { WallSeconds = 3600, MedianWallSeconds = 3000 });
        var head = Run("a001", 10 * Gb, onPeer: true, ago: TimeSpan.FromMinutes(25));
        var later = Run("a002", gb * Gb, onPeer: true);
        var queue = Vm(64, new HostAccount(64, 12 * Gb, CountsAll: false, FreeMb: 12 * Gb));
        Assert.Equal(passes, Admission.KeepsTheHeadsStart(later, head, [runs], null, queue, now, null));
    }

    /// <summary>A hold that waits for cores the other surface's run gives back at its end can start, so it keeps its place.</summary>
    [Fact]
    public void CoresTheOtherSidesRunGivesBack_AreWithinReach()
    {
        var hold = Run("a001", 1 * Gb, onPeer: true);
        hold.AdmittedCores = 4;
        var ends = new HostLoad.Ending(4, 2 * Gb, 0);
        var account = MachineMemory.Account(State(peerMem: 2 * Gb) with { Cores = 2, PeerEnding = ends }, "default", DateTime.UtcNow);
        Assert.Equal((6, 2 * Gb), (account.ReachCores, account.ReachMb - account.MemMb));
        Assert.True(Admission.StartReachable(hold, Vm(2, account), [], new(0, 0)));
        Assert.False(Admission.StartReachable(hold, Vm(2, account with { ReachCores = 2 }), [], new(0, 0)));
        // a hold inside the VM needs its queue's cores back too
        var inside = Run("a002", 1 * Gb, onPeer: false);
        inside.AdmittedCores = 4;
        Assert.False(Admission.StartReachable(inside, Vm(2, account), [], new(0, 0)));
        Assert.True(Admission.StartReachable(inside, Vm(2, account) with { Reach = (6, 14 * Gb) }, [], new(0, 0)));
    }

    // ---- the room kept for a draining waiter, over both surfaces and every queue

    string LockFile => Path.Combine(_peer.Path, MachineGate.FileName);
    string? KeepLine(string side = "wsl") => File.ReadAllLines(LockFile).SingleOrDefault(l => l.StartsWith($"keep:{side}:"));

    /// <summary>What a pass on Windows wrote: it keeps room for a waiter that joined <paramref name="since"/> ago.</summary>
    void WindowsKeeps(double cores, long memMb, TimeSpan since, bool holdsOnly = false, TimeSpan? written = null) =>
        File.WriteAllText(LockFile, $"windows={0:D20}\nwsl={0:D20}\nkeep:windows:{(DateTime.UtcNow - (written ?? TimeSpan.Zero)).Ticks}:" +
            $"{(DateTime.UtcNow - since).Ticks}:{cores.ToString(System.Globalization.CultureInfo.InvariantCulture)}:{memMb}:{(holdsOnly ? 1 : 0)}:b001:default\n");

    static readonly TimeSpan Twenty = TimeSpan.FromMinutes(20);

    [Fact]
    public void ADrainingWaiter_IsWrittenInTheLock_AndGoneOnceItStarts()
    {
        var (other, big) = ABigJobBehindAnotherQueuesRun();
        Pass();
        var line = KeepLine()!.Split(':');
        Assert.Equal((8 * Gb).ToString(), line[5]);
        Assert.Equal(("a001", "default"), (line[7], line[8]));
        (other.State, other.HeartbeatUtc) = (RunState.Exited, DateTime.UtcNow);
        Store.Save(other);
        Pass();
        Assert.True(Started(big));
        Assert.Null(KeepLine());
    }

    [Fact]
    public void LaterWork_LeavesTheRoomTheOtherSideKeeps()
    {
        WindowsSays(freeMb: 20 * Gb, vmMb: 4 * Gb);        // 14 GB beyond the reserve
        WindowsKeeps(1, 10 * Gb, Twenty);
        var large = Run("a001", 6 * Gb, onPeer: true, ago: TimeSpan.FromMinutes(1));
        var small = Run("a002", 3 * Gb, onPeer: true);
        Pass();
        Assert.False(Started(large));
        Assert.Contains("keeps room for b001", Why(large));
        Assert.True(Started(small), Why(small));
        Assert.NotNull(KeepLine("windows"));       // an admission here leaves it written
    }

    [Fact]
    public void ADrainingWaiterHeldByKeptRoom_IsNotPassed()
    {
        WindowsSays(freeMb: 20 * Gb, vmMb: 4 * Gb);
        WindowsKeeps(1, 10 * Gb, TimeSpan.FromHours(1));
        var large = Run("a001", 6 * Gb, onPeer: true, ago: TimeSpan.FromMinutes(20));     // past backfill-until: it drains the queue
        var small = Run("a002", 3 * Gb, onPeer: true);
        Pass();
        Assert.False(Started(large));
        Assert.Contains("keeps room for b001", Why(large));
        Assert.False(Started(small));
    }

    [Fact]
    public void KeptCores_AreLeftToo_WhereverTheWorkRuns()
    {
        WindowsSays(freeMb: 20 * Gb);
        WindowsKeeps(1000, 0, Twenty);
        var here = Run("a001", 1 * Gb, onPeer: false);
        var there = Run("a002", 1 * Gb, onPeer: true);
        Pass();
        Assert.False(Started(here));
        Assert.False(Started(there));
    }

    /// <summary>Beside a container there, a run past the cores starts alone, but never into a room kept for an earlier waiter (INV-S2).</summary>
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void ARunPastTheCores_StartsBesideAContainerThere_ButNotInKeptRoom(bool kept, bool starts)
    {
        WindowsSays(freeMb: 20 * Gb);
        Environment.SetEnvironmentVariable("TMAN_HOME", _peer.Path);
        try
        {
            var container = Run("c001", 256, onPeer: false, admitted: true);
            container.Labels = new SortedDictionary<string, string> { ["kind"] = "container" };
            Store.Save(container);
        }
        finally { Environment.SetEnvironmentVariable("TMAN_HOME", _home.Path); }
        if (kept) WindowsKeeps(1, 0, Twenty);
        var big = Run("a001", 1 * Gb, onPeer: false);
        (big.Hold, big.AdmittedCores) = (false, 100);
        Store.Save(big);
        Pass();
        Assert.True(starts == Started(big), Why(big));
        if (kept) Assert.Contains("keeps room for b001", Why(big));
    }

    [Theory]
    [InlineData("earlier")]      // joined the whole machine's line before it
    [InlineData("finite")]       // the other waiter holds back later holds only
    [InlineData("stale")]        // nobody has renewed it
    [InlineData("a hold's step")]  // finite: the hold on the other side keeps its slots until this step has run
    public void KeptRoom_HoldsBackNothingElse(string how)
    {
        WindowsSays(freeMb: 20 * Gb, vmMb: 4 * Gb);
        WindowsKeeps(1, 10 * Gb, Twenty, holdsOnly: how == "finite", written: how == "stale" ? TimeSpan.FromMinutes(3) : null);
        var w = Run("a001", 6 * Gb, onPeer: true, ago: TimeSpan.FromMinutes(how == "earlier" ? 30 : 1));
        w.Hold = how is not ("finite" or "a hold's step");
        if (how == "a hold's step") w.WithinRun = "peer:cihold000001";
        Store.Save(w);
        Pass();
        Assert.True(Started(w));
    }

    [Fact]
    public void AnotherQueuesDrainingWaiter_KeepsItsMemoryHereToo()
    {
        var (_, _) = ABigJobBehindAnotherQueuesRun();
        Pass();
        var later = Run("a003", 1 * Gb, onPeer: true, queue: "other");
        Pass("other");
        Assert.False(Started(later));
        Assert.Contains("keeps room for a001", Why(later));
        Assert.NotNull(KeepLine());                // the other queue's pass did not clear it
    }

    [Fact]
    public void TheKeptRoom_IsTheEarliestOfThisSidesQueues()
    {
        var now = DateTime.UtcNow;
        MachineGate.Keep K(string id, string queue, int minutes) => new(now, now.AddMinutes(-minutes), 2.5, 5 * Gb, false, id, queue);
        void Do(Action<MachineGate> act) { using var g = MachineGate.Claim(Box(_peer.Path), Gate); act(g); }
        Do(g => g.Reserve(K("a001", "default", 20), "default", now));
        Do(g => g.Reserve(K("a002", "other", 10), "other", now));
        Assert.Contains(":a001:", KeepLine());
        Do(g => g.Reserve(null, "other", now));
        Assert.Contains(":a001:", KeepLine());
        Do(g => g.Reserve(K("a003", "other", 30), "other", now));
        Assert.Contains(":a003:", KeepLine());
        Do(g => Assert.True(g.Announce(now)));
        Assert.Contains(":2.5:5120:0:a003:other", KeepLine());
        Do(g => g.Reserve(null, "other", now));
        Assert.Null(KeepLine());
    }

    [Fact]
    public void TheReport_ShowsTheMachinesMemory_AndDoesNotChargeWindowsJobsToTheVM()
    {
        WindowsSays(freeMb: 20 * Gb);
        Run("a001", 2800, onPeer: true, admitted: true);
        var surface = Capacity.Current();
        var snapshot = QueueReport.Take(Config.MachineQueues().Single(q => q.Name == "default"), Store.LoadAll().ToList(), null, null, DateTime.UtcNow, surface: surface);
        Assert.Equal(snapshot.Queue.MemMb, snapshot.Free.MemMb);
        Assert.Equal(Config.Switch.On, snapshot.MachineMode);
        Assert.InRange(snapshot.Machine!.FreeMb, 1, 14 * Gb);
        Assert.Contains("this machine's memory (on)", QueueReport.Text([snapshot], new Dictionary<string, string>(), DateTime.UtcNow));
    }
}
