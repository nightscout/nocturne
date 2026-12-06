using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.API.Services.Glucose;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Oref;
using Npgsql;
using Xunit;
using OrefModels = Nocturne.Core.Oref.Models;

namespace Nocturne.API.Tests.Services.Glucose;

public class PredictionServiceTests
{
    private readonly Mock<IEntryService> _entries = new();

    private const double SetCarbRatio = 12.5;

    [Fact]
    public async Task OrefUnavailable_Throws_AndReadsNoGlucose()
    {
        SeedCurrentEntry();
        var service = Build(orefVersion: null, status: null);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => service.GetPredictionsAsync());

        Assert.Equal("The oref library is not available", ex.Message);
        _entries.Verify(e => e.GetCurrentEntryAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task GlucoseStatusNull_Throws_AndReturnsNoCurve()
    {
        SeedCurrentEntry();
        _entries
            .Setup(e => e.QueryEntriesAsync(It.IsAny<EntryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { new Entry { Sgv = 150, Mgdl = 150, Mills = 1_000_000 } });
        var service = Build(orefVersion: "test", status: null);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => service.GetPredictionsAsync());

        Assert.Equal("The glucose status could not be calculated", ex.Message);
        _entries.Verify(e => e.GetCurrentEntryAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    public static TheoryData<bool, double?, double, double?[]> ScheduledBasalCases => new()
    {
        // The bolus alone: no basal schedule, with or without settings.
        { false, null, 0, [null] },
        { true, null, 0, [null] },
        // The bolus, then the temps whose rate is known, with or without settings; the percent temp of
        // unknown rate stays out.
        { false, 0.8, 0.8, [null, 2.0, 1.2] },
        { true, 0.8, 0.8, [null, 2.0, 1.2] },
    };

    [Theory]
    [MemberData(nameof(ScheduledBasalCases))]
    public async Task OrefIsGivenTempBasalsAndACurrentBasal_WhenABasalScheduleIsInForce_WhateverTheSettings(
        bool hasSettings, double? scheduledRate, double currentBasal, double?[] rates)
    {
        SeedCurrentEntry();
        _entries
            .Setup(e => e.QueryEntriesAsync(It.IsAny<EntryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { new Entry { Sgv = 150, Mgdl = 150, Mills = 1_000_000 } });
        var treatments = new Mock<ITreatmentService>();
        treatments
            .Setup(t => t.GetTreatmentsByRangeAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Treatment>
            {
                new() { EventType = TreatmentTypes.CorrectionBolus, Insulin = 1, Mills = 900_000 },
                new() { EventType = TreatmentTypes.TempBasal, Rate = 2, Duration = 30, Mills = 900_000 },
                new() { EventType = TreatmentTypes.TempBasal, Percent = 50, Duration = 30, Mills = 950_000 },
                new() { EventType = TreatmentTypes.TempBasal, Percent = 50, DeliveredRate = 1.2, Duration = 30, Mills = 960_000 },
            });
        var therapySettings = SettingsWithDia(hasSettings);
        var basalRate = new Mock<IBasalRateResolver>();
        basalRate
            .Setup(b => b.GetBasalRateAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(scheduledRate);
        var service = Build("test", new OrefModels.GlucoseStatus { Glucose = 150 }, treatments.Object, basalRate.Object, therapySettings.Object);

        await Assert.ThrowsAsync<StopAtIob>(() => service.GetPredictionsAsync());

        service.Profile!.CurrentBasal.Should().Be(currentBasal);
        service.Treatments!.Select(t => t.Rate).Should().Equal(rates);
    }

    private void SeedReading()
    {
        SeedCurrentEntry();
        _entries
            .Setup(e => e.QueryEntriesAsync(It.IsAny<EntryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { new Entry { Sgv = 150, Mgdl = 150, Mills = 1_000_000 } });
    }

    private static Mock<ITherapySettingsResolver> SettingsWithDia(bool hasData = true)
    {
        var therapySettings = new Mock<ITherapySettingsResolver>();
        therapySettings.Setup(t => t.HasDataAsync(It.IsAny<CancellationToken>())).ReturnsAsync(hasData);
        therapySettings
            .Setup(t => t.GetDIAAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(4.0);
        return therapySettings;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NoInsulinActionTime_ThrowsSoThereIsNoForecast(bool hasSettings)
    {
        SeedReading();
        var therapySettings = new Mock<ITherapySettingsResolver>();
        therapySettings.Setup(t => t.HasDataAsync(It.IsAny<CancellationToken>())).ReturnsAsync(hasSettings);
        var service = Build("test", new OrefModels.GlucoseStatus { Glucose = 150 }, therapySettings: therapySettings.Object);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => service.GetPredictionsAsync());

        Assert.Contains("insulin", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Null(service.Profile);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NoCarbRatio_ThrowsSoThereIsNoForecast(bool hasSettings)
    {
        SeedReading();
        var service = Build(
            "test", new OrefModels.GlucoseStatus { Glucose = 150 }, therapySettings: SettingsWithDia(hasSettings).Object,
            carbRatio: Mock.Of<ICarbRatioResolver>());

        var refusal = await Assert.ThrowsAsync<NoCarbRatioSetException>(() => service.GetPredictionsAsync());

        Assert.Equal("No carb ratio is set, so there is no forecast.", refusal.Message);

        Assert.Null(service.Profile);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheCarbRatioSetAtTheAnchor_ReachesOref(bool hasSettings)
    {
        SeedReading();
        var service = Build("test", new OrefModels.GlucoseStatus { Glucose = 150 }, therapySettings: SettingsWithDia(hasSettings).Object);

        await Assert.ThrowsAsync<StopAtIob>(() => service.GetPredictionsAsync());

        service.Profile!.CarbRatio.Should().Be(SetCarbRatio);
    }

    public static TheoryData<Exception> StoreFailures => new()
    {
        new NpgsqlException("connection refused"),
        new RetryLimitExceededException("retries exhausted", new NpgsqlException("connection refused")),
    };

    [Theory]
    [MemberData(nameof(StoreFailures))]
    public async Task AStoreFailureReadingTheSettings_FallsBackToTheDefaultsAndKeepsTheDia(Exception failure)
    {
        SeedReading();
        var sensitivity = new Mock<ISensitivityResolver>();
        sensitivity
            .Setup(s => s.GetSensitivityAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);
        var logger = new Mock<ILogger<PredictionService>>();
        var service = Build(
            "test", new OrefModels.GlucoseStatus { Glucose = 150 }, therapySettings: SettingsWithDia().Object,
            sensitivity: sensitivity.Object, logger: logger.Object);

        await Assert.ThrowsAsync<StopAtIob>(() => service.GetPredictionsAsync());

        VerifyWarned(logger, failure);
        service.Profile!.Dia.Should().Be(4.0);
        service.Profile.Sens.Should().Be(50.0);
        service.Profile.CarbRatio.Should().Be(SetCarbRatio);
        service.Profile.MinBg.Should().Be(100.0);
        service.Profile.MaxBg.Should().Be(120.0);
    }

    [Fact]
    public async Task AnUnexpectedFailureReadingTheSettings_Surfaces()
    {
        SeedReading();
        var sensitivity = new Mock<ISensitivityResolver>();
        sensitivity
            .Setup(s => s.GetSensitivityAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ArgumentException("a defect"));
        var service = Build(
            "test", new OrefModels.GlucoseStatus { Glucose = 150 }, therapySettings: SettingsWithDia().Object, sensitivity: sensitivity.Object);

        var ex = await Assert.ThrowsAsync<ArgumentException>(() => service.GetPredictionsAsync());

        Assert.Equal("a defect", ex.Message);
    }

    [Theory]
    [MemberData(nameof(StoreFailures))]
    public async Task AStoreFailureReadingTheInsulin_LeavesOrefOnItsOwnCurve(Exception failure)
    {
        SeedReading();
        var insulins = new Mock<IPatientInsulinRepository>();
        insulins.Setup(i => i.GetPrimaryBolusInsulinAsync(It.IsAny<CancellationToken>())).ThrowsAsync(failure);
        var logger = new Mock<ILogger<PredictionService>>();
        var service = Build(
            "test", new OrefModels.GlucoseStatus { Glucose = 150 }, therapySettings: SettingsWithDia().Object,
            insulins: insulins.Object, logger: logger.Object);

        await Assert.ThrowsAsync<StopAtIob>(() => service.GetPredictionsAsync());

        VerifyWarned(logger, failure);
        service.Profile!.Peak.Should().BeNull();
        service.Profile.Curve.Should().BeNull();
    }

    [Theory]
    [InlineData(55, 55)]
    [InlineData(0, null)]
    public async Task TheInsulinsPeak_ReachesOrefOnlyWhenItIsSet(int insulinPeak, int? expected)
    {
        SeedReading();
        var insulins = new Mock<IPatientInsulinRepository>();
        insulins
            .Setup(i => i.GetPrimaryBolusInsulinAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Core.Models.V4.PatientInsulin { Dia = 4.0, Peak = insulinPeak });
        var service = Build(
            "test", new OrefModels.GlucoseStatus { Glucose = 150 }, therapySettings: SettingsWithDia().Object, insulins: insulins.Object);

        await Assert.ThrowsAsync<StopAtIob>(() => service.GetPredictionsAsync());

        service.Profile!.Peak.Should().Be(expected);
    }

    [Fact]
    public async Task AnUnexpectedFailureReadingTheInsulin_Surfaces()
    {
        SeedReading();
        var insulins = new Mock<IPatientInsulinRepository>();
        insulins
            .Setup(i => i.GetPrimaryBolusInsulinAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ArgumentException("a defect"));
        var service = Build(
            "test", new OrefModels.GlucoseStatus { Glucose = 150 }, therapySettings: SettingsWithDia().Object, insulins: insulins.Object);

        var ex = await Assert.ThrowsAsync<ArgumentException>(() => service.GetPredictionsAsync());

        Assert.Equal("a defect", ex.Message);
    }

    [Fact]
    public void OrefVersion_IsNullExactlyWhenTheLibraryIsNotLoaded()
    {
        var service = Unseamed();

        Assert.Equal(OrefService.IsAvailable(), service.OrefVersion() is not null);
    }

    [Fact]
    public void CalculateGlucoseStatus_ReachesTheLibraryOnlyWhenItIsLoaded()
    {
        var service = Unseamed();

        var failure = Record.Exception(() => service.CalculateGlucoseStatus([]));

        Assert.Equal(OrefService.IsAvailable(), failure is null);
    }

    private static void VerifyWarned(Mock<ILogger<PredictionService>> logger, Exception failure) =>
        logger.Verify(
            l => l.Log(
                LogLevel.Warning, It.IsAny<EventId>(), It.IsAny<It.IsAnyType>(), failure,
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Once);

    private PredictionService Unseamed() =>
        new(
            _entries.Object,
            Mock.Of<ITreatmentService>(),
            Mock.Of<IBasalRateResolver>(),
            Mock.Of<ISensitivityResolver>(),
            Mock.Of<ICarbRatioResolver>(),
            Mock.Of<ITargetRangeResolver>(),
            Mock.Of<ITherapySettingsResolver>(),
            Mock.Of<IPatientInsulinRepository>(),
            new FakeTimeProvider(DateTimeOffset.Parse("2026-03-22T12:00:00Z")),
            NullLogger<PredictionService>.Instance);

    /// <summary>A current reading is all a synthetic curve would need, so a service that still built one would return it instead of throwing.</summary>
    private void SeedCurrentEntry() =>
        _entries
            .Setup(e => e.GetCurrentEntryAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Entry { Sgv = 150, Mgdl = 150, Delta = 3, Mills = 1_000_000 });

    private TestablePredictionService Build(
        string? orefVersion,
        OrefModels.GlucoseStatus? status,
        ITreatmentService? treatments = null,
        IBasalRateResolver? basalRate = null,
        ITherapySettingsResolver? therapySettings = null,
        ISensitivityResolver? sensitivity = null,
        IPatientInsulinRepository? insulins = null,
        ILogger<PredictionService>? logger = null,
        ICarbRatioResolver? carbRatio = null) =>
        new(
            _entries.Object,
            treatments ?? Mock.Of<ITreatmentService>(t =>
                t.GetTreatmentsByRangeAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CancellationToken>())
                == Task.FromResult<IReadOnlyList<Treatment>>(Array.Empty<Treatment>())),
            basalRate ?? Mock.Of<IBasalRateResolver>(),
            sensitivity ?? Mock.Of<ISensitivityResolver>(),
            carbRatio ?? Mock.Of<ICarbRatioResolver>(c =>
                c.GetCarbRatioAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())
                == Task.FromResult<double?>(SetCarbRatio)),
            Mock.Of<ITargetRangeResolver>(),
            therapySettings ?? Mock.Of<ITherapySettingsResolver>(),
            insulins ?? Mock.Of<IPatientInsulinRepository>(),
            new FakeTimeProvider(DateTimeOffset.Parse("2026-03-22T12:00:00Z")),
            logger ?? NullLogger<PredictionService>.Instance)
        {
            Version = orefVersion,
            Status = status,
        };

    internal sealed class TestablePredictionService(
        IEntryService entries,
        ITreatmentService treatments,
        IBasalRateResolver basalRate,
        ISensitivityResolver sensitivity,
        ICarbRatioResolver carbRatio,
        ITargetRangeResolver targetRange,
        ITherapySettingsResolver therapySettings,
        IPatientInsulinRepository insulins,
        TimeProvider timeProvider,
        Microsoft.Extensions.Logging.ILogger<PredictionService> logger)
        : PredictionService(entries, treatments, basalRate, sensitivity, carbRatio, targetRange,
            therapySettings, insulins, timeProvider, logger)
    {
        public string? Version { get; init; }
        public OrefModels.GlucoseStatus? Status { get; init; }

        internal override string? OrefVersion() => Version;

        internal override OrefModels.GlucoseStatus? CalculateGlucoseStatus(
            IEnumerable<OrefModels.GlucoseReading> readings) => Status;

        public OrefModels.OrefProfile? Profile { get; private set; }
        public List<OrefModels.OrefTreatment>? Treatments { get; private set; }

        internal override OrefModels.IobData? CalculateIob(
            OrefModels.OrefProfile profile, List<OrefModels.OrefTreatment> treatments, DateTimeOffset now)
        {
            (Profile, Treatments) = (profile, treatments);
            throw new StopAtIob();
        }
    }

    /// <summary>Ends the run at the IOB call, past which only the native library works.</summary>
    internal sealed class StopAtIob : Exception;
}
