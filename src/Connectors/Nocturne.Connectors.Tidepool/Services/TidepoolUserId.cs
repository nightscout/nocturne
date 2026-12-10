using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace Nocturne.Connectors.Tidepool.Services;

/// <summary>
///     Which Tidepool user a connector reads: the signed-in account, or the user its configured id
///     names when that account has been given access to another person's data (a care partner).
/// </summary>
public static partial class TidepoolUserId
{
    /// <summary>
    ///     The id the data is read for. A configured id is used only when it has the shape of a
    ///     Tidepool user id: people type their email or username into the setting, and reading
    ///     <c>/data/{email}</c> is refused on every sync.
    /// </summary>
    /// <param name="configured">The connector's user id setting, possibly empty.</param>
    /// <param name="signedIn">The id Tidepool returned for the signed-in account.</param>
    public static string? Resolve(string? configured, string? signedIn, ILogger logger)
    {
        var candidate = configured?.Trim();
        if (string.IsNullOrEmpty(candidate))
            return signedIn;

        if (!IsWellFormed(candidate))
        {
            logger.LogWarning(
                "Ignoring the configured Tidepool user id: it is not a Tidepool user id, so the signed-in account's own data is read");
            return signedIn;
        }

        return candidate;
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
