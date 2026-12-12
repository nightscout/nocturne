using Nocturne.Core.Models.Configuration;

namespace Nocturne.Connectors.Core.Interfaces;

/// <summary>
///     Holds the tenants whose connector sends no write-back because the source refused its
///     credential. A save of the connector's configuration ends the pause through
///     <see cref="IConnectorCacheInvalidator"/>, and writes made during it are not sent later.
/// </summary>
public interface IConnectorWriteBackPauses : IConnectorCacheInvalidator
{
    /// <returns>Why the connector sends no write-back for the tenant, or null when it does.</returns>
    ConnectorWriteBackPause? Get(string connectorName, Guid tenantId);
}
