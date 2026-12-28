using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Connectors;

namespace Nocturne.API.Services.Connectors;

/// <summary>
/// Starts, reports and cancels tenant-wide connector cursor resets. A reset outlives the HTTP request
/// that starts it: the caller gets a job id at once and polls <see cref="GetStatusAsync"/>.
/// </summary>
/// <remarks>
/// All endpoints that reach this service are platform-admin only, so jobs are looked up by id alone
/// without per-tenant scoping.
/// </remarks>
/// <seealso cref="IConnectorCursorResetService"/>
public interface IConnectorCursorResetJobService
{
    /// <summary>
    /// Stores a reset of every connector the target tenant has configured and requests its run. It
    /// waits behind any reset of the tenant that is still live.
    /// </summary>
    /// <param name="tenantId">The target tenant whose connectors should be re-pulled.</param>
    /// <param name="from">Optional lower bound; null re-pulls from the beginning (<see cref="SyncRequest.From"/>).</param>
    /// <param name="dataTypes">Optional data-type filter. When null/empty, every supported type is reset.</param>
    /// <param name="ct">Cancels the start, not the reset.</param>
    /// <returns>The created job, or null when the target tenant does not exist.</returns>
    Task<ConnectorResetJobInfo?> StartResetAsync(
        Guid tenantId,
        DateTime? from,
        List<SyncDataType>? dataTypes,
        CancellationToken ct);

    /// <summary>
    /// A job's progress as its record holds it. A live job that nothing can run any more is ended first.
    /// </summary>
    /// <exception cref="KeyNotFoundException">Thrown when no job with that id exists.</exception>
    Task<ConnectorResetJobStatus> GetStatusAsync(Guid jobId, CancellationToken ct = default);

    /// <summary>Ends a live job as cancelled, whether this process, another one or none is running it.</summary>
    /// <exception cref="KeyNotFoundException">Thrown when no job with that id exists.</exception>
    Task CancelAsync(Guid jobId, CancellationToken ct = default);

    /// <summary>
    /// Runs the tenant's oldest live reset from where it stopped, until it ends, only connectors that
    /// another sync holds are left, or the host begins to stop. A run asked for after that does nothing.
    /// For <see cref="ConnectorCursorResetJob"/>.
    /// </summary>
    /// <param name="services">A scope opened on <paramref name="tenant"/>.</param>
    /// <param name="tenant">The tenant whose reset runs.</param>
    /// <param name="ct">Stops the run and leaves the reset live for the next one.</param>
    /// <returns>When the tenant's next run is due, or null when it has no live reset left.</returns>
    Task<DateTimeOffset?> RunAsync(IServiceProvider services, TenantContext tenant, CancellationToken ct);
}

/// <inheritdoc cref="IConnectorCursorResetJobService"/>
public class ConnectorCursorResetJobService : IConnectorCursorResetJobService
{
    /// <summary>The job-ledger job that runs a tenant's live resets.</summary>
    internal const string RunJobName = "connector-cursor-reset";

    /// <summary>
    /// How old a live record without a request must be before it counts as an orphan while an older
    /// version may still serve beside this one: that version ran its resets in memory, and nothing in
    /// the record says whether it still does. If it does, its last write puts the true end back.
    /// </summary>
    internal static readonly TimeSpan OlderVersionRunLimit = TimeSpan.FromHours(6);

    private const string TenantMissingCode = "connector_reset_tenant_missing";

    private readonly TimeProvider _time;
    private readonly ILogger<ConnectorCursorResetJobService> _logger;
    private readonly IServiceProvider _serviceProvider;
    private readonly IConnectorResetJobRepository _records;
    private readonly CancellationToken _hostStopping;

    /// <summary>The resets this process is running, so a cancel made here stops one at once.</summary>
    private readonly ConcurrentDictionary<Guid, ConnectorResetRun> _running = new();

    /// <summary>Initializes a new instance of <see cref="ConnectorCursorResetJobService"/>.</summary>
    public ConnectorCursorResetJobService(
        TimeProvider timeProvider,
        ILogger<ConnectorCursorResetJobService> logger,
        IServiceProvider serviceProvider,
        IConnectorResetJobRepository records,
        IHostApplicationLifetime lifetime)
    {
        _time = timeProvider;
        _logger = logger;
        _serviceProvider = serviceProvider;
        _records = records ?? throw new ArgumentNullException(nameof(records));
        _hostStopping = lifetime.ApplicationStopping;
    }

    private DateTime UtcNow => _time.GetUtcNow().UtcDateTime;

