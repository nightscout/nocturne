using Nocturne.Connectors.Core.Services;
using Nocturne.API.Helpers;
using Nocturne.API.Multitenancy;
using Nocturne.API.Services.Jobs;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.Connectors;

/// <summary>
/// Service for triggering manual on-demand sync operations for data source connectors.
/// </summary>
/// <seealso cref="ConnectorSyncService"/>
public interface IConnectorSyncService
{
    /// <summary>
    /// Triggers an immediate sync for the specified connector within the current tenant context.
    /// </summary>
    /// <param name="connectorId">The connector identifier (e.g., <c>"dexcom"</c>, <c>"nightscout"</c>).</param>
    /// <param name="request">The sync request parameters such as date range and data types.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A <see cref="SyncResult"/> indicating success or failure with a status message.</returns>
    Task<SyncResult> TriggerSyncAsync(
        string connectorId,
        SyncRequest request,
        CancellationToken ct
    );

    /// <summary>
    /// Whether this instance can run a sync of the connector: its executor is registered, which an
    /// instance setting that turns the connector off prevents whatever the tenant stored.
    /// </summary>
    bool CanSync(string connectorId);
}

/// <summary>
/// Implementation of <see cref="IConnectorSyncService"/> that resolves the appropriate
/// <see cref="IConnectorSyncExecutor"/> from a child DI scope and executes the sync
/// with the current tenant context propagated into that scope.
/// </summary>
/// <remarks>
/// A child scope is created per sync operation so that scoped services (e.g., DbContext,
/// tenant-aware repositories) are properly isolated and disposed after the sync completes.
/// <para>
/// A run holds the connector's ledger row for the tenant (<see cref="JobRowHold"/>), the row its
/// scheduled sync and an operator job such as <c>tandem-redate</c> hold, so it is refused while either
/// runs on any instance and keeps both off while it runs. A tenant with no row yet has nothing there to
/// hold; <see cref="TenantRunGuard"/> keeps two runs of one process apart then. The row is taken before
/// the guard, the order the scheduled sync takes them in, so the two never each hold one and both refuse.
/// </para>
/// </remarks>
/// <seealso cref="IConnectorSyncService"/>
/// <seealso cref="ISyncProgressReporter"/>
public class ConnectorSyncService : IConnectorSyncService
{
    private readonly IServiceProvider _serviceProvider;
    private readonly ITenantAccessor _tenantAccessor;
    private readonly ILogger<ConnectorSyncService> _logger;
    private readonly ISyncProgressReporter _progressReporter;
    private readonly TenantRunGuard _runGuard;
    private readonly IJobLedger _ledger;
    private readonly TimeProvider _timeProvider;

    /// <summary>
    /// Initializes a new instance of <see cref="ConnectorSyncService"/>.
    /// </summary>
    /// <param name="serviceProvider">Root service provider used to create child scopes per sync.</param>
    /// <param name="tenantAccessor">Provides the current tenant context to propagate into each sync scope.</param>
    /// <param name="logger">The logger instance.</param>
    /// <param name="progressReporter">Reporter for streaming sync progress events to clients via SignalR.</param>
    /// <param name="runGuard">Refuses a sync for a connector and tenant that is already running.</param>
    /// <param name="ledger">The job ledger whose connector row a run holds.</param>
    /// <param name="timeProvider">Clock the run's <see cref="SyncResult.DurationMs"/> is measured on.</param>
    public ConnectorSyncService(
        IServiceProvider serviceProvider,
        ITenantAccessor tenantAccessor,
        ILogger<ConnectorSyncService> logger,
        ISyncProgressReporter progressReporter,
        TenantRunGuard runGuard,
        IJobLedger ledger,
        TimeProvider timeProvider
    )
    {
        _serviceProvider = serviceProvider;
        _tenantAccessor = tenantAccessor;
        _logger = logger;
        _progressReporter = progressReporter;
        _runGuard = runGuard;
        _ledger = ledger;
        _timeProvider = timeProvider;
    }

    public bool CanSync(string connectorId) =>
        _serviceProvider.GetServices<IConnectorSyncExecutor>()
            .Any(e => e.ConnectorId.Equals(connectorId, StringComparison.OrdinalIgnoreCase));

