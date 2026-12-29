using System.Text.RegularExpressions;

namespace Nocturne.Connectors.Nightscout.Services;

/// <summary>
///     The access token of a role a site gave, such as <c>nocturne-0123456789abcdef</c>. The v3 API takes no API secret:
///     a client sends a signed token there, which the site makes from an access token alone.
/// </summary>
internal static partial class NightscoutAccessToken
{
    /// <summary>
    ///     The token the connector was given, in the URL or in place of the API secret, which v1 takes too. Null when it was
    ///     given none.
    /// </summary>
    public static string? Of(NightscoutAddress address, string? apiSecret) =>
        address.Token ?? (apiSecret?.Trim() is { } secret && Shape().IsMatch(secret) ? secret : null);

    /// <summary>At most ten characters of the name of the subject, then 16 of its digest.</summary>
    [GeneratedRegex(@"\A\w{0,10}-[0-9a-f]{16}\z")]
    private static partial Regex Shape();
}
