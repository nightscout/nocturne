using System.Globalization;
using System.Text.RegularExpressions;

namespace Nocturne.Core.Models;

/// <summary>
/// Parses timestamp strings sent by uploaders, remote Nightscout-compatible sources and query
/// strings.
/// </summary>
/// <remarks>
/// An explicit <c>Z</c> or offset is honoured and kept on the result; a zone-less string is read
/// as UTC rather than as the API host's local time, so the instant it resolves to never depends
/// on the host's time zone. Culture-invariant, so an ambiguous numeric date is always read
/// month-first. A JavaScript <c>Date.toString()</c> string and an ISO string with a bracketed zone
/// suffix, which moment reads, are read by their offset, and the zone name is ignored.
/// </remarks>
public static partial class UploaderTimestamp
{
    public static bool TryParse(string? value, out DateTimeOffset result) =>
        TryParse(value, out result, out _);

    /// <summary>
    /// <see cref="TryParse(string?, out DateTimeOffset)"/> that also says what zone the string
    /// itself named, since the result of a zone-less string is indistinguishable from a UTC one.
    /// </summary>
    public static bool TryParse(string? value, out DateTimeOffset result, out TimestampZone zone)
    {
        zone = TimestampZone.None;
        if (value is null)
        {
            result = default;
            return false;
        }

        if (
            DateTimeOffset.TryParse(
                value,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal,
                out result
            )
        )
        {
            zone = NamedZone(value);
            return true;
        }

        if (TryParseDateToString(value, out result))
        {
            zone = TimestampZone.Offset;
            return true;
        }

        return TryParseBracketedZone(value, out result, out zone);
    }

    /// <summary>The parsed instant as a UTC <see cref="DateTime"/>, or null when it does not parse.</summary>
    public static DateTime? ParseUtcDateTime(string? value) =>
        TryParse(value, out var parsed) ? parsed.UtcDateTime : null;

    private static bool TryParseDateToString(string value, out DateTimeOffset result)
    {
        result = default;
        var match = DateToStringPattern().Match(value);
        if (!match.Success)
        {
            return false;
        }

        return DateTimeOffset.TryParseExact(
            $"{match.Groups["local"].Value} {match.Groups["sign"].Value}{match.Groups["oh"].Value}:{match.Groups["om"].Value}",
            "MMM d yyyy HH:mm:ss zzz",
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal,
            out result
        );
    }

    /// <summary>A bracketed zone names no offset, so the string before it has to.</summary>
    private static bool TryParseBracketedZone(
        string value,
        out DateTimeOffset result,
        out TimestampZone zone
    )
    {
        result = default;
        zone = TimestampZone.None;
        var match = BracketedZonePattern().Match(value);
        if (
            !match.Success
            || !DateTimeOffset.TryParse(
                match.Groups["iso"].Value,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal,
                out result
            )
        )
        {
            return false;
        }

        zone = NamedZone(match.Groups["iso"].Value);
        return zone != TimestampZone.None;
    }

    private static TimestampZone NamedZone(string value) =>
        DateTime.TryParse(
            value,
            CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind,
            out var parsed
        )
            ? parsed.Kind switch
            {
                DateTimeKind.Utc => TimestampZone.Utc,
                DateTimeKind.Local => TimestampZone.Offset,
                _ => TimestampZone.None,
            }
            : TimestampZone.None;

    [GeneratedRegex(
        @"^\s*[A-Za-z]{3} (?<local>[A-Za-z]{3} \d{1,2} \d{4} \d{2}:\d{2}:\d{2}) GMT(?<sign>[+-])(?<oh>\d{2})(?<om>\d{2})(?: \(.*\))?\s*$",
        RegexOptions.CultureInvariant
    )]
    private static partial Regex DateToStringPattern();

    [GeneratedRegex(@"^(?<iso>.+?)\[[^\[\]]+\]\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex BracketedZonePattern();
}

/// <summary>What zone a timestamp string named for itself.</summary>
public enum TimestampZone
{
    /// <summary>No zone, which <see cref="UploaderTimestamp"/> reads as UTC.</summary>
    None,

    /// <summary><c>Z</c> or <c>GMT</c>, UTC with no offset spelled out.</summary>
    Utc,

    /// <summary>A numeric offset such as <c>+01:00</c> or <c>GMT-0500</c>, including <c>+00:00</c>.</summary>
    Offset,
}
