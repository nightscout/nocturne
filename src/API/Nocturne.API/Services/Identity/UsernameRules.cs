using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Nocturne.API.Services.Identity;

/// <summary>
/// The format and reserved names a username chosen at enrolment, by a new owner or an invitee, must
/// respect, and the username an access request is given from its display name.
/// </summary>
public static partial class UsernameRules
{
    public const string FormatMessage =
        "Username must be 3-32 characters: letters, numbers, dots, underscores, and hyphens";

    public const string ReservedMessage = "This username is reserved";

    public const string TakenMessage = "This username is already taken";

    private const int MinLength = 3;

    private const int MaxLength = 32;

    private static readonly char[] Edges = ['.', '_', '-'];

    private static readonly HashSet<string> Reserved = ["admin", "system"];

    [GeneratedRegex(@"^[a-z0-9][a-z0-9._\-]{1,30}[a-z0-9]$")]
    private static partial Regex Pattern();

    [GeneratedRegex(@"[^a-z0-9._]+")]
    private static partial Regex Unusable();

    /// <summary>Lower-cases and trims a username as it is stored.</summary>
    public static string Normalize(string username) => username.Trim().ToLowerInvariant();

    /// <summary>Why <paramref name="normalized"/> cannot be used, or null when it can.</summary>
    public static string? Refusal(string normalized) =>
        !Pattern().IsMatch(normalized) ? FormatMessage
        : Reserved.Contains(normalized) ? ReservedMessage
        : null;

    /// <summary>
    /// The first username made from <paramref name="name"/> that <see cref="Refusal"/> passes and
    /// <paramref name="isHeld"/> does not hold: the name itself, then it with <c>-2</c>, <c>-3</c>, and on.
    /// </summary>
    /// <remarks>
    /// The name is <see cref="Normalize"/>d with its accents dropped, each run of characters a
    /// username cannot hold becomes one hyphen, and it is cut to the longest a username may be and
    /// padded with <c>0</c> to the shortest. A name with nothing left becomes <c>member-</c> and four
    /// random characters.
    /// </remarks>
    /// <param name="name">A display name, or a username that may break the rules.</param>
    /// <param name="isHeld">Whether a member already holds a candidate.</param>
    public static async Task<string> FirstFreeAsync(string name, Func<string, Task<bool>> isHeld)
    {
        var username = FromName(name);
        for (var variant = 1; ; variant++)
        {
            var suffix = $"-{variant}";
            var candidate = variant == 1 ? username : Cut(username, MaxLength - suffix.Length) + suffix;
            if (Refusal(candidate) is null && !await isHeld(candidate))
                return candidate;
        }
    }

    private static string FromName(string name)
    {
        var letters = Normalize(name).Normalize(NormalizationForm.FormD)
            .Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark);
        var username = Cut(Unusable().Replace(string.Concat(letters), "-").TrimStart(Edges), MaxLength);
        return username.Length == 0
            ? $"member-{RandomNumberGenerator.GetString("abcdefghijklmnopqrstuvwxyz0123456789", 4)}"
            : username.PadRight(MinLength, '0');
    }

    private static string Cut(string username, int length) =>
        username[..Math.Min(username.Length, length)].TrimEnd(Edges);
}
