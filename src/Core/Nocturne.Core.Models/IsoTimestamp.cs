using System.Globalization;

namespace Nocturne.Core.Models;

/// <summary>
/// Formats an instant as the ISO-8601 UTC text with milliseconds Nightscout writes
/// (<c>2026-12-03T04:00:00.000Z</c>).
/// </summary>
public static class IsoTimestamp
{
    private const string Pattern = "yyyy-MM-dd'T'HH:mm:ss.fff'Z'";

    /// <summary>Formats <paramref name="utc"/>, whose clock reading is taken as UTC.</summary>
    public static string Format(DateTime utc) => utc.ToString(Pattern, CultureInfo.InvariantCulture);

    public static string Format(DateTimeOffset at) => Format(at.UtcDateTime);

    public static string FromUnixMilliseconds(long mills) =>
        Format(DateTimeOffset.FromUnixTimeMilliseconds(mills));
}
