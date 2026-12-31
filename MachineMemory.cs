using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

namespace Tman;

/// <summary>
/// The account of one machine two surfaces share, as one queue is judged by it (docs/design/scheduling.md §7, A7). What a queue's
/// bookings add up to must stay within <paramref name="MemMb"/>; which bookings count is <paramref name="CountsAll"/>'s to say.
/// </summary>
/// <param name="Cores">The machine's cores this queue may book, whatever the VM has: one sum over both surfaces' work in every queue.</param>
/// <param name="MemMb">Memory the queue's bookings may add up to: the lower of what the machine's bookings leave and what is
/// really free now with those bookings' own use given back, so a projection that ends a run gets back what it held.</param>
/// <param name="CountsAll">True: every booking of the queue counts. False: only work on the other surface does, because the VM is
/// already counted at its full configured size.</param>
/// <param name="Unreadable">Why the machine's memory is not known; work that would live in it then waits.</param>
/// <param name="OwnWorkIsThere">True on Windows: this surface's own work lives in the machine's memory.</param>
/// <param name="FreeMb">What is free for new work right now: the last word on a start (<see cref="MachineMemory.Block"/>).</param>
/// <param name="ReachMb">What <paramref name="MemMb"/> becomes once our own work that ends has ended, in other queues and on the other
/// surface; the user's own programs stay. Only <see cref="Admission.StartReachable"/> asks it (INV-D3).</param>
/// <param name="ReachCores">The same for <paramref name="Cores"/>.</param>
public sealed record HostAccount(double Cores, long MemMb, bool CountsAll, string? Unreadable = null, bool OwnWorkIsThere = false, long FreeMb = 0,
    long ReachMb = 0, double ReachCores = 0);

/// <summary>
/// The physical memory of a machine that Windows and a WSL distro share. A Windows CI job books in WSL, and its booking was judged by the
/// VM's memory: on build4 (32 GB, a 4 GB VM) one 2.8 GB job left 0.7 GB, so a second waited beside 20 GB of free memory; and on a machine
/// with a large VM both sides together could be promised more than the machine has.
/// <para>
/// The account is the machine's memory less the user's reserve, the other surface's bookings and the VM. The VM counts at its full
/// configured size (<c>machine-memory-vm "size"</c>), or at what runs in it, in one sum with the Windows work (<c>"use"</c>), for a machine
/// whose VM is configured so large that nothing would be left. Either way what is free right now decides last.
/// </para>
/// </summary>
public static class MachineMemory
{
    /// <summary>The scheduler switch and how the VM is counted.</summary>
    public readonly record struct Setting(Config.Switch Mode, bool VmByUse);

    /// <summary>Settable for tests; production reads the tuning file, else the machine config. Off where it cannot be read.</summary>
    internal static Func<Setting> Settings = Read;

    static Setting Read()
    {
        try
        {
            var s = Config.MachineSwitches();
            return new(Tuned() ?? s.MachineMemory, s.MachineVmByUse);
        }
        catch (Exception e) when (e is FormatException or IOException or UnauthorizedAccessException) { return new(Config.Switch.Off, false); }
    }

    /// <summary><c>{"machineMemory": "on"}</c> in <see cref="Measured.TuningName"/>, as <see cref="Measured.TunedMode"/> reads its own.</summary>
    static Config.Switch? Tuned()
    {
        try
        {
            var path = Path.Combine(Store.Root, Measured.TuningName);
            if (!File.Exists(path)) return null;
            using var d = JsonDocument.Parse(File.ReadAllBytes(path));
            return d.RootElement.TryGetProperty("machineMemory", out var m) && m.ValueKind == JsonValueKind.String
                ? m.GetString() switch { "on" => Config.Switch.On, "observe" => Config.Switch.Observe, "off" => Config.Switch.Off, _ => null }
                : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException) { return null; }
    }

    /// <summary>What the machine's memory looked like at one instant.</summary>
    /// <param name="At">When it was measured: a booking admitted later has none of its use in it.</param>
    /// <param name="VmMb">What the WSL VM holds of it (resident), 0 when no VM runs.</param>
    internal sealed record Figures(DateTime At, long TotalMb, long FreeMb, long VmMb);

    /// <summary>Everything the account of any queue is made from, read once a pass.</summary>
    /// <param name="Own">This surface's live admitted runs, of every queue.</param>
    /// <param name="Peer">The other surface's, or null when only their sum is known (<paramref name="PeerMemMb"/>).</param>
    /// <param name="PeerHereMemMb">What the peer booked for work that runs here (on Windows: the holds WSL took for Windows work).</param>
    /// <param name="GuestUseMb">What the VM's own processes use, page cache left out; on Windows as WSL last said, or all the VM holds.</param>
    /// <param name="PeerEnding">What the peer said of its work that ends, for when its records could not be read.</param>
    internal sealed record State(Setting Setting, bool OnWindows, string? Unreadable, Figures? Now, long VmSizeMb, long ReserveMb, double Cores,
        IReadOnlyList<RunRecord> Own, IReadOnlyList<RunRecord>? Peer, long PeerMemMb, long PeerHereMemMb,
        HostLoad.RunnerMemory? Runners = null, long GuestUseMb = 0, HostLoad.Ending? PeerEnding = null);

