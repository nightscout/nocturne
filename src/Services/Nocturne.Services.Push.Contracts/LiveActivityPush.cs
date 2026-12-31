using System.Text.Json.Serialization;

namespace Nocturne.Services.Push.Contracts;

/// <summary>What a push of the kind <see cref="PushKinds.LiveActivity"/> does and shows. The phone does not load anything itself.</summary>
/// <remarks>
/// It holds the reading and nothing that says whose it is. Each text in it is one of a fixed list
/// (<see cref="LiveActivityWords"/>), and the service refuses any other, so no free text comes along.
/// Classes and not records, whose text would hold the reading.
/// </remarks>
public sealed class LiveActivityPush
{
    /// <summary>One of <see cref="LiveActivityEvents"/>.</summary>
    [JsonPropertyName("event")]
    public required string Event { get; init; }

    [JsonPropertyName("reading")]
    public required PushedReading Reading { get; init; }

    /// <summary>When the phone shows the reading as old, in Unix milliseconds.</summary>
    [JsonPropertyName("staleAtMills")]
    public required long StaleAtMills { get; init; }

    /// <summary>Whether the same reading went out before. Such a push does not count for Apple's limit.</summary>
    [JsonPropertyName("isRepeat")]
    public bool IsRepeat { get; init; }

    /// <summary>Whether the server could not start the next activity, so this one ends soon.</summary>
    [JsonPropertyName("renewalFailed")]
    public bool RenewalFailed { get; init; }
}

public sealed class PushedReading
{
    /// <summary>In <see cref="Unit"/>, rounded as the person sees it.</summary>
    [JsonPropertyName("value")]
    public required double Value { get; init; }

    /// <summary>One of <see cref="LiveActivityWords.Units"/>.</summary>
    [JsonPropertyName("unit")]
    public required string Unit { get; init; }

    /// <summary>One of <see cref="LiveActivityWords.Ranges"/>.</summary>
    [JsonPropertyName("range")]
    public required string Range { get; init; }

    /// <summary>One of <see cref="LiveActivityWords.Arrows"/>.</summary>
    [JsonPropertyName("arrow")]
    public required string Arrow { get; init; }

    /// <summary>The change over 5 minutes in <see cref="Unit"/>. Null when it is not known.</summary>
    [JsonPropertyName("change")]
    public double? Change { get; init; }

    /// <summary>The time of the reading, in Unix milliseconds.</summary>
    [JsonPropertyName("mills")]
    public required long Mills { get; init; }

    /// <summary>
    /// One of <see cref="LiveActivityWords.SensorSides"/> when glucose is past what the sensor can measure. The value then
    /// only stands in for LOW or HIGH, and the app shows the word.
    /// </summary>
    [JsonPropertyName("outsideSensorRange")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? OutsideSensorRange { get; init; }
}

public static class LiveActivityEvents
{
    /// <summary>Starts a new activity on a phone, with its start token.</summary>
    public const string Start = "start";

    /// <summary>Changes the activity that the update token belongs to.</summary>
    public const string Update = "update";
}

/// <summary>Every text that a <see cref="PushedReading"/> can have.</summary>
public static class LiveActivityWords
{
    public const string MgDl = "mg/dL";
    public const string Mmol = "mmol/L";

    public static readonly IReadOnlySet<string> Units = Set(MgDl, Mmol);

    public static readonly IReadOnlySet<string> Ranges = Set("Unknown", "UrgentLow", "Low", "InRange", "High", "UrgentHigh");

    public static readonly IReadOnlySet<string> Arrows = Set(
        "NONE", "TripleUp", "DoubleUp", "SingleUp", "FortyFiveUp", "Flat", "FortyFiveDown", "SingleDown", "DoubleDown",
        "TripleDown", "NotComputable", "RateOutOfRange", "CgmError");

    public static readonly IReadOnlySet<string> SensorSides = Set("Below", "Above");

    private static HashSet<string> Set(params string[] words) => new(words, StringComparer.Ordinal);
}
