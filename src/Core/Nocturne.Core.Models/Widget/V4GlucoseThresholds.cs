using System.Text.Json.Serialization;

namespace Nocturne.Core.Models.Widget;

/// <summary>
/// The glucose bounds, in mg/dL, that a summary's current reading was classified against. A reading of exactly a bound
/// can be on either side of it, as the alert rules have it. The status of the reading tells which.
/// </summary>
public class V4GlucoseThresholds
{
    /// <summary>Below this a reading is <see cref="V4.GlucoseStatus.UrgentLow"/>.</summary>
    [JsonPropertyName("urgentLow")]
    public double UrgentLow { get; set; }

    /// <summary>Below this a reading is <see cref="V4.GlucoseStatus.Low"/>: the bottom of the target range.</summary>
    [JsonPropertyName("low")]
    public double Low { get; set; }

    /// <summary>Above this a reading is <see cref="V4.GlucoseStatus.High"/>: the top of the target range.</summary>
    [JsonPropertyName("high")]
    public double High { get; set; }

    /// <summary>Above this a reading is <see cref="V4.GlucoseStatus.UrgentHigh"/>.</summary>
    [JsonPropertyName("urgentHigh")]
    public double UrgentHigh { get; set; }
}
