using Nocturne.API.Services.Health;
using Nocturne.API.Services.Realtime;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Legacy;

namespace Nocturne.API.Tests.Services.Health;

/// <summary>Clients hear of a health record only when a write changed one.</summary>
[Trait("Category", "Unit")]
public class HealthSeriesWriterTests
{
    private readonly Mock<IHealthSeriesRepository<HeartRate>> _repository = new();
    private readonly Mock<ISignalRBroadcastService> _broadcast = new();
    private readonly HealthSeriesWriter<HeartRate> _writer;

    public HealthSeriesWriterTests() =>
        _writer = new HealthSeriesWriter<HeartRate>(
            _repository.Object, Mock.Of<IDocumentProcessingService>(), _broadcast.Object, "heartrate");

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

    [Fact]
    public async Task An_update_of_no_record_is_not_told_of()
    {
        (await _writer.UpdateAsync("hr-1", new HeartRate(), CancellationToken.None)).Should().BeNull();

        _broadcast.VerifyNoOtherCalls();
    }
}
