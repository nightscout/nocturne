using System.Text.RegularExpressions;

namespace Nocturne.Connectors.Nightscout.Services;

/// <summary>
///     The access token a site made for one of its subjects, such as <c>nocturne-0123456789abcdef</c>. The v3 API takes no
///     API secret: a client sends a signed token there, which the site makes from an access token alone.
/// </summary>
internal static partial class NightscoutAccessToken
{
    /// <summary>
    ///     What names the connector's access token to the site: the token in the URL, or the digest of one entered in place
    ///     of the API secret, which the site knows it by too. Null when the connector was given none. An API secret never
    ///     passes, since the result goes into a URL.
    /// </summary>
    public static string? Of(NightscoutAddress address, string? apiSecret) =>
        address.Token
        ?? (apiSecret is not null && Shape().IsMatch(apiSecret) ? NightscoutConnectorService.ApiSecretHeaderValue(apiSecret) : null);

    /// <summary>At most ten characters of the name of the subject, then 16 of its digest.</summary>
    [GeneratedRegex(@"\A[a-z0-9_]{0,10}-[0-9a-f]{16}\z")]
    private static partial Regex Shape();
}
