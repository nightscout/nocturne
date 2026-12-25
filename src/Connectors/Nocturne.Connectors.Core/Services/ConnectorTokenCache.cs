using System.Collections.Concurrent;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Models.Connectors;

namespace Nocturne.Connectors.Core.Services;

/// <summary>
///     Thread-safe, tenant-keyed cache for connector authentication sessions.
///     Registered as singleton. Per-tenant locking prevents duplicate auth requests.
/// </summary>
public class ConnectorTokenCache(TimeProvider timeProvider) : IConnectorTokenCache
{
    private readonly TimeProvider _timeProvider = timeProvider;
    private readonly ConcurrentDictionary<(string ConnectorName, Guid TenantId), ConnectorSession> _sessions = new();
    private readonly ConcurrentDictionary<(string ConnectorName, Guid TenantId), SemaphoreSlim> _locks = new();
    private readonly ConcurrentDictionary<(string ConnectorName, Guid TenantId), ConnectorSyncReason> _signInFailures = new();

    public Task<ConnectorSession?> GetAsync(string connectorName, Guid tenantId)
    {
        var key = Key(connectorName, tenantId);
        if (!_sessions.TryGetValue(key, out var session))
            return Task.FromResult<ConnectorSession?>(null);
        if (session.ExpiresAt > _timeProvider.GetUtcNow().UtcDateTime)
            return Task.FromResult<ConnectorSession?>(session);

        // A session holds the credentials it was signed in with, so an expired one does not stay in memory.
        _sessions.TryRemove(KeyValuePair.Create(key, session));
        return Task.FromResult<ConnectorSession?>(null);
    }

    public Task SetAsync(string connectorName, Guid tenantId, ConnectorSession session)
    {
        _sessions[Key(connectorName, tenantId)] = session;
        return Task.CompletedTask;
    }

    public Task<SemaphoreSlim> GetLockAsync(string connectorName, Guid tenantId)
    {
        var semaphore = _locks.GetOrAdd(Key(connectorName, tenantId), _ => new SemaphoreSlim(1, 1));
        return Task.FromResult(semaphore);
    }

    /// <inheritdoc />
    public ConnectorSyncReason? GetSignInFailure(string connectorName, Guid tenantId) =>
        _signInFailures.TryGetValue(Key(connectorName, tenantId), out var reason) ? reason : null;

    /// <inheritdoc />
    public void SetSignInFailure(string connectorName, Guid tenantId, ConnectorSyncReason? reason)
    {
        var key = Key(connectorName, tenantId);
        if (reason is { } failure)
            _signInFailures[key] = failure;
        else
            _signInFailures.TryRemove(key, out _);
    }

    public void Invalidate(string connectorName, Guid tenantId)
    {
        _sessions.TryRemove(Key(connectorName, tenantId), out _);
    }

    // Token providers key sessions by their PascalCase ConnectorName constant (e.g. "Eversense"),
    // while invalidation on config save passes the lowercase route name (e.g. "eversense").
    // Normalize so a credential change reliably clears the cached token regardless of casing.
    private static (string, Guid) Key(string connectorName, Guid tenantId) =>
        (connectorName.ToLowerInvariant(), tenantId);
}
