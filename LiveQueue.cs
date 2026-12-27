using System.Security.Cryptography;

namespace Tman;

/// <summary>
/// A machine queue's definition as a run that is waiting for admission follows it. A run used to
/// read its queue once, when it joined the line, and judge every attempt of a wait that can last
/// hours against that copy: raising the `agents` queue from `slots 4` to `slots 5` showed one slot
/// free in `tman queue` while a hold that had been waiting twenty minutes waited on, and lowering a
/// budget left waiters fitting themselves against the larger one. Every attempt now judges against
/// the machine config as it is.
///
/// THE RULES, decided once here:
/// <list type="bullet">
/// <item>The file is read whole on every attempt (it is a few hundred bytes; the attempt itself reads
/// the whole run store) and parsed only when its bytes differ from the last ones looked at. A hash of
/// the content, not mtime and size: a deploy that renames a new file into place can land the same
/// size inside one timestamp tick, and a rewrite of identical bytes is no change.</item>
/// <item>The budget (cores, memory, slots), the queue's default costs, and the user reserve and
/// physical host that cut the budget all follow the file.</item>
/// <item>The queue-timeout does not. It is the run's bound on its own wait — the caller chose it,
/// possibly with `--queue-timeout`, and a supervisor relies on it to bound how long it blocks — and
/// it is measured from when the run joined. A lowered queue-timeout read mid-wait would end runs that
/// had waited in good faith the moment the file was saved, for an edit meant for later runs. The
/// cost the run booked is not re-sized either: it is the run's claim, already on its record.</item>
/// <item>A file that cannot be read or does not parse, and a file that no longer declares this queue,
/// leave the run waiting on the last definition it read that did — the whole last good config, so the
/// queue and the reserve that cuts it stay one reading. The run says so on stderr once per distinct
/// problem and goes on waiting: an edit half-written by an editor, or a deploy that removes a queue
/// and re-adds it, must not end a run that has waited twenty minutes. The queue-timeout still bounds
/// the wait, and `tman kill` still reaches it. A fresh run naming a removed queue is refused, as it
/// always was; only a run already in line keeps its place.</item>
/// </list>
/// </summary>
internal sealed class LiveQueue
{
    readonly string _path;
    readonly TimeSpan _timeout;
    byte[]? _seen;
    string? _said;
    string? _pending;

    /// <summary>The definition the next attempt judges by: the last good one read.</summary>
    public NamedQueue Queue { get; private set; }

    /// <summary>The user reserve read with <see cref="Queue"/>.</summary>
    public UserReserve? Reserve { get; private set; }

    /// <summary>The physical host read with <see cref="Queue"/>.</summary>
    public PhysicalHost? Physical { get; private set; }

    /// <summary>The line priority read with <see cref="Queue"/>: one reading for the whole pass, so a sort cannot see two configs.</summary>
    public QueuePriority? Priority { get; private set; }

    /// <summary>The classes of runs read with <see cref="Queue"/> (<see cref="RunClass"/>): the ceilings this pass holds members to.</summary>
    public IReadOnlyList<RunClass> Classes { get; private set; } = [];

    /// <summary>
    /// Follows <paramref name="joined"/>, the definition the caller read when the run joined. It
    /// stands until the file's bytes change from what they are now: the caller may have adjusted it
    /// (`--queue-timeout`), and an unchanged file has nothing newer to say.
    /// </summary>
    public LiveQueue(NamedQueue joined)
    {
        Queue = joined;
        _timeout = joined.Timeout;
        _path = Config.MachineConfigPath;
        var (bytes, problem) = Read();
        _seen = bytes is null ? null : SHA256.HashData(bytes);
        if (problem is not null) { _pending = Say(problem); return; }
        if (bytes is null) return;
        try
        {
            var machine = Config.ParseMachine(Text(bytes), _path);
            Reserve = machine.Reserve;
            Physical = machine.Physical;
            Priority = machine.Priority;
            Classes = machine.Classes ?? [];
        }
        catch (FormatException e) { _pending = Say(e.Message); }
    }

