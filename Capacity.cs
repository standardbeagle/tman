using System.Diagnostics;
using System.Text.Json;

namespace Tman;

/// <summary>What no queue on the machine may book: the user's own interactive headroom.</summary>
public sealed record UserReserve(double Cores, long MemMb);

/// <summary>
/// The physical machine this tman's surface shares with one other surface — a WSL distro and the
/// Windows install beside it. <see cref="Peer"/> is the other surface's tman home as this surface
/// can read it (`/mnt/c/Users/me/.tman` from WSL, `\\wsl.localhost\Ubuntu\home\me\.tman` from
/// Windows). <see cref="Share"/> is this surface's part of the machine when the peer cannot be read.
/// </summary>
public sealed record PhysicalHost(string Name, double Cores, long MemMb, double Share, string? Peer)
{
    public const double DefaultShare = 0.5;
}

/// <summary>
/// What a machine queue may book right now, once the user's reserve and the peer surface's
/// bookings are taken off the machine. THE RULE: a queue's effective budget is the smaller of what it
/// declares and what this surface may use, where this surface may use
/// <list type="bullet">
/// <item>with no physical-host: the host less the user reserve;</item>
/// <item>with a physical-host whose peer store reads: the machine less the reserve, less what the
/// peer has admitted, less the peer's load that none of its runs booked beyond its share of the
/// reserve, when the peer has published a fresh reading of its host (<see cref="HostLoad"/>) (on Windows the WSL VM's resident memory, if larger, stands for the WSL surface's
/// memory — it is the WSL surface's load, not the user's); with no fresh reading, never more than
/// <see cref="PhysicalHost.Share"/> of the machine less the reserve;</item>
/// <item>with a physical-host whose peer cannot be read in time: <see cref="PhysicalHost.Share"/> of
/// the machine less the reserve — never all of it;</item>
/// </list>
/// and never more than this surface itself sees (a WSL distro's memory is capped by `.wslconfig`).
/// A machine that declares neither a reserve nor a physical host keeps every queue's declared budget
/// exactly, as before either existed.
/// <para>
/// Each surface reads the other's run store at admission. Where the machine's memory account is on (<see cref="MachineMemory"/>) a pass
/// does so under one lock both kernels honour (<see cref="MachineGate"/>), so the two never admit into the same room at once. Elsewhere
/// nothing serializes them: two surfaces admitting in the same instant can both see the other's old bookings, and the machine can be
/// oversubscribed by at most one admission per surface until the next attempt.
/// </para>
/// </summary>
public static class Capacity
{
    /// <summary>How long a peer store read may take before the static share is used instead.</summary>
    internal static TimeSpan PeerTimeout = TimeSpan.FromSeconds(2);

    /// <summary>
    /// A peer run that is not a hold and has not saved for this long is an orphan its own tman has
    /// not swept yet; it books nothing here. Runners save at least every tick and a queued waiter at
    /// least every minute.
    /// </summary>
    internal static readonly TimeSpan PeerStale = TimeSpan.FromMinutes(10);

    /// <summary>The label a run carries when its work runs on the peer surface: <c>on=peer</c>.</summary>
    public const string OnLabel = "on", OnPeer = "peer";

    /// <summary>
    /// True when <paramref name="r"/>'s work runs on the peer surface (<c>on=peer</c>): it books this
    /// surface's queue, but its load is in the PEER's host figures, never in this host's. So it explains
    /// none of this host's load (<see cref="Admission.UnattributedLoad"/>, <see cref="HostLoad.Publish"/>)
    /// and the peer, which measures it as its own unbooked load, does not charge it again as one of this
    /// surface's bookings (<see cref="ReadPeerStore"/>). Each of the three counted it a second time or
    /// hid as much real load: a 6-core Windows CI job held in WSL took 6 cores of the WSL VM's own
    /// unbooked load out of what WSL charged, and was charged twice on the Windows side — once as
    /// Windows host load, once as a WSL booking (2026-12-12, checking the beagle-ab over-admission).
    /// </summary>
    internal static bool RunsOnPeer(RunRecord r) => OnPeerBy(r.Labels);

    /// <summary><see cref="RunsOnPeer"/> for work that has no record yet.</summary>
    internal static bool OnPeerBy(IReadOnlyDictionary<string, string>? labels) =>
        labels is not null && labels.TryGetValue(OnLabel, out var on) && on == OnPeer;

