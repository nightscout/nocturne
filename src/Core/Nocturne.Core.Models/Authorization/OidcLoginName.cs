using System.Globalization;

namespace Nocturne.Core.Models.Authorization;

/// <summary>
/// The name a person knows their account at an identity provider by: its user name
/// (<c>preferred_username</c>), or its display name at a provider that has no user names. Shown
/// beside the address, because two accounts at a provider can assert the same one.
/// </summary>
public static class OidcLoginName
{
    /// <summary>The width of the columns that store it.</summary>
    public const int MaxLength = 255;

    /// <summary>
    /// The first of the two that names the account, or null. Control and format characters are
    /// dropped: the provider's account holder chooses the text, and one that reverses or hides part
    /// of it could pass for another account.
    /// </summary>
    public static string? From(string? preferredUsername, string? name) => Clean(preferredUsername) ?? Clean(name);

    private static string? Clean(string? text)
    {
        if (text is null)
            return null;

        var shown = string.Concat(text.Where(c =>
            !char.IsControl(c) && char.GetUnicodeCategory(c) is not UnicodeCategory.Format)).Trim();
        return shown.Length == 0 ? null : ColumnText.Fit(shown, MaxLength);
    }
}
