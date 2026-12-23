using System.Globalization;

namespace Nocturne.Connectors.Core.Utilities;

/// <summary>
///     Reads a number a source or a setting gives as text, which the sender's locale may write with a
///     decimal comma.
/// </summary>
public static class SourceNumber
{
    /// <summary>
    ///     Reads <paramref name="text"/> with its comma or its point as the decimal separator, never as
    ///     a thousands separator: "1,234" is 1.234. A text with more than one separator can be read two
    ///     ways and is refused, as is one that is not a finite number.
    /// </summary>
    public static bool TryParse(string? text, out double value)
    {
        if (double.TryParse(text?.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out value)
            && double.IsFinite(value))
            return true;

        value = 0;
        return false;
    }
}
