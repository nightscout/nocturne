using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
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
/// <see cref="Profile.Date"/> and <see cref="Profile.CreatedAt"/>, and NSClient's <see cref="Profile.NsClientId"/>. They are kept in the additional properties of each therapy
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
    private const string CreatedAtKey = "created_at";
    public const string NsClientIdKey = "NSCLIENT_ID";
    public const string ExtensionDataKey = "extensionData";

    /// <summary>
    /// When the document's remote-control fields were uploaded, in Unix milliseconds: what a
    /// <see cref="V4.RemoteControlRegistration"/> is compared with, since the row's own stamp moves on any edit of it
    /// (a default switch, a V4 settings write).
    /// </summary>
    public const string RemoteControlWrittenAtKey = "remoteControlWrittenAt";

    /// <summary>The keys of the fields a <see cref="V4.RemoteControlRegistration"/> sets, <see cref="ExtensionDataKey"/> aside.</summary>
    private static readonly string[] RemoteControlKeys =
    [
        DeviceTokenKey, BundleIdentifierKey, TeamIdKey, ExpirationDateKey, OverridePresetsKey, RemoteCommandsKey,
        ProfileEditLimitsKey, ScheduledSwitchesKey, ScheduledSwitchesFingerprintKey, ProfileFingerprintsKey,
    ];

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

    /// <summary>
    /// <paramref name="record"/> with each of these fields <paramref name="profile"/> sent added, and, when it sent
    /// remote-control fields, <see cref="RemoteControlWrittenAtKey"/> set to <paramref name="writtenAt"/>.
    /// </summary>
    /// <param name="registration">
    /// The registration reads serve now. Remote-control fields that are exactly what it serves are the read echoed back
    /// (a client that saves the document it read), not an upload, and are not kept: kept, they would outlive the
    /// registration's delete.
    /// </param>
    /// <param name="servedBefore">
    /// What the most recently written registrations served (<see cref="EchoOf"/>), given only when the write replaces
    /// a document already stored, which is what a read saved back is. Fields that are exactly what one of them served
    /// are then that read, and are not kept either, whether or not a registration is still served: stamped as written
    /// now, they would outrank the registration that replaced the one they echo, or serve a deleted one's token again.
    /// </param>
    /// <remarks>
    /// <para>
    /// An echo is only told by its fields and by the write. Fields that are exactly what <paramref name="registration"/>
    /// serves are not kept on any write, from whichever data source it comes, and their document serves no token of
    /// its own: it serves the registration's while that registration is served, and none once it is deleted or purged,
    /// until the uploader sends fields that differ. Kept, a read saved back would serve the token after the delete that
    /// was to end it; an uploader that keeps uploading its fields changes them soon enough (its <c>expirationDate</c>,
    /// its switches).
    /// </para>
    /// <para>
    /// An upload of a new document (Trio posts each profile upload as one) is kept even when its fields are exactly
    /// what an earlier registration served: the uploader may well be back to them. A purge forgets what the purged
    /// registrations served, so a read saved back after it is kept as an upload.
    /// </para>
    /// </remarks>
    public static Dictionary<string, object?>? Keep(
        Dictionary<string, object?>? record,
        Profile profile,
        DateTime? writtenAt = null,
        V4.RemoteControlRegistration? registration = null,
        IReadOnlyCollection<V4.RemoteControlEcho>? servedBefore = null)
    {
        var echoedExtra = EchoedExtraFields(profile, registration, servedBefore);
        var echoed = echoedExtra is not null;
        if (!echoed)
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
            if (writtenAt is { } at && CarriesRemoteControl(profile))
                record = KeptField.Add(record, RemoteControlWrittenAtKey, at.ToMills());
        }

        record = KeptField.Add(record, DateKey, profile.Date);
        // A filled time is this write's, and kept it would make every re-send of the document a change.
        if (!profile.CreatedAtIsFilled && UploaderTimestamp.TryParse(profile.CreatedAt, out _))
            record = KeptField.Add(record, CreatedAtKey, profile.CreatedAt);
        record = KeptField.Add(record, NsClientIdKey, profile.NsClientId);
        var extensionData = echoedExtra is { } isEchoed
            ? profile.ExtensionData?.Where(field => !isEchoed(field))
            : profile.ExtensionData;
        return KeptField.Add(record, ExtensionDataKey, Served(extensionData));
    }

    /// <summary>
    /// What <paramref name="registration"/> serves, fingerprinted as a document saved back from a read carries it
    /// (<see cref="Keep"/>): the hash of the remote-control fields <see cref="Overlay"/> sets, and one of each extra field.
    /// </summary>
    public static V4.RemoteControlEcho EchoOf(V4.RemoteControlRegistration registration)
    {
        var served = new Profile();
        Overlay(served, registration);
        return new V4.RemoteControlEcho(
            FieldsFingerprint(served),
            [.. (Served(registration.ExtraFields) ?? []).Select(ExtraFieldFingerprint)],
            registration.DataSource);
    }

    /// <summary>
    /// Whether <paramref name="profile"/>'s remote-control fields are a read of a registration echoed back rather than
    /// an upload, and if so which of its extra fields that registration served; null for an upload.
    /// </summary>
    private static Func<KeyValuePair<string, JsonElement>, bool>? EchoedExtraFields(
        Profile profile, V4.RemoteControlRegistration? registration, IReadOnlyCollection<V4.RemoteControlEcho>? servedBefore)
    {
        if (registration is not null && Echoes(profile, registration))
            return field => IsExtraFieldOf(registration, field);
        return PastEcho(profile, servedBefore) is { } past
            ? field => past.ExtraFields.Contains(ExtraFieldFingerprint(field))
            : null;
    }

    /// <summary>The echo of <paramref name="servedBefore"/> whose remote-control fields <paramref name="profile"/> carries exactly, if any.</summary>
    private static V4.RemoteControlEcho? PastEcho(Profile profile, IReadOnlyCollection<V4.RemoteControlEcho>? servedBefore)
    {
        if (servedBefore is not { Count: > 0 } || !CarriesRemoteControl(profile))
            return null;

        var fields = FieldsFingerprint(profile);
        return servedBefore.FirstOrDefault(echo => echo.Fields == fields);
    }

    private static string FieldsFingerprint(Profile profile) => Fingerprint(
    [
        StringElement(profile.DeviceToken), StringElement(profile.BundleIdentifier), StringElement(profile.TeamId),
        profile.ExpirationDate, profile.OverridePresets, profile.RemoteCommands, profile.ProfileEditLimits,
        profile.ScheduledSwitches, StringElement(profile.ScheduledSwitchesFingerprint), profile.ProfileFingerprints,
    ]);

    private static string ExtraFieldFingerprint(KeyValuePair<string, JsonElement> field) =>
        Fingerprint([StringElement(field.Key), field.Value]);

    private static JsonElement? StringElement(string? value) =>
        value is null ? null : JsonSerializer.SerializeToElement(value);

    /// <summary>
    /// The SHA-256 of <paramref name="values"/> as a JSON array written canonically: object keys in ordinal order, and a
    /// number at its shortest (<c>1.0</c> as <c>1</c>), so values <see cref="JsonElement.DeepEquals"/> calls equal hash
    /// alike.
    /// </summary>
    private static string Fingerprint(IEnumerable<JsonElement?> values)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartArray();
            foreach (var value in values)
                WriteCanonical(writer, value);
            writer.WriteEndArray();
        }

        return Convert.ToHexStringLower(SHA256.HashData(buffer.WrittenSpan));
    }

    private static void WriteCanonical(Utf8JsonWriter writer, JsonElement? value)
    {
        switch (value)
        {
            case null or { ValueKind: JsonValueKind.Undefined or JsonValueKind.Null }:
                writer.WriteNullValue();
                break;
            case { ValueKind: JsonValueKind.Object } element:
                writer.WriteStartObject();
                foreach (var property in element.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(property.Name);
                    WriteCanonical(writer, property.Value);
                }

                writer.WriteEndObject();
                break;
            case { ValueKind: JsonValueKind.Array } element:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                    WriteCanonical(writer, item);
                writer.WriteEndArray();
                break;
            case { ValueKind: JsonValueKind.Number } element when element.TryGetDecimal(out var number):
                // Dividing by one with trailing zeros drops the scale a number was written with.
                writer.WriteRawValue((number / 1.000000000000000000000000000000000m).ToString(CultureInfo.InvariantCulture));
                break;
            case { } element:
                element.WriteTo(writer);
                break;
        }
    }

    /// <summary>
    /// The <see cref="Profile.IsAPNSProduction"/> to store for <paramref name="profile"/>: none when it is the
    /// <paramref name="registration"/>'s, or came with fields one of <paramref name="servedBefore"/> served, echoed back
    /// from a read (<see cref="Keep"/>), unless the document's <see cref="Profile.LoopSettings"/> holds a token, whose
    /// environment it is (<see cref="Overlay"/>).
    /// </summary>
    public static bool? StoredApnsProduction(
        Profile profile,
        V4.RemoteControlRegistration? registration,
        IReadOnlyCollection<V4.RemoteControlEcho>? servedBefore = null) =>
        string.IsNullOrEmpty(profile.LoopSettings?.DeviceToken)
        && (registration is not null
                && profile.IsAPNSProduction == registration.IsAPNSProduction
                && Echoes(profile, registration)
            || PastEcho(profile, servedBefore) is not null)
            ? null
            : profile.IsAPNSProduction;

    /// <summary>When <paramref name="record"/>'s remote-control fields were uploaded, or null when it has none or predates the stamp.</summary>
    public static long? RemoteControlWrittenAt(IReadOnlyDictionary<string, object?>? record) =>
        KeptField.Long(record, RemoteControlWrittenAtKey);

    /// <summary>
    /// Carries <paramref name="stored"/>'s <see cref="RemoteControlWrittenAtKey"/> into <paramref name="incoming"/> when the
    /// remote-control fields are the ones already stored, whatever stamp <paramref name="incoming"/> carries, so an
    /// uploader that sends its document again does not count as writing them again, an identical import or a resend
    /// with no stamp does not unwrite them, and the row stays unchanged. Fields stored before the stamp existed carry
    /// none, so the same fields sent again carry none either and stay older than any registration.
    /// </summary>
    public static void KeepWrittenAtOfUnchanged(
        Dictionary<string, object?>? incoming, IReadOnlyDictionary<string, object?>? stored)
    {
        if (incoming is null
            || !RemoteControlKeys.Append(ExtensionDataKey).All(key =>
                SameJson(KeptField.Json(KeptField.Value(incoming, key)), KeptField.Json(KeptField.Value(stored, key)))))
            return;

        if (RemoteControlWrittenAt(stored) is { } storedAt)
            incoming[RemoteControlWrittenAtKey] = storedAt;
        else
            incoming.Remove(RemoteControlWrittenAtKey);
    }

    /// <summary>The <c>created_at</c> the document was uploaded with, or null when it carried none.</summary>
    public static string? CreatedAtOf(IReadOnlyDictionary<string, object?>? record) => KeptField.String(record, CreatedAtKey);

    /// <summary><paramref name="record"/> without the times <see cref="Keep"/> kept of the document, or null when it holds nothing else.</summary>
    public static Dictionary<string, object?>? WithoutDates(IReadOnlyDictionary<string, object?>? record)
    {
        var rest = record?.Where(field => field.Key is not (DateKey or CreatedAtKey)).ToDictionary(StringComparer.Ordinal);
        return rest is { Count: > 0 } ? rest : null;
    }

    /// <summary>Whether <paramref name="key"/> is one no uploaded field may be served under.</summary>
    public static bool IsReserved(string key) => ReservedKeys.Contains(key);

    /// <summary>What <see cref="Keep"/> kept, less the fields <see cref="Profile.WithoutPushTarget"/> leaves out.</summary>
    public static Dictionary<string, object?>? WithoutPushTarget(Dictionary<string, object?>? record) =>
        record?.Where(field => field.Key is not (DeviceTokenKey or BundleIdentifierKey or TeamIdKey or ExtensionDataKey))
            .ToDictionary();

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

    /// <summary>
    /// Whether <paramref name="profile"/>, as <see cref="Restore"/> left it, carries a field a
    /// <see cref="V4.RemoteControlRegistration"/> sets: the document was uploaded with them. <see cref="Profile.IsAPNSProduction"/>
    /// alone does not count, since any V4 settings row may carry it.
    /// </summary>
    public static bool CarriesRemoteControl(Profile profile) =>
        profile.DeviceToken is not null
        || profile.BundleIdentifier is not null
        || profile.TeamId is not null
        || profile.ExpirationDate is not null
        || profile.OverridePresets is not null
        || profile.RemoteCommands is not null
        || profile.ProfileEditLimits is not null
        || profile.ScheduledSwitches is not null
        || profile.ScheduledSwitchesFingerprint is not null
        || profile.ProfileFingerprints is not null;

    /// <summary>
    /// Serves <paramref name="registration"/> on <paramref name="profile"/> in place of every field it sets, and stamps the
    /// document modified no earlier than the registration.
    /// </summary>
    /// <remarks>
    /// A document that carried remote-control fields of its own has its top-level extras
    /// (<see cref="Profile.ExtensionData"/>) replaced too, so nothing of the older upload (a watch token) is served beside
    /// the registration; on any other document the registration's extras are added to the uploader's own.
    /// <see cref="Profile.IsAPNSProduction"/> is left alone on a document whose <see cref="Profile.LoopSettings"/> holds a
    /// device token: Loop's push takes the token and bundle from there, and the environment has to be the same build's.
    /// </remarks>
    public static void Overlay(Profile profile, V4.RemoteControlRegistration registration)
    {
        var supersedesUpload = CarriesRemoteControl(profile);

        profile.DeviceToken = registration.DeviceToken;
        profile.BundleIdentifier = registration.BundleIdentifier;
        if (string.IsNullOrEmpty(profile.LoopSettings?.DeviceToken))
            profile.IsAPNSProduction = registration.IsAPNSProduction;
        profile.TeamId = registration.TeamId;
        profile.ExpirationDate = ExpirationDateOf(registration);
        profile.RemoteCommands = V4.RemoteControlRegistrationJson.Element(registration.RemoteCommands);
        profile.OverridePresets = V4.RemoteControlRegistrationJson.Element(registration.OverridePresets);
        profile.ProfileEditLimits = V4.RemoteControlRegistrationJson.Element(registration.ProfileEditLimits);
        profile.ScheduledSwitches = V4.RemoteControlRegistrationJson.Element(registration.ScheduledSwitches);
        profile.ScheduledSwitchesFingerprint = registration.ScheduledSwitchesFingerprint;
        profile.ProfileFingerprints = V4.RemoteControlRegistrationJson.Element(registration.ProfileFingerprints);
        profile.ExtensionData = supersedesUpload
            ? Served(registration.ExtraFields)
            : Served((profile.ExtensionData ?? []).Where(field => registration.ExtraFields?.ContainsKey(field.Key) != true)
                .Concat(registration.ExtraFields ?? []));
        profile.SrvModified = Math.Max(profile.SrvModified ?? long.MinValue, registration.ModifiedAt.ToMills());
    }

    private static JsonElement? ExpirationDateOf(V4.RemoteControlRegistration registration) =>
        registration.ExpirationDate is { } expires
            ? JsonSerializer.SerializeToElement(IsoTimestamp.Format(expires), V4.RemoteControlRegistrationJson.Options)
            : null;

    /// <summary>Whether <paramref name="profile"/>'s remote-control fields are exactly what <paramref name="registration"/> serves.</summary>
    private static bool Echoes(Profile profile, V4.RemoteControlRegistration registration) =>
        CarriesRemoteControl(profile)
        && profile.DeviceToken == registration.DeviceToken
        && profile.BundleIdentifier == registration.BundleIdentifier
        && profile.TeamId == registration.TeamId
        && profile.ScheduledSwitchesFingerprint == registration.ScheduledSwitchesFingerprint
        && SameJson(profile.ExpirationDate, ExpirationDateOf(registration))
        && SameJson(profile.RemoteCommands, V4.RemoteControlRegistrationJson.Element(registration.RemoteCommands))
        && SameJson(profile.OverridePresets, V4.RemoteControlRegistrationJson.Element(registration.OverridePresets))
        && SameJson(profile.ProfileEditLimits, V4.RemoteControlRegistrationJson.Element(registration.ProfileEditLimits))
        && SameJson(profile.ScheduledSwitches, V4.RemoteControlRegistrationJson.Element(registration.ScheduledSwitches))
        && SameJson(profile.ProfileFingerprints, V4.RemoteControlRegistrationJson.Element(registration.ProfileFingerprints));

    private static bool IsExtraFieldOf(V4.RemoteControlRegistration registration, KeyValuePair<string, JsonElement> field) =>
        registration.ExtraFields?.GetValueOrDefault(field.Key) is { ValueKind: not JsonValueKind.Undefined } extra
        && JsonElement.DeepEquals(extra, field.Value);

    private static bool SameJson(JsonElement? a, JsonElement? b) =>
        a is { } left ? b is { } right && JsonElement.DeepEquals(left, right) : b is null;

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
