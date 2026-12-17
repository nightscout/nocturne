namespace Nocturne.Core.Models.Authorization;

/// <summary>
/// Whether a provider's verified email may find an existing account for an identity no account
/// holds yet (<see cref="OidcProvider.TrustEmailForAccountMatching"/>).
/// </summary>
/// <remarks>
/// Verified means the provider had proof of the address once. It does not mean the identity's holder
/// still owns it: the address may have passed to someone else since. So a match is only ever a
/// question put to the matched account's owner after a sign-in of their own
/// (<c>PendingIdentityLinkService</c>), never proof of who the identity belongs to.
/// </remarks>
public static class OidcEmailTrust
{
    private const string Google = "https://accounts.google.com";

    /// <summary>
    /// The issuers trusted when the setting is unset: Google, Apple and GitHub, which assert an
    /// address as verified only after someone proved it to them. GitHub asserts it only from its
    /// emails endpoint (<c>OidcAuthService.FetchOAuth2UserClaimsAsync</c>).
    /// </summary>
    private static readonly string[] TrustedIssuers =
    [
        Google,
        "https://appleid.apple.com",
        "https://github.com",
    ];

    /// <summary>Whether <paramref name="issuerUrl"/> is one of the issuers trusted by default.</summary>
    public static bool IsTrustedByDefault(string? issuerUrl) =>
        !string.IsNullOrWhiteSpace(issuerUrl)
        && TrustedIssuers.Contains(OidcIssuer.Stored(issuerUrl), StringComparer.OrdinalIgnoreCase);

    /// <summary>The stored <paramref name="setting"/>, or the default for the issuer when it is unset.</summary>
    public static bool Resolve(bool? setting, string? issuerUrl) => setting ?? IsTrustedByDefault(issuerUrl);

    /// <summary>
    /// Whether the issuer still runs the mailbox it asserts. Google does for a Gmail address and for
    /// one of a Workspace domain, which its <c>hd</c> claim names
    /// (<paramref name="hostedDomain"/>); any other address on a Google account was proved once, when
    /// the account was made. No other issuer says which of the two an address is, so their addresses pass.
    /// </summary>
    public static bool VouchesFor(string issuerUrl, string email, string? hostedDomain)
    {
        if (!string.Equals(OidcIssuer.Stored(issuerUrl), Google, StringComparison.OrdinalIgnoreCase))
            return true;

        var domain = email[(email.LastIndexOf('@') + 1)..].Trim();
        return !string.IsNullOrWhiteSpace(hostedDomain)
            || domain.Equals("gmail.com", StringComparison.OrdinalIgnoreCase)
            || domain.Equals("googlemail.com", StringComparison.OrdinalIgnoreCase);
    }
}
