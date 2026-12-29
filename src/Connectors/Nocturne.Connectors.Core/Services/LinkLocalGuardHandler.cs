using System.Net;
using Microsoft.Extensions.Logging;
using Nocturne.Infrastructure.Outbound;

namespace Nocturne.Connectors.Core.Services;

/// <summary>
/// Refuses an outbound request whose target resolves to a link-local address, or to one that is not
/// publicly routable where <see cref="IPrivateAddressRule"/> does not permit it, on every hop.
/// </summary>
/// <remarks>
/// Connector base URLs come from tenant configuration — a value someone signed in supplied
/// through <c>PUT /api/v4/connectors/config/{connectorName}</c> — and the request is sent from
/// inside the deployment's network, with the outcome reported back through connector status. That
/// makes the connector fetch a request-forgery primitive. Which addresses that leaves is on
/// <see cref="OutboundAddressPolicy.PublicUnlessPermitted"/>.
/// <para>
/// <b>Redirects are followed here, not by the transport.</b> Checking only
/// <see cref="HttpRequestMessage.RequestUri"/> and letting the primary handler follow 3xx would
/// leave the guard trivially bypassable: an allowed host answering <c>307</c> with a
/// <c>Location</c> of <c>http://169.254.169.254/…</c> would be followed from inside the network
/// beneath this handler, and connector status would report the result. Simply setting
/// <c>AllowAutoRedirect = false</c> would close that but also break a legitimate config — a
/// Nightscout behind an <c>http</c>-to-<c>https</c> redirect is ordinary — so the transport has
/// redirects disabled and this handler follows them itself, re-checking each hop.
/// </para>
/// <para>
/// Request headers are reduced to <see cref="SafeCrossOriginHeaders"/> when a redirect crosses to
/// a different origin: a tenant-configured host that redirects elsewhere must not hand that host's
/// credentials to the redirect target. An allowlist rather than a list of known credential
/// headers, so a connector added later that authenticates with some header nobody thought of does
/// not leak it on the first cross-origin hop.
/// </para>
/// <para>
/// <b>A request's body is sent only to the origin it was addressed to.</b> A <c>307</c> or
/// <c>308</c> keeps the method and the body, so one that names another origin for a request with a
/// body is refused with an <see cref="OutboundRefusedException"/>, which names the method and the
/// two origins, and nothing else of either address, rather than followed without the body, which
/// would send a different request.
/// </para>
/// <para>
/// <b>Staying on the origin is one test for the headers and the body</b>
/// (<see cref="OutboundDestination.IsSameOriginOrUpgrade"/>): the same scheme, host and port, or a redirect from
/// <c>http</c> on port 80 to <c>https</c> on port 443 of the same host. The request has already
/// been sent to that host over <c>http</c> with its body and headers, and the <c>https</c> hop goes
/// to the same host. It holds in that direction and on those ports alone:
/// <c>https</c> to <c>http</c> is another origin, and so is any other port.
/// </para>
/// <para>
/// <b>Deliberately more permissive than <see cref="System.Net.Http.HttpClient"/> on one axis:</b>
/// it refuses an automatic https-to-http redirect outright, and this follows one as it follows a
/// redirect to any other origin: with the headers reduced, and only as a request without a body, a
/// <c>301</c>, <c>302</c> or <c>303</c> as a <c>GET</c>, a <c>307</c> or <c>308</c> only when the
/// request has none.
/// Plain <c>http</c> is an accepted connector configuration by design — a Nightscout on a LAN is
/// normally served over it — so the downgrade reaches nothing that configuring <c>http</c> directly
/// would not. Every hop is still address-checked, which is the property that matters here.
/// </para>
/// <para>
/// Registered by <c>HttpClientExtensions.ConfigureConnectorClient</c>. Not every connector client
/// goes through that extension automatically — an installer calling <c>AddHttpClient</c> without
/// it gets no guard and transport-level redirects, which is how the MyLife connector was left
/// outside this for a while. <c>ConnectorClientGuardCoverageTests</c> walks every installer and
/// fails if one registers a client without it.
/// </para>
/// <para>
/// Refuses early and legibly, before a body is sent; <see cref="PinnedConnector"/> on the same
/// client's transport is what the socket obeys.
/// </para>
/// </remarks>
public sealed class LinkLocalGuardHandler : DelegatingHandler
{
    /// <summary>
    /// Hop ceiling, matching <see cref="System.Net.Http.HttpClient"/>'s default
    /// <c>MaxAutomaticRedirections</c>.
    /// </summary>
    private const int MaxRedirects = 50;

