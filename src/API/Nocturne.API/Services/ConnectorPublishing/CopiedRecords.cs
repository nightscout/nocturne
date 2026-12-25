using Nocturne.API.Services.Audit;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.DeviceStatuses;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Health;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Sleep;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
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
    ICopiedRowReader rowReader,
    IDecomposedDeviceStatusKeys statusKeys,
    IDevicePublisher devices,
    IStateSpanService stateSpans,
    ISleepService sleep,
    IHeartRateService heartRates,
    IStepCountService stepCounts,
    IFoodService foods,
    IActivityService activities,
    MutationAuditHorizon auditHorizon,
    IAuditContext auditContext,
    PublishSkipTally skips,
    ITenantAccessor tenantAccessor,
    IDocumentProcessingService processing,
    ILogger<CopiedRecords> logger)
    : ConnectorPublisherBase(auditContext, skips, tenantAccessor, processing, logger), ICopiedRecords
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

    public async Task<IReadOnlyCollection<string>> GetMovedByPersonAsync<T>(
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
            beforeWrite: typeof(IPersonEditable).IsAssignableFrom(typeof(T)) ? null : LeaveEditedAsync, origin: WriteOrigin.Live);

        // After the rows are read, so an edit saved since is not written over.
        async Task LeaveEditedAsync(List<T> rows, CancellationToken ct)
        {
            var stored = await RepositoryOf<T>().GetByLegacyIdsAsync(rows.Select(r => r.LegacyId!), ct);
            var times = stored.Select(r => r.Timestamp).ToList();
            if (times.Count == 0)
                return;

            var changed = await GetChangedByPersonAsync<T>(source, times.Min(), times.Max(), ct);
            rows.RemoveAll(row => changed.ContainsKey(row.LegacyId!));
        }
    }

    public async Task<int> DeleteAsync<T>(
        string source, IReadOnlyCollection<string> legacyIds, CancellationToken cancellationToken = default)
        where T : class, IV4Record
    {
        using (PushSystemAudit())
            return await RepositoryOf<T>().DeleteUneditedFromSourceAsync(
                source, legacyIds, await auditHorizon.CompleteSinceAsync(cancellationToken), WriteOrigin.Live, cancellationToken);
    }

    public async Task<IReadOnlyList<CopiedRow>> GetRowsAsync(
        CopiedRowKind kind, string source, DateTime from, DateTime to, CancellationToken cancellationToken = default) =>
        kind == CopiedRowKind.DeviceStatus
            ? [.. (await statusKeys.GetStoredFromSourceAsync(source, from, to, cancellationToken))
                .Select(status => new CopiedRow(Guid.Empty, status.Key, status.Value, EditedByPerson: false))]
            : await rowReader.GetAsync(
                kind, source, from, to, await auditHorizon.CompleteSinceAsync(cancellationToken), cancellationToken);

    public async Task<IReadOnlySet<string>> GetHeldRowsAsync(
        CopiedRowKind kind, string source, IReadOnlyCollection<string> keys, CancellationToken cancellationToken = default) =>
        kind == CopiedRowKind.DeviceStatus
            ? (await statusKeys.GetFingerprintsFromSourceAsync(source, keys, cancellationToken)).Keys.ToHashSet(StringComparer.Ordinal)
            : (await StoredAsync(kind, source, keys, cancellationToken)).Select(row => row.Key).ToHashSet(StringComparer.Ordinal);

    /// <remarks>Each row goes through the delete of its own service, so what hangs on it goes and clients are told as for a person's.</remarks>
    public async Task<int> DeleteRowsAsync(
        CopiedRowKind kind, string source, IReadOnlyCollection<string> keys, CancellationToken cancellationToken = default)
    {
        if (kind == CopiedRowKind.DeviceStatus)
            return await devices.DeleteDeviceStatusesAsync(source, keys.ToHashSet(StringComparer.Ordinal), cancellationToken);

        var (deleted, activityIds) = (0, new List<string>());
        using (PushSystemAudit())
        {
            foreach (var row in (await StoredAsync(kind, source, keys, cancellationToken)).Where(row => !row.EditedByPerson))
            {
                if (!await DeleteAsync(row))
                    continue;

                deleted++;
                if (IsActivity(kind, row))
                    activityIds.Add(row.Key);
            }
        }

        if (activityIds.Count > 0)
            await activities.AnnounceDeletedAsync(activityIds);
        return deleted;

        async Task<bool> DeleteAsync(CopiedRow row) => kind switch
        {
            CopiedRowKind.StateSpan =>
                (await stateSpans.DeleteStateSpanAsync(row.Id.ToString(), WriteOrigin.Live, cancellationToken)).Count > 0,
            CopiedRowKind.SleepSession => await sleep.DeleteSessionAsync(row.Id, cancellationToken),
            CopiedRowKind.HeartRate => await heartRates.DeleteHeartRateAsync(row.Key, cancellationToken),
            CopiedRowKind.StepCount => await stepCounts.DeleteStepCountAsync(row.Key, cancellationToken),
            CopiedRowKind.Food => await foods.DeleteFoodAsync(row.Key, cancellationToken),
            _ => throw new NotSupportedException($"No connector follows the deletes of {kind}."),
        };
    }

    /// <summary>Whether v1 clients hold the row as an activity.</summary>
    private static bool IsActivity(CopiedRowKind kind, CopiedRow row) =>
        kind is CopiedRowKind.SleepSession or CopiedRowKind.HeartRate or CopiedRowKind.StepCount
        || (row.Category is { } category && ActivityStateSpanMapper.ActivityCategories.Contains(category));

    private async Task<IReadOnlyList<CopiedRow>> StoredAsync(
        CopiedRowKind kind, string source, IReadOnlyCollection<string> keys, CancellationToken ct) =>
        await rowReader.GetByKeysAsync(kind, source, keys, await auditHorizon.CompleteSinceAsync(ct), ct);

    private ILegacyKeyedRepository<T> RepositoryOf<T>() where T : class, IV4Record =>
        _repositories.OfType<ILegacyKeyedRepository<T>>().SingleOrDefault()
        ?? throw new NotSupportedException($"No connector follows the deletes of {typeof(T).Name}.");
}
