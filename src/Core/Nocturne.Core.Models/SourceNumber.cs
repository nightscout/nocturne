using System.Globalization;
using System.Text.Json;

namespace Nocturne.Core.Models;

/// <summary>
/// Reads a finite number a source, an uploader, a query or a setting gives, the same whatever the
/// server's culture is. No reading takes a thousands separator.
/// </summary>
public static class SourceNumber
{
    /// <summary>
    /// Reads a text whose sender's locale may write a decimal comma. The comma or the point is the
    /// decimal separator: "1,234" is 1.234. A text with more than one separator can be read two ways
    /// and is refused.
    /// </summary>
    public static bool TryParse(string? text, out double value) =>
        TryParseInvariant(text?.Replace(',', '.'), out value);

    /// <summary>Reads a text whose format has only the decimal point: "1,5" is no number.</summary>
    public static bool TryParseInvariant(string? text, out double value)
    {
        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && double.IsFinite(value))
            return true;

        value = 0;
        return false;
    }

    /// <summary>
    /// The number a boxed value holds, or null when it holds none. A number is never read through its
    /// text, which follows the server's culture; a string is read by <see cref="TryParseInvariant"/>.
    /// </summary>
    public static double? Of(object? value) => value switch
    {
        double number => Finite(number),
        float number => Finite(number),
        decimal number => (double)number,
        int number => number,
        long number => number,
        JsonElement { ValueKind: JsonValueKind.Number } number => Finite(number.GetDouble()),
        JsonElement { ValueKind: JsonValueKind.String } text => Of(text.GetString()),
        string text => TryParseInvariant(text, out var parsed) ? parsed : null,
        _ => null,
    };

    private static double? Finite(double value) => double.IsFinite(value) ? value : null;
}
