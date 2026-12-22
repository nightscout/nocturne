using System.Globalization;
using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;

namespace Nocturne.API.Services.Connectors;

/// <summary>
/// Resets one connector's sync cursors for the scope's tenant, and lists the connectors a tenant has
/// configured. Intended for platform-admin use after an upstream connector fix, when corrected/missing
/// historical data must be re-pushed to affected tenants.
/// </summary>
/// <remarks>
/// Each connector's reset is a <see cref="SyncRequest.Reset"/> run up to now that re-pulls the
/// window. What the run forgets once it has signed in is stated on
/// <c>BaseConnectorService.ResetClears</c>. Re-ingested records dedupe on their idempotency keys, so
/// re-running is safe.
/// </remarks>
/// <seealso cref="IConnectorSyncService"/>
public interface IConnectorCursorResetService
{
    /// <summary>
    /// Resets the cursor of one connector of the tenant the scope is opened on. A failure is returned,
    /// not thrown, so one connector does not stop the reset of the next.
    /// </summary>
    /// <param name="connectorName">The connector to re-pull (e.g. <c>nightscout</c>).</param>
    /// <param name="from">Optional lower bound; null re-pulls from the beginning (<see cref="SyncRequest.From"/>).</param>
    /// <param name="dataTypes">Optional data-type filter. When null/empty, every supported type is reset.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>
    /// The sync result; <see cref="SyncResult.AlreadyRunning"/> when another sync holds the connector,
    /// and nothing was reset.
    /// </returns>
    /// <exception cref="InvalidOperationException">The scope is not opened on a tenant.</exception>
    Task<SyncResult> ResetConnectorAsync(
        string connectorName, DateTime? from, List<SyncDataType>? dataTypes, CancellationToken ct);

    /// <summary>
    /// Lists the connectors configured for <paramref name="tenantId"/> with their last-sync and
    /// health state, so an admin can see the data gap before/after a reset.
    /// </summary>
    /// <param name="tenantId">The target tenant.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The configured connectors, or null when the target tenant does not exist.</returns>
    Task<TenantConnectorsDto?> GetTenantConnectorsAsync(Guid tenantId, CancellationToken ct);
}

/// <summary>Sync/health summary for a single configured connector.</summary>
/// <param name="ConnectorName">The connector name (e.g. <c>nightscout</c>).</param>
/// <param name="IsHealthy">Whether the connector last reported healthy.</param>
/// <param name="LastSuccessfulSync">When the connector last completed a successful sync.</param>
/// <param name="LastSyncAttempt">When the connector last attempted a sync.</param>
/// <param name="LastErrorReason">Why the most recent sync failed, if it did.</param>
public record TenantConnectorSummary(
    string ConnectorName,
    bool IsHealthy,
    DateTime? LastSuccessfulSync,
    DateTime? LastSyncAttempt,
    ConnectorSyncReason? LastErrorReason);

/// <summary>A tenant and the connectors it has configured.</summary>
/// <param name="TenantId">The tenant id.</param>
/// <param name="TenantSlug">The tenant slug, for display.</param>
/// <param name="Connectors">One entry per configured connector.</param>
public record TenantConnectorsDto(
    Guid TenantId,
    string TenantSlug,
    IReadOnlyList<TenantConnectorSummary> Connectors);

/// <inheritdoc cref="IConnectorCursorResetService"/>
public class ConnectorCursorResetService : IConnectorCursorResetService
{
    private readonly IConnectorConfigurationRepository _configurations;
    private readonly ITenantRepository _tenants;
    private readonly IConnectorSyncService _syncService;
    private readonly ITenantAccessor _tenantAccessor;
    private readonly TimeProvider _time;
    private readonly ILogger<ConnectorCursorResetService> _logger;

    /// <summary>Initializes a new instance of <see cref="ConnectorCursorResetService"/>.</summary>
    public ConnectorCursorResetService(
        IConnectorConfigurationRepository configurations,
        ITenantRepository tenants,
        IConnectorSyncService syncService,
        ITenantAccessor tenantAccessor,
        TimeProvider timeProvider,
        ILogger<ConnectorCursorResetService> logger)
    {
        _configurations = configurations;
        _tenants = tenants;
        _syncService = syncService;
        _tenantAccessor = tenantAccessor;
        _time = timeProvider;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<SyncResult> ResetConnectorAsync(
        string connectorName, DateTime? from, List<SyncDataType>? dataTypes, CancellationToken ct)
    {
        var tenant = _tenantAccessor.Context
            ?? throw new InvalidOperationException("A cursor reset must run in a scope opened on its tenant.");

        _logger.LogInformation(
            "Resetting cursor for connector {ConnectorName} in tenant {TenantSlug} (from {From})",
            connectorName, tenant.Slug, from?.ToString("o", CultureInfo.InvariantCulture) ?? "beginning");

        try
        {
            return await _syncService.TriggerSyncAsync(
                connectorName, SyncRequest.Reset(from, _time.GetUtcNow().UtcDateTime, dataTypes), ct);
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
        {
            _logger.LogError(ex,
                "Cursor reset failed for connector {ConnectorName} in tenant {TenantSlug}", connectorName, tenant.Slug);
            return new SyncResult { Success = false };
        }
    }

    /// <inheritdoc />
    public async Task<TenantConnectorsDto?> GetTenantConnectorsAsync(Guid tenantId, CancellationToken ct)
    {
        var tenant = await _tenants.GetAsync(tenantId, ct);

        if (tenant is null)
            return null;

        // The job service asks before it has opened the target tenant's scope.
        var connectors = (await _configurations.ListForTenantAsync(tenantId, ct))
            .Select(c => new TenantConnectorSummary(
                c.ConnectorName,
                c.IsHealthy,
                c.LastSuccessfulSync,
                c.LastSyncAttempt,
                c.LastErrorReason))
            .ToList();

        return new TenantConnectorsDto(tenant.Id, tenant.Slug, connectors);
    }
}
