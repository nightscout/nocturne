using System.Globalization;
using System.Text.Json;
using Nocturne.API.Models;
using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.Services;

namespace Nocturne.API.Services.Connectors;

/// <summary>
/// Re-imports the data of the scope's tenant from every connector that reads the time zone history, after a change
/// to it. A re-import outlives the request that starts it, and the tenant has one at a time.
/// </summary>
public interface ITimezoneRecorrectionService
{
    /// <summary>The connectors a re-import covers, each with where it starts.</summary>
    Task<IReadOnlyList<ConnectorTimelineReader>> ListConnectorsAsync(CancellationToken ct);

    /// <summary>Stores a re-import of each of those connectors and requests its run, unless one is live.</summary>
    /// <param name="from">The UTC lower bound for every connector. When null, each starts from its own.</param>
    /// <param name="ct">Cancels the start, not the re-import.</param>
    /// <returns>The re-import that is live now.</returns>
    Task<Recorrection> StartAsync(DateTime? from, CancellationToken ct);

    /// <summary>The live re-import, or else the last one.</summary>
    Task<Recorrection> GetLatestAsync(CancellationToken ct);

    /// <summary>
    /// Runs the live re-import from where it stopped, until it ends, only connectors that another sync holds are
    /// left, or the host begins to stop. For <see cref="TimezoneRecorrectionJob"/>.
    /// </summary>
    /// <returns>When the next run is due, or null when no re-import is live.</returns>
    Task<DateTimeOffset?> RunAsync(CancellationToken ct);
}

/// <inheritdoc cref="ITimezoneRecorrectionService"/>
/// <remarks>The record and its run are those of a cursor reset (<see cref="ConnectorResetRun"/>).</remarks>
public class TimezoneRecorrectionService(
    IConnectorConfigurationService configuration,
    IConnectorSyncService sync,
    IConnectorResetJobRepository records,
    ITenantAccessor tenant,
    IHostApplicationLifetime host,
    TimeProvider time,
    ILogger<TimezoneRecorrectionService> logger) : ITimezoneRecorrectionService
{
    /// <summary>The job-ledger job that runs a tenant's live re-import.</summary>
    internal const string RunJobName = "timezone-recorrection";

    private DateTime UtcNow => time.GetUtcNow().UtcDateTime;

    private TenantContext Tenant =>
        tenant.Context ?? throw new InvalidOperationException("A re-import must run in a scope opened on its tenant.");

    /// <inheritdoc />
    public async Task<IReadOnlyList<ConnectorTimelineReader>> ListConnectorsAsync(CancellationToken ct) =>
        [.. (await configuration.GetTimelineReadersAsync(UtcNow, ct)).Where(reader => sync.CanSync(reader.ConnectorId))];

    /// <inheritdoc />
    public async Task<Recorrection> StartAsync(DateTime? from, CancellationToken ct)
    {
        var starts = (await ListConnectorsAsync(ct))
            .ToDictionary(reader => reader.ConnectorId, reader => from ?? reader.RecorrectFrom);
        var pending = starts.Keys.Select(id => new ConnectorResetConnectorProgress { ConnectorName = id }).ToList();

        return StatusOf(await records.StartRecorrectionAsync(
            new ConnectorResetJobRecord(
                Guid.CreateVersion7(),
                Tenant.TenantId,
                Tenant.Slug,
                nameof(ConnectorResetJobState.Pending),
                UtcNow,
                StartedAt: null,
                CompletedAt: null,
                ErrorMessage: null,
                TotalConnectors: pending.Count,
                CompletedConnectors: 0,
                ConnectorsJson: JsonSerializer.Serialize(pending),
                RecorrectionJson: JsonSerializer.Serialize(starts)),
            RunJobName,
            ct));
    }

    /// <inheritdoc />
    public async Task<Recorrection> GetLatestAsync(CancellationToken ct) =>
        await records.LatestRecorrectionAsync(Tenant.TenantId, ct) is { } record
            ? StatusOf(record)
            : new Recorrection(false, null, []);

    /// <inheritdoc />
    public async Task<DateTimeOffset?> RunAsync(CancellationToken ct)
    {
        if (host.ApplicationStopping.IsCancellationRequested)
            return time.GetUtcNow() + ConnectorResetRun.RetryDelay;

        if (await records.LatestRecorrectionAsync(Tenant.TenantId, ct) is not { } record || !ConnectorResetRun.IsLive(record))
            return null;

        // Read inside the run, which ends a re-import whose starts it cannot read.
        var starts = new Lazy<Dictionary<string, DateTime>>(() =>
            JsonSerializer.Deserialize<Dictionary<string, DateTime>>(record.RecorrectionJson!)
            ?? throw new JsonException("The stored starts of the re-import are empty."));
        return await new ConnectorResetRun(record, records, time, logger, host.ApplicationStopping).ExecuteAsync(
            (connector, token) =>
            {
                var from = starts.Value[connector];
                logger.LogInformation(
                    "Timezone re-correction: re-syncing {ConnectorId} from {From} to now",
                    connector, from.ToString("o", CultureInfo.InvariantCulture));
                return sync.TriggerSyncAsync(connector, SyncRequest.Recorrection(from, UtcNow), token);
            },
            ct);
    }

    private static Recorrection StatusOf(ConnectorResetJobRecord record)
    {
        var live = ConnectorResetRun.IsLive(record);
        return new Recorrection(
            live,
            record.CreatedAt,
            [.. ConnectorResetRun.ConnectorsOf(record).Select(connector => new RecorrectOutcome(
                connector.ConnectorName,
                OutcomeOf(connector, live),
                connector.Result?.UnreadBefore,
                connector.Result?.ItemsUnreadable ?? 0,
                connector.Result is { } result ? result.DosesUnreadable - result.DosesRedated : 0))]);
    }

    private static RecorrectOutcomeKind OutcomeOf(ConnectorResetConnectorProgress connector, bool live) =>
        connector switch
        {
            { State: ConnectorResetConnectorState.Succeeded } => RecorrectOutcomeKind.Resynced,
            { Reason: ConnectorSyncReason.NotSetUp } => RecorrectOutcomeKind.NotSetUp,
            { Reason: ConnectorSyncReason.ReimportCutShort } => RecorrectOutcomeKind.CutShort,
            { State: ConnectorResetConnectorState.Pending } when live => RecorrectOutcomeKind.Waiting,
            { State: ConnectorResetConnectorState.Running } when live => RecorrectOutcomeKind.Running,
            _ => RecorrectOutcomeKind.Failed,
        };
}
