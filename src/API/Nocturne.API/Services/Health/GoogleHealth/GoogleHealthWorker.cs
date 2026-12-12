using Nocturne.API.Multitenancy;
using Nocturne.API.Services.Connectors;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.GoogleHealth.Configurations;
using Nocturne.Connectors.GoogleHealth.Models;
using Nocturne.Connectors.GoogleHealth.Services;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Connectors;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.Health.GoogleHealth;

public sealed class GoogleHealthWorker(
    IServiceScopeFactory scopes,
    GoogleHealthCoordinator coordinator,
    TimeProvider time,
    ILogger<GoogleHealthWorker> logger) : BackgroundService
{
    private static readonly string ConnectorId = ConnectorNames.Canonical(GoogleHealthConnectorService.ConnectorName);

    /// <summary>How long a queued sync waits before asking again while the connector's ledger row is held.</summary>
    internal static readonly TimeSpan LedgerRetry = TimeSpan.FromSeconds(10);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await ProcessRequestsAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                logger.LogError(ex, "Google Health queue polling failed; durable requests will be retried");
                await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken);
            }
        }
    }

    private async Task ProcessRequestsAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Parallel.ForEachAsync(coordinator.ReadRequestsAsync(stoppingToken),
                new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = stoppingToken },
                async (tenantId, ct) =>
            {
                await using var claim = await coordinator.ClaimWorkerAsync(tenantId, ct);
                if (claim is null) return;
                if (await coordinator.DisconnectRequestAsync(tenantId, ct) is { } disconnect)
                {
                    await using var recovery = TenantJobScope.Open(
                        scopes, new TenantContext(tenantId, "", "", true, false), $"connector:{ConnectorId}");
                    await recovery.ServiceProvider.GetRequiredService<Nocturne.Core.Contracts.Health.IGoogleHealthService>()
                        .ResumeDisconnectAsync(disconnect.SubjectId, disconnect.RequestId);
                    return;
                }
                if (!await coordinator.StartQueuedAsync(tenantId, ct)) return;
                var completed = false;
                try
                {
                    // Dropped rather than failed; see GoogleHealthConfigurationLoader.
                    using var listing = scopes.CreateScope();
                    if (!(await listing.ServiceProvider.GetRequiredService<IGoogleHealthPlatformSettings>().GetAsync(ct)).IsConfigured)
                    {
                        completed = true;
                        return;
                    }
                    var tenant = await listing.ServiceProvider.GetRequiredService<ITenantService>()
                        .GetByIdAsync(tenantId, ct);
                    if (tenant is not { IsActive: true })
                    {
                        completed = true;
                        return;
                    }
                    completed = await SyncTenantAsync(tenant.Id, tenant.Slug, tenant.DisplayName, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    var error = ex as GoogleHealthException;
                    logger.LogError(ex,
                        "Queued Google Health sync failed for tenant {TenantId} with code {Code} at stage {Stage}. Exception: {Message}",
                        tenantId, error?.Message ?? "internal_sync", error?.Stage ?? "worker", ex.Message);
                }
                finally
                {
                    if (completed && !ct.IsCancellationRequested) await coordinator.CompleteAsync(tenantId);
                }
            });
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    private async Task<bool> SyncTenantAsync(Guid id, string slug, string displayName, CancellationToken ct)
    {
        await using var scope = TenantJobScope.Open(
            scopes, new TenantContext(id, slug, displayName, true, false), $"connector:{ConnectorId}");
        var sync = scope.ServiceProvider.GetRequiredService<IConnectorSyncService>();
        SyncResult result;
        while (true)
        {
            if (!await coordinator.StartQueuedAsync(id, ct)) return false;
            result = await sync.TriggerSyncAsync(ConnectorId, new SyncRequest(), ct);
            if (!result.AlreadyRunning) break;
            logger.LogInformation(
                "Google Health worker for tenant {TenantId} ({Slug}) is waiting to retry after an active run", id, slug);
            if (result.LedgerHeld)
            {
                // The coordinator gate says nothing of a ledger holder, which may be on another instance.
                await Task.Delay(LedgerRetry, time, ct);
                continue;
            }
            await using (await coordinator.AcquireAsync(id, ct)) { }
            // The connector releases its operation lock just before the outer run guard.
            await Task.Delay(TimeSpan.FromMilliseconds(100), ct);
        }
        var configurations = scope.ServiceProvider.GetRequiredService<IConnectorConfigurationService>();
        var now = time.GetUtcNow().UtcDateTime;
        if (result.Success)
        {
            logger.LogInformation("Google Health worker sync succeeded for tenant {TenantId} ({Slug})", id, slug);
            await configurations.UpdateHealthStateAsync(
                GoogleHealthConnectorService.ConnectorName,
                lastSyncAttempt: now,
                lastSuccessfulSync: now,
                lastErrorMessage: result.Message,
                lastErrorReason: result.Reason,
                lastErrorAt: string.IsNullOrWhiteSpace(result.Message) ? DateTime.MinValue : now,
                isHealthy: true,
                ct: ct);
            return true;
        }

        logger.LogError(
            "Google Health worker sync failed for tenant {TenantId} ({Slug}) with result message: {Message}. Errors: {Errors}",
            id, slug, result.Message, string.Join("; ", result.Errors));

        await configurations.UpdateHealthStateAsync(
            GoogleHealthConnectorService.ConnectorName,
            lastSyncAttempt: now,
            lastErrorMessage: result.Message,
            lastErrorReason: result.Reason ?? ConnectorSyncReason.Failed,
            lastErrorAt: now,
            isHealthy: false,
            ct: ct);
        return true;
    }
}
