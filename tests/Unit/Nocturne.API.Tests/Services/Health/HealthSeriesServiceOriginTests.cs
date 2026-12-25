using Nocturne.API.Services.Health;
using Nocturne.API.Services.Realtime;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;

namespace Nocturne.API.Tests.Services.Health;

[Trait("Category", "Unit")]
public class HealthSeriesServiceOriginTests
{
    public enum Series
    {
        HeartRate,
        StepCount,
        BodyWeight,
    }

    private static Mock<IDocumentProcessingService> Processing<T>() where T : class, IProcessableDocument
    {
        var processing = new Mock<IDocumentProcessingService>();
        processing
            .Setup(p => p.ProcessDocuments(It.IsAny<IEnumerable<T>>()))
            .Returns((IEnumerable<T> documents) => documents);
        return processing;
    }

    private static Mock<TRepository> Repository<TRepository, T>() where TRepository : class, IHealthSeriesRepository<T> where T : class
    {
        var repository = new Mock<TRepository>();
        repository
            .Setup(r => r.UpsertAsync(It.IsAny<IReadOnlyCollection<T>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<T> records, CancellationToken _) => records.ToList());
        return repository;
    }

    private static Task<int> CreateOneAsync(Series series, WriteOrigin origin, ISignalRBroadcastService broadcast) =>
        series switch
        {
            Series.HeartRate => CreateHeartRateAsync(origin, broadcast),
            Series.StepCount => CreateStepCountAsync(origin, broadcast),
            _ => CreateBodyWeightAsync(origin, broadcast),
        };

    private static string CollectionOf(Series series) =>
        series switch
        {
            Series.HeartRate => "heartrate",
            Series.StepCount => "stepcount",
            _ => "bodyweight",
        };

    private static async Task<int> CreateHeartRateAsync(WriteOrigin origin, ISignalRBroadcastService broadcast)
    {
        var service = new HeartRateService(
            Repository<IHeartRateRepository, HeartRate>().Object, Processing<HeartRate>().Object, broadcast, new NoHiddenSources());
        var created = await service.CreateHeartRatesAsync(
            [new HeartRate { Mills = 1_000, Bpm = 60 }], origin, CancellationToken.None);
        return created.Count();
    }

    private static async Task<int> CreateStepCountAsync(WriteOrigin origin, ISignalRBroadcastService broadcast)
    {
        var service = new StepCountService(
            Repository<IObservedHealthSeriesRepository<StepCount>, StepCount>().Object,
            Processing<StepCount>().Object, broadcast, new NoHiddenSources());
        var created = await service.CreateStepCountsAsync(
            [new StepCount { Mills = 1_000, Metric = 10 }], origin, CancellationToken.None);
        return created.Count();
    }

    private static async Task<int> CreateBodyWeightAsync(WriteOrigin origin, ISignalRBroadcastService broadcast)
    {
        var service = new BodyWeightService(
            Repository<IHealthSeriesRepository<BodyWeight>, BodyWeight>().Object,
            Processing<BodyWeight>().Object, broadcast);
        var created = await service.CreateBodyWeightsAsync(
            [new BodyWeight { Mills = 1_000, WeightKg = 70m }], origin, CancellationToken.None);
        return created.Count();
    }

    [Theory]
    [InlineData(Series.HeartRate)]
    [InlineData(Series.StepCount)]
    [InlineData(Series.BodyWeight)]
    public async Task ABackfillCreate_IsStoredAndNotBroadcast(Series series)
    {
        var broadcast = new Mock<ISignalRBroadcastService>();

        var created = await CreateOneAsync(series, WriteOrigin.Backfill, broadcast.Object);

        created.Should().Be(1);
        broadcast.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(Series.HeartRate)]
    [InlineData(Series.StepCount)]
    [InlineData(Series.BodyWeight)]
    public async Task ALiveCreate_IsStoredAndBroadcast(Series series)
    {
        var broadcast = new Mock<ISignalRBroadcastService>();

        var created = await CreateOneAsync(series, WriteOrigin.Live, broadcast.Object);

        created.Should().Be(1);
        broadcast.Verify(b => b.BroadcastStorageCreateAsync(CollectionOf(series), It.IsAny<object>()), Times.Once);
    }
}
