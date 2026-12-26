using Nocturne.Core.Models;

namespace Nocturne.Connectors.CareLink.Utilities;

/// <summary>
/// Resolves CareLink's <c>clientTimeZoneName</c> to an IANA zone id suitable for seeding the tenant
/// timezone timeline.
/// </summary>
/// <remarks>
/// CareLink reports a Windows DISPLAY name (e.g. "Australian Western Standard Time"), which is neither
/// a valid Windows id ("W. Australia Standard Time") nor an IANA zone, so the framework converters
/// can't resolve it. Resolution order: try the framework (handles genuine IANA/Windows ids) → fall
/// back to a curated display-name map → otherwise return null so the caller skips seeding. Never
/// returns "UTC" or a fixed offset: an unresolved zone is skipped, not silently defaulted to UTC.
/// </remarks>
public static class CareLinkTimezoneResolver
{
    private static readonly Dictionary<string, string> DisplayNameToIana = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Australian Western Standard Time"] = "Australia/Perth",
        ["Australian Central Standard Time"] = "Australia/Adelaide",
        ["Australian Central Western Standard Time"] = "Australia/Eucla",
        ["Australian Eastern Standard Time"] = "Australia/Sydney",
    };

    /// <summary>
    /// The zone without summer time that shares its display name with the zone <see cref="ZoneOfName"/> gives.
    /// </summary>
    private static readonly Dictionary<string, string> DisplayNameToIanaWithoutSummerTime = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Australian Central Standard Time"] = "Australia/Darwin",
        ["Australian Eastern Standard Time"] = "Australia/Brisbane",
    };

    /// <summary>
    /// The zone the timeline of a tenant without one starts with, or null when nothing names one. A payload that
    /// names no zone, or UTC, gives none by itself.
    /// </summary>
    /// <param name="clientTimeZoneName">The name as the payload has it.</param>
    /// <param name="setupZone">The zone a person gave Nocturne, or null when nobody did.</param>
    /// <param name="pumpOffsetMs">The pump's measured offset from UTC, or null when there is none.</param>
    /// <param name="atMs">When that offset was measured, else now.</param>
    /// <remarks>
    /// The setup zone stands when the name can mean it, or when the pump's offset fits it: a pump whose clock was not
    /// moved to summer time fits only the wrong one of two zones, and a person knows better. Otherwise, where a name
    /// covers a zone with summer time and one without, the pump's offset tells them apart while summer time is in
    /// force. For the rest of the year the two read the same, and the one with summer time, where more people live, is
    /// a guess that a person has to confirm.
    /// </remarks>
    public static CareLinkOriginZone? Resolve(string? clientTimeZoneName, string? setupZone, double? pumpOffsetMs, long atMs)
    {
        var zone = ZoneOfName(clientTimeZoneName);
        var withoutSummerTime = zone is null
            ? null
            : DisplayNameToIanaWithoutSummerTime.GetValueOrDefault(clientTimeZoneName!.Trim());

        if (TimeZoneHelper.ToPlaceIanaIdOrNull(setupZone) is { } setup
            && (SameClock(setup, zone, atMs) || SameClock(setup, withoutSummerTime, atMs) || Fits(setup)))
            return new CareLinkOriginZone(setup);

        if (zone is null)
            return null;
        if (withoutSummerTime is null || (Fits(zone) && !Fits(withoutSummerTime)))
            return new CareLinkOriginZone(zone);

        return Fits(withoutSummerTime) && !Fits(zone)
            ? new CareLinkOriginZone(withoutSummerTime)
            : new CareLinkOriginZone(zone, withoutSummerTime);

        bool Fits(string id) => TimeZoneHelper.OffsetMills(TimeZoneHelper.GetTimeZoneInfoFromId(id), atMs) == pumpOffsetMs;
    }

    private static bool SameClock(string setup, string? named, long atMs) =>
        named is not null
        && TimeZoneHelper.SameClock(
            TimeZoneHelper.GetTimeZoneInfoFromId(setup), TimeZoneHelper.GetTimeZoneInfoFromId(named), atMs);

    private static string? ZoneOfName(string? clientTimeZoneName)
    {
        if (string.IsNullOrWhiteSpace(clientTimeZoneName))
            return null;

        var name = clientTimeZoneName.Trim();

        // Framework first: resolves real IANA or Windows ids directly.
        var tz = TimeZoneHelper.GetTimeZoneInfoFromId(name);
        if (tz.Id != TimeZoneInfo.Utc.Id)
            return ToIana(tz.Id);

        // The framework returns UTC on failure; fall back to the curated display-name map.
        if (DisplayNameToIana.TryGetValue(name, out var mapped))
            return mapped;

        return null;
    }

    private static string ToIana(string timeZoneId) =>
        TimeZoneInfo.TryConvertWindowsIdToIanaId(timeZoneId, out var iana) ? iana : timeZoneId;
}

/// <summary>The zone a timeline starts with.</summary>
/// <param name="Id">Its IANA id.</param>
/// <param name="Alternative">The other zone it can as well be, when <paramref name="Id"/> is a guess.</param>
public sealed record CareLinkOriginZone(string Id, string? Alternative = null);
