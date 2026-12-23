using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.API.Services.Devices;
using Nocturne.API.Services.Glucose;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.API.Tests.Services.Devices;

public class DeviceStatusPredictionServiceTests
{
    private static readonly DateTime Now = new(2026, 12, 5, 1, 0, 0, DateTimeKind.Utc);

    private static DeviceStatusPredictionService ServiceFor(ApsSnapshot snapshot)
    {
        var repository = new Mock<IApsSnapshotRepository>();
        repository
            .Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { snapshot });
        return new DeviceStatusPredictionService(
            repository.Object,
            Mock.Of<IEntryService>(),
            new FakeTimeProvider(new DateTimeOffset(Now)),
            NullLogger<DeviceStatusPredictionService>.Instance);
    }

    private static ApsSnapshot Snapshot(AidAlgorithm algorithm, double? iob, double? cob, double? bg, double? eventualBg) => new()
    {
        Timestamp = Now,
        AidAlgorithm = algorithm,
        Iob = iob,
        Cob = cob,
        CurrentBg = bg,
        EventualBg = eventualBg,
        PredictedDefaultJson = "[100.0,105.0,110.0]",
    };

    [Theory]
    [InlineData(AidAlgorithm.OpenAps)]
    [InlineData(AidAlgorithm.Loop)]
    public async Task UnrecordedScalars_ReadAsUnknown_NotAsZero(AidAlgorithm algorithm)
    {
        var service = ServiceFor(Snapshot(algorithm, iob: null, cob: null, bg: null, eventualBg: null));

        var response = await service.GetPredictionsAsync();

        response.Iob.Should().BeNull();
        response.Cob.Should().BeNull();
        response.Delta.Should().BeNull();
        if (algorithm == AidAlgorithm.OpenAps)
        {
            response.CurrentBg.Should().BeNull();
            response.EventualBg.Should().BeNull();
        }
    }

    [Theory]
    [InlineData(AidAlgorithm.OpenAps)]
    [InlineData(AidAlgorithm.Loop)]
    public async Task RecordedZeroScalars_StayZero(AidAlgorithm algorithm)
    {
        var service = ServiceFor(Snapshot(algorithm, iob: 0, cob: 0, bg: 0, eventualBg: 0));

        var response = await service.GetPredictionsAsync();

        response.Iob.Should().Be(0);
        response.Cob.Should().Be(0);
        if (algorithm == AidAlgorithm.OpenAps)
        {
            response.CurrentBg.Should().Be(0);
            response.EventualBg.Should().Be(0);
        }
    }

    [Fact]
    public async Task OpenApsEventualBg_FallsBackToCurrentBg_ThenUnknown()
    {
        var withBg = await ServiceFor(Snapshot(AidAlgorithm.OpenAps, 1, 2, bg: 120, eventualBg: null)).GetPredictionsAsync();
        var withNeither = await ServiceFor(Snapshot(AidAlgorithm.OpenAps, 1, 2, bg: null, eventualBg: null)).GetPredictionsAsync();

        var withBoth = await ServiceFor(Snapshot(AidAlgorithm.OpenAps, 1, 2, bg: 120, eventualBg: 150)).GetPredictionsAsync();

        withBoth.EventualBg.Should().Be(150);
        withBg.EventualBg.Should().Be(120);
        withNeither.EventualBg.Should().BeNull();
    }

    [Fact]
    public async Task NoRecentSnapshot_IsNoForecastToGive()
    {
        var repository = new Mock<IApsSnapshotRepository>();
        repository
            .Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<ApsSnapshot>());
        var service = new DeviceStatusPredictionService(
            repository.Object,
            Mock.Of<IEntryService>(),
            new FakeTimeProvider(new DateTimeOffset(Now)),
            NullLogger<DeviceStatusPredictionService>.Instance);

        var refusal = await Assert.ThrowsAsync<NoForecastToGiveException>(() => service.GetPredictionsAsync());

        refusal.Message.Should().Be("No device status data available for predictions");
    }
}
