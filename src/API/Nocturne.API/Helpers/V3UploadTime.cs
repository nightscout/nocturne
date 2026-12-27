using System.Globalization;
using System.Text.Json;
using Nocturne.Core.Models;

namespace Nocturne.API.Helpers;

/// <summary>
/// Reads a v3 <c>date</c> or <c>created_at</c>, or the <c>Last-Modified</c> of a history request, as Nightscout 15.0.9's <c>parseToMoment</c> does
/// (<c>lib/api3/shared/dateTools.js</c>): Unix milliseconds, Unix seconds, or ISO 8601 or RFC 2822 text.
/// </summary>
internal static class V3UploadTime
{
    /// <summary>The year 2000. A smaller number is read as seconds.</summary>
    internal const long MinMills = 946_684_800_000;

    /// <summary>The last instant a JavaScript date holds, which is later than a stored time can be.</summary>
    private const double MaxMills = 8.64e15;

    /// <summary>
    /// The instant and its offset in minutes, or null when the value gives none. A number is read in the
    /// server's zone, which is UTC.
    /// </summary>
    internal static (long Mills, int Offset)? Read(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => Read(value.GetString()!),
        JsonValueKind.Number => FromNumber(value.GetDouble()),
        _ => null,
    };

    /// <inheritdoc cref="Read(JsonElement)"/>
    internal static (long Mills, int Offset)? Read(string text)
    {
        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
            return FromNumber(number);

        return UploaderTimestamp.TryParse(text, out var parsed) && parsed.ToUnixTimeMilliseconds() >= MinMills
            ? (parsed.ToUnixTimeMilliseconds(), (int)parsed.Offset.TotalMinutes)
            : null;
    }

    internal static bool IsNumber(string text) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out _);

    private static (long Mills, int Offset)? FromNumber(double mills)
    {
        if (mills < MinMills)
            mills *= 1000;
        return mills is >= MinMills and <= MaxMills ? ((long)Math.Truncate(mills), 0) : null;
    }
}
