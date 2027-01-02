using System.Globalization;
using System.Text.Json.Nodes;

namespace Tman.Statewalk;

/// <summary>
/// The bindings of core-target.kdl (README "The core target"): what a start makes of the target the watcher wrote. As for the admission models the
/// driver stands in for the watcher (pressure.json), the tuner (tuning.json) and the host's use (host.usage), and drives the rest through the CLI:
/// real runs in q, and `tman _arbitrate q` for every pass. What an older program in the watch writes is that program's: no target, and its gate
/// shut for switching between threads.
/// <para>
/// All figures are shares of the machine's own cores, which the target counts from: a unit is a quarter of them. The run that works books 1.8 units, is known to
/// use next to nothing, and the waiter asks for 2.4, so the bookings never fit both. Of 4 units, 0.65 in use leave it enough, whether the
/// working run is still in its first minute (half its booking is kept for it then) or not; 2.2 do not, nor do they with a sixteenth more cores,
/// and with a quarter more they do. With a quarter less 0.65 leave too little.
/// </para>
/// </summary>
sealed partial class TmanDriver
{
    const string CoreTargetFixture = "core-target";
    const double WorkBooks = 1.8, WaiterAsks = 2.4, QuietUse = 0.65, BusyUse = 2.2;
    /// <summary>What the working run is known to use, cores: too little to matter beside the rest.</summary>
    const double WorkUses = 0.1;

    /// <summary>What a run has to be for a target above the cores to let it in: an agent's, of a repository the machine lists.</summary>
    static readonly string[] GivesWay = ["--label", "by=agent", "--label", "repo=mine", "--label", "kind=test"];

    bool _coreTarget;
    string _setting = "On", _watch = "Watching", _aim = "AtCores", _gate = "Open", _load = "Quiet";
    DateTime _gateSinceUtc;

    static double Unit => MachineCpus() / 4.0;
    static string Units(double n) => Num(Math.Round(n * Unit, 3));
    double BusyCores => (_load == "Busy" ? BusyUse : QuietUse) * Unit;
    double TargetCores => (_aim switch { "Low" => 3, "Step" => 4.25, "Raised" => 5, _ => 4 }) * Unit;

    async Task<Reply> ResetCoreTargetAsync()
    {
        _coreTarget = true;
        (_setting, _watch, _aim, _gate, _load) = ("On", "Watching", "AtCores", "Open", "Quiet");
        await File.WriteAllTextAsync(Path.Combine(_home, "tman.kdl"),
            $"queue \"q\" {{ cores {Units(4)}; mem \"4g\"; }}\n" +
            // at fewer cores than it asks for the waiter would start anywhere: cpu-cap.kdl's
            "scheduler { measured \"on\"; pressure \"on\"; floor \"on\"; cpu-capped \"off\"; take-back-repos \"mine\" }\n");
        WriteSetting();
        WriteWord();
        await SeedHistoryAsync("work", [.. Enumerable.Range(0, 3).Select(_ => (JsonNode)new JsonObject
        {
            ["peakMemMb"] = 20L, ["meanCores"] = WorkUses, ["peakCores"] = WorkUses, ["cpuSeconds"] = 360.0, ["wallSeconds"] = 3600.0,
        })]);
        // without a figure of the host yet: with nothing admitted it would be load that is not tman's
        if (await JoinAsync("work", ["--cores", Units(WorkBooks), "--mem", "64m", .. WorkLabels("work"), "--name", "work"]) is { } bad) return bad;
        WriteUse();
        var work = AdmittedEntry(await QueueAsync(fresh: true), "work");
        if (work == null) return Reply.Fault($"the working run was not admitted: {await LogOf(_launched["work"])}");
        return work["predicted"]?["cores"]?.GetValue<double>() is WorkUses ? Reply.Ok()
            : Reply.Fault($"tman predicts {work["predicted"]?["cores"]?.ToJsonString() ?? "nothing"} cores for the working run, not {Num(WorkUses)}: the seeded history was not read");
    }

    void WriteSetting() => File.WriteAllText(Path.Combine(_home, "tuning.json"),
        new JsonObject { ["measured"] = "on", ["coreTarget"] = _setting.ToLowerInvariant() }.ToJsonString());

