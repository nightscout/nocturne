using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.Infrastructure.Data.Repositories.Health;

/// <summary>
/// <see cref="IHealthRecordTransactions"/> over one <see cref="DbUnitOfWork"/> per call, whose
/// repositories run on the unit's context, announcing what they recorded on it
/// (<see cref="DbUnitOfWork.AnnounceAsync"/>) once it has committed.
/// </summary>
public sealed class HealthRecordTransactions(
    INocturneDbContextFactory contexts, TimeProvider time, IRecordChangePublisher? changes = null)
    : IHealthRecordTransactions
{
    /// <inheritdoc />
    public async Task CommitAsync(
        Func<HealthRecordRepositories, CancellationToken, Task> work, CancellationToken ct = default)
    {
        await using var unit = await DbUnitOfWork.OpenAsync(contexts, ct);
        var repositories = new HealthRecordRepositories(
            new HeartRateRepository(unit, time),
            new StepCountRepository(unit, time),
            new BodyWeightRepository(unit, time),
            new SleepSessionRepository(unit, time),
            new FluidIntakeRepository(unit, time));
        await unit.CommitAsync(token => work(repositories, token), ct);
        await unit.AnnounceAsync(changes);
    }
}
