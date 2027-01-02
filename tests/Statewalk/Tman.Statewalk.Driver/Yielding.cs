using System.Globalization;
using System.Text.Json.Nodes;

namespace Tman.Statewalk;

/// <summary>
/// The bindings of yielding.kdl (README "Runs that yield"): what admission makes of runs that yield their cores. Every run is a real one in q and every
/// pass is `tman _arbitrate q`. The driver stands in for the watcher (pressure.json, as for core-target.kdl), the host's use (host.usage) and what
/// each run uses (&lt;name&gt;.cores), since no run here may really take the machine's cores.
/// <para>
/// All figures are shares of the machine's own cores: a unit is a quarter of them. A run starts with nine tenths of its cores free. The tour (2.6) and the work (1.35) fit side by side. The head (3.0)
/// fits beside neither, and the late one (1.65) fits beside the work, not beside the tour, nor beside the head once that runs. The second tour
/// (2.4) brings what yielding runs are expected to use to 5 of the 6 units they may have together, so the late one is over it. Each in the first
/// minute of a run as after it. In memory, of 4g, the head (2560m) fits beside the late one (512m), with the margin of the measured room and the 256m of
/// the host free as well, and beside neither the work on memory (2g) nor a large late one (1792m). The front one (3712m) fits beside none of them.
/// </para>
/// </summary>
sealed partial class TmanDriver
{
    const string YieldingFixture = "yielding";
    const double TourAsks = 2.6, SecondAsks = 2.4, CoresWork = 1.35, HeadAsks = 3.0, LateAsks = 1.65, Little = 0.1, Next = 0.05;
    static readonly string[] Follows = ["--label", "prio=-3", "--label", "cpu-weight=follows"];

    bool _yielding, _starved, _lateLeft;
    string _asks = "None";
    /// <summary>What each admitted run uses, units, and whether it yields.</summary>
    readonly Dictionary<string, (double Units, bool Yields)> _uses = [];

    async Task<Reply> ResetYieldingAsync()
    {
        (_yielding, _starved, _lateLeft, _asks) = (true, false, false, "None");
        _uses.Clear();
        await File.WriteAllTextAsync(Path.Combine(_home, "tman.kdl"),
            $"queue \"q\" {{ cores {Units(4)}; mem \"4g\"; }}\n" +
            // at fewer cores than they ask for the waiters would start anywhere: cpu-cap.kdl's
            "scheduler { measured \"on\"; pressure \"on\"; floor \"on\"; cpu-capped \"off\" }\n");
        WriteYieldingWord();
        return Reply.Ok();
    }

    /// <summary>The watcher's word of now and the host's use, from what the runs use.</summary>
    void WriteYieldingWord(string gate = "Open")
    {
        var word = Word(DateTime.UtcNow, gate, DateTime.UtcNow, _uses.Values.Sum(u => u.Units) * Unit, _uses.Values.Where(u => u.Yields).Sum(u => u.Units) * Unit);
        if (_starved && Id("tour") is { } tour)
            word["standsStill"] = new JsonObject { [tour] = new JsonObject { ["sinceUtc"] = Time(DateTime.UtcNow.AddMinutes(-6)), ["starved"] = true } };
        SaveWord(word);
        // with nothing admitted it would be load that is not tman's
        var usage = Path.Combine(_seams, "host.usage");
        if (_uses.Count > 0) File.WriteAllText(usage, $"{Num(_uses.Values.Sum(u => u.Units) * Unit)} 256");
        else File.Delete(usage);
    }

    readonly Dictionary<string, string> _ids = [];
    string? Id(string inst) => _ids.GetValueOrDefault(inst);

