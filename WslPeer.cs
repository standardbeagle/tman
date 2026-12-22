using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace Tman;

/// <summary>
/// A run's record in a WSL peer's store, read inside the distro with <c>wsl.exe</c>: what a Windows tman does when
/// <c>\\wsl.localhost</c> gives no answer. A scheduled task's S4U logon has no network credentials, and Windows refuses it that share
/// at once and every time (0x80070043), while wsl.exe works there (build4, 2026-12-22: bt-e2e's run booked its room a second time).
/// Never starts a distro: one that is not in <c>wsl.exe -l --running</c> is not asked. No window, a bounded time and a bounded output.
/// </summary>
static class WslPeer
{
    /// <summary>For the whole read, every wsl.exe call in it: about 0.6 s on build4.</summary>
    internal static TimeSpan Budget = TimeSpan.FromSeconds(3);

    /// <summary>A record is a few kB. More than this is no record, and is not read further.</summary>
    internal const int MaxBytes = 1024 * 1024;

    /// <summary>What wsl.exe wrote (never more than <see cref="MaxBytes"/>) and its exit code; <paramref name="Miss"/> says why there is neither.</summary>
    internal sealed record Output(int Exit, string Out, string? Miss = null);

    /// <summary>
    /// What the distro said: the record, or none when it has no such record. <paramref name="Releasing"/> when a release of the run has just
    /// marked it. <paramref name="Miss"/> says why the distro said nothing, which says nothing of the record.
    /// </summary>
    internal sealed record Answer(RunRecord? Record, bool Releasing = false, string? Miss = null);

    /// <summary>The distro and the path inside it of a store named through the WSL share; false for any other path.</summary>
    internal static bool TryParse(string store, out string distro, out string path)
    {
        distro = path = "";
        var s = store.Replace('\\', '/');
        var host = new[] { "//wsl.localhost/", "//wsl$/" }.FirstOrDefault(h => s.StartsWith(h, StringComparison.OrdinalIgnoreCase));
        if (host is null) return false;
        var rest = s[host.Length..];
        var slash = rest.IndexOf('/');
        if (slash <= 0) return false;
        distro = rest[..slash];
        path = rest[slash..].TrimEnd('/');
        return path.Length > 0;
    }

    /// <summary>The record <paramref name="id"/> (a record id, checked by the caller) in <paramref name="store"/>; null when this is not Windows or the store is not in WSL.</summary>
    internal static Answer? Read(string store, string id) =>
        OperatingSystem.IsWindows() && TryParse(store, out var distro, out var path) ? Read(distro, path, id, Run) : null;

    internal static Answer Read(string distro, string path, string id, Func<string[], TimeSpan, Output> run)
    {
        var clock = Stopwatch.StartNew();
        Output Ask(params string[] args) =>
            Budget - clock.Elapsed is var left && left > TimeSpan.Zero ? run(args, left) : new Output(-1, "", $"no answer within {Canon.Duration(Budget)}");
        Answer Nothing(Output o, string what) => new(null, Miss: $"wsl.exe -d {distro}: {o.Miss ?? $"{what} failed (exit {o.Exit})"}");

        // -d starts a stopped distro. One that stops between this and the next call is started all the same: nothing asks wsl.exe not to
        var running = Ask("-l", "--running", "-q");
        if (running.Miss is not null) return Nothing(running, "");
        // it exits non-zero, with a sentence, when no distro runs, and also when it fails: either way nothing shows this one running
        if (running.Exit != 0) return new(null, Miss: $"distro {distro} is not shown running (wsl.exe -l --running: exit {running.Exit})");
        if (!Lines(running.Out).Contains(distro, StringComparer.OrdinalIgnoreCase)) return new(null, Miss: $"distro {distro} is not running");

        // find answers a missing record with nothing and exit 0, and a store it cannot read with a failure
        var runs = path + "/runs";
        var found = Ask("-d", distro, "--exec", "find", runs, "-maxdepth", "1",
            "(", "-name", id + ".json", "-o", "-name", id + ".*.releasing", "-mmin", "-1", ")");
        if (found.Miss is not null || found.Exit != 0) return Nothing(found, $"find {runs}");
        var names = Lines(found.Out).Select(l => l[(l.LastIndexOf('/') + 1)..]).ToList();
        if (!names.Contains(id + ".json", StringComparer.Ordinal)) return new(null);
        var releasing = names.Any(n => n.EndsWith(".releasing", StringComparison.Ordinal));

        var json = Ask("-d", distro, "--exec", "cat", $"{runs}/{id}.json");
        if (json.Miss is not null || json.Exit != 0) return Nothing(json, "cat");
        try { return new(JsonSerializer.Deserialize(json.Out, RunRecordJsonContext.Default.RunRecord), releasing); }
        catch (JsonException) { return new(null, Miss: $"wsl.exe -d {distro}: what it read is no record"); }
    }

