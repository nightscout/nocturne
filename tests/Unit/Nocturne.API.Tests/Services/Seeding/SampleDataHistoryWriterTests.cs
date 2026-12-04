using Nocturne.API.Services.Seeding;
using Nocturne.Core.Contracts.DeviceStatuses;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Core.Contracts.Health;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Infrastructure.Data.Extensions;

namespace Nocturne.API.Tests.Services.Seeding;

[Trait("Category", "Unit")]
public class SampleDataHistoryWriterTests
{
    [Fact]
    public async Task Activity_is_created_by_arrays_in_chunks_holding_every_heart_rate_and_step_count()
    {
        var heartRates = Enumerable.Range(0, SampleDataHistoryWriter.ActivityChunkSize + 1)
            .Select(i => new HeartRate { Timestamp = DateTime.UnixEpoch.AddMinutes(i), Bpm = 60 }).ToList();
        var steps = Enumerable.Range(0, 3).Select(i => new StepCount { Timestamp = DateTime.UnixEpoch.AddMinutes(i), Metric = 100 }).ToList();
        var createdHeartRates = new List<(int Count, bool ByArrays)>();
        var createdSteps = new List<(int Count, bool ByArrays)>();
        var heartRateService = new Mock<IHeartRateService>();
        heartRateService
            .Setup(s => s.CreateHeartRatesAsync(It.IsAny<IEnumerable<HeartRate>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<HeartRate>, WriteOrigin, CancellationToken>((batch, _, _) => createdHeartRates.Add((batch.Count(), ArrayInsertScope.IsOpen)))
            .ReturnsAsync([]);
        var stepService = new Mock<IStepCountService>();
        stepService
            .Setup(s => s.CreateStepCountsAsync(It.IsAny<IEnumerable<StepCount>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<StepCount>, WriteOrigin, CancellationToken>((batch, _, _) => createdSteps.Add((batch.Count(), ArrayInsertScope.IsOpen)))
            .ReturnsAsync([]);
        var writer = new SampleDataHistoryWriter(
            Mock.Of<IEntryService>(), Mock.Of<IDeviceStatusService>(), Mock.Of<ITreatmentService>(),
            heartRateService.Object, stepService.Object);

        await writer.WriteActivityAsync(heartRates, steps, CancellationToken.None);

        createdHeartRates.Should().Equal((500, true), (1, true));
        createdSteps.Should().Equal((3, true));
        ArrayInsertScope.IsOpen.Should().BeFalse("the scope closes with the write");
    }
}
