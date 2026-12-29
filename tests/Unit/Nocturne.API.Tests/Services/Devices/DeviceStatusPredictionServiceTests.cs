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
    public async Task ACurveWithAValueThatCannotBeGlucose_IsNoForecast(AidAlgorithm algorithm)
    {
        var snapshot = Snapshot(algorithm, iob: 1, cob: 2, bg: 120, eventualBg: 130);
        snapshot.PredictedDefaultJson = "[100.0,1e300,110.0]";

        var read = () => ServiceFor(snapshot).GetPredictionsAsync();

        await read.Should().ThrowAsync<NoForecastToGiveException>();
    }

    [Fact]
    public async Task ADefaultCurveThatCannotBeGlucose_IsNotReplacedByAnother()
    {
        var snapshot = Snapshot(AidAlgorithm.OpenAps, iob: 1, cob: 2, bg: 120, eventualBg: 130);
        snapshot.PredictedDefaultJson = "[100.0,1e300]";
        snapshot.PredictedIobJson = "[100.0,95.0]";

        var read = () => ServiceFor(snapshot).GetPredictionsAsync();

        await read.Should().ThrowAsync<NoForecastToGiveException>();
    }

    [Fact]
    public async Task ACurveThatFallsBelowZero_IsAForecast()
    {
        var snapshot = Snapshot(AidAlgorithm.Loop, iob: 1, cob: 2, bg: 120, eventualBg: 130);
        snapshot.PredictedDefaultJson = "[60.0,10.0,-45.0]";

        (await ServiceFor(snapshot).GetPredictionsAsync()).Predictions.Default.Should().Equal(60, 10, -45);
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheForecast_IsTheNewestOfTheHalfHourBeforeTheAskedTime(bool replay)
    {
        var asked = replay ? Now.AddDays(-3) : Now;
        var repository = new Mock<IApsSnapshotRepository>(MockBehavior.Strict);
        repository
            .Setup(r => r.GetAsync(asked.AddMinutes(-30), replay ? asked : asked.AddMinutes(5), null, null, 1, 0, true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { Snapshot(AidAlgorithm.Loop, 1, 2, null, null) });
        var service = new DeviceStatusPredictionService(
            repository.Object, Mock.Of<IEntryService>(), new FakeTimeProvider(new DateTimeOffset(Now)), NullLogger<DeviceStatusPredictionService>.Instance);

        var response = await service.GetPredictionsAsync(asOf: replay ? new DateTimeOffset(asked) : null);

        response.Predictions.Default.Should().Equal(100, 105, 110);
    }

    [Fact]
    public async Task ALoopForecast_RunsFromTheGlucoseItStartsAt_ToItsLastValue()
    {
        var snapshot = Snapshot(AidAlgorithm.Loop, 1, 2, bg: 90, eventualBg: 200);
        snapshot.PredictedStartTimestamp = Now.AddMinutes(-4);

        var response = await ServiceFor(snapshot).GetPredictionsAsync();

        (response.CurrentBg, response.EventualBg).Should().Be((100, 110));
        response.Timestamp.Should().Be(new DateTimeOffset(Now.AddMinutes(-4)));
        response.IntervalMinutes.Should().Be(5);
    }

    [Fact]
    public async Task AnOrefForecast_StartsWhenItWasWorkedOut()
    {
        var snapshot = Snapshot(AidAlgorithm.AndroidAps, 1, 2, 100, 110);
        snapshot.PredictedStartTimestamp = Now.AddMinutes(-4);

        (await ServiceFor(snapshot).GetPredictionsAsync()).Timestamp.Should().Be(new DateTimeOffset(Now.AddMinutes(-4)));
    }

    [Theory]
    [InlineData(AidAlgorithm.OpenAps)]
    [InlineData(AidAlgorithm.Loop)]
    public async Task AForecastWithNoStartOfItsOwn_StartsAtItsSnapshot(AidAlgorithm algorithm)
    {
        var snapshot = Snapshot(algorithm, 1, 2, 100, 110);
        snapshot.Timestamp = Now.AddMinutes(-7);

        (await ServiceFor(snapshot).GetPredictionsAsync()).Timestamp.Should().Be(new DateTimeOffset(Now.AddMinutes(-7)));
    }

    [Fact]
    public async Task EachOrefCurve_IsServedUnderItsOwnName()
    {
        var snapshot = Snapshot(AidAlgorithm.AndroidAps, 1, 2, 100, 110);
        (snapshot.PredictedIobJson, snapshot.PredictedZtJson, snapshot.PredictedCobJson, snapshot.PredictedUamJson) = ("[1]", "[2]", "[3]", "[4]");

        var curves = (await ServiceFor(snapshot).GetPredictionsAsync()).Predictions;

        curves.Default.Should().Equal(100, 105, 110);
        (curves.IobOnly!.Single(), curves.ZeroTemp!.Single(), curves.Cob!.Single(), curves.Uam!.Single()).Should().Be((1, 2, 3, 4));
    }

    /// <summary>Trio sends no default curve.</summary>
    [Theory]
    [InlineData("[1]", "[2]", "[3]", "[4]", 1)]
    [InlineData(null, "[2]", "[3]", "[4]", 3)]
    [InlineData(null, "[2]", null, "[4]", 2)]
    [InlineData(null, null, null, "[4]", 4)]
    [InlineData(null, null, null, null, null)]
    public async Task WithNoDefaultCurve_TheMainOneIsTheIobThenTheCobThenTheZeroTempThenTheUamCurve(
        string? iob, string? zeroTemp, string? cob, string? uam, int? expected)
    {
        var snapshot = Snapshot(AidAlgorithm.Trio, 1, 2, 100, 110);
        snapshot.PredictedDefaultJson = null;
        (snapshot.PredictedIobJson, snapshot.PredictedZtJson, snapshot.PredictedCobJson, snapshot.PredictedUamJson) = (iob, zeroTemp, cob, uam);
        var service = ServiceFor(snapshot);

        if (expected is { } value)
            (await service.GetPredictionsAsync()).Predictions.Default.Should().Equal(value);
        else
            await Assert.ThrowsAsync<NoForecastToGiveException>(() => service.GetPredictionsAsync());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("[]")]
    [InlineData("{")]
    public async Task ALoopSnapshotWithNoReadableCurve_IsNoForecastToGive(string? json)
    {
        var snapshot = Snapshot(AidAlgorithm.Loop, 1, 2, 100, 110);
        snapshot.PredictedDefaultJson = json;

        await Assert.ThrowsAsync<NoForecastToGiveException>(() => ServiceFor(snapshot).GetPredictionsAsync());
    }
}
