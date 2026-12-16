using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Tman.Statewalk;

/// <summary>
/// statewalk's driver protocol, version 1: one JSON object per line. Requests carry <c>id</c> and <c>op</c>
/// (hello, reset, perform, advance, observe, bye); each reply echoes the id and carries <c>result</c>
/// (ok, done, refused, unsupported, fault). The shapes match Statewalk.DriverKit's records.
/// </summary>
static class Protocol
{
    public const int Version = 1;

    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };
}

sealed record Request
{
    public int Id { get; init; }
    public required string Op { get; init; }
    public int? Protocol { get; init; }
    public string? Model { get; init; }
    public string? Adapter { get; init; }
    public string? Fixture { get; init; }
    public string? Machine { get; init; }
    public string? Action { get; init; }
    public string? Instance { get; init; }
    public string? Actor { get; init; }
    public string? Role { get; init; }
    public Dictionary<string, string>? Args { get; init; }
    /// <summary>Every instance the model expects the step to change, and to what.</summary>
    public List<PredictedChange>? Expect { get; init; }
    public string? ClockBy { get; init; }
    public string? ClockTo { get; init; }
}

sealed record PredictedChange(string Machine, string Instance, string From, string To);

sealed record Artifact(string Kind, string Path, string? Note = null);

sealed record Reply
{
    public int Id { get; init; }
    public required string Result { get; init; }
    public string? Code { get; init; }
    public bool? Uncoded { get; init; }
    public string? Message { get; init; }
    public string? State { get; init; }
    public Dictionary<string, JsonNode?>? Fields { get; init; }
    public List<Artifact>? Artifacts { get; init; }
    public string? Driver { get; init; }
    public List<string>? Adapters { get; init; }
    public List<string>? Capabilities { get; init; }

    public static Reply Ok(string? state = null, Dictionary<string, JsonNode?>? fields = null) => new() { Result = "ok", State = state, Fields = fields };
    public static Reply Done() => new() { Result = "done" };
    public static Reply Refused(string code, string? message) => new() { Result = "refused", Code = code, Message = message };
    public static Reply Unsupported(string message) => new() { Result = "unsupported", Message = message };
    public static Reply Fault(string message) => new() { Result = "fault", Message = message };
}
