using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Authorization;

/// <summary>
/// Tells a token somebody made or imported for themselves or the site from an app that was granted scopes on the
/// consent page.
/// </summary>
internal static class OwnToken
{
    /// <summary>
    /// A direct grant, presented itself, as an API secret, or as the JWT Nightscout's authorization request
    /// exchanges it for.
    /// </summary>
    public static bool Is(AuthContext? auth) =>
        auth is { AuthType: AuthType.DirectGrant or AuthType.ApiKey }
            or { AuthType: AuthType.OAuthAccessToken, ClientId: null or "" };
}
