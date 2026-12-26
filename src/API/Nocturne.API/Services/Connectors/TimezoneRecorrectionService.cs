using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Nocturne.API.Models;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Timezones;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.Services;
using Nocturne.Core.Models.Timezones;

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
    ITimezoneTimelineService timeline,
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
        // Read before the record is stored, so a change made meanwhile counts as one made after the start.
        var history = HashOf(await timeline.GetTimelineAsync(ct));
        var starts = (await ListConnectorsAsync(ct))
            .ToDictionary(reader => reader.ConnectorId, reader => from ?? reader.RecorrectFrom);
        var pending = starts.Keys.Select(id => new ConnectorResetConnectorProgress { ConnectorName = id }).ToList();

        return await StatusOfAsync(await records.StartRecorrectionAsync(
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
                RecorrectionJson: JsonSerializer.Serialize(new RecorrectionPlan(starts, history))),
            RunJobName,
            ct), ct);
    }

    /// <inheritdoc />
    public async Task<Recorrection> GetLatestAsync(CancellationToken ct) =>
        await records.LatestRecorrectionAsync(Tenant.TenantId, ct) is { } record
            ? await StatusOfAsync(record, ct)
            : new Recorrection(false, null, []);

    /// <inheritdoc />
    public async Task<DateTimeOffset?> RunAsync(CancellationToken ct)
    {
        if (host.ApplicationStopping.IsCancellationRequested)
            return time.GetUtcNow() + ConnectorResetRun.RetryDelay;

        if (await records.LatestRecorrectionAsync(Tenant.TenantId, ct) is not { } record || !ConnectorResetRun.IsLive(record))
            return null;

        // Read inside the run, which ends a re-import whose plan it cannot read.
        var plan = new Lazy<RecorrectionPlan>(() => PlanOf(record));
        return await new ConnectorResetRun(record, records, time, logger, host.ApplicationStopping).ExecuteAsync(
            (connector, token) =>
            {
                var from = plan.Value.Starts[connector];
                logger.LogInformation(
                    "Timezone re-correction: re-syncing {ConnectorId} from {From} to now",
                    connector, from.ToString("o", CultureInfo.InvariantCulture));
                return sync.TriggerSyncAsync(connector, SyncRequest.Recorrection(from, UtcNow), token);
            },
            ct);
    }

    private static RecorrectionPlan PlanOf(ConnectorResetJobRecord record) =>
        JsonSerializer.Deserialize<RecorrectionPlan>(record.RecorrectionJson!)
        ?? throw new JsonException("The stored plan of the re-import is empty.");

    /// <summary>
    /// Whether <paramref name="history"/> is another than the one <paramref name="plan"/> started with. The origin
    /// that a sync adds to an empty history is no change.
    /// </summary>
    private static bool HasChanged(RecorrectionPlan plan, IReadOnlyList<TimezoneTimelineEntry> history) =>
        HashOf(history) != plan.HistoryHash
        && !(plan.HistoryHash is null && history is [{ EffectiveFrom.Ticks: 0 }]);

    /// <summary>A hash, because the table of the record is read across tenants and the history says where a person was.</summary>
    private static string? HashOf(IReadOnlyList<TimezoneTimelineEntry> history) =>
        history.Count == 0
            ? null
            : Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
                history.Select(entry => new { entry.Id, entry.EffectiveFrom.Ticks, entry.Timezone }))));

    private async Task<Recorrection> StatusOfAsync(ConnectorResetJobRecord record, CancellationToken ct)
    {
        var live = ConnectorResetRun.IsLive(record);
        return new Recorrection(
            live,
            record.CreatedAt,
            [.. ConnectorResetRun.ConnectorsOf(record).Select(connector => new RecorrectOutcome(
                connector.ConnectorName,
                ConnectorMetadataService.GetRegistrationByConnectorId(connector.ConnectorName)?.DisplayName ?? connector.ConnectorName,
                OutcomeOf(connector, live),
                connector.Result?.UnreadBefore,
                connector.Result?.ItemsUnreadable ?? 0,
                connector.Result is { } result ? result.DosesUnreadable - result.DosesRedated : 0))],
            HasChanged(PlanOf(record), await timeline.GetTimelineAsync(ct)));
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

/// <summary>What a re-import was started with, as <see cref="ConnectorResetJobRecord.RecorrectionJson"/> holds it.</summary>
/// <param name="Starts">Where the re-import of each connector starts, by its id.</param>
/// <param name="HistoryHash">A hash of the time zone history, or null when it was empty.</param>
internal sealed record RecorrectionPlan(Dictionary<string, DateTime> Starts, string? HistoryHash);