    void WriteUse() => File.WriteAllText(Path.Combine(_seams, "host.usage"), $"{Num(BusyCores)} 256");

    /// <summary>pressure.json as the program in the watch writes it, of now, or of five minutes ago where nobody watches any more.</summary>
    void WriteWord()
    {
        var at = DateTime.UtcNow - (_watch == "Gone" ? TimeSpan.FromMinutes(5) : TimeSpan.Zero);
        var word = Word(at, _gate, _gateSinceUtc, BusyCores);
        if (_watch != "Older" && _setting == "On")
            word["coreTarget"] = new JsonObject
            {
                ["cores"] = TargetCores, ["stepUtc"] = Time(at), ["judgedUtc"] = Time(at), ["cutUtc"] = _aim == "Low" ? Time(at) : null,
            };
        SaveWord(word);
    }

    static JsonNode Time(DateTime t) => t.ToString("o", CultureInfo.InvariantCulture);

    /// <summary>A watcher's word of <paramref name="at"/>: this gate, and this many cores busy, of them <paramref name="yielding"/> by runs that yield.</summary>
    static JsonObject Word(DateTime at, string gate, DateTime gateSinceUtc, double busy, double? yielding = null)
    {
        static JsonObject Open() => new() { ["state"] = "Open", ["enforced"] = true, ["mayTry"] = false, ["allow"] = 0 };
        return new JsonObject
        {
            ["atUtc"] = Time(at), ["memory"] = gate == "Memory", ["cpu"] = gate == "Switching",
            ["pressure"] = gate == "Open" ? Open() : new JsonObject
            {
                ["state"] = "Closed", ["enforced"] = true, ["mayTry"] = gate == "Switching", ["allow"] = 0,
                ["why"] = gate == "Memory" ? "jobs here are waiting on memory" : "this machine is switching between threads more than it works",
                ["sinceUtc"] = Time(gateSinceUtc), ["stepUtc"] = Time(gateSinceUtc),
            },
            ["floor"] = Open(),
            // as busy for long enough as it is now: a start past the booked cores goes by what was free on average of late
            ["busy"] = new JsonArray([.. new[] { 90, 45, 0 }.Select(ago => (JsonNode)new JsonObject { ["atUtc"] = Time(at.AddSeconds(-ago)), ["cores"] = busy, ["yielding"] = yielding })]),
            ["holds"] = new JsonArray(),
        };
    }

    void SaveWord(JsonObject word)
    {
        var path = Path.Combine(_home, "pressure.json");
        File.WriteAllText(path + ".tmp", word.ToJsonString());
        File.Move(path + ".tmp", path, overwrite: true);
    }

