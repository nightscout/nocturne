using System.Text.Json.Serialization;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Models.Widget;

/// <summary>What stands behind an insulin or carbs on board figure.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<OnBoardSource>))]
public enum OnBoardSource
{
    /// <summary>An automated insulin delivery system reported it: <see cref="V4OnBoardDetail.Algorithm"/>.</summary>
    Algorithm,

    /// <summary>The pump reported it.</summary>
    Pump,

    /// <summary>Nocturne calculated it from the treatments.</summary>
    Calculated,
}

/// <summary>Where an insulin or carbs on board figure came from and how long it holds.</summary>
public class V4OnBoardDetail
{
    [JsonPropertyName("source")]
    public OnBoardSource Source { get; set; }

    /// <summary>The algorithm that reported the figure. Null for any other source.</summary>
    [JsonPropertyName("algorithm")]
    public AidAlgorithm? Algorithm { get; set; }

    /// <summary>The device that uploaded the figure. Null for a calculated one, on a public share, and when the caller may not read devices.</summary>
    [JsonPropertyName("device")]
    public string? Device { get; set; }

    /// <summary>
    /// Basal part of the insulin on board, in units; negative below the schedule. Null for carbs, and when it is not known.
    /// </summary>
    [JsonPropertyName("basalIob")]
    public double? BasalIob { get; set; }

    /// <summary>
    /// Whether a calculated insulin on board counts an extended bolus as given at its start, because its parts or
    /// its length are not known. The figure is then too high early in that bolus and too low later. False for carbs.
    /// </summary>
    [JsonPropertyName("extendedBolusCountedWhole")]
    public bool ExtendedBolusCountedWhole { get; set; }

    /// <summary>
    /// The last instant the figure holds when nothing newer arrives, in milliseconds since Unix epoch by the
    /// server's clock. After it the figure is unknown.
    /// </summary>
    [JsonPropertyName("holdsUntilMills")]
    public long HoldsUntilMills { get; set; }
}
