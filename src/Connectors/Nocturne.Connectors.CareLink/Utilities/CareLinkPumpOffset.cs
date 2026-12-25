using Nocturne.Connectors.Core.Utilities;
using Nocturne.Core.Models;

namespace Nocturne.Connectors.CareLink.Utilities;

public enum CareLinkPumpOffsetSource
{
    ServerTime,
    TenantZone,
}

/// <summary>
/// The offset a sync reads every pump wall-clock time with, and where it came from.
/// <see cref="ResidualMinutes"/> is the part of the measured difference that quarter-hour rounding
/// dropped (null for a zone offset, which is not measured).
/// </summary>
public sealed record CareLinkPumpOffset(double Ms, CareLinkPumpOffsetSource Source, double? ResidualMinutes)
{
    private const double QuarterHourMs = 900_000;

    /// <summary>Whether the payload's <c>currentServerTime</c> is present; the field reads zero when missing.</summary>
    public static bool HasServerTime(long serverTimeMs) => serverTimeMs > 0;

    /// <summary>
    /// The pump's offset from UTC: the quarter-hour rounded difference between the pump's clock and the
    /// server's time when the payload has both, else the tenant's zone history or profile zone at the
    /// one it has, else null.
    /// </summary>
    /// <remarks>
    /// The server is taken to advance the pump time to its own time even while the pump is not uploading
    /// (<see cref="CareLinkPumpSilence"/>), so the difference is the zone offset plus a few minutes of clock
    /// drift, and no upload lag. A zone offset is
    /// read once at that time, so a sync that spans a clock change reads the records on the other side of it an
    /// hour off.
    /// </remarks>
    public static CareLinkPumpOffset? Resolve(string? pumpTimeString, long serverTimeMs, TenantZone? tenantZone)
    {
        var pumpTimeReads = UploaderTimestamp.TryParse(pumpTimeString, out var pumpLocal);

        if (pumpTimeReads && HasServerTime(serverTimeMs))
        {
            var diffMs = pumpLocal.ToUnixTimeMilliseconds() - serverTimeMs;
            var roundedMs = Math.Round(diffMs / QuarterHourMs) * QuarterHourMs;
            return new CareLinkPumpOffset(roundedMs, CareLinkPumpOffsetSource.ServerTime, (diffMs - roundedMs) / 60_000);
        }

        var offsetMinutes = pumpTimeReads ? tenantZone?.Resolve(pumpLocal.UtcDateTime)?.OffsetMinutes
            : HasServerTime(serverTimeMs) ? tenantZone?.OffsetMinutesAt(serverTimeMs.ToUtcDateTime())
            : null;

        return offsetMinutes is { } minutes
            ? new CareLinkPumpOffset(
                TimeSpan.FromMinutes(minutes).TotalMilliseconds, CareLinkPumpOffsetSource.TenantZone, null)
            : null;
    }
}
