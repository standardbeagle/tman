using System.Globalization;
using System.Text.Json;

namespace Tman;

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
    public sealed record Reading(DateTime At, string Os, double HostCores, long HostMemMb, double BookedCores, long BookedMemMb);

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
    public static void Publish(IEnumerable<RunRecord> all, DateTime now)
    {
        if (Measure() is not { } host) return;
        double cores = 0;
        long mem = 0;
        foreach (var r in all)
        {
            if (r.AdmittedUtc is null || r.IsFinished) continue;
            // booked here, running on the peer: the peer's host figures hold it, not this host's
            if (Capacity.RunsOnPeer(r)) continue;
            cores += r.CurrentCores ?? r.AdmittedCores ?? 0;
            // memory as admission charges it: the larger of its booking and what it holds now
            mem += Admission.ChargeOf(r).MemMb;
        }
        var reading = new Reading(now, OperatingSystem.IsWindows() ? "windows" : "linux", host.Cores, host.MemMb, cores, mem);
        Write(Store.Root, reading);
        // A copy in the peer's own store, for a peer that cannot read this store: Windows reaches a WSL
        // store only through \\wsl.localhost, which a Windows logon session other than the one that
        // owns the WSL instance (an ssh session, a service) does not see, and which listed 12,743 run
        // records too slowly for the peer timeout where it did (build1, 2026-12-06). WSL writes /mnt/c
        // freely. Best effort, bounded: a peer store this side cannot write is the peer's problem to
        // report, never a delay here.
        if (PeerStore() is { } peer)
            _ = Task.Run(() => Write(peer, reading, PeerFileName)).Wait(TimeSpan.FromSeconds(1));
    }

    /// <summary>The peer's reading as the peer wrote it into this surface's own store.</summary>
    public const string PeerFileName = "peer-load.json";

    /// <summary>The physical host's peer store, or null; settable so a test can point it elsewhere.</summary>
    internal static Func<string?> PeerStore = () =>
    {
        try { return Config.MachinePhysicalHost()?.Peer; }
        catch (Exception e) when (e is IOException or FormatException or UnauthorizedAccessException) { return null; }
    };

    internal static void Write(string store, Reading reading, string fileName = FileName)
    {
        var path = Path.Combine(store, fileName);
        var tmp = $"{path}.{Environment.ProcessId}-{Environment.CurrentManagedThreadId}.tmp";
        try
        {
            Directory.CreateDirectory(store);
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
        if (peer is null || (now - peer.At).Duration() > Fresh) return null;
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