    /// <inheritdoc />
    public async Task<ConnectorResetJobInfo?> StartResetAsync(
        Guid tenantId,
        DateTime? from,
        List<SyncDataType>? dataTypes,
        CancellationToken ct)
    {
        TenantConnectorNames? target;
        using (var scope = _serviceProvider.CreateScope())
        {
            var engine = scope.ServiceProvider.GetRequiredService<IConnectorCursorResetService>();
            target = await engine.ListConnectorNamesAsync(tenantId, ct);
        }

        if (target is null)
        {
            _logger.LogWarning("Cursor reset job requested for unknown tenant {TenantId}", tenantId);
            return null;
        }

        // Every connector is listed from the start, so the first poll shows the complete list.
        var pending = target.ConnectorNames
            .Select(name => new ConnectorResetConnectorProgress { ConnectorName = name })
            .ToList();
        var job = new ConnectorResetJobRecord(
            Guid.CreateVersion7(),
            target.TenantId,
            target.TenantSlug,
            nameof(ConnectorResetJobState.Pending),
            UtcNow,
            StartedAt: null,
            CompletedAt: null,
            ErrorMessage: null,
            TotalConnectors: pending.Count,
            CompletedConnectors: 0,
            ConnectorsJson: JsonSerializer.Serialize(pending),
            RequestJson: JsonSerializer.Serialize(new ConnectorResetRequest(from, dataTypes), ConnectorResetRequest.Json));
        await _records.StartAsync(job, RunJobName, ct);

        _logger.LogInformation(
            "Started connector cursor reset job {JobId} for tenant {TenantSlug} ({ConnectorCount} connectors)",
            job.Id, job.TenantSlug, job.TotalConnectors);

        return new ConnectorResetJobInfo
        {
            JobId = job.Id,
            TenantId = job.TenantId,
            TenantSlug = job.TenantSlug,
            CreatedAt = job.CreatedAt,
            State = ConnectorResetJobState.Pending,
            TotalConnectors = job.TotalConnectors,
        };
    }

    /// <inheritdoc />
    public async Task<ConnectorResetJobStatus> GetStatusAsync(Guid jobId, CancellationToken ct = default)
    {
        var record = await FindAsync(jobId, ct);
        if (await EndIfNothingCanRunAsync(record, ct))
            record = await FindAsync(jobId, ct);

        return StatusOf(record);
    }

    private async Task<ConnectorResetJobRecord> FindAsync(Guid jobId, CancellationToken ct) =>
        await _records.FindAsync(jobId, ct) is { RecorrectionJson: null } record
            ? record
            : throw new KeyNotFoundException($"Connector cursor reset job {jobId} not found");

    /// <summary>
    /// Ends a live record that no run will reach: an older version's orphan
    /// (<see cref="OlderVersionRunLimit"/>), or one whose tenant was deleted, which takes the ledger
    /// row with it.
    /// </summary>
    private async Task<bool> EndIfNothingCanRunAsync(ConnectorResetJobRecord record, CancellationToken ct)
    {
        if (!ConnectorResetRun.IsLive(record))
            return false;

        if (record.RequestJson is null)
        {
            return UtcNow - (record.StartedAt ?? record.CreatedAt) >= OlderVersionRunLimit
                && await _records.EndAsync(
                    record.Id, ConnectorResetJobState.Interrupted, ConnectorResetJobStates.InterruptedMessage, UtcNow, ct);
        }

        return await _serviceProvider.GetRequiredService<ITenantRepository>().GetAsync(record.TenantId, ct) is null
            && await _records.EndAsync(record.Id, ConnectorResetJobState.Failed, TenantMissingCode, UtcNow, ct);
    }

    /// <inheritdoc />
    public async Task CancelAsync(Guid jobId, CancellationToken ct = default)
    {
        await FindAsync(jobId, ct);

        // The record ends first: a run that starts in between finds it ended.
        var wasLive = await _records.EndAsync(jobId, ConnectorResetJobState.Cancelled, null, UtcNow, ct);
        if (_running.TryGetValue(jobId, out var run))
            await run.CancelAsync();

        if (wasLive)
            _logger.LogInformation("Cancelled connector cursor reset job {JobId}", jobId);
        else
            _logger.LogInformation("Cancel requested for connector cursor reset job {JobId} which is no longer running", jobId);
    }

    /// <inheritdoc />
    public async Task<DateTimeOffset?> RunAsync(IServiceProvider services, TenantContext tenant, CancellationToken ct)
    {
        if (_hostStopping.IsCancellationRequested)
            return _time.GetUtcNow() + ConnectorResetRun.RetryDelay;

        if (await _records.OldestLiveAsync(tenant.TenantId, ct) is not { } record)
            return null;

        var run = new ConnectorResetRun(record, _records, _time, _logger, _hostStopping);
        _running[record.Id] = run;
        try
        {
            var engine = services.GetRequiredService<IConnectorCursorResetService>();
            // Read inside the run, which ends a reset whose request it cannot read.
            var request = new Lazy<ConnectorResetRequest>(() =>
                JsonSerializer.Deserialize<ConnectorResetRequest>(record.RequestJson!, ConnectorResetRequest.Json)
                ?? throw new JsonException("The stored reset request is empty."));
            if (await run.ExecuteAsync(
                    (connector, token) => engine.ResetConnectorAsync(
                        connector, request.Value.From, request.Value.DataTypes, token),
                    ct) is { } retryAt)
                return retryAt;
        }
        finally
        {
            _running.TryRemove(KeyValuePair.Create(record.Id, run));
        }

        return await _records.OldestLiveAsync(tenant.TenantId, ct) is null ? null : _time.GetUtcNow();
    }

