using System.Collections.Concurrent;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Models.Configuration;

namespace Nocturne.Connectors.Nightscout.Services.WriteBack;

/// <summary>
/// Circuit breaker for the traffic a tenant sends to its Nightscout.
/// Opens after consecutive failures and stays open for a recovery period
/// to avoid hammering an unavailable Nightscout instance. Failures are counted per tenant and per
/// <see cref="NightscoutBreakerTraffic"/>, so the compatibility proxy's failures never stop write-back, and
/// one tenant's dead upstream never stops another tenant's write-back. The proxy forwards to the one
/// shared address the instance configures, so a dead address there opens the proxy's breaker for each
/// tenant that calls it. It also holds the tenants whose write-back
/// the upstream refused with a 401: a refusal that waiting cannot clear. A pause holds only for the
/// secret that was refused, so a changed secret writes at once, and a save of the connector's
/// configuration ends it.
/// It remembers when each tenant's upstream last answered a write-back write (<see cref="HasWrittenLately"/>).
/// Registered as singleton — all fields must be thread-safe.
/// </summary>
public class NightscoutCircuitBreaker(TimeProvider timeProvider) : IConnectorWriteBackPauses, IConnectorWriteBackBreaker
{
    private const string ConnectorId = "nightscout";

    private readonly TimeProvider _timeProvider = timeProvider;
    private readonly ConcurrentDictionary<Guid, Refusal> _paused = new();
    private readonly ConcurrentDictionary<(Guid TenantId, NightscoutBreakerTraffic Traffic), Failures> _failures = new();
    private readonly ConcurrentDictionary<Guid, long> _writtenAtTicks = new();
    private const int FailureThreshold = 5;
    private static readonly TimeSpan RecoveryTimeout = TimeSpan.FromSeconds(60);

    /// <summary>Far longer than a send takes from the upstream's answer to its stamp on the sent row.</summary>
    private static readonly TimeSpan Lately = TimeSpan.FromMinutes(5);

    private readonly record struct Failures(int Count, long LastAtTicks);

    public bool IsOpen(Guid tenantId, NightscoutBreakerTraffic traffic) =>
        _failures.TryGetValue((tenantId, traffic), out var failures)
        && failures.Count >= FailureThreshold
        && _timeProvider.GetUtcNow().Ticks - failures.LastAtTicks < RecoveryTimeout.Ticks;

    /// <inheritdoc />
    public bool IsWriteBackOpen(Guid tenantId) => IsOpen(tenantId, NightscoutBreakerTraffic.WriteBack);

    public void RecordSuccess(Guid tenantId, NightscoutBreakerTraffic traffic)
    {
        _failures.TryRemove((tenantId, traffic), out _);
        if (traffic == NightscoutBreakerTraffic.WriteBack)
            _writtenAtTicks[tenantId] = _timeProvider.GetUtcNow().Ticks;
    }

    /// <summary>Whether the upstream answered a write-back write of the tenant in the last five minutes.</summary>
    public bool HasWrittenLately(Guid tenantId) =>
        _writtenAtTicks.TryGetValue(tenantId, out var at) && _timeProvider.GetUtcNow().Ticks - at < Lately.Ticks;

    public void RecordFailure(Guid tenantId, NightscoutBreakerTraffic traffic)
    {
        var now = _timeProvider.GetUtcNow().Ticks;
        _failures.AddOrUpdate(
            (tenantId, traffic),
            new Failures(1, now),
            (_, failures) => new Failures(failures.Count + 1, now));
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
