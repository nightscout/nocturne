using System.Text.Json;
using System.Text.Json.Nodes;
using Nocturne.Services.Push.Contracts;

namespace Nocturne.Services.Push;

/// <summary>The body that Apple gets for a <see cref="LiveActivityPush"/>.</summary>
internal static class LiveActivityPayload
{
    /// <summary>The name of the type in the app whose <c>ContentState</c> has the fields of <see cref="Of"/>.</summary>
    internal const string AttributesType = "GlucoseActivityAttributes";

    /// <summary>Far above any reading in either unit.</summary>
    private const double LargestNumber = 10_000;

    private const long LastMills = 253_402_300_799_999;

    /// <summary>What is wrong with <paramref name="push"/>, without a value from it. Null when nothing is.</summary>
    public static string? WhyInvalid(LiveActivityPush push)
    {
        var reading = push.Reading;
        if (push.Event is not (LiveActivityEvents.Start or LiveActivityEvents.Update))
            return "event is neither start nor update";
        if (!LiveActivityWords.Units.Contains(reading.Unit))
            return "unit is not one that the service knows";
        if (!LiveActivityWords.Ranges.Contains(reading.Range))
            return "range is not one that the service knows";
        if (!LiveActivityWords.Arrows.Contains(reading.Arrow))
            return "arrow is not one that the service knows";
        if (reading.OutsideSensorRange is { } side && !LiveActivityWords.SensorSides.Contains(side))
            return "outsideSensorRange is not one that the service knows";
        if (reading.Value is not (> 0 and <= LargestNumber))
            return "value is not a reading";
        if (reading.Change is not (null or (>= -LargestNumber and <= LargestNumber)))
            return "change is not one between readings";
        return IsTime(reading.Mills) && IsTime(push.StaleAtMills) ? null : "a time is not in Unix milliseconds";
    }

    /// <remarks>
    /// Apple reads <c>timestamp</c> and <c>stale-date</c> in seconds. A start has an alert, or the phone does not show the
    /// activity. Its words are the same each time and say nothing of the reading.
    /// </remarks>
    public static string Of(LiveActivityPush push, DateTimeOffset now)
    {
        var reading = push.Reading;
        var aps = new JsonObject
        {
            ["timestamp"] = now.ToUnixTimeSeconds(),
            ["event"] = push.Event,
            ["stale-date"] = push.StaleAtMills / 1000,
            ["content-state"] = new JsonObject
            {
                ["value"] = reading.Value,
                ["unit"] = reading.Unit,
                ["range"] = reading.Range,
                ["arrow"] = reading.Arrow,
                ["change"] = reading.Change,
                ["mills"] = reading.Mills,
                ["outsideSensorRange"] = reading.OutsideSensorRange,
                ["renewalFailed"] = push.RenewalFailed,
            },
        };
        if (push.Event == LiveActivityEvents.Start)
        {
            aps["attributes-type"] = AttributesType;
            aps["attributes"] = new JsonObject();
            // From iOS 18 on, the phone gives an update token for the new activity only when asked. Older ones ignore it.
            aps["input-push-token"] = 1;
            aps["alert"] = new JsonObject
            {
                ["title"] = "Live Activity renewed",
                ["body"] = "Your glucose stays on the Lock Screen.",
            };
        }

        return new JsonObject { ["aps"] = aps }.ToJsonString(JsonSerializerOptions.Default);
    }

    private static bool IsTime(long mills) => mills is > 0 and <= LastMills;
}
