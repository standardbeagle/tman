using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Tman.Statewalk;

/// <summary>
/// The admission model's bindings (tests/Statewalk/models/admission.kdl, fixture "admission-replay"): measured admission,
/// `tman start-now`, `tman prio` and the guard, on numbers replayed from a real host (tests/Statewalk/replay/admission.json,
/// SW_REPLAY_HOST, default build3). The driver stands in for three things a CLI client cannot otherwise set:
///   what the host has in use       host.usage in the seams directory (Seams.ReplayHostUsage, seamed build only)
///   what the pressure watcher judged  pressure.json in the store (no watcher runs: TMAN_HOST_LOAD=off gives it nothing to sample)
///   what the work's history says   history/*.jsonl in the store, as tman files it (History.FileOf), so tman predicts from it
/// and drives the rest through the CLI: `tman run --queue q`, `tman start-now`, `tman prio`, `tman hold --running`, and
/// `tman _arbitrate q` for every pass (the waiters' own passes are switched off, seam "arbiter.request").
/// </summary>
sealed partial class TmanDriver
{
    const string AdmissionFixture = "admission-replay";
    static readonly string[] AdmissionMachines = ["Mode", "Guard", "Room", "Line", "Waiter", "Working", "Arbiter"];

    JsonNode? _replay;
    string _mode = "Off", _guard = "Calm", _room = "Busy";
    bool _promoted;
    DateTime _stepUtc, _sinceUtc;
    JsonNode? _queueCache;

    bool Admitting => _replay != null;

