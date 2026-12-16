using System.Globalization;

namespace Nocturne.Core.Models;

/// <summary>
/// Formats an instant as the ISO-8601 UTC text with milliseconds Nightscout writes
/// (<c>2026-12-03T04:00:00.000Z</c>).
/// </summary>
public static class IsoTimestamp
{
    private const string Pattern = "yyyy-MM-dd'T'HH:mm:ss.fff'Z'";

    /// <summary>
    /// Formats <paramref name="at"/> as <see cref="DateTimeUtcExtensions.ToMills"/> reads it: a Local value
    /// is converted to UTC, and a Utc or Unspecified one is written as its clock reads.
    /// </summary>
    public static string Format(DateTime at) => at.AsUtc().ToString(Pattern, CultureInfo.InvariantCulture);

    public static string Format(DateTimeOffset at) => Format(at.UtcDateTime);

    public static bool TryParse(string? value, out DateTimeOffset at) =>
        DateTimeOffset.TryParseExact(value, Pattern, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out at);

    public static string FromUnixMilliseconds(long mills) =>
        Format(DateTimeOffset.FromUnixTimeMilliseconds(mills));
}
