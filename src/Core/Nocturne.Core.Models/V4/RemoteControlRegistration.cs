using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Nocturne.Core.Models.V4;

/// <summary>
/// What a caregiver app (LoopFollow, Loop Caregiver) needs to send remote commands to the app that
/// uploads for a person, and to offer its presets and profile edits: one per data source, replaced
/// whole by each write, so a new install or phone replaces the token of the old one.
/// </summary>
/// <remarks>
/// Trio and Loop upload these fields at the top level of the Nightscout profile document, where
/// followers read them (<see cref="ProfileUploaderFields"/>). They describe the device that takes the
/// commands rather than a therapy profile, so they are kept apart from the profile rows and laid over
/// the newest profile document when it is read (<c>ProfileProjectionService</c>). The field names are
/// the ones followers read.
/// </remarks>
public class RemoteControlRegistration
{
    /// <summary>
    /// The uploader the registration belongs to; the key it is replaced and deleted by. Taken from the route, and
    /// matched exactly (case included), as a purge by source matches the data source of records.
    /// </summary>
    [JsonPropertyName("dataSource")]
    public string DataSource { get; set; } = string.Empty;

    [JsonPropertyName("device")]
    public string? Device { get; set; }

    [JsonPropertyName("app")]
    public string? App { get; set; }

    /// <summary>The APNs token a caregiver app pushes commands to. Empty while the uploader has none.</summary>
    [JsonPropertyName("deviceToken")]
    [Required(AllowEmptyStrings = true)]
    public required string DeviceToken { get; set; }

    /// <summary>The bundle identifier of the build that registered <see cref="DeviceToken"/>. Empty while unknown.</summary>
    [JsonPropertyName("bundleIdentifier")]
    [Required(AllowEmptyStrings = true)]
    public required string BundleIdentifier { get; set; }

    /// <summary>Whether <see cref="DeviceToken"/> belongs to the production APNs environment rather than the sandbox.</summary>
    [JsonPropertyName("isAPNSProduction")]
    [Required]
    public required bool IsAPNSProduction { get; set; }

