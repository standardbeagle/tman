using System.Diagnostics;

namespace Tman;

/// <summary>
/// `tman watch --json`: the run store as a stream of changes, one NDJSON line each, so a supervisor
/// (the BeagleTerm daemon) follows admissions without polling `tman queue`. Every line carries a
/// `rev` that rises by one per line for the life of the watch, the event, and the record as
/// `tman list --json` writes it.
/// <para>
/// HOW IT SEES CHANGES: it scans the store's directory every <see cref="ScanInterval"/>, woken early
/// by a filesystem watcher on it, and parses only the records whose file changed since the last scan
/// (by write time and length). The watcher is a wake-up, never the source of truth — a missed or
/// coalesced event costs at most one interval — because FileSystemWatcher drops events under load
/// and is not delivered at all on some network and WSL mounts. Memory is bounded by the store: it
/// keeps one small fingerprint per record file, and forgets a file once it is gone.
/// </para>
/// <para>
/// THE EVENTS, derived from what changed:
/// <list type="bullet">
/// <item>`waiting` — a run joined a queue's line, or its place in it moved;</item>
/// <item>`admitted` — a run was admitted (or started, outside any queue);</item>
/// <item>`exited` / `killed` — a run ended; `killed` for a kill, a cancel or a queue timeout, `exited`
/// otherwise (the record's `endReason` says which);</item>
/// <item>`hold-added`, `hold-admitted`, `hold-released` — the same three for a hold; a hold that ends
/// for any reason is `hold-released`, with `endReason` saying how;</item>
/// <item>`budget` — a queue's effective budget or its booked total changed (not its unattributed
/// load, which moves with every reading);</item>
/// <item>`removed` — a live record's file went without an ending being seen.</item>
/// </list>
/// `hold-waiting` is a waiting hold whose place moved. The first lines describe what is live when the
/// watch starts — ordinary `waiting`/`admitted`/`hold-*` events — followed by one `budget` per queue
/// and a `ready` line; after `ready` every line is a change.
/// </para>
/// <para>
/// A watch is long-lived, so it also does the one piece of housekeeping its events depend on: every
/// few seconds it reaps runs whose runner died (and detached holds whose owner did), as every tman
/// command does on its way in, so an owner that exits is seen as `hold-released` without some other
/// tman having to run first.
/// </para>
/// </summary>
public static class Watch
{
    /// <summary>The longest a change waits to be seen when no filesystem event announces it.</summary>
    /// <summary>
    /// The backstop scan. The filesystem watcher wakes a pass early on any change, so this only bounds a
    /// missed event; each pass stats every record file (12,743 on build1, 2026-12-06), which at 500 ms cost
    /// about 8.5% of a core per watch.
    /// </summary>
    internal static TimeSpan ScanInterval = TimeSpan.FromSeconds(2);

    /// <summary>How often the queues' budgets are re-read: they include the peer surface's store.</summary>
    static readonly TimeSpan BudgetInterval = TimeSpan.FromSeconds(5);

    sealed class Seen
    {
        public DateTime WriteUtc;
        public long Length;
        public RunRecord? Record;
        public string Phase = "";
        public int? Position;
    }

