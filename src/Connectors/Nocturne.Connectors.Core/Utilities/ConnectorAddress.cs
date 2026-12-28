using System.Diagnostics.CodeAnalysis;

namespace Nocturne.Connectors.Core.Utilities;

/// <summary>
///     Where a tenant's connector reaches its source, read from the URL they gave
///     (<see cref="ConnectorUrl"/> reads it). A site may be served under a sub-path behind a reverse
///     proxy, and that path can itself be the credential (a proxy that admits only requests under a
///     secret prefix). The URL's query can be one too. Every request repeats both.
/// </summary>
/// <remarks>
///     User info and fragment are dropped. Everything after the origin may be the credential, so only
///     <see cref="Origin"/> and the shown form (<see cref="Shown"/>) are free of credentials and
///     may be logged, stored or shown. <see cref="Base"/>, <see cref="Path"/>, <see cref="Query"/> and
///     <see cref="BaseUri"/> may each carry one: the path, the query, or both.
/// </remarks>
public sealed class ConnectorAddress
{
    /// <summary>What a shown form puts in place of a path.</summary>
    public const string PathMark = "/…";

    private static readonly char[] PathStarts = ['/', '\\'];

    private ConnectorAddress(Uri uri)
    {
        Path = uri.AbsolutePath.TrimEnd('/');
        var site = Site(uri, Path + "/");
        var query = uri.Query.TrimStart('?');

        Base = site.AbsoluteUri.TrimEnd('/');
        Origin = site.GetLeftPart(UriPartial.Authority);
        Query = query.Length == 0 ? null : query;
        BaseUri = Query is null ? site : new Uri($"{site.AbsoluteUri}?{Query}");
    }

    /// <summary>Scheme, host, port and path, with no trailing slash and no query.</summary>
    public string Base { get; }

    /// <summary>
    ///     <see cref="Base"/> with one trailing slash and the URL's query: what an
    ///     <see cref="HttpClient.BaseAddress"/> holds.
    /// </summary>
    public Uri BaseUri { get; }

    /// <summary>Scheme, host and port.</summary>
    public string Origin { get; }

    /// <summary>The site's path, with no trailing slash; empty when it has none.</summary>
    public string Path { get; }

    /// <summary>The URL's query without its <c>?</c>, or null when it has none.</summary>
    public string? Query { get; }

    /// <summary>The address <paramref name="url"/> names, read as <see cref="ConnectorUrl.ResolveBase"/> reads it.</summary>
    /// <param name="url">The URL as stored in the tenant's connector configuration.</param>
    /// <param name="connectorName">Names the connector in the rejection messages.</param>
    /// <exception cref="InvalidOperationException"><paramref name="url"/> is blank or not an http(s) address.</exception>
    public static ConnectorAddress Resolve(string? url, string connectorName) =>
        new(new Uri(ConnectorUrl.ResolveBase(url?.Trim(), connectorName)));

    /// <summary>The address <paramref name="url"/> names, or false when it is blank or not an http(s) address.</summary>
    public static bool TryResolve(string? url, [NotNullWhen(true)] out ConnectorAddress? address) =>
        (address = TryRead(url, out _, out var uri) ? new ConnectorAddress(uri) : null) is not null;

    /// <summary>
    ///     Whether <paramref name="url"/> and <paramref name="other"/> name one address: the same scheme,
    ///     host, port, path and query. Text that reads as no address is the same as nothing.
    /// </summary>
    public static bool IsSame(string? url, string? other) =>
        TryResolve(url, out var address) && TryResolve(other, out var otherAddress) && address.BaseUri == otherAddress.BaseUri;

    /// <summary>The address an absolute <paramref name="baseUri"/> names, such as a client's <see cref="BaseUri"/>.</summary>
    /// <exception cref="ArgumentException"><paramref name="baseUri"/> is not absolute.</exception>
    public static ConnectorAddress Of(Uri baseUri) =>
        baseUri.IsAbsoluteUri
            ? new ConnectorAddress(baseUri)
            : throw new ArgumentException("The base address must be absolute.", nameof(baseUri));