    /// <summary>
    /// What this surface's live admitted runs labelled <c>on=peer</c> booked; settable for tests. Production
    /// reads this surface's store, only when the peer has outside load to take it from.
    /// </summary>
    internal static Func<Admission.AdmissionCost?> OwnPeerWork = () =>
    {
        double cores = 0;
        long mem = 0;
        foreach (var r in Store.LoadLive())
        {
            if (r.AdmittedUtc is null || r.IsFinished) continue;
            if (!RunsOnPeer(r)) continue;
            cores += r.AdmittedCores ?? 0;
            mem += r.AdmittedMemMb ?? 0;
        }
        return new Admission.AdmissionCost(cores, mem);
    };

    /// <summary>Settable so a test can fake the WSL VM's memory; production reads the vmmem processes.</summary>
    internal static Func<long?> MeasureWslVmMemMb = WslVmMemMb;

    /// <summary>What the peer surface was found to book, or why it could not be read.</summary>
    /// <param name="Load">The peer's own published host reading (<see cref="HostLoad"/>), stale or not; null when it has none.</param>
    /// <param name="Outside">
    /// The peer's load that none of its runs booked, beyond its share of the user's reserve, as this
    /// surface charges it; null when its reading is absent or stale — unknown, and charged nothing.
    /// </param>
    /// <param name="Here">
    /// What the peer booked for work that runs on THIS surface (its records labelled <c>on=peer</c>: the WSL
    /// broker's hold for a Windows CI job, bt-e2e's reservation for a Windows E2E run). It is this surface's
    /// work, booked ahead of its load, so it comes off this surface's budget as its own bookings do.
    /// </param>
    /// <param name="Runs">The peer's live admitted records themselves, <c>on=peer</c> ones included; null when only the peer's own sums could be read.</param>
    public sealed record PeerReading(string Store, bool Reachable, double Cores, long MemMb, long? VmMemMb, string? Error,
        HostLoad.Reading? Load = null, Admission.AdmissionCost? Outside = null, Admission.AdmissionCost? Here = null,
        IReadOnlyList<RunRecord>? Runs = null);

    /// <summary>
    /// This surface's own use as the peer's host figures contain it — in WSL, the VM: busy cores, and
    /// memory not free (page cache included, which the VM holds of Windows). Settable for tests.
    /// </summary>
    internal static Func<Host.Usage?> MeasureSelfAsGuest = () =>
        Admission.MeasureHost() is { } u ? u with { MemMb = Host.MemNotFreeMb() ?? u.MemMb } : null;

    /// <summary>The surface's share of the machine at one instant.</summary>
    /// <param name="Cores">Cores this surface's queues may book between them; null when nothing limits the declared budgets.</param>
    public sealed record Surface(UserReserve? Reserve, PhysicalHost? Physical, PeerReading? Peer, double? Cores, long? MemMb)
    {
        /// <summary>The machine's own memory account (<see cref="MachineMemory"/>); null where none is kept.</summary>
        internal MachineMemory.State? Machine { get; init; }

        /// <summary>
        /// The cores left here before the other surface's unbooked load comes off, and the most this surface may book whatever that load is; null
        /// where that load is not known.
        /// </summary>
        internal (double Cores, double AtMost)? BeforeOutside { get; init; }

        /// <summary>True when budgets are cut to the surface; false when declared budgets stand as written.</summary>
        public bool Limits => Cores is not null;
    }

    /// <summary>The surface as the machine config declares it, reading the peer store if there is one.</summary>
    public static Surface Current() => Compute(Config.MachineUserReserve(), Config.MachinePhysicalHost());

