using System.Collections.Concurrent;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Models.Configuration;

namespace Nocturne.Connectors.Nightscout.Services.WriteBack;

/// <summary>
/// Shared circuit breaker for all Nightscout write-back sinks.
/// Opens after consecutive failures and stays open for a recovery period
/// to avoid hammering an unavailable Nightscout instance. It also holds the tenants whose write-back
/// the upstream refused with a 401: a refusal that waiting cannot clear, so those stay paused until
/// the tenant saves the connector's configuration.
/// Registered as singleton — all fields must be thread-safe.
/// </summary>
/// <param name="timeProvider">
/// Clock used for the recovery window. The container supplies
/// <see cref="TimeProvider.System"/>, so the default applies only to direct construction.
/// </param>
public class NightscoutCircuitBreaker(TimeProvider? timeProvider = null) : IConnectorWriteBackPauses
{
    private const string ConnectorId = "nightscout";

    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly ConcurrentDictionary<Guid, ConnectorWriteBackPause> _paused = new();
    private long _consecutiveFailures;
    private long _openedAtTicks;
    private const int FailureThreshold = 5;
    private static readonly TimeSpan RecoveryTimeout = TimeSpan.FromSeconds(60);

    public bool IsOpen =>
        Interlocked.Read(ref _consecutiveFailures) >= FailureThreshold
        && _timeProvider.GetUtcNow().Ticks - Interlocked.Read(ref _openedAtTicks) < RecoveryTimeout.Ticks;

    public void RecordSuccess()
    {
        Interlocked.Exchange(ref _consecutiveFailures, 0);
        Interlocked.Exchange(ref _openedAtTicks, 0);
    }

    public void RecordFailure()
    {
        Interlocked.Exchange(ref _openedAtTicks, _timeProvider.GetUtcNow().Ticks);
        Interlocked.Increment(ref _consecutiveFailures);
    }

    public void Pause(Guid tenantId, ConnectorWriteBackPause reason) => _paused[tenantId] = reason;

    public bool IsPaused(Guid tenantId) => _paused.ContainsKey(tenantId);

    /// <inheritdoc />
    public ConnectorWriteBackPause? Get(string connectorName, Guid tenantId) =>
        ConnectorNames.Canonical(connectorName) == ConnectorId && _paused.TryGetValue(tenantId, out var reason)
            ? reason
            : null;

    /// <inheritdoc />
    public void Invalidate(string connectorName, Guid tenantId)
    {
        if (ConnectorNames.Canonical(connectorName) == ConnectorId)
            _paused.TryRemove(tenantId, out _);
    }
}
