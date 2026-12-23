using System.Globalization;
using System.Text.Json;

namespace Tman;

/// <summary>Whether a surface is struggling, as it tells the surface beside it (<see cref="Watcher"/>).</summary>
/// <param name="Windows">It is the Windows side, whose memory trouble is the whole computer's.</param>
public sealed record HostPressure(DateTime At, bool Memory, bool Cpu, bool Windows);

/// <summary>
/// What a surface last measured of its host, published in its own store (<c>host-load.json</c>) for
/// the peer surface on the same physical machine to read. A WSL distro's /proc/stat sees only its
/// VM, so the Windows side's own load — a GitHub Actions runner, a browser, anything Windows runs
/// that tman did not start — was invisible to it: it read the Windows store's BOOKINGS and nothing
/// else. Each surface now says what its host is using and how much of that its own admitted runs
/// account for; the peer charges the rest (see <see cref="Capacity"/>).
/// <para>
/// Written when the surface measures — each admission attempt on a machine that declares a
/// physical host — never by a background thread: a surface where no tman is admitting publishes
/// nothing, and its file goes stale.
/// </para>
/// </summary>
public static class HostLoad
{
    public const string FileName = "host-load.json";

    /// <summary>One published measurement.</summary>
    /// <param name="Os"><c>linux</c> or <c>windows</c>: a Windows host's figures include the WSL VM, which the WSL reader takes off.
    /// Any other value (dev-setup's Host-Load task writes <c>windows-without-wsl</c>, averaged over a minute with the
    /// VM already out) is charged as written.</param>
    /// <param name="HostCores">Busy cores on the whole host this surface sees.</param>
    /// <param name="HostMemMb">Memory in use on that host.</param>
    /// <param name="BookedCores">What this surface's live admitted runs account for: measured cores, else booked.</param>
    /// <param name="BookedMemMb">Their booked memory.</param>
    /// <param name="ForPeerCores">What this surface's live admitted runs labelled <c>on=peer</c> booked: work that runs on
    /// the PEER, which the peer books as its own (<see cref="Capacity.PeerReading.Here"/>). Zero from an older tman.</param>
    /// <param name="ForPeerMemMb">Their booked memory.</param>
    /// <param name="SeesPeer">Whether this surface could read the peer's bookings when it measured; false makes the peer keep
    /// to its share, since this side may then admit its own share whatever the peer booked. Null from an older tman.</param>
    /// <param name="TotalMb">Windows only: the machine's physical memory (<see cref="MachineMemory"/>).</param>
    /// <param name="FreeMb">Windows only: how much of it is free now.</param>
    /// <param name="VmMb">Windows only: what the WSL VM holds of it, 0 when none runs.</param>
    /// <param name="VmSizeMb">WSL only: the memory its VM is configured with.</param>
    /// <param name="HostUnknown">True when the host's use was not measured: the bookings count, <paramref name="HostCores"/> and <paramref name="HostMemMb"/> do not.</param>
    /// <param name="HostAt">When the host's use was measured, where that was before <paramref name="At"/>: carried over by a pass that could not measure it.</param>
    /// <param name="MachineMemory">The writer's <c>machine-memory</c> switch. Null from a tman that has none: it takes no lock and leaves no kept room.</param>
    /// <param name="NeverEnds">Whether all that is booked here, for either surface, is work that never ends (<see cref="Admission.NeverEnds"/>), so a
    /// peer that has only this file does not wait for it. Null from an older tman: it counts as work that ends.</param>
    /// <param name="RunnerMem">Windows only: what each CI runner's processes hold; carried over by a writer that does not measure it.</param>
    public sealed record Reading(DateTime At, string Os, double HostCores, long HostMemMb, double BookedCores, long BookedMemMb,
        double ForPeerCores = 0, long ForPeerMemMb = 0, bool? SeesPeer = null, HostPressure? Pressure = null,
        long? TotalMb = null, long? FreeMb = null, long? VmMb = null, long? VmSizeMb = null, RunnerMemory? RunnerMem = null,
        Ending? Ends = null, bool? HostUnknown = null, DateTime? HostAt = null, string? MachineMemory = null,
        bool? NeverEnds = null)
    {
        /// <summary>When <see cref="HostCores"/> and <see cref="HostMemMb"/> were measured.</summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public DateTime MeasuredAt => HostAt is { } at && at < At ? at : At;
    }

