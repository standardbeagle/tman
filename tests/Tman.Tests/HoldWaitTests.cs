using System.Diagnostics;
using System.Text.Json;
using Tman;
using Xunit;

namespace Tman.Tests;

/// <summary>
/// Holds as first-class bookings, driven through the built tman as a supervisor would: `hold
/// --wait` returns once admitted and the hold lives on with no tman process, bound to its owner by
/// pid and start; `release` gives it back; the owner exiting ends it; `queue --json` and `list
/// --json` show it with its owner, cost and place in line; `watch --json` streams all of it. Each
/// owner is a real process this test starts and kills, on every platform.
/// </summary>
[Trait("Tier", "long")]
public class HoldWaitTests : IDisposable
{
    readonly TempDir _home = new();
    readonly TempDir _cwd = new();
    readonly List<Process> _owners = [];

    public HoldWaitTests()
    {
        _home.WriteFile("tman.kdl", """
            queue "agents" {
                slots 1
                queue-timeout "2m"
            }
            queue "default" {
                cores 4
                mem 8g
            }
            """);
    }

    public void Dispose()
    {
        foreach (var p in _owners)
        {
            try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            p.Dispose();
        }
        _home.Dispose();
        _cwd.Dispose();
    }

    /// <summary>A process that lives until killed: the hold's owner.</summary>
    Process Owner()
    {
        var psi = OperatingSystem.IsWindows()
            ? new ProcessStartInfo("ping", "-n 600 127.0.0.1")
            : new ProcessStartInfo("sleep", "600");
        psi.RedirectStandardOutput = true;
        psi.UseShellExecute = false;
        var p = Process.Start(psi)!;
        _owners.Add(p);
        return p;
    }

    Task<TmanProcess.Result> Tman(params string[] args) => TmanProcess.Run(_home.Path, _cwd.Path, null, args);

    /// <summary>A tman left running, its stdout read line by line.</summary>
    sealed class Live : IDisposable
    {
        public required Process Proc;
        public readonly System.Collections.Concurrent.BlockingCollection<string> Lines = new();

        public JsonElement Next(Func<JsonElement, bool> match, TimeSpan within)
        {
            var deadline = DateTime.UtcNow + within;
            while (true)
            {
                var left = deadline - DateTime.UtcNow;
                if (left <= TimeSpan.Zero || !Lines.TryTake(out var line, left))
                    throw new TimeoutException("no matching line in time");
                var e = JsonDocument.Parse(line).RootElement.Clone();
                if (match(e)) return e;
            }
        }

        public void Dispose()
        {
            try { if (!Proc.HasExited) Proc.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            Proc.Dispose();
        }
    }

    Live Start(params string[] args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet",
            WorkingDirectory = _cwd.Path,
            // held open for the process's life, as a supervisor holds it: a watch whose stdin pipe reaches EOF
            // ends, and the test host's own stdin may be a pipe already at EOF (it was in CI)
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        psi.ArgumentList.Add(typeof(Tman.Program).Assembly.Location);
        foreach (var a in args) psi.ArgumentList.Add(a);
        foreach (var name in new[] { "TMAN_RUN_ID", "TMAN_LABELS", "CLAUDE_CODE_SESSION_ID" }) psi.Environment.Remove(name);
        psi.Environment["TMAN_HOME"] = _home.Path;
        var live = new Live { Proc = Process.Start(psi)! };
        live.Proc.OutputDataReceived += (_, e) => { if (e.Data is { Length: > 0 } d) live.Lines.Add(d); };
        live.Proc.ErrorDataReceived += (_, _) => { };
        live.Proc.BeginOutputReadLine();
        live.Proc.BeginErrorReadLine();
        return live;
    }

    static JsonElement Parse(string line) => JsonDocument.Parse(line).RootElement.Clone();

    async Task<JsonElement> Run(string id)
    {
        var list = await Tman("list", "--all", "--json");
        Assert.True(list.Exit == 0, list.Err);
        return Parse(list.Out).GetProperty("runs").EnumerateArray().Single(r => r.GetProperty("id").GetString() == id);
    }

