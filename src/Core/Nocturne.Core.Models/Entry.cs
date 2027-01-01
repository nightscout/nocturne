using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Nocturne.Core.Models.Attributes;
using Nocturne.Core.Models.Serializers;

namespace Nocturne.Core.Models;

/// <summary>
/// Entry for glucose readings, similar to the legacy sgv collection.
/// </summary>
/// <remarks>
/// Follows the mills-first timestamp pattern: <see cref="Mills"/> is the source of truth.
/// <see cref="Date"/> and <see cref="DateString"/> are computed properties that derive from Mills
/// (or fall back to each other when Mills is not set). All three properties are mutually computed
/// to ensure consistency regardless of which field the client provides.
/// </remarks>
/// <seealso cref="ProcessableDocumentBase"/>
/// <seealso cref="Treatment"/>
/// <seealso cref="DeviceStatus"/>
/// <seealso cref="Direction"/>
public class Entry : ProcessableDocumentBase
{
    /// <summary>
    /// MongoDB ObjectId
    /// </summary>
    [JsonPropertyName("_id")]
    [JsonConverter(typeof(ObjectIdJsonConverter))]
    public override string? Id { get => _id; set => _id = LegacyIdCase.Stored(value); }

    private string? _id;

    /// <summary>
    /// Time in milliseconds since the Unix epoch
    /// If not set but DateString is available, will be calculated from DateString
    /// Nightscout returns both "date" and "mills" on GET requests (same value).
    /// </summary>
    [JsonPropertyName("mills")]
    public override long Mills
    {
        get
        {
            if (_mills != 0)
                return _mills;

            // Nightscout returns "date" (Unix ms) as the primary timestamp on entries.
            // "mills" is only added by some clients, so fall back to "date" first.
            if (_dateMills != 0)
                return _dateMills;

            // If mills is not set but date is available, calculate it
            if (_date.HasValue)
            {
                return ((DateTimeOffset)DateTime.SpecifyKind(_date.Value, DateTimeKind.Utc))
                    .ToUnixTimeMilliseconds();
            }

            // If mills is not set but dateString is available, calculate it
            if (UploaderTimestamp.TryParse(_dateString, out var parsedDate))
                return parsedDate.ToUnixTimeMilliseconds();

            return _mills;
        }
        set => _mills = value;
    }
    private long _mills;

    /// <summary>
    /// Captures the Nightscout "date" field (Unix milliseconds).
    /// Nightscout entries use "date" as their primary timestamp; "mills" is not always present.
    /// </summary>
    [JsonPropertyName("date")]
    [JsonConverter(typeof(FlexibleMillsConverter))]
    public long DateMills
    {
        // Nightscout emits "date" and "mills" with the same value on every entry it returns, and
        // AAPS reads "date" alone with no fallback to either sibling. An entry that reached us with
        // only "mills" set would otherwise serialise as date: 0 and land in AAPS at the epoch.
        get => _dateMills != 0 ? _dateMills : Mills;
        set => _dateMills = value;
    }
    private long _dateMills;

    /// <summary>
    /// Date and time when this glucose reading was taken.
    /// If not set but Mills or DateString is available, will be calculated.
    /// </summary>
    [JsonIgnore]
    public DateTime? Date
    {
        get
        {
            // If date is not set but we have mills, calculate it
            if (_date == null && _mills > 0)
            {
                return RepresentableInstant.Of(_mills);
            }
            // If date is not set but we have dateString, parse it
            if (_date == null && UploaderTimestamp.TryParse(_dateString, out var parsedDate))
                return parsedDate.UtcDateTime;
            return _date;
        }
        set => _date = value;
    }
    private DateTime? _date;