    /// <summary>This surface's live admitted runs; settable for tests.</summary>
    internal static Func<IReadOnlyList<RunRecord>> OwnAdmitted = () =>
        Store.LoadLive().Where(r => r.AdmittedUtc is not null && !r.IsFinished).ToList();

    /// <summary>The VM's configured memory, MB, on WSL; null elsewhere. Settable for tests.</summary>
    internal static Func<long?> MeasureVmSizeMb = () => KeptVmSize(VmSizeOfThisKernel);

    /// <summary>On Windows, total and free physical memory now; null elsewhere. Settable for tests.</summary>
    internal static Func<(long TotalMb, long FreeMb)?> MeasureWindowsMemory = Host.WindowsMemory;

    /// <summary>Whether this process runs on the Windows surface; settable for tests, which run on either.</summary>
    internal static Func<bool> OnWindows = OperatingSystem.IsWindows;

    /// <summary>
    /// The VM's size as counted at most a minute ago by this process: the count opens a file for each 128 MB, 385 of them on a VM of 48 GB, and
    /// one look at the queues asked for it twice.
    /// </summary>
    internal static long? KeptVmSize(Func<long?> count)
    {
        if (s_vmSize is { } kept && Stopwatch.GetElapsedTime(kept.At) < TimeSpan.FromMinutes(1)) return kept.Mb;
        var mb = count();
        s_vmSize = new VmSize(mb, Stopwatch.GetTimestamp());
        return mb;
    }

    sealed record VmSize(long? Mb, long At);
    internal static void ForgetVmSizeForTest() => s_vmSize = null;
    static volatile VmSize? s_vmSize;

