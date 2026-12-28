using System.Text.Json;
using System.Text.Json.Nodes;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Timezones;

namespace Nocturne.Core.Contracts.Connectors;

/// <summary>
/// One zone of the tenant's profile that a connector read its source's local times in
/// (<see cref="ConnectorVendorStateKeys.ProfileZones"/>). The list of them reads a time the zone history does
/// not cover, so a later change of the profile's zone moves no reading stored before it.
/// </summary>
/// <param name="Zone">The zone's IANA id where it has one.</param>
/// <param name="SeenAt">When a run first found the zone in the profile, in UTC. The first zone also covers all time before it.</param>
public sealed record ConnectorProfileZone(string Zone, DateTime SeenAt)
{
    /// <summary>Reads the stored list, which is empty when nothing is stored.</summary>
    /// <returns>False when something is stored that is not a list of zones.</returns>
    public static bool TryReadList(JsonNode? stored, out IReadOnlyList<ConnectorProfileZone> zones)
    {
        zones = [];
        if (stored is null)
            return true;

        List<ConnectorProfileZone>? read;
        try
        {
            read = stored.Deserialize<List<ConnectorProfileZone>>();
        }
        catch (JsonException)
        {
            return false;
        }

        if (read is not { Count: > 0 }
            || !read.All(zone => zone is not null && TimeZoneHelper.TryGetTimeZoneInfoFromId(zone.Zone, out _)))
            return false;

        zones = read;
        return true;
    }

    /// <summary>The list as entries of a time zone history.</summary>
    /// <remarks>
    /// The source sends no offset, so after a move west the clock shows some hours a second time, and a time in
    /// them names two instants. A zone starts at the later of the two clocks, which reads those hours in the zone
    /// before it: no stored reading moves, and the first new ones are read too early, never as the current value.
    /// </remarks>
    public static IReadOnlyList<TimezoneTimelineEntry> EntriesOf(IEnumerable<ConnectorProfileZone> zones)
    {
        var entries = new List<TimezoneTimelineEntry>();
        foreach (var zone in zones)
        {
            var from = DateTime.MinValue;
            if (entries.Count > 0)
            {
                var before = WallClock(entries[^1].Timezone, zone.SeenAt);
                var after = WallClock(zone.Zone, zone.SeenAt);
                from = new[] { before, after, entries[^1].EffectiveFrom.AddTicks(1) }.Max();
            }

            entries.Add(new TimezoneTimelineEntry { EffectiveFrom = from, Timezone = zone.Zone });
        }

        return entries;
    }

    private static DateTime WallClock(string zone, DateTime utc) =>
        DateTime.SpecifyKind(
            TimeZoneInfo.ConvertTimeFromUtc(
                DateTime.SpecifyKind(utc, DateTimeKind.Utc), TimeZoneHelper.GetTimeZoneInfoFromId(zone)),
            DateTimeKind.Unspecified);
}
