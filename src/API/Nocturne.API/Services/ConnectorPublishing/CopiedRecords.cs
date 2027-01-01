using Nocturne.API.Services.Audit;
using Nocturne.API.Services.Foods;
using Nocturne.API.Services.Realtime;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.DeviceStatuses;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Health;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Mappers;

namespace Nocturne.API.Services.ConnectorPublishing;

/// <inheritdoc cref="ICopiedRecords"/>
/// <remarks>
/// The pump events of a mirror open no suspensions (<see cref="PumpSuspensionEvents.MirroredSource"/>), so none has to
/// follow a delete here. A source whose events do has to settle them
/// (<see cref="ITreatmentService.SettleDeletedPumpEventsAsync"/>).
/// </remarks>
internal sealed class CopiedRecords(
    IBolusRepository boluses,
    ICarbIntakeRepository carbIntakes,
    IBGCheckRepository bgChecks,
    IBolusCalculationRepository bolusCalculations,
    INoteRepository notes,
    IDeviceEventRepository deviceEvents,
    ITempBasalRepository tempBasals,
    IBasalInjectionRepository basalInjections,
    ISensorGlucoseRepository sensorGlucose,
    ITreatmentService treatments,
    WithdrawnReadings withdrawn,
    ICopiedRowRepository copiedRows,
    IDecomposedDeviceStatusKeys statusKeys,
    IDevicePublisher devices,
    IFoodService foods,
    IDataEventSink<Food> foodEvents,
    IActivityService activities,
    MutationAuditHorizon auditHorizon,
    IAuditContext auditContext,
    PublishSkipTally skips,
    ITenantAccessor tenantAccessor,
    IDocumentProcessingService processing,
    ILogger<CopiedRecords> logger,
    TreatmentTelling? telling = null,
    ServedDocuments? served = null,
    ServedFoodNames? foodNames = null)
    : ConnectorPublisherBase(auditContext, skips, tenantAccessor, processing, logger, telling: telling, treatments: treatments), ICopiedRecords
{
    private readonly object[] _repositories =
    [
        boluses, carbIntakes, bgChecks, bolusCalculations, notes, deviceEvents, tempBasals, basalInjections, sensorGlucose,
    ];

    public async Task<IReadOnlyList<CopiedRecord>> GetNewestAsync<T>(
        string source, DateTime? notAfter, int limit, CancellationToken cancellationToken = default)
        where T : class, IV4Record =>
        await RepositoryOf<T>().GetNewestCopiedAsync(
            source, notAfter, limit, await auditHorizon.CompleteSinceAsync(cancellationToken), cancellationToken);

    public async Task<IReadOnlyDictionary<string, DateTime>> GetChangedByPersonAsync<T>(
        string source, DateTime from, DateTime to, CancellationToken cancellationToken = default)
        where T : class, IV4Record =>
        await RepositoryOf<T>().GetChangedByPersonAsync(
            source, from, to, await auditHorizon.CompleteSinceAsync(cancellationToken), cancellationToken);

    public async Task<IReadOnlyDictionary<string, DateTime>> GetMovedByPersonAsync<T>(
        string source, DateTime storedSince, CancellationToken cancellationToken = default)
        where T : class, IV4Record =>
        await RepositoryOf<T>().GetMovedByPersonAsync(
            source, storedSince, await auditHorizon.CompleteSinceAsync(cancellationToken), cancellationToken);

    public Task<HeldLegacyIds> GetHeldAsync<T>(
        IReadOnlyCollection<string> legacyIds, CancellationToken cancellationToken = default)
        where T : class, IV4Record =>
        RepositoryOf<T>().GetHeldLegacyIdsAsync(legacyIds, cancellationToken);

    public async Task<bool> CorrectAsync<T>(
        IReadOnlyCollection<T> records, string source, CancellationToken cancellationToken = default)
        where T : class, IV4Record
    {
        if (records.Count == 0)
            return true;

        Purify(records);
        return await RedateAsync(
            records, RepositoryOf<T>(), source, CopiedValues.Take, cancellationToken,
            beforeWrite: LeaveUnmarkedEditsAsync, origin: WriteOrigin.Live);

        // After the rows are read, so an edit saved since is not written over.
        async Task LeaveUnmarkedEditsAsync(List<T> rows, CancellationToken ct)
        {
            var edited = await GetLeftWholeAsync<T>([.. rows.Select(r => r.LegacyId!)], source, ct);
            rows.RemoveAll(row => edited.Contains(row.LegacyId!));
        }
    }

    public async Task<IReadOnlySet<string>> GetLeftWholeAsync<T>(
        IReadOnlyCollection<string> legacyIds, string source, CancellationToken cancellationToken = default)
        where T : class, IV4Record =>
        await RepositoryOf<T>().GetUnmarkedEditsAsync(
            source, legacyIds, await auditHorizon.CompleteSinceAsync(cancellationToken), cancellationToken);

    public async Task<int> DeleteAsync<T>(
        string source, IReadOnlyCollection<string> legacyIds, CancellationToken cancellationToken = default)
        where T : class, IV4Record
    {
        using (PushSystemAudit())
        {
            var auditedSince = await auditHorizon.CompleteSinceAsync(cancellationToken);
            return await InPartsAsync(legacyIds, ids => typeof(T) == typeof(SensorGlucose)
                ? withdrawn.DeletingAsync(source, ids, () => DeleteStoredAsync(ids, auditedSince))
                : treatments.DeletingByConnectorAsync(() => DeleteStoredAsync(ids, auditedSince)));
        }

        Task<int> DeleteStoredAsync(IReadOnlySet<string> ids, DateTime? auditedSince) =>
            RepositoryOf<T>().DeleteUneditedFromSourceAsync(source, ids, auditedSince, WriteOrigin.Live, cancellationToken);
    }

    public async Task<IReadOnlyList<CopiedRow>> GetRowsAsync(
        CopiedRowKind kind, string source, DateTime from, DateTime to, CancellationToken cancellationToken = default) =>
        kind == CopiedRowKind.DeviceStatus
            ? [.. (await statusKeys.GetStoredFromSourceAsync(source, from, to, cancellationToken))
                .Select(status => new CopiedRow(Guid.Empty, status.Key, status.Value, EditedByPerson: false))]
            : await copiedRows.GetAsync(
                kind, source, from, to, await auditHorizon.CompleteSinceAsync(cancellationToken), cancellationToken);

    public async Task<IReadOnlyList<CopiedRow>> GetRowsChangedByPersonAsync(
        CopiedRowKind kind, string source, DateTime from, DateTime to, CancellationToken cancellationToken = default) =>
        kind == CopiedRowKind.DeviceStatus
            ? []
            : await copiedRows.GetChangedByPersonAsync(
                kind, source, from, to, await auditHorizon.CompleteSinceAsync(cancellationToken), cancellationToken);

    public async Task<IReadOnlySet<string>> GetHeldRowsAsync(
        CopiedRowKind kind, string source, IReadOnlyCollection<string> keys, CancellationToken cancellationToken = default) =>
        kind == CopiedRowKind.DeviceStatus
            ? (await statusKeys.GetFingerprintsFromSourceAsync(source, keys, cancellationToken)).Keys.ToHashSet(StringComparer.Ordinal)
            : (await copiedRows.GetByKeysAsync(
                kind, source, keys, await auditHorizon.CompleteSinceAsync(cancellationToken), cancellationToken)).Select(row => row.Key).ToHashSet(StringComparer.Ordinal);

    public async Task<int> DeleteRowsAsync(
        CopiedRowKind kind, string source, IReadOnlyCollection<string> keys, CancellationToken cancellationToken = default)
    {
        if (kind == CopiedRowKind.DeviceStatus)
            return await devices.DeleteDeviceStatusesAsync(source, keys.ToHashSet(StringComparer.Ordinal), cancellationToken);

        var named = new Dictionary<string, Food?>();
        if (kind == CopiedRowKind.Food)
            foreach (var key in keys)
                named[key] = await foods.GetFoodByIdAsync(key, cancellationToken);

        IReadOnlyList<CopiedRow> deleted;
        using (PushSystemAudit())
        {
            var auditedSince = await auditHorizon.CompleteSinceAsync(cancellationToken);
            Task<IReadOnlyList<CopiedRow>> DeleteStoredAsync() =>
                copiedRows.DeleteUneditedAsync(kind, source, keys, auditedSince, cancellationToken);
            deleted = kind == CopiedRowKind.Food && foodNames is not null
                ? await foodNames.AnnouncingFoodsAsync(DeleteStoredAsync, cancellationToken)
                : await treatments.DeletingByConnectorAsync(DeleteStoredAsync);
        }

        if (kind == CopiedRowKind.Food)
            served?.Note(deleted.Select(row => named.GetValueOrDefault(row.Key)?.Id ?? row.Key));
        foreach (var row in deleted)
            if (named.TryGetValue(row.Key, out var food))
                await foodEvents.OnDeletedAsync(food, CancellationToken.None);
        string[] activityIds = [.. deleted.Where(row => IsActivity(kind, row)).Select(row => row.Key)];
        if (activityIds.Length > 0)
            await activities.AnnounceDeletedAsync(activityIds);
        if (kind is CopiedRowKind.SleepSession or CopiedRowKind.HeartRate or CopiedRowKind.StepCount)
            await treatments.SendActivitiesDeletedByConnectorAsync([.. deleted.Select(row => new RowOfDelete(row.Id, row.Key))]);
        return deleted.Count;
    }

    /// <summary>Whether v1 clients hold the row as an activity.</summary>
    private static bool IsActivity(CopiedRowKind kind, CopiedRow row) =>
        kind is CopiedRowKind.SleepSession or CopiedRowKind.HeartRate or CopiedRowKind.StepCount
        || (row.Category is { } category && ActivityStateSpanMapper.ActivityCategories.Contains(category));

    private ILegacyKeyedRepository<T> RepositoryOf<T>() where T : class, IV4Record =>
        _repositories.OfType<ILegacyKeyedRepository<T>>().SingleOrDefault()
        ?? throw new NotSupportedException($"No connector follows the deletes of {typeof(T).Name}.");
}