    /// <summary>Says what a run uses and waits until tman has seen it. Null when it has, else the fault.</summary>
    async Task<Reply?> UseAsync(string inst, double units, bool yields)
    {
        await File.WriteAllTextAsync(Path.Combine(_seams, inst + ".cores"), Num(units * Unit));
        _uses[inst] = (units, yields);
        WriteYieldingWord();
        var until = DateTime.UtcNow + BusyMachine;
        while (DateTime.UtcNow < until)
        {
            var run = AdmittedEntry(await QueueAsync(fresh: true), inst);
            if (run?["currentCores"]?.GetValue<double>() is { } seen && Math.Abs(seen - units * Unit) < 0.01)
            {
                _ids[inst] = run["id"]!.GetValue<string>();
                WriteYieldingWord();
                return null;
            }
            await Task.Delay(200);
        }
        return Reply.Fault($"tman does not show {inst} at {Num(units * Unit)} cores: {AdmittedEntry(await QueueAsync(fresh: true), inst)?.ToJsonString() ?? "not admitted"}");
    }

    /// <summary>A run that its own joining pass starts, and that then uses this much.</summary>
    async Task<Reply> StartsAsync(string inst, double books, string mem, double uses, string[] more, bool yields = false)
    {
        WriteYieldingWord();
        return await JoinAsync(inst, ["--cores", Units(books), "--mem", mem, "--name", inst, .. WorkLabels(inst), .. more]) ?? await UseAsync(inst, uses, yields) ?? Reply.Done();
    }

    /// <summary>A waiter whose own joining pass finds the line shut, so the pass that judges it is the model's.</summary>
    async Task<Reply> ArrivesAsync(string inst, double asks, string mem, string[] more)
    {
        WriteYieldingWord("Memory");
        var bad = await JoinAsync(inst, ["--cores", Units(asks), "--mem", mem, "--name", inst, .. WorkLabels(inst), .. more]);
        WriteYieldingWord();
        return bad ?? Reply.Done();
    }

    async Task<Reply> EndsAsync(params string[] runs)
    {
        foreach (var inst in runs)
        {
            if (await ExitAsync(inst) is { } stuck) return stuck;
            _uses.Remove(inst);
        }
        _queueCache = null;
        WriteYieldingWord();
        return Reply.Done();
    }

    /// <summary>A waiter leaves the line.</summary>
    async Task<Reply> LeavesAsync(string inst)
    {
        var left = await TmanAsync(["kill", (await RecordAsync(inst))!["id"]!.GetValue<string>()]);
        if (left.Code != 0) return Reply.Fault($"tman kill of {inst} exited {left.Code}: {(left.Err + left.Out).Trim()}");
        try { await _launched[inst].Tman.WaitForExitAsync().WaitAsync(Settle); }
        catch (TimeoutException) { return Reply.Fault($"{inst}'s tman did not exit within {Settle.TotalSeconds}s of the kill"); }
        _queueCache = null;
        return Reply.Done();
    }

