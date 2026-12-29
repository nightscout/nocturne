using System.Text.RegularExpressions;
using Nocturne.Connectors.Core.Utilities;

namespace Nocturne.Connectors.Tidepool.Services;

/// <summary>
///     Which Tidepool user a connector reads: the signed-in account, or the user its configured id
///     names when that account has been given access to another person's data (a care partner).
/// </summary>
public static partial class TidepoolUserId
{
    /// <summary>
    ///     The id the data is read for. People type their own email or username into the setting, which is
    ///     the signed-in account. Any other value that does not have the shape of a Tidepool user id names
    ///     a person nobody can look up, so it is not answered with the signed-in account's own data.
    /// </summary>
    /// <param name="configured">The connector's user id setting, possibly empty.</param>
    /// <param name="signedIn">The id Tidepool returned for the signed-in account.</param>
    /// <param name="ownNames">The emails and usernames of the signed-in account.</param>
    /// <returns><c>Understood</c> is false when the setting names a person who is not known.</returns>
    public static (string? UserId, bool Understood) Resolve(
        string? configured, string? signedIn, IEnumerable<string?> ownNames)
    {
        var candidate = configured?.Trim();
        if (string.IsNullOrEmpty(candidate) || ownNames.Any(name => LinkedPerson.IsSame(name, candidate)))
            return (signedIn, true);

        return IsWellFormed(candidate) ? (candidate, true) : (null, false);
    }

    /// <summary>
    ///     Whether <paramref name="value"/> has the shape of a Tidepool user id: ten hexadecimal digits
    ///     for an older account, or a UUID.
    /// </summary>
    public static bool IsWellFormed(string? value) =>
        value is not null && (LegacyId().IsMatch(value) || Guid.TryParseExact(value, "D", out _));

    [GeneratedRegex("^[0-9a-fA-F]{10}$")]
    private static partial Regex LegacyId();
}
