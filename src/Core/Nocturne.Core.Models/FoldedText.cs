using System.Globalization;

namespace Nocturne.Core.Models;

/// <summary>Caller-supplied text made safe to put in a log line or quote in a refusal.</summary>
public static class FoldedText
{
    /// <summary>
    /// <paramref name="text"/> with every unsafe character replaced by a space: logs reach a line-oriented
    /// console exporter and are shipped verbatim over OTLP, so such a character forges log lines or spoofs how they read.
    /// </summary>
    public static string Fold(string text)
    {
        // Every log record passes here, and nearly every text in one is plain ASCII.
        if (!text.AsSpan().ContainsAnyExceptInRange(' ', '~') || !text.Any(IsUnsafe))
            return text;

        return string.Create(text.Length, text, static (span, source) =>
        {
            for (var i = 0; i < source.Length; i++)
                span[i] = IsUnsafe(source[i]) ? ' ' : source[i];
        });
    }

    /// <summary><paramref name="text"/> cut as <see cref="ColumnText.Fit"/> cuts it to <paramref name="length"/>, then folded.</summary>
    public static string Capped(string text, int length) => Fold(ColumnText.Fit(text, length));

    /// <summary>
    /// Control characters (which include ESC, so ANSI sequences are covered), Unicode format
    /// characters such as the right-to-left override, and the line and paragraph separators.
    /// </summary>
    private static bool IsUnsafe(char value) =>
        char.IsControl(value)
        || char.GetUnicodeCategory(value) is UnicodeCategory.Format
            or UnicodeCategory.LineSeparator
            or UnicodeCategory.ParagraphSeparator;
}
