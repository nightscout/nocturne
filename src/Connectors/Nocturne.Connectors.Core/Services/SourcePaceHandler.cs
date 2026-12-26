using System.Net;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Services.ResponseCapture;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Core.Models.Connectors;

namespace Nocturne.Connectors.Core.Services;

/// <summary>
///     Tells <see cref="SourcePace"/> what each request of a sync (<see cref="ConnectorCall.Current"/>) was
///     answered, and keeps a request back while its address or its connection is held.
/// </summary>
/// <remarks>
///     A scheduled sync at an address it shares ends on a 429 or a hold, so it leaves its scheduler slot
///     free and comes back at its turn. Any other sync gets the 429 as it came, and its next attempt waits
///     here for what is left of the hold, up to <see cref="MaxWaitInPlace"/>.
/// </remarks>
internal sealed class SourcePaceHandler(SourcePace pace, TimeProvider clock) : DelegatingHandler
{
    /// <summary>
    ///     The delays of the retry loop's default three attempts together, which leaves a scheduled run
    ///     time to finish within its timeout.
    /// </summary>
    internal static readonly TimeSpan MaxWaitInPlace = TimeSpan.FromSeconds(90);

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (ConnectorCall.Current is not { } call || request.RequestUri is not { } uri)
            return await base.SendAsync(request, cancellationToken);

        var connection = new SourceConnection(call.TenantId, call.ConnectorId);
        if (pace.Asking(connection, uri.Authority) is { } until)
        {
            var wait = until - clock.GetUtcNow();
            if (EndsOnLimit(call, connection) || wait > MaxWaitInPlace)
                throw Limited("The source asked for fewer requests, so this one was not sent.");
            if (wait > TimeSpan.Zero)
                await Task.Delay(wait, clock, cancellationToken);
        }

        var askedAt = clock.GetUtcNow();
        var response = await base.SendAsync(request, cancellationToken);
        if (response.StatusCode != HttpStatusCode.TooManyRequests)
        {
            pace.Answered(connection, askedAt);
            return response;
        }

        pace.Refused(connection, askedAt, response.RetryAfter(clock.GetUtcNow()));
        if (!EndsOnLimit(call, connection))
            return response;

        response.Dispose();
        throw Limited("The source answered 429: too many requests.");
    }

    private bool EndsOnLimit(ConnectorCall call, SourceConnection connection) =>
        call.IsScheduled && pace.IsShared(connection);

    private static SourceFetchException Limited(string message) =>
        new(message, FetchFailure.Of(HttpStatusCode.TooManyRequests));
}