    /// <summary>
    /// The peer's unbooked load beyond its part of the reserve: the user's own load on that side eats the reserve there first, as this side's
    /// does here (<see cref="BeyondReserve"/>). Null when the peer's reading is absent or too old. <paramref name="self"/> is this side's own use,
    /// asked for only where the peer's figures contain it.
    /// </summary>
    internal static Admission.AdmissionCost? OutsideOf(HostLoad.Reading? load, PhysicalHost physical, UserReserve reserve, Func<Host.Usage?> self)
    {
        if (HostLoad.Unattributed(load, Clock.UtcNow, load is { Os: "windows" } && !OperatingSystem.IsWindows() ? self() : null) is not { } u) return null;
        var peerShare = 1 - physical.Share;
        var outside = new Admission.AdmissionCost(Math.Max(0, u.Cores - reserve.Cores * peerShare), Math.Max(0, u.MemMb - (long)(reserve.MemMb * peerShare)));
        // Work this surface booked for the peer side (a hold labelled on=peer: the WSL broker's hold for a Windows CI job) is in the peer's host
        // figures as unbooked load AND in this surface's own bookings. Charged once: it comes off the peer's outside load. On 2026-12-06 a 6-core
        // Windows CI job showed as a 6-core hold and as ~6 cores of Windows outside load, and the WSL surface fell from 10 cores to 2-5.
        return (outside.Cores > 0 || outside.MemMb > 0) && OwnPeerWork() is { } w && (w.Cores > 0 || w.MemMb > 0)
            ? new Admission.AdmissionCost(Math.Max(0, outside.Cores - w.Cores), Math.Max(0, outside.MemMb - w.MemMb))
            : outside;
    }

    /// <summary>
    /// The cores of <see cref="OutsideOf"/> now, for a side with a peer store that says so; else null. Bounded, for the watcher, which gives the
    /// <paramref name="busyHere"/> it read itself: <see cref="MeasureSelfAsGuest"/> takes the CPU sample admission measures its window from.
    /// </summary>
    internal static double? OutsideCores(double busyHere)
    {
        if (Config.MachinePhysicalHost() is not { Peer: { } store } physical) return null;
        // a stopped distro behind \\wsl.localhost can hang an open; the watcher must not hang with it
        var read = Task.Run(() => HostLoad.Read(store));
        // where the peer's store cannot be read, the peer may have written its reading into this one (ReadPeer)
        return OutsideOf((read.Wait(TimeSpan.FromSeconds(1)) ? read.Result : null) ?? HostLoad.Read(Store.Root, HostLoad.PeerFileName), physical, Config.MachineUserReserve() ?? new UserReserve(0, 0),
            () => new Host.Usage(busyHere, 0))?.Cores;
    }

    internal static Surface Compute(UserReserve? reserve, PhysicalHost? physical)
    {
        if (reserve is null && physical is null) return new Surface(null, null, null, null, null);
        var r = reserve ?? new UserReserve(0, 0);
        if (physical is null)
            return new Surface(reserve, null, null, Math.Max(0, Host.Cores - r.Cores), Math.Max(0, Host.MemMb - r.MemMb));

        var usableCores = Math.Max(0, physical.Cores - r.Cores);
        var usableMem = Math.Max(0, physical.MemMb - r.MemMb);
        PeerReading? peer = physical.Peer is { } store ? ReadPeer(store) : null;
        double cores;
        long mem;
        (double Cores, double AtMost)? beforeOutside = null;
        if (peer is { Reachable: true })
        {
            var outside = OutsideOf(peer.Load, physical, r, MeasureSelfAsGuest);
            peer = peer with { Outside = outside };
            // Work the peer booked that runs HERE (on=peer). The peer charges it to itself and takes it off
            // what it charges as this host's outside load; this surface must book it as its own, or both
            // sides admit into the same cores: on 2026-12-12 beagle-ab's WSL side held a 6-core Windows CI job
            // and a 12-core E2E reservation for Windows, and the Windows surface, which measures none of its
            // own load, judged its budget as if neither existed.
            var here = peer.Here ?? new Admission.AdmissionCost(0, 0);
            // on Windows the WSL VM's resident memory, if larger, stands for everything the WSL side
            // holds, booked or not, so its unbooked memory is inside it already
            var peerMem = Math.Max(peer.MemMb + (outside?.MemMb ?? 0), peer.VmMemMb ?? 0);
            cores = usableCores - peer.Cores - (outside?.Cores ?? 0) - here.Cores;
            mem = usableMem - peerMem - here.MemMb;
            // A peer whose reading is absent or stale may be running anything its bookings do not show:
            // on 2026-12-05 the Windows sides of beagle-ab and build1 ran CI and a spinning wsl.exe at
            // 100% with no fresh reading, and WSL booked as if they were idle. Unknown is not zero: this
            // surface then books no more than its share.
            // A peer that says it cannot read THIS surface admits up to its own share whatever this side has
            // booked, so this side keeps to the rest: two surfaces that each judge the whole machine by a
            // different picture oversubscribe it (a Windows session that cannot open \\wsl.localhost beside a
            // WSL distro whose /mnt/c is not mounted: beagle-ab, 2026-12-12).
            var peerBlind = peer.Load is { SeesPeer: false } blind && (Clock.UtcNow - blind.At).Duration() <= HostLoad.Fresh;
            if (outside is null || peerBlind)
            {
                cores = Math.Min(cores, usableCores * physical.Share);
                mem = Math.Min(mem, (long)(usableMem * physical.Share));
            }
            if (outside is not null)
                beforeOutside = (usableCores - peer.Cores - here.Cores, Math.Min(Host.Cores, peerBlind ? usableCores * physical.Share : usableCores));
        }
        else
        {
            // unreachable, or no peer named: the static split, never the whole machine
            cores = usableCores * physical.Share;
            mem = (long)(usableMem * physical.Share);
        }
        // work on the other surface lives in the machine's memory and runs on its cores, not in what this kernel sees: its account is
        // taken before the cut to the VM
        var machine = MachineMemory.Of(physical, r.MemMb, peer, Math.Max(0, cores));
        cores = Math.Clamp(cores, 0, Host.Cores);
        mem = Math.Clamp(mem, 0, Host.MemMb);
        return new Surface(reserve, physical, peer, cores, mem) { Machine = machine, BeforeOutside = beforeOutside };
    }

