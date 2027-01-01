using System.Text.Json.Serialization;
using NJsonSchema.Annotations;
using Nocturne.Core.Constants;
using Nocturne.Core.Models.Projections;

namespace Nocturne.Core.Models.V4;

/// <summary>
/// Continuous glucose monitor (CGM) reading representing a single sensor glucose value.
/// </summary>
/// <remarks>
/// <para>
/// This is the V4 equivalent of the legacy <see cref="Entry"/> model. Each CGM reading is
/// stored as its own record rather than being multiplexed through the entries collection.
/// </para>
/// <para>
/// <see cref="Mmol"/> is computed from <see cref="Mgdl"/> using
/// <see cref="GlucoseConstants.MgdlPerMmol"/>. <see cref="Trend"/> is computed from
/// <see cref="Direction"/>.
/// </para>
/// </remarks>
/// <seealso cref="Entry"/>
/// <seealso cref="IV4Record"/>
/// <seealso cref="GlucoseDirection"/>
/// <seealso cref="GlucoseTrend"/>
/// <seealso cref="MeterGlucose"/>
/// <seealso cref="BGCheck"/>
[JsonSchemaFlatten]
public class SensorGlucose : V4RecordBase, IDeviceAttributed, IPersonEditable, IPartlyMarkedEdits
{
    /// <inheritdoc />
    [JsonIgnore]
    public string[]? EditedFields { get; set; }

    /// <summary>
    /// FK to the patient's registered CGM device (null if not yet resolved)
    /// </summary>
    public Guid? PatientDeviceId { get; set; }

    /// <summary>
    /// Stable per-source identifier. Records matched on (DataSource, SyncIdentifier) are updated in
    /// place on re-import (unlike the insert-only <see cref="LegacyId"/>), so a re-corrected timestamp
    /// moves the existing row instead of duplicating it.
    /// </summary>
    public string? SyncIdentifier { get; set; }

    /// <summary>
    /// The <c>_id</c> this reading is served under on the legacy APIs and in realtime events.
    /// </summary>
    /// <remarks>
    /// <see cref="V4RecordBase.Id"/> and <see cref="V4RecordBase.LegacyId"/> are not what those
    /// surfaces carry: a legacy id that is not an ObjectId is hashed into one, so a client pairs a
    /// realtime event with a row it holds by this value.
    /// </remarks>
    public string LegacyApiId => MongoObjectId.Coerce(EntryProjection.ServedId(Id, LegacyId))!;

    /// <summary>
    /// Glucose value in mg/dL
    /// </summary>
    public double Mgdl { get; set; }

    /// <summary>
    /// Glucose value in mmol/L (computed from <see cref="Mgdl"/>).
    /// </summary>
    /// <remarks>
    /// The mg/dL value is the source of truth.
    /// </remarks>
    public double Mmol => Mgdl / GlucoseConstants.MgdlPerMmol;

    /// <summary>
    /// CGM trend arrow direction.
    /// </summary>
    /// <seealso cref="GlucoseDirection"/>
    /// <seealso cref="Trend"/>
    public GlucoseDirection? Direction { get; set; }

    /// <summary>
    /// Numeric trend value computed from <see cref="Direction"/> via <see cref="DirectionExtensions.ToTrendNumber"/>.
    /// </summary>
    /// <remarks>
    /// Returns <c>null</c> when <see cref="Direction"/> is not set.
    /// </remarks>
    public GlucoseTrend? Trend => Direction is { } direction ? (GlucoseTrend)direction.ToDirection().ToTrendNumber() : null;

    /// <summary>
    /// Rate of glucose change in mg/dL per minute
    /// </summary>
    public double? TrendRate { get; set; }

    /// <summary>
    /// Signal noise level (0-4)
    /// </summary>
    public int? Noise { get; set; }

    /// <summary>
    /// Raw filtered sensor value (scaled ADC)
    /// </summary>
    public double? Filtered { get; set; }

    /// <summary>
    /// Raw unfiltered sensor value (scaled ADC)
    /// </summary>
    public double? Unfiltered { get; set; }

    /// <summary>
    /// Glucose delta in mg/dL over the last 5 minutes
    /// </summary>
    public double? Delta { get; set; }

    /// <summary>
    /// Received signal strength the uploader reported for the reading
    /// </summary>
    /// <remarks>
    /// Omitted when null: the generated Java SDK rejects fields it does not know, so a client built
    /// before this field existed would fail to parse every response that carried it.
    /// </remarks>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Rssi { get; set; }

    /// <summary>
    /// Whether the sensor trusted the value. Omitted when null, like <see cref="Rssi"/>.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SensorGlucoseQuality? Quality { get; set; }

    /// <summary>
    /// The vendor's raw state behind <see cref="Quality"/>, e.g. <c>G7:Errors/info2</c>, so nothing
    /// is lost in the mapping. Omitted when null, like <see cref="Rssi"/>.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SensorStatus { get; set; }

    /// <summary>
    /// Set when glucose was past what the sensor can measure, so <see cref="Mgdl"/> is a stand-in and not a
    /// measurement. Null when the source did not say. Omitted when null, like <see cref="Rssi"/>.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SensorRangeSide? OutsideSensorRange { get; set; }

    /// <summary>
    /// Whether this glucose value has been algorithmically smoothed or is raw sensor output.
    /// <c>null</c> when the uploader did not declare.
    /// </summary>
    public GlucoseProcessing? GlucoseProcessing { get; set; }

    /// <summary>
    /// Smoothed glucose value in mg/dL, when known.
    /// </summary>
    public double? SmoothedMgdl { get; set; }

    /// <summary>
    /// Smoothed glucose value in mmol/L (computed from <see cref="SmoothedMgdl"/>).
    /// </summary>
    public double? SmoothedMmol =>
        SmoothedMgdl.HasValue ? SmoothedMgdl.Value / GlucoseConstants.MgdlPerMmol : null;

    /// <summary>
    /// Unsmoothed (raw) glucose value in mg/dL, when known.
    /// </summary>
    public double? UnsmoothedMgdl { get; set; }

    /// <summary>
    /// Unsmoothed glucose value in mmol/L (computed from <see cref="UnsmoothedMgdl"/>).
    /// </summary>
    public double? UnsmoothedMmol =>
        UnsmoothedMgdl.HasValue ? UnsmoothedMgdl.Value / GlucoseConstants.MgdlPerMmol : null;

    /// <summary>
    /// What the sensor read, in mg/dL, when <see cref="Mgdl"/> is the smoothed value in its place: what a chart draws
    /// behind the line. <c>null</c> for a reading that has one value only, that shows another one than the smoothed, or
    /// whose two values are equal.
    /// </summary>
    public double? UnsmoothedBehindMgdl =>
        SmoothedMgdl == Mgdl && UnsmoothedMgdl != Mgdl ? UnsmoothedMgdl : null;
}
