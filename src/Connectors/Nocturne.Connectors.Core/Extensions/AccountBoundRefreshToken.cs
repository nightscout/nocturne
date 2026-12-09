using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Utilities;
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
    ///     Removes the stored token and its username only while the store still holds
    ///     <paramref name="refusedToken"/>, so a token saved after the run loaded its configuration
    ///     is not cleared by a refusal of the older one.
    /// </summary>
    /// <returns>True when the stored secrets changed and were saved.</returns>
    public static async Task<bool> ClearIfStoredAsync(
        IConnectorConfigurationService configService,
        string connectorName,
        string tokenKey,
        string refusedToken,
        ILogger logger,
        CancellationToken ct)
    {
        try
        {
            var stored = await configService.GetSecretsAsync(connectorName, ct);
            if (stored.GetValueOrDefault(tokenKey) != refusedToken)
                return false;
        }
        catch (Exception ex) when (ConnectorFaults.IsStoreFailure(ex, ct))
        {
            logger.LogWarning(ex, "Failed to read {ConnectorName} secrets", connectorName);
            return false;
        }

        return await configService.TryPersistSecretsAsync(
            connectorName, Updates(tokenKey, null, null), logger, ct);
    }

    /// <summary>
    ///     The secrets to merge so the token and its username are written together. A missing token
    ///     removes both.
    /// </summary>
    public static IReadOnlyDictionary<string, string?> Updates(string tokenKey, string? token, string? username) =>
        string.IsNullOrEmpty(token)
            ? new Dictionary<string, string?> { [tokenKey] = null, [UsernameKey] = null }
            : new Dictionary<string, string?> { [tokenKey] = token, [UsernameKey] = username };
}
