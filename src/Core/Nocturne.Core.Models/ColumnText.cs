using System.Diagnostics.CodeAnalysis;
using Nocturne.Core.Constants;

namespace Nocturne.Core.Models;

/// <summary>Text as a column of a fixed width holds it.</summary>
public static class ColumnText
{
    /// <summary><paramref name="text"/> cut to <paramref name="length"/> characters, never inside a surrogate pair.</summary>
    public static string Fit(string text, int length) =>
        text.Length <= length ? text : text[..(char.IsHighSurrogate(text[length - 1]) ? length - 1 : length)];

    /// <summary>
    /// <paramref name="name"/> as the <c>device</c> and <c>app</c> columns of a V4 record hold it. A record keeps no
    /// more of a longer name, so a sent name is compared with a stored one only in this form.
    /// </summary>
    [return: NotNullIfNotNull(nameof(name))]
    public static string? DeviceOrApp(string? name) =>
        name is null ? null : Fit(name, RecordColumnLengths.Provenance);

    /// <summary>
    /// <paramref name="text"/> as <see cref="Fit"/> cuts it, followed by <paramref name="marker"/> when it was longer,
    /// so a cut result runs past <paramref name="length"/> by the marker.
    /// </summary>
    public static string Cut(string text, int length, string marker = "...") =>
        text.Length <= length ? text : Fit(text, length) + marker;
}
