using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.API.Services.Glucose;
using Nocturne.Core.Clinical.Treatments;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Oref;
using Nocturne.Tests.Shared.Mocks;
using Npgsql;
using Xunit;
using OrefModels = Nocturne.Core.Oref.Models;

namespace Nocturne.API.Tests.Services.Glucose;

public class PredictionServiceTests
{
    private readonly Mock<IEntryService> _entries = new();

    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-03-22T12:00:00Z");
    private const double SetCarbRatio = 12.5;
    private const double SetSensitivity = 45;

    private static ISensitivityResolver SensitivitySet() =>
        Mock.Of<ISensitivityResolver>(s =>
            s.FindSensitivityAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())
            == Task.FromResult<double?>(SetSensitivity));

    private static readonly (double Low, double High) SetTargets = (90, 140);

    internal static ITargetRangeResolver TargetsSet() =>
        Mock.Of<ITargetRangeResolver>(t =>
            t.FindBGTargetRangeAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())
            == Task.FromResult<(double Low, double High)?>(SetTargets));

    [Fact]
    public async Task OrefUnavailable_Throws_AndReadsNoGlucose()
    {
        SeedCurrentEntry();
        var service = Build(orefVersion: null);

        var ex = await Assert.ThrowsAsync<NoForecastToGiveException>(() => service.GetPredictionsAsync());

        Assert.Equal("The oref library is not available", ex.Message);
        _entries.Verify(e => e.GetCurrentEntryAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task NoReadings_AreNoForecastToGive()
    {
        SeedReadings([]);

        await Assert.ThrowsAsync<NoForecastToGiveException>(() => Forecaster().GetPredictionsAsync());
    }

    private const long Minute = 60_000;

    /// <summary>150 mg/dL each five minutes for an hour, the newest measured and stored so many milliseconds ago.</summary>
    private static Entry[] LateReadings(long measuredAgo, long storedAgo) =>
        LevelReadings()
            .Select(e => new Entry
            {
                Mgdl = 150,
                Mills = e.Mills - measuredAgo,
                SrvCreated = e.Mills - storedAgo,
            })
            .ToArray();

    private static Entry ReadingAt(double glucose, int minutesAgo) =>
        new() { Mgdl = glucose, Mills = Now.ToUnixTimeMilliseconds() - minutesAgo * Minute };

    private PredictionService Forecaster() =>
        Build("test", therapySettings: SettingsWithDia().Object, runThrough: true);

    [Theory]
    [InlineData(30 * Minute, 12 * Minute, true)]
    [InlineData(30 * Minute + 1, 0, false)]
    [InlineData(20 * Minute, 12 * Minute + 1, false)]
    [InlineData(12 * Minute + 1, 12 * Minute + 1, false)]
    [InlineData(20 * Minute, 0, true)]
    [InlineData(20 * Minute, -1, true)]
    public async Task AForecast_NeedsAReadingThatArrivedWithin12MinutesAndWasMeasuredWithin30(
        long measuredAgo, long storedAgo, bool given)
    {
        SeedReadings(LateReadings(measuredAgo, storedAgo));
        var forecast = () => Forecaster().GetPredictionsAsync();

        if (given)
            (await forecast()).Timestamp.Should().Be(Now, "a late reading still gives a forecast from the current time");
        else
            await forecast.Should().ThrowAsync<NoForecastToGiveException>();
    }

    [Fact]
    public async Task AnOlderReadingThatArrivesLater_DoesNotKeepTheNewestOneFresh()
    {
        var readings = LateReadings(13 * Minute, 13 * Minute);
        readings[1].SrvCreated = Now.ToUnixTimeMilliseconds() - Minute;
        SeedReadings(readings);

        await Assert.ThrowsAsync<NoForecastToGiveException>(() => Forecaster().GetPredictionsAsync());
    }

    [Theory]
    [InlineData(12 * Minute, 12 * Minute, true)]
    [InlineData(12 * Minute + 1, -60 * Minute, false)]
    [InlineData(5 * Minute, -60 * Minute, true)]
    [InlineData(20 * Minute, 12 * Minute, true)]
    [InlineData(20 * Minute, 12 * Minute + 1, false)]
    public async Task AsOfATimeBeforeAReadingWasStored_ItsAgeRunsFromItsOwnTime(long measuredAgo, long storedAgo, bool given)
    {
        SeedReadings(LateReadings(measuredAgo, storedAgo));
        var forecast = () => Forecaster().GetPredictionsAsync(asOf: Now);

        if (given)
            await forecast.Should().NotThrowAsync();
        else
            await forecast.Should().ThrowAsync<NoForecastToGiveException>();
    }

    [Theory]
    [InlineData(0, null, 150)]
    [InlineData(10, null, 150)]
    [InlineData(38, null, 150)]
    [InlineData(39, null, 39)]
    [InlineData(38, "Below", 38)]
    [InlineData(0, "Below", 150)]
    [InlineData(10, "Above", 150)]
    public async Task AnErrorCode_IsPassedOverForTheReadingBeforeIt(double newest, string? side, double startsFrom)
    {
        SeedReadings([
            new Entry { Mgdl = newest, OutsideSensorRange = side, Mills = Now.ToUnixTimeMilliseconds() },
            .. LevelReadings()[1..],
        ]);

        var forecast = await Forecaster().GetPredictionsAsync();

        forecast.CurrentBg.Should().Be(startsFrom);
        forecast.IsEstimate.Should().Be(startsFrom == 38);
    }

    [Theory]
    [InlineData(12, true)]
    [InlineData(13, false)]
    public async Task ErrorCodesThatKeepArriving_DoNotKeepAnOldReadingFresh(int minutesOfErrors, bool given)
    {
        SeedReadings([
            .. Enumerable.Range(0, minutesOfErrors).Select(ago => ReadingAt(10, ago)),
            .. Enumerable.Range(0, 9).Select(i => ReadingAt(150, minutesOfErrors + 5 * i)),
        ]);
        var forecast = () => Forecaster().GetPredictionsAsync();

        if (given)
            (await forecast()).CurrentBg.Should().Be(150);
        else
            await forecast.Should().ThrowAsync<NoForecastToGiveException>();
    }

    public static TheoryData<double?, double, double?[]> ScheduledBasalCases => new()
    {
        // The bolus alone: no basal schedule.
        { null, 0, [null] },
        // The bolus, then the temps whose rate is known; the percent temp of unknown rate stays out.
        { 0.5, 0.5, [null, 2.0, 1.25] },
    };

    [Theory]
    [MemberData(nameof(ScheduledBasalCases))]
    public async Task OrefIsGivenTheDeliveredBasalAndACurrentBasal_WhenABasalScheduleIsInForce(
        double? scheduledRate, double currentBasal, double?[] rates)
    {
        SeedReading();
        IReadOnlyList<Treatment> treatments =
        [
            new() { EventType = TreatmentTypes.ComboBolus, Insulin = 4, Duration = 120, Mills = 900_000 },
            new() { EventType = TreatmentTypes.TempBasal, Rate = 9, Duration = 30, Mills = 900_000 },
        ];
        var service = Build(
            "test",
            Mock.Of<ITreatmentService>(t =>
                t.GetDosesByRangeAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CancellationToken>())
                == Task.FromResult(treatments)),
            Mock.Of<IBasalRateResolver>(b =>
                b.GetBasalRateAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())
                == Task.FromResult(scheduledRate)),
            SettingsWithDia().Object,
            iobCob: Delivered(Temp(15, 5, 2, Core.Models.V4.TempBasalOrigin.ExtendedBolus), Temp(10, 5, null), Temp(5, 5, 1.25)),
            scheduled: scheduledRate);

        await Assert.ThrowsAsync<StopAtIob>(() => service.GetPredictionsAsync());

        service.Profile!.CurrentBasal.Should().Be(currentBasal);
        service.Treatments!.Select(t => t.Rate).Should().Equal(rates);
    }

    /// <summary>
    /// A bolus of 6 U with a length of 40 minutes, 12 minutes ago: its type, the units it says it gave at once, and the
    /// minutes after its start and the units of each dose oref is given.
    /// </summary>
    public static TheoryData<Core.Models.V4.BolusType?, double?, (long Minutes, double Units)[]> BolusesWithALength => new()
    {
        // The last part has run for 2 of its 5 minutes.
        { Core.Models.V4.BolusType.Dual, 2, [(0, 2), (0, 0.5), (5, 0.5), (10, 0.2)] },
        { Core.Models.V4.BolusType.Square, null, [(0, 0.75), (5, 0.75), (10, 0.3)] },
        { Core.Models.V4.BolusType.Dual, null, [(0, 6)] },
        { Core.Models.V4.BolusType.Normal, null, [(0, 6)] },
        // A Combo Bolus of Nightscout: its insulin is the part given at once.
        { null, null, [(0, 6)] },
    };

    [Theory]
    [MemberData(nameof(BolusesWithALength))]
    public async Task OrefIsGivenABolusWithALengthOnce_InTheUnitsAndTimesItWasGivenIn(
        Core.Models.V4.BolusType? type, double? atOnce, (long Minutes, double Units)[] doses)
    {
        SeedReading();
        var extended = new Core.Models.V4.Bolus
        {
            Id = Guid.NewGuid(),
            Timestamp = Now.UtcDateTime.AddMinutes(-12),
            Insulin = 6,
            BolusType = type,
            ImmediateInsulin = atOnce,
            Duration = 40,
        };
        var normal = new Core.Models.V4.Bolus { Id = Guid.NewGuid(), Timestamp = Now.UtcDateTime.AddMinutes(-60), Insulin = 1 };
        IReadOnlyList<Treatment> treatments =
        [
            new() { RecordId = extended.Id, EventType = TreatmentTypes.MealBolus, Insulin = 6, Carbs = 40, Duration = 40, Mills = extended.Mills },
            new() { RecordId = normal.Id, EventType = TreatmentTypes.CorrectionBolus, Insulin = 1, Mills = normal.Mills },
        ];
        var service = Build(
            "test",
            Mock.Of<ITreatmentService>(t =>
                t.GetDosesByRangeAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CancellationToken>())
                == Task.FromResult(treatments)),
            therapySettings: SettingsWithDia().Object,
            iobCob: Mock.Of<IIobCobReader>(r =>
                r.ReadInputsAsync(It.IsAny<long>(), It.IsAny<CancellationToken>())
                == Task.FromResult(new IobCobInputs(new List<Core.Models.V4.Bolus> { normal, extended }, new List<Core.Models.V4.TempBasal>(), new List<Core.Models.V4.CarbIntake>(), PumpSuspensions.None))));

        await Assert.ThrowsAsync<StopAtIob>(() => service.GetPredictionsAsync());

        const long minute = 60_000;
        service.Treatments!.Where(t => t.Insulin > 0)
            .OrderBy(t => t.Mills)
            .Select(t => (t.Mills!.Value - extended.Mills, Math.Round(t.Insulin!.Value, 6, MidpointRounding.ToEven)))
            .Should().Equal([(-48 * minute, 1), .. doses.Select(d => (d.Minutes * minute, d.Units))]);
        service.Treatments!.Single(t => t.Carbs is not null).Carbs.Should().Be(40);
        service.Treatments!.Should().OnlyContain(t => t.Rate == null && t.Duration == 0, "oref counts a rate over a duration as basal, beside the insulin");
    }

    private static Core.Models.V4.TempBasal Temp(
        double minutesAgo, double minutes, double? rate,
        Core.Models.V4.TempBasalOrigin origin = Core.Models.V4.TempBasalOrigin.Algorithm) => new()
        {
            StartTimestamp = Now.UtcDateTime.AddMinutes(-minutesAgo),
            EndTimestamp = Now.UtcDateTime.AddMinutes(minutes - minutesAgo),
            Rate = rate,
            Origin = origin,
            Device = "loop",
        };

    /// <summary>The real calculator over a schedule of <paramref name="scheduled"/> U/h, or none.</summary>
    internal static IobCalculator Calculator(double? scheduled) =>
        new(
            Mock.Of<ITherapySettingsResolver>(),
            Mock.Of<ISensitivityResolver>(),
            (scheduled is { } rate ? MockBasalSegments.Flat(rate) : MockBasalSegments.None()).Object,
            Mock.Of<IApsSnapshotRepository>(),
            Mock.Of<IPumpSnapshotRepository>(),
            MockStateSpans.Empty().Object);

    internal static IIobCobReader Delivered(params Core.Models.V4.TempBasal[] tempBasals) =>
        Mock.Of<IIobCobReader>(r =>
            r.ReadInputsAsync(It.IsAny<long>(), It.IsAny<CancellationToken>())
            == Task.FromResult(new IobCobInputs(
                new List<Core.Models.V4.Bolus>(), tempBasals.ToList(), new List<Core.Models.V4.CarbIntake>(), PumpSuspensions.None)));

    /// <summary>150 mg/dL each five minutes for the last hour.</summary>
    internal static Entry[] LevelReadings() =>
        Enumerable.Range(0, 13)
            .Select(i => new Entry { Sgv = 150, Mgdl = 150, Mills = Now.AddMinutes(-5 * i).ToUnixTimeMilliseconds() })
            .ToArray();

    /// <summary>A reading now, and none in the hour before it.</summary>
    internal static Entry[] AfterAGap() => [LevelReadings()[0], LevelReadings()[12]];

    private void SeedReading() => SeedReadings(LevelReadings());

    private void SeedReadings(Entry[] readings)
    {
        SeedCurrentEntry();
        _entries
            .Setup(e => e.QueryEntriesAsync(It.IsAny<EntryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((EntryQuery query, CancellationToken _) => readings
                .Where(e => e.Mills >= (query.FromMills ?? long.MinValue) && e.Mills <= (query.ToMills ?? long.MaxValue))
                .OrderByDescending(e => e.Mills)
                .Take(query.Count)
                .ToList());
    }

    internal static Mock<ITherapySettingsResolver> SettingsWithDia(bool hasData = true)
    {
        var therapySettings = new Mock<ITherapySettingsResolver>();
        therapySettings.Setup(t => t.HasDataAsync(It.IsAny<CancellationToken>())).ReturnsAsync(hasData);
        therapySettings
            .Setup(t => t.GetDIAAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(4.0);
        return therapySettings;
    }

    [Fact]
    public async Task InsulinTheClampHides_ThrowsSoThereIsNoForecast()
    {
        SeedReading();
        var service = Build(
            "test", therapySettings: SettingsWithDia().Object,
            iobCob: Mock.Of<IIobCobReader>(r => r.ReadInputsAsync(It.IsAny<long>(), It.IsAny<CancellationToken>())
                == Task.FromResult(new IobCobInputs(
                    new List<Core.Models.V4.Bolus>(), new List<Core.Models.V4.TempBasal>(), new List<Core.Models.V4.CarbIntake>(),
                    PumpSuspensions.None)
                { LacksHiddenInsulin = true })));

        await Assert.ThrowsAsync<NoForecastToGiveException>(() => service.GetPredictionsAsync());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NoInsulinActionTime_ThrowsSoThereIsNoForecast(bool hasSettings)
    {
        SeedReading();
        var therapySettings = new Mock<ITherapySettingsResolver>();
        therapySettings.Setup(t => t.HasDataAsync(It.IsAny<CancellationToken>())).ReturnsAsync(hasSettings);
        var service = Build("test", therapySettings: therapySettings.Object);

        var ex = await Assert.ThrowsAsync<NoForecastException>(() => service.GetPredictionsAsync());

        Assert.Equal(MissingTherapySetting.InsulinActionTime, ex.Missing);
        Assert.Equal("No forecast: insulin_action_time is not set.", ex.Message);
        Assert.Null(service.Profile);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheTargetsSetAtTheAnchor_ReachOref_WithOrWithoutATherapySettingsRow(bool hasData)
    {
        SeedReading();
        var service = Build("test", therapySettings: SettingsWithDia(hasData).Object);

        await Assert.ThrowsAsync<StopAtIob>(() => service.GetPredictionsAsync());

        service.Profile!.MinBg.Should().Be(SetTargets.Low);
        service.Profile.MaxBg.Should().Be(SetTargets.High);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NoTargetsAtTheAnchor_ThrowsSoThereIsNoForecast(bool hasData)
    {
        SeedReading();
        var service = Build(
            "test", therapySettings: SettingsWithDia(hasData).Object,
            targetRange: Mock.Of<ITargetRangeResolver>());

        var ex = await Assert.ThrowsAsync<NoForecastException>(() => service.GetPredictionsAsync());

        Assert.Equal(MissingTherapySetting.Targets, ex.Missing);
        Assert.Equal("No forecast: targets is not set.", ex.Message);
        Assert.Null(service.Profile);
        (await service.MissingSettingAsync()).Should().Be(MissingTherapySetting.Targets);
    }

    [Fact]
    public async Task NoSensitivityAtTheAnchor_ThrowsSoThereIsNoForecast()
    {
        SeedReading();
        var service = Build(
            "test", therapySettings: SettingsWithDia().Object,
            sensitivity: Mock.Of<ISensitivityResolver>());

        var ex = await Assert.ThrowsAsync<NoForecastException>(() => service.GetPredictionsAsync());

        Assert.Equal(MissingTherapySetting.Sensitivity, ex.Missing);
        Assert.Equal("No forecast: sensitivity is not set.", ex.Message);
        Assert.Null(service.Profile);
    }

    [Fact]
    public async Task MissingSetting_IsTheInsulinActionTime_FirstAndWithNoReadingRead()
    {
        var service = Build(
            "test", therapySettings: new Mock<ITherapySettingsResolver>().Object,
            sensitivity: Mock.Of<ISensitivityResolver>());

        (await service.MissingSettingAsync()).Should().Be(MissingTherapySetting.InsulinActionTime);
        _entries.Verify(e => e.QueryEntriesAsync(It.IsAny<EntryQuery>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task MissingSetting_IsNone_WhenTheForecastIsRefusedForTooFewReadings()
    {
        SeedReadings(LevelReadings()[..1]);
        var service = Build(orefVersion: "test", therapySettings: SettingsWithDia().Object);

        await Assert.ThrowsAsync<NoForecastToGiveException>(() => service.GetPredictionsAsync());
        (await service.MissingSettingAsync()).Should().BeNull();
    }

    [Fact]
    public async Task MissingSetting_IsTheSensitivity_WhenOnlyThatIsNotSet()
    {
        var service = Build(
            "test", therapySettings: SettingsWithDia().Object,
            sensitivity: Mock.Of<ISensitivityResolver>());

        (await service.MissingSettingAsync()).Should().Be(MissingTherapySetting.Sensitivity);
    }

    [Fact]
    public async Task MissingSetting_IsNone_WhenOnlyTheCarbRatioIsNotSet()
    {
        var service = Build(
            "test", therapySettings: SettingsWithDia().Object,
            carbRatio: Mock.Of<ICarbRatioResolver>());

        (await service.MissingSettingAsync()).Should().BeNull();
    }

    [Fact]
    public async Task TheSensitivitySetAtTheAnchor_ReachesOref()
    {
        SeedReading();
        var service = Build("test", therapySettings: SettingsWithDia().Object);

        await Assert.ThrowsAsync<StopAtIob>(() => service.GetPredictionsAsync());

        service.Profile!.Sens.Should().Be(SetSensitivity);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NoCarbRatio_ForecastsWithNoCarbInputAndNoCob(bool carbsOnBoard)
    {
        SeedReading();
        var service = Build(
            "test", Treatments(carbsOnBoard),
            therapySettings: SettingsWithDia().Object, carbRatio: Mock.Of<ICarbRatioResolver>(),
            runThrough: true);

        var forecast = await service.GetPredictionsAsync();

        forecast.Predictions.Default.Should().Equal(OrefOutput.PredictedBg);
        forecast.Predictions.IobOnly.Should().Equal(OrefOutput.PredBgsIob);
        forecast.Predictions.Uam.Should().Equal(OrefOutput.PredBgsUam);
        forecast.Predictions.ZeroTemp.Should().Equal(OrefOutput.PredBgsZt);
        forecast.Predictions.Cob.Should().BeNull();
        forecast.Cob.Should().BeNull();
        service.CobCalculations.Should().Be(0);
        service.CobSent.Should().Be(0);
        service.PredictionProfile!.CarbRatio.Should().BeNull();
        service.Treatments!.Should().OnlyContain(t => t.Carbs == null);
        forecast.CarbsNotCounted.Should().Be(carbsOnBoard);
    }

    [Fact]
    public async Task ASetCarbRatio_SendsTheCarbsAndCobAndKeepsTheCobCurve()
    {
        SeedReading();
        var service = Build(
            "test", Treatments(carbsOnBoard: true),
            therapySettings: SettingsWithDia().Object, runThrough: true);

        var forecast = await service.GetPredictionsAsync();

        forecast.Predictions.Cob.Should().Equal(OrefOutput.PredBgsCob);
        forecast.Cob.Should().Be(OrefOutput.Cob);
        service.CobCalculations.Should().Be(1);
        service.CobSent.Should().Be(CalculatedCob);
        service.PredictionProfile!.CarbRatio.Should().Be(SetCarbRatio);
        service.Treatments!.Select(t => t.Carbs).Should().Contain(40);
        forecast.CarbsNotCounted.Should().BeFalse();
    }

    [Fact]
    public async Task ASetCarbRatio_WithNoCobFromOref_ReportsTheCalculatedCob()
    {
        SeedReading();
        var service = Build(
            "test", Treatments(carbsOnBoard: true),
            therapySettings: SettingsWithDia().Object, runThrough: true, orefAnswers: false);

        var forecast = await service.GetPredictionsAsync();

        forecast.Cob.Should().Be(CalculatedCob);
    }

    [Theory]
    [InlineData(4, null)]
    [InlineData(5, 18.0)]
    public async Task CarbsWithTooFewReadingsToSeeThemAbsorbed_LeaveCobUnknown(int readings, double? cob)
    {
        SeedReadings(LevelReadings()[..readings]);
        var service = Build("test", Treatments(carbsOnBoard: true), therapySettings: SettingsWithDia().Object, runThrough: true);

        var forecast = await service.GetPredictionsAsync();

        forecast.Cob.Should().Be(cob);
        (forecast.Predictions.Cob is null).Should().Be(cob is null);
        forecast.CarbsNotCounted.Should().Be(cob is null);
        forecast.Predictions.Default.Should().Equal(OrefOutput.PredictedBg);
    }

    [Theory]
    [InlineData(60, 18.0)]
    [InlineData(61, null)]
    public async Task ReadingsThatDoNotReachBackToTheMeal_LeaveCobUnknown(int mealMinutesAgo, double? cob)
    {
        SeedReading();
        var service = Build("test", Meals((mealMinutesAgo, 60)), therapySettings: SettingsWithDia().Object, runThrough: true);

        (await service.GetPredictionsAsync()).Cob.Should().Be(cob);
    }

    [Theory]
    [InlineData(30, 5, 30)]
    [InlineData(5, 30, 30)]
    public async Task EveryMealCounts_EachWithTheCarbsSinceIt_AndTheHighestAnswerHolds(double newest, double both, double cob)
    {
        SeedReading();
        var service = Build("test", Meals((50, 60), (10, 12), (400, 99)), therapySettings: SettingsWithDia().Object, runThrough: true);
        service.CobOfMeal = carbs => carbs == 12 ? newest : both;

        await service.GetPredictionsAsync();

        service.CobMeals.Should().Equal((10 * 60_000, 12), (50 * 60_000, 72));
        service.CobSent.Should().Be(cob);
    }

    [Fact]
    public async Task NoCarbsOnBoardWithFewReadings_IsACobThatIsKnown()
    {
        SeedReadings(LevelReadings()[..2]);
        var service = Build("test", Treatments(carbsOnBoard: false), therapySettings: SettingsWithDia().Object, runThrough: true);

        (await service.GetPredictionsAsync()).Cob.Should().Be(OrefOutput.Cob);
    }

    [Fact]
    public async Task NoCobInOrefsAnswer_IsUnknownRatherThanZero()
    {
        SeedReading();
        var service = Build(
            "test", Treatments(carbsOnBoard: true), therapySettings: SettingsWithDia().Object, runThrough: true,
            orefGivesCob: false);

        var forecast = await service.GetPredictionsAsync();

        forecast.Cob.Should().BeNull();
        forecast.Predictions.Cob.Should().BeNull();
        forecast.CarbsNotCounted.Should().BeTrue();
    }

    [Theory]
    [InlineData(null, 40, 45)]
    [InlineData(20, 40, 65)]
    [InlineData(300, 40, 345)]
    [InlineData(360, 40, 405)]
    [InlineData(361, 40, 46)]
    [InlineData(300, 1, 345)]
    [InlineData(300, 0.5, 45)]
    public async Task TheReadings_GoBackToBeforeTheOldestCarbsThatCount(int? carbsMinutesAgo, double grams, int minutes)
    {
        SeedReading();
        EntryQuery? query = null;
        _entries
            .Setup(e => e.QueryEntriesAsync(It.IsAny<EntryQuery>(), It.IsAny<CancellationToken>()))
            .Callback((EntryQuery q, CancellationToken _) => query = q)
            .ReturnsAsync(LevelReadings());
        IReadOnlyList<Treatment> treatments = carbsMinutesAgo is { } ago
            ? [
                new() { EventType = TreatmentTypes.CarbCorrection, Carbs = grams, Mills = Now.AddMinutes(-ago).ToUnixTimeMilliseconds() },
                new() { EventType = TreatmentTypes.CarbCorrection, Carbs = grams, Mills = Now.AddMinutes(-1).ToUnixTimeMilliseconds() },
            ]
            : [];
        var service = Build(
            "test",
            Mock.Of<ITreatmentService>(t =>
                t.GetDosesByRangeAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CancellationToken>())
                == Task.FromResult(treatments)),
            therapySettings: SettingsWithDia().Object);

        await Assert.ThrowsAsync<StopAtIob>(() => service.GetPredictionsAsync());

        query!.FromMills.Should().Be(Now.AddMinutes(-minutes).ToUnixTimeMilliseconds());
        query.ToMills.Should().Be(Now.ToUnixTimeMilliseconds());
        query.Count.Should().BeGreaterThan(minutes);
    }

    [Fact]
    public async Task OrefWorksOutCob_FromReadingsFiveMinutesApart()
    {
        SeedReadings(Enumerable.Range(0, 61)
            .Select(i => new Entry { Mgdl = 150, Mills = Now.AddMinutes(-i).ToUnixTimeMilliseconds() }).ToArray());
        var service = Build("test", Treatments(carbsOnBoard: true), therapySettings: SettingsWithDia().Object, runThrough: true);

        await service.GetPredictionsAsync();

        service.CobReadings!.Select(r => (Now.ToUnixTimeMilliseconds() - r.Date) / 60_000)
            .Should().Equal(Enumerable.Range(0, 13).Select(i => 5L * i));
    }

    [Fact]
    public async Task ALastReadingAfterALongGap_IsNoForecastToGive()
    {
        SeedReadings(AfterAGap());
        var service = Build("test", therapySettings: SettingsWithDia().Object, runThrough: true);

        await Assert.ThrowsAsync<NoForecastToGiveException>(() => service.GetPredictionsAsync());

        service.PredictionProfile.Should().BeNull();
    }

    [Fact]
    public async Task TheForecast_IsGivenTheChangePerFiveMinutes()
    {
        SeedReadings(Enumerable.Range(0, 46)
            .Select(i => new Entry { Mgdl = 100 + 2 * i, Mills = Now.AddMinutes(-i).ToUnixTimeMilliseconds() }).ToArray());
        var service = Build("test", therapySettings: SettingsWithDia().Object, runThrough: true);

        var forecast = await service.GetPredictionsAsync();

        service.StatusSent!.Delta.Should().Be(-10);
        (forecast.CurrentBg, forecast.Delta).Should().Be((100, -10));
    }

    [Fact]
    public async Task TheEventualGlucose_CountsTheInsulinOnBoard_AndIsUnknownWithNoForecast()
    {
        SeedReading();

        var forecast = await Build("test", therapySettings: SettingsWithDia().Object, runThrough: true).GetPredictionsAsync();
        var none = await Build("test", therapySettings: SettingsWithDia().Object, runThrough: true, orefAnswers: false).GetPredictionsAsync();

        // 150 less 1.5 U at 45 mg/dL per unit is 82.5.
        forecast.EventualBg.Should().Be(83);
        none.EventualBg.Should().BeNull();
    }

    [Fact]
    public async Task NoIobFromOref_IsNoForecastRatherThanAnIobOfZero()
    {
        SeedReading();
        var service = Build(
            "test", Treatments(carbsOnBoard: true),
            therapySettings: SettingsWithDia().Object, runThrough: true, orefGivesIob: false);

        var ex = await Assert.ThrowsAsync<NoForecastToGiveException>(() => service.GetPredictionsAsync());

        Assert.Equal("oref could not calculate IOB, so there is no forecast", ex.Message);
        service.PredictionProfile.Should().BeNull();
    }

    [Fact]
    public async Task NoCarbRatio_AndOnlyAZeroGramCarbEntry_LeavesNoCarbsUncounted()
    {
        SeedReading();
        var service = Build(
            "test", Treatments(carbsOnBoard: true, carbs: 0),
            therapySettings: SettingsWithDia().Object, carbRatio: Mock.Of<ICarbRatioResolver>(),
            runThrough: true);

        var forecast = await service.GetPredictionsAsync();

        forecast.CarbsNotCounted.Should().BeFalse();
    }

    [Fact]
    public async Task TheCarbRatioSetAtTheAnchor_ReachesOref()
    {
        SeedReading();
        var service = Build("test", therapySettings: SettingsWithDia().Object);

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
    public async Task AStoreFailureReadingTheSettings_IsNoForecastAndNoStandInProfile(Exception failure)
    {
        SeedReading();
        var sensitivity = new Mock<ISensitivityResolver>();
        sensitivity
            .Setup(s => s.FindSensitivityAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);
        var logger = new Mock<ILogger<PredictionService>>();
        var service = Build(
            "test", therapySettings: SettingsWithDia().Object,
            sensitivity: sensitivity.Object, logger: logger.Object);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => service.GetPredictionsAsync());

        Assert.IsNotType<NoForecastException>(ex);
        Assert.IsNotType<NoForecastToGiveException>(ex);
        Assert.Equal("The profile could not be read, so there is no forecast.", ex.Message);
        Assert.Same(failure, ex.InnerException);
        VerifyWarned(logger, failure);
        service.Profile.Should().BeNull();
    }

    [Theory]
    [MemberData(nameof(StoreFailures))]
    public async Task AStoreFailureReadingTheCarbRatio_IsNoForecast(Exception failure)
    {
        SeedReading();
        var carbRatio = new Mock<ICarbRatioResolver>();
        carbRatio
            .Setup(c => c.GetCarbRatioAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);
        var service = Build("test", therapySettings: SettingsWithDia().Object, carbRatio: carbRatio.Object);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => service.GetPredictionsAsync());

        Assert.Same(failure, ex.InnerException);
        service.Profile.Should().BeNull();
    }

    [Fact]
    public async Task AnUnexpectedFailureReadingTheSettings_Surfaces()
    {
        SeedReading();
        var sensitivity = new Mock<ISensitivityResolver>();
        sensitivity
            .Setup(s => s.FindSensitivityAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ArgumentException("a defect"));
        var service = Build(
            "test", therapySettings: SettingsWithDia().Object, sensitivity: sensitivity.Object);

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
            "test", therapySettings: SettingsWithDia().Object,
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
            "test", therapySettings: SettingsWithDia().Object, insulins: insulins.Object);

        await Assert.ThrowsAsync<StopAtIob>(() => service.GetPredictionsAsync());

        service.Profile!.Peak.Should().Be(expected);
    }

    [Theory]
    [InlineData(true, "ultra-rapid", 55)]
    [InlineData(false, null, null)]
    public async Task TheBolusInsulinsCurveAndItsPeak_ReachOrefOnlyWhenThereIsOne(bool hasBolusInsulin, string? expected, int? peak)
    {
        SeedReading();
        var insulins = new Mock<IPatientInsulinRepository>();
        insulins
            .Setup(i => i.GetPrimaryBolusInsulinAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(hasBolusInsulin ? new Core.Models.V4.PatientInsulin { Dia = 4.0, Curve = "ultra-rapid" } : null);
        var service = Build(
            "test", therapySettings: SettingsWithDia().Object, insulins: insulins.Object);

        await Assert.ThrowsAsync<StopAtIob>(() => service.GetPredictionsAsync());

        service.Profile!.Curve.Should().Be(expected);
        service.Profile.Peak.Should().Be(peak);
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
            "test", therapySettings: SettingsWithDia().Object, insulins: insulins.Object);

        var ex = await Assert.ThrowsAsync<ArgumentException>(() => service.GetPredictionsAsync());

        Assert.Equal("a defect", ex.Message);
    }

    [Fact]
    public void OrefVersion_IsNullExactlyWhenTheLibraryIsNotLoaded()
    {
        var service = Unseamed();

        Assert.Equal(OrefService.IsAvailable(), service.OrefVersion() is not null);
    }

    private const double CalculatedCob = 20;

    private static readonly GlucosePredictions OrefOutput = new()
    {
        CurrentBg = 150,
        Iob = 1.5,
        Cob = 18,
        PredictedBg = [150, 140, 130],
        PredBgsIob = [150, 141, 132],
        PredBgsUam = [150, 145, 140],
        PredBgsCob = [150, 155, 160],
        PredBgsZt = [150, 146, 142],
    };

    [Theory]
    [InlineData(15, 42, 42.0)]
    [InlineData(42, 42, 42.0)]
    [InlineData(43, 42, null)]
    public async Task AMealFromBeforeTheReadings_LeavesCobUnknownOnlyWhenItsAnswerIsTheHighest(double snack, double lunch, double? cob)
    {
        SeedReading();
        var service = Build("test", Meals((240, 10), (50, 60)), therapySettings: SettingsWithDia().Object, runThrough: true);
        service.CobOfMeal = carbs => carbs == 70 ? snack : lunch;

        var forecast = await service.GetPredictionsAsync();

        service.CobSent.Should().Be(cob ?? 0);
        (forecast.Cob is null).Should().Be(cob is null);
    }

    [Fact]
    public async Task Cob_IsWorkedOutWithTheInsulinIobHas()
    {
        SeedReading();
        var service = Build("test", Meals((50, 60), (10, 12)), therapySettings: SettingsWithDia().Object, runThrough: true);

        await service.GetPredictionsAsync();

        var given = service.Treatments!.Where(t => t.Insulin is not null).Select(t => (t.Mills, t.Insulin)).ToList();
        given.Should().HaveCount(2);
        service.CobInsulin.Should().HaveCount(2).And.AllSatisfy(insulin => insulin.Should().BeEquivalentTo(given));
    }

    private static ITreatmentService Meals(params (int MinutesAgo, double Carbs)[] meals)
    {
        IReadOnlyList<Treatment> treatments = meals
            .Select(m => new Treatment { EventType = TreatmentTypes.MealBolus, Carbs = m.Carbs, Insulin = 1, Mills = Now.AddMinutes(-m.MinutesAgo).ToUnixTimeMilliseconds() })
            .ToList();
        return Mock.Of<ITreatmentService>(t =>
            t.GetDosesByRangeAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CancellationToken>()) == Task.FromResult(treatments));
    }

    private static ITreatmentService Treatments(bool carbsOnBoard, double carbs = 40)
    {
        var treatments = new List<Treatment>
        {
            new() { EventType = TreatmentTypes.CorrectionBolus, Insulin = 1, Mills = 900_000 },
        };
        if (carbsOnBoard)
            treatments.Add(new Treatment { EventType = TreatmentTypes.CarbCorrection, Carbs = carbs, Mills = Now.AddMinutes(-20).ToUnixTimeMilliseconds() });
        return Mock.Of<ITreatmentService>(t =>
            t.GetDosesByRangeAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CancellationToken>())
            == Task.FromResult<IReadOnlyList<Treatment>>(treatments));
    }

    /// <summary>
    /// A service that runs through oref's seams to <see cref="OrefOutput"/>, with the carb ratio
    /// <paramref name="carbRatio"/> or none.
    /// </summary>
    internal static TestablePredictionService Forecasting(double? carbRatio, Entry[]? readings = null)
    {
        var entries = new Mock<IEntryService>();
        entries
            .Setup(e => e.QueryEntriesAsync(It.IsAny<EntryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(readings ?? LevelReadings());
        return new TestablePredictionService(
            entries.Object,
            Mock.Of<ICanonicalGlucoseService>(),
            Mock.Of<IPrimaryCgm>(),
            Treatments(carbsOnBoard: true),
            Delivered(),
            Calculator(null),
            Mock.Of<IBasalRateResolver>(),
            SensitivitySet(),
            Mock.Of<ICarbRatioResolver>(c =>
                c.GetCarbRatioAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())
                == Task.FromResult(carbRatio)),
            TargetsSet(),
            SettingsWithDia().Object,
            Mock.Of<IPatientInsulinRepository>(),
            new FakeTimeProvider(Now),
            NullLogger<PredictionService>.Instance)
        {
            Version = "test",
            RunThrough = true,
        };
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
            Mock.Of<ICanonicalGlucoseService>(),
            Mock.Of<IPrimaryCgm>(),
            Mock.Of<ITreatmentService>(),
            Delivered(),
            Calculator(null),
            Mock.Of<IBasalRateResolver>(),
            Mock.Of<ISensitivityResolver>(),
            Mock.Of<ICarbRatioResolver>(),
            Mock.Of<ITargetRangeResolver>(),
            Mock.Of<ITherapySettingsResolver>(),
            Mock.Of<IPatientInsulinRepository>(),
            new FakeTimeProvider(Now),
            NullLogger<PredictionService>.Instance);

    /// <summary>A current reading is all a synthetic curve would need, so a service that still built one would return it instead of throwing.</summary>
    private void SeedCurrentEntry() =>
        _entries
            .Setup(e => e.GetCurrentEntryAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Entry { Sgv = 150, Mgdl = 150, Delta = 3, Mills = 1_000_000 });

    private TestablePredictionService Build(
        string? orefVersion,
        ITreatmentService? treatments = null,
        IBasalRateResolver? basalRate = null,
        ITherapySettingsResolver? therapySettings = null,
        ISensitivityResolver? sensitivity = null,
        IPatientInsulinRepository? insulins = null,
        ILogger<PredictionService>? logger = null,
        ICarbRatioResolver? carbRatio = null,
        ITargetRangeResolver? targetRange = null,
        bool runThrough = false,
        bool orefAnswers = true,
        bool orefGivesIob = true,
        bool orefGivesCob = true,
        IIobCobReader? iobCob = null,
        double? scheduled = null) =>
        new(
            _entries.Object,
            Mock.Of<ICanonicalGlucoseService>(),
            Mock.Of<IPrimaryCgm>(),
            treatments ?? Mock.Of<ITreatmentService>(t =>
                t.GetDosesByRangeAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CancellationToken>())
                == Task.FromResult<IReadOnlyList<Treatment>>(Array.Empty<Treatment>())),
            iobCob ?? Delivered(),
            Calculator(scheduled),
            basalRate ?? Mock.Of<IBasalRateResolver>(),
            sensitivity ?? SensitivitySet(),
            carbRatio ?? Mock.Of<ICarbRatioResolver>(c =>
                c.GetCarbRatioAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())
                == Task.FromResult<double?>(SetCarbRatio)),
            targetRange ?? TargetsSet(),
            therapySettings ?? Mock.Of<ITherapySettingsResolver>(),
            insulins ?? Mock.Of<IPatientInsulinRepository>(),
            new FakeTimeProvider(Now),
            logger ?? NullLogger<PredictionService>.Instance)
        {
            Version = orefVersion,
            RunThrough = runThrough,
            Output = orefAnswers ? OrefOutput : null,
            OrefGivesIob = orefGivesIob,
            OrefGivesCob = orefGivesCob,
        };

    internal sealed class TestablePredictionService(
        IEntryService entries,
        ICanonicalGlucoseService canonical,
        IPrimaryCgm primaryCgm,
        ITreatmentService treatments,
        IIobCobReader iobCob,
        IIobCalculator iobCalculator,
        IBasalRateResolver basalRate,
        ISensitivityResolver sensitivity,
        ICarbRatioResolver carbRatio,
        ITargetRangeResolver targetRange,
        ITherapySettingsResolver therapySettings,
        IPatientInsulinRepository insulins,
        TimeProvider timeProvider,
        Microsoft.Extensions.Logging.ILogger<PredictionService> logger)
        : PredictionService(entries, canonical, primaryCgm, treatments, iobCob, iobCalculator, basalRate, sensitivity, carbRatio, targetRange,
            therapySettings, insulins, timeProvider, logger)
    {
        public string? Version { get; init; }

        internal override string? OrefVersion() => Version;

        /// <summary>Whether the run goes past the IOB call to <see cref="Output"/>.</summary>
        public bool RunThrough { get; init; }

        public OrefModels.OrefProfile? Profile { get; private set; }
        public List<OrefModels.OrefTreatment>? Treatments { get; private set; }
        public int CobCalculations { get; private set; }
        public OrefModels.OrefProfile? PredictionProfile { get; private set; }
        public double? CobSent { get; private set; }

        /// <summary>Whether oref answers the IOB call.</summary>
        public bool OrefGivesIob { get; init; } = true;

        public bool OrefGivesCob { get; init; } = true;

        /// <summary>What oref answers for the carbs since a meal; null for <see cref="CalculatedCob"/>.</summary>
        public Func<double, double>? CobOfMeal { get; set; }
        public List<(long MillsAgo, double Carbs)> CobMeals { get; } = [];
        public List<List<(long? Mills, double? Insulin)>> CobInsulin { get; } = [];
        public List<OrefModels.GlucoseReading>? CobReadings { get; private set; }
        public OrefModels.GlucoseStatus? StatusSent { get; private set; }

        /// <summary>What oref answers; null when it answers nothing.</summary>
        public GlucosePredictions? Output { get; init; } = OrefOutput;

        internal override OrefModels.IobData? CalculateIob(
            OrefModels.OrefProfile profile, List<OrefModels.OrefTreatment> treatments, DateTimeOffset now)
        {
            (Profile, Treatments) = (profile, treatments);
            if (!RunThrough)
                throw new StopAtIob();
            return OrefGivesIob ? new OrefModels.IobData { Iob = 1.5 } : null;
        }

        internal override OrefModels.CobResult? CalculateCob(
            OrefModels.OrefProfile profile, List<OrefModels.GlucoseReading> glucose,
            List<OrefModels.OrefTreatment> treatments, DateTimeOffset now)
        {
            CobCalculations++;
            CobReadings = glucose;
            CobMeals.Add(treatments.Where(t => t.Carbs is not null).Select(t => (now.ToUnixTimeMilliseconds() - t.Mills!.Value, t.Carbs!.Value)).Single());
            CobInsulin.Add(treatments.Where(t => t.Insulin is not null).Select(t => (t.Mills, t.Insulin)).ToList());
            if (CobOfMeal is not null)
                return new OrefModels.CobResult { Cob = CobOfMeal(treatments.Single(t => t.Carbs is not null).Carbs!.Value) };
            return new OrefModels.CobResult { Cob = OrefGivesCob ? CalculatedCob : null };
        }

        internal override GlucosePredictions? GetPredictions(
            OrefModels.OrefProfile profile, OrefModels.GlucoseStatus glucoseStatus, OrefModels.IobData iobData,
            OrefModels.CurrentTemp currentTemp, DateTimeOffset now, double cob)
        {
            (PredictionProfile, StatusSent, CobSent) = (profile, glucoseStatus, cob);
            return Output;
        }
    }

    /// <summary>Ends the run at the IOB call, past which only the native library works.</summary>
    internal sealed class StopAtIob : Exception;
}
