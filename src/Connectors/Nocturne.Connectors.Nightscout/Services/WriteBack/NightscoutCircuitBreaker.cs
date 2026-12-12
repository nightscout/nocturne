using System.Collections.Concurrent;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Models.Configuration;

namespace Nocturne.Connectors.Nightscout.Services.WriteBack;

/// <summary>
/// Shared circuit breaker for all Nightscout write-back sinks.
/// Opens after consecutive failures and stays open for a recovery period
/// to avoid hammering an unavailable Nightscout instance. It also holds the tenants whose write-back
/// the upstream refused with a 401: a refusal that waiting cannot clear. A pause holds only for the
/// secret that was refused, so a changed secret writes at once, and a save of the connector's
/// configuration ends it.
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
    private readonly ConcurrentDictionary<Guid, Refusal> _paused = new();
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

    private readonly record struct Refusal(ConnectorWriteBackPause Reason, string Fingerprint);

    /// <summary>
    /// Names the secret a refusal is held against without keeping it: the <c>api-secret</c> header value
    /// is itself the credential Nightscout accepts, so only a hash of it is stored. A blank secret is "".
    /// </summary>
    public static string Fingerprint(string? apiSecret) =>
        NightscoutConnectorService.ApiSecretHeaderValue(apiSecret) is { } header ? HashUtils.Sha256Hex(header) : "";

    public void Pause(Guid tenantId, ConnectorWriteBackPause reason, string fingerprint) =>
        _paused[tenantId] = new Refusal(reason, fingerprint);

    /// <returns>Whether the tenant's write-back is paused for the secret with <paramref name="fingerprint"/>.</returns>
    public bool IsPaused(Guid tenantId, string fingerprint) =>
        _paused.TryGetValue(tenantId, out var pause) && pause.Fingerprint == fingerprint;

    /// <summary>
    /// Ends a pause held for another secret than the one the upstream just accepted a request with, so
    /// health stops reporting a pause once writes go through again. A pause for this secret stands.
    /// </summary>
    public void ResumeUnlessPausedFor(Guid tenantId, string fingerprint)
    {
        if (_paused.TryGetValue(tenantId, out var pause) && pause.Fingerprint != fingerprint)
            _paused.TryRemove(KeyValuePair.Create(tenantId, pause));
    }

    /// <inheritdoc />
    public ConnectorWriteBackPause? Get(string connectorName, Guid tenantId) =>
        ConnectorNames.Canonical(connectorName) == ConnectorId && _paused.TryGetValue(tenantId, out var pause)
            ? pause.Reason
            : null;

    /// <inheritdoc />
    public void Invalidate(string connectorName, Guid tenantId)
    {
        if (ConnectorNames.Canonical(connectorName) == ConnectorId)
            _paused.TryRemove(tenantId, out _);
    }
}
