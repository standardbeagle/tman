using System.Text.Json.Nodes;

namespace Tman.Statewalk;

/// <summary>
/// The bindings of few-cores.kdl (README "Two earlier runs"): the driver files earlier runs in the store as history lines, and every answer is the
/// real `tman predict --json`, read when the model observes it. r2 used more than r1, so the cores come from it once it is there.
/// </summary>
sealed partial class TmanDriver
{
    const string FewCoresFixture = "few-cores";
    static readonly string[] s_earlier = ["r1", "r2"];
    bool _fewCores, _asked;
    /// <summary>Each earlier run there is, as the state the model gives it.</summary>
    readonly Dictionary<string, string> _ended = [];

    static double MeanOf(string inst) => inst == "r1" ? 1 : 2;

    Reply ResetFewCores()
    {
        (_fewCores, _asked) = (true, false);
        _ended.Clear();
        return Reply.Ok();
    }

    async Task<Reply?> FewCoresStepAsync(string machine, string action, string inst)
    {
        if (!_fewCores) return null;
        switch (machine, action)
        {
            case ("Earlier", "ends" or "endsSlowed" or "endsUnmeasured"):
                _ended[inst] = action switch { "ends" => "Measured", "endsSlowed" => "Slowed", _ => "Unmeasured" };
                _asked = false;
                await SeedHistoryAsync("few", [.. s_earlier.Where(_ended.ContainsKey).Select(r => (JsonNode)new JsonObject
                {
                    ["peakMemMb"] = 1000L, ["meanCores"] = MeanOf(r), ["peakCores"] = 4.0, ["cpuSeconds"] = MeanOf(r) * 40, ["wallSeconds"] = 40.0,
                    // the last share that counts, and the first that does not
                    ["cpuThrottledPct"] = _ended[r] == "Slowed" ? 20.1 : 20.0, ["cpuClean"] = _ended[r] == "Unmeasured" ? null : false,
                })]);
                return Reply.Done();
            case ("Answer", _):
                _asked = true;   // the question is the same whatever the model expects: ObserveFewCoresAsync asks it
                return Reply.Done();
            default:
                return Reply.Unsupported($"no binding for {machine}.{action}");
        }
    }

    async Task<Reply?> ObserveFewCoresAsync(string machine, string inst)
    {
        if (!_fewCores) return null;
        if (machine == "Earlier") return Reply.Ok(_ended.GetValueOrDefault(inst, "Absent"));
        if (!_asked) return Reply.Ok("Unasked");
        var res = await TmanAsync(["predict", "--json", .. WorkLabels("few")]);
        if (res.Code != 0) return Reply.Fault($"tman predict: {res.Err.Trim()}");
        if (JsonNode.Parse(res.Out)!["predicted"] is not JsonObject p) return Reply.Ok("Nothing");
        var (source, memMb, cores) = (p["source"]!.GetValue<string>(), p["memMb"]!.GetValue<long>(), p["cores"]!.GetValue<double>());
        if (source != "few" || memMb != 1280) return Reply.Ok($"Other(source {source}, {memMb} MB)");
        return Reply.Ok(cores == 0 ? "MemoryOnly" : cores == _ended.Keys.Max(MeanOf) * 1.25 ? "MemoryAndCores" : $"Other({Num(cores)} cores)");
    }
}