    /// <summary>
    /// What a surface's admitted work that something projects to end is charged: all of it, and the part whose memory is on the other
    /// surface. A reader that has only this file, not the records, tells by it what room will come back (<see cref="MachineMemory.PeerEnds"/>).
    /// </summary>
    public sealed record Ending(double Cores, long MemMb, long ForPeerMemMb)
    {
        internal static Ending Of(IEnumerable<RunRecord> runs)
        {
            double cores = 0;
            long mem = 0, forPeer = 0;
            foreach (var r in runs)
            {
                if (r.AdmittedUtc is null || r.IsFinished || !Admission.Projected(r)) continue;
                var charge = Admission.ChargeOf(r);
                cores += charge.Cores;
                mem += charge.MemMb;
                if (Capacity.RunsOnPeer(r)) forPeer += charge.MemMb;
            }
            return new(cores, mem, forPeer);
        }
    }

    /// <summary>What each CI runner's processes hold on Windows, MB by runner name, as dev-setup's Host-Load task measured it at <paramref name="At"/>.</summary>
    public sealed record RunnerMemory(DateTime At, Dictionary<string, long> Mb);

    static HostPressure? OwnPressure(PressureState? s) => s is null ? null : new HostPressure(s.AtUtc, s.Memory, s.Cpu, OperatingSystem.IsWindows());

    /// <summary>
    /// Publishes the pressure alone, as it is judged, beside the load this surface last published. A store with no reading yet
    /// gets a whole one. Nothing on a machine that shares no physical host.
    /// </summary>
    internal static void PublishPressure(PressureState state)
    {
        if (Config.MachinePhysicalHost() is null) return;
        if (Read(Store.Root) is { } last) Send(last with { Pressure = OwnPressure(state) });
        else Publish(Store.LoadLive(), Clock.UtcNow);
    }

    static HostPressure? s_peerPressure;

    /// <summary>
    /// The other surface's pressure, or null when it publishes none that is fresh: from the copy it writes into this store,
    /// else from its own. The last one seen stands until it goes stale, because another writer of the peer's file (a
    /// scheduled task that publishes only load) drops it for seconds at a time.
    /// </summary>
    internal static HostPressure? PeerPressure(DateTime now)
    {
        if (PeerStore() is not { } store) return null;
        bool Usable(HostPressure? p) => p is not null && (now - p.At).Duration() <= PressureState.Fresh;
        var seen = Read(Store.Root, PeerFileName)?.Pressure;
        if (!Usable(seen))
        {
            // a stopped distro behind \\wsl.localhost can hang an open; the watcher must not hang with it
            var read = Task.Run(() => Read(store)?.Pressure);
            seen = read.Wait(TimeSpan.FromSeconds(1)) ? read.Result : null;
        }
        if (Usable(seen)) s_peerPressure = seen;
        return Usable(s_peerPressure) ? s_peerPressure : null;
    }

    /// <summary>How old a published reading may be and still say what the peer's host is doing now.</summary>
    internal static readonly TimeSpan Fresh = TimeSpan.FromMinutes(2);

    /// <summary>What the host is using; settable so a test can fake it. Linux reads /proc, Windows GetSystemTimes and GlobalMemoryStatusEx.</summary>
    internal static Func<Host.Usage?> Measure = () =>
        OperatingSystem.IsWindows() ? (Host.LoadMeasured ? Host.MeasureWindowsUsage() : null) : Admission.MeasureHost();

