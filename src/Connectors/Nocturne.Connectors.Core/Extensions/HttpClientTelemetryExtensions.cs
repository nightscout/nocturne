using Microsoft.Extensions.DependencyInjection;
using Nocturne.Core.Constants;

namespace Nocturne.Connectors.Core.Extensions;

public static class HttpClientTelemetryExtensions
{
    /// <summary>
    ///     Keeps the URL of each request out of the client's telemetry, for a client whose request path or
    ///     query can be a credential. The factory's request logging writes the request URI, so it is removed.
    ///     Each span records <paramref name="shown"/> as the request's <see cref="OutboundTelemetry.DisplayUrl"/>.
    /// </summary>
    public static IHttpClientBuilder ShowInTelemetry(this IHttpClientBuilder builder, Func<Uri, string> shown) =>
        builder.RemoveAllLoggers().AddHttpMessageHandler(() => new ShownRequestHandler(shown));

    private sealed class ShownRequestHandler(Func<Uri, string> shown) : DelegatingHandler
    {
        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Mark(request);
            return base.Send(request, cancellationToken);
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Mark(request);
            return base.SendAsync(request, cancellationToken);
        }

        private void Mark(HttpRequestMessage request)
        {
            if (request.RequestUri is { IsAbsoluteUri: true } uri)
                request.Options.Set(OutboundTelemetry.DisplayUrl, shown(uri));
        }
    }
}
