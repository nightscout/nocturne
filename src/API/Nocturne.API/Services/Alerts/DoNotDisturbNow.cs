using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;

namespace Nocturne.API.Services.Alerts;

/// <summary>A tenant zone id a caller already read, so the read is not repeated. Null means none is set.</summary>
public readonly record struct KnownZone(string? Id);

/// <summary>Whether a failed tenant zone read throws or reads the schedule in UTC.</summary>
public enum ZoneFailure
{
    /// <summary>Log a warning and read the recurring schedule in UTC, as the alert engine does.</summary>
    FallBackToUtc,

    /// <summary>Let the failure reach the caller, which must not act on a guessed zone.</summary>
    Throw,
}

/// <summary>Do not disturb at one instant.</summary>
/// <param name="Resolution">What the alert engine suppresses by: the scopes in force and the tenant-wide projection.</param>
/// <param name="ScheduleActive">The recurring schedule is in effect.</param>
/// <param name="ManualWindow">The earliest-started manual all-scope window in effect, or null.</param>
/// <param name="ZoneId">The zone id the schedule was read in. Null when none is set, the read failed, or the schedule is off and no zone was handed in, so none was read.</param>
public sealed record DoNotDisturbState(
    DndResolution Resolution,
    bool ScheduleActive,
    DndWindowSnapshot? ManualWindow,
    string? ZoneId)
{
    public bool ManualActive => ManualWindow is not null;

    /// <summary>The schedule or a manual all-scope window is in effect.</summary>
    public bool Active => ScheduleActive || ManualActive;
}

/// <summary>
/// The one read of whether Do not disturb is in effect now. The alert engine, the in-app alarm and
/// the settings page all answer from it, so they cannot disagree on the zone or the windows.
/// </summary>
public interface IDoNotDisturbNow
{
    /// <param name="nowUtc">The instant to resolve.</param>
    /// <param name="settings">Settings to use in place of the stored ones, for a save not yet stored.</param>
    /// <param name="knownZone">A zone the caller already read.</param>
    /// <param name="zoneFailure">What a failed zone read does. The zone is read only when the schedule is enabled.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<DoNotDisturbState> ReadAsync(
        DateTime nowUtc,
        TenantAlertSettingsSnapshot? settings = null,
        KnownZone? knownZone = null,
        ZoneFailure zoneFailure = ZoneFailure.FallBackToUtc,
        CancellationToken ct = default);
}

/// <inheritdoc/>
public sealed class DoNotDisturbNow(
    ITenantAlertSettingsRepository alertSettings,
    IDndWindowRepository windows,
    ITherapySettingsResolver therapySettings,
    ILogger<DoNotDisturbNow> logger) : IDoNotDisturbNow
{
    public async Task<DoNotDisturbState> ReadAsync(
        DateTime nowUtc,
        TenantAlertSettingsSnapshot? settings = null,
        KnownZone? knownZone = null,
        ZoneFailure zoneFailure = ZoneFailure.FallBackToUtc,
        CancellationToken ct = default)
    {
        settings ??= await alertSettings.GetAsync(ct);
        var zoneId = knownZone is { } known ? known.Id
            : settings.DndScheduleEnabled ? await ReadZoneAsync(zoneFailure, ct)
            : null;

        var scheduled = settings.Resolve(nowUtc, zoneId);
        var snapshots = await windows.GetUnexpiredSnapshotsAsync(nowUtc, ct);
        var resolution = DndWindowResolver.Resolve(snapshots, nowUtc, receiptGated: false, scheduled);

        var manual = snapshots
            .Where(w => w.Scope == DndScope.All && w.IsActiveAt(nowUtc))
            .MinBy(w => w.StartedAt);

        return new DoNotDisturbState(resolution, scheduled is not null, manual, zoneId);
    }

    private async Task<string?> ReadZoneAsync(ZoneFailure zoneFailure, CancellationToken ct)
    {
        try
        {
            return await therapySettings.GetTimezoneAsync(ct: ct);
        }
        catch (Exception ex) when (zoneFailure == ZoneFailure.FallBackToUtc && CallerCancellation.IsNot(ex, ct))
        {
            logger.LogWarning(ex, "Failed to resolve tenant timezone for DND scheduling; scheduled window will fall back to UTC");
            return null;
        }
    }
}
