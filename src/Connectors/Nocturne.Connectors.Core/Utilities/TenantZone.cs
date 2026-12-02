using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Timezones;
using Nocturne.Core.Models;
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
    /// Reads a wall-clock time as UTC with the zone history entry that covers it, else with
    /// <paramref name="zone"/>; null when neither does.
    /// </summary>
    public static TimelineInstant? Resolve(TimezoneTimeline? timeline, TimeZoneInfo? zone, DateTime wallClock)
    {
        var wall = DateTime.SpecifyKind(wallClock, DateTimeKind.Unspecified);

        if (timeline?.ZoneAt(wall) is not null)
            return timeline.Resolve(wall);

        if (zone is null)
            return null;

        var utc = TimeZoneHelper.LocalToUtc(wall, zone);
        return new TimelineInstant(utc, (int)zone.GetUtcOffset(utc).TotalMinutes);
    }

    /// <summary>The instant a wall-clock time names in this tenant's zone, or null when the tenant has none for it.</summary>
    public TimelineInstant? Resolve(DateTime wallClock) =>
        Resolve(
            Timeline,
            TimeZoneHelper.TryGetTimeZoneInfoFromId(ZoneId?.Trim(), out var zone) ? zone : null,
            wallClock);
}
