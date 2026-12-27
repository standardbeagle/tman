using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;

namespace Tman;

/// <summary>When a service is stopped and started again although nobody asked and it did not end (<c>tman run --service --recycle-…</c>). Null: not for that.</summary>
public sealed record RecycleRules
{
    public TimeSpan? After { get; init; }
    public long? MemMb { get; init; }
    /// <summary>0.5 for 50 %: over what this start held once it had settled.</summary>
    public double? Growth { get; init; }
    public TimeSpan? Stall { get; init; }
    public string? Health { get; init; }
    public TimeSpan? HealthEvery { get; init; }
    public int? HealthFails { get; init; }
    public DailyWindow? Window { get; init; }
    public TimeSpan? Wait { get; init; }

    internal static readonly TimeSpan DefaultHealthEvery = TimeSpan.FromSeconds(30), DefaultWait = TimeSpan.FromHours(1);
    internal const int DefaultHealthFails = 3;

    internal bool Any => After is not null || MemMb is not null || Growth is not null || Stall is not null || Health is not null;

    /// <summary>The settings an alias's block may hold, the flags' own words without the dashes.</summary>
    internal static readonly IReadOnlyList<string> Keys =
        ["recycle-after", "recycle-mem", "recycle-growth", "recycle-stall", "health", "health-every", "health-fails", "recycle-window", "recycle-wait"];

    /// <summary><paramref name="rules"/> with <paramref name="key"/> set: the one reading of a value, for the flags and for <c>.tman.kdl</c>.</summary>
    internal static RecycleRules With(RecycleRules rules, string key, string? value, string label)
    {
        FormatException Bad(string expected) => new($"bad {label} \"{value}\": expected {expected}");
        TimeSpan Time(TimeSpan least) => Caps.ParseDuration(value) is { } t && t >= least ? t : throw Bad($"a duration of at least {Canon.Duration(least)}, such as 10m or 24h");
        return key switch
        {
            "recycle-after" => rules with { After = Time(TimeSpan.FromMinutes(1)) },
            "recycle-mem" => rules with { MemMb = Caps.ParseMemMb(value) is { } mb and > 0 ? mb : throw Bad("a size above 0, such as 512m or 1g") },
            "recycle-growth" => rules with
            {
                Growth = value?.Trim() is { Length: > 1 } raw && raw[^1] == '%'
                         && double.TryParse(raw[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out var pct) && double.IsFinite(pct) && pct > 0
                    ? pct / 100 : throw Bad("a percentage above 0, such as 50%"),
            },
            "recycle-stall" => rules with { Stall = Time(TimeSpan.FromSeconds(1)) },
            "health" => rules with { Health = string.IsNullOrWhiteSpace(value) ? throw Bad("a command") : value },
            "health-every" => rules with { HealthEvery = Time(TimeSpan.FromSeconds(1)) },
            "health-fails" => rules with
            {
                HealthFails = int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > 0 ? n : throw Bad("a whole number, at least 1"),
            },
            "recycle-window" => rules with { Window = DailyWindow.Parse(value) ?? throw Bad("two times of day at least 2 minutes apart, such as 02:00-05:00") },
            "recycle-wait" => rules with { Wait = Caps.ParseDuration(value) ?? throw Bad("a duration such as 30m or 2h, or 0 not to wait") },
            _ => throw new ArgumentOutOfRangeException(nameof(key), key, "not a recycle key"),
        };
    }

    /// <summary>These settings, and those of <paramref name="lower"/> where they say nothing.</summary>
    internal RecycleRules Over(RecycleRules? lower) => lower is null ? this : new RecycleRules
    {
        After = After ?? lower.After,
        MemMb = MemMb ?? lower.MemMb,
        Growth = Growth ?? lower.Growth,
        Stall = Stall ?? lower.Stall,
        Health = Health ?? lower.Health,
        HealthEvery = HealthEvery ?? lower.HealthEvery,
        HealthFails = HealthFails ?? lower.HealthFails,
        Window = Window ?? lower.Window,
        Wait = Wait ?? lower.Wait,
    };

    /// <summary>The rules a run gets: null when none is set. One that could never act is refused, for whoever wrote it counts on it.</summary>
    internal RecycleRules? Checked(bool service, string where = "")
    {
        if (this == new RecycleRules()) return null;
        if (!service) throw new FormatException($"{where}recycle and health settings need a service: only a run that is meant to stay up is started again");
        if (Health is null && (HealthEvery is not null || HealthFails is not null))
            throw new FormatException($"{where}health-every and health-fails say how the health command is asked, and none is given");
        if (After is null && Growth is null && (Window is not null || Wait is not null))
            throw new FormatException($"{where}recycle-window and recycle-wait are for recycle-after and recycle-growth, and neither is given; the others act at once");
        return this;
    }
}

/// <summary>A stretch of every day in this machine's own time, <c>02:00-05:00</c>; <c>22:00-04:00</c> goes over midnight.</summary>
public sealed record DailyWindow(TimeOnly From, TimeOnly To)
{
    static readonly TimeSpan Least = TimeSpan.FromMinutes(2);

