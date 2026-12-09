using System.Diagnostics.CodeAnalysis;
using Nocturne.Connectors.Core.Utilities;

namespace Nocturne.Connectors.Nightscout.Services;

/// <summary>
///     Where a tenant's Nightscout answers: a <see cref="ConnectorAddress"/> with the routes a
///     Nightscout serves under it. Every request to a site is built through this one model.
/// </summary>
/// <remarks>
///     The credential-free members are those of <see cref="ConnectorAddress"/>: <see cref="Origin"/>,
///     <see cref="ShownBase"/> and <see cref="ShownRequest"/>. <see cref="Base"/>, <see cref="SocketIoPath"/>,
///     <see cref="Query"/>, <see cref="Token"/> and <see cref="BaseUri"/> may each carry one: the path,
///     the query, or both.
/// </remarks>
public sealed class NightscoutAddress
{
    public const string InvalidUrlMessage = "The Nightscout URL must be an http or https address.";

    public const string OutsideBaseMessage = "The path must stay under the Nightscout URL.";

    private const string SocketIoRoot = "socket.io";

    private const string ConnectorName = "Nightscout";

    /// <summary>The versions Nocturne sends under <c>api</c>.</summary>
    private static readonly string[] ApiVersions = ["v1", "v2", "v3"];

    private readonly ConnectorAddress _address;

    private NightscoutAddress(ConnectorAddress address)
    {
        _address = address;
        SocketIoPath = $"{address.Path}/{SocketIoRoot}";
        Token = ReadToken(address.Query);
    }

    /// <inheritdoc cref="ConnectorAddress.Base"/>
    public string Base => _address.Base;

    /// <summary>
    ///     <see cref="Base"/> with one trailing slash and the URL's query: what an
    ///     <see cref="HttpClient.BaseAddress"/> holds when every request is built through
    ///     <see cref="Of"/> and <see cref="For"/>.
    /// </summary>
    public Uri BaseUri => _address.BaseUri;

    /// <inheritdoc cref="ConnectorAddress.Origin"/>
    public string Origin => _address.Origin;

    /// <inheritdoc cref="ConnectorAddress.Query"/>
    public string? Query => _address.Query;

    /// <inheritdoc cref="ConnectorAddress.ShownBase"/>
    public string ShownBase => _address.ShownBase;

    /// <summary>The Socket.IO endpoint path, under the site's own path.</summary>
    public string SocketIoPath { get; }

    /// <summary>The Nightscout access token the URL's query carries, or null.</summary>
    public string? Token { get; }

    /// <inheritdoc cref="ConnectorAddress.Resolve"/>
    public static NightscoutAddress Resolve(string? url) => new(ConnectorAddress.Resolve(url, ConnectorName));

    /// <summary>The address <paramref name="url"/> names, or false when it is blank or not an http(s) address.</summary>
    public static bool TryResolve(string? url, [NotNullWhen(true)] out NightscoutAddress? address)
    {
        address = ConnectorAddress.TryResolve(url, out var resolved) ? new NightscoutAddress(resolved) : null;
        return address is not null;
    }

    /// <inheritdoc cref="ConnectorAddress.Of"/>
    public static NightscoutAddress Of(Uri baseUri) => new(ConnectorAddress.Of(baseUri));

    /// <summary>
    ///     <paramref name="pathAndQuery"/> under <see cref="Base"/>, whether or not it starts with a
    ///     slash, with the URL's own query after any it carries.
    /// </summary>
    public string For(string pathAndQuery) => WithQuery($"{Base}/{pathAndQuery.TrimStart('/')}");

    /// <summary>
    ///     <see cref="For"/> for a path a caller supplied. False when <paramref name="pathAndQuery"/>
    ///     resolves anywhere but under <see cref="Base"/>: an absolute URL, or one climbing out with
    ///     <c>..</c>.
    /// </summary>
    public bool TryFor(string pathAndQuery, [NotNullWhen(true)] out Uri? resolved)
    {
        var site = new Uri(Base + "/");
        if (Uri.TryCreate(site, pathAndQuery.TrimStart('/'), out var candidate) && site.IsBaseOf(candidate))
        {
            resolved = new Uri(WithQuery(candidate.GetLeftPart(UriPartial.Query)));
            return true;
        }

        resolved = null;
        return false;
    }

    /// <summary>
    ///     A request to a Nightscout as a telemetry span carries it: <see cref="Origin"/>, then
    ///     <c>/…</c> when a path precedes the route, then the route. The route starts at the last
    ///     <c>api</c> segment followed by a version, or at a final <c>socket.io</c> or <c>pebble</c>
    ///     segment, so a base path that holds one of those words is left out unless it is itself
    ///     shaped like a route, such as a base <c>/api/v1/secret</c> with nothing after it. A path
    ///     with no route shows <c>/…</c> alone, and the query, user info and fragment are never shown.
    /// </summary>
    public static string ShownRequest(Uri uri)
    {
        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var route = RouteStart(segments);
        var origin = ConnectorAddress.OriginOf(uri);

        return route switch
        {
            < 0 when segments.Length == 0 => origin,
            < 0 => origin + ConnectorAddress.PathMark,
            0 => $"{origin}/{string.Join('/', segments)}",
            _ => $"{origin}{ConnectorAddress.PathMark}/{string.Join('/', segments[route..])}",
        };
    }

    private static int RouteStart(string[] segments)
    {
        for (var i = segments.Length - 1; i >= 0; i--)
        {
            var last = i == segments.Length - 1;
            if (segments[i].Equals("api", StringComparison.OrdinalIgnoreCase)
                    ? !last && ApiVersions.Contains(segments[i + 1], StringComparer.OrdinalIgnoreCase)
                    : last && (segments[i].Equals(SocketIoRoot, StringComparison.OrdinalIgnoreCase)
                               || segments[i].Equals("pebble", StringComparison.OrdinalIgnoreCase)))
            {
                return i;
            }
        }

        return -1;
    }

    private string WithQuery(string url) =>
        Query is null ? url : url + (url.Contains('?') ? '&' : '?') + Query;

    private static string? ReadToken(string? query)
    {
        if (query is null)
            return null;

        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var equals = pair.IndexOf('=');
            var key = equals < 0 ? pair : pair[..equals];
            if (equals > 0 && Uri.UnescapeDataString(key) == "token")
                return Uri.UnescapeDataString(pair[(equals + 1)..]) is { Length: > 0 } token ? token : null;
        }

        return null;
    }
}
