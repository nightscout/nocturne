using Nocturne.Core.Models;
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

    /// <summary>A snapshot a wrong clock dated hours ahead must not hide the ones that arrive meanwhile.</summary>
    [Theory]
    [InlineData(false, 5)]
    [InlineData(true, 0)]
    public async Task The_newest_snapshot_is_looked_for_up_to_what_a_clock_can_be_ahead(bool replay, int minutesAhead)
    {
        var repository = new Mock<IApsSnapshotRepository>();
        repository
            .Setup(r => r.GetAsync(
                Now.AddMilliseconds(-DeviceReportedValues.RecencyThresholdMs), Now.AddMinutes(minutesAhead), null, null,
                1, 0, true, It.IsAny<CancellationToken>()))
            .ReturnsAsync([Snapshot(AidAlgorithm.Loop, iob: null, cob: null, bg: null, eventualBg: null)]);
        var service = new DeviceStatusPredictionService(
            repository.Object, Mock.Of<IEntryService>(), new FakeTimeProvider(new DateTimeOffset(Now)),
            NullLogger<DeviceStatusPredictionService>.Instance);

        var response = await service.GetPredictionsAsync(asOf: replay ? new DateTimeOffset(Now) : null);

        response.Predictions.Default.Should().HaveCount(3);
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
    public async Task OpenApsEventualBg_IsTheReportedOne_AndUnknownWhenTheLoopReportedNone()
    {
        var reported = await ServiceFor(Snapshot(AidAlgorithm.OpenAps, 1, 2, bg: 120, eventualBg: 150)).GetPredictionsAsync();
        var unreported = await ServiceFor(Snapshot(AidAlgorithm.OpenAps, 1, 2, bg: 120, eventualBg: null)).GetPredictionsAsync();

        reported.EventualBg.Should().Be(150);
        unreported.EventualBg.Should().BeNull("the current glucose is not a forecast");
        unreported.CurrentBg.Should().Be(120);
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

    private static (DeviceStatusPredictionService Service, Mock<IEntryService> Entries) ReadingBack(AidAlgorithm algorithm)
    {
        var repository = new Mock<IApsSnapshotRepository>();
        repository
            .Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([Snapshot(algorithm, 1, 2, 400, 400)]);
        var entries = new Mock<IEntryService>();
        return (new DeviceStatusPredictionService(
            repository.Object, entries.Object, new FakeTimeProvider(new DateTimeOffset(Now)),
            NullLogger<DeviceStatusPredictionService>.Instance), entries);
    }

    [Theory]
    [InlineData(AidAlgorithm.OpenAps)]
    [InlineData(AidAlgorithm.Loop)]
    public async Task ALoopsForecastFromAStandIn_IsKeptAndMarked(AidAlgorithm algorithm)
    {
        var (service, entries) = ReadingBack(algorithm);
        EntryQuery? asked = null;
        var at = new DateTimeOffset(Now).ToUnixTimeMilliseconds();
        entries.Setup(e => e.QueryEntriesAsync(It.IsAny<EntryQuery>(), It.IsAny<CancellationToken>()))
            .Callback((EntryQuery query, CancellationToken _) => asked = query)
            .ReturnsAsync([new Entry { Mills = at, Mgdl = 401, OutsideSensorRange = "Above" }]);

        var forecast = await service.GetPredictionsAsync();
        await service.MarkEstimateAsync(forecast);

        forecast.IsEstimate.Should().BeTrue();
        forecast.Predictions.Default.Should().Equal(100, 105, 110);
        asked!.Type.Should().Be("sgv");
        asked.ToMills.Should().Be(at + 999, "a loop that writes whole seconds starts just before its reading, and a later one is not behind its forecast");
        asked.FromMills.Should().BeLessThan(at);
    }

    [Fact]
    public async Task AStoreThatCannotGiveTheReadings_DoesNotTakeTheForecast()
    {
        var (service, entries) = ReadingBack(AidAlgorithm.OpenAps);
        entries.Setup(e => e.QueryEntriesAsync(It.IsAny<EntryQuery>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new Npgsql.NpgsqlException("down"));

        var forecast = await service.GetPredictionsAsync();
        await service.MarkEstimateAsync(forecast);

        forecast.IsEstimate.Should().BeFalse();
        forecast.Predictions.Default.Should().HaveCount(3);
    }

    /// <summary>An alert reads the forecast and not the mark, so it must neither wait for nor fail on that read.</summary>
    [Fact]
    public async Task TheForecastAlone_ReadsNoGlucose()
    {
        var (service, entries) = ReadingBack(AidAlgorithm.OpenAps);

        await service.GetPredictionsAsync();

        entries.VerifyNoOtherCalls();
    }
}