    /// <summary>
    /// Measures the host and writes this surface's reading beside its runs. Every live admitted run
    /// in <paramref name="all"/>, of any queue, is this surface's booked work; a run with no queue is
    /// not booked and counts as load like any other the peer cannot otherwise see. Best effort: a
    /// store that cannot be written costs the peer its reading, which it then treats as unknown.
    /// </summary>
    /// <param name="seesPeer">Whether this surface read the peer's bookings for the same pass (published as <see cref="Reading.SeesPeer"/>).</param>
    public static void Publish(IEnumerable<RunRecord> all, DateTime now, bool? seesPeer = null)
    {
        // the first pass of a process has no CPU reading yet. Where both surfaces keep one memory account the other one waits for this
        // surface's bookings after every admission, so they go out without it
        var (unknown, os) = (false, OperatingSystem.IsWindows() ? "windows" : "linux");
        DateTime? hostAt = null;
        var mode = Tman.MachineMemory.Settings().Mode;
        if (Measure() is not { } host)
        {
            if (mode != Config.Switch.On) return;
            // what this surface last measured, while that is fresh; else the reading says that it does not know. It keeps the time it was
            // measured at, or pass after pass that cannot measure would call the same old figure new
            (host, unknown, os, hostAt) = Read(Store.Root) is { HostUnknown: not true } last && (now - last.MeasuredAt).Duration() <= Fresh
                ? (new Host.Usage(last.HostCores, last.HostMemMb), false, last.Os, last.MeasuredAt) : (new Host.Usage(0, 0), true, os, (DateTime?)null);
        }
        var records = all as IReadOnlyCollection<RunRecord> ?? all.ToList();
        double cores = 0, forPeerCores = 0;
        long mem = 0, forPeerMem = 0;
        foreach (var r in records)
        {
            if (r.AdmittedUtc is null || r.IsFinished) continue;
            // booked here, running on the peer: the peer's host figures hold it, not this host's, and the
            // peer books it as its own from ForPeer*
            if (Capacity.RunsOnPeer(r))
            {
                forPeerCores += r.AdmittedCores ?? 0;
                forPeerMem += r.AdmittedMemMb ?? 0;
                continue;
            }
            cores += r.CurrentCores ?? r.AdmittedCores ?? 0;
            // memory as admission charges it: the larger of its booking and what it holds now
            mem += Admission.ChargeOf(r).MemMb;
        }
        var windows = OrUnknown(Tman.MachineMemory.MeasureWindowsMemory);
        var reading = new Reading(now, os, host.Cores, host.MemMb, cores, mem,
            forPeerCores, forPeerMem, seesPeer, OwnPressure(PressureState.Current(now)),
            windows?.TotalMb, windows?.FreeMb, windows is null ? null : OrUnknown(Capacity.MeasureWslVmMemMb),
            windows is null ? OrUnknown(Tman.MachineMemory.MeasureVmSizeMb) : null, windows is null ? null : Read(Store.Root)?.RunnerMem,
            Ending.Of(records), unknown ? true : null, hostAt, mode.ToString().ToLowerInvariant(),
            records.Where(r => r is { AdmittedUtc: not null, IsFinished: false } && Capacity.Books(r)).All(Admission.NeverEnds));
        Send(reading);

        // sent before anything is admitted: a figure that cannot be read is left out, and the pass goes on
        T? OrUnknown<T>(Func<T?> measure)
        {
            try { return measure(); }
            catch (Exception e) { Measured.Fault("host-load", e, now); return default; }
        }
    }

