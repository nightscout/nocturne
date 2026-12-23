using Nocturne.Connectors.Core.Utilities;
using Nocturne.Core.Models.Connectors;

namespace Nocturne.Connectors.Core.Services;

/// <summary>
///     The source did not give the data asked for. Carries no status, so a retry loop does not send the
///     request again for it.
/// </summary>
public sealed class SourceFetchException(string message, ConnectorSyncReason reason)
    : HttpRequestException(message), INamesSyncReason
{
    public ConnectorSyncReason Reason { get; } = reason;
}
