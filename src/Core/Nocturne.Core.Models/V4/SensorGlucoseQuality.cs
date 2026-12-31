using System.Text.Json.Serialization;

namespace Nocturne.Core.Models.V4;

/// <summary>
/// The uploader's verdict, from the sensor's own state, on whether a reading can be trusted.
/// </summary>
/// <remarks>
/// <c>null</c> means the uploader did not report one, and the reading is used as before. The vendor's
/// own state is kept beside it in <see cref="SensorGlucose.SensorStatus"/>. <see cref="Invalid"/>
/// readings are stored and returned on v4, marked; statistics and the v1/v3 reads leave them out, and
/// alerts read them as readings with no value (<see cref="SensorGlucoseQualityRules"/>).
/// </remarks>
[JsonConverter(typeof(JsonStringEnumConverter<SensorGlucoseQuality>))]
public enum SensorGlucoseQuality
{
    /// <summary>
    /// The sensor reported the reading as reliable, even if it held back a trend or a prediction
    /// (a Dexcom G7 reading whose secondary state is not 15).
    /// </summary>
    Valid,

    /// <summary>The sensor kept the value but flagged it as less reliable than usual.</summary>
    Uncertain,

    /// <summary>
    /// The sensor marked the value as not glucose, e.g. a Dexcom G7 <c>Errors</c> state. A reader
    /// that reports warm-up or a failed sensor with a value sends this, with the state in
    /// <see cref="SensorGlucose.SensorStatus"/>.
    /// </summary>
    Invalid,
}

/// <summary>
/// Which readings each reader uses, by <see cref="SensorGlucose.Quality"/>. The query forms are in
/// Infrastructure (<c>SensorGlucoseQueryExtensions</c>) and must agree with these.
/// </summary>
public static class SensorGlucoseQualityRules
{
    /// <summary>
    /// False for <see cref="SensorGlucoseQuality.Invalid"/>: the sensor itself said the value is not
    /// glucose. The v1/v3 reads, which cannot show the flag, never serve an untrusted reading.
    /// </summary>
    public static bool IsTrusted(this SensorGlucose reading) =>
        reading.Quality != SensorGlucoseQuality.Invalid;

    /// <summary>
    /// Whether statistics and reports use the reading. Leaving one without a value out turns the time into
    /// missing data, so time in range treats it as uncovered time rather than time out of range.
    /// </summary>
    /// <remarks>
    /// Only the reading's own state decides it. Time a user or a detector marked as a data exclusion
    /// (<see cref="StateSpanCategory.DataExclusion"/>) is left out by the readers, which hold the
    /// spans (<c>StatisticsExclusions</c>, in Infrastructure).
    /// </remarks>
    public static bool CountsInStatistics(this SensorGlucose reading) => reading.HasUsableValue();

    /// <summary>
    /// Whether the reading has a value to show or to count: above zero and no more than glucose can be
    /// (<see cref="ValueLimits.GlucoseMgdl"/>). A reading without one is the sensor's no-value
    /// state, stored as 0: signal loss and staleness measure from the last reading that has one.
    /// </summary>
    public static bool HasUsableValue(this SensorGlucose reading) =>
        reading.Mgdl is > 0 and <= ValueLimits.GlucoseMgdl && reading.IsTrusted();

    /// <summary>The stored form of <see cref="SensorGlucoseQuality.Invalid"/>, for query filters.</summary>
    public const string InvalidStored = nameof(SensorGlucoseQuality.Invalid);
}