    /// <summary>The replayed host's numbers: SW_ADMISSION_REPLAY, else tests/Statewalk/replay/admission.json above the driver or the working directory.</summary>
    static JsonNode LoadReplay()
    {
        var path = Environment.GetEnvironmentVariable("SW_ADMISSION_REPLAY") is { Length: > 0 } p ? p : null;
        foreach (var start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
            for (var d = new DirectoryInfo(start); path == null && d != null; d = d.Parent)
                if (File.Exists(Path.Combine(d.FullName, "tests/Statewalk/replay/admission.json")))
                    path = Path.Combine(d.FullName, "tests/Statewalk/replay/admission.json");
        if (path == null) throw new InvalidOperationException("no tests/Statewalk/replay/admission.json (set SW_ADMISSION_REPLAY)");
        var host = Environment.GetEnvironmentVariable("SW_REPLAY_HOST") is { Length: > 0 } h ? h : "build3";
        var entry = JsonNode.Parse(File.ReadAllText(path))!["hosts"]?[host]
            ?? throw new InvalidOperationException($"{path} has no host '{host}'");
        if (entry["rooms"] is null) throw new InvalidOperationException($"{host}'s recorded moments give no rooms: {entry["why"]}");
        return entry;
    }

    static string Mb(JsonNode n) => n.GetValue<long>().ToString(CultureInfo.InvariantCulture);
    static string Num(double v) => v.ToString(CultureInfo.InvariantCulture);
    long WaiterBooked => _replay!["waiter"]!["bookedMemMb"]!.GetValue<long>();

    // ---- reset -------------------------------------------------------------------------------

    async Task<Reply> ResetAdmissionAsync()
    {
        _replay = LoadReplay();
        (_mode, _guard, _room, _promoted) = ("Off", "Calm", "Busy", false);
        var budget = _replay["budget"]!;
        // the machine config says observe and a margin that would break every room: the tuning file must win over both
        await File.WriteAllTextAsync(Path.Combine(_home, "tman.kdl"),
            $"queue \"q\" {{ cores {Num(budget["cores"]!.GetValue<double>())}; mem \"{Mb(budget["memMb"]!)}m\"; }}\n" +
            "scheduler { measured \"observe\"; measured-margin 0.3; pressure \"on\"; floor \"on\" }\n");
        await WriteTuningAsync();
        await WriteRoomAsync();
        await WritePressureAsync();
        await SeedHistoryAsync("holder", _replay["holder"]!["history"]!.AsArray());
        await SeedHistoryAsync("waiter", _replay["waiter"]!["history"]!.AsArray());

        // the holder: the work admitted at the replayed moments, booking what kept the waiters out by bookings
        var holder = _replay["holder"]!;
        var l = await StartRunAsync("holder", ["--queue", "q", "--cores", "1", "--mem", Mb(holder["bookedMemMb"]!) + "m", .. WorkLabels("holder"), "--name", "holder"]);
        var deadline = DateTime.UtcNow + Settle;
        while (DateTime.UtcNow < deadline && (await RecordAsync("holder"))?["state"]?.GetValue<string>() != "running")
        {
            if (l.Tman.HasExited) return Reply.Fault($"the holder's tman exited {l.Tman.ExitCode}: {await LogOf(l)}");
            await Task.Delay(100);
        }
        var admitted = (await QueueAsync())["admitted"]!.AsArray().FirstOrDefault(a => a?["labels"]?["sw"]?.GetValue<string>() == "holder");
        if (admitted == null) return Reply.Fault($"the holder was not admitted: {await LogOf(l)}");
        var predicted = admitted["predicted"]?["memMb"]?.GetValue<long>();
        if (predicted != holder["predictedMemMb"]!.GetValue<long>())
            return Reply.Fault($"tman predicted the holder at {predicted?.ToString() ?? "nothing"} MB, the replay {holder["predictedMemMb"]} MB: " +
                               "the seeded history was not read (has History's file layout changed?)");
        return Reply.Ok();
    }

    static string[] WorkLabels(string work) => ["--label", "repo=sw", "--label", $"size.family={work}", "--label", $"size.shape={work}"];

    async Task<string> LogOf(Launched l) => File.Exists(l.Log) ? (await File.ReadAllTextAsync(l.Log)).Trim() : "";

    /// <summary>
    /// The work's history as tman files it: History.KeyFor (repo|family|shape|&lt;cpus&gt;c) in History.FileOf's file. Peaks and
    /// cores are the replayed host's; the order is kept, since a prediction reads the latest run's peak too.
    /// </summary>
    async Task SeedHistoryAsync(string work, JsonArray entries)
    {
        var cpus = File.ReadLines("/proc/stat").Count(line => line.Length > 3 && line.StartsWith("cpu", StringComparison.Ordinal) && char.IsDigit(line[3]));
        var hostClass = $"{cpus}c";
        var key = $"sw|{work}|{work}|{hostClass}";
        static string Hash(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s)))[..16].ToLowerInvariant();
        var dir = Path.Combine(_home, "history");
        Directory.CreateDirectory(dir);
        var at = DateTime.UtcNow.AddDays(-1);
        var lines = entries.Select((e, i) => new JsonObject
        {
            ["key"] = key,
            ["endedUtc"] = at.AddMinutes(i).ToString("o", CultureInfo.InvariantCulture),
            ["peakMemMb"] = e!["peakMemMb"]!.GetValue<long>(),
            ["meanCores"] = e["meanCores"]!.GetValue<double>(),
            ["peakCores"] = e["peakCores"]!.GetValue<double>(),
            ["cpuSeconds"] = e["cpuSeconds"]!.GetValue<double>(),
            ["wallSeconds"] = e["wallSeconds"]!.GetValue<double>(),
            ["held"] = false,
            ["docs"] = false,
            ["exitCode"] = 0,
        }.ToJsonString());
        await File.WriteAllLinesAsync(Path.Combine(dir, $"{Hash("sw|" + hostClass)}-{Hash($"sw|{work}|{hostClass}")}-{Hash(key)}.jsonl"), lines);
    }

    Task WriteTuningAsync() => File.WriteAllTextAsync(Path.Combine(_home, "tuning.json"),
        new JsonObject { ["measured"] = _mode.ToLowerInvariant(), ["measuredMargin"] = _replay!["margin"]!.GetValue<double>() }.ToJsonString());

    Task WriteRoomAsync()
    {
        var room = _replay!["rooms"]![_room]!;
        return File.WriteAllTextAsync(Path.Combine(_seams, "host.usage"),
            $"{Num(room["busyCores"]!.GetValue<double>())} {Mb(room["inUseMb"]!)}");
    }

    /// <summary>
    /// pressure.json as the watcher writes it (PressureState), for the guard's state, with the replayed host's own judgement's
    /// figures. Written fresh before every step that makes a pass, since a judgement older than 30 s closes nothing, except
    /// Unwatched, which is that.
    /// </summary>
    Task WritePressureAsync()
    {
        var now = DateTime.UtcNow;
        var judgements = _replay!["guard"]!;
        var j = _guard switch { "Short" or "Noticed" => judgements["short"], "Full" => judgements["full"], "Reopening" or "Used" => judgements["reopening"], _ => null };
        JsonObject Gate(string state, bool enforced, string? why, int allow = 0) => new()
        {
            ["state"] = state, ["enforced"] = enforced, ["why"] = why, ["mayTry"] = false, ["allow"] = allow,
            ["sinceUtc"] = state == "Open" ? null : Time(_sinceUtc), ["stepUtc"] = state == "Open" ? null : Time(_stepUtc),
        };
        static JsonNode? Time(DateTime t) => t.ToString("o", CultureInfo.InvariantCulture);
        var why = j?["why"]?.GetValue<string>();
        var s = new JsonObject
        {
            ["atUtc"] = Time(_guard == "Unwatched" ? now.AddMinutes(-5) : now),
            ["memory"] = _guard is "Short" or "Noticed",
            ["cpu"] = false,
            ["pressure"] = _guard switch
            {
                "Short" => Gate("Closed", true, why),
                "Noticed" => Gate("Closed", false, why),
                "Reopening" or "Used" => Gate("Reopening", true, why, allow: 1),
                _ => Gate("Open", true, null),
            },
            ["floor"] = _guard == "Full" ? Gate("Closed", true, why) : Gate("Open", true, null),
            ["expectedMb"] = j?["expectedMb"]?.DeepClone(),
            ["limitMb"] = j?["limitMb"]?.DeepClone(),
            ["bookedMb"] = j?["bookedMb"]?.DeepClone(),
            ["holds"] = new JsonArray(),
        };
        if (j?["reading"] is JsonObject r)
            s["reading"] = new JsonObject
            {
                ["memStallPct"] = r["memStallPct"]?.DeepClone(), ["reclaimedPerSec"] = 0, ["pageReadsPerSec"] = null,
                ["queuePerCpu"] = r["queuePerCpu"]?.DeepClone(), ["switchesPerBusyCpuSecond"] = r["switchesPerBusyCpuSecond"]?.DeepClone(), ["busyCpus"] = 0,
            };
        var path = Path.Combine(_home, "pressure.json");
        File.WriteAllText(path + ".tmp", s.ToJsonString());
        File.Move(path + ".tmp", path, overwrite: true);
        return Task.CompletedTask;
    }

    // ---- perform -----------------------------------------------------------------------------

    async Task<Reply?> AdmissionStepAsync(string machine, string action, string inst, List<PredictedChange> expect)
    {
        if (!Admitting || !AdmissionMachines.Contains(machine)) return null;
        _queueCache = null;
        switch (machine, action)
        {
            case ("Mode", _):
                _mode = action switch { "observe" => "Observe", "on" => "On", _ => "Off" };
                await WriteTuningAsync();
                return Reply.Done();

            case ("Guard", _):
                var now = DateTime.UtcNow;
                (_guard, _sinceUtc, _stepUtc) = action switch
                {
                    "trouble" => ("Short", now, now),
                    "fill" => ("Full", now, now),
                    "notice" => ("Noticed", now, now),
                    "lose" => ("Unwatched", _sinceUtc, _stepUtc),
                    // a reopening step's admissions are counted from its start (Gate.Admits)
                    "reopen" => ("Reopening", _sinceUtc, now),
                    _ => ("Calm", default, default),
                };
                await WritePressureAsync();
                return Reply.Done();

            case ("Room", _):
                _room = (action, _room) switch
                {
                    ("quieter", "Busy") => "One", ("quieter", _) => "Two",
                    ("busier", "Two") => "One", _ => "Busy",
                };
                await WriteRoomAsync();
                return Reply.Done();

            case ("Line", "prio"):
            {
                var res = await TmanAsync(["prio", "--label", "sw=w2", "3"]);
                if (res.Code != 0) return Refusal(res);
                _promoted = true;
                return Reply.Done();
            }

            case ("Waiter", "arrive"):
            {
                await WritePressureAsync();
                var l = await StartRunAsync(inst, ["--queue", "q", "--cores", "1", "--mem", WaiterBooked + "m", .. WorkLabels("waiter"), "--name", inst]);
                var deadline = DateTime.UtcNow + Settle;
                while (DateTime.UtcNow < deadline)
                {
                    // its own joining pass is over once it says it queued (said after that pass, never before), or it started
                    if ((await LogOf(l)).Contains("tman: queued for 'q'")) break;
                    if ((await RecordAsync(inst))?["state"]?.GetValue<string>() == "running") break;
                    if (l.Tman.HasExited) return Reply.Fault($"{inst}'s tman exited {l.Tman.ExitCode}: {await LogOf(l)}");
                    await Task.Delay(100);
                }
                var w = WaiterEntry(await QueueAsync(fresh: true), inst);
                var predicted = w?["predicted"]?["memMb"]?.GetValue<long>();
                if (w != null && predicted != _replay!["waiter"]!["predictedMemMb"]!.GetValue<long>())
                    return Reply.Fault($"tman predicted {inst} at {predicted?.ToString() ?? "nothing"} MB, the replay {_replay["waiter"]!["predictedMemMb"]} MB");
                await SettleAdmissionAsync(expect);
                return Reply.Done();
            }

            case ("Waiter", "startNow"):
            {
                var res = await TmanAsync(["start-now", "--label", $"sw={inst}", "--reason", "statewalk"]);
                if (res.Code != 0) return Refusal(res);
                await SettleAdmissionAsync(expect);
                return Reply.Done();
            }

            case ("Waiter", "exit"):
            {
                if (!_launched.TryGetValue(inst, out var l)) return Reply.Fault($"{inst} was never started");
                var w = await RunAsync("/bin/sh", ["-c", "printf '0\\n' > \"$1\"", "sh", l.Fifo], TimeSpan.FromSeconds(5));
                if (w.Code != 0) return Reply.Fault($"{inst}'s command is not reading its exit code (is it running?)");
                try { await l.Tman.WaitForExitAsync().WaitAsync(Settle); }
                catch (TimeoutException) { return Reply.Fault($"{inst}'s tman did not exit within {Settle.TotalSeconds}s of its command"); }
                return Reply.Done();
            }

            case ("Working", "hold"):
            {
                await WritePressureAsync();
                var hold = _replay!["hold"]!;
                var owner = Start("/bin/sh", ["-c", "exec sleep 3600"], null);
                var log = Path.Combine(_work, $"{inst}.log");
                var tman = Start("/bin/sh", ["-c", "exec \"$@\" </dev/null >\"$SW_LOG\" 2>&1", "sh", _tman, "hold", "--running", "--queue", "q",
                    "--cores", Num(hold["cores"]!.GetValue<double>()), "--mem", Mb(hold["memMb"]!) + "m", "--pid", owner.Id.ToString(CultureInfo.InvariantCulture),
                    "--label", $"sw={inst}", "--wait"], log);
                _launched[inst] = new Launched(tman, Path.Combine(_work, $"{inst}.none"), log, owner);
                try { await tman.WaitForExitAsync().WaitAsync(Settle); }
                catch (TimeoutException) { return Reply.Fault($"tman hold --running did not return within {Settle.TotalSeconds}s"); }
                if (tman.ExitCode != 0) return Refusal(new Result(tman.ExitCode, "", File.Exists(log) ? await File.ReadAllTextAsync(log) : ""));
                return Reply.Done();
            }

            case ("Arbiter", _):
            {
                await WritePressureAsync();
                var res = await TmanAsync(["_arbitrate", "q"]);
                if (res.Code != 0) return Reply.Fault($"tman _arbitrate q exited {res.Code}: {(res.Err + res.Out).Trim()}");
                await SettleAdmissionAsync(expect);
                return Reply.Done();
            }
        }
        return Reply.Unsupported($"no binding for {machine}.{action}");
    }

    /// <summary>Waits until every waiter the model expects the step to change shows its new state, or the settle time passes.</summary>
    async Task SettleAdmissionAsync(List<PredictedChange> expect)
    {
        var waiters = expect.Where(e => e.Machine == "Waiter").ToList();
        var deadline = DateTime.UtcNow + Settle;
        while (waiters.Count > 0 && DateTime.UtcNow < deadline)
        {
            _listCache = null;
            var q = await QueueAsync(fresh: true);
            var all = true;
            foreach (var e in waiters)
                if (WaiterState(await RecordAsync(e.Instance), q, e.Instance) != e.To) { all = false; break; }
            if (all) break;
            await Task.Delay(100);
        }
        _listCache = null;
        _queueCache = null;
    }

    // ---- observe -----------------------------------------------------------------------------

    async Task<JsonNode> QueueAsync(bool fresh = false)
    {
        if (!fresh && _queueCache != null) return _queueCache;
        var res = await TmanAsync(["queue", "q", "--json"]);
        if (res.Code != 0) throw new InvalidOperationException($"tman queue q: exit {res.Code}: {res.Err.Trim()}");
        var doc = JsonNode.Parse(res.Out)!;
        _queueCache = doc["queues"]![0]!;
        _queueCache["$host"] = doc["host"]!.DeepClone();
        return _queueCache;
    }

    static JsonNode? WaiterEntry(JsonNode q, string inst) =>
        q["waiting"]!.AsArray().FirstOrDefault(w => w?["labels"]?["sw"]?.GetValue<string>() == inst);

    static string WaiterState(JsonNode? rec, JsonNode q, string inst)
    {
        if (rec == null) return "Absent";
        var state = rec["state"]?.GetValue<string>();
        // admitted by the pass and not yet started by its own process: what the pass wrote is what is judged
        if (state == "running" || (state == "queued" && rec["admittedAt"] is { } at && at.GetValueKind() == JsonValueKind.String)) return "Running";
        if (state == "queued")
        {
            var w = WaiterEntry(q, inst);
            if (w == null) return "Other(queued, not in q's line)";
            var noted = w["measuredSince"] is { } m && m.GetValueKind() == JsonValueKind.String;
            var asked = w["startNowAt"] is { } s && s.GetValueKind() == JsonValueKind.String;
            return (asked, noted) switch { (true, true) => "AskedNoted", (true, false) => "Asked", (false, true) => "Noted", _ => "Waiting" };
        }
        if (rec["endReason"]?.GetValue<string>() == "exit" && rec["exitCode"]?.GetValue<int>() == 0) return "Done";
        return $"Other({state}/{rec["endReason"]})";
    }

    async Task<Reply?> ObserveAdmissionAsync(string machine, string inst)
    {
        if (!Admitting || !AdmissionMachines.Contains(machine)) return null;
        var q = await QueueAsync();
        switch (machine)
        {
            case "Mode":
            {
                if (q["measured"] is not JsonObject m) return Reply.Ok("Other(no measured block in tman queue --json)");
                var margin = m["margin"]!.GetValue<double>();
                if (Math.Abs(margin - _replay!["margin"]!.GetValue<double>()) > 1e-9) return Reply.Ok($"Other(margin {Num(margin)}: the tuning file's was not used)");
                return Reply.Ok(m["mode"]!.GetValue<string>() switch { "off" => "Off", "observe" => "Observe", "on" => "On", var x => $"Other({x})" });
            }
            case "Guard":
            {
                if (q["$host"]!["pressure"] is not JsonObject p) return Reply.Ok("Unwatched");
                string Gate(string name) => $"{p[name]!["state"]!.GetValue<string>()}/{(p[name]!["enforced"]!.GetValue<bool>() ? "enforced" : "observed")}";
                return Reply.Ok((Gate("pressureGate"), Gate("floorGate")) switch
                {
                    ("open/enforced", "open/enforced") => "Calm",
                    ("closed/enforced", "open/enforced") => "Short",
                    ("open/enforced", "closed/enforced") => "Full",
                    ("closed/observed", "open/enforced") => "Noticed",
                    ("reopening/enforced", "open/enforced") => "Reopening",
                    var (a, b) => $"Other(pressure {a}, floor {b})",
                });
            }
            case "Room":
            {
                if (q["measured"] is not JsonObject m) return Reply.Ok("Other(no measured block in tman queue --json)");
                var inUse = m["inUseMb"]!.GetValue<long>();
                var room = _replay!["rooms"]!.AsObject().FirstOrDefault(r => r.Value!["inUseMb"]!.GetValue<long>() == inUse).Key;
                if (room != _room) return Reply.Ok(room ?? $"Other(in use {inUse} MB)");
                // the replay holds only while the charges it was derived with hold: the holder's and the waiters' predictions
                var expected = _replay["holder"]!["predictedMemMb"]!.GetValue<long>();
                foreach (var a in q["admitted"]!.AsArray())
                {
                    var sw = a!["labels"]?["sw"]?.GetValue<string>();
                    var toCome = a["toComeMb"]!.GetValue<long>();
                    var want = sw switch
                    {
                        "holder" => expected,
                        "w1" or "w2" => _replay["waiter"]!["predictedMemMb"]!.GetValue<long>(),
                        "hr" => _replay["hold"]!["memMb"]!.GetValue<long>(),
                        _ => toCome,
                    };
                    if (Math.Abs(toCome - want) > 64)
                        return Reply.Fault($"{sw}'s charge is {toCome} MB, the replay assumed {want} MB: a room's band no longer holds " +
                                           "(a run aged past its predicted duration, or Measured.ToComeMb changed)");
                }
                return Reply.Ok(_room);
            }
            case "Line":
            {
                var w1 = WaiterEntry(q, "w1");
                var w2 = WaiterEntry(q, "w2");
                if (w1 != null && w2 != null)
                    return Reply.Ok(w2["position"]!.GetValue<int>() < w1["position"]!.GetValue<int>() ? "W2First" : "W1First");
                if (w2 != null) return Reply.Ok(w2["priority"]!.GetValue<int>() > 0 ? "W2First" : "W1First");
                return Reply.Ok(_promoted ? "W2First" : "W1First");
            }
            case "Waiter":
                return Reply.Ok(WaiterState(await RecordAsync(inst, cached: true), q, inst));
            case "Working":
            {
                var rec = await RecordAsync(inst, cached: true);
                if (rec == null) return Reply.Ok("Absent");
                return Reply.Ok(rec["state"]?.GetValue<string>() == "running" && rec["hold"]?.GetValue<bool>() != false ? "Held"
                    : $"Other({rec["state"]}/{rec["endReason"]})");
            }
            case "Arbiter":
                return Reply.Ok("Ready");
        }
        return null;
    }
}
