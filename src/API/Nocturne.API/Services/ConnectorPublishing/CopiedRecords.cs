using Nocturne.API.Services.Audit;
using Nocturne.API.Services.Treatments;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.ConnectorPublishing;

/// <inheritdoc cref="ICopiedRecords"/>
internal sealed class CopiedRecords(
    LegacyTreatmentRepositories repositories,
    IBasalInjectionRepository basalInjections,
    ISensorGlucoseRepository sensorGlucose,
    ITreatmentService treatments,
    IAuditContext auditContext) : ICopiedRecords
{
    private readonly object[] _repositories =
    [
        repositories.Boluses, repositories.CarbIntakes, repositories.BGChecks, repositories.BolusCalculations,
        repositories.Notes, repositories.DeviceEvents, basalInjections, sensorGlucose,
    ];

    public Task<IReadOnlyList<CopiedRecord>> GetNewestAsync<T>(
        string source, DateTime? notAfter, int limit, CancellationToken cancellationToken = default)
        where T : class, IV4Record =>
        RepositoryOf<T>().GetNewestCopiedAsync(source, notAfter, limit, cancellationToken);

    public Task<HeldLegacyIds> GetHeldAsync<T>(
        IReadOnlyCollection<string> legacyIds, CancellationToken cancellationToken = default)
        where T : class, IV4Record =>
        RepositoryOf<T>().GetHeldLegacyIdsAsync(legacyIds, cancellationToken);

    /// <inheritdoc />
    /// <remarks>
    /// The pump suspensions follow deleted pump events, as after a delete through the API
    /// (<see cref="ITreatmentService.SettleDeletedPumpEventsAsync"/>).
    /// </remarks>
    public async Task<int> DeleteAsync<T>(
        string source, IReadOnlyCollection<string> legacyIds, CancellationToken cancellationToken = default)
        where T : class, IV4Record
    {
        var repository = RepositoryOf<T>();
        using (SystemAuditScope.Push(auditContext))
        {
            Guid[] pumpEvents = typeof(T) == typeof(DeviceEvent)
                ? [.. (await repository.GetByLegacyIdsAsync(legacyIds, cancellationToken)).Where(e => e.DataSource == source).Select(e => e.Id)]
                : [];
            var deleted = await repository.DeleteUneditedFromSourceAsync(source, legacyIds, WriteOrigin.Live, cancellationToken);
            if (deleted > 0 && pumpEvents.Length > 0)
                await treatments.SettleDeletedPumpEventsAsync(pumpEvents);
            return deleted;
        }
    }

    private ILegacyKeyedRepository<T> RepositoryOf<T>() where T : class, IV4Record =>
        _repositories.OfType<ILegacyKeyedRepository<T>>().SingleOrDefault()
        ?? throw new NotSupportedException($"No connector follows the deletes of {typeof(T).Name}.");
}
