using System.Globalization;

namespace Nocturne.Core.Models;

/// <summary>
/// The precision a record's time is kept at. The legacy APIs name a record by its Unix milliseconds and
/// find it again by that instant, so the store keeps every record time at the millisecond, and a time
/// compared with a stored one is cut the same way first.
/// </summary>
public static class RecordTime
{
    /// <summary><paramref name="value"/> truncated to the millisecond, keeping its <see cref="DateTime.Kind"/>.</summary>
    public static DateTime AtMillisecond(DateTime value) =>
        value.AddTicks(-(value.Ticks % TimeSpan.TicksPerMillisecond));

    /// <summary>
    /// An uploaded time as the store keeps a record time, so it compares exactly with the times read back; null
    /// when it does not parse.
    /// </summary>
    public static DateTime? ParseUploaded(string? timestamp) =>
        UploaderTimestamp.ParseUtcDateTime(timestamp) is { } parsed ? AtMillisecond(parsed) : null;

    /// <summary>
    /// <paramref name="timestamp"/> as sent, or the time it names when it is longer than its column of
    /// <paramref name="length"/>: a date string such as JavaScript's with a long zone name does not parse once cut. One
    /// that names no time stays as sent.
    /// </summary>
    public static string? FitUploaded(string? timestamp, int length) =>
        timestamp?.Length > length && ParseUploaded(timestamp) is { } at
            ? at.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture)
            : timestamp;
}
