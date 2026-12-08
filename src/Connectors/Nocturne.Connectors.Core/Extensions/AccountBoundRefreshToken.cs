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
    ///     The secrets to merge so the token and its username are written together. A missing token
    ///     removes both.
    /// </summary>
    public static IReadOnlyDictionary<string, string?> Updates(string tokenKey, string? token, string? username) =>
        string.IsNullOrEmpty(token)
            ? new Dictionary<string, string?> { [tokenKey] = null, [UsernameKey] = null }
            : new Dictionary<string, string?> { [tokenKey] = token, [UsernameKey] = username };
}
