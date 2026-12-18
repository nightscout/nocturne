using System.Text.Json;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities.V4;

namespace Nocturne.Infrastructure.Data.Mappers.V4;

/// <summary>
/// Maps a <see cref="RemoteControlRegistration"/> to its row and back. The nested parts are stored as
/// <see cref="RemoteControlRegistrationJson"/> writes them.
/// </summary>
public static class RemoteControlRegistrationMapper
{
    /// <summary>Writes every field <paramref name="source"/> carries onto <paramref name="target"/>, its key and stamps aside.</summary>
    public static void Replace(RemoteControlRegistrationEntity target, RemoteControlRegistration source)
    {
        target.Device = source.Device;
        target.App = source.App;
        target.DeviceToken = source.DeviceToken;
        target.BundleIdentifier = source.BundleIdentifier;
        target.IsAPNSProduction = source.IsAPNSProduction;
        target.TeamId = source.TeamId;
        target.ExpirationDate = source.ExpirationDate?.UtcDateTime;
        target.RemoteCommands = source.RemoteCommands is null ? null : [.. source.RemoteCommands];
        target.OverridePresets = Json(source.OverridePresets);
        target.ProfileEditLimits = Json(source.ProfileEditLimits);
        target.ScheduledSwitches = Json(source.ScheduledSwitches);
        target.ScheduledSwitchesFingerprint = source.ScheduledSwitchesFingerprint;
        target.ProfileFingerprints = Json(source.ProfileFingerprints);
        target.ExtraFields = Json(source.ExtraFields);
    }

    public static RemoteControlRegistration ToDomainModel(RemoteControlRegistrationEntity entity) =>
        new()
        {
            DataSource = entity.DataSource,
            Device = entity.Device,
            App = entity.App,
            DeviceToken = entity.DeviceToken,
            BundleIdentifier = entity.BundleIdentifier,
            IsAPNSProduction = entity.IsAPNSProduction,
            TeamId = entity.TeamId,
            ExpirationDate = entity.ExpirationDate is { } expires
                ? new DateTimeOffset(DateTime.SpecifyKind(expires, DateTimeKind.Utc))
                : null,
            RemoteCommands = entity.RemoteCommands is null ? null : [.. entity.RemoteCommands],
            OverridePresets = Read<List<RemoteOverridePreset>>(entity.OverridePresets),
            ProfileEditLimits = Read<ProfileEditLimits>(entity.ProfileEditLimits),
            ScheduledSwitches = Read<List<ScheduledProfileSwitch>>(entity.ScheduledSwitches),
            ScheduledSwitchesFingerprint = entity.ScheduledSwitchesFingerprint,
            ProfileFingerprints = Read<Dictionary<string, string>>(entity.ProfileFingerprints),
            ExtraFields = Read<Dictionary<string, JsonElement>>(entity.ExtraFields),
            CreatedAt = DateTime.SpecifyKind(entity.CreatedAt, DateTimeKind.Utc),
            ModifiedAt = DateTime.SpecifyKind(entity.UpdatedAt, DateTimeKind.Utc),
        };

    private static string? Json<T>(T? value) where T : class =>
        value is null ? null : JsonSerializer.Serialize(value, RemoteControlRegistrationJson.Options);

    private static T? Read<T>(string? json) where T : class =>
        json is null ? null : JsonSerializer.Deserialize<T>(json, RemoteControlRegistrationJson.Options);
}
