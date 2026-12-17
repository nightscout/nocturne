using System.Globalization;
using System.Text;

namespace Nocturne.Core.Models.Authorization;

/// <summary>
/// What an account at an identity provider is called: its user name, or its display name at a provider
/// that has no user names. Shown beside the address, because two accounts at a provider can assert the
/// same one.
/// </summary>
/// <param name="LoginName">The user name the account signs in by; null when the provider gives none.</param>
/// <param name="DisplayName">
/// The name its holder chose to be shown by, kept only when there is no <paramref name="LoginName"/>. It
/// identifies nothing: any number of accounts can have the same one.
/// </param>
public sealed record OidcAccountName(string? LoginName, string? DisplayName)
{
    /// <summary>The width of each column that stores one.</summary>
    public const int MaxLength = 255;

    /// <summary>The most any script puts on one letter: Burmese, with a medial, two vowels and a tone.</summary>
    private const int MaxMarksOnALetter = 4;

    private const int ZeroWidthNonJoiner = 0x200C;
    private const int ZeroWidthJoiner = 0x200D;

    /// <summary>
    /// The name from the <c>preferred_username</c> and <c>name</c> claims, or null when neither says
    /// anything.
    /// </summary>
    public static OidcAccountName? From(string? preferredUsername, string? name)
    {
        if (Clean(preferredUsername) is { } login)
            return new OidcAccountName(login, null);
        return Clean(name) is { } display ? new OidcAccountName(null, display) : null;
    }

    /// <summary>
    /// <paramref name="text"/> without what hides, reorders or overprints text: the account's holder
    /// chooses it, and could make it pass for another account's. What a script needs to write a name
    /// stays (<see cref="Joins"/>, <see cref="IsSelectorFor"/>).
    /// </summary>
    private static string? Clean(string? text)
    {
        if (text is null)
            return null;

        var shown = new StringBuilder(text.Length);
        Rune? last = null;
        Rune? joiner = null;
        var space = false;
        List<Rune>? marks = null;
        var letterEnd = 0;

        foreach (var rune in text.EnumerateRunes())
        {
            if (last is { } selected && IsSelectorFor(selected, rune))
            {
                Append(rune);
            }
            else if (rune.Value is ZeroWidthNonJoiner or ZeroWidthJoiner)
            {
                joiner = last is { } joined && Joins(joined) ? rune : null;
            }
            else if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.SpaceSeparator)
            {
                space = shown.Length > 0;
                last = joiner = null;
                marks = null;
            }
            else if (IsHidden(rune))
            {
                continue;
            }
            else if (!IsStacked(rune))
            {
                if (space)
                    shown.Append(' ');
                space = false;
                Append(rune);
                letterEnd = shown.Length;
                marks = [.. rune.ToString().Normalize(NormalizationForm.FormD).EnumerateRunes().Where(IsStacked)];
            }
            else if (marks is not null && marks.Count < MaxMarksOnALetter && !marks.Contains(rune))
            {
                marks.Add(rune);
                Append(rune);
            }
            else if (marks is not null)
            {
                shown.Length = letterEnd;
                last = joiner = null;
                marks = null;
            }
        }

        return shown.Length == 0 ? null : ColumnText.Fit(shown.ToString(), MaxLength).TrimEnd();

        void Append(Rune rune)
        {
            if (joiner is { } between && Joins(rune))
                shown.Append(between);
            joiner = null;
            shown.Append(rune);
            last = rune;
        }
    }

    /// <summary>A mark that takes no room of its own, so any number of them print over one letter.</summary>
    private static bool IsStacked(Rune rune) =>
        Rune.GetUnicodeCategory(rune) is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark;

    private static bool IsHidden(Rune rune) =>
        rune == Rune.ReplacementChar
        || Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format
            or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator
            or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned
        || IsSelector(rune)
        // Letters, marks and symbols that print nothing.
        || rune.Value is 0x034F or 0x115F or 0x1160 or 0x17B4 or 0x17B5 or 0x2800 or 0x3164 or 0xFFA0
            or 0x16FE4 or 0x1D159;

    /// <summary>
    /// Whether the script of <paramref name="rune"/> writes names with a joiner between two letters:
    /// Persian and the other Arabic scripts, the Indic scripts, Khmer and Mongolian.
    /// </summary>
    private static bool Joins(Rune rune) =>
        (rune.Value is >= 0x0600 and <= 0x0DFF or >= 0x1780 and <= 0x18AF)
        && (Rune.IsLetter(rune) || IsStacked(rune)
            || Rune.GetUnicodeCategory(rune) is UnicodeCategory.SpacingCombiningMark);

    /// <summary>
    /// Whether <paramref name="rune"/> chooses the shape of <paramref name="letter"/>, as it does for
    /// some Japanese family names and in Mongolian.
    /// </summary>
    private static bool IsSelectorFor(Rune letter, Rune rune) => IsSelector(rune) && (IsMongolian(rune)
        ? IsMongolian(letter) && Rune.IsLetter(letter)
        : letter.Value is >= 0x3400 and <= 0x4DBF or >= 0x4E00 and <= 0x9FFF or >= 0xF900 and <= 0xFAFF
            or >= 0x20000 and <= 0x3FFFF);

    private static bool IsSelector(Rune rune) =>
        rune.Value is >= 0x180B and <= 0x180F or >= 0xFE00 and <= 0xFE0F or >= 0xE0100 and <= 0xE01EF;

    private static bool IsMongolian(Rune rune) => rune.Value is >= 0x1800 and <= 0x18AF;
}
