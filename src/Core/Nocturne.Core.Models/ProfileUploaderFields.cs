using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Nocturne.Core.Models;

/// <summary>
/// The top-level profile fields caregiver apps read to send remote commands and edit profiles, which
/// Trio, and Loop with therapy profiles, upload outside <see cref="Profile.LoopSettings"/>: <see cref="Profile.DeviceToken"/>,
/// <see cref="Profile.BundleIdentifier"/>, <see cref="Profile.TeamId"/>, <see cref="Profile.ExpirationDate"/>,
/// <see cref="Profile.OverridePresets"/>, <see cref="Profile.RemoteCommands"/>,
/// <see cref="Profile.ProfileEditLimits"/>, <see cref="Profile.ScheduledSwitches"/>,
/// <see cref="Profile.ScheduledSwitchesFingerprint"/> and <see cref="Profile.ProfileFingerprints"/>, the uploader's own
/// <see cref="Profile.Date"/>, and NSClient's <see cref="Profile.NsClientId"/>. They are kept in the additional properties of each therapy
/// settings row the document is stored as, as is every other top-level field the document carried
/// (<see cref="Profile.ExtensionData"/>), nested under <see cref="ExtensionDataKey"/> so that no key another writer
/// puts in those properties is served as an uploaded field.
/// </summary>
public static class ProfileUploaderFields
{
    public const string DeviceTokenKey = "deviceToken";
    public const string BundleIdentifierKey = "bundleIdentifier";
    public const string TeamIdKey = "teamID";
    public const string ExpirationDateKey = "expirationDate";
    public const string OverridePresetsKey = "overridePresets";
    public const string RemoteCommandsKey = "remoteCommands";
    public const string ProfileEditLimitsKey = "profileEditLimits";
    public const string ScheduledSwitchesKey = "scheduledSwitches";
    public const string ScheduledSwitchesFingerprintKey = "scheduledSwitchesFingerprint";
    public const string ProfileFingerprintsKey = "profileFingerprints";
    public const string DateKey = "date";
    public const string NsClientIdKey = "NSCLIENT_ID";
    public const string ExtensionDataKey = "extensionData";

    /// <summary>
    /// The keys no uploaded field may be served under: the ones <see cref="Profile"/> names a property for, and
    /// <c>identifier</c>, which each reader takes the record's identity from (the same rule as the device status
    /// projection, <c>DeviceStatusProjectionService</c>).
    /// </summary>
    private static readonly HashSet<string> ReservedKeys = new JsonSerializerOptions(JsonSerializerDefaults.Web) { TypeInfoResolver = new DefaultJsonTypeInfoResolver() }
        .GetTypeInfo(typeof(Profile))
        .Properties
        .Select(property => property.Name)
        .Append("identifier")
        .ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary><paramref name="record"/> with each of these fields <paramref name="profile"/> sent added.</summary>
    public static Dictionary<string, object?>? Keep(Dictionary<string, object?>? record, Profile profile)
    {
        record = KeptField.Add(record, DeviceTokenKey, profile.DeviceToken);
        record = KeptField.Add(record, BundleIdentifierKey, profile.BundleIdentifier);
        record = KeptField.Add(record, TeamIdKey, profile.TeamId);
        record = KeptField.Add(record, ExpirationDateKey, profile.ExpirationDate);
        record = KeptField.Add(record, OverridePresetsKey, profile.OverridePresets);
        record = KeptField.Add(record, RemoteCommandsKey, profile.RemoteCommands);
        record = KeptField.Add(record, ProfileEditLimitsKey, profile.ProfileEditLimits);
        record = KeptField.Add(record, ScheduledSwitchesKey, profile.ScheduledSwitches);
        record = KeptField.Add(record, ScheduledSwitchesFingerprintKey, profile.ScheduledSwitchesFingerprint);
        record = KeptField.Add(record, ProfileFingerprintsKey, profile.ProfileFingerprints);
        record = KeptField.Add(record, DateKey, profile.Date);
        record = KeptField.Add(record, NsClientIdKey, profile.NsClientId);
        return KeptField.Add(record, ExtensionDataKey, Served(profile.ExtensionData));
    }

    /// <summary>Serves on <paramref name="profile"/> what <see cref="Keep"/> kept.</summary>
    public static void Restore(Profile profile, IReadOnlyDictionary<string, object?>? record)
    {
        profile.DeviceToken = KeptField.String(record, DeviceTokenKey);
        profile.BundleIdentifier = KeptField.String(record, BundleIdentifierKey);
        profile.TeamId = KeptField.String(record, TeamIdKey);
        profile.ExpirationDate = Json(record, ExpirationDateKey);
        profile.OverridePresets = Json(record, OverridePresetsKey);
        profile.RemoteCommands = Json(record, RemoteCommandsKey);
        profile.ProfileEditLimits = Json(record, ProfileEditLimitsKey);
        profile.ScheduledSwitches = Json(record, ScheduledSwitchesKey);
        profile.ScheduledSwitchesFingerprint = KeptField.String(record, ScheduledSwitchesFingerprintKey);
        profile.ProfileFingerprints = Json(record, ProfileFingerprintsKey);
        profile.Date = KeptField.Long(record, DateKey);
        profile.NsClientId = Json(record, NsClientIdKey);
        profile.ExtensionData = ExtensionData(record);
    }

    /// <summary>The fields kept under <see cref="ExtensionDataKey"/>, less any that <see cref="ReservedKeys"/> holds.</summary>
    private static Dictionary<string, JsonElement>? ExtensionData(IReadOnlyDictionary<string, object?>? record) =>
        Json(record, ExtensionDataKey) is { ValueKind: JsonValueKind.Object } kept
            ? Served(kept.EnumerateObject().Select(field => KeyValuePair.Create(field.Name, field.Value.Clone())))
            : null;

    private static Dictionary<string, JsonElement>? Served(IEnumerable<KeyValuePair<string, JsonElement>>? fields)
    {
        var served = fields?.Where(field => !ReservedKeys.Contains(field.Key)).ToDictionary();
        return served is { Count: > 0 } ? served : null;
    }

    private static JsonElement? Json(IReadOnlyDictionary<string, object?>? record, string key) =>
        KeptField.Json(KeptField.Value(record, key));
}