    /// <summary>Writes a reading to this store and, best effort, a copy into the peer's.</summary>
    static void Send(Reading reading)
    {
        Write(Store.Root, reading);
        // A copy in the peer's own store, for a peer that cannot read this store: Windows reaches a WSL
        // store only through \\wsl.localhost, which a Windows logon session other than the one that
        // owns the WSL instance (an ssh session, a service) does not see, and which listed 12,743 run
        // records too slowly for the peer timeout where it did (build1, 2026-12-06). WSL writes /mnt/c
        // freely. Best effort, bounded: a peer store this side cannot write is the peer's problem to
        // report, never a delay here.
        // Only into a peer store that exists: a WSL distro whose /mnt/c is not mounted has an empty /mnt/c, and
        // creating the path there made a Linux directory that looked like the Windows store and hid the missing
        // mount (beagle-ab, 2026-12-12). The peer then has no copy of this reading and says so in its report.
        if (PeerStore() is { } peer)
            _ = Task.Run(() => { if (Directory.Exists(peer)) Write(peer, reading, PeerFileName, create: false); }).Wait(TimeSpan.FromSeconds(1));
    }

    /// <summary>The peer's reading as the peer wrote it into this surface's own store.</summary>
    public const string PeerFileName = "peer-load.json";

    /// <summary>The physical host's peer store, or null; settable so a test can point it elsewhere.</summary>
    internal static Func<string?> PeerStore = () =>
    {
        try { return Config.MachinePhysicalHost()?.Peer; }
        catch (Exception e) when (e is IOException or FormatException or UnauthorizedAccessException) { return null; }
    };

    internal static void Write(string store, Reading reading, string fileName = FileName, bool create = true)
    {
        var path = Path.Combine(store, fileName);
        var tmp = $"{path}.{Environment.ProcessId}-{Environment.CurrentManagedThreadId}.tmp";
        try
        {
            if (create) Directory.CreateDirectory(store);
            File.WriteAllText(tmp, JsonSerializer.Serialize(reading, HostLoadJsonContext.Default.Reading));
            // rename over it: the peer never reads half a reading
            StoreRename.Replace(tmp, path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            try { File.Delete(tmp); } catch (Exception d) when (d is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>The peer's published reading, or null when it is absent or unreadable.</summary>
    internal static Reading? Read(string store, string fileName = FileName)
    {
        try
        {
            using var reader = new StreamReader(Store.OpenForRead(Path.Combine(store, fileName)));
            return JsonSerializer.Deserialize(reader.ReadToEnd(), HostLoadJsonContext.Default.Reading);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    /// <summary>
    /// The load on the peer's host that none of the peer's admitted runs accounts for, as this surface
    /// should charge it: the peer's host use, less its bookings, less — when the peer is the Windows
    /// host of this WSL surface — this surface's own use, which is the VM's and is in the Windows
    /// figures already. Null when the reading is absent or not <see cref="Fresh"/> (either way): an
    /// old reading says what the peer was doing, not what it is doing, and charging it would hold
    /// this surface back for load that may have ended an hour ago, with nothing to correct it until
    /// the peer measures again. Unknown is charged nothing; the peer's bookings and the static
    /// reserve still apply, so the cost of not knowing is bounded by what they leave.
    /// </summary>
    internal static Admission.AdmissionCost? Unattributed(Reading? peer, DateTime now, Host.Usage? self)
    {
        if (peer is null || peer.HostUnknown is true || (now - peer.MeasuredAt).Duration() > Fresh) return null;
        var cores = peer.HostCores - peer.BookedCores;
        var mem = peer.HostMemMb - peer.BookedMemMb;
        if (peer.Os == "windows" && !OperatingSystem.IsWindows() && self is { } vm)
        {
            cores -= vm.Cores;
            mem -= vm.MemMb;
        }
        return new Admission.AdmissionCost(Math.Max(0, cores), Math.Max(0, mem));
    }

    internal static string Describe(Reading r) => string.Create(CultureInfo.InvariantCulture,
        $"{r.Os} host {r.HostCores:0.#} cores, {Canon.Mem(r.HostMemMb)}; booked {r.BookedCores:0.#} cores, {Canon.Mem(r.BookedMemMb)}");
}

[System.Text.Json.Serialization.JsonSerializable(typeof(HostLoad.Reading))]
internal partial class HostLoadJsonContext : System.Text.Json.Serialization.JsonSerializerContext;
