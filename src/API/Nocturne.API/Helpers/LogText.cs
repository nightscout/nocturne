using Nocturne.Core.Models;

namespace Nocturne.API.Helpers;

/// <summary>
/// Renders caller-supplied text safe to quote in a refusal. A log call needs none of it: the log pipeline
/// cleans every record.
/// </summary>
internal static class LogText
{
    /// <summary>Cap on a client value quoted in a refusal, the cut marker included.</summary>
    public const int MaxQuotedLength = 64;

    private const string CutMarker = "...";

    /// <summary>
    /// A client value as a refusal quotes it: unsafe characters folded to spaces, and a value over
    /// <see cref="MaxQuotedLength"/> cut to end with <c>...</c> within that length, so a client cannot
    /// make a response body carry its whole input.
    /// </summary>
    /// <returns>The quoted text, or <c>(none)</c> for null.</returns>
    public static string Quote(string? value)
    {
        if (value is null)
            return "(none)";
        if (value.Length <= MaxQuotedLength)
            return FoldedText.Fold(value);

        return FoldedText.Capped(value, MaxQuotedLength - CutMarker.Length) + CutMarker;
    }

    /// <summary>
    /// Several client values as one refusal quotes them: joined with <c>, </c> and quoted as a whole,
    /// so the list is held to <see cref="MaxQuotedLength"/> however many values the client sent.
    /// </summary>
    public static string QuoteList(IEnumerable<string> values) => Quote(string.Join(", ", values));
}
