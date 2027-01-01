using System.Diagnostics;

namespace Tman.Tests;

/// <summary>
/// The built tman, run as its own process. A report meant for another program is tested through
/// that program's door: the bytes on a real stdout, which no other test class can write into, and
/// an environment that is the child's own, so setting TMAN_LABELS for one run cannot leak into a
/// test running beside it.
/// </summary>
static class TmanProcess
{
    /// <summary>
    /// The environment a supervisor's own run would hand down, removed so the child is a top-level
    /// tman: under `tman test` this suite carries TMAN_RUN_ID, and a child that inherited it would
    /// read itself as nested and skip its queue. <see cref="AssumeAnIdleHost"/> clears them from the
    /// suite's own environment too, so a helper that forgets to remove them hands down nothing.
    /// </summary>
    internal static readonly string[] Inherited = ["TMAN_RUN_ID", "TMAN_WRAPPER_RUN", "TMAN_LABELS", "TMAN_EXIT_HINT_FILE", "TMAN_LIMIT_STRETCH", "CLAUDE_CODE_SESSION_ID"];

    public sealed record Result(int Exit, string Out, string Err);

    /// <summary>Runs tman with <paramref name="args"/> against the store at <paramref name="home"/>.</summary>
    public static Task<Result> Run(string home, string cwd, IReadOnlyDictionary<string, string>? env, params string[] args) =>
        Start(home, cwd, env, [], args);

    /// <summary>The same from a folder that is removed once the process stands in it. Not for Windows, which keeps such a folder.</summary>
    public static Task<Result> RunInADeletedFolder(string home, string folder, params string[] args) =>
        Start(home, folder, null, ["/bin/sh", "-c", "rmdir \"$PWD\" && exec \"$@\"", "sh"], args);

    static async Task<Result> Start(string home, string cwd, IReadOnlyDictionary<string, string>? env, string[] through, string[] args)
    {
        string[] line = [.. through, Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet"];
        var psi = new ProcessStartInfo
        {
            FileName = line[0],
            WorkingDirectory = cwd,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var a in line.Skip(1)) psi.ArgumentList.Add(a);
        psi.ArgumentList.Add(typeof(Tman.Program).Assembly.Location);
        foreach (var a in args) psi.ArgumentList.Add(a);
        foreach (var name in Inherited) psi.Environment.Remove(name);
        psi.Environment["TMAN_HOME"] = home;
        if (env is not null)
            foreach (var (k, v) in env) psi.Environment[k] = v;

        using var proc = Process.Start(psi)!;
        var stdout = proc.StandardOutput.ReadToEndAsync();
        var stderr = proc.StandardError.ReadToEndAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try { await proc.WaitForExitAsync(deadline.Token); }
        catch (OperationCanceledException)
        {
            proc.Kill(entireProcessTree: true);
            // what it said until then tells what it was waiting for; a reader that stays open must not hide the timeout
            string Said(Task<string> t) => t.Wait(TimeSpan.FromSeconds(5)) ? t.Result.Trim() : "(still open)";
            throw new TimeoutException($"tman {string.Join(' ', args)} did not exit within 60s; it said: {Said(stdout)} {Said(stderr)}");
        }
        return new Result(proc.ExitCode, await stdout, await stderr);
    }
}