    public async Task<SyncResult> TriggerSyncAsync(
        string connectorId,
        SyncRequest request,
        CancellationToken ct
    )
    {
        var loggedConnectorId = LogText.Sanitize(connectorId);

        if (request.WindowError() is { } windowError)
        {
            _logger.LogWarning(
                "Refused manual sync for connector {ConnectorId}: {WindowError}", loggedConnectorId, windowError);
            return new SyncResult
            {
                Success = false,
                Reason = ConnectorSyncReason.InvalidRange,
                Message = windowError,
                Errors = { windowError },
            };
        }

        var tenantId = _tenantAccessor.Context?.TenantId ?? Guid.Empty;
        var started = _timeProvider.GetTimestamp();
        var actor = $"connector:{ConnectorNames.Canonical(connectorId)}";

        try
        {
            // A manual sync is attributed as connector:<id>; a scheduled one runs as job:connector:<id>.
            await using var scope = TenantJobScope.Open(_serviceProvider, _tenantAccessor.Context, actor);

            var executors = scope.ServiceProvider.GetServices<IConnectorSyncExecutor>();
            var executor = executors.FirstOrDefault(e =>
                e.ConnectorId.Equals(connectorId, StringComparison.OrdinalIgnoreCase));

            if (executor is null)
            {
                _logger.LogWarning(
                    "Unknown or disabled connector {ConnectorId}", loggedConnectorId);
                return new SyncResult
                {
                    Success = false,
                    Reason = ConnectorSyncReason.ConnectorUnavailable,
                    Message = $"Unknown connector: {connectorId}",
                };
            }

            var (hold, busy) = tenantId == Guid.Empty
                ? ((JobRowHold?)null, false)
                : await JobRowHold.TryAsync(
                    _ledger, actor, $"connector:{executor.ConnectorId}", tenantId, _timeProvider,
                    (trouble, error) => LogHoldTrouble(loggedConnectorId, trouble, error),
                    ct);
            if (busy)
                return AlreadyRunning(connectorId, loggedConnectorId, ledgerHeld: true);

            await using (hold)
            {
                using var lease = _runGuard.TryAcquire(tenantId, connectorId);
                if (lease is null)
                    return AlreadyRunning(connectorId, loggedConnectorId, ledgerHeld: false);

                using var run = hold is null ? null : CancellationTokenSource.CreateLinkedTokenSource(ct, hold.Lost);
                _logger.LogInformation("Manual sync triggered for connector {ConnectorId}", loggedConnectorId);

                var result = await executor.ExecuteSyncAsync(scope.ServiceProvider, request, run?.Token ?? ct, _progressReporter);
                result.DurationMs = ElapsedMs(started);

                if (result.Success
                    && ConnectorMetadataService.GetRegistrationByConnectorId(connectorId) is { } registration)
                    await scope.ServiceProvider.GetRequiredService<IConnectorSignInNotices>().EndAsync(
                        scope.ServiceProvider, new ConnectorNoticeName(registration.ConnectorName, registration.DisplayName), ct);

                _logger.LogInformation(
                    "Manual sync for {ConnectorId} completed: Success={Success}, Message={Message}",
                    loggedConnectorId,
                    result.Success,
                    result.Message
                );

                return result;
            }
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("No service for type"))
        {
            _logger.LogWarning(
                "Connector {ConnectorId} is not registered (likely disabled)",
                loggedConnectorId
            );
            return new SyncResult
            {
                Success = false,
                Reason = ConnectorSyncReason.ConnectorUnavailable,
                Message = $"Connector '{connectorId}' is not configured or is disabled",
            };
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
        {
            _logger.LogError(
                ex,
                "Error during manual sync for connector {ConnectorId}",
                loggedConnectorId
            );
            return new SyncResult
            {
                Success = false,
                Reason = ConnectorFaults.ReasonOf(ex) ?? ConnectorSyncReason.Failed,
                Message = $"Sync failed: {ex.Message}",
                DurationMs = ElapsedMs(started),
            };
        }
    }

    private void LogHoldTrouble(string loggedConnectorId, HoldTrouble trouble, Exception? error)
    {
        if (trouble == HoldTrouble.Retrying)
            _logger.LogWarning(
                error, "Manual sync for connector {ConnectorId} could not renew its ledger lease; retrying at the next beat",
                loggedConnectorId);
        else if (trouble == HoldTrouble.CancellationFailed)
            _logger.LogWarning(
                error, "A callback stopping the manual sync for connector {ConnectorId} threw", loggedConnectorId);
        else if (trouble == HoldTrouble.ReleaseFailed)
            _logger.LogWarning(
                error, "Manual sync for connector {ConnectorId} could not release its ledger row; it frees itself when the lease ends",
                loggedConnectorId);
        else
            _logger.LogWarning(
                error, "Manual sync for connector {ConnectorId} lost its ledger lease ({Trouble}); stopping it",
                loggedConnectorId, trouble);
    }

    private SyncResult AlreadyRunning(string connectorId, string loggedConnectorId, bool ledgerHeld)
    {
        _logger.LogInformation(
            "Refused manual sync for connector {ConnectorId}: a sync for this connector is already running",
            loggedConnectorId);
        return new SyncResult
        {
            Success = false,
            AlreadyRunning = true,
            LedgerHeld = ledgerHeld,
            Reason = ConnectorSyncReason.AlreadyRunning,
            Message = $"A sync for connector '{connectorId}' is already running",
        };
    }

    private long ElapsedMs(long started) =>
        (long)_timeProvider.GetElapsedTime(started).TotalMilliseconds;
}
