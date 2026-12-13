using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.API.Services.Devices;
using Nocturne.API.Services.Glucose;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.API.Tests.Services.Devices;

[Trait("Category", "Unit")]
public class DeviceStatusPredictionServiceTests
{
    [Fact]
    public async Task NoRecentSnapshot_IsNoForecastToGive()
    {
        var snapshots = new Mock<IApsSnapshotRepository>();
        snapshots
            .Setup(s => s.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<ApsSnapshot>());
        var service = new DeviceStatusPredictionService(
            snapshots.Object, new FakeTimeProvider(), NullLogger<DeviceStatusPredictionService>.Instance);

        var refusal = await Assert.ThrowsAsync<NoForecastToGiveException>(() => service.GetPredictionsAsync());

        Assert.Equal("No device status data available for predictions", refusal.Message);
    }
}