    /// <summary>
    /// The online memory blocks: what WSL gave the VM (<c>.wslconfig</c> <c>memory</c>). MemTotal is some 180 MB less, what the kernel keeps.
    /// </summary>
    static long? VmSizeOfThisKernel()
    {
        const string root = "/sys/devices/system/memory";
        if (!OperatingSystem.IsLinux()) return null;
        try
        {
            var block = long.Parse(File.ReadAllText($"{root}/block_size_bytes").Trim(), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            long online = 0;
            foreach (var d in Directory.EnumerateDirectories(root, "memory*"))
                if (File.Exists($"{d}/state") && File.ReadAllText($"{d}/state").Trim() == "online") online++;
            return online > 0 ? online * block / (1024 * 1024) : Host.MemMb;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException) { return Host.MemMb; }
    }

    /// <summary>
    /// Reads the state for a pass, or null where the machine keeps no account: no peer surface, or the switch is off. A fault in it never
    /// ends the pass: an account that is only watched is left out, and one that decides is not known, so its work waits and says why.
    /// </summary>
    /// <param name="cores">The machine's cores this surface may book, before they are cut to what this kernel sees.</param>
    internal static State? Of(PhysicalHost physical, long reserveMb, Capacity.PeerReading? peer, double cores)
    {
        if (physical.Peer is null) return null;
        var setting = Settings();
        if (setting.Mode == Config.Switch.Off) return null;
        IReadOnlyList<RunRecord> own = [];
        try
        {
            own = OwnAdmitted();
            return Read(setting, own, physical, reserveMb, peer, cores);
        }
        catch (Exception e)
        {
            Measured.Fault("machine-memory", e, Clock.UtcNow);
            return setting.Mode == Config.Switch.Observe ? null
                : new(setting, OnWindows(), $"reading them failed ({e.GetType().Name}: {e.Message})", null, 0, reserveMb, cores, own, null, 0, 0);
        }
    }

    static State Read(Setting setting, IReadOnlyList<RunRecord> own, PhysicalHost physical, long reserveMb, Capacity.PeerReading? peer, double cores)
    {
        var windows = OnWindows();
        var now = Clock.UtcNow;
        State Unknown(string why) => new(setting, windows, why, null, 0, reserveMb, cores, own, null, 0, 0);

        if (windows)
        {
            if (MeasureWindowsMemory() is not { } m) return Unknown("Windows' own memory could not be read");
            if (Capacity.MeasureWslVmMemMb() is not { } vm) return Unknown("the WSL VM's memory could not be read");
            var runners = HostLoad.Read(Store.Root)?.RunnerMem;
            var total = Math.Min(m.TotalMb, physical.MemMb);
            // no VM: nothing runs in WSL and no hold for Windows work can be alive there
            if (vm == 0) return new State(setting, true, null, new Figures(now, total, m.FreeMb, 0), 0, reserveMb, cores, own, [], 0, 0, runners);
            if (peer is not { Reachable: true }) return Unknown($"WSL's bookings could not be read ({peer?.Error ?? "no answer"})");
            if (peer.Load?.VmSizeMb is not { } size) return Unknown("WSL has not reported how large its VM is (a tman older than 0.28.8 there does not)");
            // the VM may have been started again with another size since
            if ((now - peer.Load.At).Duration() is var sentAgo && sentAgo > HostLoad.Fresh)
                return Unknown($"WSL last reported how large its VM is {Canon.Duration(sentAgo)} ago");
            // the VM's page cache is reused before the VM takes more of the machine: growth is measured from what its processes use, as WSL does
            var guest = peer.Load is { HostUnknown: not true } sent && (now - sent.MeasuredAt).Duration() <= HostLoad.Fresh ? sent.HostMemMb : vm;
            return new State(setting, true, null, new Figures(now, total, m.FreeMb, vm), size, reserveMb, cores, own, peer.Runs,
                peer.MemMb, peer.Here?.MemMb ?? 0, runners, guest, peer.Load?.Ends);
        }

        if (peer is not { Reachable: true }) return Unknown($"Windows' tman store could not be read ({peer?.Error ?? "no answer"})");
        // two files say what Windows measured: its own, and the copy a tman there writes here. The newer one with the figures counts
        var reading = new[] { peer.Load, HostLoad.Read(Store.Root, HostLoad.PeerFileName) }
            .Where(r => r is { TotalMb: not null, FreeMb: not null }).OrderByDescending(r => r!.At).FirstOrDefault();
        if (reading is null) return Unknown("Windows has not reported its free memory");
        var age = (now - reading.At).Duration();
        if (age > HostLoad.Fresh) return Unknown($"Windows last reported its free memory {Canon.Duration(age)} ago");
        if (reading.VmMb is not { } vmHolds) return Unknown("Windows could not read what the WSL VM holds");
        if (MeasureVmSizeMb() is not { } vmSize) return Unknown("the size of the WSL VM could not be read");
        return new State(setting, false, null,
            new Figures(reading.At, Math.Min(reading.TotalMb!.Value, physical.MemMb), reading.FreeMb!.Value, vmHolds),
            vmSize, reserveMb, cores, own, peer.Runs, peer.MemMb, peer.Here?.MemMb ?? 0, reading.RunnerMem, Host.MemoryInUseMb() ?? vmSize, peer.Load?.Ends);
    }

    /// <summary>
    /// What <paramref name="r"/> may still add to the memory Windows measured at <paramref name="at"/>. Its whole booking when it was admitted
    /// later, or when nothing says what it uses; a hold for a CI job, its booking less what its runner's processes were seen to hold.
    /// </summary>
    internal static long ToCome(RunRecord r, DateTime at, HostLoad.RunnerMemory? runners, DateTime now)
    {
        var booked = r.AdmittedMemMb ?? 0;
        if (r.AdmittedUtc is not { } admitted || admitted >= at) return booked;
        if (!Capacity.RunsOnPeer(r)) return Measured.ToComeMb(r, now);
        return runners is { } m && (now - m.At).Duration() <= HostLoad.Fresh && admitted < m.At
               && r.Labels is { } l && l.TryGetValue("runner", out var name) && m.Mb is { } mb && mb.TryGetValue(name, out var used)
            ? Math.Max(0, booked - used)
            : booked;
    }

    /// <summary>The account <paramref name="queue"/>'s work is judged by; one that could not be made is not known (<see cref="Of"/>).</summary>
    internal static HostAccount Account(State s, string queue, DateTime now)
    {
        try { return Reckon(s, queue, now); }
        catch (Exception e)
        {
            Measured.Fault("machine-memory", e, now);
            return new HostAccount(0, 0, s.OnWindows || s.Setting.VmByUse, $"reckoning them failed ({e.GetType().Name}: {e.Message})", s.OnWindows);
        }
    }

    static HostAccount Reckon(State s, string queue, DateTime now)
    {
        // on Windows every run of this surface is in the machine's memory; in WSL all are only when the VM is counted by its use
        var all = s.OnWindows || s.Setting.VmByUse;
        // the machine's cores are one sum too: a queue's budget does not say what this surface's other queues have admitted. That much is
        // known whether the memory is or not, and work in the VM goes on starting without it
        var peerEnds = PeerEnds(s);
        var otherRuns = s.Own.Where(r => r.Queue != queue).ToList();
        var cores = s.Cores - otherRuns.Sum(r => Admission.ChargeOf(r).Cores);
        var reachCores = Math.Max(0, cores + peerEnds.Cores + otherRuns.Where(Admission.Projected).Sum(r => Admission.ChargeOf(r).Cores));
        cores = Math.Max(0, cores);
        if (s.Unreadable is not null || s.Now is not { } f)
            return new HostAccount(cores, 0, all, s.Unreadable ?? "not measured", s.OnWindows, ReachCores: reachCores);

        // a run past its booking counts with what it holds (ChargeOf), and with what its growth says it will (ToComeMb)
        long Charge(RunRecord r) => Admission.ChargeOf(r).MemMb;
        bool There(RunRecord r) => s.OnWindows != Capacity.RunsOnPeer(r);          // its memory is the machine's, not the VM's
        var there = s.Own.Where(There).ToList();
        var inVm = s.Own.Where(r => !There(r)).ToList();
        var counted = all ? s.Own.Where(r => There(r) || !s.OnWindows).ToList() : there;
        var mine = counted.Where(r => r.Queue == queue).Sum(Charge);
        var others = counted.Where(r => r.Queue != queue).Sum(Charge);

        // the other surface's own runs, and on Windows the holds WSL took for work that runs here
        var peerWork = s.OnWindows ? s.PeerHereMemMb : s.PeerMemMb;
        var peerRuns = s.Peer?.Where(r => s.OnWindows == Capacity.RunsOnPeer(r)).ToList();
        var peerCharge = peerRuns?.Sum(Charge) ?? peerWork;
        var toCome = there.Sum(r => ToCome(r, f.At, s.Runners, now)) + (peerRuns?.Sum(r => ToCome(r, f.At, s.Runners, now)) ?? peerWork);

        long vmBooked, vmGrowth;
        if (!s.Setting.VmByUse)
        {
            vmBooked = Math.Max(s.VmSizeMb, f.VmMb);
            vmGrowth = vmBooked - f.VmMb;
        }
        else if (s.OnWindows)
        {
            // what WSL's runs in its VM are charged, or what the VM holds if that is more; and what they may still make it grow by
            var inPeerVm = s.Peer?.Where(r => !Capacity.RunsOnPeer(r)).ToList();
            vmBooked = Math.Max(inPeerVm?.Sum(Charge) ?? s.PeerMemMb, f.VmMb);
            vmGrowth = Math.Max(0, Math.Min(s.VmSizeMb, s.GuestUseMb + (inPeerVm?.Sum(r => Measured.ToComeMb(r, now)) ?? s.PeerMemMb)) - f.VmMb);
        }
        else
        {
            // the bookings in the VM are counted one by one; what the VM holds beyond them is nobody's
            vmBooked = Math.Max(0, f.VmMb - inVm.Sum(Charge));
            vmGrowth = Math.Max(0, Math.Min(s.VmSizeMb, s.GuestUseMb + inVm.Sum(r => Measured.ToComeMb(r, now))) - f.VmMb);
        }

        var account = f.TotalMb - s.ReserveMb - vmBooked - peerCharge - others;
        var free = f.FreeMb - s.ReserveMb - vmGrowth - toCome;
        var mem = Math.Min(account, free + mine);
        // our own work that ends gives its memory back wherever it is booked
        var ends = counted.Where(r => r.Queue != queue && Admission.Projected(r)).Sum(Charge)
            + (s.OnWindows ? peerEnds.ForPeerMemMb : peerEnds.MemMb - peerEnds.ForPeerMemMb)
            + (s.OnWindows && s.Setting.VmByUse ? peerEnds.MemMb - peerEnds.ForPeerMemMb : 0);
        return new HostAccount(cores, mem, all, null, s.OnWindows, free, mem + ends, reachCores);
    }

    /// <summary>
    /// Whether this surface's other queues have work booked: on the one account they count as the other surface does (<see
    /// cref="NamedQueue.PeerBusy"/>), or a run alone in its queue would start past the machine's cores as if it were alone on the machine.
    /// Work that never ends does not (<see cref="Admission.NeverEnds"/>): a run larger than what it leaves would wait for that.
    /// </summary>
    internal static bool OtherQueuesBusy(State s, string queue) => s.Own.Any(r => r.Queue != queue && !Admission.NeverEnds(r) && (r.AdmittedCores > 0 || r.AdmittedMemMb > 0));

    /// <summary>What the other surface's work that something projects to end is charged: from its records, or from what it last said.</summary>
    internal static HostLoad.Ending PeerEnds(State s) =>
        s.Peer is { } runs ? HostLoad.Ending.Of(runs) : s.PeerEnding ?? new HostLoad.Ending(0, 0, 0);

    /// <summary>
    /// Why a waiter that every other rule would start does not: the memory that is free now would not cover its booking and the user's
    /// reserve. Null when it does, or when the machine keeps no account of this work.
    /// </summary>
    /// <param name="takenMb">What this pass has already started on the machine's memory.</param>
    internal static string? Block(Admission.AdmissionCost cost, HostAccount? account, long takenMb)
    {
        if (account is not { } a || cost.MemMb <= 0 || !(cost.OnPeer || a.CountsAll)) return null;
        if (a.Unreadable is { } why) return cost.OnPeer || a.OwnWorkIsThere ? $"waiting for this machine's memory figures: {why}" : null;
        var left = a.FreeMb - takenMb;
        return cost.MemMb <= left ? null
            : $"needs {Canon.Mem(cost.MemMb)} of this machine's memory; {Canon.Mem(Math.Max(0, left))} is free beyond the user's reserve and what running work may still take";
    }

    /// <summary>
    /// Whether a start past the bookings has its memory on the machine itself (scheduling.md §7, A10). Stricter than <see cref="Block"/>: nothing booked
    /// that memory, so with no fresh figure there is no room, for work in the VM too. True where the machine keeps no account of this work.
    /// </summary>
    /// <param name="known">False where the machine has an account and reading it failed: that is no room either.</param>
    /// <param name="beside">What else is taken to have started since the reading, beside <paramref name="takenMb"/>.</param>
    internal static bool HoldsUnbooked(Admission.AdmissionCost cost, HostAccount? account, bool known, long takenMb, Admission.AdmissionCost? beside = null)
    {
        if (account is not { } a) return known;
        return BlockUnbooked(cost, a, takenMb + (beside is { } b && Counts(b, a) ? b.MemMb : 0)) is null;
    }

    /// <summary>Why <see cref="HoldsUnbooked"/> says no, in words; null where it says yes, or no account is kept.</summary>
    internal static string? BlockUnbooked(Admission.AdmissionCost cost, HostAccount? account, long takenMb) =>
        account is not { } a || !Counts(cost, a) ? null
        : a.Unreadable is { } why ? $"nothing starts past the bookings now: this machine's memory is not known ({why})"
        : Block(cost, a, takenMb);

    /// <summary>Whether <paramref name="account"/> counts the memory of this work.</summary>
    internal static bool Counts(Admission.AdmissionCost cost, HostAccount account) => cost.OnPeer || account.CountsAll;

    /// <summary>
    /// The most this machine could ever give work that runs on Windows, booked on either side; null where bookings are cut to the queue
    /// alone: the account does not decide, the work runs in the VM, or the VM's size is not known.
    /// </summary>
    internal static Admission.AdmissionCost? Most(bool onPeer) => onPeer == OnWindows() ? null : Ceiling(onPeer);

    /// <summary>What <see cref="Ceiling"/> took off the machine, in words.</summary>
    internal static string CeilingLess => Settings().VmByUse ? "its memory less the user's reserve" : "its memory less the user's reserve and the WSL VM";

    /// <summary>
    /// The most the account could ever leave work it judges, with every booking ended and the user's programs closed: the machine less the
    /// user's reserve and the VM. Null where nothing says so: the account does not decide, does not judge this work, or the VM's size is not
    /// known. No rule starts work past the account, so a hold above this would wait for ever (<see cref="Admission.ClaimAdmission"/>).
    /// </summary>
    internal static Admission.AdmissionCost? Ceiling(bool onPeer)
    {
        var windows = OnWindows();
        var setting = Settings();
        if (!windows && !onPeer && !setting.VmByUse) return null;
        if (setting.Mode != Config.Switch.On || Config.MachinePhysicalHost() is not { Peer: not null } physical) return null;
        var r = Config.MachineUserReserve() ?? new UserReserve(0, 0);
        long vm = 0;
        if (!setting.VmByUse)
        {
            if (VmSizeNow(windows) is not { } known) return null;
            vm = known;
        }
        return new Admission.AdmissionCost(Math.Max(0, physical.Cores - r.Cores), Math.Max(0, physical.MemMb - r.MemMb - vm));
    }

    /// <summary>
    /// The VM's size as the account charges it (<see cref="Read"/>): on Windows nothing while no VM runs, and null once what WSL last reported
    /// is not <see cref="HostLoad.Fresh"/>, since the VM may have been started again with another size.
    /// Only the copy WSL writes here is read, never WSL's own store: a waiter asks on every wake. Without the copy nothing is refused.
    /// </summary>
    static long? VmSizeNow(bool windows)
    {
        if (!windows) return MeasureVmSizeMb();
        if (Capacity.MeasureWslVmMemMb() is not { } holds) return null;
        if (holds == 0) return 0;
        return HostLoad.Read(Store.Root, HostLoad.PeerFileName) is { } sent && (Clock.UtcNow - sent.At).Duration() <= HostLoad.Fresh ? sent.VmSizeMb : null;
    }
}

/// <summary>
/// The one lock Windows and WSL share on a machine that keeps one memory account (docs/design/scheduling.md §7, A7): a file in the Windows
/// store, held open. Windows opens it with no sharing, which refuses every other open of it, one from WSL included; an open from WSL is an
/// ordinary Windows handle, which refuses the no-sharing open. A process that dies gives its handle back, so no lock outlives its holder.
/// Two passes in one distro are kept apart by a lock in their own store first, since two opens from WSL do not refuse each other.
/// </summary>
internal sealed class MachineGate : IDisposable
{
    internal const string FileName = "machine.gate";
    const string LocalGate = "machine";

