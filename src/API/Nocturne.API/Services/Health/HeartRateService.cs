using Nocturne.API.Services.Realtime;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Health;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;

namespace Nocturne.API.Services.Health;

/// <summary>
/// <see cref="IHeartRateService"/> over <see cref="IHeartRateRepository"/>, broadcasting each
/// committed write.
/// </summary>
internal class HeartRateService(
    IHeartRateRepository repository,
    IDocumentProcessingService documentProcessingService,
    ISignalRBroadcastService signalRBroadcastService,
    IHealthSourceRule sources,
    IUpstreamDeletion<Activity>? upstreamDeletion = null,
    ServedDocuments? served = null
) : IHeartRateService
{
    private readonly HealthSeriesWriter<HeartRate> _series =
        new(repository, documentProcessingService, signalRBroadcastService, "heartrate", upstreamDeletion, served);

    public async Task<IEnumerable<HeartRate>> GetHeartRatesAsync(
        int count = 10,
        int skip = 0,
        DateTime? from = null,
        DateTime? to = null,
        CancellationToken cancellationToken = default
    ) => await repository.GetNewestFirstAsync(
        count, skip, from, to, await sources.HiddenAsync(HealthMetric.HeartRate, from, to, cancellationToken), cancellationToken);

    public async Task<IEnumerable<HeartRate>> GetStoredHeartRatesAsync(
        int count,
        int skip,
        DateTime? from,
        DateTime? to,
        CancellationToken cancellationToken = default
    ) => await repository.GetNewestFirstAsync(count, skip, from, to, HiddenSourceSpans.None, cancellationToken);

    public async Task<int> CountHeartRatesAsync(
        DateTime? from, DateTime? to, bool everySource, CancellationToken cancellationToken = default) =>
        await repository.CountInWindowAsync(
            from, to,
            everySource ? HiddenSourceSpans.None : await sources.HiddenAsync(HealthMetric.HeartRate, from, to, cancellationToken),
            cancellationToken);

    public async Task<IEnumerable<HeartRate>> GetStoredHeartRatesByDateRangeAsync(
        DateTime from,
        DateTime to,
        int count,
        int skip,
        CancellationToken cancellationToken = default
    ) => await repository.GetByDateRangeAsync(from, to, count, skip, HiddenSourceSpans.None, cancellationToken);

    public async Task<IEnumerable<HeartRate>> GetHeartRatesByDateRangeAsync(
        DateTime from,
        DateTime to,
        int? count = null,
        int skip = 0,
        CancellationToken cancellationToken = default
    ) => await repository.GetByDateRangeAsync(
        from, to, count, skip, await sources.HiddenAsync(HealthMetric.HeartRate, from, to, cancellationToken), cancellationToken);

    public async Task<IEnumerable<HeartRate>> GetHeartRateMinuteAveragesByDateRangeAsync(
        DateTime from,
        DateTime to,
        CancellationToken cancellationToken = default
    ) => await repository.GetMinuteAveragesAsync(
        from, to, await sources.HiddenAsync(HealthMetric.HeartRate, from, to, cancellationToken), cancellationToken);

    public Task<DateTime?> GetLatestTimestampAsync(
        string source,
        DateTime notAfter,
        CancellationToken cancellationToken = default
    ) => repository.GetLatestTimestampAsync(source, notAfter, cancellationToken);

    public Task<HeartRate?> GetHeartRateByIdAsync(
        string id,
        CancellationToken cancellationToken = default
    ) => repository.GetByIdAsync(id, cancellationToken);

    public Task<IEnumerable<HeartRate>> CreateHeartRatesAsync(
        IEnumerable<HeartRate> heartRates,
        WriteOrigin origin,
        CancellationToken cancellationToken = default
    ) => _series.CreateAsync(heartRates, origin, cancellationToken);

    public Task<HeartRate?> UpdateHeartRateAsync(
        string id,
        HeartRate heartRate,
        CancellationToken cancellationToken = default
    ) => _series.UpdateAsync(id, heartRate, cancellationToken);

    public Task<bool> DeleteHeartRateAsync(
        string id,
        CancellationToken cancellationToken = default
    ) => _series.DeleteAsync(id, cancellationToken);

    public Task<int> WithdrawAsync(
        string source, IReadOnlyCollection<string> ids, CancellationToken cancellationToken = default
    ) => repository.RetireAsync(source, [.. ids.Select(Guid.Parse)], deletedAt: null, cancellationToken);
}
