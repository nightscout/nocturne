using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Models.Connectors;

namespace Nocturne.Connectors.Core.Interfaces;

/// <summary>
///     Tenant-keyed cache for connector authentication sessions.
///     Singleton service — stores sessions keyed by (connectorName, tenantId).
/// </summary>
public interface IConnectorTokenCache : IConnectorCacheInvalidator
{
    Task<ConnectorSession?> GetAsync(string connectorName, Guid tenantId);
    Task SetAsync(string connectorName, Guid tenantId, ConnectorSession session);
    Task<SemaphoreSlim> GetLockAsync(string connectorName, Guid tenantId);

    /// <summary>
    ///     What this key's last sign-in proved about its failure, or null when it produced a session
    ///     or proved nothing (its attempts ran out, or it threw). Each sign-in replaces the last one's,
    ///     so a run that fails for an outage never reports an earlier run's refusal.
    ///     Recorded here because it is the other outcome of the same sign-in the session comes from,
    ///     and because a sync that never got a token has nothing else to report: with nothing to
    ///     fetch, several connectors finish looking like a successful sync that found no data.
    /// </summary>
    ConnectorSyncReason? GetSignInFailure(string connectorName, Guid tenantId);

    /// <inheritdoc cref="GetSignInFailure"/>
    /// <remarks><paramref name="reason"/> is null when the sign-in succeeded.</remarks>
    void SetSignInFailure(string connectorName, Guid tenantId, ConnectorSyncReason? reason);
}