    async Task<Reply?> CoreTargetStepAsync(string machine, string action, string inst)
    {
        if (!_coreTarget) return null;
        _queueCache = null;
        switch (machine, action)
        {
            case ("Setting", "switchedOff"):
                (_setting, _aim) = ("Off", "AtCores");
                WriteSetting();
                break;
            case ("Watch", "watcherDies"):
                _watch = "Gone";
                break;
            case ("Watch", "anotherTakesOver"):
                (_watch, _aim, _gate) = ("Watching", "AtCores", "Open");
                break;
            case ("Watch", "anOlderTakesOver"):
                (_watch, _aim, _gate) = ("Older", "AtCores", "Open");
                break;
            case ("Watch", "olderLetsGo"):
                (_watch, _gate) = ("Watching", _gate == "Switching" ? "Open" : _gate);
                break;
            case ("Target", "grows"):
                _aim = _aim == "AtCores" ? "Step" : "Raised";
                break;
            case ("Target", "cuts"):
                _aim = "Low";
                break;
            case ("Target", "risesAgain" or "goesBack"):
                _aim = "AtCores";
                break;
            case ("Gate", "olderShuts" or "memoryGetsShort"):
                (_gate, _gateSinceUtc) = (action == "olderShuts" ? "Switching" : "Memory", DateTime.UtcNow);
                break;
            case ("Gate", "olderOpens" or "memoryEases"):
                _gate = "Open";
                break;
            case ("Load", "fills" or "eases"):
                _load = action == "fills" ? "Busy" : "Quiet";
                WriteUse();
                break;
            case ("Work", "ends"):
                if (await ExitAsync("work") is { } stuck) return stuck;
                _load = "Quiet";
                WriteUse();
                break;
            case ("Waiter", "arrives"):
            {
                // its own joining pass finds the line shut, so the pass that judges it is the model's
                var (gate, watch) = (_gate, _watch);
                (_gate, _watch, _gateSinceUtc) = ("Memory", "Watching", DateTime.UtcNow);
                WriteWord();
                var bad = await JoinAsync(inst, ["--cores", Units(WaiterAsks), "--mem", "64m", "--name", inst, .. GivesWay]);
                (_gate, _watch) = (gate, watch);
                WriteWord();
                return bad ?? Reply.Done();
            }
            case ("Waiter", "waiterEnds"):
                return await ExitAsync(inst) ?? Reply.Done();
            case ("Waiter", _) when action.StartsWith("starts", StringComparison.Ordinal) || action.StartsWith("waits", StringComparison.Ordinal):
            {
                // every pass is the same command: whether it starts the waiter is tman's answer, read from its record by observe
                WriteWord();
                var res = await TmanAsync(["_arbitrate", "q"]);
                return res.Code == 0 ? Reply.Done() : Reply.Fault($"tman _arbitrate q exited {res.Code}: {(res.Err + res.Out).Trim()}");
            }
            default:
                return Reply.Unsupported($"no binding for {machine}.{action}");
        }
        WriteWord();
        return Reply.Done();
    }

    async Task<Reply?> ObserveCoreTargetAsync(string machine, string inst)
    {
        if (!_coreTarget) return null;
        // the watcher's word is never old while it lives, however slow this machine is
        if (_queueCache == null) WriteWord();
        var q = await QueueAsync();
        var pressure = q["$host"]!["pressure"] as JsonObject;
        if (q["measured"] is not JsonObject measured) return Reply.Ok("Other(no measured block in tman queue --json)");
        switch (machine)
        {
            // what only files say; what it does shows in Gate and Target
            case "Setting":
                return Reply.Ok(_setting);
            case "Watch":
                return Reply.Ok(pressure == null ? "Gone" : _watch == "Gone" ? "Other(host.pressure is there, five minutes old)" : _watch);
            case "Gate":
            {
                if (pressure == null) return Reply.Ok(_gate);
                var shown = pressure["pressureGate"]!["state"]!.GetValue<string>();
                var want = _gate == "Open" || _gate == "Switching" && _setting == "On" ? "open" : "closed";
                return Reply.Ok(shown == want ? _gate : $"Other(the gate is {shown}, not {want}, with the setting {_setting})");
            }
            case "Load":
            {
                var busy = measured["busyCores"]!.GetValue<double>();
                return Reply.Ok(Math.Abs(busy - BusyCores) < 0.02 ? _load : $"Other({Num(busy)} cores busy, not {Num(BusyCores)})");
            }
            case "Target":
            {
                // the free cores tman names, where nothing but the target moves them: a word of now, and only the working run admitted
                if (pressure == null || _watch != "Watching" || _setting != "On" || q["admitted"]!.AsArray().Count != 1 || AdmittedEntry(q, "work") == null)
                    return Reply.Ok(_aim);
                var upTo = (measured["freeCores"]!.GetValue<double>() + BusyCores + WorkUses) / Unit;
                var seen = upTo switch { < 3.5 => "Low", < 4.23 => "AtCores", < 4.5 => "Step", _ => "Raised" };
                return Reply.Ok(seen == _aim ? _aim : $"Other(starts go up to {Num(Math.Round(upTo / 4, 2))} of the machine's cores: {seen})");
            }
            case "Work":
                return Reply.Ok(AdmittedEntry(q, "work") != null ? "Runs" : "Ended");
            case "Waiter":
                return Reply.Ok(WaiterState(await RecordAsync(inst, cached: true), q, inst));
        }
        return null;
    }
}
