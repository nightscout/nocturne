using Nocturne.API.Models;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Services;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Configuration;

namespace Nocturne.API.Services.Connectors;

/// <summary>
/// Aggregates connector health information by combining ASP.NET Core health check results with
/// per-connector configuration presence and last-reading timestamps. Used by the admin dashboard
/// to display live connector status.
/// </summary>
/// <seealso cref="IConnectorHealthService"/>
public class ConnectorHealthService(
    IConfiguration configuration,
    IDataSourceService dataSourceService,
    IConnectorConfigurationService connectorConfigService,
    IEnumerable<IConnectorWriteBackPauses> writeBackPauses,
    ITenantAccessor tenantAccessor,
    ILogger<ConnectorHealthService> logger,
    TimeProvider timeProvider
) : IConnectorHealthService
{
    private record ConnectorDefinition(
        string Id, // Matches AvailableConnector.Id and health check name
        string ConfigKey,
        string DataSourceId
    ); // Maps to DataSources constant (e.g., "glooko-connector")

    private static IReadOnlyList<ConnectorDefinition> GetConnectorDefinitions()
    {
        return ConnectorMetadataService
            .GetAll()
            .Select(connector => new ConnectorDefinition(
                connector.ConnectorName.ToLowerInvariant(),
                connector.ConnectorName,
                connector.DataSourceId
            ))
            .ToList();
    }

    public async Task<IEnumerable<ConnectorStatusDto>> GetConnectorStatusesAsync(
        CancellationToken cancellationToken = default
    )
    {
        var connectors = GetConnectorDefinitions();
        logger.LogDebug("Getting status for all {Count} connectors", connectors.Count);

        // Fetch config status for all connectors in one query (provides HasSecrets, HasDatabaseConfig)
        var allConfigStatuses = await connectorConfigService.GetAllConnectorStatusAsync(cancellationToken);
        var configStatusByName = allConfigStatuses.ToDictionary(
            s => s.ConnectorName,
            StringComparer.OrdinalIgnoreCase);

        // Historical data counts whether or not the connector is configured (glucose + treatments + state spans)
        var statsBySource = await dataSourceService.GetDataSourceStatsAsync(
            [.. connectors.Select(c => c.DataSourceId)], cancellationToken);

        var results = new List<ConnectorStatusDto>();
        foreach (var connector in connectors)
        {
            configStatusByName.TryGetValue(connector.Id, out var configStatus);
            var status = await GetConnectorStatusWithDbStatsAsync(
                connector, configStatus, statsBySource[connector.DataSourceId], cancellationToken);
            results.Add(status);
        }

        // Filter out connectors that are not configured and have no data (truly unused)
        return results
            .Where(r =>
                r.State != "Not Configured"
                || r.TotalEntries > 0
            )
            .ToList();
    }

    private async Task<ConnectorStatusDto> GetConnectorStatusWithDbStatsAsync(
        ConnectorDefinition connector,
        ConnectorStatusInfo? configStatus,
        DataSourceStats dbStats,
        CancellationToken cancellationToken
    )
    {
        // Query configuration once for both enabled state and health state
        var dbConfig = configStatus is { HasDatabaseConfig: false }
            ? null
            : await connectorConfigService.GetConfigurationAsync(connector.Id, cancellationToken);

        // Determine enabled state (check environment config first)
        var envEnabled = configuration.ConnectorEnabled(connector.ConfigKey);
        var enabledConfig = envEnabled == false ? false : (dbConfig?.IsActive ?? envEnabled);

        var hasDatabaseConfig = configStatus?.HasDatabaseConfig ?? dbConfig != null;
        var hasSecrets = configStatus?.HasSecrets ?? false;

        // Extract health state from the same config
        ConnectorHealthStateDto? healthState = null;
        if (dbConfig != null)
        {
            healthState = new ConnectorHealthStateDto
            {
                LastSyncAttempt = dbConfig.LastSyncAttempt,
                LastSuccessfulSync = dbConfig.LastSuccessfulSync,
                LastErrorMessage = dbConfig.LastErrorMessage,
                LastErrorReason = dbConfig.LastErrorReason,
                LastErrorAt = dbConfig.LastErrorAt,
                IsHealthy = dbConfig.IsHealthy
            };
        }

        logger.LogInformation(
            "Connector {Id}: EnabledConfig={EnabledConfig}, DataSourceId={DataSourceId}, TotalEntries={TotalEntries}, TotalTreatments={TotalTreatments}, TotalStateSpans={TotalStateSpans}",
            connector.Id,
            enabledConfig?.ToString() ?? "not configured",
            connector.DataSourceId,
            dbStats.TotalEntries,
            dbStats.TotalTreatments,
            dbStats.TotalStateSpans
        );

        // Use per-type breakdown dictionaries from database stats
        var totalBreakdown = dbStats.TypeBreakdown;
        var last24HBreakdown = dbStats.TypeBreakdownLast24Hours;

        // If explicitly disabled, return disabled status without checking health
        if (enabledConfig == false)
        {
            // Connector is explicitly disabled - return database-only stats
            // Use TotalItems which combines entries + treatments + state spans
            return new ConnectorStatusDto
            {
                Id = connector.Id,
                Name = connector.Id,
                Status = "Disabled",
                TotalEntries = dbStats.TotalItems,
                LastEntryTime = dbStats.LastItemTime,
                EntriesLast24Hours = dbStats.ItemsLast24Hours,
                State = "Disabled",
                IsEnabled = false,
                HasDatabaseConfig = hasDatabaseConfig,
                HasSecrets = hasSecrets,
                IsHealthy = false,
                StateReason = healthState?.LastErrorReason,
                LastSyncAttempt = healthState?.LastSyncAttempt,
                LastSuccessfulSync = healthState?.LastSuccessfulSync,
                LastErrorAt = healthState?.LastErrorAt,
                TotalItemsBreakdown = totalBreakdown.Count > 0 ? totalBreakdown : null,
                ItemsLast24HoursBreakdown = last24HBreakdown.Count > 0 ? last24HBreakdown : null,
            };
        }

        // Derive state from actual health and sync history, not just enabled flag
        var isEnabled = enabledConfig == true;
        // Consider a connector as having synced if it has a recorded successful sync
        // OR if it has data in the database (legacy connectors that synced before health tracking)
        var hasEverSynced = healthState?.LastSuccessfulSync != null || dbStats.TotalItems > 0;
        // A stall is recorded unhealthy with its error time equal to the sync that found it, so only
        // an error after the last successful sync is a failed sync.
        var lastSyncFailed = healthState is { IsHealthy: false, LastErrorAt: { } errorAt }
            && (healthState.LastSuccessfulSync is not { } synced || errorAt > synced);
        var isStalled = dbConfig != null
            && ConnectorDataStall.IsStalled(
                ConnectorMetadataService.GetRegistrationByConnectorId(connector.Id),
                dbStats.LastEntryTime,
                dbConfig.LastModified,
                timeProvider.GetUtcNow().UtcDateTime);

        string state;
        bool healthy;

        if (!isEnabled)
        {
            state = "Not Configured";
            healthy = false;
        }
        else if (lastSyncFailed)
        {
            state = "Error";
            healthy = false;
        }
        else if (!hasEverSynced)
        {
            // Enabled but never successfully synced — waiting for first sync
            state = "Configured";
            healthy = false;
        }
        else if (isStalled)
        {
            state = "Stalled";
            healthy = false;
        }
        else
        {
            state = "Running";
            healthy = true;
        }

        var liveStatus = new ConnectorStatusDto
        {
            Id = connector.Id,
            Name = connector.Id,
            Status = state,
            IsEnabled = isEnabled,
            HasDatabaseConfig = hasDatabaseConfig,
            HasSecrets = hasSecrets,
            IsHealthy = healthy,
            State = state,
            StateReason = healthState?.LastErrorReason,
            WriteBackPause = writeBackPauses.Get(connector.Id, tenantAccessor.TenantId),
            LastSyncAttempt = healthState?.LastSyncAttempt,
            LastSuccessfulSync = healthState?.LastSuccessfulSync,
            LastErrorAt = healthState?.LastErrorAt,
            // ALWAYS use database stats for entry counts - sidecar stats may be stale/cached
            // DB is the single source of truth for how much data exists
            TotalEntries = dbStats.TotalItems,
            LastEntryTime = dbStats.LastItemTime,
            EntriesLast24Hours = dbStats.ItemsLast24Hours,
            TotalItemsBreakdown = totalBreakdown.Count > 0 ? totalBreakdown : null,
            ItemsLast24HoursBreakdown = last24HBreakdown.Count > 0 ? last24HBreakdown : null,
        };

        return liveStatus;
    }
}
