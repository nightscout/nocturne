using System.Text.Json.Serialization;

namespace Nocturne.Core.Models.V4;

/// <summary>
/// Which end of the range a sensor can measure its glucose is past: what a CGM shows as LOW or HIGH.
/// </summary>
/// <remarks>
/// The value beside it is a stand-in at the edge of the range or just past it, not a measurement. It still
/// counts wherever a value does: alerts, statistics and forecasts read it as before, so a low or high rule
/// fires on it. Only what is shown to a person changes: LOW or HIGH in place of the number, and no change
/// since such a reading (<c>CurrentGlucoseChange</c>). It is stored only when the source said so, never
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
