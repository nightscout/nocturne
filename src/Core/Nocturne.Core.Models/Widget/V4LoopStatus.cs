using System.Text.Json.Serialization;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Models.Widget;

/// <summary>
/// The newest cycle of an automated insulin delivery system, and the instants its state changes at when no
/// newer cycle arrives. All instants are milliseconds since Unix epoch by the server's clock.
/// </summary>
public class V4LoopStatus
{
    [JsonPropertyName("algorithm")]
    public AidAlgorithm Algorithm { get; set; }

    /// <summary>The source that uploaded the cycle. On a public share, null for a source the web app has no name for.</summary>
    [JsonPropertyName("dataSource")]
    public string? DataSource { get; set; }

    /// <summary>When the cycle ran.</summary>
    [JsonPropertyName("cycleMills")]
    public long CycleMills { get; set; }

    /// <summary>How the cycle failed. Null when it did not.</summary>
    [JsonPropertyName("failure")]
    public LoopFailureKind? Failure { get; set; }

    /// <summary>Why the cycle failed, in the loop's own words. Null when it did not fail, gave no reason, or the caller is a public share.</summary>
    [JsonPropertyName("failureReason")]
    public string? FailureReason { get; set; }

    /// <summary>Until when the loop counts as having just enacted <see cref="Enacted"/>. Null when it enacted nothing.</summary>
    [JsonPropertyName("enactedUntilMills")]
    public long? EnactedUntilMills { get; set; }

    /// <summary>From when a loop with no newer cycle is late.</summary>
    [JsonPropertyName("warnFromMills")]
    public long WarnFromMills { get; set; }

    /// <summary>From when a loop with no newer cycle is urgently late.</summary>
    [JsonPropertyName("urgentFromMills")]
    public long UrgentFromMills { get; set; }

    /// <summary>The glucose the loop expected to end at, in mg/dL.</summary>
    [JsonPropertyName("eventualBg")]
    public double? EventualBg { get; set; }

    /// <summary>True when the loop started from a reading past the sensor's range, so <see cref="EventualBg"/> is only an estimate.</summary>
    [JsonPropertyName("eventualBgIsEstimate")]
    public bool EventualBgIsEstimate { get; set; }

    /// <summary>The insulin on board the cycle acted on. Null when it reported none, or the caller may not read treatments.</summary>
    [JsonPropertyName("iob")]
    public double? Iob { get; set; }

    /// <summary>The carbs on board the cycle acted on. Null when it reported none, or the caller may not read treatments.</summary>
    [JsonPropertyName("cob")]
    public double? Cob { get; set; }

    /// <summary>The last command the loop enacted, as of the cycle. Null when it enacted nothing or did not say what.</summary>
    [JsonPropertyName("enacted")]
    public V4LoopEnacted? Enacted { get; set; }
}

/// <summary>A command a loop enacted.</summary>
public class V4LoopEnacted
{
    /// <summary>When the loop enacted it, which can be before the cycle that reports it.</summary>
    [JsonPropertyName("mills")]
    public long Mills { get; set; }

    /// <summary>The temp basal rate, in units per hour.</summary>
    [JsonPropertyName("rate")]
    public double Rate { get; set; }

    /// <summary>The temp basal's length, in minutes.</summary>
    [JsonPropertyName("duration")]
    public int? Duration { get; set; }

    /// <summary>The automatic bolus, in units. Null when there was none, or the caller may not read treatments.</summary>
    [JsonPropertyName("bolusVolume")]
    public double? BolusVolume { get; set; }
}