    readonly FileStream? _local, _shared;

    /// <summary>Another pass, here or on the other surface, holds it: the pass stays owed, as for a busy queue gate.</summary>
    public bool Busy { get; }

    /// <summary>True while this pass has the lock the other surface takes too.</summary>
    public bool Held => _shared is not null;

    /// <summary>Why the file could not be opened at all; what is judged by the machine's memory then waits.</summary>
    public string? Unreachable { get; }

    /// <summary>When each surface last admitted work, as written in the locked file: this one's, and the other's.</summary>
    DateTime? _mine, _theirs;

    /// <summary>The room each surface keeps for its first draining waiter, as written in the locked file.</summary>
    Keep? _keepMine, _keepTheirs;

    MachineGate(FileStream? local, FileStream? shared, bool busy = false, string? unreachable = null)
    {
        (_local, _shared, Busy, Unreachable) = (local, shared, busy, unreachable);
        if (shared is not null) (_mine, _theirs, _keepMine, _keepTheirs) = Read(shared, MachineMemory.OnWindows());
    }

    static MachineGate Open(FileStream local, string path)
    {
        var file = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, bufferSize: 1);
        s_refused = null;
        try { return new(local, file); }
        catch { file.Dispose(); throw; }
    }

    static (DateTime? Mine, DateTime? Theirs, Keep? KeepMine, Keep? KeepTheirs) Read(FileStream file, bool windows)
    {
        file.Position = 0;
        using var reader = new StreamReader(file, leaveOpen: true);
        DateTime? on = null, wsl = null;
        Keep? keepOn = null, keepWsl = null;
        while (reader.ReadLine() is { } line)
            if (line.StartsWith(Keep.Prefix, StringComparison.Ordinal))
            {
                if (Keep.Parse(line) is not { } k) continue;
                if (k.Windows) keepOn = k.Keep; else keepWsl = k.Keep;
            }
            else if (line.Split('=') is [var who, var ticks] && long.TryParse(ticks, NumberStyles.None, CultureInfo.InvariantCulture, out var t) && t <= DateTime.MaxValue.Ticks)
                if (who == "windows") on = new DateTime(t, DateTimeKind.Utc);
                else if (who == "wsl") wsl = new DateTime(t, DateTimeKind.Utc);
        return windows ? (on, wsl, keepOn, keepWsl) : (wsl, on, keepWsl, keepOn);
    }

