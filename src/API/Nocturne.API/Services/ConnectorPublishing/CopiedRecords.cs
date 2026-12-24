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
/// <remarks>
/// The pump events of a mirror open no suspensions (<see cref="PumpSuspensionEvents.MirroredSource"/>), so none has to
/// follow a delete here. A source whose events do has to settle them
/// (<see cref="ITreatmentService.SettleDeletedPumpEventsAsync"/>).
/// </remarks>
internal sealed class CopiedRecords(
    LegacyTreatmentRepositories repositories,
    IBasalInjectionRepository basalInjections,
    ISensorGlucoseRepository sensorGlucose,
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

    public async Task<int> DeleteAsync<T>(
        string source, IReadOnlyCollection<string> legacyIds, CancellationToken cancellationToken = default)
        where T : class, IV4Record
    {
        using (SystemAuditScope.Push(auditContext))
            return await RepositoryOf<T>().DeleteUneditedFromSourceAsync(source, legacyIds, WriteOrigin.Live, cancellationToken);
    }

    private ILegacyKeyedRepository<T> RepositoryOf<T>() where T : class, IV4Record =>
        _repositories.OfType<ILegacyKeyedRepository<T>>().SingleOrDefault()
        ?? throw new NotSupportedException($"No connector follows the deletes of {typeof(T).Name}.");
}
