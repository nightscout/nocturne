namespace Nocturne.Core.Models;

/// <summary>
/// Reads a bound <see cref="DateTime"/> as a UTC instant. A zone-less value is UTC, not host local.
/// </summary>
public static class DateTimeUtcExtensions
{
    public static DateTime AsUtc(this DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
    };

    /// <summary>The Unix milliseconds of <paramref name="value"/> read as a UTC instant.</summary>
    public static long ToMills(this DateTime value) => new DateTimeOffset(value.AsUtc()).ToUnixTimeMilliseconds();

    /// <summary>
    /// <paramref name="value"/> plus <paramref name="hours"/>, or null when no <see cref="DateTime"/> holds the
    /// result, for a sum of two stored values.
    /// </summary>
    public static DateTime? AddHoursOrNull(this DateTime value, double hours) =>
        hours <= (DateTime.MaxValue - value).TotalHours - 1 && hours >= (DateTime.MinValue - value).TotalHours + 1
            ? value.AddHours(hours)
            : null;

    /// <summary>The UTC instant of <paramref name="mills"/> Unix milliseconds; throws outside the range <see cref="DateTimeOffset"/> holds.</summary>
    public static DateTime ToUtcDateTime(this long mills) => DateTimeOffset.FromUnixTimeMilliseconds(mills).UtcDateTime;
}