    async Task<Reply?> YieldingStepAsync(string machine, string action, string inst)
    {
        if (!_yielding) return null;
        _queueCache = null;
        switch (machine, action)
        {
            case ("Tour", "startsYielding"):
                return await StartsAsync("tour", TourAsks, "64m", TourAsks, Follows, yields: true);
            case ("Tour", "startsWithoutTheLabel"):
                return await StartsAsync("tour", TourAsks, "64m", TourAsks, ["--label", "prio=-3"]);
            case ("Tour", "startsAtOrdinaryPriority"):
                return await StartsAsync("tour", TourAsks, "64m", TourAsks, ["--label", "cpu-weight=follows"]);
            case ("Tour", "startsAsTwo"):
                return await UseAsync("tour", Little, yields: true) ?? await StartsAsync("second", SecondAsks, "64m", Little, Follows, yields: true);
            case ("Tour", "starves" or "runsAgain"):
                _starved = action == "starves";
                return await UseAsync("tour", _starved ? Little : TourAsks, yields: true) ?? Reply.Done();
            case ("Tour", "tourEnds"):
                _starved = false;
                return await EndsAsync(_uses.ContainsKey("second") ? ["tour", "second"] : ["tour"]);
            case ("Work", "startsOnCores"):
                return await StartsAsync("work", CoresWork, "64m", CoresWork, []);
            case ("Work", "startsOnMemory"):
                return await StartsAsync("work", Little, "2g", Next, []);
            case ("Work", "workEnds"):
                return await EndsAsync("work");
            case ("Head", "headArrives"):
                return await ArrivesAsync("head", HeadAsks, "2560m", ["--reserve"]);
            case ("Head", "headEnds"):
                return await EndsAsync("head");
            case ("Late", "yieldingArrives" or "largeArrives" or "ordinaryArrives" or "yieldingArrivesAfterTheFrontOne" or "ordinaryArrivesAfterTheFrontOne"):
                _asks = action.StartsWith("yielding", StringComparison.Ordinal) ? "Yielding" : action == "largeArrives" ? "Large" : "Ordinary";
                return await ArrivesAsync("late", LateAsks, _asks == "Large" ? "1792m" : "512m", _asks == "Ordinary" ? ["--label", "prio=-3"] : Follows);
            case ("Late", "lateEnds"):
                _lateLeft = true;
                return AdmittedEntry(await QueueAsync(fresh: true), "late") != null ? await EndsAsync("late") : await LeavesAsync("late");
            case ("Front", "frontArrives"):
                return await ArrivesAsync("front", Little, "3712m", ["--reserve", .. Follows]);
            case ("Front", "frontLeaves"):
                return await LeavesAsync("front");
            case ("Head" or "Late", _) when action.StartsWith("starts", StringComparison.Ordinal) || action.StartsWith("waits", StringComparison.Ordinal) || action.StartsWith("passes", StringComparison.Ordinal):
            {
                // every pass is the same command: whether it starts the waiter is tman's answer, read from its record by observe
                WriteYieldingWord();
                var res = await TmanAsync(["_arbitrate", "q"]);
                return res.Code == 0 ? Reply.Done() : Reply.Fault($"tman _arbitrate q exited {res.Code}: {(res.Err + res.Out).Trim()}");
            }
            default:
                return Reply.Unsupported($"no binding for {machine}.{action}");
        }
    }

    async Task<Reply?> ObserveYieldingAsync(string machine, string inst)
    {
        if (!_yielding) return null;
        // the watcher's word is never old while it lives, however slow this machine is
        if (_queueCache == null) WriteYieldingWord();
        var q = await QueueAsync();
        switch (machine)
        {
            case "Kind":
                return Reply.Ok(_asks);
            case "Head":
                return Reply.Ok(WaiterState(await RecordAsync("head", cached: true), q, "head"));
            case "Late":
            {
                var rec = await RecordAsync("late", cached: true);
                return Reply.Ok(!_lateLeft ? WaiterState(rec, q, "late") : WaiterEntry(q, "late") == null && AdmittedEntry(q, "late") == null ? "Gone" : "Other(still in q)");
            }
            case "Front":
                return Reply.Ok(await RecordAsync("front", cached: true) == null ? "Absent" : WaiterEntry(q, "front") is { } front
                    ? front["yields"]?.GetValue<bool>() == true && front["holdsReservation"]?.GetValue<bool>() == true ? "Waits" : $"Other({front.ToJsonString()})"
                    : AdmittedEntry(q, "front") == null ? "Gone" : "Other(admitted)");
            case "Work":
            {
                if (AdmittedEntry(q, "work") is not { } work) return Reply.Ok(await RecordAsync("work", cached: true) == null ? "Absent" : "Ended");
                return Reply.Ok(work["memMb"]!.GetValue<long>() > 1024 ? "OnMemory" : "OnCores");
            }
            case "Tour":
            {
                if (AdmittedEntry(q, "tour") is not { } tour) return Reply.Ok(await RecordAsync("tour", cached: true) == null ? "Absent" : "Ended");
                static bool Says(JsonNode run, string word) => run[word]?.GetValue<bool>() == true;
                if (AdmittedEntry(q, "second") is { } second) return Reply.Ok(Says(tour, "yields") && Says(second, "yields") ? "Crowd" : "Other(two, and not both yield)");
                return Reply.Ok(!Says(tour, "yields") ? "Plain" : Says(tour, "starved") ? "Starved" : "Yields");
            }
        }
        return null;
    }
}
