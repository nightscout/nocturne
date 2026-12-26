using System.Text.Json.Serialization;

namespace Nocturne.Core.Models.V4;

/// <summary>
/// Which end of the range a sensor can measure its glucose is past: what a CGM shows as LOW or HIGH.
/// </summary>
/// <remarks>
/// The value beside it is a stand-in at the edge of the range or just past it, not a measurement. It still
/// counts wherever a value does: alerts, statistics and forecasts read it as before, so a low or high rule
/// fires on it. What is shown to a person changes: LOW or HIGH in place of the number, no flat arrow beside it
/// (it would say that glucose holds still, which the sensor cannot know), no change since such a reading (<c>CurrentGlucoseChange</c>), and a statistic or forecast computed over one is
/// marked as an estimate (<see cref="SensorRangeShare"/>, <c>ForecastEstimate</c>). It is stored only when the source said so, never
/// derived from a value, since one sensor's stand-in is another's measurement.
/// </remarks>
[JsonConverter(typeof(JsonStringEnumConverter<SensorRangeSide>))]
public enum SensorRangeSide
{
    /// <summary>Glucose is lower than the sensor can measure (LOW).</summary>
    Below,

    /// <summary>Glucose is higher than the sensor can measure (HIGH).</summary>
    Above,
}

public static class SensorRangeSideExtensions
{
    /// <summary>
    /// Whether a reading takes the place of the lowest or highest one found so far when both have the same value: when
    /// only it is a stand-in, since glucose was then past that value.
    /// </summary>
    public static bool WinsTieOver(this SensorRangeSide? candidate, SensorRangeSide? current) =>
        candidate is not null && current is null;

    /// <summary>The side of a lowest or highest value of <paramref name="readings"/>, by the same rule: a stand-in of that value before a measured one.</summary>
    public static SensorRangeSide? SideAt(this IEnumerable<SensorGlucose> readings, double mgdl) =>
        readings.FirstOrDefault(r => r.Mgdl == mgdl && r.OutsideSensorRange is not null)?.OutsideSensorRange;

    /// <summary>What a text the server writes says in place of the value, as the CGM shows it.</summary>
    public static string ToShownText(this SensorRangeSide side) => side switch
    {
        SensorRangeSide.Below => "LOW",
        SensorRangeSide.Above => "HIGH",
        _ => throw new ArgumentOutOfRangeException(nameof(side), side, null),
    };
}