    private static ConnectorResetJobStatus StatusOf(ConnectorResetJobRecord record) => new()
    {
        JobId = record.Id,
        TenantId = record.TenantId,
        TenantSlug = record.TenantSlug,
        State = Enum.TryParse<ConnectorResetJobState>(record.State, out var state)
            ? state
            : ConnectorResetJobState.Interrupted,
        CreatedAt = record.CreatedAt,
        StartedAt = record.StartedAt,
        CompletedAt = record.CompletedAt,
        ErrorMessage = record.ErrorMessage,
        TotalConnectors = record.TotalConnectors,
        CompletedConnectors = record.CompletedConnectors,
        Connectors = ConnectorResetRun.ConnectorsOf(record),
    };
}

/// <summary>
/// What a reset was asked to do, as <see cref="ConnectorResetJobRecord.RequestJson"/> holds it.
/// </summary>
internal sealed record ConnectorResetRequest(DateTime? From, List<SyncDataType>? DataTypes)
{
    /// <summary>Types are stored by name: a live reset outlives the version that numbered them.</summary>
    internal static readonly JsonSerializerOptions Json = new() { Converters = { new JsonStringEnumConverter() } };
}

/// <summary>State of a single connector within a reset job.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ConnectorResetConnectorState
{
    /// <summary>Queued, not yet started.</summary>
    Pending,
    /// <summary>Currently re-pulling.</summary>
    Running,
    /// <summary>Re-pull completed successfully.</summary>
    Succeeded,
    /// <summary>Re-pull failed.</summary>
    Failed,
}

/// <summary>Progress for a single connector within a reset job.</summary>
public record ConnectorResetConnectorProgress
{
    /// <summary>The connector name (e.g. <c>nightscout</c>).</summary>
    public required string ConnectorName { get; init; }

    /// <summary>The connector's current state in this job.</summary>
    public ConnectorResetConnectorState State { get; init; }

    /// <summary>Why the connector failed, once it has completed and did.</summary>
    public ConnectorSyncReason? Reason { get; init; }

    /// <summary>The full sync result, once the connector has completed.</summary>
    public SyncResult? Result { get; init; }

    /// <summary>
    /// A hash of the time zone history as it was when a re-import of the connector started, or null when it was empty
    /// and for a reset.
    /// </summary>
    public string? HistoryHash { get; init; }
}

/// <summary>Summary returned when a reset job is created (202 Accepted).</summary>
public record ConnectorResetJobInfo
{
    /// <summary>The job id, used to poll status.</summary>
    public required Guid JobId { get; init; }

    /// <summary>The target tenant being reset.</summary>
    public required Guid TenantId { get; init; }

    /// <summary>The target tenant's slug, for display.</summary>
    public required string TenantSlug { get; init; }

    /// <summary>When the job was created.</summary>
    public required DateTime CreatedAt { get; init; }

    /// <summary>The job's current state.</summary>
    public ConnectorResetJobState State { get; init; }

    /// <summary>How many connectors the job will reset.</summary>
    public int TotalConnectors { get; init; }
}

/// <summary>A pollable snapshot of a reset job's progress.</summary>
public record ConnectorResetJobStatus
{
    /// <summary>The job id.</summary>
    public required Guid JobId { get; init; }

    /// <summary>The target tenant being reset.</summary>
    public required Guid TenantId { get; init; }

    /// <summary>The target tenant's slug, for display.</summary>
    public required string TenantSlug { get; init; }

    /// <summary>The job's current lifecycle state.</summary>
    public required ConnectorResetJobState State { get; init; }

    /// <summary>When the job was created.</summary>
    public DateTime CreatedAt { get; init; }

    /// <summary>When the background work started, or null if not yet started.</summary>
    public DateTime? StartedAt { get; init; }

    /// <summary>When the job reached a terminal state, or null if still running.</summary>
    public DateTime? CompletedAt { get; init; }

    /// <summary>An error message when the whole job failed (not a single connector).</summary>
    public string? ErrorMessage { get; init; }

    /// <summary>Total connectors the job will reset.</summary>
    public int TotalConnectors { get; init; }

    /// <summary>How many connectors have finished (succeeded or failed).</summary>
    public int CompletedConnectors { get; init; }

    /// <summary>Per-connector progress, in configured order.</summary>
    public IReadOnlyList<ConnectorResetConnectorProgress> Connectors { get; init; } = [];
}