    /// <summary>
    /// Date and time as an ISO 8601 string
    /// If not set but Date or Mills is available, will be calculated
    /// </summary>
    [JsonPropertyName("dateString")]
    [JsonConverter(typeof(FlexibleStringConverter))]
    public string? DateString
    {
        get
        {
            // If dateString is not set but we have date, format it
            if (string.IsNullOrEmpty(_dateString) && _date.HasValue)
            {
                return IsoTimestamp.Format(_date.Value);
            }
            // If dateString is not set but we have mills, format it
            if (string.IsNullOrEmpty(_dateString) && _mills > 0 && RepresentableInstant.Of(_mills) is { } at)
            {
                return IsoTimestamp.Format(at);
            }
            return _dateString;
        }
        set => _dateString = value;
    }
    private string? _dateString;

    /// <summary>
    /// Glucose value in mg/dL
    /// </summary>
    [JsonPropertyName("mgdl")]
    public double Mgdl { get; set; }

    /// <summary>
    /// Meter blood glucose in mg/dL
    /// </summary>
    [JsonPropertyName("mbg")]
    [JsonConverter(typeof(FlexibleNullableDoubleConverter))]
    public double? Mbg { get; set; }

    /// <summary>
    /// Glucose value in mmol/L
    /// </summary>
    [JsonPropertyName("mmol")]
    public double? Mmol { get; set; }

    /// <summary>
    /// Sensor glucose value in mg/dL
    /// </summary>
    [JsonPropertyName("sgv")]
    [JsonConverter(typeof(FlexibleNullableDoubleConverter))]
    public double? Sgv { get; set; }

    /// <summary>
    /// The glucose value in mg/dL: <see cref="Mgdl"/> when set, else <see cref="Sgv"/>, else 0. Mgdl wins
    /// because it is the canonical mg/dL value and <c>sgv</c> is the legacy wire field.
    /// </summary>
    public double GlucoseMgdl() => Mgdl != 0 ? Mgdl : Sgv ?? 0;

    /// <summary>Whether <see cref="GlucoseMgdl"/> is a glucose value: an upload without one is stored as 0.</summary>
    public bool HasGlucose() => GlucoseMgdl() > 0;

    /// <summary>
    /// Direction of glucose trend as string for legacy compatibility
    /// Common values: Flat, SingleUp, DoubleUp, SingleDown, DoubleDown, FortyFiveUp, FortyFiveDown
    /// </summary>
    [JsonPropertyName("direction")]
    [JsonConverter(typeof(FlexibleDirectionConverter))]
    public string? Direction { get; set; }

    /// <summary>
    /// Dexcom trend number, on the same scale as the direction names: 0=NONE, 1=DoubleUp, 2=SingleUp,
    /// 3=FortyFiveUp, 4=Flat, 5=FortyFiveDown, 6=SingleDown, 7=DoubleDown, 8=NOT COMPUTABLE,
    /// 9=RATE OUT OF RANGE.
    /// </summary>
    [JsonPropertyName("trend")]
    [JsonConverter(typeof(FlexibleTrendConverter))]
    public int? Trend { get; set; }

    /// <summary>
    /// Rate of glucose change in mg/dL per minute
    /// Positive values indicate rising glucose, negative values indicate falling
    /// </summary>
    [JsonPropertyName("trendRate")]
    public double? TrendRate { get; set; }