    async Task<string> HoldFor(Process owner, params string[] extra)
    {
        var held = await Tman(["hold", "--queue", "agents", "--pid", owner.Id.ToString(), "--wait", "--label", "kind=agent", .. extra]);
        Assert.True(held.Exit == 0, held.Err);
        var id = held.Out.Trim();
        Assert.Equal(RunRecord.IdLength, id.Length);
        return id;
    }

    [Fact]
    public async Task AHoldTakenInsideARun_RecordsThatRun_AndOneTakenOutsideAnyRecordsNone()
    {
        // a CI job's later steps carry TMAN_RUN_ID=<the job's hold>: a hold one of them takes is that booking's work (RunRecord.WithinRun)
        var owner = Owner();
        var inside = await TmanProcess.Run(_home.Path, _cwd.Path, new Dictionary<string, string> { ["TMAN_RUN_ID"] = "jobhold00001" },
            "hold", "--queue", "default", "--cores", "1", "--mem", "1g", "--pid", owner.Id.ToString(), "--wait");
        Assert.True(inside.Exit == 0, inside.Err);
        var outside = await Tman("hold", "--queue", "default", "--cores", "1", "--mem", "1g", "--pid", owner.Id.ToString(), "--wait");
        Assert.True(outside.Exit == 0, outside.Err);
        Assert.Equal("jobhold00001", (await Run(inside.Out.Trim())).GetProperty("withinRun").GetString());
        Assert.Equal(JsonValueKind.Null, (await Run(outside.Out.Trim())).GetProperty("withinRun").ValueKind);
    }

    [Fact]
    public async Task HoldWait_ReturnsOnceAdmitted_AndTheHoldOutlivesTman_UntilReleased()
    {
        var owner = Owner();
        var id = await HoldFor(owner);

        var run = await Run(id);
        Assert.Equal("running", run.GetProperty("state").GetString());
        Assert.True(run.GetProperty("hold").GetBoolean());
        Assert.True(run.GetProperty("detached").GetBoolean());
        Assert.Equal(1, run.GetProperty("admittedSlots").GetInt32());
        Assert.Equal(owner.Id, run.GetProperty("owner").GetProperty("pid").GetInt32());
        Assert.Equal(JsonValueKind.String, run.GetProperty("owner").GetProperty("startedAt").ValueKind);
        Assert.Equal(OperatingSystem.IsLinux() ? JsonValueKind.Number : JsonValueKind.Null,
            run.GetProperty("owner").GetProperty("startTicks").ValueKind);
        Assert.Equal("agent", run.GetProperty("labels").GetProperty("kind").GetString());

        var queue = Parse((await Tman("queue", "agents", "--json")).Out);
        var q = queue.GetProperty("queues")[0];
        Assert.Equal(1, q.GetProperty("budget").GetProperty("slots").GetInt32());
        Assert.Equal(1, q.GetProperty("booked").GetProperty("slots").GetInt32());
        Assert.Equal(0, q.GetProperty("free").GetProperty("slots").GetInt32());
        Assert.False(q.GetProperty("probe").GetProperty("admitsNow").GetBoolean());
        var admitted = Assert.Single(q.GetProperty("admitted").EnumerateArray());
        Assert.Equal(id, admitted.GetProperty("id").GetString());
        Assert.Equal(owner.Id, admitted.GetProperty("owner").GetProperty("pid").GetInt32());
        Assert.Equal(JsonValueKind.String, admitted.GetProperty("queuedAt").ValueKind);
        Assert.Equal(JsonValueKind.Null, admitted.GetProperty("position").ValueKind);

        var released = await Tman("release", id);
        Assert.True(released.Exit == 0, released.Err);
        run = await Run(id);
        Assert.Equal("exited", run.GetProperty("state").GetString());
        Assert.Equal("released", run.GetProperty("endReason").GetString());
        Assert.False(owner.HasExited, "releasing a hold must never touch its owner");
    }

    [Fact]
    public async Task AHold_EndsWhenItsOwnerExits()
    {
        var owner = Owner();
        var id = await HoldFor(owner);
        owner.Kill(entireProcessTree: true);
        await owner.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));

