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
    /// Returns the IANA zone id for the given CareLink <c>clientTimeZoneName</c>, or null when the
    /// name is blank, unresolved, or resolves to UTC.
    /// </summary>
    /// <param name="clientTimeZoneName">The name as the payload has it.</param>
    /// <param name="pumpOffsetMs">The pump's measured offset from UTC, or null when there is none.</param>
    /// <param name="serverTimeMs">When that offset was measured.</param>
    /// <remarks>
    /// Where a name covers a zone with summer time and one without, the pump's offset tells them apart while
    /// summer time is in force. For the rest of the year the two read the same, and the one with summer time,
    /// where more people live, is returned. A pump whose clock was not moved to summer time reads as the zone
    /// without it.
    /// </remarks>
    public static string? ResolveIana(string? clientTimeZoneName, double? pumpOffsetMs = null, long serverTimeMs = 0)
    {
        if (ZoneOfName(clientTimeZoneName) is not { } zone)
            return null;

        return pumpOffsetMs is { } offsetMs
            && DisplayNameToIanaWithoutSummerTime.TryGetValue(clientTimeZoneName!.Trim(), out var withoutSummerTime)
            && OffsetMs(zone, serverTimeMs) != offsetMs
            && OffsetMs(withoutSummerTime, serverTimeMs) == offsetMs
                ? withoutSummerTime
                : zone;
    }

    private static double OffsetMs(string zone, long atMs) =>
        TimeZoneHelper.GetTimeZoneInfoFromId(zone)
            .GetUtcOffset(DateTimeOffset.FromUnixTimeMilliseconds(atMs)).TotalMilliseconds;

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
