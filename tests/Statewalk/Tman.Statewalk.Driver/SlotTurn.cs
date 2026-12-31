using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Tman.Statewalk;

/// <summary>
/// The bindings of slot-turn-nested.kdl: an older run in q's line (4 cores) that also needs pg's one slot, and runs started inside the run that
/// holds q's room, which book nothing but that slot. Real processes all: `parent` is a shell under `tman run` that starts each later run itself,
/// so tman sees them nested as it does anywhere. The driver makes every pass (`tman _arbitrate`; seam "arbiter.request" is off) but a joining
/// run's own first one, and moves tman's clock on (clock.ahead in the seams directory, Seams.RunAhead): the bounds are 5 and 15 minutes.
/// </summary>
sealed partial class TmanDriver
{
    const string NestedSlotFixture = "one-slot-older-lacks-the-parents-room";
    /// <summary>A little more than the starvation bound (Admission.StarvationBound); three of them are backfill-until.</summary>
    const int BoundSeconds = 300, StepSeconds = BoundSeconds + 1;
    /// <summary>How long a run may take to get somewhere; below the runner's --deadline for a whole step.</summary>
    static readonly TimeSpan BusyMachine = TimeSpan.FromSeconds(40);
    /// <summary>The parent: starts the later run it is told to, in the background, until it is told to end.
    /// It holds its pipe open: one opened anew for each line ends at once when the last writer has not hung up yet.</summary>
    const string ParentScript =
        "exec 3<>\"$0\"; while read c <&3; do case $c in nested*) \"$SW_TMAN\" run --max-parallel 16 --label sw=$c --queue q --cores 1 --also-queue pg --queue-timeout 12h -- " +
        "sh -c 'read x < \"$0\"; exit \"$x\"' \"$PWD/$c.ctl\" </dev/null >\"$PWD/$c.log\" 2>&1 3<&- & ;; *) wait; exit \"$c\" ;; esac; done";

    bool _nestedSlot;
    int _aheadSeconds, _laterRuns, _aged;

    string LaterName => $"nested{_laterRuns}";
    DateTime TmanNow => DateTime.UtcNow.AddSeconds(_aheadSeconds);

    async Task AheadAsync(int seconds)
    {
        var path = Path.Combine(_seams, "clock.ahead");
        await File.WriteAllTextAsync(path + ".tmp", (_aheadSeconds += seconds).ToString(CultureInfo.InvariantCulture));
        File.Move(path + ".tmp", path, overwrite: true);
    }

    async Task<Reply> ResetNestedSlotAsync()
    {
        (_nestedSlot, _aheadSeconds, _laterRuns, _aged) = (true, 0, 0, 0);
        await StartRunAsync("parent", ["--queue", "q", "--cores", "3", "--mem", "1g"], script: ParentScript);
        if (await UntilAsync("parent", r => r?["state"]?.GetValue<string>() == "running") is { } noParent) return noParent;
        // another run has the slot while the older one comes to its age, so its clock in q's line has not begun
        await StartRunAsync("before", ["--queue", "pg"]);
        if (await UntilAsync("before", r => r?["state"]?.GetValue<string>() == "running") is { } noHolder) return noHolder;
        await StartRunAsync("old", ["--queue", "q", "--cores", "2", "--mem", "1g", "--also-queue", "pg", "--queue-timeout", "12h"]);
        if (await UntilJoinedAsync("old") is { } notJoined) return notJoined;
        await AheadAsync(3 * StepSeconds);
        if (await ExitAsync("before") is { } stuck) return stuck;
        return await PassesAsync(["q", "pg"]) ?? Reply.Ok();
    }

    /// <summary>One pass over a line, with the gates of the queues named after it. Null when it was made, else the fault.</summary>
    async Task<Reply?> PassesAsync(string[] queues)
    {
        var res = await TmanAsync(["_arbitrate", .. queues]);
        return res.Code == 0 ? null : Reply.Fault($"tman _arbitrate {string.Join(' ', queues)} exited {res.Code}: {(res.Err + res.Out).Trim()}");
    }

    /// <summary>
    /// Waits for a run to get somewhere. Asking tman starts a process, so it is asked again only once a record or the run's output has changed;
    /// a busy machine is given time, and the last word is a reading made after it.
    /// </summary>
    async Task<Reply?> UntilAsync(string inst, Func<JsonNode?, bool> reached)
    {
        var log = Path.Combine(_work, inst + ".log");
        var until = DateTime.UtcNow + BusyMachine;
        while (true)
        {
            var last = DateTime.UtcNow >= until;
            var seen = Traces(log);
            var rec = await RecordAsync(inst);
            if (reached(rec)) return null;
            if (last) return Reply.Fault($"{inst} did not get there within {BusyMachine.TotalSeconds}s: {rec?["state"]} {(File.Exists(log) ? (await File.ReadAllTextAsync(log)).Trim() : "")}");
            while (DateTime.UtcNow < until && Traces(log) == seen) await Task.Delay(20);
        }
    }

    /// <summary>What changes on disk when a run of this store gets on: its records, by name and time, and the output of the one waited for.</summary>
    string Traces(string log)
    {
        var runs = new DirectoryInfo(Path.Combine(_home, "runs"));
        IEnumerable<string> records = runs.Exists ? runs.EnumerateFiles("*.json", SearchOption.AllDirectories).Select(f => $"{f.Name}:{f.LastWriteTimeUtc.Ticks}").Order(StringComparer.Ordinal) : [];
        return $"{string.Join(' ', records)} {(File.Exists(log) ? new FileInfo(log).Length : 0)}";
    }