    /// <summary>The memory this surface's system has at all, MB; settable for tests.</summary>
    internal static Func<long> MeasureHostMb = () => Host.MemMb;

    /// <summary>
    /// <paramref name="queue"/> with its budget cut to what <paramref name="surface"/> may book; the
    /// queue itself when the surface limits nothing.
    /// </summary>
    public static NamedQueue Effective(NamedQueue queue, Surface surface)
    {
        if (!surface.Limits) return queue;
        var cut = queue with
        {
            Cores = Math.Min(queue.Cores, surface.Cores!.Value), MemMb = Math.Min(queue.MemMb, surface.MemMb!.Value), PeerBusy = PeerBusy(surface),
            BeforeOutside = surface.BeforeOutside is { } b ? (b.Cores, Math.Min(queue.Cores, b.AtMost)) : null,
            PeerStays = PeerStays(surface) ? (surface.MemMb.Value, Math.Min(MeasureHostMb(), surface.MemMb.Value + PeerEndingMb(surface))) : null,
        };
        return surface.Machine is { Setting.Mode: Config.Switch.On } m ? OnTheMachine(cut, queue, surface, m) : cut;
    }

    /// <summary><paramref name="cut"/>, the effective <paramref name="queue"/>, judged by the machine's one account as well.</summary>
    internal static NamedQueue OnTheMachine(NamedQueue cut, NamedQueue queue, Surface surface, MachineMemory.State machine)
    {
        var ends = MachineMemory.PeerEnds(machine);
        return cut with
        {
            Machine = MachineMemory.Account(machine, queue.Name, Clock.UtcNow),
            PeerBusy = cut.PeerBusy || MachineMemory.OtherQueuesBusy(machine, queue.Name),
            Reach = (Math.Min(queue.Cores, Math.Min(Host.Cores, surface.Cores!.Value + ends.Cores)),
                     Math.Min(queue.MemMb, Math.Min(Host.MemMb, surface.MemMb!.Value + ends.MemMb))),
        };
    }

    /// <summary>
    /// Whether the other surface of this machine has work booked: its own admissions, or work it booked to run on
    /// this surface (on=peer). An unreadable peer is not counted busy: this surface already keeps to its share
    /// then, and waiting on what it cannot see would hold a large run back for as long as the peer stays unread.
    /// Work that never ends (<see cref="Admission.NeverEnds"/>) is not counted either, or a run larger than what it leaves
    /// would never start: on 2026-12-23 five standing containers of 0.05 cores were booked on beagle-ab and three on build1.
    /// </summary>
    public static bool PeerBusy(Surface surface) => PeerBooks(surface) is { } p
        && (p.Runs is { } runs ? runs.Any(r => Books(r) && !Admission.NeverEnds(r)) : p.Load?.NeverEnds != true);

    /// <summary>Whether the other surface has work booked that never ends, whatever else it has (<see cref="NamedQueue.PeerStays"/>).</summary>
    internal static bool PeerStays(Surface surface) => PeerBooks(surface) is { } p
        && (p.Runs is { } runs ? runs.Any(r => Books(r) && Admission.NeverEnds(r)) : p.Load?.NeverEnds == true);

