using System.Globalization;
using Nocturne.Core.Models;

namespace Nocturne.API.Helpers;

/// <summary>
/// Renders caller-supplied text safe to put in a log line or to quote in a refusal.
/// </summary>
internal static class LogText
{
    /// <summary>Cap on a logged caller-supplied value, which is attacker-controlled free text.</summary>
    private const int MaxLoggedLength = 200;

    /// <summary>Cap on a client value quoted in a refusal, the cut marker included.</summary>
    public const int MaxQuotedLength = 64;

    private const string CutMarker = "...";

    /// <summary>
    /// Logs reach a line-oriented console exporter and are shipped verbatim over OTLP, so a control,
    /// format or line-separator character in a header value forges log lines or spoofs how they read.
    /// </summary>
    /// <returns>The value capped and with every unsafe character folded to a space, or <c>(none)</c> when it is empty.</returns>
    public static string Sanitize(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return "(none)";

        return Fold(ColumnText.Fit(value, MaxLoggedLength));
    }

    /// <summary>
    /// A client value as a refusal quotes it: unsafe characters folded to spaces, and a value over
    /// <see cref="MaxQuotedLength"/> cut to end with <c>...</c> within that length, so a client cannot
    /// make a response body or a log of it carry its whole input.
    /// </summary>
    /// <returns>The quoted text, or <c>(none)</c> for null.</returns>
    public static string Quote(string? value)
    {
        if (value is null)
            return "(none)";
        if (value.Length <= MaxQuotedLength)
            return Fold(value);

        return Fold(ColumnText.Fit(value, MaxQuotedLength - CutMarker.Length)) + CutMarker;
    }

    /// <summary>
    /// Several client values as one refusal quotes them: joined with <c>, </c> and quoted as a whole,
    /// so the list is held to <see cref="MaxQuotedLength"/> however many values the client sent.
    /// </summary>
    public static string QuoteList(IEnumerable<string> values) => Quote(string.Join(", ", values));

    private static string Fold(string text) =>
        string.Create(text.Length, text, static (span, source) =>
        {
            for (var i = 0; i < source.Length; i++)
                span[i] = IsUnsafe(source[i]) ? ' ' : source[i];
        });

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
