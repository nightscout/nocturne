using Nocturne.Connectors.CareLink.Utilities;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.DeviceStatuses;

/// <summary>
/// The pump clocks the CareLink connector stored as CareLink sends them, before it wrote them as
/// <see cref="CareLinkTimestampParser.ToPumpTime"/> does. The snapshot's date is that wall clock less the
/// pump's offset, a whole number of quarter hours
/// (<see cref="CareLinkTimestampParser.CalculatePumpOffsetMs"/>), so the offset is read back exactly from the difference, and a
/// clock that already names the snapshot's instant, as a UTC pump's does, is left alone.
/// </summary>
internal static class CareLinkPumpClocks
{
    private static readonly TimeSpan LargestOffset = TimeSpan.FromHours(14);

    private static readonly TimeSpan OffsetStep = TimeSpan.FromMinutes(15);

    /// <summary>
    /// The pump's offset that <paramref name="clock"/> was written without, for a snapshot dated
    /// <paramref name="timestamp"/>; null when the clock already names that instant, carries an offset of
    /// its own, or differs from it by no whole number of quarter hours.
    /// </summary>
    public static TimeSpan? MisdatedBy(DateTime timestamp, string clock)
    {
        if (!UploaderTimestamp.TryParse(clock, out var read) || read.Offset != TimeSpan.Zero)
            return null;

        var offset = RecordTime.AtMillisecond(read.UtcDateTime) - RecordTime.AtMillisecond(timestamp);
        return offset != TimeSpan.Zero && offset.Ticks % OffsetStep.Ticks == 0 && offset.Duration() <= LargestOffset
            ? offset
            : null;
    }

    /// <summary>
    /// <paramref name="snapshot"/> with its pump clock, and its pump IOB time when that too has no offset,
    /// written as the connector writes them now; null when its clock is not misdated (<see cref="MisdatedBy"/>).
    /// </summary>
    public static PumpSnapshot? Corrected(PumpSnapshot snapshot)
    {
        if (snapshot.Clock is not { } clock || MisdatedBy(snapshot.Timestamp, clock) is not { } offset)
            return null;

        var offsetMs = offset.TotalMilliseconds;
        snapshot.Clock = CareLinkTimestampParser.ToPumpTime(clock, offsetMs);
        snapshot.AdditionalProperties = UploadedExtras.WithPumpIobTimestamp(
            snapshot.AdditionalProperties,
            time => UploaderTimestamp.TryParse(time, out var read) && read.Offset == TimeSpan.Zero
                ? CareLinkTimestampParser.ToPumpTime(time, offsetMs)
                : null);
        return snapshot;
    }
}
