namespace Nocturne.Core.Models.Authorization;

/// <summary>
/// Whether a provider's verified email may find an existing account for an identity no account
/// holds yet (<see cref="OidcProvider.TrustEmailForAccountMatching"/>).
/// </summary>
/// <remarks>
/// A match only offers the link: the person still signs in to the matched account the usual way
/// before the identity is added. The trust is about the provider, not the person: a provider that
/// lets an account holder assert an address they do not own would let them put an identity they
/// control on someone else's account once that someone signs in.
/// </remarks>
public static class OidcEmailTrust
{
    /// <summary>
    /// The issuers trusted when the setting is unset: Google, Apple and GitHub, which assert an
    /// address as verified only after its owner proved it. GitHub asserts it only from its emails
    /// endpoint (<c>OidcAuthService.FetchOAuth2UserClaimsAsync</c>).
    /// </summary>
    private static readonly string[] TrustedIssuers =
    [
        "https://accounts.google.com",
        "https://appleid.apple.com",
        "https://github.com",
    ];

    /// <summary>Whether <paramref name="issuerUrl"/> is one of the issuers trusted by default.</summary>
    public static bool IsTrustedByDefault(string? issuerUrl) =>
        !string.IsNullOrWhiteSpace(issuerUrl)
        && TrustedIssuers.Contains(OidcIssuer.Stored(issuerUrl), StringComparer.OrdinalIgnoreCase);

    /// <summary>The stored <paramref name="setting"/>, or the default for the issuer when it is unset.</summary>
    public static bool Resolve(bool? setting, string? issuerUrl) => setting ?? IsTrustedByDefault(issuerUrl);
}
