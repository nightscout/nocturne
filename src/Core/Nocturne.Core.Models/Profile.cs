using System.Text.Json;
using System.Text.Json.Serialization;
using Nocturne.Core.Models.Serializers;
using Nocturne.Core.Models.Attributes;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Models;

/// <summary>
/// Nightscout profile record for the API.
/// Compatible with the legacy Nightscout profiles collection.
/// A profile record contains a named store of basal rates, carb ratios, insulin sensitivities,
/// and target ranges. Multiple named profiles can be stored in a single record via <see cref="Store"/>.
/// </summary>
/// <seealso cref="ProfileData"/>
/// <seealso cref="TimeValue"/>
/// <seealso cref="LoopProfileSettings"/>
public class Profile
{
    /// <summary>
    /// MongoDB ObjectId, or a uuid in lower case (<see cref="LegacyIdCase.Stored"/>).
    /// </summary>
    /// <remarks>
    /// NIGHTSCOUT-COMPAT: Nightscout 15.0.9 keeps the <c>_id</c> as sent, so it holds one profile document for each
    /// case of one uuid. This is one document, as every other record type's uuid id is.
    /// </remarks>
    [JsonPropertyName("_id")]
    public string? Id { get => _id; set => _id = LegacyIdCase.Stored(value); }

    private string? _id;

    /// <summary>
    /// Name of the default profile in the store
    /// </summary>
    [JsonPropertyName("defaultProfile")]
    public string DefaultProfile { get; set; } = "Default";

    /// <summary>
    /// When the document applies from, as the client sent it; null when it sent none.
    /// </summary>
    [JsonPropertyName("startDate")]
    public string? StartDate { get; set; }

    /// <summary>
    /// Time in milliseconds since the Unix epoch
    /// Nightscout may send this as either a number or a string
    /// </summary>
    [JsonPropertyName("mills")]
    [JsonConverter(typeof(FlexibleMillsConverter))]
    public long Mills { get; set; }

    /// <summary>
    /// Server-modified timestamp (Unix milliseconds). V3 compatibility field.
    /// Falls back to <see cref="FallbackTimestampMills"/> — profiles are often uploaded
    /// without mills.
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

    private long? FallbackTimestampMills() =>
        V3Timestamps.Resolve(Mills, StartDate, CreatedAt);

    private string? _createdAt;

    [JsonPropertyName("created_at")]
    public string? CreatedAt
    {
        get => _createdAt;
        set => (_createdAt, CreatedAtIsFilled) = (value, false);
    }

    /// <summary>Whether <see cref="CreatedAt"/> is the server's own time, set for a document that carried none.</summary>
    [JsonIgnore]
    public bool CreatedAtIsFilled { get; private set; }

    /// <summary>Gives a document that carried no <c>created_at</c> the server's <paramref name="time"/>.</summary>
    public void FillCreatedAt(DateTime time) =>
        (_createdAt, CreatedAtIsFilled) = (IsoTimestamp.Format(time), true);