    /// <summary>Writes the whole file from what this pass knows. False when it could not be written.</summary>
    bool Write(DateTime? mine, Keep? keep)
    {
        var windows = MachineMemory.OnWindows();
        var (on, wsl) = windows ? (mine, _theirs) : (_theirs, mine);
        var text = $"windows={on?.Ticks ?? 0:D20}\nwsl={wsl?.Ticks ?? 0:D20}\n" + keep?.Written(windows) + _keepTheirs?.Written(!windows);
        try
        {
            _shared!.Position = 0;
            _shared.Write(System.Text.Encoding.UTF8.GetBytes(text));
            _shared.Flush();
            _shared.SetLength(_shared.Position);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
        (_mine, _keepMine) = (mine, keep);
        return true;
    }

    /// <summary>
    /// Writes in the locked file that this surface admits work at <paramref name="now"/>, before it does. The other surface may know this one's
    /// bookings only from the reading sent to it, which can be lost; with this it can tell that the one it has is too old
    /// (<see cref="Judge"/>). False when it could not be written: then nothing may be admitted. True where there is no lock to share.
    /// </summary>
    internal bool Announce(DateTime now)
    {
        if (_shared is null || _mine == now) return true;
        return Write(now, _keepMine);
    }

    /// <summary>
    /// The room a queue keeps for the first waiter that drains it, told to the other surface and to this one's other queues: they take
    /// from the same machine and judge by lines of their own, in which that waiter does not stand (INV-S2, INV-A5).
    /// </summary>
    /// <param name="At">When it was last written; past <see cref="HostLoad.Fresh"/> it holds nothing, so a waiter whose process died does not
    /// keep its room for ever.</param>
    /// <param name="Line">The waiter's <see cref="Admission.LineTime"/>. Only later work is held back, in one order over both surfaces, so two
    /// draining waiters never wait for each other.</param>
    /// <param name="MemMb">Its booking on the machine's memory; 0 for work in a VM that is counted at its full size.</param>
    /// <param name="HoldsOnly">A hold that is not the reservation's holder drains its own queue of later holds only: the finite runs its owner
    /// waits for must still start, here as there.</param>
    internal sealed record Keep(DateTime At, DateTime Line, double Cores, long MemMb, bool HoldsOnly, string Id, string Queue)
    {
        internal const string Prefix = "keep:";

        // no '=' in it: a tman that knows only the two times skips the line
        internal string Written(bool windows) => string.Create(CultureInfo.InvariantCulture,
            $"{Prefix}{(windows ? "windows" : "wsl")}:{At.Ticks}:{Line.Ticks}:{Cores:R}:{MemMb}:{(HoldsOnly ? 1 : 0)}:{Id}:{Queue.Replace('=', '-')}\n");

        internal static (bool Windows, Keep Keep)? Parse(string line)
        {
            if (line.Split(':', 9) is not [_, var who, var at, var since, var cores, var mem, var holds, var id, var queue]) return null;
            var inv = CultureInfo.InvariantCulture;
            return long.TryParse(at, NumberStyles.None, inv, out var a) && a <= DateTime.MaxValue.Ticks
                   && long.TryParse(since, NumberStyles.None, inv, out var s) && s <= DateTime.MaxValue.Ticks
                   && double.TryParse(cores, NumberStyles.Float, inv, out var c) && double.IsFinite(c) && c >= 0
                   && long.TryParse(mem, NumberStyles.None, inv, out var m)
                ? (who == "windows", new Keep(new(a, DateTimeKind.Utc), new(s, DateTimeKind.Utc), c, m, holds == "1", id, queue))
                : null;
        }
    }

    /// <summary>
    /// The rooms kept elsewhere that <paramref name="w"/> in <paramref name="queue"/> must leave: the other surface's, and this one's for
    /// another queue. None for work the admitted work here is waiting for (<see cref="Admission.AwaitedByAdmittedWork"/>): a draining waiter
    /// may be waiting for that admitted work to end, and would then wait for itself.
    /// </summary>
    internal IReadOnlyList<Keep> KeptFrom(RunRecord w, string queue, IEnumerable<RunRecord> all, DateTime now)
    {
        if (_keepMine is null && _keepTheirs is null) return [];
        var line = Admission.LineTime(w);
        bool Holds(Keep k) => (now - k.At).Duration() <= HostLoad.Fresh && k.Id != w.Id && (!k.HoldsOnly || w.Hold)
            && (k.Line < line || k.Line == line && string.CompareOrdinal(k.Id, w.Id) < 0);
        var kept = new List<Keep>(2);
        if (_keepTheirs is { } theirs && Holds(theirs)) kept.Add(theirs);
        if (_keepMine is { } mine && mine.Queue != queue && Holds(mine)) kept.Add(mine);
        return kept.Count > 0 && Admission.AwaitedByAdmittedWork(w, all) ? [] : kept;
    }

    /// <summary>
    /// The places in line of the waiters room is kept for on this machine, on either side, for a run about to join. None where no lock is
    /// shared; null when it could not be read in time.
    /// </summary>
    internal static IReadOnlyList<DateTime>? KeptLines(PhysicalHost? physical, DateTime now)
    {
        using var gate = Claim(physical, TimeSpan.FromSeconds(2));
        if (gate.Busy || gate.Unreachable is not null) return null;
        return [.. new[] { gate._keepMine, gate._keepTheirs }.OfType<Keep>().Where(k => (now - k.At).Duration() <= HostLoad.Fresh).Select(k => k.Line)];
    }

    /// <summary>
    /// <paramref name="queue"/> with <paramref name="kept"/> taken from the machine. Its own budget stays: that bounds what runs in the VM.
    /// The other surface counts as busy, so the lone-run rule does not start a run in the kept room.
    /// </summary>
    internal static NamedQueue Less(NamedQueue queue, IReadOnlyList<Keep> kept)
    {
        if (kept.Count == 0 || queue.Machine is not { } m) return queue;
        var (cores, mem) = (kept.Sum(k => k.Cores), kept.Sum(k => k.MemMb));
        return queue with { PeerBusy = true, Machine = m with { Cores = m.Cores - cores, MemMb = m.MemMb - mem, FreeMb = m.FreeMb - mem } };
    }

    /// <summary>
    /// Writes the room <paramref name="queue"/> keeps from now on, or with <paramref name="mine"/> null that it keeps none. This surface has
    /// one: the earliest in line of its queues' stays. An unchanged one is written again every <see cref="RenewKeepEvery"/>, not every pass.
    /// </summary>
    internal void Reserve(Keep? mine, string queue, DateTime now)
    {
        if (!Held) return;
        var fresh = _keepMine is { } k && (now - k.At).Duration() <= HostLoad.Fresh ? _keepMine : null;
        if (mine is null)
        {
            if (_keepMine is not null && (fresh is null || fresh.Queue == queue)) Write(_mine, null);
            return;
        }
        if (fresh is { } other && other.Queue != queue && (other.Line < mine.Line || other.Line == mine.Line && string.CompareOrdinal(other.Id, mine.Id) < 0)) return;
        if (fresh is { } same && same with { At = mine.At } == mine && (now - same.At).Duration() < RenewKeepEvery) return;
        Write(_mine, mine);
    }

    /// <summary>What a waiter that only a kept room holds back is told.</summary>
    internal static string Describe(IReadOnlyList<Keep> kept) =>
        "this machine keeps room for " + string.Join(" and ", kept.Select(k =>
            $"{k.Id} in queue '{k.Queue}'{(k.Cores > 0 ? $" ({k.Cores:0.#} cores, {Canon.Mem(k.MemMb)})" : $" ({Canon.Mem(k.MemMb)})")}")) + ", which has waited longer";

    internal static readonly TimeSpan RenewKeepEvery = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Takes the lock, waiting up to <paramref name="wait"/>. Nothing to take where the machine has one surface or its account does not
    /// decide: a pass that only watches must not be able to delay one.
    /// </summary>
    /// <param name="elapsed">How long the wait has lasted; null reads a clock started here (tests give their own).</param>
    internal static MachineGate Claim(PhysicalHost? physical, TimeSpan wait, Func<TimeSpan>? elapsed = null)
    {
        if (physical?.Peer is not { } peer || MachineMemory.Settings().Mode != Config.Switch.On) return new(null, null);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        elapsed ??= () => clock.Elapsed;
        if (Admission.ClaimGate(LocalGate, wait) is not { } local) return new(null, null, busy: true);
        var folder = MachineMemory.OnWindows() ? Store.Root : peer;
        var path = Path.Combine(folder, FileName);
        for (;;)
        {
            // read once a round: a limit that passed between two readings gave the lock up as busy without asking whether the file's rights refuse it
            var last = elapsed() >= wait;
            string? failed = null;
            try
            {
                // a drive that is not mounted leaves an empty folder: nothing is created there, or it would look like the store
                if (!Directory.Exists(folder)) failed = $"{folder} is not there";
                else return Open(local, path);
            }
            // refused by the other side's handle: a sharing violation on Windows, EACCES from WSL; held on this side, "would block" (11 on Linux, 35 on macOS)
            catch (IOException e) when ((e.HResult & 0xFFFF) is var code && (code is 32 or 33 || code == (OperatingSystem.IsMacOS() ? 35 : 11))) { s_refused = null; }
            catch (IOException e) { failed = e.Message; }
            catch (UnauthorizedAccessException e)
            {
                // on Windows never the other side: the file's rights refuse this user. From WSL the two look the same
                if (MachineMemory.OnWindows() || last && NotTheOtherSide(path)) failed = e.Message;
            }
            if (failed is not null) return new(local, null, unreachable: $"the lock Windows and WSL share could not be opened ({failed})");
            if (last)
            {
                local.Dispose();
                return new(null, null, busy: true);
            }
            Thread.Sleep(2);
        }
    }

    /// <summary>From when to when every wait of this process ended refused, with less than <see cref="RefusalGap"/> between two; null once one was not.</summary>
    static (DateTime From, DateTime Last)? s_refused;

    /// <summary>Waits further apart than this may have met two different passes.</summary>
    static readonly TimeSpan RefusalGap = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Whether an open from WSL that was refused to the end of the wait was refused by the file's rights, which last, and not by a pass on
    /// Windows, which does not: the file opens for reading, which a pass's handle would refuse too, or it was refused for longer than any
    /// pass takes. Read as a busy lock, a file this user may not write kept every queue here waiting for ever and named no reason.
    /// </summary>
    static bool NotTheOtherSide(string path)
    {
        var now = Clock.UtcNow;
        var from = s_refused is { } r && now - r.Last < RefusalGap ? r.From : now;
        s_refused = (from, now);
        if (now - from > HostLoad.Fresh) return true;
        try
        {
            using var read = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 1);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
        // it may have been given back just before that read
        try
        {
            using var write = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete, bufferSize: 1);
            return false;
        }
        catch (UnauthorizedAccessException) { return true; }
        catch (IOException) { return false; }
    }

    /// <summary>
    /// <paramref name="surface"/> as this pass may judge by it. The machine's memory is not known without the lock, nor when the other
    /// surface's bookings come from a reading it sent before it last admitted something.
    /// </summary>
    internal Capacity.Surface Judge(Capacity.Surface surface)
    {
        if (surface.Machine is not { Unreadable: null } m) return surface;
        var why = Unreachable
            // switched on after this pass looked for the lock (Claim)
            ?? (m.Setting.Mode == Config.Switch.On && !Held ? "machine-memory was switched on just now" : null)
            ?? (Held && surface.Peer is { Reachable: true, Runs: null, Load: { } sent } && _theirs is { } t && sent.At <= t
                ? $"{(MachineMemory.OnWindows() ? "WSL" : "Windows")} has admitted work since it last sent its bookings" : null);
        return why is null ? surface : surface with { Machine = m with { Unreadable = why } };
    }

    public void Dispose()
    {
        _shared?.Dispose();
        _local?.Dispose();
    }
}
