using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Contracts.Connectors;

namespace Nocturne.Connectors.Core.Extensions;

/// <summary>
///     A refresh token a connector stores beside the username it was issued for. The stored secrets
///     outlive a change of account, so a token read back is used only for the account in the
///     configuration now; any other token would keep syncing the old account.
/// </summary>
public static class AccountBoundRefreshToken
{
    /// <summary>The key the username is stored under, the one the binder reads <c>RefreshTokenUsername</c> from.</summary>
    public const string UsernameKey = "refreshTokenUsername";

    /// <summary>
    ///     The stored <paramref name="token"/> when it was issued for <paramref name="username"/>, else
    ///     null. A token stored with no username is never used. Usernames compare without regard to case.
    /// </summary>
    public static string? For(string? username, string? token, string? tokenUsername) =>
        !string.IsNullOrEmpty(token)
        && !string.IsNullOrEmpty(tokenUsername)
        && string.Equals(username, tokenUsername, StringComparison.OrdinalIgnoreCase)
            ? token
            : null;

    /// <summary>
    ///     The stored <paramref name="token"/> unless it was issued for another username than
    ///     <paramref name="username"/>. For a connector whose token a person may paste, or that stored tokens
    ///     before it stored their username: one with no username is used, and the next sign-in that works
    ///     stores the username beside it.
    /// </summary>
    public static string? UnlessAnothers(string? username, string? token, string? tokenUsername) =>
        string.IsNullOrEmpty(tokenUsername) ? token : For(username, token, tokenUsername);

    /// <summary>
    ///     Whether <paramref name="session"/> was signed in for another username than <paramref name="username"/>.
    ///     A provider records the username in the session's metadata under <see cref="UsernameKey"/>.
    /// </summary>
    public static bool IsAnothers(ConnectorSession? session, string? username) =>
        session?.Metadata?.GetValueOrDefault(UsernameKey) is { Length: > 0 } signedInFor
        && !string.Equals(signedInFor, username, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    ///     Removes the stored token and its username when the run's stored token is still
    ///     <paramref name="refusedToken"/>, and not one the run has stored since.
    /// </summary>
    /// <returns>True when the stored secrets changed and were saved.</returns>
    public static async Task<bool> ClearIfStoredAsync(
        IConnectorConfigurationService configService,
        BaseConnectorConfiguration config,
        string tokenKey,
        string refusedToken,
        ILogger logger,
        CancellationToken ct) =>
        config.StoredSecrets?.GetValueOrDefault(tokenKey) == refusedToken
        && await configService.TryPersistSecretsAsync(config, Updates(tokenKey, null, null), logger, ct);

    /// <summary>
    ///     The secrets to merge so the token and its username are written together. A missing token
    ///     removes both.
    /// </summary>
    public static IReadOnlyDictionary<string, string?> Updates(string tokenKey, string? token, string? username) =>
        string.IsNullOrEmpty(token)
            ? new Dictionary<string, string?> { [tokenKey] = null, [UsernameKey] = null }
            : new Dictionary<string, string?> { [tokenKey] = token, [UsernameKey] = username };
}
