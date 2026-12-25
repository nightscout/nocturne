using System.Net;

namespace Nocturne.Widget.Contracts;

/// <summary>
/// The client for requests that carry a token, a code or another secret. It follows no redirect, since that would
/// send the secret on to a server that did not issue it, with one exception: a 307 or 308 from http to https on the
/// same host, which is how a proxy answers a server URL that was saved with http. The request is then sent there
/// once, with its body and its access token. Any other redirect is returned as the response.
/// </summary>
public sealed class OAuthHttpClient : HttpClient
{
    /// <summary>Creates a client that connects to servers.</summary>
    public OAuthHttpClient()
        : this(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        })
    {
    }

    /// <summary>Creates a client over <paramref name="primary"/>, which must not follow redirects itself.</summary>
    public OAuthHttpClient(HttpMessageHandler primary)
        : base(new HttpsUpgradeHandler(primary))
    {
    }

    private sealed class HttpsUpgradeHandler(HttpMessageHandler primary) : DelegatingHandler(primary)
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await base.SendAsync(request, cancellationToken);
            if (HttpsUpgradeOf(request.RequestUri, response) is not { } upgraded)
                return response;

            response.Dispose();
            request.RequestUri = upgraded;
            return await base.SendAsync(request, cancellationToken);
        }

        private static Uri? HttpsUpgradeOf(Uri? asked, HttpResponseMessage response) =>
            response.StatusCode is HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect
            && asked is { Scheme: "http" }
            && response.Headers.Location is { IsAbsoluteUri: true } target
            && target.Scheme == Uri.UriSchemeHttps
            && string.Equals(asked.IdnHost, target.IdnHost, StringComparison.OrdinalIgnoreCase)
                ? target
                : null;
    }
}
