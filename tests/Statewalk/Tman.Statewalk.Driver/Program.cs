using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Tman.Statewalk;

/// <summary>
/// Drives the tman CLI for statewalk. Every tman it starts runs against a store of its own: a fresh
/// TMAN_HOME per reset under a temp directory, with TMAN_HOST_LOAD=off (only tman's own bookings count,
/// so the machine's load cannot hold a queue) and with the caller's TMAN_RUN_ID / TMAN_LABELS removed (a
/// run inside a supervised tree would otherwise join no queue). It never reads or writes ~/.tman.
///
/// Bindings, each through the public CLI only (README "Commands", "Reports for another program"):
///   start / enqueue / hold / replace   tman run ... -- sh -c 'read x &lt; FIFO; exit $x', tman hold --wait
///   exitOk / exitFail (environment)    the run's own command exits 0 / 3 (the driver writes the code to its FIFO)
///   kill*                              tman kill &lt;id&gt;
///   release*                           tman release &lt;id&gt;
///   ownerExits (environment)           the hold's --pid process is killed
///   timeOut / stall (environment)      nothing: wait for tman to end the run on its own short deadline
///   observe a run or hold              tman list --all --json, the record carrying the label sw=&lt;instance&gt;
///   observe a queue                    tman queue &lt;name&gt; --json, booked.slots (or booked.cores)
/// A refusal's code comes from what tman says, since tman's CLI has no codes of its own: see Refusal().
/// </summary>
static class Program
{
    static async Task<int> Main()
    {
        var input = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
        var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
        await using var driver = new TmanDriver();
        string? line;
        while ((line = await input.ReadLineAsync()) != null)
        {
            if (line.Trim().Length == 0) continue;
            Request? request;
            try { request = JsonSerializer.Deserialize<Request>(line, Protocol.Json); }
            catch (JsonException e)
            {
                await output.WriteLineAsync(JsonSerializer.Serialize(Reply.Fault($"not a request: {e.Message}"), Protocol.Json));
                continue;
            }
            if (request == null) continue;
            Reply reply;
            try
            {
                reply = request.Op switch
                {
                    "hello" => request.Protocol == Protocol.Version
                        ? new Reply { Result = "ok", Driver = "tman-cli", Adapters = ["cli"], Capabilities = [] }
                        : Reply.Fault($"this driver speaks protocol {Protocol.Version}, not {request.Protocol}"),
                    "reset" => await driver.ResetAsync(request.Fixture),
                    "perform" => await driver.PerformAsync(request),
                    "advance" => Reply.Unsupported("tman has no clock a CLI client can move"),
                    "observe" => await driver.ObserveAsync(request.Machine!, request.Instance!),
                    "bye" => new Reply { Result = "ok" },
                    _ => Reply.Fault($"unknown op '{request.Op}'"),
                };
            }
            catch (Exception e)
            {
                Console.Error.WriteLine($"driver: {request.Op} failed: {e}");
                reply = Reply.Fault($"{request.Op}: {e.GetType().Name}: {e.Message}");
            }
            await output.WriteLineAsync(JsonSerializer.Serialize(reply with { Id = request.Id }, Protocol.Json));
            if (request.Op == "bye") break;
        }
        return 0;
    }
}

sealed partial class TmanDriver : IAsyncDisposable
{
    /// <summary>How long a step may take to show its effect before the driver hands over to observe.</summary>
    static readonly TimeSpan Settle = TimeSpan.FromSeconds(double.Parse(Environment.GetEnvironmentVariable("SW_SETTLE_SECONDS") ?? "10"));
    /// <summary>
    /// How long a process may stay on its way to an armed pause point (<see cref="HoldAsync"/>) before the step says it is
    /// stuck. Not a guess at how slow a machine may be: the step must answer inside statewalk's per-request deadline
    /// (testwalk.kdl's --deadline 60; a reply after it desynchronises every request that follows), and saying which point
    /// the process never reached is more use than that deadline's own fault.
    /// </summary>
    static readonly TimeSpan HoldBudget = TimeSpan.FromSeconds(40);
    /// <summary>The deadline model's real timeouts (4s) plus tman's own tick.</summary>
    static readonly TimeSpan DeadlineWait = TimeSpan.FromSeconds(15);

    /// <summary>The machine config each model's fixture names (written to the fresh TMAN_HOME's tman.kdl).</summary>
    static readonly Dictionary<string, string> Fixtures = new()
    {
        ["q-slots-1"] = "queue \"q\" { slots 1; }\n",
        ["q-cores-4-pg-slots-1"] = "queue \"q\" { cores 4; mem \"4g\"; }\nqueue \"pg\" { slots 1; }\n",
        ["pg-slots-1"] = "queue \"pg\" { slots 1; }\n",
        ["no-queue"] = "",
        // the race models': q-slots-1 with every waiter's own admission passes switched off, so the driver's
        // `tman _arbitrate q` is the only pass (seam "arbiter.request", see Seams.cs)
        ["q-slots-1-driver-passes"] = "queue \"q\" { slots 1; }\n",
        // the admission model's: written at reset from the replayed host's numbers (Admission.cs)
        [AdmissionFixture] = "",
        [LaneFixture] = "",
        // core-target's: written at reset from the machine's own cores (CoreTarget.cs)
        [CoreTargetFixture] = "",
        // yielding's: the same (Yielding.cs)
        [YieldingFixture] = "",
        // few-cores': earlier runs in the history, nothing queued (FewCores.cs)
        [FewCoresFixture] = "",
        // slot-turn-nested's: an older run needs q's room and pg's slot (SlotTurn.cs)
        [NestedSlotFixture] = "queue \"q\" { cores 4; mem \"4g\"; }\nqueue \"pg\" { slots 1; }\n",
    };