    internal static DailyWindow? Parse(string? raw)
    {
        string[] formats = ["H:mm", "HH:mm"];
        return raw?.Split('-') is [var from, var to]
               && TimeOnly.TryParseExact(from.Trim(), formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var a)
               && TimeOnly.TryParseExact(to.Trim(), formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var b)
               && b - a >= Least
            ? new(a, b) : null;
    }

    /// <summary>How long it is still open at <paramref name="now"/>; null while it is closed.</summary>
    internal TimeSpan? Left(TimeOnly now) => now.IsBetween(From, To) ? To - now : null;
}

/// <summary>One recycling, as the record keeps it.</summary>
public sealed class Recycled
{
    public DateTime AtUtc { get; set; }
    /// <summary><see cref="RecycleWatch.Age"/>, <c>memory</c>, <c>growth</c>, <c>stall</c> or <c>health</c>.</summary>
    public required string Reason { get; set; }
    public long? MemBeforeMb { get; set; }
    /// <summary>What the next start held once it had been up for <see cref="RecycleWatch.Times.Settled"/>.</summary>
    public long? MemAfterMb { get; set; }
}

/// <summary>A service that was recycled for its memory again and again: most likely it leaks.</summary>
public sealed class Leak
{
    public DateTime AtUtc { get; set; }
    public required string Reason { get; set; }
    public double? MbPerHour { get; set; }
}

/// <summary>
/// Judges one start of a service against its <see cref="RecycleRules"/>, once at each tick of its tman. Memory, stall and health act at once: the
/// service is in trouble. Age and growth can wait, for the window and in it for a quiet moment, at most <see cref="RecycleRules.Wait"/>.
/// What a recycling then means is <see cref="ServiceKeeper"/>'s; the steps are in tests/Statewalk/models/service-restart.kdl.
/// </summary>
internal sealed class RecycleWatch(RecycleRules rules, HealthCheck? health = null, TimeProvider? clock = null, TreeMemory? memory = null) : IDisposable
{
    internal const string Age = "age", Memory = "memory", Growth = "growth", Stall = "stall", Health = "health";

    /// <param name="Settled">What a start holds after this long is what it began with (<see cref="Recycled.MemAfterMb"/>).</param>
    /// <param name="WarmUp">Before this growth is not looked at: a program fills its caches first.</param>
    /// <param name="Stretch">
    /// Growth compares the least a stretch this long held with the least of the first one: a garbage collector's ups and downs, and a busy hour,
    /// come back down, and what never comes back down is the leak.
    /// </param>
    /// <param name="Quiet">Without output or work for this long is a quiet moment.</param>
    internal sealed record Times(TimeSpan Settled, TimeSpan WarmUp, TimeSpan Stretch, TimeSpan Quiet)
    {
        internal static readonly Times Default = new(TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(1));
    }