    /// <summary>The memory booked by the other surface's work that ends; 0 where only its reading is known, which says all of it stays or nothing.</summary>
    static long PeerEndingMb(Surface surface) =>
        surface.Peer?.Runs?.Where(r => Books(r) && !Admission.NeverEnds(r)).Sum(r => r.AdmittedMemMb ?? 0) ?? 0;

    static PeerReading? PeerBooks(Surface surface) =>
        surface.Peer is { Reachable: true } p && (p.Cores > 0 || p.MemMb > 0 || p.Here is { } h && (h.Cores > 0 || h.MemMb > 0)) ? p : null;

    /// <summary>Whether <paramref name="r"/> books anything of the machine.</summary>
    internal static bool Books(RunRecord r) => r.AdmittedCores > 0 || r.AdmittedMemMb > 0;

    /// <summary>
    /// Why a waiter that would fit this queue without the other surface's bookings does not, naming them; null when they are not what
    /// keeps it out. Without it the queue reads as idle with a small budget (build4, 2026-12-23: two CI jobs booked in WSL held 3 of 6 cores,
    /// and a 4.4-core run waited under "budget 3, booked 0").
    /// </summary>
    internal static string? HeldByPeer(Admission.AdmissionCost cost, IReadOnlyList<Admission.AdmissionCost> admitted, NamedQueue judged, NamedQueue queue, Surface surface)
    {
        if (PeerBooks(surface) is not { } p) return null;
        var (cores, mem) = (p.Cores + (p.Here?.Cores ?? 0), p.MemMb + (p.Here?.MemMb ?? 0));
        var without = judged with
        {
            Cores = Math.Min(queue.Cores, judged.Cores + cores), MemMb = Math.Min(queue.MemMb, judged.MemMb + mem), PeerStays = null,
            // our own other queues are waited for whatever the other surface does (OnTheMachine)
            PeerBusy = surface.Machine is { Setting.Mode: Config.Switch.On } own && MachineMemory.OtherQueuesBusy(own, queue.Name),
            Machine = judged.Machine is { } m ? m with { Cores = m.Cores + cores, MemMb = m.MemMb + mem } : null,
        };
        if (Admission.Fits(cost, admitted, judged) || !Admission.Fits(cost, admitted, without)) return null;
        // alone here, a run is held to what the work there that never ends leaves, not to this queue's budget (Admission.Fits)
        var memLeft = admitted.Count == 0 && !judged.PeerBusy && judged.PeerStays is { } s ? s.NowMb : judged.MemMb;
        var coresLeft = judged.Cores;
        // on the machine's one account the machine's figures bind too, and alone for work that runs on the other surface; its memory binds work in
        // a VM of a fixed size not at all (Admission.CoresFit, MachineMemFits)
        if (judged.Machine is { } account)
            (coresLeft, memLeft) = cost.OnPeer ? (account.Cores, account.MemMb) : (Math.Min(coresLeft, account.Cores), account.CountsAll ? Math.Min(memLeft, account.MemMb) : memLeft);
        // what ends first, then the largest, and only a few: the note is one line
        var named = p.Runs?.Where(Books).OrderBy(Admission.NeverEnds).ThenByDescending(r => r.AdmittedCores ?? 0).ThenBy(r => r.Id, StringComparer.Ordinal).Take(3)
            .Select(r => $"{Admission.Who(r)} {r.AdmittedCores ?? 0:0.##}").ToList();
        var more = (p.Runs?.Count(Books) ?? 0) - (named?.Count ?? 0);
        return $"waiting for the other surface of this machine ({(MachineMemory.OnWindows() ? "WSL" : "Windows")}): it has {cores:0.##} cores and {Canon.Mem(mem)} booked"
            + (named is { Count: > 0 } ? $" ({string.Join(", ", named)}{(more > 0 ? $" and {more} more" : "")})" : "")
            + $"; {coresLeft:0.##} cores and {Canon.Mem(memLeft)} are left here{(admitted.Count > 0 ? $" ({admitted.Sum(a => a.Cores):0.##} booked by this queue's own runs)" : "")}, and this run needs {cost.Cores:0.##} and {Canon.Mem(cost.MemMb)}";
    }

    /// <summary>
    /// Unattributed load as admission books it: the user's own processes eat the reserve first, and
    /// only what is beyond it is charged beside the queue's admissions.
    /// </summary>
    /// <remarks>
    /// On a physical host shared with a peer the reserve covers the user's load on both surfaces, so
    /// each side's unattributed load eats only its <see cref="PhysicalHost.Share"/> of it here, and
    /// the peer's eats the rest where this surface charges it (<see cref="Compute"/>): the reserve is
    /// spent once, not once per side. A virtual machine too small to hold the reserve back
    /// (<see cref="HoldsReserve"/>) has none of its memory left out of its budget, so it covers none there:
    /// taken as covered, 3 GB of the user's programs in build4's 3.9 GB distro counted as nothing, and the
    /// queue would have booked its whole 3.5 GB beside them (2026-12-23). Cores are the machine's on both sides.
    /// </remarks>
    /// <param name="hostMb">This surface's memory; null for what this host has.</param>
    public static Admission.AdmissionCost? BeyondReserve(Admission.AdmissionCost? unattributed, Surface surface, long? hostMb = null)
    {
        if (unattributed is not { } u || surface.Reserve is not { } r) return unattributed;
        var share = surface.Physical is { } p ? p.Share : 1;
        var coveredMb = surface.Physical is null || HoldsReserve(hostMb ?? Host.MemMb, r.MemMb) ? (long)(r.MemMb * share) : 0;
        return new Admission.AdmissionCost(Math.Max(0, u.Cores - r.Cores * share), Math.Max(0, u.MemMb - coveredMb));
    }

    /// <summary>
    /// Whether a surface of <paramref name="hostMb"/> can hold the machine's reserve back and still work. The reserve is the machine's: a
    /// virtual machine of less than twice the reserve leaves it to the other side. The floor and admission both ask this; admission only on a machine shared with a peer.
    /// </summary>
    internal static bool HoldsReserve(long hostMb, long reserveMb) => reserveMb * 2 <= hostMb;

    /// <summary>
    /// The peer surface's admitted bookings, read from its run store within <see cref="PeerTimeout"/>.
    /// A store path that is absent, a read that does not finish in time (a stopped distro behind
    /// `\\wsl.localhost`), or a record this tman cannot read is unreachable: an undercount would hand
    /// this surface the peer's share.
    /// </summary>
    internal static PeerReading ReadPeer(string store)
    {
        var read = Task.Run(() => ReadPeerStore(store));
        PeerReading failed;
        try
        {
            if (read.Wait(PeerTimeout) && read.Result.Reachable) return read.Result;
            failed = read.IsCompleted ? read.Result : new PeerReading(store, false, 0, 0, null, $"no answer within {Canon.Duration(PeerTimeout)}");
        }
        catch (AggregateException e)
        {
            failed = new PeerReading(store, false, 0, 0, null, e.InnerException?.Message ?? e.Message);
        }
        // The peer's store could not be read here, but the peer may have written its reading into this
        // store (HostLoad.PeerFileName). Fresh, it carries the peer's live bookings and its host's load,
        // which is what admission needs from the peer.
        if (HostLoad.Read(Store.Root, HostLoad.PeerFileName) is { } own && (Clock.UtcNow - own.At).Duration() <= HostLoad.Fresh)
            return new PeerReading(store, true, own.BookedCores, own.BookedMemMb,
                OperatingSystem.IsWindows() ? MeasureWslVmMemMb() : null,
                $"{failed.Error}; read the peer's own reading from {HostLoad.PeerFileName} instead", Load: own,
                Here: new Admission.AdmissionCost(own.ForPeerCores, own.ForPeerMemMb));
        return failed;
    }

    static PeerReading ReadPeerStore(string store)
    {
        var runs = Path.Combine(store, "runs");
        if (!Directory.Exists(runs)) return new PeerReading(store, false, 0, 0, null, $"{runs} does not exist");
        double cores = 0, hereCores = 0;
        long mem = 0, hereMem = 0;
        var admitted = new List<RunRecord>();
        var now = Clock.UtcNow;
        // A finished record never books again, and the peer keeps them for days: beagle-ab's Windows
        // store held 446, which took 4.5s to open one by one through WSL's /mnt/c — every read
        // overran PeerTimeout and the surface fell back to its share. Listing is cheap (37ms there);
        // opening is not. So a record seen finished once is never opened again.
        var known = FinishedPeerRuns.Load(store);
        var present = new List<string>();
        var learned = new List<string>();
        foreach (var f in Directory.EnumerateFiles(runs, "*.json"))
        {
            var id = Path.GetFileNameWithoutExtension(f);
            present.Add(id);
            if (known.Contains(id)) continue;
            RunRecord? r;
            try
            {
                using var reader = new StreamReader(Store.OpenForRead(f));
                r = JsonSerializer.Deserialize(reader.ReadToEnd(), RunRecordJsonContext.Default.RunRecord);
            }
            catch (FileNotFoundException) { continue; }
            catch (JsonException) { continue; }
            catch (UnauthorizedAccessException) { continue; }
            if (r is null) continue;
            if (r.Schema != RunRecord.CurrentSchema)
                return new PeerReading(store, false, 0, 0, null, $"the peer's records are schema {r.Schema}, this tman reads {RunRecord.CurrentSchema}");
            if (r.IsFinished)
            {
                learned.Add(id);
                // saved as it goes: a read that overruns PeerTimeout still leaves the next one less to open
                if (learned.Count % FinishedPeerRuns.SaveEvery == 0) FinishedPeerRuns.Save(store, known, learned, present: null);
                continue;
            }
            if (r.AdmittedUtc is null) continue;
            if (!r.Hold && now - r.HeartbeatUtc > PeerStale) continue;
            admitted.Add(r);
            // work the peer booked to run here: not the peer's load but this surface's own (Here)
            if (RunsOnPeer(r))
            {
                hereCores += r.AdmittedCores ?? 0;
                hereMem += r.AdmittedMemMb ?? 0;
                continue;
            }
            cores += r.AdmittedCores ?? 0;
            mem += r.AdmittedMemMb ?? 0;
        }
        if (learned.Count > 0 || known.Count > present.Count) FinishedPeerRuns.Save(store, known, learned, present);
        return new PeerReading(store, true, cores, mem, OperatingSystem.IsWindows() ? MeasureWslVmMemMb() : null, null,
            Load: HostLoad.Read(store), Here: new Admission.AdmissionCost(hereCores, hereMem), Runs: admitted);
    }

    /// <summary>
    /// Windows: the resident memory of the WSL VM (`vmmem`, `VmmemWSL`), which is the WSL surface's
    /// load. Null elsewhere, or when no VM is running.
    /// </summary>
    static long? WslVmMemMb()
    {
        if (!OperatingSystem.IsWindows()) return null;
        long bytes = 0;
        bool any = false, failed = false;
        foreach (var name in new[] { "vmmem", "VmmemWSL" })
        {
            Process[] found;
            try { found = Process.GetProcessesByName(name); }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { failed = true; continue; }
            foreach (var p in found)
            {
                using (p)
                {
                    try { bytes += p.WorkingSet64; any = true; }
                    // one that ended since it was listed holds nothing
                    catch (InvalidOperationException) { }
                    catch (System.ComponentModel.Win32Exception) { failed = true; }
                }
            }
        }
        return any ? bytes / (1024 * 1024) : failed ? null : 0;
    }
}

/// <summary>
/// The peer's run ids this surface has already read as finished, kept in its own store
/// (<c>peer-finished.txt</c>: the peer store's path, then one id per line). Only ever a cache: a
/// missing, foreign or unwritable file means every record is opened, as before.
/// </summary>
static class FinishedPeerRuns
{
    internal const int SaveEvery = 64;

    static string PathFor => Path.Combine(Store.Root, "peer-finished.txt");

    internal static HashSet<string> Load(string store)
    {
        try
        {
            var lines = File.ReadAllLines(PathFor);
            if (lines.Length == 0 || lines[0] != store) return [];
            return [.. lines.Skip(1).Where(l => l.Length > 0)];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }

    /// <summary>
    /// Known plus learned; when <paramref name="present"/> is given (a whole listing), ids the peer
    /// has since pruned are dropped so the file stays the size of the peer's store.
    /// </summary>
    internal static void Save(string store, HashSet<string> known, List<string> learned, List<string>? present)
    {
        IEnumerable<string> ids = known.Concat(learned);
        if (present is not null) { var here = present.ToHashSet(); ids = ids.Where(here.Contains); }
        var tmp = $"{PathFor}.{Environment.ProcessId}-{Environment.CurrentManagedThreadId}.tmp";
        try
        {
            Directory.CreateDirectory(Store.Root);
            File.WriteAllLines(tmp, ids.Distinct().Prepend(store));
            StoreRename.Replace(tmp, PathFor);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            try { File.Delete(tmp); } catch (Exception d) when (d is IOException or UnauthorizedAccessException) { }
        }
    }
}
