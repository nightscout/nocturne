using Nocturne.Connectors.Core.Extensions;

namespace Nocturne.Connectors.CareLink.Configurations;

/// <summary>
/// The secrets a CareLink sign-in stores: the refresh token beside the username it belongs to
/// (<see cref="AccountBoundRefreshToken"/>), and what the token is redeemed with.
/// </summary>
public static class CareLinkSignInSecrets
{
    /// <summary>The key the binder reads <see cref="CareLinkConnectorConfiguration.RefreshToken"/> from.</summary>
    public const string RefreshToken = "refreshToken";

    public const string ClientId = "client_id";
    public const string TokenUrl = "token_url";
    public const string Audience = "audience";

    /// <summary>
    /// Where a sign-in stored its token while <see cref="RefreshToken"/> held only a pasted one. Read until
    /// the next sign-in replaces it. Beside a pasted token it is the newer one, and it has no username.
    /// </summary>
    private const string RetiredRefreshToken = "refresh_token";

    /// <summary>
    /// The refresh token <paramref name="config"/> may sign in with. Null when it has none, or only one that
    /// belongs to another username.
    /// </summary>
    public static string? RefreshTokenFor(CareLinkConnectorConfiguration config) =>
        config.StoredSecrets?.GetValueOrDefault(RetiredRefreshToken) is { Length: > 0 } retired
            ? retired
            : AccountBoundRefreshToken.UnlessAnothers(config.Username, config.RefreshToken, config.RefreshTokenUsername);

    /// <summary>
    /// The secrets to merge after a sign-in. A client ID, token URL or audience the sign-in did not carry
    /// leaves the stored one.
    /// </summary>
    /// <param name="refreshToken">The token the sign-in ended with.</param>
    /// <param name="username">The username it belongs to; null when that is not known.</param>
    /// <param name="clientId">The client the token was issued to.</param>
    /// <param name="tokenUrl">Where the token is redeemed.</param>
    /// <param name="audience">The audience it is redeemed for.</param>
    public static IReadOnlyDictionary<string, string?> Updates(
        string refreshToken, string? username, string? clientId, string? tokenUrl, string? audience)
    {
        var updates = new Dictionary<string, string?>(AccountBoundRefreshToken.Updates(RefreshToken, refreshToken, username))
        {
            [RetiredRefreshToken] = null,
        };
        foreach (var (key, value) in new[] { (ClientId, clientId), (TokenUrl, tokenUrl), (Audience, audience) })
        {
            if (!string.IsNullOrEmpty(value))
                updates[key] = value;
        }

        return updates;
    }
}
