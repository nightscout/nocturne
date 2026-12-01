using Nocturne.Core.Models;

namespace Nocturne.Connectors.CareLink.Utilities;

public static class CareLinkTimestampParser
{
    private const double QuarterHourMs = 900_000;

    /// <summary>The largest offset a <see cref="DateTimeOffset"/> holds.</summary>
    private static readonly TimeSpan MaxUtcOffset = TimeSpan.FromHours(14);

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

    /// <summary>
    /// A pump time as the instant it names, written in the pump's own offset
    /// (<c>2026-11-30T18:59:00.418+01:00</c>), or in UTC when that offset is wider than
    /// <see cref="MaxUtcOffset"/>; null when it does not parse.
    /// </summary>
    /// <remarks>
    /// <para>CareLink writes the pump's wall clock with a zero or absent offset, so the string read as it
    /// stands is off by the pump's offset. A device status's pump clock and IOB time are read as
    /// instants downstream (the pump mode and suspend spans start at the clock), so they carry this
    /// form instead.</para>
    /// <para><see cref="CalculatePumpOffsetMs"/> gives a wider offset for a pump whose date is wrong, or with
    /// no server time to compare it to. The instant is still the one the status is dated.</para>
    /// </remarks>
    public static string? ToPumpTime(string? datetime, double pumpOffsetMs)
    {
        if (ParseSgTimestamp(datetime, pumpOffsetMs) is not { } utc)
            return null;

        var offset = TimeSpan.FromMilliseconds(pumpOffsetMs);
        if (offset.Duration() > MaxUtcOffset)
            offset = TimeSpan.Zero;
        return new DateTimeOffset(utc, TimeSpan.Zero).ToOffset(offset)
            .ToString("yyyy-MM-dd'T'HH:mm:ss.fffzzz", System.Globalization.CultureInfo.InvariantCulture);
    }
}