    /// <summary>A follower that starts from a definition already read, without reading the file again.</summary>
    LiveQueue(NamedQueue queue, UserReserve? reserve, PhysicalHost? physical, byte[]? seen, QueuePriority? priority = null,
        IReadOnlyList<RunClass>? classes = null)
    {
        Priority = priority;
        Classes = classes ?? [];
        Queue = queue;
        _timeout = queue.Timeout;
        _path = Config.MachineConfigPath;
        Reserve = reserve;
        Physical = physical;
        _seen = seen is null ? null : SHA256.HashData(seen);
    }

    /// <summary>
    /// The definition an arbiter (see <see cref="Arbiter"/>) judges <paramref name="queueName"/> by:
    /// the machine config as it is when it parses and declares the queue, else the last one that did,
    /// as <see cref="RememberGood"/> kept it beside the run store (<see cref="KeptCopies"/>). The rule is the one above — a bad
    /// edit is waited through on the last good reading, never acted on — but the arbiter is often a
    /// process that has read nothing before, so the last good reading has to outlive the process
    /// that made it. Null when neither declares the queue: nobody can be judged, and the waiters
    /// wait (bounded by their own queue-timeouts) until a definition returns.
    /// </summary>
    public static LiveQueue? ForArbiter(string queueName)
    {
        foreach (var bytes in KeptCopies(queueName).Select(ReadQuietly).Prepend(ReadConfigQuietly()))
        {
            if (bytes is null) continue;
            Config.MachineConfig machine;
            try { machine = Config.ParseMachine(Text(bytes), Config.MachineConfigPath); }
            catch (FormatException) { continue; }
            if (!machine.Queues.TryGetValue(queueName, out var queue)) continue;
            return new LiveQueue(queue, machine.Reserve, machine.Physical, bytes, machine.Priority, machine.Classes);
        }
        return null;
    }