    [JsonPropertyName("isCalibration")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? IsCalibration { get; set; }

    /// <summary>The sensor glucose in mg/dL that AAPS paired a calibration with, its <c>mbg</c> being the meter's.</summary>
    [JsonPropertyName("sensorMgdlAtPairing")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonConverter(typeof(FlexibleNullableDoubleConverter))]
    public double? SensorMgdlAtPairing { get; set; }

    /// <summary>
    /// Direction as a strongly-typed enum value
    /// </summary>
    [JsonIgnore]
    public Models.Direction DirectionEnum => DirectionExtensions.Parse(Direction);

    /// <summary>
    /// Entry type (e.g., "sgv", "cal", "mbg")
    /// </summary>
    [JsonPropertyName("type")]
    [JsonConverter(typeof(StringOrMissingConverter))]
    public string Type
    {
        get => _type;
        set => _type = value ?? "sgv";
    }
    private string _type = "sgv";

    [JsonPropertyName("device")]
    [JsonConverter(typeof(FlexibleStringConverter))]
    public string? Device { get; set; }

    [JsonPropertyName("notes")]
    [JsonConverter(typeof(FlexibleStringConverter))]
    public string? Notes { get; set; }

    /// <summary>
    /// Delta (change) from the previous reading
    /// </summary>
    [JsonPropertyName("delta")]
    public double? Delta { get; set; }

    [JsonPropertyName("scaled")]
    public object? Scaled { get; set; }

    /// <summary>
    /// System time when the entry was processed.
    /// </summary>
    [JsonPropertyName("sysTime")]
    [JsonConverter(typeof(FlexibleStringConverter))]
    public string? SysTime { get; set; }

    /// <summary>
    /// UTC offset information
    /// </summary>
    [JsonPropertyName("utcOffset")]
    public override int? UtcOffset { get; set; }

    /// <summary>
    /// Noise level (0-4)
    /// </summary>
    [JsonPropertyName("noise")]
    [JsonConverter(typeof(FlexibleNullableIntConverter))]
    public int? Noise { get; set; }

    /// <summary>
    /// Whether this entry has been filtered.
    /// Nightscout only includes this field when it has a value.
    /// </summary>
    [JsonPropertyName("filtered")]
    public double? Filtered { get; set; }

    /// <summary>
    /// Unfiltered value.
    /// Nightscout only includes this field when it has a value.
    /// </summary>
    [JsonPropertyName("unfiltered")]
    public double? Unfiltered { get; set; }

    /// <summary>
    /// RSSI signal strength
    /// </summary>
    [JsonPropertyName("rssi")]
    public int? Rssi { get; set; }

    /// <summary>
    /// The sensor's verdict on the reading, as an uploader that knows <see cref="V4.SensorGlucose.Quality"/> sends it.
    /// Not a Nightscout field; an <c>sgv</c> carries it like any other key.
    /// </summary>
    [JsonPropertyName("quality")]
    [JsonConverter(typeof(FlexibleStringConverter))]
    public string? Quality { get; set; }

    /// <summary>The vendor's raw state behind <see cref="Quality"/>.</summary>
    [JsonPropertyName("sensorStatus")]
    [JsonConverter(typeof(FlexibleStringConverter))]
    public string? SensorStatus { get; set; }

    /// <summary>
    /// The <see cref="V4.SensorGlucose.OutsideSensorRange"/> of an <c>sgv</c>. Not a Nightscout field; an
    /// <c>sgv</c> carries it like any other key.
    /// </summary>
    [JsonPropertyName("outsideSensorRange")]
    [JsonConverter(typeof(FlexibleStringConverter))]
    public string? OutsideSensorRange { get; set; }

    /// <summary>
    /// The <see cref="V4.SensorGlucose.UnsmoothedBehindMgdl"/> of a stored <c>sgv</c>, for the live event that the web app
    /// draws from. It cannot be read from JSON, so no upload sets it.
    /// </summary>
    [JsonPropertyName("unsmoothedBehindMgdl")]
    [NocturneOnly]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? UnsmoothedBehindMgdl { get; internal set; }

    [JsonPropertyName("slope")]
    public double? Slope { get; set; }

    [JsonPropertyName("intercept")]
    public double? Intercept { get; set; }

    [JsonPropertyName("scale")]
    public double? Scale { get; set; }

    [JsonPropertyName("created_at")]
    public override string? CreatedAt { get; set; }

    /// <summary>
    /// Whether <see cref="CreatedAt"/> is part of the stored document: a v3 write stamps it from
    /// <c>date</c>, as Nightscout's api3 does, and a stored entry read back carries it. A v1 write
    /// normalises <see cref="CreatedAt"/> in memory only, and stores none.
    /// </summary>
    [JsonIgnore]
    public bool CreatedAtIsStored { get; set; }

    [JsonPropertyName("modified_at")]
    public DateTime? ModifiedAt { get; set; }

    /// <summary>
    /// Data source identifier indicating where this entry originated from.
    /// Use constants from <see cref="Core.Constants.DataSources"/> for consistent values.
    /// </summary>
    /// <example>
    /// Common values: "demo-service", "dexcom-connector", "manual", "mongodb-import", "nightscout-api-import"
    /// </example>
    [JsonPropertyName("data_source")]
    [NocturneOnly]
    public string? DataSource { get; set; }

    /// <summary>
    /// The id of the stored record, by which the server orders readings of one time. <see cref="Id"/>
    /// can be the uploader's, which gives no order. It cannot be read from JSON, so no upload sets it.
    /// </summary>
    [JsonPropertyName("recordId")]
    [NocturneOnly]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? RecordId { get; internal set; }

    [JsonPropertyName("meta")]
    [NocturneOnly]
    public Dictionary<string, object>? Meta { get; set; }

    [JsonPropertyName("app")]
    [JsonConverter(typeof(FlexibleStringConverter))]
    public string? App { get; set; }

    /// <summary>
    /// Glucose units (e.g., "mg/dl", "mmol"). V3 compatibility field.
    /// </summary>
    [JsonPropertyName("units")]
    [JsonConverter(typeof(FlexibleStringConverter))]
    public string? Units { get; set; }

    /// <summary>
    /// Whether this entry is valid. V3 compatibility field.
    /// </summary>
    [JsonPropertyName("isValid")]
    public bool? IsValid { get; set; }

    /// <summary>
    /// Whether this entry is read-only. V3 compatibility field.
    /// </summary>
    [JsonPropertyName("isReadOnly")]
    public bool? IsReadOnly { get; set; }

    /// <summary>
    /// V3 API identifier - alias for <see cref="ProcessableDocumentBase.Id"/>.
    /// </summary>
    [JsonPropertyName("identifier")]
    [JsonConverter(typeof(ObjectIdJsonConverter))]
    public string? Identifier => Id;

    /// <summary>
    /// Server-modified timestamp (Unix milliseconds). V3 compatibility field.
    /// Falls back to <see cref="FallbackTimestampMills"/>; see <see cref="V3Timestamps"/> for
    /// why it may never serialize as null.
    /// </summary>
    private long? _srvModified;

    [JsonPropertyName("srvModified")]
    [JsonConverter(typeof(FlexibleNullableLongConverter))]
    public long? SrvModified
    {
        get => _srvModified ?? FallbackTimestampMills();
        set => _srvModified = value;
    }

    /// <summary>
    /// Server-created timestamp (Unix milliseconds). V3 compatibility field.
    /// </summary>
    private long? _srvCreated;

    [JsonPropertyName("srvCreated")]
    [JsonConverter(typeof(FlexibleNullableLongConverter))]
    public long? SrvCreated
    {
        get => _srvCreated ?? FallbackTimestampMills();
        set => _srvCreated = value;
    }

    /// <summary>
    /// Resolves the V3 compatibility timestamps: Mills, then <c>created_at</c>. Mills already
    /// resolves <c>date</c> and <c>dateString</c>; <c>created_at</c> is the only timestamp it
    /// does not reach.
    /// </summary>
    private long? FallbackTimestampMills() => V3Timestamps.Resolve(Mills, CreatedAt);

    /// <summary>
    /// Subject identifier. V3 compatibility field.
    /// </summary>
    [JsonPropertyName("subject")]
    [JsonConverter(typeof(FlexibleStringConverter))]
    public string? Subject { get; set; }

    /// <summary>
    /// Why an uploaded entry was not stored, which only the v1 reply to its upload serves; null for every other entry.
    /// </summary>
    [JsonIgnore]
    public string? Refusal { get; set; }

    /// <summary>
    /// Catches unknown JSON fields during v1/v3 deserialization so they survive round-trip
    /// through the API (e.g. <c>glucoseProcessing</c>, <c>smoothedMgdl</c>).
    /// </summary>
    [System.Text.Json.Serialization.JsonExtensionData]
    public Dictionary<string, object>? AdditionalProperties { get; set; }
}
