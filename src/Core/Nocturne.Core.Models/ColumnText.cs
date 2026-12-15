namespace Nocturne.Core.Models;

/// <summary>Text as a column of a fixed width holds it.</summary>
public static class ColumnText
{
    /// <summary><paramref name="text"/> cut to <paramref name="length"/> characters, never inside a surrogate pair.</summary>
    public static string Fit(string text, int length) =>
        text.Length <= length ? text : text[..(char.IsHighSurrogate(text[length - 1]) ? length - 1 : length)];

    /// <summary><paramref name="text"/> as <see cref="Fit"/> cuts it, marked with "..." when it was longer.</summary>
    public static string Cut(string text, int length) =>
        text.Length <= length ? text : Fit(text, length) + "...";
}
