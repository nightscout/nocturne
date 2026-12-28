using Nocturne.Connectors.Core.Utilities;
using Nocturne.Core.Models.Connectors;

namespace Nocturne.Connectors.Core.Services;

/// <summary>
///     The source did not give the data asked for, for a reason its thrower knows.
/// </summary>
public sealed class SourceFetchException(string message, FetchFailure failure)
    : HttpRequestException(message), INamesSyncReason
{
    public ConnectorSyncReason Reason { get; } = failure.Reason;

    /// <remarks>
    ///     Apart from <see cref="HttpRequestException.StatusCode"/>, which stays empty: a catch that retries or
    ///     signs in again on a status must not act on a request that has already failed for good.
    /// </remarks>
    public int? Status { get; } = failure.Status;
}
