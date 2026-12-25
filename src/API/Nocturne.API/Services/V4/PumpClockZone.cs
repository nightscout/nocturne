using System.Globalization;
using Nocturne.Core.Models;

namespace Nocturne.API.Services.V4;

/// <summary>
/// Gives a pump clock sent as the device's wall time, with no zone, the offset it was read at. The pump-mode fold
/// takes the start of a suspension from the clock, and reads one with no zone as UTC.
/// </summary>
internal static class PumpClockZone
{
    private static readonly TimeSpan OffsetStep = TimeSpan.FromMinutes(15);

    private static readonly TimeSpan LargestOffset = TimeSpan.FromHours(14);

    /// <summary>
    /// <paramref name="clock"/> with an offset: <paramref name="utcOffsetMinutes"/>, or when that is not sent the
    /// whole number of quarter hours nearest to how far the clock is from <paramref name="timestamp"/>. A clock
    /// that names a zone, does not parse, or gives no possible offset or instant is returned as sent.
    /// </summary>
    public static string? Named(string? clock, DateTimeOffset timestamp, int? utcOffsetMinutes)
    {
        if (!UploaderTimestamp.TryParse(clock, out var read, out var zone) || zone != TimestampZone.None)
            return clock;

        var offset = utcOffsetMinutes is { } sent
            ? TimeSpan.FromMinutes(sent)
            : OffsetStep * Math.Round((read.UtcDateTime - timestamp.UtcDateTime) / OffsetStep);
        var utcTicks = read.Ticks - offset.Ticks;
        return offset.Duration() <= LargestOffset && utcTicks >= DateTime.MinValue.Ticks && utcTicks <= DateTime.MaxValue.Ticks
            ? new DateTimeOffset(read.DateTime, offset).ToString("yyyy-MM-dd'T'HH:mm:ss.fffzzz", CultureInfo.InvariantCulture)
            : clock;
    }
}