    static IEnumerable<string> Lines(string text) =>
        text.Split('\n').Select(l => l.Trim().TrimStart('\uFEFF')).Where(l => l.Length > 0);

    static Output Run(string[] args, TimeSpan timeout) => Run(Path.Combine(Environment.SystemDirectory, "wsl.exe"), args, timeout);

    /// <summary>Runs <paramref name="exe"/> in no window, for at most <paramref name="timeout"/> and <see cref="MaxBytes"/> of output, and ends it past either.</summary>
    internal static Output Run(string exe, string[] args, TimeSpan timeout)
    {
        var psi = new ProcessStartInfo(exe)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Environment.SystemDirectory,   // wsl.exe complains of a directory the distro cannot see
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment["WSL_UTF8"] = "1";   // -l writes UTF-16 without it
        var clock = Stopwatch.StartNew();
        Process? proc;
        try { proc = Process.Start(psi); }
        catch (Exception e) when (e is Win32Exception or IOException or InvalidOperationException or PlatformNotSupportedException)
        {
            return new(-1, "", $"could not be started ({e.Message})");
        }
        if (proc is null) return new(-1, "", "could not be started");
        using (proc)
        {
            try { proc.StandardInput.Close(); }
            catch (IOException) { }
            _ = Task.Run(() =>
            {
                try { proc.StandardError.BaseStream.CopyTo(Stream.Null); }
                catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException) { }
            });
            // Windows opens these pipes for blocking reads, which no token ends: the wait is bounded, never the read
            var output = Task.Run(() => ReadBounded(proc.StandardOutput.BaseStream));
            try
            {
                if (!output.Wait(timeout)) return NoAnswer();
            }
            catch (AggregateException e) { End(proc); return new(-1, "", e.InnerException?.Message ?? e.Message); }
            // before the wait for its end: with nobody reading any more, a program that goes on writing never ends
            if (output.Result is not { } text) { End(proc); return new(-1, "", $"wrote more than {MaxBytes / 1024} kB"); }
            return proc.WaitForExit(Left()) ? new(proc.ExitCode, text) : NoAnswer();
            Output NoAnswer() { End(proc); return new(-1, "", $"no answer within {Canon.Duration(timeout)}"); }
        }
        TimeSpan Left() => timeout - clock.Elapsed is var left && left > TimeSpan.Zero ? left : TimeSpan.Zero;
    }

    /// <summary>All of <paramref name="from"/> as text, or null when it holds more than <see cref="MaxBytes"/>.</summary>
    static string? ReadBounded(Stream from)
    {
        var bytes = new byte[MaxBytes + 1];
        var read = 0;
        for (int n; read < bytes.Length && (n = from.Read(bytes, read, bytes.Length - read)) > 0;) read += n;
        // a wsl.exe too old for WSL_UTF8 writes UTF-16, whose ASCII is this with a zero byte after each letter
        return read > MaxBytes ? null : Encoding.UTF8.GetString(bytes, 0, read).Replace("\0", "");
    }

    static void End(Process proc)
    {
        try { proc.Kill(entireProcessTree: true); }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException or NotSupportedException or AggregateException) { }
    }
}