    /// <summary>Growth below this is noise, whatever share of a small program it is.</summary>
    internal const long LeastGrowthMb = 32;
    /// <summary>A quiet moment is not waited for in the last of the window.</summary>
    static readonly TimeSpan WindowEnds = TimeSpan.FromMinutes(1);

    static readonly AsyncLocal<Times?> s_timesForTest = new();
    /// <summary>A test's own times, for its async flow only.</summary>
    internal static Times? TimesForTest { get => s_timesForTest.Value; set => s_timesForTest.Value = value; }

    readonly Times _times = TimesForTest ?? Times.Default;
    readonly TimeProvider _clock = clock ?? TimeProvider.System;
    readonly TreeMemory _memory = memory ?? new TreeMemory();
    TimeSpan _stretchFrom;
    long? _leastNow, _leastFirst;
    (string Reason, string Words)? _due;
    TimeSpan? _openSince;

    /// <summary>What this start held once settled; null until then.</summary>
    internal long? SettledMb { get; private set; }

    internal bool WasWell => health?.Passed ?? true;

    /// <summary>Why the service is to be recycled now, or null.</summary>
    /// <param name="ran">since this start, on the monotonic clock</param>
    /// <param name="memMb">of the whole tree; null when it could not be sampled</param>
    /// <param name="quietFor">how long it has neither said nor done anything</param>
    internal (string Reason, string Words)? Look(TimeSpan ran, int root, long? memMb, TimeSpan quietFor)
    {
        if (memMb is { } mb)
        {
            if (ran >= _times.Settled) SettledMb ??= mb;
            if (rules.MemMb is { } most && _memory.Above(root, mb, most) is { } held)
                return (Memory, $"its memory, {held}MB, is over recycle-mem {most}MB");
            if (rules.Growth is not null) Grows(ran, mb);
        }
        if (health?.Look(ran) is { } sick) return (Health, sick);
        if (rules.After is { } after && ran >= after) _due ??= (Age, $"it has run for {Canon.Duration(after)}");
        return _due is { } due && MayGoNow(ran, quietFor) ? due : null;
    }

    void Grows(TimeSpan ran, long mb)
    {
        if (_due is not null || ran < _times.WarmUp) return;
        if (_leastNow is null) _stretchFrom = ran;
        _leastNow = Math.Min(_leastNow ?? mb, mb);
        if (ran - _stretchFrom < _times.Stretch) return;
        var least = _leastNow.Value;
        _leastNow = null;
        if (_leastFirst is not { } first) { _leastFirst = least; return; }
        if (least - first >= LeastGrowthMb && least >= first * (1 + rules.Growth!.Value))
            _due = (Growth, $"its memory grew from {first}MB to {least}MB, over recycle-growth {(rules.Growth.Value * 100).ToString("0.#", CultureInfo.InvariantCulture)}%");
    }

    bool MayGoNow(TimeSpan ran, TimeSpan quietFor)
    {
        TimeSpan? left = null;
        if (rules.Window is { } window)
        {
            left = window.Left(TimeOnly.FromDateTime(_clock.GetLocalNow().DateTime));
            if (left is null) { _openSince = null; return false; }
        }
        _openSince ??= ran;
        return quietFor >= _times.Quiet || ran - _openSince >= (rules.Wait ?? RecycleRules.DefaultWait) || left <= WindowEnds;
    }

    public void Dispose() => health?.Dispose();
}

/// <summary>
/// Asks a service's health command, one at a time and beside the tick, which must not wait for it. It fails when it exits with anything but 0,
/// cannot be started, or has not answered within <see cref="Longest"/> or the time between two; what it says is not read.
/// </summary>
internal sealed class HealthCheck(Func<CancellationToken, Task<string?>> ask, TimeSpan every, int fails) : IDisposable
{
    internal static readonly TimeSpan Longest = TimeSpan.FromSeconds(30);

