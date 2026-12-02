using System.Net.Http.Headers;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Infrastructure.Outbound;

namespace Nocturne.Connectors.Core.Services;

/// <summary>
/// Refuses a request that holds a header value outside <see cref="ConnectorHeaderValue"/>, naming
/// the header and never the value. Registered by <c>HttpClientExtensions.ConfigureConnectorClient</c>
/// beneath <see cref="LinkLocalGuardHandler"/>, so each hop of a redirect passes it.
/// </summary>
public sealed class HeaderValueGuardHandler : DelegatingHandler
{
    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if ((NotCarried(request.Headers) ?? NotCarried(request.Content?.Headers)) is { } header)
        {
            throw new OutboundRefusedException(
                $"Nocturne did not send a request. The '{header}' header of the request has a character that Nocturne cannot send.",
                isFinal: true);
        }

        return base.SendAsync(request, cancellationToken);
    }

    private static string? NotCarried(HttpHeaders? headers)
    {
        if (headers is null)
            return null;

        foreach (var (name, values) in headers.NonValidated)
        {
            foreach (var value in values)
            {
                if (!ConnectorHeaderValue.Carries(value))
                    return name;
            }
        }

        return null;
    }
}
