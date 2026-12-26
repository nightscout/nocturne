using Nocturne.API.Services.Audit;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;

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
            beforeWrite: MarksEveryEdit<T>() ? null : LeaveEditedAsync, origin: WriteOrigin.Live);

        // After the rows are read, so an edit saved since is not written over.
        async Task LeaveEditedAsync(List<T> rows, CancellationToken ct)
        {
            var edited = await EditedAsync<T>([.. rows.Select(r => r.LegacyId!)], source, ct);
            rows.RemoveAll(row => edited.Contains(row.LegacyId!));
        }
    }

    public async Task<IReadOnlySet<string>> GetLeftWholeAsync<T>(
        IReadOnlyCollection<string> legacyIds, string source, CancellationToken cancellationToken = default)
        where T : class, IV4Record =>
        MarksEveryEdit<T>() ? new HashSet<string>() : await EditedAsync<T>(legacyIds, source, cancellationToken);

    private static bool MarksEveryEdit<T>() =>
        typeof(IPersonEditable).IsAssignableFrom(typeof(T)) && !typeof(IPartlyMarkedEdits).IsAssignableFrom(typeof(T));

    private async Task<HashSet<string>> EditedAsync<T>(IReadOnlyCollection<string> legacyIds, string source, CancellationToken ct)
        where T : class, IV4Record
    {
        var times = (await RepositoryOf<T>().GetByLegacyIdsAsync(legacyIds, ct)).Select(r => r.Timestamp).ToList();
        if (times.Count == 0)
            return [];

        var changed = await GetChangedByPersonAsync<T>(source, times.Min(), times.Max(), ct);
        return [.. legacyIds.Where(changed.ContainsKey)];
    }

    public async Task<int> DeleteAsync<T>(
        string source, IReadOnlyCollection<string> legacyIds, CancellationToken cancellationToken = default)
        where T : class, IV4Record
    {
        using (PushSystemAudit())
            return await RepositoryOf<T>().DeleteUneditedFromSourceAsync(
                source, legacyIds, await auditHorizon.CompleteSinceAsync(cancellationToken), WriteOrigin.Live, cancellationToken);
    }

    private ILegacyKeyedRepository<T> RepositoryOf<T>() where T : class, IV4Record =>
        _repositories.OfType<ILegacyKeyedRepository<T>>().SingleOrDefault()
        ?? throw new NotSupportedException($"No connector follows the deletes of {typeof(T).Name}.");
}