    /// <summary>The Apple developer team of the build that registered <see cref="DeviceToken"/>.</summary>
    [JsonPropertyName("teamID")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TeamId { get; set; }

    /// <summary>When the uploading build stops working, written as Trio writes it.</summary>
    [JsonPropertyName("expirationDate")]
    [JsonConverter(typeof(IsoTimestampJsonConverter))]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? ExpirationDate { get; set; }

    /// <summary>The command types the uploader accepts. Strings, so a command a later build adds passes through.</summary>
    [JsonPropertyName("remoteCommands")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? RemoteCommands { get; set; }

    [JsonPropertyName("overridePresets")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<RemoteOverridePreset>? OverridePresets { get; set; }

    [JsonPropertyName("profileEditLimits")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ProfileEditLimits? ProfileEditLimits { get; set; }

    /// <summary>The weekly profile switches the uploader runs, which a caregiver app edits remotely.</summary>
    [JsonPropertyName("scheduledSwitches")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<ScheduledProfileSwitch>? ScheduledSwitches { get; set; }

    /// <summary>The uploader's fingerprint of <see cref="ScheduledSwitches"/>, which a remote edit names.</summary>
    [JsonPropertyName("scheduledSwitchesFingerprint")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ScheduledSwitchesFingerprint { get; set; }

    /// <summary>Loop's fingerprint of each profile store, by profile name, which a remote edit names.</summary>
    [JsonPropertyName("profileFingerprints")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, string>? ProfileFingerprints { get; set; }

    /// <summary>
    /// Any other field the uploader puts at the top level of the profile document (Trio's
    /// <c>watchDeviceToken</c>), served there as sent. A key a profile document already names is refused.
    /// A field sent at the top level of the registration instead is not one of these, and is dropped.
    /// </summary>
    [JsonPropertyName("extraFields")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, JsonElement>? ExtraFields { get; set; }

    /// <summary>When the data source first registered.</summary>
    [JsonPropertyName("createdAt")]
    public DateTime CreatedAt { get; set; }

    /// <summary>When the registration was last written; a legacy read of the profile document is stamped no earlier.</summary>
    [JsonPropertyName("modifiedAt")]
    public DateTime ModifiedAt { get; set; }

    /// <summary>This registration with the phone it names unknown, as <see cref="Profile.WithoutPushTarget"/> leaves it out of the document.</summary>
    public RemoteControlRegistration WithoutPushTarget()
    {
        var copy = (RemoteControlRegistration)MemberwiseClone();
        copy.DeviceToken = string.Empty;
        copy.BundleIdentifier = string.Empty;
        copy.TeamId = null;
        copy.ExtraFields = null;
        return copy;
    }
}

/// <summary>An override preset a caregiver app offers to start remotely, in Trio's shape.</summary>
public class RemoteOverridePreset
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    /// <summary>Minutes; absent for an override that runs until cancelled.</summary>
    [JsonPropertyName("duration")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? Duration { get; set; }

    /// <summary>The insulin needs the override sets, as a percentage of the profile's.</summary>
    [JsonPropertyName("percentage")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? Percentage { get; set; }

    /// <summary>The override's glucose target, in mg/dL.</summary>
    [JsonPropertyName("target")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? Target { get; set; }

    /// <summary>Fields a later build adds, kept and served as sent.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }
}

/// <summary>
/// The values a remote profile editor may offer, in Trio's shape. Trio sends every field; one another uploader leaves
/// out is left out when served, not served as zero.
/// </summary>
public class ProfileEditLimits
{
    /// <summary><c>mg/dL</c> or <c>mmol/L</c>: the units of <see cref="Sensitivity"/> and <see cref="Target"/>.</summary>
    [JsonPropertyName("units")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Units { get; set; }

    /// <summary>The highest basal rate, in U/h.</summary>
    [JsonPropertyName("maxBasal")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? MaxBasal { get; set; }

    /// <summary>The basal rates the pump can deliver, in U/h.</summary>
    [JsonPropertyName("basalRates")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<decimal>? BasalRates { get; set; }

    [JsonPropertyName("basalMinimum")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? BasalMinimum { get; set; }

    [JsonPropertyName("carbRatio")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ProfileEditLimitRange? CarbRatio { get; set; }

    [JsonPropertyName("sensitivity")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ProfileEditLimitRange? Sensitivity { get; set; }

    [JsonPropertyName("target")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ProfileEditLimitRange? Target { get; set; }

    /// <summary>The most entries a schedule may have.</summary>
    [JsonPropertyName("maxSegments")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? MaxSegments { get; set; }

    /// <summary>The length a schedule entry's start is a multiple of, in seconds.</summary>
    [JsonPropertyName("segmentSeconds")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? SegmentSeconds { get; set; }

    /// <summary>Fields a later build adds, kept and served as sent.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }
}

/// <summary>The range and step a remote profile editor offers for one schedule; a bound left out is left out when served.</summary>
public class ProfileEditLimitRange
{
    [JsonPropertyName("min")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? Min { get; set; }

    [JsonPropertyName("max")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? Max { get; set; }

    [JsonPropertyName("step")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? Step { get; set; }

    /// <summary>Fields a later build adds, kept and served as sent.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }
}

/// <summary>A weekly profile switch the uploader runs, in Trio's shape.</summary>
public class ScheduledProfileSwitch
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    /// <summary>The name of the profile the switch starts.</summary>
    [JsonPropertyName("profile")]
    public string Profile { get; set; } = string.Empty;

    /// <summary>1 (Sunday) to 7 (Saturday), as Foundation's calendar numbers weekdays.</summary>
    [JsonPropertyName("weekday")]
    public int Weekday { get; set; }

    /// <summary>Seconds from local midnight, on a whole minute.</summary>
    [JsonPropertyName("time")]
    public int Time { get; set; }

    /// <summary>Left out when false, as the uploaders write it.</summary>
    [JsonPropertyName("paused")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Paused { get; set; }

    /// <summary>Fields a later build adds, kept and served as sent.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }
}

/// <summary>
/// The serializer a <see cref="RemoteControlRegistration"/>'s parts are stored and served with: the names and
/// omissions their attributes declare, whatever the caller's options.
/// </summary>
public static class RemoteControlRegistrationJson
{
    public static JsonSerializerOptions Options { get; } = new(JsonSerializerDefaults.Web)
    {
        TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
    };

    /// <summary><paramref name="value"/> as a JSON element, or null when it is null.</summary>
    public static JsonElement? Element<T>(T? value) where T : class =>
        value is null ? null : JsonSerializer.SerializeToElement(value, Options);
}

/// <summary>
/// Writes a <see cref="DateTimeOffset"/> as <see cref="IsoTimestamp"/> formats it (UTC, milliseconds,
/// <c>Z</c>), and reads any ISO 8601 form.
/// </summary>
public sealed class IsoTimestampJsonConverter : JsonConverter<DateTimeOffset>
{
    public override DateTimeOffset Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.TokenType == JsonTokenType.String
        && DateTimeOffset.TryParse(
            reader.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)
            ? at
            : throw new JsonException("Expected an ISO 8601 timestamp.");

    public override void Write(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options) =>
        writer.WriteStringValue(IsoTimestamp.Format(value));
}
