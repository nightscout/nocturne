using System.Globalization;
using Nocturne.API.Models;
using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.Services;
using Nocturne.Infrastructure.Data.Services;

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
    /// The names of the connectors configured for <paramref name="tenantId"/>, for a reset of each.
    /// </summary>
    /// <returns>The target, or null when the tenant does not exist.</returns>
    Task<TenantConnectorNames?> ListConnectorNamesAsync(Guid tenantId, CancellationToken ct);

    /// <summary>
    /// Lists the connectors configured for <paramref name="tenantId"/> with their last sync and
    /// status, so an admin can see the data gap before/after a reset.
    /// </summary>
    /// <param name="tenantId">The target tenant.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The configured connectors, or null when the target tenant does not exist.</returns>
    Task<TenantConnectorsDto?> GetTenantConnectorsAsync(Guid tenantId, CancellationToken ct);
}

/// <summary>A tenant and the names of the connectors it has configured.</summary>
public record TenantConnectorNames(Guid TenantId, string TenantSlug, IReadOnlyList<string> ConnectorNames);

/// <summary>Sync summary for a single configured connector.</summary>
/// <param name="ConnectorName">The connector name (e.g. <c>nightscout</c>).</param>
/// <param name="Status">
/// The connector's status, as the tenant sees it (<see cref="ConnectorStatusDto.Status"/>).
/// </param>
/// <param name="LastSuccessfulSync">When the connector last completed a successful sync.</param>
/// <param name="LastSyncAttempt">When the connector last attempted a sync.</param>
/// <param name="LastErrorReason">Why the most recent sync failed, if it did.</param>
/// <param name="LastErrorRead">The read that <paramref name="LastErrorReason"/> is about, when it is about one.</param>
/// <param name="SourceEnd">The shutdown of the source that can be behind the failure, if any.</param>
public record TenantConnectorSummary(
    string ConnectorName,
    ConnectionStatus Status,
    DateTime? LastSuccessfulSync,
    DateTime? LastSyncAttempt,
    ConnectorSyncReason? LastErrorReason,
    ConnectorFailedRead? LastErrorRead,
    ConnectorSourceEnd? SourceEnd);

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
    private readonly IServiceProvider _scope;
    private readonly TimeProvider _time;
    private readonly ILogger<ConnectorCursorResetService> _logger;

    /// <summary>Initializes a new instance of <see cref="ConnectorCursorResetService"/>.</summary>
    public ConnectorCursorResetService(
        IConnectorConfigurationRepository configurations,
        ITenantRepository tenants,
        IConnectorSyncService syncService,
        ITenantAccessor tenantAccessor,
        IServiceProvider scope,
        TimeProvider timeProvider,
        ILogger<ConnectorCursorResetService> logger)
    {
        _configurations = configurations;
        _tenants = tenants;
        _syncService = syncService;
        _tenantAccessor = tenantAccessor;
        _scope = scope;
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
    public async Task<TenantConnectorNames?> ListConnectorNamesAsync(Guid tenantId, CancellationToken ct)
    {
        var tenant = await _tenants.GetAsync(tenantId, ct);
        if (tenant is null)
            return null;

        // The job service asks before it has opened the target tenant's scope.
        var configurations = await _configurations.ListForTenantAsync(tenantId, ct);
        return new TenantConnectorNames(
            tenant.Id, tenant.Slug, configurations.Select(c => c.ConnectorName).ToList());
    }

    /// <inheritdoc />
    public async Task<TenantConnectorsDto?> GetTenantConnectorsAsync(Guid tenantId, CancellationToken ct)
    {
        var tenant = await _tenants.GetAsync(tenantId, ct);
        if (tenant is null)
            return null;

        var configurations = await _configurations.ListForTenantAsync(tenantId, ct);

        // The status is read in a scope of the target tenant, whom a platform admin may see.
        var target = new TenantContext(tenant.Id, tenant.Slug, tenant.DisplayName, tenant.IsActive, tenant.IsDemo);
        await using var scope = TenantJobScope.OpenFor(
            _scope, TenantReader.Of(_scope).ForTenant(target), "service:connector-admin");
        var statuses = (await scope.ServiceProvider.GetRequiredService<IConnectorHealthService>()
                .GetConnectorStatusesAsync(ct))
            .ToDictionary(s => s.Id, StringComparer.OrdinalIgnoreCase);

        var connectors = configurations
            .Select(c => new TenantConnectorSummary(
                c.ConnectorName,
                // A connector this build no longer has does not sync.
                statuses.GetValueOrDefault(c.ConnectorName)?.Status ?? ConnectionStatus.Disabled,
                c.LastSuccessfulSync,
                c.LastSyncAttempt,
                c.LastErrorReason,
                c.LastErrorRead,
                statuses.GetValueOrDefault(c.ConnectorName)?.SourceEnd))
            .ToList();

        return new TenantConnectorsDto(tenant.Id, tenant.Slug, connectors);
    }
}
