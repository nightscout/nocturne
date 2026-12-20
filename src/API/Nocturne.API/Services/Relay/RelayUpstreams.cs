using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Services.Relay;

/// <summary>
/// The upstream providers Nocturne Relay's sign-in broker federates, by the codes it names them with
/// in <c>idps_supported</c>, the <c>idp</c> authorize parameter and the <c>idp</c> claim.
/// </summary>
/// <remarks>
/// Each is offered as a sign-in of its own, which goes through the relay straight to that provider
/// (the relay skips its chooser when the authorize request names <c>idp</c>). A code the relay lists
/// that is not here is not offered, since this instance has no name to show for it.
/// </remarks>
public static class RelayUpstreams
{
    private static readonly (string Code, string Name, string[] Hosts)[] Known =
    [
        ("google", "Google", ["accounts.google.com"]),
        ("microsoft", "Microsoft", ["login.microsoftonline.com"]),
        ("github", "GitHub", ["github.com"]),
        ("discord", "Discord", ["discord.com", "discordapp.com"]),
    ];

    /// <summary>The provider's name for <paramref name="code"/>, or null for a code this instance does not know.</summary>
    public static string? NameOf(string? code) =>
        code is null ? null : Array.Find(Known, k => k.Code == code).Name;

    /// <summary>
    /// The upstream a directly configured provider signs in with, read off the host of its issuer (or,
    /// for plain OAuth2, its authorization endpoint); null when it is none of the relay's.
    /// </summary>
    public static string? CoveredBy(OidcProvider provider)
    {
        var address = provider.ProviderType == OidcProviderType.OAuth2
            ? provider.OAuth2?.AuthorizationEndpoint
            : provider.IssuerUrl;
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri))
            return null;

        var host = uri.Host;
        return Array.Find(Known, k => k.Hosts.Any(h =>
            host.Equals(h, StringComparison.OrdinalIgnoreCase)
            || host.EndsWith("." + h, StringComparison.OrdinalIgnoreCase))).Code;
    }

    /// <summary>
    /// The upstreams to offer through <paramref name="relay"/>: those its discovery document lists that
    /// this instance knows, in its order, less each that a provider in <paramref name="direct"/> already
    /// signs in with, so no provider is offered twice. Null when the cached document does not list them,
    /// in which case the relay is offered as one choice and shows its own chooser.
    /// </summary>
    public static IReadOnlyList<string>? Offered(OidcProvider relay, IEnumerable<OidcProvider> direct)
    {
        if (relay.DiscoveryDocument?.IdpsSupported is not { } listed)
            return null;

        var covered = direct.Select(CoveredBy).OfType<string>().ToHashSet();
        return listed.Distinct().Where(code => NameOf(code) is not null && !covered.Contains(code)).ToList();
    }

    /// <summary>Whether <paramref name="discovery"/>, the relay's, lists <paramref name="code"/> as one it signs in with now.</summary>
    public static bool IsListed(OidcDiscoveryDocument discovery, string code) =>
        NameOf(code) is not null && discovery.IdpsSupported?.Contains(code, StringComparer.Ordinal) == true;
}
