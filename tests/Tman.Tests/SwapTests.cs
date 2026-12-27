using System.Diagnostics;
using Tman;
using Xunit;

namespace Tman.Tests;

/// <summary>`tman swap`: another tman at an installed one's path, with runs under way, and back again when it does not know what the old one knew.</summary>
[Collection("cwd")]
public sealed class SwapTests : IDisposable
{
    readonly TempDir _home = new();
    readonly TempDir _dir = new();
    readonly string? _prevHome = Environment.GetEnvironmentVariable("TMAN_HOME");

    public SwapTests()
    {
        Environment.SetEnvironmentVariable("TMAN_HOME", _home.Path);
        Store.EnsureDirs();
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("TMAN_HOME", _prevHome);
        _home.Dispose();
        _dir.Dispose();
    }

    string At(string name) => Path.Combine(_dir.Path, name);

    /// <summary>A stand-in tman: a script with a version, the live runs and queues it knows, how its small run ends, and the oldest it shares with.</summary>
    string Fake(string file, string version, string live = "", string queues = "default", int run = 0, string? oldest = null, string errors = "")
    {
        static string Objects(string field, string names) =>
            string.Join(",", names.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(n => $"{{\"{field}\":\"{n}\"}}"));
        var path = _dir.WriteFile(file, $$"""
            #!/bin/sh
            case "$1" in
              --version) echo "tman {{version}}" ;;
              list) echo '{"runs":[{{Objects("id", live)}}]}' ;;
              queue) echo '{"configErrors":[{{errors}}],"queues":[{{Objects("name", queues)}}]}' ;;
              run) exit {{run}} ;;
              swap) {{(oldest is null ? "exit 127" : "echo " + oldest)}} ;;
            esac
            """);
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    string[] Left() => Directory.GetFiles(_dir.Path).Select(f => Path.GetFileName(f)).Order(StringComparer.Ordinal).ToArray();

    [UnixFact("its tmans are shell scripts")]
    public void ASwap_PutsTheNewOneInPlace_AndKeepsTheOldAsTheWayBack()
    {
        var installed = Fake("tman", "0.29.0", live: "a b");
        var old = File.ReadAllText(installed);
        var next = Fake("new", "0.30.0", live: "a b", oldest: "0.28.8");

        Assert.Equal(0, Swap.Cmd([next, "--at", installed], null));

        Assert.Equal(File.ReadAllText(next), File.ReadAllText(installed));
        Assert.Equal(old, File.ReadAllText(At("tman.previous")));
        Assert.Equal(["new", "tman", "tman.previous"], Left());

        // and back, from the very file the swap kept
        Assert.Equal(0, Swap.Cmd([At("tman.previous"), "--at", installed], null));
        Assert.Equal(old, File.ReadAllText(installed));
    }

    [UnixTheory("its tmans are shell scripts")]
    [InlineData("a", "default pg", 0)]      // does not know a live run
    [InlineData("a b", "default", 0)]       // does not know a queue
    [InlineData("a b", "default pg", 74)]   // cannot carry a run
    public void ANewOneThatDoesNotDoWhatTheOldOneDid_IsUndoneOnEverySide(string live, string queues, int run)
    {
        var installed = Fake("tman", "0.29.0", live: "a b", queues: "default pg");
        var windows = Fake("tman.exe", "0.29.0", live: "a b", queues: "default pg");
        var (old, oldWindows) = (File.ReadAllText(installed), File.ReadAllText(windows));
        var good = Fake("new", "0.30.0", live: "a b", queues: "default pg", oldest: "0.28.8");
        var bad = Fake("new.exe", "0.30.0", live, queues, run, oldest: "0.28.8");

        Assert.Equal(1, Swap.Cmd([good, "--at", installed, "--windows", bad, "--windows-at", windows], null));

        Assert.Equal(old, File.ReadAllText(installed));
        Assert.Equal(oldWindows, File.ReadAllText(windows));
        Assert.Equal(["new", "new.exe", "tman", "tman.exe"], Left());
    }

    /// <summary>A stand-in that answers otherwise under another name: <paramref name="text"/> of its script becomes <paramref name="there"/> where its file is called <paramref name="name"/>.</summary>
    static void Under(string name, string file, string text, string there)
    {
        var script = File.ReadAllText(file);
        Assert.Contains(text, script);
        File.WriteAllText(file, script.Replace(text, $"case \"$0\" in */{name}) {there} ;; *) {text} ;; esac"));
    }

    [UnixFact("its tmans are shell scripts")]
    public void ARunThatEndsDuringTheSwap_IsNoFaultOfTheNewOne()
    {
        // the old one knew a and b before; asked again beside the new one, b has ended there too
        var installed = Fake("tman", "0.29.0", live: "a b");
        Under("tman.previous", installed, """echo '{"runs":[{"id":"a"},{"id":"b"}]}'""", """echo '{"runs":[{"id":"a"}]}'""");
        var next = Fake("new", "0.30.0", live: "a", oldest: "0.28.8");

        Assert.Equal(0, Swap.Cmd([next, "--at", installed], null));
        Assert.Equal(File.ReadAllText(next), File.ReadAllText(installed));
    }

    [UnixFact("its tmans are shell scripts")]
    public void ANewOneThatIsAnotherVersionOnceInPlace_IsUndone()
    {
        var installed = Fake("tman", "0.29.0");
        var old = File.ReadAllText(installed);
        var next = Fake("new", "0.30.0", oldest: "0.28.8");
        Under("tman", next, "echo \"tman 0.30.0\"", "echo \"tman 0.27.0\"");

        Assert.Equal(1, Swap.Cmd([next, "--at", installed], null));
        Assert.Equal(old, File.ReadAllText(installed));
    }

    [UnixTheory("its tmans are shell scripts")]
    [InlineData("", "\"cores: not a number\"", 1)]                          // it refuses what the old one reads
    [InlineData("\"cores: not a number\"", "\"cores: not a number\"", 0)]   // a fault the config had before is not the new one's
    public void ANewOneThatRefusesMoreOfTheConfig_IsUndone(string before, string now, int exit)
    {
        var installed = Fake("tman", "0.29.0", errors: before);
        var old = File.ReadAllText(installed);
        var next = Fake("new", "0.30.0", oldest: "0.28.8", errors: now);

        Assert.Equal(exit, Swap.Cmd([next, "--at", installed], null));
        Assert.Equal(exit == 0 ? File.ReadAllText(next) : old, File.ReadAllText(installed));
    }

    [UnixFact("its tmans are shell scripts, one behind a link")]
    public void ALinkToTheInstalledOne_StaysALink_AndItsTargetIsReplaced()
    {
        var installed = Fake("real", "0.29.0");
        File.CreateSymbolicLink(At("tman"), installed);
        var next = Fake("new", "0.30.0", oldest: "0.28.8");

        Assert.Equal(0, Swap.Cmd([next, "--at", At("tman")], null));

        Assert.Equal(installed, new FileInfo(At("tman")).LinkTarget);
        Assert.Equal(File.ReadAllText(next), File.ReadAllText(installed));
    }

    [UnixFact("its tmans are shell scripts")]
    public void AWayBackThatFails_KeepsTheFileItWasGiven()
    {
        var installed = Fake("tman", "0.30.0", live: "a", oldest: "0.28.8");
        var previous = Fake("tman.previous", "0.29.0", live: "");
        var (current, given) = (File.ReadAllText(installed), File.ReadAllText(previous));

        Assert.Equal(1, Swap.Cmd([previous, "--at", installed], null));

        Assert.Equal(current, File.ReadAllText(installed));
        Assert.Equal(given, File.ReadAllText(previous));
    }

    [UnixTheory("its tmans are shell scripts")]
    [InlineData("0.29.0", "a", "0.30.0", null, "0.30.0", 75)]    // the new one shares with nothing older, and a run is under way
    [InlineData("0.29.0", "", "0.30.0", null, "0.30.0", 0)]      // the same with nothing under way
    [InlineData("0.30.0", "a", "0.29.0", "0.30.0", null, 75)]    // the way back: the installed one is the newer, and says so
    [InlineData("0.30.0", "a", "0.29.0", "0.29.0", null, 0)]
    [InlineData("0.28.5", "a", "0.29.0", null, null, 75)]        // a newer one from before the question: this tman's own floor
    public void OnlyVersionsThatCannotShareAStore_NeedTheRunsToEnd(string was, string live, string becomes, string? wasSays, string? becomesSays, int exit)
    {
        var installed = Fake("tman", was, live, oldest: wasSays);
        var old = File.ReadAllText(installed);
        var next = Fake("new", becomes, live, oldest: becomesSays);

        Assert.Equal(exit, Swap.Cmd([next, "--at", installed], null));

        Assert.Equal(exit == 0 ? File.ReadAllText(next) : old, File.ReadAllText(installed));
        if (exit != 0) Assert.Equal(["new", "tman"], Left());
    }

    [UnixFact("its tmans are shell scripts")]
    public void AFileThatIsNoTman_ChangesNothing()
    {
        var installed = Fake("tman", "0.29.0");
        var old = File.ReadAllText(installed);

        Assert.Equal(1, Swap.Cmd([_dir.WriteFile("new", "\0half a download"), "--at", installed], null));

        Assert.Equal(old, File.ReadAllText(installed));
        Assert.Equal(["new", "tman"], Left());
    }

    /// <summary>On Windows the program that runs cannot be overwritten, only moved aside: this is the test of that.</summary>
    [Fact]
    public async Task ARunThatIsUnderWay_EndsWithTheTmanItBeganWith()
    {
        var exe = OperatingSystem.IsWindows() ? "tman.exe" : "tman";
        foreach (var file in Directory.GetFiles(AppContext.BaseDirectory, "*tman*")) File.Copy(file, At(Path.GetFileName(file)));
        var psi = new ProcessStartInfo(At(exe)) { UseShellExecute = false, RedirectStandardInput = true, WorkingDirectory = _home.Path };
        var done = Path.Combine(_home.Path, "done");
        string[] child = OperatingSystem.IsWindows() ? ["cmd", "/c", $"ping -n 16 127.0.0.1 >nul & echo x>{done}"] : ["sh", "-c", $"sleep 15; echo x > '{done}'"];
        foreach (var a in new[] { "run", "--no-queue", "--name", "across", "--" }.Concat(child)) psi.ArgumentList.Add(a);
        psi.Environment.Remove(Runner.ParentIdEnvVar);
        using var run = Process.Start(psi)!;
        for (var i = 0; i < 200 && !Store.LoadLive().Any(r => r is { Name: "across", State: RunState.Running }); i++) await Task.Delay(50);

        // the same program from another file: what is under test is the replacing, with the old one running
        var next = Path.Combine(AppContext.BaseDirectory, exe);
        Assert.Equal(0, Swap.Cmd([next, "--at", At(exe)], null));

        Assert.False(run.HasExited, "the run ended with the swap");
        Assert.False(File.Exists(done));
        Assert.True(File.Exists(At(OperatingSystem.IsWindows() ? "tman.previous.exe" : "tman.previous")));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await run.WaitForExitAsync(deadline.Token);
        Assert.Equal(0, run.ExitCode);
        Assert.True(File.Exists(done));
    }
}
