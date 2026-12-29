using Nocturne.API.Services.Realtime;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Health;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;

namespace Nocturne.API.Services.Health;

/// <summary>
/// <see cref="IStepCountService"/> over <see cref="IObservedHealthSeriesRepository{T}"/>, broadcasting
/// each committed write.
/// </summary>
internal class StepCountService(
    IObservedHealthSeriesRepository<StepCount> repository,
    IDocumentProcessingService documentProcessingService,
    ISignalRBroadcastService signalRBroadcastService,
    IHealthSourceRule sources,
    IUpstreamDeletion<Activity>? upstreamDeletion = null,
    ServedDocuments? served = null
) : IStepCountService
{
    private readonly HealthSeriesWriter<StepCount> _series =
        new(repository, documentProcessingService, signalRBroadcastService, "stepcount", upstreamDeletion, served);

    public async Task<IEnumerable<StepCount>> GetStepCountsAsync(
        int count = 10,
        int skip = 0,
        DateTime? from = null,
        DateTime? to = null,
        CancellationToken cancellationToken = default
    ) => await repository.GetNewestFirstAsync(
        count, skip, from, to, await sources.HiddenAsync(HealthMetric.Steps, from, to, cancellationToken), cancellationToken);

    public async Task<IEnumerable<StepCount>> GetStoredStepCountsAsync(
        int count,
        int skip,
        DateTime? from,
        DateTime? to,
        CancellationToken cancellationToken = default
    ) => await repository.GetNewestFirstAsync(count, skip, from, to, HiddenSourceSpans.None, cancellationToken);

    public async Task<int> CountStepCountsAsync(
        DateTime? from, DateTime? to, bool everySource, CancellationToken cancellationToken = default) =>
        await repository.CountInWindowAsync(
            from, to,
            everySource ? HiddenSourceSpans.None : await sources.HiddenAsync(HealthMetric.Steps, from, to, cancellationToken),
            cancellationToken);

    public async Task<IEnumerable<StepCount>> GetStoredStepCountsByDateRangeAsync(
        DateTime from,
        DateTime to,
        int count,
        int skip,
        CancellationToken cancellationToken = default
    ) => await repository.GetByDateRangeAsync(from, to, count, skip, HiddenSourceSpans.None, cancellationToken);

    public async Task<IEnumerable<StepCount>> GetStepCountsByDateRangeAsync(
        DateTime from,
        DateTime to,
        int? count = null,
        int skip = 0,
        CancellationToken cancellationToken = default
    ) => await repository.GetByDateRangeAsync(
        from, to, count, skip, await sources.HiddenAsync(HealthMetric.Steps, from, to, cancellationToken), cancellationToken);

    public Task<DateTime?> GetLatestTimestampAsync(
        string source,
        DateTime notAfter,
        CancellationToken cancellationToken = default
    ) => repository.GetLatestTimestampAsync(source, notAfter, cancellationToken);

    public Task<StepCount?> GetStepCountByIdAsync(
        string id,
        CancellationToken cancellationToken = default
    ) => repository.GetByIdAsync(id, cancellationToken);

    public Task<IEnumerable<StepCount>> CreateStepCountsAsync(
        IEnumerable<StepCount> stepCounts,
        WriteOrigin origin,
        CancellationToken cancellationToken = default
    ) => _series.CreateAsync(stepCounts, origin, cancellationToken);

    public Task<StepCount?> UpdateStepCountAsync(
        string id,
        StepCount stepCount,
        CancellationToken cancellationToken = default
    ) => _series.UpdateAsync(id, stepCount, cancellationToken);

    public Task<bool> DeleteStepCountAsync(
        string id,
        CancellationToken cancellationToken = default
    ) => _series.DeleteAsync(id, cancellationToken);

    public Task<int> WithdrawAsync(
        string source, IReadOnlyCollection<string> ids, CancellationToken cancellationToken = default
    ) => repository.RetireAsync(source, [.. ids.Select(Guid.Parse)], deletedAt: null, cancellationToken);
}