    /// <summary>
    /// Keeps the machine config's current bytes as <paramref name="queueName"/>'s last good definition
    /// when they parse and declare it, so an arbiter that starts while the file is broken judges by
    /// them (<see cref="ForArbiter"/>). Written only when the bytes differ from the kept copy, so a
    /// pass over an unchanged file writes nothing. A copy that cannot be written leaves the old one:
    /// it is a fallback for a broken file, and its absence only means a broken file pauses admission.
    /// </summary>
    public static void RememberGood(string queueName)
    {
        var bytes = ReadConfigQuietly();
        if (bytes is null) return;
        var kept = LastGoodPath(queueName);
        if (ReadQuietly(kept) is { } old && old.AsSpan().SequenceEqual(bytes))
        {
            // another version has kept a copy since, and the config is this one's again: it is the latest good one now
            if (KeptCopies(queueName).FirstOrDefault() != kept)
                try { File.SetLastWriteTimeUtc(kept, DateTime.UtcNow); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            return;
        }
        try
        {
            if (!Config.ParseMachine(Text(bytes), Config.MachineConfigPath).Queues.ContainsKey(queueName)) return;
        }
        catch (FormatException) { return; }
        try
        {
            var tmp = $"{kept}.{Environment.ProcessId}-{Environment.CurrentManagedThreadId}.tmp";
            File.WriteAllBytes(tmp, bytes);
            StoreRename.Replace(tmp, kept);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>
    /// Where this version keeps <paramref name="queueName"/>'s last good machine config, beside its gate. A copy per version: "good" is what
    /// the tman that keeps it can read, and one file for all let a newer tman put a config there that an older one's waiters could not
    /// fall back to. A few kB each, and a new one only when the version or the config changes.
    /// </summary>
    static string LastGoodPath(string queueName) => Store.MarkerPath($"{KeptStem(queueName)}-{Program.Version}.kdl");

    static string KeptStem(string queueName) => RunKey.LockStem(Admission.QueueKey(queueName)) + "-gate";

    /// <summary>Every version's kept copy, the latest first: the first of them this tman can read is the last good config, whoever kept it.</summary>
    static IEnumerable<string> KeptCopies(string queueName)
    {
        var own = LastGoodPath(queueName);
        try { return new DirectoryInfo(Path.GetDirectoryName(own)!).GetFiles(KeptStem(queueName) + "*.kdl").OrderByDescending(f => f.LastWriteTimeUtc).Select(f => f.FullName).ToList(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }

    /// <summary>The machine config's bytes, drop-ins included (<see cref="Config.ReadMachineBytes"/>); null when it cannot be read.</summary>
    static byte[]? ReadConfigQuietly()
    {
        try { return Config.ReadMachineBytes(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    static byte[]? ReadQuietly(string path)
    {
        try { return File.ReadAllBytes(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>The surface the current definition's reserve and physical host leave this queue.</summary>
    public Capacity.Surface Surface() => Capacity.Compute(Reserve, Physical);

    /// <summary>
    /// Re-reads the machine config, and adopts it when it changed, parses and still declares this
    /// queue. Returns a line for stderr when the run should be told something — the budget moved,
    /// or the file is unusable and the run waits on its last good reading — and null otherwise.
    /// </summary>
    public string? Refresh()
    {
        // what the constructor found wrong is said by the first attempt, as a later problem is
        var pending = _pending;
        _pending = null;
        return Reread() ?? pending;
    }

    string? Reread()
    {
        var (bytes, problem) = Read();
        if (problem is not null) return Say(problem);
        var hash = bytes is null ? null : SHA256.HashData(bytes);
        if (hash is null ? _seen is null : _seen is not null && hash.AsSpan().SequenceEqual(_seen)) return null;
        _seen = hash;

        Config.MachineConfig machine;
        try { machine = bytes is null ? Config.Empty : Config.ParseMachine(Text(bytes), _path); }
        catch (FormatException e) { return Say(e.Message); }
        if (!machine.Queues.TryGetValue(Queue.Name, out var fresh))
            return Say(bytes is null ? $"{_path} is gone" : $"{_path} no longer declares queue '{Queue.Name}'");

        fresh = fresh with { Timeout = _timeout };
        var was = Queue;
        Queue = fresh;
        Reserve = machine.Reserve;
        Physical = machine.Physical;
        Priority = machine.Priority;
        Classes = machine.Classes ?? [];
        _said = null;
        return SameBudget(was, fresh)
            ? null
            : $"tman: queue '{fresh.Name}' changed in {_path} while waiting: budget {Admission.DescribeBudget(fresh)} (was {Admission.DescribeBudget(was)})";
    }

    /// <summary>The bytes as text, as File.ReadAllText reads them: UTF-8, a byte-order mark dropped.</summary>
    static string Text(byte[] bytes) =>
        System.Text.Encoding.UTF8.GetString(bytes.AsSpan().StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]) ? bytes.AsSpan(3) : bytes);

    static bool SameBudget(NamedQueue a, NamedQueue b) =>
        a.Cores == b.Cores && a.MemMb == b.MemMb && a.Slots == b.Slots;

    /// <summary>The file's bytes (null when it is absent), or why it could not be read.</summary>
    (byte[]? Bytes, string? Problem) Read()
    {
        try { return (Config.ReadMachineBytes(), null); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return (null, null); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return (null, $"cannot read {_path}: {e.Message}");
        }
    }

    /// <summary>The line for a problem the run waits through, once per distinct problem.</summary>
    string? Say(string problem)
    {
        if (problem == _said) return null;
        _said = problem;
        return $"tman: {problem}; still waiting for queue '{Queue.Name}' on the definition last read " +
               $"(budget {Admission.DescribeBudget(Queue)})";
    }
}