    public static async Task<int> Run(string? queueFilter, IReadOnlyDictionary<string, string> labels, TextWriter output, CancellationToken ct)
    {
        // A supervisor that starts a watch with stdin a pipe it never writes (BeagleTerm's daemon) closes that
        // pipe when it dies, however it dies, so EOF on it ends the watch at once, on Windows too. Only a pipe:
        // a terminal stays open, and /dev/null or a file reads EOF at once, which says nothing about a reader.
        using var stdinGone = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (StdinIsPipe())
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    using var stdin = Console.OpenStandardInput();
                    var buf = new byte[256];
                    while (await stdin.ReadAsync(buf, stdinGone.Token) > 0) { }
                }
                catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException) { }
                stdinGone.Cancel();
            });
        }
        return await Follow(queueFilter, labels, output, stdinGone.Token);
    }

    /// <summary>The stream itself, until <paramref name="ct"/> or until <paramref name="output"/>'s reader has gone; this process's stdin has no part in it.</summary>
    internal static async Task<int> Follow(string? queueFilter, IReadOnlyDictionary<string, string> labels, TextWriter output, CancellationToken ct)
    {
        Store.EnsureDirs();
        var runsDir = Path.GetDirectoryName(Store.RecordPathFor("x"))!;
        long rev = 0;
        var seen = new Dictionary<string, Seen>(StringComparer.Ordinal);
        var budgets = new Dictionary<string, string>(StringComparer.Ordinal);
        long lastBudget = 0;

        using var wake = new SemaphoreSlim(0);
        FileSystemWatcher? watcher = null;
        try
        {
            watcher = new FileSystemWatcher(runsDir, "*.json")
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
                EnableRaisingEvents = true,
            };
            void Signal() { try { if (wake.CurrentCount == 0) wake.Release(); } catch (ObjectDisposedException) { } }
            watcher.Changed += (_, _) => Signal();
            watcher.Created += (_, _) => Signal();
            watcher.Deleted += (_, _) => Signal();
            watcher.Renamed += (_, _) => Signal();
        }
        catch (Exception e) when (e is IOException or ArgumentException or PlatformNotSupportedException or UnauthorizedAccessException)
        {
            // no watcher: the scan interval alone, which is what it backstops anyway
            watcher?.Dispose();
            watcher = null;
        }

        void Emit(string line)
        {
            try
            {
                output.WriteLine(line);
                output.Flush();
            }
            catch (IOException e) { throw new ReaderGone(e); }
        }

        bool Wanted(RunRecord r) =>
            (queueFilter is null || r.Queue == queueFilter) && Labels.Match(r.Labels, labels);

        // a watch outlives any one run, so a machine that has one is watched between runs too
        using var pressure = Watcher.Offer();
        try
        {
            var first = true;
            var parent = ParentPid();
            while (!ct.IsCancellationRequested)
            {
                var began = Stopwatch.GetTimestamp();
                // A watch whose parent died is reparented and would run on with no reader: it learns of
                // a closed pipe only by writing, and an idle store gives it nothing to write. BeagleTerm's
                // session server restarting left 6-8 such watchers per host (2026-12-06), each re-scanning
                // the store, about 1 core on beagle-ab.
                if (parent is { } pp && ParentPid() != pp) break;
                // one pass: fingerprint every file, re-read the changed ones
                var present = new HashSet<string>(StringComparer.Ordinal);
                var changed = new List<string>();
                foreach (var f in SafeEnumerate(runsDir))
                {
                    if (Fingerprint(f) is not { } print) continue; // it ended as it was listed: gone, like one the listing missed
                    present.Add(f.FullName);
                    if (seen.TryGetValue(f.FullName, out var s) && (s.WriteUtc, s.Length) == print) continue;
                    if (s is null) seen[f.FullName] = s = new Seen();
                    (s.WriteUtc, s.Length) = print;
                    changed.Add(f.FullName);
                }

                var events = new List<(string Event, RunRecord Record)>();
                foreach (var path in changed)
                {
                    var s = seen[path];
                    var r = Store.LoadPath(path);
                    if (r is null) continue;
                    var phase = PhaseOf(r);
                    var before = s.Phase;
                    s.Record = r;
                    s.Phase = phase;
                    // at the start a finished record is history, not a change
                    if (first && phase == "ended") continue;
                    if (phase == before) continue;
                    if (Wanted(r)) events.Add((EventFor(r, phase), r));
                }
                foreach (var gone in seen.Keys.Where(k => !present.Contains(k)).ToList())
                {
                    var s = seen[gone];
                    seen.Remove(gone);
                    if (s.Record is not { } r || s.Phase is "ended" or "" || !Wanted(r)) continue;
                    // a run that ended is moved to the archive (Store.ArchiveDir) as it ends, often before
                    // this pass saw its finished save: its end is read from there, not reported as removed
                    if (Store.Load(r.Id) is { IsFinished: true } ended) events.Add((EventFor(ended, "ended"), ended));
                    else events.Add(("removed", r));
                }

                using (Reaper.OneLook())
                {
                    // the line moves without its waiters' files changing, so every waiter's place is re-read
                    var all = seen.Values.Select(v => v.Record).OfType<RunRecord>().ToList();
                    foreach (var s in seen.Values)
                    {
                        if (s.Record is not { } r) continue;
                        var position = s.Phase == "waiting" ? Admission.Position(r, all) : null;
                        var moved = position != s.Position;
                        s.Position = position;
                        if (moved && position is not null && Wanted(r) && !events.Any(e => e.Record.Id == r.Id))
                            events.Add((r.Hold ? "hold-waiting" : "waiting", r));
                    }

                    foreach (var (evt, r) in events
                                 .OrderBy(e => e.Record.HeartbeatUtc)
                                 .ThenBy(e => e.Record.Id, StringComparer.Ordinal))
                        Emit(JsonReport.Event(evt, r, all, ++rev));

                    if (first || Stopwatch.GetElapsedTime(lastBudget) >= BudgetInterval || events.Count > 0)
                    {
                        if (!first && Stopwatch.GetElapsedTime(lastBudget) >= BudgetInterval)
                        {
                            // a reap saves the records it ends, which the next pass reports as changes
                            try { Reaper.ReapOrphans(quiet: true); }
                            catch (KnownError) { }
                            HoldUsage.SampleLive();
                        }
                        lastBudget = Stopwatch.GetTimestamp();
                        foreach (var line in BudgetLines(queueFilter, all, budgets, () => ++rev)) Emit(line);
                    }
                }

                if (first)
                {
                    first = false;
                    Emit(JsonReport.Line(w =>
                    {
                        w.WriteNumber("rev", ++rev);
                        JsonReport.Time(w, "at", DateTime.UtcNow);
                        w.WriteString("event", "ready");
                    }));
                }

                try { await wake.WaitAsync(ScanInterval, ct); }
                catch (OperationCanceledException) { break; }
                // a burst of writes is one pass, and a line that never rests at most four a second: what changes meanwhile wakes the next one
                try { await Task.Delay(Pause(Stopwatch.GetElapsedTime(began)), ct); }
                catch (OperationCanceledException) { break; }
            }
        }
        catch (ReaderGone)
        {
            // a closed pipe: the watch is over, and that is not a failure. Any other error is one, and is reported as such
        }
        finally
        {
            watcher?.Dispose();
        }
        return 0;
    }

    /// <summary>
    /// Whether stdin is a pipe or a socket: redirected, and not seekable. POSIX <c>lseek</c> on a pipe, FIFO or
    /// socket fails with ESPIPE, and succeeds on a file and on /dev/null, so this holds on Linux and macOS alike
    /// (a /proc read did not: macOS has none, and the watch never ended there).
    /// </summary>
    static bool StdinIsPipe()
    {
        if (!Console.IsInputRedirected) return false;
        if (OperatingSystem.IsWindows()) return GetFileType(GetStdHandle(-10)) == 3;   // STD_INPUT_HANDLE, FILE_TYPE_PIPE
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) return false;
        return lseek(0, 0, 1) == -1 && System.Runtime.InteropServices.Marshal.GetLastPInvokeError() == 29;   // SEEK_CUR; ESPIPE is 29 on both
    }

    [System.Runtime.InteropServices.DllImport("libc", SetLastError = true)]
    static extern long lseek(int fd, long offset, int whence);

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    static extern IntPtr GetStdHandle(int nStdHandle);

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    static extern uint GetFileType(IntPtr hFile);

    /// <summary>This process's parent pid on Linux and macOS; null on Windows, where a watch has no reparenting to notice.</summary>
    static int? ParentPid() => OperatingSystem.IsWindows() ? null : getppid();

    [System.Runtime.InteropServices.DllImport("libc")]
    static extern int getppid();

    /// <summary>A record's phase as the stream tells it: waiting in line, under way, or over.</summary>
    static string PhaseOf(RunRecord r) =>
        r.IsFinished ? "ended"
        : r.State == RunState.Queued && r.AdmittedUtc is null ? "waiting"
        : "admitted";

    static string EventFor(RunRecord r, string phase)
    {
        if (r.Hold)
            return phase switch { "waiting" => "hold-added", "admitted" => "hold-admitted", _ => "hold-released" };
        return phase switch
        {
            "waiting" => "waiting",
            "admitted" => "admitted",
            _ => JsonReport.EndReason(r) is "killed" or "queue-timeout" or "too-large" or "cancelled" ? "killed" : "exited",
        };
    }

    /// <summary>How long a woken watch waits before its next pass, <paramref name="since"/> after the last one began.</summary>
    internal static TimeSpan Pause(TimeSpan since) =>
        since < PassInterval - Settle ? PassInterval - since : Settle;

    static readonly TimeSpan PassInterval = TimeSpan.FromMilliseconds(250), Settle = TimeSpan.FromMilliseconds(50);

    /// <summary>A `budget` line for each queue whose effective budget or booked total moved since it was last said.</summary>
    static IEnumerable<string> BudgetLines(string? queueFilter, List<RunRecord> all, Dictionary<string, string> said, Func<long> nextRev)
    {
        IReadOnlyList<NamedQueue> queues;
        try { queues = Config.MachineQueues(); }
        catch (FormatException) { yield break; }
        var surface = Capacity.Current();
        foreach (var declared in queues)
        {
            if (queueFilter is not null && declared.Name != queueFilter) continue;
            var q = Capacity.Effective(declared, surface);
            var admitted = Admission.AdmittedRuns(q.Name, all).Where(r => r.Detached ? Reaper.SeenAlive(r) : true).ToList();
            var bookedCores = admitted.Sum(r => r.AdmittedCores ?? 0);
            var bookedMem = admitted.Sum(r => r.AdmittedMemMb ?? 0);
            var bookedSlots = admitted.Sum(r => r.AdmittedSlots ?? 0);
            var key = FormattableString.Invariant($"{q.Cores}|{q.MemMb}|{q.Slots}|{bookedCores}|{bookedMem}|{bookedSlots}");
            if (said.TryGetValue(q.Name, out var before) && before == key) continue;
            said[q.Name] = key;
            yield return JsonReport.Line(w =>
            {
                w.WriteNumber("rev", nextRev());
                JsonReport.Time(w, "at", DateTime.UtcNow);
                w.WriteString("event", "budget");
                w.WriteString("queue", q.Name);
                w.WriteStartObject("budget");
                w.WriteNumber("cores", q.Cores);
                w.WriteNumber("memMb", q.MemMb);
                JsonReport.Number(w, "slots", q.Slots);
                w.WriteEndObject();
                w.WriteStartObject("booked");
                w.WriteNumber("cores", bookedCores);
                w.WriteNumber("memMb", bookedMem);
                w.WriteNumber("slots", bookedSlots);
                w.WriteEndObject();
                w.WriteStartObject("free");
                w.WriteNumber("cores", q.Cores - bookedCores);
                w.WriteNumber("memMb", q.MemMb - bookedMem);
                JsonReport.Number(w, "slots", q.Slots - bookedSlots);
                w.WriteEndObject();
                w.WriteNumber("admittedCount", admitted.Count);
            });
        }
    }

    /// <summary>The reader of the stream closed its end.</summary>
    sealed class ReaderGone(IOException why) : Exception(why.Message, why);

    /// <summary>What tells whether a record file changed; null when it went before that was read.</summary>
    internal static (DateTime WriteUtc, long Length)? Fingerprint(FileInfo f)
    {
        try { return (f.LastWriteTimeUtc, f.Length); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    static IEnumerable<FileInfo> SafeEnumerate(string dir)
    {
        try { return new DirectoryInfo(dir).EnumerateFiles("*.json").ToList(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }
}
