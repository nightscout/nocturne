namespace Nocturne.Connectors.Core.Interfaces;

/// <summary>
///     Stops a tenant's write-back to a connector's source after repeated failures, until a
///     recovery period passes.
/// </summary>
public interface IConnectorWriteBackBreaker
{
    /// <returns>Whether the connector's write-back for the tenant is stopped by failures.</returns>
    bool IsWriteBackOpen(string connectorName, Guid tenantId);
}
