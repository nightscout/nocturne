using Nocturne.API.Services.Health;
using Nocturne.API.Services.Realtime;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4;

namespace Nocturne.API.Tests.Services.Health;

[Trait("Category", "Unit")]
public class HealthSeriesWriterTests
{
    private readonly Mock<IHealthSeriesRepository<HeartRate>> _repository = new();
    private readonly Mock<ISignalRBroadcastService> _broadcast = new();
    private readonly HealthSeriesWriter<HeartRate> _writer;

    public HealthSeriesWriterTests()
    {
        var processing = new Mock<IDocumentProcessingService>();
        processing
            .Setup(p => p.ProcessDocuments(It.IsAny<IEnumerable<HeartRate>>()))
            .Returns((IEnumerable<HeartRate> documents) => documents);
        _repository
            .Setup(r => r.UpsertAsync(It.IsAny<IReadOnlyCollection<HeartRate>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<HeartRate> records, CancellationToken _) => records.ToList());
        _writer = new HealthSeriesWriter<HeartRate>(_repository.Object, processing.Object, _broadcast.Object, "heartrate");
    }

    private static HeartRate[] Readings(int count) =>
        [.. Enumerable.Range(0, count).Select(i => new HeartRate { Mills = 1_000 * (i + 1), Bpm = 60 + i })];

    [Fact]
    public async Task ALiveCreate_IsStoredAndBroadcast()
    {
        var created = await _writer.CreateAsync(Readings(3), WriteOrigin.Live, CancellationToken.None);

        created.Should().HaveCount(3);
        _broadcast.Verify(
            b => b.BroadcastStorageCreateAsync("heartrate", It.IsAny<object>()),
            Times.Once);
    }

    [Fact]
    public async Task ABackfillCreate_IsStoredAndNotBroadcast()
    {
        var created = await _writer.CreateAsync(Readings(3), WriteOrigin.Backfill, CancellationToken.None);

        created.Should().HaveCount(3);
        _repository.Verify(
            r => r.UpsertAsync(It.Is<IReadOnlyCollection<HeartRate>>(records => records.Count == 3), It.IsAny<CancellationToken>()),
            Times.Once);
        _broadcast.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_delete_is_told_of_only_when_it_found_the_record(bool found)
    {
        _repository.Setup(r => r.DeleteAsync("hr-1", It.IsAny<CancellationToken>())).ReturnsAsync(found);

        (await _writer.DeleteAsync("hr-1", CancellationToken.None)).Should().Be(found);

        _broadcast.Verify(
            b => b.BroadcastStorageDeleteAsync("heartrate", It.Is<StorageDeleteEvent>(e => e.Identifier == "hr-1")),
            found ? Times.Once() : Times.Never());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_update_is_told_of_only_when_it_found_the_record(bool found)
    {
        var stored = found ? new HeartRate { Mills = 1_000, Bpm = 61 } : null;
        _repository.Setup(r => r.UpdateAsync("hr-1", It.IsAny<HeartRate>(), It.IsAny<CancellationToken>())).ReturnsAsync(stored);

        (await _writer.UpdateAsync("hr-1", new HeartRate(), CancellationToken.None)).Should().BeSameAs(stored);

        _broadcast.Verify(
            b => b.BroadcastStorageUpdateAsync("heartrate", It.IsAny<object>()),
            found ? Times.Once() : Times.Never());
    }
}