    /// <summary>
    /// The only request headers carried across a cross-origin redirect. Compared
    /// case-insensitively, because header names are.
    /// </summary>
    /// <remarks>
    /// An allowlist, not a list of credential headers to strip. A denylist would have to name
    /// every scheme any connector might ever authenticate with — <c>Authorization</c>,
    /// <c>api-secret</c>, <c>Cookie</c> today, but a connector added later using
    /// <c>X-Api-Key</c> would leak it silently on the first cross-origin hop, and nothing would
    /// fail. These four are content negotiation and identification: none of them is a credential,
    /// and a connector needing anything else on a redirect target it did not configure is not a
    /// case worth opening the hole for.
    /// </remarks>
    private static readonly string[] SafeCrossOriginHeaders =
    [
        "Accept",
        "Accept-Encoding",
        "Accept-Language",
        "User-Agent",
    ];

    private readonly ILogger<LinkLocalGuardHandler> _logger;
    private readonly OutboundDestination.AddressResolver? _resolver;
    private readonly IPrivateAddressRule _privateAddresses;

    public LinkLocalGuardHandler(
        ILogger<LinkLocalGuardHandler> logger, CachedAddressResolver cache, IPrivateAddressRule privateAddresses)
        : this(logger, cache.Resolver, privateAddresses)
    {
    }