    /// <summary>Scheme, host and port of <paramref name="uri"/>, with no user info.</summary>
    public static string OriginOf(Uri uri) => Site(uri, "/").GetLeftPart(UriPartial.Authority);

    /// <summary>
    ///     The base of <paramref name="url"/> with no trailing slash, query, fragment or user
    ///     info. A value that does not read as an address is cut at its query or fragment, and loses
    ///     any user info before its host, which ends at a <c>/</c> or, as <see cref="Uri"/> reads an
    ///     http(s) address, a <c>\</c>. It still carries the path, so it is neither stored nor
    ///     shown: it is what <see cref="Shown"/> shortens and what a migration
    ///     source's digest is taken over.
    /// </summary>
    public static string Display(string url)
    {
        if (TryResolve(url, out var address))
            return address.Base;

        var end = url.IndexOfAny(['?', '#']);
        var kept = end < 0 ? url : url[..end];

        var schemeEnd = kept.IndexOf("://", StringComparison.Ordinal);
        var authorityStart = schemeEnd < 0 ? 0 : schemeEnd + 3;
        var pathStart = kept.IndexOfAny(PathStarts, authorityStart);
        var authorityEnd = pathStart < 0 ? kept.Length : pathStart;
        var at = authorityEnd > authorityStart
            ? kept.LastIndexOf('@', authorityEnd - 1, authorityEnd - authorityStart)
            : -1;
        return at < 0 ? kept : kept[..authorityStart] + kept[(at + 1)..];
    }

    /// <summary>
    ///     <paramref name="url"/> as it may be stored, shown or logged: the host and port of
    ///     <see cref="Display"/>, followed by <c>/…</c> when a path follows them.
    /// </summary>
    public static string Shown(string url)
    {
        var hostAndPath = HostAndPath(url).TrimEnd(PathStarts);
        var pathStart = hostAndPath.IndexOfAny(PathStarts);
        return pathStart < 0 ? hostAndPath : hostAndPath[..pathStart] + PathMark;
    }

    /// <summary>
    ///     Whether <paramref name="url"/> reads as an address with nothing after its origin: no path,
    ///     query, fragment or user info, so no part of it can be a credential. An explicit default port
    ///     (<c>:443</c> on https, <c>:80</c> on http) names the same origin.
    /// </summary>
    public static bool HoldsOnlyOrigin(string? url) => OriginOnly(url, out _) is not null;

    /// <summary>
    ///     <paramref name="url"/> as it is stored: an address with nothing after its origin
    ///     (<see cref="HoldsOnlyOrigin"/>) loses an explicit default port; anything else is as sent.
    /// </summary>
    public static string? StoredForm(string? url) =>
        OriginOnly(url, out var explicitDefaultPort) is { } origin && explicitDefaultPort ? origin : url;

    private static string? OriginOnly(string? url, out bool explicitDefaultPort)
    {
        explicitDefaultPort = false;
        if (!TryRead(url, out var resolved, out var uri) || uri.UserInfo.Length > 0)
            return null;

        var origin = uri.GetLeftPart(UriPartial.Authority);
        if (string.Equals(resolved, origin, StringComparison.OrdinalIgnoreCase))
            return origin;

        explicitDefaultPort = uri.IsDefaultPort
            && string.Equals(resolved, $"{origin}:{uri.Port}", StringComparison.OrdinalIgnoreCase);
        return explicitDefaultPort ? origin : null;
    }

    private static bool TryRead(
        string? url, [NotNullWhen(true)] out string? resolved, [NotNullWhen(true)] out Uri? uri)
    {
        uri = null;
        return ConnectorUrl.TryResolveBase(url?.Trim(), out resolved)
               && Uri.TryCreate(resolved, UriKind.Absolute, out uri);
    }

    private static Uri Site(Uri uri, string path) =>
        new UriBuilder(uri.Scheme, uri.Host, uri.Port) { Path = path }.Uri;

    private static string HostAndPath(string url)
    {
        var display = Display(url);
        var schemeEnd = display.IndexOf("://", StringComparison.Ordinal);
        return schemeEnd < 0 ? display : display[(schemeEnd + 3)..];
    }
}
