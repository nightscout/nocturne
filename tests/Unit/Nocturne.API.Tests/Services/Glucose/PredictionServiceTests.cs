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
using Xunit;
using OrefModels = Nocturne.Core.Oref.Models;

namespace Nocturne.API.Tests.Services.Glucose;

public class PredictionServiceTests
{
    private readonly Mock<IEntryService> _entries = new();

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
        var therapySettings = new Mock<ITherapySettingsResolver>();
        therapySettings.Setup(t => t.HasDataAsync(It.IsAny<CancellationToken>())).ReturnsAsync(hasSettings);
        var basalRate = new Mock<IBasalRateResolver>();
        basalRate
            .Setup(b => b.GetBasalRateAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(scheduledRate);
        var service = Build("test", new OrefModels.GlucoseStatus { Glucose = 150 }, treatments.Object, basalRate.Object, therapySettings.Object);

        await Assert.ThrowsAsync<StopAtIob>(() => service.GetPredictionsAsync());

        service.Profile!.CurrentBasal.Should().Be(currentBasal);
        service.Treatments!.Select(t => t.Rate).Should().Equal(rates);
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
        ITherapySettingsResolver? therapySettings = null) =>
        new(
            _entries.Object,
            treatments ?? Mock.Of<ITreatmentService>(),
            basalRate ?? Mock.Of<IBasalRateResolver>(),
            Mock.Of<ISensitivityResolver>(),
            Mock.Of<ICarbRatioResolver>(),
            Mock.Of<ITargetRangeResolver>(),
            therapySettings ?? Mock.Of<ITherapySettingsResolver>(),
            Mock.Of<IPatientInsulinRepository>(),
            new FakeTimeProvider(DateTimeOffset.Parse("2026-03-22T12:00:00Z")),
            NullLogger<PredictionService>.Instance)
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