    /// <summary>The seams each fixture switches off for the whole scenario (a file `&lt;point&gt;.off` in the seams directory).</summary>
    static readonly Dictionary<string, string[]> FixtureSeamsOff = new()
    {
        ["q-slots-1-driver-passes"] = ["arbiter.request"],
        [AdmissionFixture] = ["arbiter.request"],
        [LaneFixture] = ["arbiter.request"],
        [CoreTargetFixture] = ["arbiter.request"],
        [YieldingFixture] = ["arbiter.request"],
        [NestedSlotFixture] = ["arbiter.request"],
    };

    // An absolute path (testwalk.kdl's tier env names it from {repo}): each scenario runs tman in its own work dir.
    readonly string _tman = Environment.GetEnvironmentVariable("TMAN_BIN") is { Length: > 0 } b && Path.IsPathFullyQualified(b)
        ? b : throw new InvalidOperationException("TMAN_BIN must be the absolute path of the tman binary under test");
    readonly string _root = Directory.CreateTempSubdirectory("tman-statewalk-").FullName;
    int _resets;
    string _home = "", _work = "", _seams = "";
    readonly Dictionary<string, Launched> _launched = new();
    /// <summary>The race models' other processes (a sweep, a pass), by instance: paused at a seam, or done.</summary>
    readonly Dictionary<string, Process> _helpers = new();
    /// <summary>race-start: the pid of a run's command, which says it itself. tman's record does not, and that it may not is the race.</summary>
    readonly Dictionary<string, int> _commands = new();
    JsonArray? _listCache;

    sealed record Launched(Process Tman, string Fifo, string Log, Process? Owner);

    // ---- reset -------------------------------------------------------------------------------

    public async Task<Reply> ResetAsync(string? fixture)
    {
        if (fixture == null || !Fixtures.TryGetValue(fixture, out var config))
            return Reply.Unsupported($"no fixture '{fixture}'");
        await TearDownAsync();
        var dir = Path.Combine(_root, $"r{++_resets}");
        _home = Path.Combine(dir, "home");
        _work = Path.Combine(dir, "work");
        _seams = Path.Combine(dir, "seams");
        Directory.CreateDirectory(_home);
        Directory.CreateDirectory(_work);
        Directory.CreateDirectory(_seams);
        foreach (var point in FixtureSeamsOff.GetValueOrDefault(fixture, []))
            await File.WriteAllTextAsync(Path.Combine(_seams, point + ".off"), "");
        await File.WriteAllTextAsync(Path.Combine(_home, "tman.kdl"), config);
        _replay = null;
        _nestedSlot = false;
        _coreTarget = false;
        _fewCores = false;
        _yielding = false;
        if (fixture == FewCoresFixture) return ResetFewCores();
        if (fixture == CoreTargetFixture) return await ResetCoreTargetAsync();
        if (fixture == YieldingFixture) return await ResetYieldingAsync();
        if (fixture == NestedSlotFixture) return await ResetNestedSlotAsync();
        if (fixture is AdmissionFixture or LaneFixture) return await ResetAdmissionAsync(lane: fixture == LaneFixture);
        return Reply.Ok();
    }

