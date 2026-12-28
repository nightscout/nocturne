using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models.Health;
using Nocturne.Core.Models;

namespace Nocturne.Core.Contracts.Health;

public interface IGoogleHealthService
{
    Task<GoogleHealthStatus> StatusAsync(CancellationToken ct);
    Task SaveAsync(GoogleHealthOptions options, Guid subject, CancellationToken ct);
    /// <summary>
    /// Starts the Google Health authorization. <paramref name="tenantSlug"/>, the tenant subdomain the
    /// browser started on, is carried through the OAuth state so the apex callback can return there; null
    /// when it started on the apex.
    /// </summary>
    Task<GoogleHealthAuthorize> StartAsync(Guid subject, string? tenantSlug, CancellationToken ct);
    Task CompleteAsync(GoogleHealthCallback callback, Guid subject, CancellationToken ct);
    Task DisconnectAsync(Guid subject, CancellationToken ct);
    Task ResumeDisconnectAsync(Guid subject, Guid requestId);
    Task PurgeAsync(Guid subject, CancellationToken ct);
    Task<GoogleHealthStatus> PreviewAsync(Guid subject, CancellationToken ct);
    Task QueueSyncAsync(CancellationToken ct);
}

public interface IGoogleHealthSyncCoordinator
{
    Task<IGoogleHealthReadLease> WatchReadsAsync(Guid tenantId, CancellationToken ct);
    Task<IAsyncDisposable?> AcquireAsync(Guid tenantId, CancellationToken ct, TimeSpan? timeout = null);
    Task ReportAsync(
        Guid tenantId,
        GoogleHealthSyncPhase phase,
        string? dataType = null,
        int? completedDataTypes = null,
        int? totalDataTypes = null,
        int? pagesRead = null);
    Task CompleteScheduledAsync(Guid tenantId);
}

public interface IGoogleHealthReadLease : IAsyncDisposable
{
    CancellationToken Token { get; }
}

public interface IGoogleHealthReadingWriter
{
    Task<Guid> BeginReconciliationAsync(
        IReadOnlyCollection<string> activeTypes,
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken ct);
    Task StageReconciliationIdsAsync(
        Guid runId,
        string dataType,
        IReadOnlyCollection<string> identifiers,
        CancellationToken ct);
    Task CompleteReconciliationAsync(Guid runId, CancellationToken ct);
    Task AbandonReconciliationAsync(Guid runId, CancellationToken ct);
    Task WriteAsync(
        IReadOnlyCollection<GoogleHealthReading> readings,
        IReadOnlyCollection<SleepSession> sleepSessions,
        int batchSize,
        WriteOrigin origin,
        CancellationToken ct);
    /// <summary>
    /// Stores one page of nutrition logs: as food entries offered as matches to recorded carbs, or with
    /// <paramref name="asCarbs"/> as carb intakes, one per log, that count toward carbs on board. Only with
    /// <paramref name="toLoops"/> do loops read the carbs of a log imported as it was eaten.
    /// </summary>
    Task WriteNutritionAsync(
        IReadOnlyCollection<GoogleHealthNutritionLog> logs,
        bool asCarbs,
        bool toLoops,
        WriteOrigin origin,
        CancellationToken ct);
    /// <summary>
    /// Puts the stored nutrition into the form <paramref name="asCarbs"/> names. Leaving carbs deletes
    /// the carb intakes the connector wrote and returns their foods to unmatched entries.
    /// </summary>
    Task SwitchNutritionFormAsync(bool asCarbs, CancellationToken ct);
    /// <summary>
    /// Takes every carb intake the connector wrote out of what loops read: each served one is deleted, which a
    /// loop that read it takes as a removal, and a held copy goes on counting in Nocturne.
    /// </summary>
    Task HoldServedNutritionAsync(CancellationToken ct);
    /// <summary>
    /// Brings the carb intakes the connector wrote into the saved form: without <paramref name="asCarbs"/> none
    /// is left, and without <paramref name="toLoops"/> none is left that loops read. Run after each write that
    /// may have used a form read before a save changed it, in this process or another. Does nothing when they
    /// already agree.
    /// </summary>
    Task EnforceNutritionFormAsync(bool asCarbs, bool toLoops, CancellationToken ct);
    /// <summary>
    /// Erases the tenant's Google Health food entries for a person's delete of the connector's data,
    /// leaving a block per entry unless <paramref name="allowReimport"/>. Returns the number erased.
    /// </summary>
    Task<int> DeleteNutritionAsync(bool allowReimport, CancellationToken ct);
    /// <summary>Counts the tenant's Google Health food entries; null when there are none.</summary>
    Task<ConnectorFoodEntryStats?> DescribeNutritionAsync(DateTime? since, DateTime last24Hours, CancellationToken ct);
    /// <summary>
    /// Erases every Google Health record of the tenant, user tombstones included, for a disconnect: the
    /// account is gone, so nothing is kept to block or allow a re-import. A user-requested data delete
    /// goes through the connector purge and <see cref="DeleteSleepAsync"/> instead.
    /// </summary>
    Task PurgeAsync(CancellationToken ct);
    /// <summary>
    /// Soft-deletes the tenant's Google Health sleep sessions for <paramref name="auditContext"/>, so a
    /// sync cannot re-create them, or with <paramref name="allowReimport"/> so it can. Returns the
    /// number deleted.
    /// </summary>
    Task<int> DeleteSleepAsync(bool allowReimport, IAuditContext auditContext, CancellationToken ct);
    /// <summary>
    /// Counts the tenant's Google Health sleep sessions starting from <paramref name="since"/> on, or
    /// all of them when it is null. Returns null when there are none.
    /// </summary>
    Task<SleepSessionStats?> DescribeSleepAsync(DateTime? since, DateTime last24Hours, CancellationToken ct);
}
