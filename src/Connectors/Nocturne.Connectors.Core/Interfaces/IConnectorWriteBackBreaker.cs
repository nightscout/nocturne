namespace Nocturne.Connectors.Core.Interfaces;

/// <summary>
///     The Nightscout connector's write-back breaker: stops a tenant's write-back to its Nightscout
///     site after repeated failures, until a recovery period passes. One per instance.
/// </summary>
public interface IConnectorWriteBackBreaker
{
    /// <returns>Whether the tenant's write-back is stopped by failures.</returns>
    bool IsWriteBackOpen(Guid tenantId);
}
