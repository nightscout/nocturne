using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

namespace Nocturne.Core.Models.Configuration;

/// <summary>
/// Global matching settings for MyFitnessPal connector imports.
/// Controls how imported food entries are matched against existing treatments.
/// </summary>
public class MyFitnessPalMatchingSettings
{
    /// <summary>The shortest match window the matcher can score: it divides by the window.</summary>
    public const int MinMatchTimeWindowMinutes = 1;

    /// <summary>One day, so the window cannot overflow the date arithmetic of the matcher.</summary>
    public const int MaxMatchTimeWindowMinutes = 1440;

    /// <summary>A tolerance is a difference, so it cannot be negative.</summary>
    public const int MinCarbTolerance = 0;

    /// <summary>The largest percent tolerance a setting may hold.</summary>
    public const int MaxCarbTolerancePercent = 100;

    /// <summary>
    /// The largest gram tolerance a setting may hold. A larger one lets any meal match any treatment, since no
    /// single entry carries that many grams of carbohydrate.
    /// </summary>
    public const int MaxCarbToleranceGrams = 1000;

    /// <summary>Time window (in minutes) within which a MyFitnessPal entry can match an existing treatment.</summary>
    [Range(MinMatchTimeWindowMinutes, MaxMatchTimeWindowMinutes)]
    [JsonPropertyName("matchTimeWindowMinutes")]
    public int MatchTimeWindowMinutes { get; set; } = 30;

    /// <summary>Maximum percentage difference in carbs allowed for a match (relative tolerance).</summary>
    [Range(MinCarbTolerance, MaxCarbTolerancePercent)]
    [JsonPropertyName("matchCarbTolerancePercent")]
    public int MatchCarbTolerancePercent { get; set; } = 20;

    /// <summary>Maximum absolute difference in carb grams allowed for a match.</summary>
    [Range(MinCarbTolerance, MaxCarbToleranceGrams)]
    [JsonPropertyName("matchCarbToleranceGrams")]
    public int MatchCarbToleranceGrams { get; set; } = 10;

    /// <summary>Whether to send notifications when matches are found or conflicts detected.</summary>
    [JsonPropertyName("enableMatchNotifications")]
    public bool EnableMatchNotifications { get; set; } = true;
}