    readonly CancellationTokenSource _over = new();
    Task<string?>? _asked;
    TimeSpan? _nextAt;
    int _failed;
    internal bool IsAsking => _asked is { IsCompleted: false };
    /// <summary>It passed at least once.</summary>
    internal bool Passed { get; private set; }

    internal static HealthCheck? For(RecycleRules rules, RunRecord run)
    {
        if (rules.Health is not { } command) return null;
        var every = rules.HealthEvery ?? RecycleRules.DefaultHealthEvery;
        var limit = every < Longest ? every : Longest;
        return new HealthCheck(ct => Ask(command, run.Cwd, run.Id, limit, ct), every, rules.HealthFails ?? RecycleRules.DefaultHealthFails);
    }

    /// <summary>What is wrong once it has failed often enough in a row; null otherwise. Asks again when it is time.</summary>
    internal string? Look(TimeSpan ran)
    {
        if (_asked is { IsCompleted: true } answered)
        {
            _asked = null;
            var wrong = answered.IsCompletedSuccessfully ? answered.Result : answered.Exception?.GetBaseException().Message ?? "it was given up";
            _failed = wrong is null ? 0 : _failed + 1;
            Passed |= wrong is null;
            if (_failed >= fails) return $"its health command failed {_failed} times in a row, the last time with: {wrong}";
        }
        _nextAt ??= every;
        if (_asked is null && ran >= _nextAt)
        {
            _nextAt = ran + every;
            _asked = Task.Run(() => ask(_over.Token));
        }
        return null;
    }

    /// <summary>Null when it exits with 0, else what was wrong.</summary>
    internal static async Task<string?> Ask(string command, string? cwd, string runId, TimeSpan limit, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = OperatingSystem.IsWindows() ? "cmd.exe" : "/bin/sh",
            WorkingDirectory = cwd ?? "",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        // cmd takes the rest of its line as it is written, quotes included
        if (OperatingSystem.IsWindows()) psi.Arguments = $"/d /s /c \"{command}\"";
        else { psi.ArgumentList.Add("-c"); psi.ArgumentList.Add(command); }
        psi.Environment[Runner.ParentIdEnvVar] = runId;
        Process started;
        try { started = Process.Start(psi)!; }
        catch (Exception e) when (e is Win32Exception or IOException or InvalidOperationException) { return $"cannot be started: {e.Message}"; }
        using var proc = started;
        using var late = CancellationTokenSource.CreateLinkedTokenSource(ct);
        late.CancelAfter(limit);
        try
        {
            proc.StandardInput.Close();
            // read, or a command that says much would wait for a reader; not waited for: what it left running may hold them open
            Drain(proc.StandardOutput.BaseStream);
            Drain(proc.StandardError.BaseStream);
            while (!proc.HasExited) await Task.Delay(50, late.Token);
            return proc.ExitCode == 0 ? null : $"exit {proc.ExitCode}";
        }
        catch (OperationCanceledException)
        {
            ProcUtil.KillTree(proc);
            return $"no answer within {Canon.Duration(limit)}";
        }
        // it closed its input before tman did
        catch (IOException) { ProcUtil.KillTree(proc); return "it could not be asked"; }
        finally { late.Cancel(); }

        // closed when the check is over, whoever still holds the other end: one check after the other would leave its pipes open
        void Drain(Stream from) => _ = from.CopyToAsync(Stream.Null, late.Token).ContinueWith(t => { _ = t.Exception; from.Dispose(); }, TaskScheduler.Default);
    }

    /// <summary>The start is over: one still being asked is ended, and waited for shortly, so that it does not outlive the service it asks after.</summary>
    public void Dispose()
    {
        _over.Cancel();
        try { _asked?.Wait(TimeSpan.FromSeconds(2)); }
        catch (AggregateException) { }
    }
}