    /// <summary>Waits until a run has made its joining pass: it says that it waits only after it, and a run that pass admitted is admitted.</summary>
    async Task<Reply?> UntilJoinedAsync(string inst)
    {
        var log = Path.Combine(_work, inst + ".log");
        return await UntilAsync(inst, r => Admitted(r) || File.Exists(log) && File.ReadAllText(log).Contains("tman: queued for '"));
    }

    static bool Admitted(JsonNode? r) => r?["admittedAt"] is { } at && at.GetValueKind() == JsonValueKind.String;

    static bool Queued(JsonNode? r) => r?["state"]?.GetValue<string>() == "queued" && !Admitted(r);

    static bool Ended(JsonNode? r) => r?["state"]?.GetValue<string>() is not ("queued" or "running");

    async Task<Reply?> TellAsync(string inst, string word)
    {
        var w = await RunAsync("/bin/sh", ["-c", "printf '%s\\n' \"$1\" > \"$2\"", "sh", word, Path.Combine(_work, inst + ".ctl")], TimeSpan.FromSeconds(5));
        return w.Code == 0 ? null : Reply.Fault($"{inst}'s command is not reading (is it running?)");
    }

    async Task<Reply?> NestedSlotStepAsync(string machine, string action)
    {
        if (!_nestedSlot) return null;
        switch (machine, action)
        {
            case ("Later", "asks"):
            {
                _laterRuns++;
                var mk = await RunAsync("mkfifo", [Path.Combine(_work, LaterName + ".ctl")], TimeSpan.FromSeconds(5));
                if (mk.Code != 0) return Reply.Fault($"mkfifo: {mk.Err}");
                return await TellAsync("parent", LaterName) ?? await UntilJoinedAsync(LaterName) ?? Reply.Done();
            }

            // the slot is free: the pass that would give it to the later run, then the time, then the older run's own pass
            case ("Later", "leavesTheSlot" or "leavesTheSlotToTheDrain"):
                if (await PassesAsync(["pg"]) is { } bad) return bad;
                await AheadAsync(StepSeconds);
                return await PassesAsync(["q", "pg"]) ?? Reply.Done();

            case ("Later", "takes"):
                // only a run that waits can be let in: whether one does is read before the pass, which is made all the same
                var waits = Queued(await RecordAsync(LaterName));
                if (await PassesAsync(["pg"]) is { } failed) return failed;
                if (!waits) return Reply.Refused("not-waiting", "no later run is waiting for the slot");
                if (!Admitted(await RecordAsync(LaterName))) return Reply.Refused("slot-left", $"{LaterName} was not admitted by a pass over pg's line");
                return await UntilAsync(LaterName, r => r?["state"]?.GetValue<string>() == "running") ?? await PassesAsync(["q", "pg"]) ?? Reply.Done();

            // it had the slot for two bounds, which the older run's clock does not count
            case ("Later", "ends"):
                await AheadAsync(2 * StepSeconds);
                return await TellAsync(LaterName, "0") ?? await UntilAsync(LaterName, Ended) ?? await PassesAsync(["q", "pg"]) ?? Reply.Done();

            case ("Room", "comesFree"):
                return await ExitAsync("parent") ?? Reply.Done();

            case ("Older", "starts"):
                var stillWaits = Queued(await RecordAsync("old"));
                if (await PassesAsync(["q", "pg"]) is { } fault) return fault;
                if (!stillWaits) return Reply.Refused("not-waiting", "the older run is not waiting any more");
                return Admitted(await RecordAsync("old")) ? Reply.Done() : Reply.Refused("no-room", "old was not admitted by a pass over q's line");
        }
        return null;
    }

    async Task<Reply?> ObserveNestedSlotAsync(string machine)
    {
        if (!_nestedSlot) return null;
        switch (machine)
        {
            case "Room":
                return Reply.Ok(Ended(await RecordAsync("parent", cached: true)) ? "Free" : "Taken");

            case "Older":
            {
                var rec = await RecordAsync("old", cached: true);
                var passed = _listCache!.Count(r => r?["labels"]?["sw"]?.GetValue<string>().StartsWith("nested", StringComparison.Ordinal) == true && Admitted(r));
                if (!Admitted(rec))
                {
                    if (rec?["state"]?.GetValue<string>() != "queued") return Reply.Ok($"Other({rec?["state"]}/{rec?["endReason"]})");
                    // its clock in q's line is no part of the report, so it is read where tman keeps it
                    var kept = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(_home, "runs", rec["id"]!.GetValue<string>() + ".json")))!;
                    var seconds = kept["AlsoLineSeconds"]?.GetValue<double>() ?? 0;
                    if (kept["AlsoFreeUtc"] is { } free) seconds += (TmanNow - free.GetValue<DateTime>().ToUniversalTime()).TotalSeconds;
                    _aged = Math.Min(3, (int)(seconds / BoundSeconds));
                }
                return Reply.Ok(Admitted(rec) ? "Started" : "Waits", new() { ["aged"] = _aged, ["passed"] = passed });
            }

            case "Later":
            {
                var rec = _laterRuns == 0 ? null : await RecordAsync(LaterName, cached: true);
                if (rec == null || Ended(rec)) return Reply.Ok("Absent");
                if (Admitted(rec)) return Reply.Ok("Holds");
                var waited = TmanNow - DateTime.Parse(rec["queuedAt"]!.GetValue<string>(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).ToUniversalTime();
                return Reply.Ok(waited.TotalSeconds >= BoundSeconds ? "WaitedItsBound" : "Waits");
            }
        }
        return null;
    }
}
