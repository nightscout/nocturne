using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Nocturne.Core.Models;

/// <summary>How the newest cycle of a Loop status failed.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<LoopFailureKind>))]
public enum LoopFailureKind
{
    /// <summary>Loop reported a <c>failureReason</c>.</summary>
    Reported,

    /// <summary>Loop sent the pump a command and the pump did not confirm it.</summary>
    CommandNotReceived,
}

/// <summary>
/// What Nightscout's <c>loop.js</c> and <c>openaps.js</c> read from the JSON of a device status, for the v2
/// properties, which serve it, and for the snapshot that stores the same JSON.
/// </summary>
public static class DeviceStatusJson
{
    /// <summary>A time a status carries, as Unix milliseconds or as text. Null when it is neither.</summary>
    public static long? Moment(JsonNode? value)
    {
        if (value is not JsonValue json)
            return null;
        if (json.TryGetValue(out long mills))
            return mills;
        if (json.TryGetValue(out double fractional))
            return (long)fractional;
        return json.TryGetValue(out string? text) && UploaderTimestamp.TryParse(text, out var time)
            ? time.ToUnixTimeMilliseconds()
            : null;
    }

    /// <summary>JavaScript's truth of a JSON value.</summary>
    public static bool Truthy(JsonNode? value) =>
        value switch
        {
            null => false,
            JsonValue v when v.TryGetValue(out bool b) => b,
            JsonValue v when v.TryGetValue(out double d) => d != 0 && !double.IsNaN(d),
            JsonValue v when v.TryGetValue(out string? s) => !string.IsNullOrEmpty(s),
            _ => true,
        };

    /// <summary>When Loop enacted the command of its <c>enacted</c> object.</summary>
    public static long? LoopEnactedMoment(JsonObject enacted) => Moment(enacted["timestamp"]);

    /// <summary>When an OpenAPS system enacted the command of its <c>enacted</c> object: none without a timestamp.</summary>
    public static long? OpenApsEnactedMoment(JsonObject enacted) =>
        Truthy(enacted["timestamp"])
            ? Moment(Truthy(enacted["mills"]) ? enacted["mills"] : enacted["timestamp"])
            : null;

    /// <summary>How the cycle of a <c>loop</c> status failed. Null when it did not.</summary>
    public static LoopFailureKind? LoopFailure(JsonObject loop) =>
        Truthy(loop["failureReason"]) ? LoopFailureKind.Reported
        : loop["enacted"] is JsonObject enacted && !Truthy(enacted["received"]) ? LoopFailureKind.CommandNotReceived
        : null;
}
