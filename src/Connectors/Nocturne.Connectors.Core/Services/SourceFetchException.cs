using Nocturne.Connectors.Core.Utilities;
using Nocturne.Core.Models.Connectors;

namespace Nocturne.Connectors.Core.Services;

/// <summary>
///     The source did not give the data asked for, for a reason its thrower knows.
/// </summary>
public sealed class SourceFetchException(string message, ConnectorSyncReason reason)
    : HttpRequestException(message), INamesSyncReason
{
    public ConnectorSyncReason Reason { get; } = reason;
}