        // every tman command sweeps on its way in, and the sweep gives a gone owner's booking back
        var run = await Run(id);
        Assert.Equal("exited", run.GetProperty("state").GetString());
        Assert.Equal("exit", run.GetProperty("endReason").GetString());
        Assert.Contains($"owner pid {owner.Id} exited", run.GetProperty("killReason").GetString());
    }

    [Fact]
    public async Task KillingAHold_EndsItsRecord_AndNotItsOwner()
    {
        var owner = Owner();
        var id = await HoldFor(owner);
        Assert.Equal(0, (await Tman("kill", id)).Exit);
        var run = await Run(id);
        Assert.Equal("killed", run.GetProperty("endReason").GetString());
        Assert.False(owner.HasExited);
    }

    // a hold with a tman process was killed in the same breath as it was asked to end: no `ended` line, and a signal's exit
    [Fact]
    public async Task KillingAWaitingHold_LetsItSayItEnded_AndExitAsStoppedByTman()
    {
        await HoldFor(Owner());                                   // takes the agents queue's one slot
        using var waiter = Start("hold", "--queue", "agents", "--pid", Owner().Id.ToString(), "--wait", "--json");
        var id = waiter.Next(e => e.GetProperty("event").GetString() == "waiting", TimeSpan.FromSeconds(30)).GetProperty("id").GetString()!;

        var killed = await Tman("kill", id);
        Assert.True(killed.Exit == 0, killed.Err);

        var ended = waiter.Next(e => e.GetProperty("event").GetString() == "ended", TimeSpan.FromSeconds(30));
        Assert.Equal(id, ended.GetProperty("id").GetString());
        Assert.True(waiter.Proc.WaitForExit(30_000));
        Assert.Equal(Runner.ExitStoppedByTman, waiter.Proc.ExitCode);
        Assert.Equal("cancelled", (await Run(id)).GetProperty("endReason").GetString());
    }

    [Fact]
    public async Task KillingAKeptHold_LetsItEndItself_AndExitAsStoppedByTman()
    {
        using var hold = Start("hold", "--queue", "agents", "--label", "sw=kept");
        var id = await Kept();

        var killed = await Tman("kill", id);
        Assert.True(killed.Exit == 0, killed.Err);

        Assert.True(hold.Proc.WaitForExit(30_000));
        Assert.Equal(Runner.ExitStoppedByTman, hold.Proc.ExitCode);
        Assert.Equal("killed", (await Run(id)).GetProperty("endReason").GetString());
    }

    /// <summary>The id of the foreground hold labelled sw=kept, once it holds.</summary>
    async Task<string> Kept()
    {
        for (var i = 0; i < 300; i++)
        {
            var list = await Tman("list", "--json", "--label", "sw=kept");
            var id = Parse(list.Out).GetProperty("runs").EnumerateArray()
                .Where(r => r.GetProperty("state").GetString() == "running").Select(r => r.GetProperty("id").GetString()).FirstOrDefault();
            if (id is not null) return id;
        }
        throw new TimeoutException("the hold never held");
    }

    // the kill of a process group: the request is down and the signal arrives before the hold has looked
    [UnixFact("delivers SIGTERM with `kill` to a kept tman hold")]
    public async Task AHoldAskedToEnd_ThenSignalled_EndsAsItWasAsked()
    {
        using var hold = Start("hold", "--queue", "agents", "--label", "sw=kept");
        var id = await Kept();

        File.WriteAllText(Path.Combine(_home.Path, "runs", id + ".kill"), Program.ReleasedReason);
        using (var kill = Process.Start("kill", ["-TERM", hold.Proc.Id.ToString()])!) kill.WaitForExit();

        Assert.True(hold.Proc.WaitForExit(30_000));
        Assert.Equal(0, hold.Proc.ExitCode);
        Assert.Equal("released", (await Run(id)).GetProperty("endReason").GetString());
    }

    // the signal ended tman where it stood; the booking stayed until a sweep, which recorded a lost run
    [UnixTheory("delivers SIGTERM/SIGHUP with `kill` to a waiting tman hold")]
    [InlineData("TERM", "terminated")]
    [InlineData("HUP", "its terminal closed")]
    public async Task AStopSignalToAWaitingHold_EndsItAsTheOwnersCancel(string signal, string words)
    {
        await HoldFor(Owner());                                   // takes the agents queue's one slot
        using var waiter = Start("hold", "--queue", "agents", "--pid", Owner().Id.ToString(), "--wait", "--json");
        var id = waiter.Next(e => e.GetProperty("event").GetString() == "waiting", TimeSpan.FromSeconds(30)).GetProperty("id").GetString()!;

        using (var kill = Process.Start("kill", [$"-{signal}", waiter.Proc.Id.ToString()])!) kill.WaitForExit();

        Assert.True(waiter.Proc.WaitForExit(30_000));
        Assert.Equal(Runner.ExitKilled, waiter.Proc.ExitCode);
        var run = await Run(id);
        Assert.Equal("cancelled", run.GetProperty("endReason").GetString());
        Assert.Equal($"{Admission.CancelledReason}: {words}", run.GetProperty("killReason").GetString());
    }

    [UnixTheory("delivers SIGTERM/SIGHUP with `kill` to a kept tman hold")]
    [InlineData("TERM", "terminated")]
    [InlineData("HUP", "its terminal closed")]
    [InlineData("INT", "interrupted")]
    public async Task AStopSignalToAKeptHold_EndsItAsTheOwnersCancel(string signal, string words)
    {
        using var hold = Start("hold", "--queue", "agents", "--label", "sw=kept");
        var id = await Kept();

        using (var kill = Process.Start("kill", [$"-{signal}", hold.Proc.Id.ToString()])!) kill.WaitForExit();

        Assert.True(hold.Proc.WaitForExit(30_000));
        Assert.Equal(Runner.ExitKilled, hold.Proc.ExitCode);
        var run = await Run(id);
        Assert.Equal("killed", run.GetProperty("endReason").GetString());
        Assert.Equal(words, run.GetProperty("killReason").GetString());
        Assert.Equal("cancelled", run.GetProperty("outcome").GetString());
    }

    [Fact]
    public async Task Release_RecordsWhatTheOwnerMeasured_AsTheHoldsUse()
    {
        // a Windows CI job held from WSL: tman can sample only the owner, a sleeping WSL process; the job's figures come from its hook
        var owner = Owner();
        var id = await HoldFor(owner);
        var released = await Tman("release", id, "--cpu-seconds", "1365.5", "--peak-mem", "3g", "--reason", "ci job completed");
        Assert.True(released.Exit == 0, released.Err);
        var run = await Run(id);
        Assert.Equal("released", run.GetProperty("endReason").GetString());
        Assert.Equal(1365.5, run.GetProperty("cpuSeconds").GetDouble());
        Assert.Equal(3072, run.GetProperty("peakMemMb").GetInt64());
        Assert.True(run.GetProperty("usageReported").GetBoolean());
        Assert.Contains("ci job completed", run.GetProperty("killReason").GetString());
    }

    [Fact]
    public async Task Release_WithoutFigures_IsNotReported_AndAReportedZeroIsKept()
    {
        var plain = await HoldFor(Owner());
        Assert.Equal(0, (await Tman("release", plain)).Exit);
        Assert.False((await Run(plain)).GetProperty("usageReported").GetBoolean());

        var idle = await HoldFor(Owner());
        Assert.Equal(0, (await Tman("release", idle, "--cpu-seconds", "0")).Exit);
        var run = await Run(idle);
        Assert.True(run.GetProperty("usageReported").GetBoolean());
        Assert.Equal(0, run.GetProperty("cpuSeconds").GetDouble());
    }

    [Theory]
    [InlineData("--cpu-seconds", "-1")]
    [InlineData("--cpu-seconds", "NaN")]
    [InlineData("--cpu-seconds", "1e12")]
    [InlineData("--peak-mem", "lots")]
    [InlineData("--peak-mem", "100000g")]
    public async Task Release_RefusesFiguresThatAreNotAMeasurement_AndKeepsTheHold(string flag, string value)
    {
        var id = await HoldFor(Owner());
        var r = await Tman("release", id, flag, value);
        Assert.NotEqual(0, r.Exit);
        Assert.Contains(flag, r.Err);
        Assert.Equal("running", (await Run(id)).GetProperty("state").GetString());
    }

    [Fact]
    public async Task Release_RefusesFiguresForAHoldStillInLine()
    {
        await HoldFor(Owner());                                   // takes the agents queue's one slot
        var owner = Owner();
        var waiting = TmanProcess.Run(_home.Path, _cwd.Path, null,
            ["hold", "--queue", "agents", "--pid", owner.Id.ToString(), "--wait", "--label", "sw=waiter"]);
        string? id = null;
        for (var i = 0; i < 100 && id is null; i++)
        {
            var list = await Tman("list", "--json", "--label", "sw=waiter");
            id = Parse(list.Out).GetProperty("runs").EnumerateArray().Select(r => r.GetProperty("id").GetString()).FirstOrDefault();
            if (id is null) await Task.Delay(100);
        }
        Assert.NotNull(id);
        var r = await Tman("release", id!, "--cpu-seconds", "10");
        Assert.Equal(1, r.Exit);
        Assert.Contains("still waiting", r.Err);
        Assert.Equal(0, (await Tman("release", id!)).Exit);       // without figures it goes, as ever
        await waiting.WaitAsync(TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task Release_RefusesOneJobsFiguresForSeveralHolds()
    {
        var a = await HoldFor(Owner());
        var b = await Tman("hold", "--queue", "default", "--cores", "1", "--mem", "1g", "--pid", Owner().Id.ToString(), "--wait");
        Assert.True(b.Exit == 0, b.Err);
        var r = await Tman("release", a, b.Out.Trim(), "--cpu-seconds", "10");
        Assert.NotEqual(0, r.Exit);
        Assert.Contains("one hold", r.Err);
    }

    [Fact]
    public async Task ReleaseRefusesARun_AndAnUnknownId()
    {
        var r = await Tman("release", "nosuchhold00");
        Assert.Equal(1, r.Exit);
        Assert.Contains("no live hold", r.Err);
    }

    [Fact]
    public async Task AWaitingHold_SaysItsPlace_AndIsAdmittedWhenTheSlotFrees()
    {
        var first = Owner();
        var firstId = await HoldFor(first);

        var second = Owner();
        using var waiter = Start("hold", "--queue", "agents", "--pid", second.Id.ToString(), "--wait", "--json");
        var added = waiter.Next(e => e.GetProperty("event").GetString() == "added", TimeSpan.FromSeconds(30));
        Assert.Equal(1, added.GetProperty("schema").GetInt32());
        var secondId = added.GetProperty("id").GetString()!;
        var waiting = waiter.Next(e => e.GetProperty("event").GetString() == "waiting", TimeSpan.FromSeconds(30));
        Assert.Equal(1, waiting.GetProperty("position").GetInt32());
        Assert.Equal("agents", waiting.GetProperty("queue").GetString());

        // the line, as `queue --json` reports it, shows the waiting hold with its owner and place
        var q = Parse((await Tman("queue", "agents", "--json")).Out).GetProperty("queues")[0];
        var line = Assert.Single(q.GetProperty("waiting").EnumerateArray());
        Assert.Equal(secondId, line.GetProperty("id").GetString());
        Assert.Equal(1, line.GetProperty("position").GetInt32());
        Assert.Equal(second.Id, line.GetProperty("owner").GetProperty("pid").GetInt32());
        Assert.Equal(JsonValueKind.Null, line.GetProperty("admittedAt").ValueKind);

        Assert.Equal(0, (await Tman("release", firstId)).Exit);
        var admitted = waiter.Next(e => e.GetProperty("event").GetString() == "admitted", TimeSpan.FromSeconds(30));
        Assert.Equal(secondId, admitted.GetProperty("id").GetString());
        Assert.Equal(JsonValueKind.Null, admitted.GetProperty("position").ValueKind);
        Assert.True(waiter.Proc.WaitForExit(30_000));
        Assert.Equal(0, waiter.Proc.ExitCode);
        Assert.Equal("running", (await Run(secondId)).GetProperty("state").GetString());
    }

    [Fact]
    public async Task AHoldOfRunningWork_IsAdmittedAtOnce_PastAFullBudget()
    {
        // the default queue's four cores are booked
        var first = Owner();
        var full = await Tman("hold", "--queue", "default", "--cores", "4", "--pid", first.Id.ToString(), "--wait");
        Assert.True(full.Exit == 0, full.Err);

        // a plain hold waits for room, and gives up at its timeout
        var plain = Owner();
        var waited = await Tman("hold", "--queue", "default", "--cores", "4", "--pid", plain.Id.ToString(), "--wait", "--queue-timeout", "1s");
        Assert.Equal(Runner.ExitStoppedByTman, waited.Exit);

        // a hold of work already running is booked now: waiting would only hide its load
        var running = Owner();
        var r = await Tman("hold", "--queue", "default", "--cores", "4", "--pid", running.Id.ToString(), "--running", "--wait", "--queue-timeout", "1s");
        Assert.True(r.Exit == 0, r.Err);
        var q = Parse((await Tman("queue", "default", "--json")).Out).GetProperty("queues")[0];
        Assert.Equal(8, q.GetProperty("booked").GetProperty("cores").GetDouble());
    }

    [Fact]
    public async Task AHoldOfRunningWork_StillWaitsForASlot()
    {
        var first = Owner();
        await HoldFor(first);
        var second = Owner();
        var r = await Tman("hold", "--queue", "agents", "--pid", second.Id.ToString(), "--running", "--wait", "--queue-timeout", "1s");
        Assert.Equal(Runner.ExitStoppedByTman, r.Exit);
    }

    [Fact]
    public async Task AWaitingHold_GivesUpAtItsQueueTimeout()
    {
        var first = Owner();
        await HoldFor(first);
        var second = Owner();
        var r = await Tman("hold", "--queue", "agents", "--pid", second.Id.ToString(), "--wait", "--queue-timeout", "1s", "--json");
        Assert.Equal(Runner.ExitStoppedByTman, r.Exit);
        var last = Parse(r.Out.Trim().Split('\n')[^1]);
        Assert.Equal("ended", last.GetProperty("event").GetString());
        Assert.Equal("queue-timeout", last.GetProperty("run").GetProperty("endReason").GetString());
    }

    [Fact]
    public async Task Watch_StreamsHoldsAndBudget_InRevOrder()
    {
        using var watch = Start("watch", "--json", "--queue", "agents");
        var revs = new List<long>();
        JsonElement Next(string evt)
        {
            var e = watch.Next(x => { revs.Add(x.GetProperty("rev").GetInt64()); return x.GetProperty("event").GetString() == evt; },
                TimeSpan.FromSeconds(30));
            return e;
        }
        var budget = Next("budget");
        Assert.Equal(1, budget.GetProperty("budget").GetProperty("slots").GetInt32());
        Assert.Equal(0, budget.GetProperty("booked").GetProperty("slots").GetInt32());
        Next("ready");

        var owner = Owner();
        var id = await HoldFor(owner);
        var admitted = Next("hold-admitted");
        Assert.Equal(id, admitted.GetProperty("id").GetString());
        Assert.Equal("agents", admitted.GetProperty("run").GetProperty("queue").GetString());
        var booked = Next("budget");
        Assert.Equal(1, booked.GetProperty("booked").GetProperty("slots").GetInt32());

        Assert.Equal(0, (await Tman("release", id)).Exit);
        var released = Next("hold-released");
        Assert.Equal("released", released.GetProperty("run").GetProperty("endReason").GetString());

        // rev rises by one per line, whatever the line
        Assert.Equal(revs.OrderBy(r => r), revs);
        Assert.Equal(revs.Count, revs.Distinct().Count());
        Assert.Equal(Enumerable.Range((int)revs[0], revs.Count).Select(i => (long)i), revs);
    }

    [UnixFact("sends SIGINT, which Windows has no equivalent of for a console-less child")]
    public async Task Watch_EndsCleanlyOnSigint()
    {
        using var watch = Start("watch", "--json");
        watch.Next(x => x.GetProperty("event").GetString() == "ready", TimeSpan.FromSeconds(30));
        using (var kill = Process.Start("kill", ["-INT", watch.Proc.Id.ToString()])) await kill.WaitForExitAsync();
        Assert.True(watch.Proc.WaitForExit(15_000), "watch did not end on SIGINT");
        Assert.Equal(0, watch.Proc.ExitCode);
    }

    [Fact]
    public void Watch_WhoseStdinPipeCloses_Ends()
    {
        // BeagleTerm's daemon holds the write end of the watch's stdin; a daemon that is killed closes it
        var psi = new ProcessStartInfo
        {
            FileName = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet",
            WorkingDirectory = _cwd.Path, RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false,
        };
        psi.ArgumentList.Add(typeof(Tman.Program).Assembly.Location);
        psi.ArgumentList.Add("watch");
        psi.ArgumentList.Add("--json");
        foreach (var name in new[] { "TMAN_RUN_ID", "TMAN_LABELS", "CLAUDE_CODE_SESSION_ID" }) psi.Environment.Remove(name);
        psi.Environment["TMAN_HOME"] = _home.Path;
        using var p = Process.Start(psi)!;
        try
        {
            string? line;
            while ((line = p.StandardOutput.ReadLine()) is not null && !line.Contains("\"ready\"")) { }
            Assert.NotNull(line);
            p.StandardInput.Close();
            Assert.True(p.WaitForExit(15_000), "watch kept running after its stdin closed");
            Assert.Equal(0, p.ExitCode);
        }
        finally { if (!p.HasExited) p.Kill(); }
    }

    [UnixFact("a parent shell that exits reparents its child")]
    public async Task Watch_WhoseParentDied_Ends_EvenWithNothingToWrite()
    {
        // BeagleTerm's session server restarting left 6-8 orphaned watchers per host (2026-12-06): with an
        // idle store a watch writes nothing, so it never learned that its reader was gone.
        var dotnet = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet";
        var dll = typeof(Tman.Program).Assembly.Location;
        var psi = new ProcessStartInfo("sh", ["-c", $"TMAN_HOME='{_home.Path}' '{dotnet}' '{dll}' watch --json >/dev/null 2>&1 & echo $!; sleep 4"])
        {
            RedirectStandardOutput = true, UseShellExecute = false, WorkingDirectory = _cwd.Path,
        };
        psi.Environment.Remove("TMAN_RUN_ID");
        using var sh = Process.Start(psi)!;
        var pid = int.Parse((await sh.StandardOutput.ReadToEndAsync()).Trim());
        await sh.WaitForExitAsync();   // the watch started under the shell; the shell is gone and the watch reparented
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
        while (DateTime.UtcNow < deadline && Directory.Exists($"/proc/{pid}") && !File.ReadAllText($"/proc/{pid}/stat").Contains(") Z "))
            await Task.Delay(200);
        var alive = Directory.Exists($"/proc/{pid}") && !File.ReadAllText($"/proc/{pid}/stat").Contains(") Z ");
        if (alive) try { Process.GetProcessById(pid).Kill(); } catch (ArgumentException) { }
        Assert.False(alive, "an orphaned watch kept running");
    }

    [Fact]
    public async Task ARunInASlotQueue_TakesOneSlotByDefault_AndAPlainQueueNone()
    {
        var q = Parse((await Tman("queue", "--json")).Out).GetProperty("queues").EnumerateArray().ToList();
        var agents = q.Single(x => x.GetProperty("name").GetString() == "agents");
        var plain = q.Single(x => x.GetProperty("name").GetString() == "default");
        Assert.Equal(1, agents.GetProperty("defaultCost").GetProperty("slots").GetInt32());
        Assert.Equal(1, agents.GetProperty("probe").GetProperty("slots").GetInt32());
        Assert.Equal(0, plain.GetProperty("probe").GetProperty("slots").GetInt32());
        // a queue that counts no slots says so with null, never a number a reader could compare
        Assert.Equal(JsonValueKind.Null, plain.GetProperty("budget").GetProperty("slots").ValueKind);
        Assert.Equal(JsonValueKind.Null, plain.GetProperty("free").GetProperty("slots").ValueKind);
        Assert.Equal(4, plain.GetProperty("declaredBudget").GetProperty("cores").GetDouble());
        Assert.Equal(JsonValueKind.Null, Parse((await Tman("queue", "--json")).Out).GetProperty("host").GetProperty("userReserve").ValueKind);
    }
}
