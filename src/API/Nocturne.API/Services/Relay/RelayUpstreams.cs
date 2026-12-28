using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Services.Relay;

/// <summary>One sign-in choice through Nocturne Relay.</summary>
/// <param name="Code">The upstream provider, by the relay's code for it.</param>
/// <param name="BesideDirect">
/// Whether a directly configured provider signs in with the same upstream, so the two choices carry
/// the same name and this one has to say it goes through the relay.
/// </param>
public sealed record RelayChoice(string Code, bool BesideDirect);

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
    private sealed record Upstream(string Code, string Name, string[] Hosts, Func<Uri, bool>? TakesEveryAccount = null);

    private static readonly Upstream[] Known =
    [
        new("google", "Google", ["accounts.google.com"]),
        // The relay signs in through the common endpoint: personal accounts and every work tenant.
        // A provider configured for one tenant takes only that tenant's accounts.
        new("microsoft", "Microsoft", ["login.microsoftonline.com"], uri =>
            uri.Segments.ElementAtOrDefault(1)?.TrimEnd('/') is { } tenant
            && (tenant.Equals("common", StringComparison.OrdinalIgnoreCase)
                || tenant.Equals("consumers", StringComparison.OrdinalIgnoreCase))),
        new("github", "GitHub", ["github.com"]),
        new("discord", "Discord", ["discord.com", "discordapp.com"]),
    ];

    /// <summary>The provider's name for <paramref name="code"/>, or null for a code this instance does not know.</summary>
    public static string? NameOf(string? code) =>
        code is null ? null : Array.Find(Known, k => k.Code == code)?.Name;

    /// <summary>
    /// The upstream a directly configured provider signs in with, read off the host of its issuer (or,
    /// for plain OAuth2, its authorization endpoint); null when it is none of the relay's.
    /// </summary>
    public static string? UpstreamOf(OidcProvider provider) => Match(provider)?.Upstream.Code;

    /// <summary>
    /// The upstream a directly configured provider takes every account of, as the relay's choice for it
    /// does; null when it is none of the relay's, or takes only some of its accounts (one Microsoft
    /// tenant).
    /// </summary>
    public static string? CoveredBy(OidcProvider provider) =>
        Match(provider) is { } match && (match.Upstream.TakesEveryAccount?.Invoke(match.Address) ?? true)
            ? match.Upstream.Code
            : null;

    private static (Upstream Upstream, Uri Address)? Match(OidcProvider provider)
    {
        var address = provider.ProviderType == OidcProviderType.OAuth2
            ? provider.OAuth2?.AuthorizationEndpoint
            : provider.IssuerUrl;
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri))
            return null;

        var host = uri.Host;
        return Array.Find(Known, k => k.Hosts.Any(h =>
            host.Equals(h, StringComparison.OrdinalIgnoreCase)
            || host.EndsWith("." + h, StringComparison.OrdinalIgnoreCase))) is { } upstream
            ? (upstream, uri)
            : null;
    }

    /// <summary>
    /// The upstreams <paramref name="relay"/>'s discovery document lists that a provider in
    /// <paramref name="direct"/> takes every account of. Those are left out of the choices unless someone
    /// signs in with one (<see cref="Offered"/>).
    /// </summary>
    public static IReadOnlySet<string> Covered(OidcProvider relay, IEnumerable<OidcProvider> direct) =>
        relay.DiscoveryDocument?.IdpsSupported is { } listed
            ? direct.Select(CoveredBy).OfType<string>().Where(listed.Contains).ToHashSet()
            : new HashSet<string>();

    /// <summary>
    /// The choices to offer through <paramref name="relay"/>: each upstream its discovery document lists
    /// that this instance knows, in its order. An upstream a direct provider takes every account of
    /// (<see cref="Covered"/>) is left out, so it is not offered twice, unless a working relay identity
    /// signs in with it (<paramref name="inUse"/>, where null stands for an identity that recorded no
    /// upstream): leaving it out would leave that person no sign-in on the page. Null when the cached
    /// document does not list the upstreams, in which case the relay is offered as one choice and shows
    /// its own chooser.
    /// </summary>
    public static IReadOnlyList<RelayChoice>? Offered(
        OidcProvider relay, IReadOnlyCollection<OidcProvider> direct, IReadOnlyCollection<string?> inUse)
    {
        if (relay.DiscoveryDocument?.IdpsSupported is not { } listed)
            return null;

        var covered = Covered(relay, direct);
        var named = direct.Select(UpstreamOf).OfType<string>().ToHashSet();
        return listed.Distinct()
            .Where(code => NameOf(code) is not null
                && (!covered.Contains(code) || inUse.Contains(code) || inUse.Contains(null)))
            .Select(code => new RelayChoice(code, named.Contains(code)))
            .ToList();
    }

    /// <summary>
    /// <paramref name="code"/> as this instance spells it, when <paramref name="discovery"/>, the relay's,
    /// lists it as one it signs in with now; otherwise null. The authorize request sends this copy, not
    /// the caller's.
    /// </summary>
    public static string? Listed(OidcDiscoveryDocument discovery, string code) =>
        Array.Find(Known, k => k.Code == code)?.Code is { } known
        && discovery.IdpsSupported?.Contains(known, StringComparer.Ordinal) == true
            ? known
            : null;
}
