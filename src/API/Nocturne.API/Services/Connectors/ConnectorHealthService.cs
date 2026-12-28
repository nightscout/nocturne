using Nocturne.API.Models;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Services;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Configuration;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.Services;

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
    IConnectorUnreadRecords unreadRecords,
    ITenantAccessor tenantAccessor,
    ILogger<ConnectorHealthService> logger,
    TimeProvider timeProvider
) : IConnectorHealthService
{
    private record ConnectorDefinition(
        string Id, // Matches AvailableConnector.Id and health check name
        string ConfigKey,
        string DataSourceId,
        bool IsImport
    ); // Maps to DataSources constant (e.g., "glooko-connector")

    private static IReadOnlyList<ConnectorDefinition> GetConnectorDefinitions()
    {
        return ConnectorMetadataService
            .GetAll()
            .Select(connector => new ConnectorDefinition(
                connector.ConnectorName.ToLowerInvariant(),
                connector.ConnectorName,
                connector.DataSourceId,
                connector.IsImport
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

        // Historical data counts whether or not the connector is configured
        var statsBySource = await dataSourceService.GetDataSourceStatsAsync(
            [.. connectors.Select(c => c.DataSourceId)], cancellationToken);
        var withRecentRecords = await dataSourceService.ConnectorsWithRecordsSinceAsync(
            timeProvider.GetUtcNow().UtcDateTime.AddHours(-24), cancellationToken);

        var unreadNotes = await unreadRecords.GetNotesAsync(cancellationToken);

        var results = new List<ConnectorStatusDto>();
        foreach (var connector in connectors)
        {
            configStatusByName.TryGetValue(connector.Id, out var configStatus);
            var status = await GetConnectorStatusWithDbStatsAsync(
                connector, configStatus, statsBySource[connector.DataSourceId],
                withRecentRecords.Contains(connector.DataSourceId), cancellationToken);
            if (status is null)
                continue;

            status.Unread = unreadNotes.GetValueOrDefault(connector.Id);
            results.Add(status);
        }

        return results;
    }

    /// <returns>
    /// Null for a connector that was never set up and has no data, or whose data was imported from a file.
    /// </returns>
    private async Task<ConnectorStatusDto?> GetConnectorStatusWithDbStatsAsync(
        ConnectorDefinition connector,
        ConnectorStatusInfo? configStatus,
        DataSourceStats dbStats,
        bool hasRecentRecord,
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
                LastErrorRead = dbConfig.LastErrorRead,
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

        if (enabledConfig is null && (connector.IsImport || dbStats.TotalItems == 0))
            return null;

        // Use per-type breakdown dictionaries from database stats
        var totalBreakdown = dbStats.TypeBreakdown;
        var last24HBreakdown = dbStats.TypeBreakdownLast24Hours;

        // Derive the status from actual health and sync history, not just enabled flag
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

        ConnectionStatus status;
        if (!isEnabled)
            status = ConnectionStatus.Disabled;
        else if (lastSyncFailed)
            status = ConnectionStatus.Error;
        else if (hasEverSynced && isStalled)
            status = ConnectionStatus.Stopped;
        else if (!hasRecentRecord)
            status = ConnectionStatus.Quiet;
        else
            status = ConnectionStatus.Active;

        return new ConnectorStatusDto
        {
            Id = connector.Id,
            Name = connector.Id,
            Status = status,
            IsEnabled = isEnabled,
            HasDatabaseConfig = hasDatabaseConfig,
            HasSecrets = hasSecrets,
            StateReason = healthState?.LastErrorReason,
            StateRead = healthState?.LastErrorRead,
            SourceEnd = healthState?.LastErrorReason is not null || status == ConnectionStatus.Error
                ? ConnectorSourceEnds.Behind(connector.Id, healthState?.LastErrorReason, timeProvider.GetUtcNow())
                : null,
            WriteBackPause = isEnabled ? writeBackPauses.Get(connector.Id, tenantAccessor.TenantId) : null,
            LastSyncAttempt = healthState?.LastSyncAttempt,
            LastSuccessfulSync = healthState?.LastSuccessfulSync,
            LastErrorAt = healthState?.LastErrorAt,
            // ALWAYS use database stats for entry counts - sidecar stats may be stale/cached
            // DB is the single source of truth for how much data exists
            TotalEntries = dbStats.TotalItems,
            HasGlucoseOrTreatment = dbStats.HasGlucoseOrTreatment,
            LastEntryTime = dbStats.LastItemTime,
            EntriesLast24Hours = dbStats.ItemsLast24Hours,
            TotalItemsBreakdown = totalBreakdown.Count > 0 ? totalBreakdown : null,
            ItemsLast24HoursBreakdown = last24HBreakdown.Count > 0 ? last24HBreakdown : null,
        };
    }
}
