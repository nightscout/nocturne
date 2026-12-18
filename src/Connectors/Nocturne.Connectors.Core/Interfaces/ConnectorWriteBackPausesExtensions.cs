using Nocturne.Core.Models.Configuration;

namespace Nocturne.Connectors.Core.Interfaces;

public static class ConnectorWriteBackPausesExtensions
{
    /// <returns>Why the connector sends no write-back for the tenant according to the first store that pauses it, or null when none does.</returns>
    public static ConnectorWriteBackPause? Get(
        this IEnumerable<IConnectorWriteBackPauses> pauses,
        string connectorName,
        Guid tenantId) =>
        pauses
            .Select(store => store.Get(connectorName, tenantId))
            .FirstOrDefault(pause => pause is not null);
}