    async Task TearDownAsync()
    {
        _listCache = null;
        _queueCache = null;
        // nothing armed may pause the teardown's own tman calls, and nothing paused may outlive the scenario
        if (_seams.Length > 0 && Directory.Exists(_seams))
            foreach (var f in Directory.EnumerateFiles(_seams)) File.Delete(f);
        foreach (var h in _helpers.Values)
        {
            try { if (!h.HasExited) h.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            try { await h.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10)); } catch (TimeoutException) { }
            h.Dispose();
        }
        _helpers.Clear();
        if (_home.Length > 0 && Directory.Exists(_home))
        {
            foreach (var r in await ListAsync())
                if (r!["state"]?.GetValue<string>() is "queued" or "running")
                    await TmanAsync(["kill", r["id"]!.GetValue<string>(), "--reason", "statewalk reset"]);
        }
        foreach (var l in _launched.Values)
        {
            foreach (var p in new[] { l.Tman, l.Owner })
            {
                if (p == null) continue;
                try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                try { await p.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10)); } catch (TimeoutException) { }
                p.Dispose();
            }
        }
        _launched.Clear();
        foreach (var pid in _commands.Values.Where(Runs))
            try { using var left = Process.GetProcessById(pid); left.Kill(entireProcessTree: true); }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException) { }
        _commands.Clear();
        if (_home.Length > 0)
        {
            var dir = Path.GetDirectoryName(_home)!;
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await TearDownAsync();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    // ---- perform -----------------------------------------------------------------------------

    public async Task<Reply> PerformAsync(Request r)
    {
        _listCache = null;
        var machine = r.Machine!; var action = r.Action!; var inst = r.Instance!;
        var expect = r.Expect ?? [];
        if (await FewCoresStepAsync(machine, action, inst) is { } few) return few;
        if (await CoreTargetStepAsync(machine, action, inst) is { } aimed) return aimed;
        if (await YieldingStepAsync(machine, action, inst) is { } yielded) return yielded;
        if (await AdmissionStepAsync(machine, action, inst, expect) is { } admission) return admission;
        if (await NestedSlotStepAsync(machine, action) is { } nested) return nested;
        if (await RaceStepAsync(machine, action, inst, expect) is { } raced) return raced;
        switch (action)
        {
            case "start" or "enqueue" or "replace" or "startTimed" or "startQuiet" or "hold" or "holdWaiting":
                return await LaunchAsync(machine, action, inst, expect);

            case var a when a.StartsWith("exitOk") || a.StartsWith("exitFail"):
            {
                if (!_launched.TryGetValue(inst, out var l)) return Reply.Fault($"{inst} was never started");
                var code = a.StartsWith("exitOk") ? "0" : "3";
                // The FIFO's reader is the run's command; a command that never started has none, and the
                // write gives up rather than wait for one.
                var w = await RunAsync("/bin/sh", ["-c", "printf '%s\\n' \"$1\" > \"$2\"", "sh", code, l.Fifo], TimeSpan.FromSeconds(5));
                if (w.Code != 0) return Reply.Fault($"{inst}'s command is not reading its exit code (is it running?)");
                try { await l.Tman.WaitForExitAsync().WaitAsync(Settle); }
                catch (TimeoutException) { return Reply.Fault($"{inst}'s tman did not exit within {Settle.TotalSeconds}s of its command"); }
                await SettleAsync(expect);
                return Reply.Done();
            }

            case "timeOut" or "stall":
                await SettleAsync(expect, DeadlineWait);
                return Reply.Done();

            // run.kdl: the caller stops the run with SIGTERM to its tman, as fleet-run's lifeline does
            case "terminate" or "terminateHandoff":
            {
                if (!_launched.TryGetValue(inst, out var l)) return Reply.Fault($"{inst} was never started");
                if (l.Tman.HasExited) return Reply.Fault($"{inst}'s tman has already exited");
                var sent = await RunAsync("kill", ["-TERM", l.Tman.Id.ToString()], TimeSpan.FromSeconds(5));
                if (sent.Code != 0) return Reply.Fault($"kill -TERM {l.Tman.Id}: {sent.Err.Trim()}");
                try { await l.Tman.WaitForExitAsync().WaitAsync(Settle); }
                catch (TimeoutException) { return Reply.Fault($"{inst}'s tman did not exit within {Settle.TotalSeconds}s of SIGTERM"); }
                await SettleAsync(expect);
                return Reply.Done();
            }

            case var a when a.StartsWith("ownerExits"):
            {
                if (!_launched.TryGetValue(inst, out var l) || l.Owner == null) return Reply.Fault($"{inst} has no owner process");
                l.Owner.Kill(entireProcessTree: true);
                await l.Owner.WaitForExitAsync();
                await SettleAsync(expect);
                return Reply.Done();
            }

            case "releaseReported":
            {
                var id = await IdOfAsync(inst);
                if (id == null) return Reply.Fault($"no record carries the label sw={inst}");
                var res = await TmanAsync(["release", id, "--cpu-seconds", "60", "--peak-mem", "512m"]);
                if (res.Code != 0) return Refusal(res);
                await SettleAsync(expect);
                return Reply.Done();
            }

            case var a when a.StartsWith("kill") || a.StartsWith("release"):
            {
                var id = await IdOfAsync(inst);
                if (id == null) return Reply.Fault($"no record carries the label sw={inst}");
                var verb = a.StartsWith("kill") ? "kill" : "release";
                var res = await TmanAsync([verb, id]);
                if (res.Code != 0) return Refusal(res);
                await SettleAsync(expect);
                return Reply.Done();
            }
        }
        return Reply.Unsupported($"no binding for {machine}.{action}");
    }

    // ---- the race models (tests/Statewalk/models/race-*.kdl) -----------------------------------

    /// <summary>
    /// The race models' steps: each is one process reaching, or leaving, a pause point tman's models build
    /// compiles in (Seams.cs). Null for a step that is not one of them.
    /// </summary>
    async Task<Reply?> RaceStepAsync(string machine, string action, string inst, List<PredictedChange> expect)
    {
        switch (machine, action)
        {
            // race-outcome: the run's runner, held before it writes the outcome a kill request decided
            case ("Run", "killHeld"):
            {
                if (!_launched.TryGetValue(inst, out var l)) return Reply.Fault($"{inst} was never started");
                var id = await IdOfAsync(inst);
                if (id == null) return Reply.Fault($"no record carries the label sw={inst}");
                Arm("runner.final");
                var res = await TmanAsync(["kill", id]);
                if (res.Code != 0) { Disarm("runner.final"); return Refusal(res); }
                if (await HoldAsync("runner.final", l.Tman) is { } why) return Reply.Fault($"{inst}'s runner never reached runner.final after the kill: {why}");
                await SettleAsync(expect);
                return Reply.Done();
            }
            case ("Run", "runnerWrites"):
            {
                if (!_launched.TryGetValue(inst, out var l) || !Paused("runner.final", l.Tman))
                    return Reply.Unsupported($"{inst}'s runner is not held at runner.final");
                Go("runner.final", l.Tman);
                try { await l.Tman.WaitForExitAsync().WaitAsync(Settle); }
                catch (TimeoutException) { return Reply.Fault($"{inst}'s tman did not exit within {Settle.TotalSeconds}s of its release"); }
                await SettleAsync(expect);
                return Reply.Done();
            }
            case ("Run", "runnerDies"):
            {
                if (!_launched.TryGetValue(inst, out var l) || !Paused("runner.final", l.Tman))
                    return Reply.Unsupported($"{inst}'s runner is not held at runner.final");
                l.Tman.Kill();   // SIGKILL: no outcome is written
                await l.Tman.WaitForExitAsync();
                await SettleAsync(expect);
                return Reply.Done();
            }
            // race-stop-goes-on: the watcher's order (StopOrder.cs), and the run's tman held once the record says that it goes on later
            case ("Stopped", "stop") or ("Stopped", "stopHandoff"):
            {
                if (!_launched.TryGetValue(inst, out var l)) return Reply.Fault($"{inst} was never started");
                var id = await IdOfAsync(inst);
                if (id == null) return Reply.Fault($"no record carries the label sw={inst}");
                Arm("runner.final");
                // the whole order in one step, as tman writes it: it is read by its name
                var order = Path.Combine(_home, "runs", id + ".stop");
                await File.WriteAllTextAsync(order + ".new", "statewalk: memory is short");
                File.Move(order + ".new", order);
                if (await HoldAsync("runner.final", l.Tman) is { } why) { Disarm("runner.final"); return Reply.Fault($"{inst}'s runner never reached runner.final after the order to stop: {why}"); }
                await SettleAsync(expect);
                return Reply.Done();
            }
            case ("Stopped", "rejoin") or ("Stopped", "rejoinWaiting"):
            {
                if (!_launched.TryGetValue(inst, out var l) || !Paused("runner.final", l.Tman)) return Reply.Unsupported($"{inst}'s runner is not held at runner.final");
                Go("runner.final", l.Tman);
                await SettleAsync(expect);
                return Reply.Done();
            }
            case ("Run", "swept"):
                await TmanAsync(["list"]);
                await SettleAsync(expect);
                return Reply.Done();

            // race-start: a run held with its command running and its record not yet saying so
            case ("Run", "startHeld"):
            {
                if (_launched.ContainsKey(inst)) return Reply.Unsupported($"{inst} has been started");
                Arm("runner.started");
                var l = await StartRunAsync(inst, ["--queue", "q", "--name", inst], script: "echo $$ > \"$0.new\"; mv \"$0.new\" \"$0.pid\"; read x < \"$0\"; exit \"$x\"");
                if (await HoldAsync("runner.started", l.Tman) is { } why) return Reply.Fault($"{inst} never reached runner.started: {why}");
                var since = DateTime.UtcNow;
                while (!File.Exists(l.Fifo + ".pid"))
                {
                    if (DateTime.UtcNow - since > Settle) return Reply.Fault($"{inst}'s command has not said its pid after {Settle.TotalSeconds}s");
                    await Task.Delay(20);
                }
                _commands[inst] = int.Parse(await File.ReadAllTextAsync(l.Fifo + ".pid"));
                await SettleAsync(expect);
                return Reply.Done();
            }
            case ("Run", "recorded") or ("Run", "runnerKilled"):
            {
                if (!_launched.TryGetValue(inst, out var l) || !Paused("runner.started", l.Tman)) return Reply.Unsupported($"{inst} is not held at runner.started");
                if (action == "recorded") Go("runner.started", l.Tman);
                else
                {
                    l.Tman.Kill();   // SIGKILL, tman alone: its command is left running
                    await l.Tman.WaitForExitAsync();
                }
                await SettleAsync(expect);
                return Reply.Done();
            }
            case ("Sweep", "sweep"):
            {
                if (_helpers.ContainsKey(inst)) return Reply.Unsupported($"{inst} has been started");
                var p = Start(_tman, ["list"], null);
                _helpers[inst] = p;
                await p.WaitForExitAsync().WaitAsync(Settle);
                await SettleAsync(expect);
                return Reply.Done();
            }

            // a sweep: `tman list`, held just after it read the store
            case ("Sweep", "read"):
                return await StartHeldAsync(inst, "reap.loaded", ["list", "--all", "--json"], expect);
            // a pass: `tman _arbitrate q`, held with its admission decided and not yet written
            case ("Pass", "read"):
                return await StartHeldAsync(inst, "arbiter.admit", ["_arbitrate", "q"], expect);
            // race-hold-end: a transfer, held with the owner lock taken and the hold read
            case ("Transfer", "read"):
            {
                var id = await IdOfAsync("h1");
                if (id == null) return Reply.Fault("no record carries the label sw=h1");
                var to = Start("/bin/sh", ["-c", "exec sleep 3600"], null);
                _helpers[inst + "-to"] = to;
                return await StartHeldAsync(inst, "transfer.loaded", ["hold", "transfer", id, "--to", to.Id.ToString()], expect);
            }
            // race-hold-end: a release, held with the hold found and nothing locked
            case ("Release", "find"):
            {
                var id = await IdOfAsync("h1");
                if (id == null) return Reply.Fault("no record carries the label sw=h1");
                return await StartHeldAsync(inst, "hold.end", ["release", id], expect);
            }
            case ("Release", "waitForTransfer"):
            {
                if (!_helpers.TryGetValue(inst, out var h) || !Paused("hold.end", h)) return Reply.Unsupported($"{inst} is not held at hold.end");
                Go("hold.end", h);
                await SettleAsync(expect);
                return Reply.Done();
            }
            // race-hold-detach: a `hold --wait`, held admitted with its detached record not yet saved
            case ("Hold", "admit"):
            {
                if (_launched.ContainsKey(inst)) return Reply.Unsupported($"{inst} has been started");
                Arm("hold.detach");
                var owner = Start("/bin/sh", ["-c", "exec sleep 3600"], null);
                var log = Path.Combine(_work, $"{inst}.log");
                var tman = Start("/bin/sh", ["-c", "exec \"$@\" </dev/null >\"$SW_LOG\" 2>&1", "sh", _tman,
                    "hold", "--queue", "pg", "--pid", owner.Id.ToString(), "--label", $"sw={inst}", "--wait"], log);
                _launched[inst] = new Launched(tman, "", log, owner);
                if (await HoldAsync("hold.detach", tman) is { } why) return Reply.Fault($"{inst} never reached hold.detach: {why}");
                await SettleAsync(expect);
                return Reply.Done();
            }
            case ("Hold", "detach") or ("Hold", "detachAsked"):
            {
                if (!_launched.TryGetValue(inst, out var l) || !Paused("hold.detach", l.Tman)) return Reply.Unsupported($"{inst} is not held at hold.detach");
                Go("hold.detach", l.Tman);
                await SettleAsync(expect);
                return Reply.Done();
            }
            // race-hold-detach: SIGTERM to that hold, which goes on once its handler has run
            case ("Signal", "stop") or ("Signal", "stopAsked"):
            {
                if (!_launched.TryGetValue("h1", out var l) || !Paused("hold.detach", l.Tman)) return Reply.Unsupported("h1 is not held at hold.detach");
                Arm("hold.stopped");
                var kill = Start("kill", ["-TERM", l.Tman.Id.ToString()], null);
                _helpers[inst] = kill;
                // a hold that SIGTERM ended where it stood is the product's fault, not the driver's: its state is what shows it
                if (await HoldAsync("hold.stopped", l.Tman) is { } why && !l.Tman.HasExited) return Reply.Fault($"h1 never answered SIGTERM: {why}");
                Go("hold.detach", l.Tman);
                try { await l.Tman.WaitForExitAsync().WaitAsync(Settle); }
                catch (TimeoutException) { return Reply.Fault($"h1's tman did not exit within {Settle.TotalSeconds}s of SIGTERM"); }
                await SettleAsync(expect);
                return Reply.Done();
            }
            // race-hold-detach: a release of a hold that still has its tman; its request is down once this returns
            case ("Release", "ask"):
            {
                if (_helpers.ContainsKey(inst)) return Reply.Unsupported($"{inst} has been started");
                var id = await IdOfAsync("h1");
                if (id == null) return Reply.Fault("no record carries the label sw=h1");
                var p = Start(_tman, ["release", id], null);
                _helpers[inst] = p;
                var since = DateTime.UtcNow;
                while (!File.Exists(Path.Combine(_home, "runs", id + ".kill")))
                {
                    if (p.HasExited) return Reply.Fault($"{inst} exited {p.ExitCode} before it asked the hold to end");
                    if (DateTime.UtcNow - since > HoldBudget) return Reply.Fault($"{inst} has not asked the hold to end after {HoldBudget.TotalSeconds:0}s");
                    await Task.Delay(20);
                }
                await SettleAsync(expect);
                return Reply.Done();
            }
            case ("Release", "end") when !_helpers.ContainsKey(inst):
            {
                var id = await IdOfAsync("h1");
                if (id == null) return Reply.Fault("no record carries the label sw=h1");
                var p = Start(_tman, ["release", id], null);
                _helpers[inst] = p;
                try { await p.WaitForExitAsync().WaitAsync(Settle); }
                catch (TimeoutException) { return Reply.Fault($"{inst} did not exit within {Settle.TotalSeconds}s"); }
                await SettleAsync(expect);
                return Reply.Done();
            }
            case ("Sweep", "resume") or ("Pass", "write") or ("Pass", "writeLeft") or ("Transfer", _) or ("Release", _):
            {
                var point = machine switch { "Sweep" => "reap.loaded", "Pass" => "arbiter.admit", "Transfer" => "transfer.loaded", _ => "hold.end" };
                if (!_helpers.TryGetValue(inst, out var h) || !Paused(point, h)) return Reply.Unsupported($"{inst} is not held at {point}");
                Go(point, h);
                try { await h.WaitForExitAsync().WaitAsync(Settle); }
                catch (TimeoutException) { return Reply.Fault($"{inst} did not exit within {Settle.TotalSeconds}s of its release"); }
                await SettleAsync(expect);
                return Reply.Done();
            }

            // race-replace: a named run held with the name taken and no record
            case ("Svc", "claim"):
            {
                if (_launched.ContainsKey(inst)) return Reply.Unsupported($"{inst} has been started");
                Arm("run.named");
                var l = await StartRunAsync(inst, ["--no-queue", "--name", "svc"]);
                if (await HoldAsync("run.named", l.Tman) is { } why) return Reply.Fault($"{inst} never reached run.named: {why}");
                await SettleAsync(expect.Where(e => e.Instance != inst).ToList());
                return Reply.Done();
            }
            case ("Svc", "proceed") or ("Svc", "proceedReplaced"):
            {
                if (!_launched.TryGetValue(inst, out var l) || !Paused("run.named", l.Tman)) return Reply.Unsupported($"{inst} is not held at run.named");
                Go("run.named", l.Tman);
                await SettleAsync(expect);
                return Reply.Done();
            }
            case ("Svc", "replaceEarly"):
            {
                if (_launched.ContainsKey(inst)) return Reply.Unsupported($"{inst} has been started");
                var l = await StartRunAsync(inst, ["--no-queue", "--name", "svc", "--replace"]);
                // it says so before it waits: the holder has no record, so no pid or id follows the name
                var deadline = DateTime.UtcNow + Settle;
                while (DateTime.UtcNow < deadline && !(File.Exists(l.Log) && (await File.ReadAllTextAsync(l.Log)).Contains("replacing run 'svc'")))
                {
                    if (l.Tman.HasExited) return Reply.Fault($"{inst}'s tman --replace exited {l.Tman.ExitCode} before it waited for the name");
                    await Task.Delay(50);
                }
                await SettleAsync(expect.Where(e => e.Instance != inst).ToList());
                return Reply.Done();
            }
        }
        return null;
    }

    /// <summary>Starts a run of the FIFO command with the given flags, without waiting for its record.</summary>
    async Task<Launched> StartRunAsync(string inst, string[] flags, string program = "sh", string script = "read x < \"$0\"; exit \"$x\"")
    {
        var fifo = Path.Combine(_work, $"{inst}.ctl");
        var mk = await RunAsync("mkfifo", [fifo], TimeSpan.FromSeconds(5));
        if (mk.Code != 0) throw new InvalidOperationException($"mkfifo: {mk.Err}");
        var log = Path.Combine(_work, $"{inst}.log");
        List<string> args = ["run", "--max-parallel", "16", "--label", $"sw={inst}", .. flags, "--", program, "-c", script, fifo];
        var tman = Start("/bin/sh", ["-c", "exec \"$@\" </dev/null >\"$SW_LOG\" 2>&1", "sh", _tman, .. args], log);
        var l = new Launched(tman, fifo, log, null);
        _launched[inst] = l;
        return l;
    }

    /// <summary>Starts `tman <paramref name="args"/>` as <paramref name="inst"/> and waits until it is held at <paramref name="point"/>.</summary>
    async Task<Reply> StartHeldAsync(string inst, string point, string[] args, List<PredictedChange> expect)
    {
        if (_helpers.ContainsKey(inst)) return Reply.Unsupported($"{inst} has been started");
        Arm(point);
        var p = Start(_tman, args, null);
        _helpers[inst] = p;
        if (await HoldAsync(point, p) is { } why)
        {
            Disarm(point);
            return Reply.Fault($"{inst} (tman {string.Join(' ', args)}) never reached {point}: {why}");
        }
        await SettleAsync(expect.Where(e => e.Instance != inst).ToList());
        return Reply.Done();
    }

    void Arm(string point) => File.WriteAllText(Path.Combine(_seams, point + ".arm"), "");

    void Disarm(string point)
    {
        try { File.Delete(Path.Combine(_seams, point + ".arm")); } catch (IOException) { }
    }

    bool Paused(string point, Process p) => !p.HasExited && File.Exists(Path.Combine(_seams, $"{point}.{p.Id}.hit"));

    void Go(string point, Process p) => File.WriteAllText(Path.Combine(_seams, $"{point}.{p.Id}.go"), "");

    /// <summary>
    /// Waits until <paramref name="p"/> is held at <paramref name="point"/>: null once it is, else why it never will be.
    /// The arm decides, not a clock. Seams.Pause takes it with one rename to <c>&lt;point&gt;.&lt;pid&gt;.hit</c>, so
    /// while the arm is still there nobody has reached the point yet and <paramref name="p"/> is on its way, however
    /// long a busy machine takes to bring it there; once it is gone, either <paramref name="p"/> holds it or another
    /// process took it, and that is known at once. This waited out the settle time (10s) instead, and so failed
    /// race-outcome on a busy runner: a `tman list` still starting up was reported as one that never reaches
    /// reap.loaded. The one bound left is <see cref="HoldBudget"/>, for a process stuck on its way.
    /// </summary>
    async Task<string?> HoldAsync(string point, Process p)
    {
        var arm = Path.Combine(_seams, point + ".arm");
        var since = DateTime.UtcNow;
        while (true)
        {
            // the arm first: a rename takes it and leaves the hit in one step, so an arm seen here and gone by the
            // check below means the hit is there to see
            var armed = File.Exists(arm);
            if (Paused(point, p)) return null;
            if (p.HasExited) return $"it exited {p.ExitCode} before reaching {point}";
            if (!armed)
            {
                var taker = Directory.EnumerateFiles(_seams, $"{point}.*.hit").Select(Path.GetFileName).FirstOrDefault();
                return taker is null
                    ? $"the arm for {point} is gone and nobody holds it"
                    : $"another process took the arm for {point} first ({taker})";
            }
            if (DateTime.UtcNow - since > HoldBudget)
                return $"it is alive and still on its way to {point} after {HoldBudget.TotalSeconds:0}s, the arm untaken: stuck before the point";
            await Task.Delay(20);
        }
    }

    /// <summary>The race models' machines that stand for a tman command other than a run or a hold: no record is theirs.</summary>
    static bool IsHelper(string machine) => machine is "Sweep" or "Pass" or "Transfer" or "Release" or "Signal";

    /// <summary>What the driver knows of a process it holds, for the instances tman has no record of.</summary>
    string? HelperState(string machine, string inst)
    {
        if (machine is "Sweep" or "Pass" or "Transfer")
        {
            if (!_helpers.TryGetValue(inst, out var h)) return "Absent";
            return h.HasExited ? "Done" : "Holding";
        }
        if (machine == "Signal") return _helpers.ContainsKey(inst) ? "Handled" : "Absent";
        if (machine == "Release")
        {
            if (!_helpers.TryGetValue(inst, out var h)) return "Absent";
            return h.HasExited ? "Done" : Paused("hold.end", h) ? "Found" : "Waiting";
        }
        if (machine == "Svc" && _launched.TryGetValue(inst, out var l))
        {
            if (Paused("run.named", l.Tman)) return "Claimed";
            return l.Tman.HasExited ? (l.Tman.ExitCode == 130 ? "GaveUp" : $"Other(exit {l.Tman.ExitCode}, no record)") : "Replacing";
        }
        return null;
    }

    /// <summary>
    /// tman's CLI answers with an exit code and a sentence, never a code, so the refusal codes the models
    /// name are read from the sentence. Anything else is passed on as exit-&lt;n&gt;, which no model names, so it
    /// shows as a wrong refusal with tman's own words.
    /// </summary>
    static Reply Refusal(Result res)
    {
        var text = (res.Err + res.Out).Trim();
        var code = text switch
        {
            _ when text.Contains("already active") => "name-taken",
            _ when text.Contains("no live hold") || text.Contains("no matching live runs") => "not-live",
            _ when text.Contains("is a run, not a hold") => "not-a-hold",
            _ when text.Contains("no waiting run matches") => "not-waiting",
            _ when text.Contains("is still waiting, so nothing ran behind it") => "still-waiting",
            _ => $"exit-{res.Code}",
        };
        return Reply.Refused(code, text);
    }

    async Task<Reply> LaunchAsync(string machine, string action, string inst, List<PredictedChange> expect)
    {
        if (_launched.ContainsKey(inst))
            return Reply.Unsupported($"{inst} is one run and has been started; another start is another run");
        var fifo = Path.Combine(_work, $"{inst}.ctl");
        var mk = await RunAsync("mkfifo", [fifo], TimeSpan.FromSeconds(5));
        if (mk.Code != 0) return Reply.Fault($"mkfifo: {mk.Err}");
        var log = Path.Combine(_work, $"{inst}.log");

        Process? owner = null;
        List<string> args;
        if (machine == "Hold")
        {
            owner = Start("/bin/sh", ["-c", "exec sleep 3600"], null);
            args = ["hold", "--queue", "pg", "--pid", owner.Id.ToString(), "--label", $"sw={inst}", "--wait"];
        }
        else
        {
            args = ["run", "--max-parallel", "16", "--label", $"sw={inst}"];
            args.AddRange((machine, action) switch
            {
                ("Run", "startTimed") => ["--no-queue", "--name", inst, "--max-time", "4s"],
                ("Run", "startQuiet") => ["--no-queue", "--name", inst, "--stall", "4s"],
                ("Run" or "Stopped" or "Early" or "Later", _) => ["--queue", "q", "--name", inst],
                ("Joint", _) => ["--queue", "q", "--cores", "1", "--mem", "256m", "--also-queue", "pg", "--name", inst],
                ("Plain", _) => ["--queue", "q", "--cores", "1", "--mem", "256m", "--name", inst],
                ("Svc", "replace") => ["--no-queue", "--name", "svc", "--replace"],
                ("Svc", _) => ["--no-queue", "--name", "svc"],
                _ => throw new InvalidOperationException($"no launch binding for {machine}.{action}"),
            });
            args.AddRange(["--", "sh", "-c", "read x < \"$0\"; exit \"$x\"", fifo]);
        }
        // The runner's stdin is /dev/null and its output a file: a run whose output is a pipe nobody reads
        // leaves the line (README "A waiter whose caller is gone"), and the protocol is on our own stdout.
        var tman = Start("/bin/sh", ["-c", "exec \"$@\" </dev/null >\"$SW_LOG\" 2>&1", "sh", _tman, .. args], log);
        _launched[inst] = new Launched(tman, fifo, log, owner);

        var want = expect.FirstOrDefault(e => e.Instance == inst)?.To;
        var deadline = DateTime.UtcNow + Settle;
        string? last = null;
        while (DateTime.UtcNow < deadline)
        {
            // Asked before the record is read: a hold's tman books and exits, and one that did both after the look at the records would pass for refused.
            var exited = tman.HasExited;
            var rec = await RecordAsync(inst);
            if (exited && (machine != "Hold" || rec == null))
            {
                if (rec == null)
                {
                    // Refused: nothing was started, so the instance may still be started later.
                    _launched.Remove(inst);
                    owner?.Kill(entireProcessTree: true);
                    File.Delete(fifo);
                    var text = File.Exists(log) ? await File.ReadAllTextAsync(log) : "";
                    File.Delete(log);
                    return Refusal(new Result(tman.ExitCode, "", text));
                }
                break;
            }
            if (rec != null)
            {
                var seen = StateOf(machine, rec);
                if (want != null ? seen == ObservedAs(want) : seen == last && seen is "Running" or "Queued" or "Waiting" or "Held") break;
                last = seen;
            }
            await Task.Delay(100);
        }
        await SettleAsync(expect.Where(e => e.Instance != inst).ToList());
        return Reply.Done();
    }

    /// <summary>Waits until every instance the model expects the step to change shows its new state, or the deadline passes; observe then reports what is there.</summary>
    async Task SettleAsync(List<PredictedChange> expect, TimeSpan? within = null)
    {
        var deadline = DateTime.UtcNow + (within ?? Settle);
        while (expect.Count > 0 && DateTime.UtcNow < deadline)
        {
            _listCache = null;
            var all = true;
            foreach (var e in expect)
            {
                var rec = IsHelper(e.Machine) ? null : await RecordAsync(e.Instance);
                var seen = rec == null ? HelperState(e.Machine, e.Instance) ?? "Absent" : Seen(e.Machine, e.Instance, rec);
                if (seen != ObservedAs(e.To)) { all = false; break; }
            }
            if (all) return;
            await Task.Delay(100);
        }
        _listCache = null;
    }

    /// <summary>The deadline model's two running states are shown alike (observe-as Running).</summary>
    static string ObservedAs(string state) => state is "Timed" or "Quiet" ? "Running" : state;

    // ---- observe -----------------------------------------------------------------------------

    public async Task<Reply> ObserveAsync(string machine, string inst)
    {
        if (await ObserveFewCoresAsync(machine, inst) is { } few) return few;
        if (await ObserveCoreTargetAsync(machine, inst) is { } aimed) return aimed;
        if (await ObserveYieldingAsync(machine, inst) is { } yielded) return yielded;
        if (await ObserveAdmissionAsync(machine, inst) is { } admission) return admission;
        if (await ObserveNestedSlotAsync(machine) is { } nested) return nested;
        if (machine == "Queue")
        {
            var res = await TmanAsync(["queue", inst, "--json"]);
            if (res.Code != 0) return Reply.Fault($"tman queue {inst}: {res.Err.Trim()}");
            var q = JsonNode.Parse(res.Out)!["queues"]![0]!;
            var bySlots = q["budget"]?["slots"] != null;
            var booked = q["booked"]![bySlots ? "slots" : "cores"]!.GetValue<double>();
            return Reply.Ok("Declared", new() { ["booked"] = (int)Math.Round(booked) });
        }
        if (IsHelper(machine)) return Reply.Ok(HelperState(machine, inst));
        var rec = await RecordAsync(inst, cached: true);
        if (rec == null) return Reply.Ok(HelperState(machine, inst) ?? "Absent");
        var fields = new Dictionary<string, JsonNode?>();
        if (rec["tmanExit"] is { } exit) fields["exit"] = exit.GetValue<int>();
        fields["reported"] = rec["usageReported"]?.GetValue<bool>() == true ? 1 : 0;
        return Reply.Ok(Seen(machine, inst, rec), fields);
    }

    /// <summary><see cref="StateOf"/>, and for a run whose command the driver knows (race-start), whether that still runs.</summary>
    string Seen(string machine, string inst, JsonNode rec)
    {
        var state = StateOf(machine, rec);
        if (!_commands.TryGetValue(inst, out var pid) || !Runs(pid)) return state;
        return state switch { "Queued" => "Starting", "Running" => state, _ => "Unowned" };
    }

    /// <summary>True while <paramref name="pid"/> runs; one that has ended and waits to be reaped does not.</summary>
    static bool Runs(int pid)
    {
        try
        {
            var stat = File.ReadAllText($"/proc/{pid}/stat");
            return stat[stat.LastIndexOf(')') + 2] is not ('Z' or 'X');
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    static string StateOf(string machine, JsonNode rec)
    {
        var state = rec["state"]?.GetValue<string>();
        var end = rec["endReason"]?.GetValue<string>();
        var killReason = rec["killReason"]?.GetValue<string>() ?? "";
        // race-hold-end: a hold `tman hold transfer` handed on says whom it came from, its ended record too
        var moved = rec["owner"]?["transferredFrom"] is not null;
        if (machine == "Hold")
            return (state, end) switch
            {
                ("running", _) when moved => "Moved",
                (_, "released") when moved => "MovedReleased",
                // race-hold-detach: admitted, its own tman yet to detach
                ("queued", _) when rec["admittedAt"] is not null => "Admitted",
                ("queued", _) => "Waiting",
                ("running", _) => "Held",
                (_, "released") => "Released",
                (_, "killed") when killReason == "terminated" => "Stopped",
                (_, "killed") => "Killed",
                (_, "cancelled") => "Cancelled",
                (_, "exit") when killReason.StartsWith("owner pid") => "OwnerGone",
                _ => $"Other({state}/{end}/{killReason})",
            };
        // race-stop-goes-on: a run stopped to give its room back; it is in no queue until it joins one again
        if (machine == "Stopped" && rec["stops"]?.GetValue<int>() is > 0 && state is ("queued" or "running"))
            return state == "running" ? "Again" : rec["queue"] is null ? "Aside" : "Back";
        // a run its caller stopped with SIGTERM ends its own record and says so (run.kdl's Stopped); the
        // sweep's "runner died while queued" for a tman that died of the signal is not it
        if (end is "killed" or "cancelled" && killReason is "terminated" or "cancelled while queued: terminated") return "Stopped";
        // a kill on request exits 75 (Runner.ExitStoppedByTman); one read back as 130 is the race models' Lost
        if (end is "killed" or "cancelled" && rec["tmanExit"]?.GetValue<int>() == 130) return "Lost";
        return (state, end) switch
        {
            ("queued", _) => "Queued",
            ("running", _) => "Running",
            (_, "exit") => rec["exitCode"]?.GetValue<int>() == 0 ? "Succeeded" : "Failed",
            (_, "killed") => "Killed",
            (_, "cancelled") => "Cancelled",
            (_, "max-time") => "TimedOut",
            (_, "stall") => "Stalled",
            (_, "reaped") => "Reaped",
            _ => $"Other({state}/{end}/{killReason})",
        };
    }

    async Task<string?> IdOfAsync(string inst) => (await RecordAsync(inst))?["id"]?.GetValue<string>();

    async Task<JsonNode?> RecordAsync(string inst, bool cached = false)
    {
        var runs = cached && _listCache != null ? _listCache : await ListAsync();
        if (cached) _listCache = runs;
        return runs
            .Where(r => r?["labels"]?["sw"]?.GetValue<string>() == inst)
            .OrderBy(r => r!["queuedAt"]?.GetValue<string>() ?? r["startedAt"]?.GetValue<string>() ?? "", StringComparer.Ordinal)
            .LastOrDefault();
    }

    async Task<JsonArray> ListAsync()
    {
        var res = await TmanAsync(["list", "--all", "--json"]);
        if (res.Code != 0) throw new InvalidOperationException($"tman list: exit {res.Code}: {res.Err.Trim()}");
        return JsonNode.Parse(res.Out)!["runs"]!.AsArray();
    }

    // ---- processes ---------------------------------------------------------------------------

    sealed record Result(int Code, string Out, string Err);

    Task<Result> TmanAsync(IEnumerable<string> args) => RunAsync(_tman, args, TimeSpan.FromSeconds(30));

    Process Start(string file, IEnumerable<string> args, string? log)
    {
        var psi = new ProcessStartInfo(file)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = _work,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        Isolate(psi.Environment);
        if (log != null) psi.Environment["SW_LOG"] = log;
        psi.Environment["SW_TMAN"] = _tman;
        if (_seams.Length > 0) psi.Environment["TMAN_SEAMS_DIR"] = _seams;
        var p = Process.Start(psi)!;
        p.StandardInput.Close();
        _ = p.StandardOutput.ReadToEndAsync();
        _ = p.StandardError.ReadToEndAsync();
        return p;
    }

    async Task<Result> RunAsync(string file, IEnumerable<string> args, TimeSpan timeout)
    {
        var psi = new ProcessStartInfo(file)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = _work.Length > 0 ? _work : _root,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        Isolate(psi.Environment);
        if (_seams.Length > 0) psi.Environment["TMAN_SEAMS_DIR"] = _seams;
        using var p = Process.Start(psi)!;
        p.StandardInput.Close();
        var so = p.StandardOutput.ReadToEndAsync();
        var se = p.StandardError.ReadToEndAsync();
        try { await p.WaitForExitAsync().WaitAsync(timeout); }
        catch (TimeoutException)
        {
            p.Kill(entireProcessTree: true);
            return new Result(-1, "", $"{Path.GetFileName(file)} {string.Join(' ', args)} timed out after {timeout.TotalSeconds}s");
        }
        return new Result(p.ExitCode, await so, await se);
    }

    /// <summary>The store under test, never the machine's: a TMAN_HOME of this reset's own, no outside load, no inherited run scope.</summary>
    void Isolate(IDictionary<string, string?> env)
    {
        env["TMAN_HOME"] = _home.Length > 0 ? _home : Path.Combine(_root, "unset-home");
        env["TMAN_HOST_LOAD"] = "off";
        foreach (var k in new[] { "TMAN_RUN_ID", "TMAN_LABELS", "CLAUDE_CODE_SESSION_ID" }) env.Remove(k);
    }
}