    /// <summary>
    /// <c>false</c> on a deleted document, which a v3 history read still returns so a syncing client
    /// learns of the delete; unset on a live one, as Nightscout leaves it.
    /// </summary>
    [JsonPropertyName("isValid")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? IsValid { get; set; }

    /// <summary>The application that uploaded the document, served as uploaded; null when it sent none.</summary>
    [JsonPropertyName("app")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? App { get; set; }

    /// <summary>The document's time in Unix milliseconds, served as uploaded; null when it sent none.</summary>
    [JsonPropertyName("date")]
    [JsonConverter(typeof(FlexibleNullableMillsConverter))]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? Date { get; set; }

    /// <summary>The uploader's UTC offset in minutes, served as uploaded; null when it sent none.</summary>
    [JsonPropertyName("utcOffset")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? UtcOffset { get; set; }

    /// <summary>
    /// Units used for blood glucose values (mg/dL or mmol/L)
    /// </summary>
    [JsonPropertyName("units")]
    public string Units { get; set; } = "mg/dL";

    [JsonPropertyName("store")]
    public Dictionary<string, ProfileData> Store { get; set; } = new();

    /// <summary>
    /// Who entered this profile (e.g., "Loop")
    /// Required for Nightscout compatibility
    /// </summary>
    [JsonPropertyName("enteredBy")]
    public string? EnteredBy { get; set; }

    /// <summary>
    /// The connector that published this profile, one of <see cref="Core.Constants.DataSources"/>, stored on the
    /// rows it decomposes into and read by the events that follow its write.
    /// </summary>
    /// <remarks>
    /// Never read from a body: the setter is not public, so the member matches its key and skips the value, and
    /// only <see cref="PublishedBy"/> sets it. An uploader or an imported document cannot name the connector its
    /// rows belong to.
    /// </remarks>
    [JsonPropertyName("data_source")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [NocturneOnly]
    public string? DataSource { get; private set; }

    /// <summary>Sets <see cref="DataSource"/> on a profile a connector publishes in-process.</summary>
    public void PublishedBy(string? source) => DataSource = source;

    /// <summary>
    /// Loop-specific settings for this profile.
    /// This is critical for Loop compatibility - contains device tokens, dosing settings,
    /// override presets, and schedule overrides.
    /// </summary>
    [JsonPropertyName("loopSettings")]
    public LoopProfileSettings? LoopSettings { get; set; }

    /// <summary>
    /// The APNs environment the uploading Loop build registered its device token with: <c>true</c>
    /// for production (TestFlight, App Store), <c>false</c> for sandbox (Xcode). Unset when the
    /// uploader did not say, so Loop pushes fall back to the configured environment.
    /// </summary>
    [JsonPropertyName("isAPNSProduction")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? IsAPNSProduction { get; set; }

    /// <summary>
    /// APNs device token Trio uploads at the top level of its profile, which caregiver apps read to
    /// send it remote commands. Loop sends its token in <see cref="LoopSettings"/> instead.
    /// </summary>
    [JsonPropertyName("deviceToken")]
    [JsonConverter(typeof(FlexibleStringConverter))]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DeviceToken { get; set; }

    /// <summary>Bundle identifier of the Trio build that registered <see cref="DeviceToken"/>.</summary>
    [JsonPropertyName("bundleIdentifier")]
    [JsonConverter(typeof(FlexibleStringConverter))]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BundleIdentifier { get; set; }

    /// <summary>Apple developer team ID of the Trio build that registered <see cref="DeviceToken"/>.</summary>
    [JsonPropertyName("teamID")]
    [JsonConverter(typeof(FlexibleStringConverter))]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TeamId { get; set; }

    /// <summary>When the uploading Trio build expires, served as uploaded.</summary>
    [JsonPropertyName("expirationDate")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? ExpirationDate { get; set; }

    /// <summary>Trio's override presets, which caregiver apps offer as remote overrides; served as uploaded.</summary>
    [JsonPropertyName("overridePresets")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? OverridePresets { get; set; }

    /// <summary>The remote command types the uploading build accepts; served as uploaded.</summary>
    [JsonPropertyName("remoteCommands")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? RemoteCommands { get; set; }

    /// <summary>The values a remote profile editor may offer; served as uploaded.</summary>
    [JsonPropertyName("profileEditLimits")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? ProfileEditLimits { get; set; }

    /// <summary>The weekly profile starts the uploader runs; served as uploaded.</summary>
    [JsonPropertyName("scheduledSwitches")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? ScheduledSwitches { get; set; }

    /// <summary>The uploader's fingerprint of <see cref="ScheduledSwitches"/>, which a remote edit names.</summary>
    [JsonPropertyName("scheduledSwitchesFingerprint")]
    [JsonConverter(typeof(FlexibleStringConverter))]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ScheduledSwitchesFingerprint { get; set; }

    /// <summary>The uploader's fingerprint of each store entry, by profile name, which a remote edit names.</summary>
    [JsonPropertyName("profileFingerprints")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? ProfileFingerprints { get; set; }

    /// <summary>NSClient's own id for the document, served as uploaded, which Nightscout's socket <c>dbAdd</c> finds a re-sent profile by.</summary>
    [JsonPropertyName("NSCLIENT_ID")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? NsClientId { get; set; }

    /// <summary>
    /// The top-level fields the document carried that no property here names, served as uploaded, so a field
    /// an uploader adds (Trio's <c>watchDeviceToken</c>) comes back without a change here.
    /// </summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }

    /// <summary>
    /// This document without the fields that name the phone a remote command goes to. The fields no property
    /// names are left out whole, since any of them can hold a token (Trio's <c>watchDeviceToken</c>).
    /// </summary>
    public Profile WithoutPushTarget()
    {
        if (this is { LoopSettings: null, DeviceToken: null, BundleIdentifier: null, TeamId: null, ExtensionData: null })
            return this;

        var copy = (Profile)MemberwiseClone();
        copy.LoopSettings = LoopSettings?.WithoutPushTarget();
        copy.DeviceToken = null;
        copy.BundleIdentifier = null;
        copy.TeamId = null;
        copy.ExtensionData = null;
        return copy;
    }

    /// <summary>
    /// Whether this profile is managed by an external service (e.g. Glooko)
    /// </summary>
    [NocturneOnly]
    public bool IsExternallyManaged { get; set; }

    /// <summary>
    /// Whether this profile was converted on the fly from legacy format
    /// </summary>
    [JsonIgnore]
    public bool ConvertedOnTheFly { get; set; }
}

/// <summary>
/// Data for a specific named profile within a profile record
/// </summary>
public class ProfileData
{
    /// <summary>
    /// Duration of insulin action in hours; null when the profile does not set one
    /// </summary>
    [JsonPropertyName("dia")]
    [JsonConverter(typeof(FlexibleNullableDoubleConverter))]
    public double? Dia { get; set; }

    /// <summary>
    /// Carbs absorption rate in grams per hour; null when the profile does not set one
    /// </summary>
    [JsonPropertyName("carbs_hr")]
    [JsonConverter(typeof(FlexibleNullableIntConverter))]
    public int? CarbsHr { get; set; }

    /// <summary>
    /// Carb absorption delay in minutes; null (and left out) when nothing sets one, as on a projected profile
    /// </summary>
    [JsonPropertyName("delay")]
    [JsonConverter(typeof(FlexibleNullableIntConverter))]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Delay { get; set; } = 20;

    [JsonPropertyName("timezone")]
    public string? Timezone { get; set; }

    /// <summary>
    /// Units used for blood glucose values
    /// </summary>
    [JsonPropertyName("units")]
    public string? Units { get; set; }

    /// <summary>
    /// Whether to use GI-specific carb values
    /// </summary>
    [JsonPropertyName("perGIvalues")]
    public bool? PerGIValues { get; set; }

    /// <summary>
    /// Carbs absorption rate for high GI foods
    /// </summary>
    [JsonPropertyName("carbs_hr_high")]
    [JsonConverter(typeof(FlexibleNullableIntConverter))]
    public int? CarbsHrHigh { get; set; }

    /// <summary>
    /// Carbs absorption rate for medium GI foods
    /// </summary>
    [JsonPropertyName("carbs_hr_medium")]
    [JsonConverter(typeof(FlexibleNullableIntConverter))]
    public int? CarbsHrMedium { get; set; }

    /// <summary>
    /// Carbs absorption rate for low GI foods
    /// </summary>
    [JsonPropertyName("carbs_hr_low")]
    [JsonConverter(typeof(FlexibleNullableIntConverter))]
    public int? CarbsHrLow { get; set; }

    /// <summary>
    /// Delay for high GI carbs
    /// </summary>
    [JsonPropertyName("delay_high")]
    [JsonConverter(typeof(FlexibleNullableIntConverter))]
    public int? DelayHigh { get; set; }

    /// <summary>
    /// Delay for medium GI carbs
    /// </summary>
    [JsonPropertyName("delay_medium")]
    [JsonConverter(typeof(FlexibleNullableIntConverter))]
    public int? DelayMedium { get; set; }

    /// <summary>
    /// Delay for low GI carbs
    /// </summary>
    [JsonPropertyName("delay_low")]
    [JsonConverter(typeof(FlexibleNullableIntConverter))]
    public int? DelayLow { get; set; }

    /// <summary>
    /// Basal rates throughout the day
    /// </summary>
    [JsonPropertyName("basal")]
    public List<TimeValue> Basal { get; set; } = new();

    /// <summary>
    /// Carb ratios throughout the day
    /// </summary>
    [JsonPropertyName("carbratio")]
    public List<TimeValue> CarbRatio { get; set; } = new();

    /// <summary>
    /// Insulin sensitivity factors throughout the day
    /// </summary>
    [JsonPropertyName("sens")]
    public List<TimeValue> Sens { get; set; } = new();

    /// <summary>
    /// Low blood glucose targets throughout the day
    /// </summary>
    [JsonPropertyName("target_low")]
    public List<TimeValue> TargetLow { get; set; } = new();

    /// <summary>
    /// High blood glucose targets throughout the day
    /// </summary>
    [JsonPropertyName("target_high")]
    public List<TimeValue> TargetHigh { get; set; } = new();

    /// <summary>
    /// Whether this profile was converted on the fly from legacy format
    /// </summary>
    [JsonIgnore]
    public bool ConvertedOnTheFly { get; set; }
}

/// <summary>
/// Time-based value used in profiles (e.g., basal rates, carb ratios)
/// </summary>
public class TimeValue
{
    /// <summary>
    /// Time in HH:mm format (e.g., "06:00")
    /// </summary>
    [JsonPropertyName("time")]
    public string Time { get; set; } = "00:00";

    [JsonPropertyName("value")]
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    [JsonConverter(typeof(FlexibleDoubleConverter))]
    public double Value { get; set; }

    /// <summary>
    /// Time converted to seconds since midnight for faster calculations.
    /// This property is included in JSON output for Nightscout compatibility.
    /// If not set, it will be calculated from Time property during serialization.
    /// </summary>
    [JsonPropertyName("timeAsSeconds")]
    [JsonConverter(typeof(FlexibleNullableIntConverter))]
    public int? TimeAsSeconds { get; set; }

    /// <summary>
    /// Populates <see cref="TimeAsSeconds"/> from <see cref="Time"/> if it has not already been set.
    /// </summary>
    /// <remarks>
    /// Call before serialization to ensure the <c>timeAsSeconds</c> field is included in the
    /// JSON output for Nightscout compatibility. This is a no-op if <see cref="TimeAsSeconds"/>
    /// already has a value.
    /// </remarks>
    public void EnsureTimeAsSeconds()
    {
        if (TimeAsSeconds.HasValue) return;

        if (ScheduleEntryTime.TryParseSeconds(Time, out var seconds))
        {
            TimeAsSeconds = seconds;
        }
    }
}
