using Nocturne.Core.Models;

namespace Nocturne.Connectors.CareLink.Utilities;

public static class CareLinkTimestampParser
{
    private const double QuarterHourMs = 900_000;

    /// <remarks>
    /// The server advances <paramref name="pumpTimeString"/> to its own time even while the pump is not
    /// uploading, so its difference from <paramref name="serverTimeMs"/> is the zone offset plus a few
    /// minutes of clock drift, and no upload lag.
    /// </remarks>
    public static double CalculatePumpOffsetMs(string pumpTimeString, long serverTimeMs)
    {
        if (!UploaderTimestamp.TryParse(pumpTimeString, out var pumpLocal))
            return 0;

        var pumpAsUtcMs = pumpLocal.ToUnixTimeMilliseconds();
        var diffMs = pumpAsUtcMs - serverTimeMs;

        return Math.Round(diffMs / QuarterHourMs) * QuarterHourMs;
    }

    public static DateTime? ParseSgTimestamp(string? datetime, double pumpOffsetMs)
    {
        if (string.IsNullOrEmpty(datetime))
            return null;

        if (!UploaderTimestamp.TryParse(datetime, out var localTime))
            return null;

        var localMs = localTime.ToUnixTimeMilliseconds();
        var utcMs = localMs - (long)pumpOffsetMs;

        return utcMs.ToUtcDateTime();
    }
}
