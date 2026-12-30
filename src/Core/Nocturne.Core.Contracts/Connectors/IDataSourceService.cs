using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.Services;

namespace Nocturne.Core.Contracts.Connectors;

/// <summary>
/// Service for managing and querying data sources connected to Nocturne
/// </summary>
public interface IDataSourceService
{
    /// <summary>
    /// Get all data sources that have sent data to this Nocturne instance
    /// </summary>
    /// <returns>List of active data sources with their status</returns>
    Task<List<DataSourceInfo>> GetActiveDataSourcesAsync(
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Get detailed information about a specific data source
    /// </summary>
    /// <returns>Data source info if found</returns>
    Task<DataSourceInfo?> GetDataSourceInfoAsync(
        string deviceId,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Get available connectors that can be configured
    /// </summary>
    Task<List<AvailableConnector>> GetAvailableConnectorsAsync(
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// The connector's capabilities. Their history reach is the one the tenant's stored configuration
    /// answers when <paramref name="readsConfiguration"/> and the tenant has one, else the reach the
    /// connector declares.
    /// </summary>
    /// <param name="connectorId">The connector ID (e.g., "dexcom", "glooko")</param>
    /// <param name="readsConfiguration">Whether the caller may read the tenant's connector configuration.</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Connector capabilities if found</returns>
    Task<ConnectorCapabilities?> GetConnectorCapabilitiesAsync(
        string connectorId, bool readsConfiguration, CancellationToken cancellationToken = default);

    /// <summary>
    /// Get uploader apps that can push data to Nocturne
    /// </summary>
    /// <returns>List of uploader apps with setup instructions</returns>
    List<UploaderApp> GetUploaderApps();

    /// <summary>
    /// The active data sources, the available connectors, the uploader apps and the API endpoints,
    /// described with <paramref name="baseUrl"/>.
    /// </summary>
    Task<ServicesOverview> GetServicesOverviewAsync(
        string baseUrl,
        bool isAuthenticated,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Delete all data from a specific data source.
    /// This is a destructive operation that cannot be undone.
    /// </summary>
    /// <param name="dataSourceId">
    /// A connector's data source id, or the id or device string of a source that has stored data.
    /// </param>
    /// <param name="allowReimport">
    /// Leave the source free to send its records again, including those of earlier deletes. Otherwise
    /// a resync skips every deleted record.
    /// </param>
    /// <param name="cancellationToken">Stops the delete.</param>
    /// <returns>Result containing number of entries and treatments deleted</returns>
    Task<DataSourceDeleteResult> DeleteDataSourceDataAsync(
        string dataSourceId,
        bool allowReimport = false,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Deletes every record the credentials <paramref name="grantIds"/> inserted, whatever handle it
    /// carries, through the same steps as <see cref="DeleteDataSourceDataAsync"/>. The caller decides
    /// whether the reader may delete them (<see cref="IConnectionService.DeleteRecordsAsync"/>). With
    /// <paramref name="allowReimport"/> the credentials are free to send their records again, including
    /// those of earlier deletes.
    /// </summary>
    Task<DataSourceDeleteResult> DeleteWrittenDataAsync(
        IReadOnlyCollection<Guid> grantIds,
        bool allowReimport = false,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Delete all demo data (data from the demo-service source).
    /// This is safe to call as demo data can be easily regenerated.
    /// </summary>
    /// <returns>Result containing number of entries and treatments deleted</returns>
    Task<DataSourceDeleteResult> DeleteDemoDataAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Whether <see cref="DeleteDemoDataAsync"/> has something to delete (<see cref="IDemoDataPurge.HoldsDataAsync"/>).
    /// </summary>
    Task<bool> HoldsDemoDataAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Delete all data from a specific connector.
    /// This is a destructive operation that cannot be undone.
    /// </summary>
    /// <param name="connectorId">The connector ID (e.g., "dexcom", "glooko")</param>
    /// <param name="allowReimport">
    /// As for <see cref="DeleteDataSourceDataAsync"/>; a connector that was enabled is enabled again, so
    /// its next sync re-imports the history. Otherwise the connector is left disabled.
    /// </param>
    /// <param name="cancellationToken">Stops the delete.</param>
    Task<DataSourceDeleteResult> DeleteConnectorDataAsync(
        string connectorId,
        bool allowReimport = false,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Deletes a part of a connector's records and leaves the connector free to send them again, as
    /// <see cref="DeleteConnectorDataAsync"/> with re-import does for all of them. It refuses while a sync of the connector
    /// runs, which could store what it read before the delete.
    /// </summary>
    /// <param name="connectorId">The connector ID.</param>
    /// <param name="part">
    /// What goes. Food log entries go when <see cref="SourcePart.Kinds"/> has <see cref="ConnectorFoodEntry"/>.
    /// </param>
    /// <param name="clears">The state that goes with the records.</param>
    /// <param name="starting">Runs once no sync can start any more, before the first record goes.</param>
    /// <param name="releasing">
    /// Runs before the deleted records are released for re-import, also when the delete stops part-way. The release forgets
    /// what Nightscout holds of them.
    /// </param>
    /// <param name="deleted">Runs once the records are gone, before a sync can start.</param>
    /// <param name="cancellationToken">Stops the delete before it starts.</param>
    Task<DataSourceDeleteResult> DeleteConnectorPartAsync(
        string connectorId, SourcePart part, ConnectorStateSlots clears, Func<Task> starting, Func<Task> releasing,
        Func<Task> deleted,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Whether the connector holds any record, by reads an index serves: a row of its data source id,
    /// or a record its <c>IConnectorDataPurge</c> describes. A cheap test before
    /// <see cref="GetConnectorDataSummaryAsync"/>, which counts every record table.
    /// </summary>
    Task<bool> ConnectorHoldsDataAsync(string connectorId, CancellationToken cancellationToken = default);

    /// <summary>
    /// The connectors that hold a record of any type timed from <paramref name="since"/> on, by their data
    /// source id.
    /// </summary>
    Task<IReadOnlySet<string>> ConnectorsWithRecordsSinceAsync(
        DateTime since, CancellationToken cancellationToken = default);

    /// <summary>
    /// Get a summary of data counts for a specific connector (e.g., "dexcom", "glooko").
    /// </summary>
    Task<ConnectorDataSummary> GetConnectorDataSummaryAsync(
        string connectorId,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// The statistics of each data source over every type it stores
    /// (<see cref="ISourceOwnedDataReader.StatsBySourceAsync"/>), with the records its connector's
    /// <c>IConnectorDataPurge</c> describes.
    /// </summary>
    /// <returns>The statistics of every data source asked for, all zero for one with no rows.</returns>
    Task<IReadOnlyDictionary<string, DataSourceStats>> GetDataSourceStatsAsync(
        IReadOnlyCollection<string> dataSources,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Get the latest entry timestamp across all glucose tables (sensor glucose, meter glucose, calibrations)
    /// for a given data source, read as the source's connector resumes from it
    /// (<see cref="Nocturne.Core.Models.DeviceClockSkew.LatestCredible"/>).
    /// </summary>
    /// <returns>The latest timestamp, or null if none is at or before that bound.</returns>
    Task<DateTime?> GetLatestGlucoseTimestampBySourceAsync(
        string dataSource,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Get the oldest entry timestamp across all glucose tables (sensor glucose, meter glucose, calibrations)
    /// for a given data source.
    /// </summary>
    /// <returns>The oldest timestamp, or null if no records exist.</returns>
    Task<DateTime?> GetOldestGlucoseTimestampBySourceAsync(
        string dataSource,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Get the latest treatment timestamp across all V4 treatment tables for a given data source.
    /// </summary>
    Task<DateTime?> GetLatestTreatmentTimestampBySourceAsync(
        string dataSource,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Get the oldest treatment timestamp across all V4 treatment tables for a given data source.
    /// </summary>
    Task<DateTime?> GetOldestTreatmentTimestampBySourceAsync(
        string dataSource,
        CancellationToken cancellationToken = default
    );
}
