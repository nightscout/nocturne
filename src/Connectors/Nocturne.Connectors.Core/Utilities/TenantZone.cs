using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Timezones;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.Timezones;

namespace Nocturne.Connectors.Core.Utilities;

/// <summary>
/// What the tenant says about its own time zone, for a connector whose source sends a wall-clock time
/// with no offset: the zone history, then the profile's zone for a time the history does not cover.
/// </summary>
/// <param name="Timeline">The tenant's zone history, or null when none was read.</param>
/// <param name="ZoneId">The tenant's profile zone id, or null when none was read.</param>
public sealed record TenantZone(TimezoneTimeline? Timeline, string? ZoneId)
{
    /// <summary>Reads the zone history and the profile zone from the services a connector holds.</summary>
    public static async Task<TenantZone> ReadAsync(
        ITimezoneTimelineService? timelineService,
        ITherapySettingsResolver? therapySettings,
        CancellationToken cancellationToken)
    {
        var timeline = timelineService is null
            ? null
            : await timelineService.GetResolverAsync(null, cancellationToken);
        var zoneId = therapySettings is null
            ? null
            : await therapySettings.GetTimezoneAsync(ct: cancellationToken);
        return new TenantZone(timeline, zoneId);
    }

    /// <summary>
    /// The zone a wall-clock time is read in: that of the zone history entry covering it (UTC when its id
    /// does not resolve), else <paramref name="zone"/>.
    /// </summary>
    public static TimeZoneInfo? ZoneAt(TimezoneTimeline? timeline, TimeZoneInfo? zone, DateTime wallClock) =>
        timeline?.ZoneAt(wallClock) is { } id ? TimeZoneHelper.GetTimeZoneInfoFromId(id) : zone;

    /// <summary>
    /// Reads a wall-clock time as UTC in the zone <see cref="ZoneAt"/> picks; null when there is none.
    /// </summary>
    /// <remarks>Reads the zone history's entries only, not its device-clock segments.</remarks>
    public static TimelineInstant? Resolve(TimezoneTimeline? timeline, TimeZoneInfo? zone, DateTime wallClock)
    {
        var wall = DateTime.SpecifyKind(wallClock, DateTimeKind.Unspecified);
        if (ZoneAt(timeline, zone, wall) is not { } covering)
            return null;

        var utc = TimeZoneHelper.LocalToUtc(wall, covering);
        return new TimelineInstant(utc, (int)covering.GetUtcOffset(utc).TotalMinutes);
    }

    /// <summary>The instant a wall-clock time names in this tenant's zone, or null when the tenant has none for it.</summary>
    public TimelineInstant? Resolve(DateTime wallClock) => Resolve(Timeline, ProfileZone, wallClock);

    /// <summary>The offset in minutes this tenant's zone has at <paramref name="utc"/>, or null when the tenant has none for it.</summary>
    public int? OffsetMinutesAt(DateTime utc) =>
        Timeline?.OffsetMinutesAtUtc(utc, ProfileZone) ?? (int?)ProfileZone?.GetUtcOffset(utc).TotalMinutes;

    /// <summary>The profile's zone, or null when it names none or an id that does not resolve.</summary>
    public TimeZoneInfo? ProfileZone =>
        TimeZoneHelper.TryGetTimeZoneInfoFromId(ZoneId?.Trim(), out var zone) ? zone : null;

    /// <summary>Whether <see cref="Resolve(DateTime)"/> has no zone for some wall-clock time.</summary>
    public bool LeavesTimesUncovered => ProfileZone is null && Timeline?.ZoneAt(DateTime.MinValue) is null;

    /// <summary>The zone in effect at <paramref name="asOf"/> and which of the two named it; UTC when neither does.</summary>
    public ConnectorTimeZone InUseAt(DateTime asOf) =>
        Timeline?.ZoneAt(asOf) is { } covering ? ConnectorTimeZone.Of(covering, ConnectorTimeZoneSource.TenantTimeline)
        : ProfileZone is { } zone ? ConnectorTimeZone.Of(zone.Id, ConnectorTimeZoneSource.TenantZone)
        : new ConnectorTimeZone { Id = "UTC", Source = ConnectorTimeZoneSource.Utc };

    /// <summary>A connector's fixed offset setting in whole minutes, the finest an offset can be.</summary>
    public static TimeSpan FixedOffset(double offsetHours) => TimeSpan.FromMinutes(Math.Round(offsetHours * 60));
}