    /// <summary>
    /// Supplies an address resolver, used as given and not cached, instead of the machine's DNS.
    /// Exists so tests do not depend on network conditions; DI uses the cache constructor.
    /// </summary>
    public LinkLocalGuardHandler(
        ILogger<LinkLocalGuardHandler> logger,
        OutboundDestination.AddressResolver? resolver,
        IPrivateAddressRule? privateAddresses = null)
    {
        _logger = logger;
        _resolver = resolver;
        _privateAddresses = privateAddresses ?? new EveryPrivateAddress();
    }

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.RequestUri is null)
            return await base.SendAsync(request, cancellationToken);

        var current = request;
        var hops = 0;

        while (true)
        {
            await EnsureAllowedAsync(current, cancellationToken);

            var response = await base.SendAsync(current, cancellationToken);

            if (!TryGetRedirect(response, current.RequestUri!, out var target))
                return response;

            if (++hops > MaxRedirects)
            {
                response.Dispose();
                throw new HttpRequestException(
                    $"Outbound request exceeded {MaxRedirects} redirects.");
            }

            var status = response.StatusCode;
            response.Dispose();

            var previous = current;
            var staysOnOrigin = OutboundDestination.IsSameOriginOrUpgrade(previous.RequestUri!, target!);
            try
            {
                EnsureTheBodyStaysOnItsOrigin(previous, status, target!, staysOnOrigin);
                current = CloneForRedirect(previous, status, target!, staysOnOrigin);
            }
            finally
            {
                if (!ReferenceEquals(previous, request))
                {
                    // Detach the body first. A 307/308 clone shares the caller's HttpContent
                    // instance, and HttpRequestMessage.Dispose disposes its Content — so disposing
                    // the previous hop would dispose the content the next hop is about to send, and
                    // could dispose the caller's own request.Content after this method returns.
                    previous.Content = null;
                    previous.Dispose();
                }
            }
        }
    }

    /// <summary>
    /// Refuses a redirect that would carry <paramref name="request"/>'s body to another origin. The
    /// refusal names the method and the two origins, and nothing else of either address.
    /// </summary>
    /// <exception cref="OutboundRefusedException">The redirect keeps the body and leaves the origin.</exception>
    private void EnsureTheBodyStaysOnItsOrigin(
        HttpRequestMessage request, HttpStatusCode status, Uri target, bool staysOnOrigin)
    {
        if (staysOnOrigin || request.Content is null || DemotesToGet(status))
            return;

        var from = Origin(request.RequestUri!);
        var to = Origin(target);

        _logger.LogWarning(
            "Refusing a {Status} redirect of a {Method} request with a body from {From} to {To}",
            (int)status, request.Method, from, to);

        throw new OutboundRefusedException(
            $"Refusing to follow a redirect from '{from}' to '{to}': the {request.Method} request " +
            "has a body, and a request with a body is not sent on to another origin. If the site " +
            "has moved, use its new address.",
            isFinal: true);
    }

    /// <summary>
    /// Refuses <paramref name="request"/> unless its address is an absolute http(s) or ws(s) one whose name
    /// resolves, none of whose addresses is link-local, and each of whose addresses is publicly routable
    /// or permitted by the <see cref="IPrivateAddressRule"/>, which is asked only when one is not.
    /// </summary>
    /// <remarks>
    /// One lookup decides: a name that answers nothing is transient, because it can answer a moment
    /// later, and the other two refusals are final, because they are the rule.
    /// </remarks>
    /// <exception cref="OutboundRefusedException">The request is not sent.</exception>
    private async Task EnsureAllowedAsync(HttpRequestMessage request, CancellationToken ct)
    {
        // A redirect's request is a copy with the options of the one before it.
        request.Options.Set(PrivateAddressPermit.RequestOption, false);

        var uri = request.RequestUri!;
        var target = uri.IsAbsoluteUri ? HandshakeUri(uri) : null;
        if (target is null || (target.Scheme != Uri.UriSchemeHttp && target.Scheme != Uri.UriSchemeHttps))
        {
            _logger.LogWarning("Refusing outbound request: the address is not an absolute http or https address");

            throw new OutboundRefusedException(
                "Refusing to send the request: a connector reaches only http and https addresses.",
                isFinal: true);
        }

        var addresses = await OutboundDestination.ResolveAsync(target.DnsSafeHost, ct, _resolver);

        // A name that resolves to nothing fails the check for the same reason a forbidden address
        // does, and saying "link-local" about someone's own mistyped site reads as an accusation.
        if (addresses.Count == 0)
        {
            _logger.LogWarning("Refusing outbound request to {Host}: the name does not resolve", uri.Host);

            throw new OutboundRefusedException(
                $"Could not find '{uri.Host}'. Check the address is spelled correctly and that " +
                "the site is online.");
        }

        if (!addresses.All(address => OutboundDestination.IsAllowed(address, OutboundAddressPolicy.NotLinkLocal)))
        {
            _logger.LogWarning(
                "Refusing outbound request to {Host}: resolves to a link-local address", uri.Host);

            throw new OutboundRefusedException(
                $"Refusing to reach '{uri.Host}': the address is link-local, which no connector " +
                "target should be.",
                isFinal: true);
        }

        if (addresses.All(address => OutboundDestination.IsAllowed(address, OutboundAddressPolicy.PubliclyRoutable)))
            return;

        if (!await _privateAddresses.PermitsAsync(target, ct))
        {
            _logger.LogWarning(
                "Refusing outbound request to {Host}: resolves to a private address no platform administrator saved", uri.Host);

            throw new OutboundRefusedException(
                $"Refusing to reach '{uri.Host}': the address is on the private network of this server, which has " +
                "more than one site. A platform administrator can save it.",
                isFinal: true) { IsPrivateAddress = true };
        }

        request.Options.Set(PrivateAddressPermit.RequestOption, true);
    }

    /// <summary>
    /// A WebSocket URL as the http(s) URL its opening handshake is sent to, so a
    /// <see cref="System.Net.WebSockets.ClientWebSocket"/> connecting through this handler is checked
    /// like any other request to the same host. Any other URL as it is.
    /// </summary>
    private static Uri HandshakeUri(Uri uri)
    {
        if (uri.Scheme == Uri.UriSchemeWs)
            return new UriBuilder(uri) { Scheme = Uri.UriSchemeHttp }.Uri;
        if (uri.Scheme == Uri.UriSchemeWss)
            return new UriBuilder(uri) { Scheme = Uri.UriSchemeHttps }.Uri;
        return uri;
    }

    /// <summary>
    /// True when <paramref name="response"/> is a redirect carrying a usable absolute target.
    /// A relative <c>Location</c> is resolved against the request URI.
    /// </summary>
    /// <remarks>
    /// A redirect this does not follow, to another scheme or to a <c>Location</c> that does not
    /// parse, stops here and keeps the response intact for the caller to report rather than raising.
    /// </remarks>
    private bool TryGetRedirect(HttpResponseMessage response, Uri requestUri, out Uri? target)
    {
        target = null;

        if (response.StatusCode is not (HttpStatusCode.MovedPermanently
            or HttpStatusCode.Found
            or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect
            or HttpStatusCode.PermanentRedirect))
        {
            return false;
        }

        var location = response.Headers.Location;
        if (location is null)
            return false;

        if (!Uri.TryCreate(requestUri, location, out var absolute))
        {
            _logger.LogWarning(
                "Not following a {Status} redirect: the address in its Location did not parse",
                (int)response.StatusCode);
            return false;
        }

        // Only http(s) is followed. A redirect to any other scheme, ws(s) included, is not a
        // connector target.
        if (absolute.Scheme != Uri.UriSchemeHttp && absolute.Scheme != Uri.UriSchemeHttps)
            return false;

        target = absolute;
        return true;
    }

    /// <summary>
    /// Builds the follow-up request. 301/302/303 become GET without a body, as
    /// <see cref="System.Net.Http.HttpClient"/> does; 307/308 preserve method and content, which
    /// <see cref="EnsureTheBodyStaysOnItsOrigin"/> has kept to the origin. A hop that leaves the
    /// origin carries only <see cref="SafeCrossOriginHeaders"/>.
    /// </summary>
    /// <remarks>
    /// A 307/308 re-sends the <em>same</em> <see cref="HttpContent"/> instance, which only works
    /// for buffered content. Every connector POST today uses
    /// <see cref="FormUrlEncodedContent"/> or a serialized string, both buffered and re-readable;
    /// a non-buffered body such as <see cref="StreamContent"/> would throw on the second send.
    /// Buffering here to remove that limit would mean holding an arbitrary request body in memory
    /// for a case no connector currently has, so it fails loudly instead.
    /// </remarks>
    private static HttpRequestMessage CloneForRedirect(
        HttpRequestMessage original, HttpStatusCode status, Uri target, bool staysOnOrigin)
    {
        var demoteToGet = DemotesToGet(status);

        var clone = new HttpRequestMessage(
            demoteToGet ? HttpMethod.Get : original.Method, target)
        {
            Version = original.Version,
            VersionPolicy = original.VersionPolicy,
        };

        if (!demoteToGet)
            clone.Content = original.Content;

        foreach (var header in original.Headers)
        {
            if (!staysOnOrigin
                && !SafeCrossOriginHeaders.Contains(header.Key, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            clone.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        foreach (var option in original.Options)
            clone.Options.Set(new HttpRequestOptionsKey<object?>(option.Key), option.Value);

        return clone;
    }

    private static bool DemotesToGet(HttpStatusCode status) =>
        status is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther;

    private static string Origin(Uri uri) => $"{uri.Scheme}://{uri.Authority}";
}
