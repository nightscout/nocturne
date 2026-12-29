using Nocturne.API.Services.Realtime;
using Nocturne.Core.Contracts.Health;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;

namespace Nocturne.API.Services.Health;

/// <summary>
/// <see cref="IFluidIntakeService"/> over <see cref="IObservedHealthSeriesRepository{T}"/>, broadcasting
/// each committed write.
/// </summary>
internal class FluidIntakeService(
    IObservedHealthSeriesRepository<FluidIntake> repository,
    IDocumentProcessingService documentProcessingService,
    ISignalRBroadcastService signalRBroadcastService,
    ServedDocuments? served = null
) : IFluidIntakeService
{
    private readonly HealthSeriesWriter<FluidIntake> _series =
        new(repository, documentProcessingService, signalRBroadcastService, "fluidintake", served: served);

    public async Task<IEnumerable<FluidIntake>> GetFluidIntakesAsync(
        int count = 10,
        int skip = 0,
        DateTime? from = null,
        DateTime? to = null,
        CancellationToken cancellationToken = default
    ) => await repository.GetNewestFirstAsync(count, skip, from, to, HiddenSourceSpans.None, cancellationToken);

    public async Task<IEnumerable<FluidIntake>> GetFluidIntakesByDateRangeAsync(
        DateTime from,
        DateTime to,
        int? count = null,
        int skip = 0,
        CancellationToken cancellationToken = default
    ) => await repository.GetByDateRangeAsync(from, to, count, skip, HiddenSourceSpans.None, cancellationToken);

    public Task<FluidIntake?> GetFluidIntakeByIdAsync(string id, CancellationToken cancellationToken = default) =>
        repository.GetByIdAsync(id, cancellationToken);

    public Task<IEnumerable<FluidIntake>> CreateFluidIntakesAsync(
        IEnumerable<FluidIntake> intakes,
        WriteOrigin origin,
        CancellationToken cancellationToken = default
    ) => _series.CreateAsync(intakes, origin, cancellationToken);

    public Task<FluidIntake?> UpdateFluidIntakeAsync(
        string id,
        FluidIntake intake,
        CancellationToken cancellationToken = default
    ) => _series.UpdateAsync(id, intake, cancellationToken);

    public Task<bool> DeleteFluidIntakeAsync(string id, CancellationToken cancellationToken = default) =>
        _series.DeleteAsync(id, cancellationToken);
}
