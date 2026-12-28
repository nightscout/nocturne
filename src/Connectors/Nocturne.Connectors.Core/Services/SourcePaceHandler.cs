using System.Net;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Services.ResponseCapture;
using Nocturne.Infrastructure.Outbound;

namespace Nocturne.Connectors.Core.Services;

/// <summary>
///     Tells <see cref="SourcePace"/> what each request of a sync (<see cref="ConnectorCall.Current"/>) was
///     answered.
/// </summary>
/// <remarks>
///     It sends every request and hands on every answer as it came, so a connector meets a 429 the same way
///     whoever else asks its source. The waiting is the scheduler's, before a sync starts.
/// </remarks>
internal sealed class SourcePaceHandler(SourcePace pace, TimeProvider clock) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (ConnectorCall.Current is not { } call || request.RequestUri is not { IsAbsoluteUri: true } uri)
            return await base.SendAsync(request, cancellationToken);

        var connection = new SourceConnection(call.TenantId, call.ConnectorId);
        call.EndsOnLimit = pace.Asking(connection, uri.Authority) && call.IsScheduled;
        call.IsLimited = false;

        var askedAt = clock.GetUtcNow();
        HttpResponseMessage response;
        try
        {
            response = await base.SendAsync(request, cancellationToken);
        }
        catch (OutboundRefusedException ex) when (ex.IsFinal)
        {
            // Not sent, so its tenant is none of those that ask the address.
            pace.Invalidate(call.ConnectorId, call.TenantId);
            throw;
        }

        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            call.IsLimited = call.EndsOnLimit;
            pace.Refused(connection, askedAt, response.RetryAfter(clock.GetUtcNow()), call.IsScheduled);
        }
        else
        {
            pace.Answered(connection, askedAt);
        }

        return response;
    }
}
