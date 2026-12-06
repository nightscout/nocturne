namespace Nocturne.Core.Models;

/// <summary>Text as a column of a fixed width holds it.</summary>
public static class ColumnText
{
    /// <summary><paramref name="text"/> cut to <paramref name="length"/> characters, never inside a surrogate pair.</summary>
    public static string Fit(string text, int length) =>
        text.Length <= length ? text : text[..(char.IsHighSurrogate(text[length - 1]) ? length - 1 : length)];
}
