using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Glucose;
using Nocturne.API.Services.Platform;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Projections;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.Glucose;

/// <summary>
/// With two CGMs worn, the forecast is made from the one the current number and the alerts read: the primary while it
/// sends.
/// </summary>
public class PredictionPrimaryCgmTests
{
    /// <summary>One minute into a five-minute bucket, so a reading of a minute ago can be alone in it.</summary>
    private static readonly DateTime Now = new(2026, 12, 21, 12, 1, 0, DateTimeKind.Utc);

    private static readonly Guid Dexcom = Guid.NewGuid();
    private static readonly Guid Libre = Guid.NewGuid();

    /// <summary>
    /// A level 100 on the Dexcom and a level 80 on the Libre: a rule on a forecast 15 below the latest glucose has no
    /// fall to alert on.
    /// </summary>
    [Fact]
    public async Task WhileThePrimarySends_TheForecastStartsFromIt_AndNotFromTheStepToTheOtherCgm()
    {
        SensorGlucose[] stored = [.. Every5Minutes(Dexcom, 100, newestMinutesAgo: 3), .. Every5Minutes(Libre, 80, newestMinutesAgo: 1)];

        var (forecast, latest) = await ForecastAsync(Dexcom, stored);
        (forecast.CurrentBg, forecast.Delta).Should().Be((100, 0));
        latest!.Mgdl.Should().Be(100, "alerts compare the forecast with this reading");

        var (unnamed, _) = await ForecastAsync(primary: null, stored);
        (unnamed.CurrentBg, unnamed.Delta).Should().Be((80, -14.29), "with none named it starts from the newest reading of any CGM");
    }

    [Fact]
    public async Task AFallOfThePrimary_IsForecast_WhenTheOtherCgmIsLevel()
    {
        var falling = Enumerable.Range(0, 12).Select(i => Reading(Dexcom, 100 + 10 * i, 3 + 5 * i));

        var (forecast, _) = await ForecastAsync(Dexcom, [.. falling, .. Every5Minutes(Libre, 120, newestMinutesAgo: 1)]);

        (forecast.CurrentBg, forecast.Delta).Should().Be((100, -10));
    }

    [Theory]
    [InlineData(12, 100)]
    [InlineData(12.001, 80)]
    public async Task OnceThePrimaryIsSilentForTwelveMinutes_TheForecastFollowsTheCurrentNumber(double silentMinutes, double startsFrom)
    {
        SensorGlucose[] stored = [.. Every5Minutes(Dexcom, 100, silentMinutes), .. Every5Minutes(Libre, 80, newestMinutesAgo: 1)];

        var (forecast, latest) = await ForecastAsync(Dexcom, stored);
        var (replayed, _) = await ForecastAsync(Dexcom, stored, asOf: true);

        forecast.CurrentBg.Should().Be(startsFrom);
        replayed.CurrentBg.Should().Be(startsFrom);
        latest!.Mgdl.Should().Be(startsFrom);
    }

    /// <summary>A reading with no value does not count as sending, and is not what the forecast starts from.</summary>
    [Theory]
    [InlineData(8, 100)]
    [InlineData(13, 80)]
    public async Task AnErrorOfThePrimary_LeavesItsLastValueInUseForTwelveMinutes(double lastValueMinutesAgo, double startsFrom)
    {
        var (forecast, latest) = await ForecastAsync(Dexcom,
        [
            Reading(Dexcom, 0, 2), .. Every5Minutes(Dexcom, 100, lastValueMinutesAgo), .. Every5Minutes(Libre, 80, newestMinutesAgo: 1),
        ]);

        forecast.CurrentBg.Should().Be(startsFrom);
        latest!.Mgdl.Should().Be(startsFrom);
    }

    /// <summary>The current number is that code, so the forecast does not move to the other CGM either.</summary>
    [Fact]
    public async Task AnErrorCodeAboveZero_KeepsTheForecastOnThePrimary()
    {
        var code = Reading(Dexcom, 10, 2);
        var libre = Every5Minutes(Libre, 80, newestMinutesAgo: 1).ToList();

        var (forecast, latest) = await ForecastAsync(Dexcom, [code, .. Every5Minutes(Dexcom, 100, 7), .. libre]);
        (forecast.CurrentBg, latest!.Mgdl).Should().Be((100, 10));

        await ((Func<Task>)(() => ForecastAsync(Dexcom, [code, .. Every5Minutes(Dexcom, 100, 13), .. libre])))
            .Should().ThrowAsync<NoForecastToGiveException>();
    }

    /// <summary>
    /// An alert judges the forecast against the reading its context selected a moment before. The primary falling silent
    /// in between, or a reading replay finds stored later, does not put a second sensor on the other side.
    /// </summary>
    [Theory]
    [InlineData(false, 12.0, 12.001)]
    [InlineData(true, 3.0, 3.0)]
    public async Task AForecastForACaller_IsOfTheCgmItsReadingIsOf(bool readsTheOther, double measuredAgo, double silentMinutes)
    {
        SensorGlucose[] stored = [.. Every5Minutes(Dexcom, 100, silentMinutes), .. Every5Minutes(Libre, 80, newestMinutesAgo: 1)];
        foreach (var reading in stored)
            reading.CreatedAt = Now;
        var latest = readsTheOther ? Reading(Libre, 80, 1) : Reading(Dexcom, 100, measuredAgo);

        var forecast = await Service(Dexcom, stored).GetPredictionsAsync(latest: latest);

        forecast.CurrentBg.Should().Be(latest.Mgdl);
    }

    /// <summary>Two apps upload the primary: the one whose reading is the newest may have sent only that one.</summary>
    [Fact]
    public async Task EveryUploaderOfThePrimary_CountsForTheChangeAndTheCarbs()
    {
        var newest = Reading(Dexcom, 100, 1);
        newest.DataSource = DataSources.NightscoutConnector;
        var service = Service(Dexcom,
            [newest, .. Every5Minutes(Dexcom, 105, 6, count: 60), .. Every5Minutes(Libre, 80, newestMinutesAgo: 2)],
            mealMinutesAgo: 180);

        var forecast = await service.GetPredictionsAsync();

        (forecast.CurrentBg, forecast.Delta).Should().Be((100, -5));
        forecast.Cob.Should().NotBeNull();
    }

    /// <summary>Its first reading after a gap has no change of its own, and the step from the other CGM is not one.</summary>
    [Fact]
    public async Task ThePrimarysFirstReadingAfterAGap_GivesNoForecast_AndItsSecondDoes()
    {
        SensorGlucose[] stored = [Reading(Dexcom, 100, 1), .. Every5Minutes(Dexcom, 100, 40), .. Every5Minutes(Libre, 80, newestMinutesAgo: 2)];

        await ((Func<Task>)(() => ForecastAsync(Dexcom, stored))).Should().ThrowAsync<NoForecastToGiveException>();

        var (forecast, _) = await ForecastAsync(Dexcom, [.. stored, Reading(Dexcom, 104, 6)]);
        (forecast.CurrentBg, forecast.Delta).Should().Be((100, -4));
    }

    [Fact]
    public async Task CarbsAreFollowedOnThePrimaryAlone_BackToBeforeTheMeal()
    {
        var service = Service(Dexcom,
            [.. Every5Minutes(Dexcom, 100, 3, count: 60), .. Every5Minutes(Libre, 80, newestMinutesAgo: 1, count: 60)],
            mealMinutesAgo: 180);

        await service.GetPredictionsAsync();

        service.CobReadings.Should().NotBeEmpty().And.OnlyContain(r => r.Sgv == 100);
        service.CobReadings!.Min(r => r.Date).Should().BeLessThan(Now.AddMinutes(-180).ToMills());
    }

    /// <summary>
    /// A clock running ahead: the current number is that reading, and the forecast waits for its time to come. Where it
    /// is the first after a gap, the other CGM does not step in.
    /// </summary>
    [Fact]
    public async Task AReadingOfThePrimaryDatedAhead_KeepsTheForecastOnThePrimary()
    {
        var ahead = Reading(Dexcom, 104, -2);
        var libre = Every5Minutes(Libre, 80, newestMinutesAgo: 1).ToList();

        var (forecast, _) = await ForecastAsync(Dexcom, [ahead, .. Every5Minutes(Dexcom, 100, 3), .. libre]);
        forecast.CurrentBg.Should().Be(100);

        await ((Func<Task>)(() => ForecastAsync(Dexcom, [ahead, .. Every5Minutes(Dexcom, 100, 13), .. libre])))
            .Should().ThrowAsync<NoForecastToGiveException>();
    }

    [Fact]
    public async Task AsOfAPastTime_AReadingThePrimarySentLater_DoesNotShowThatItWasSending()
    {
        var (forecast, _) = await ForecastAsync(Dexcom,
            [Reading(Dexcom, 104, -2), .. Every5Minutes(Dexcom, 100, 13), .. Every5Minutes(Libre, 80, newestMinutesAgo: 1)],
            asOf: true);

        forecast.CurrentBg.Should().Be(80);
    }

    [Fact]
    public async Task AStandInOfTheOtherCgm_DoesNotMakeThePrimarysForecastAnEstimate()
    {
        var low = Reading(Libre, 40, 1);
        low.OutsideSensorRange = SensorRangeSide.Below;
        var ownLow = Reading(Dexcom, 40, 3);
        ownLow.OutsideSensorRange = SensorRangeSide.Below;

        (await ForecastAsync(Dexcom, [.. Every5Minutes(Dexcom, 100, 3), low])).Forecast.IsEstimate.Should().BeFalse();
        (await ForecastAsync(Dexcom, [ownLow, .. Every5Minutes(Dexcom, 100, 8)])).Forecast.IsEstimate.Should().BeTrue();
    }

    private static SensorGlucose Reading(Guid device, double mgdl, double minutesAgo) => new()
    {
        Id = Guid.NewGuid(),
        PatientDeviceId = device,
        DataSource = device == Dexcom ? DataSources.DexcomConnector : DataSources.LibreConnector,
        Mgdl = mgdl,
        Timestamp = Now.AddMinutes(-minutesAgo),
        CreatedAt = Now.AddMinutes(-minutesAgo),
    };

    private static IEnumerable<SensorGlucose> Every5Minutes(Guid device, double mgdl, double newestMinutesAgo, int count = 12) =>
        Enumerable.Range(0, count).Select(i => Reading(device, mgdl, newestMinutesAgo + 5 * i));

    private static async Task<(GlucosePredictionResponse Forecast, SensorGlucose? Latest)> ForecastAsync(
        Guid? primary, SensorGlucose[] stored, bool asOf = false)
    {
        var forecast = await Service(primary, stored).GetPredictionsAsync(asOf: asOf ? new DateTimeOffset(Now) : null);
        var alerts = await AlertReadings.SelectAsync(Canonical(primary, stored), Now, CancellationToken.None);
        return (forecast, alerts.Selected);
    }

    /// <summary>The canonical stream of the stored readings, the Dexcom ranked first as naming it ranks it.</summary>
    private static IEnumerable<SensorGlucose> CanonicalOf(SensorGlucose[] stored) =>
        CanonicalGlucoseStream.Select(stored,
        [
            new PatientDevice { Id = Dexcom, DeviceCategory = DeviceCategory.CGM, IsCurrent = true, Rank = 0 },
            new PatientDevice { Id = Libre, DeviceCategory = DeviceCategory.CGM, IsCurrent = true, Rank = 1 },
        ]);

    private static CanonicalGlucoseService Canonical(Guid? primary, SensorGlucose[] stored)
    {
        var repo = new Mock<ISensorGlucoseRepository>();
        repo.Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), true, It.IsAny<DateTime?>(), It.IsAny<Guid?>(),
                It.IsAny<CancellationToken>(), It.IsAny<Guid?>(), It.IsAny<GlucoseStreams>()))
            .ReturnsAsync((DateTime? _, DateTime? to, string? _, string? _, int limit, int _, bool _,
                    DateTime? _, Guid? _, CancellationToken _, Guid? _, GlucoseStreams _) =>
                CanonicalOf(stored).Where(r => to is null || r.Timestamp <= to).OrderByDescending(r => r.Timestamp).Take(limit).ToList());
        repo.Setup(r => r.GetLatestUsableOfDeviceAsync(
                It.IsAny<Guid>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid device, DateTime from, DateTime to, string? _, CancellationToken _) => stored
                .Where(r => r.PatientDeviceId == device && r.HasUsableValue() && r.Timestamp >= from && r.Timestamp <= to)
                .MaxBy(r => r.Timestamp));
        repo.Setup(r => r.GetUsableOfDeviceAsync(
                It.IsAny<Guid>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid device, DateTime from, DateTime to, string? _, CancellationToken _) => stored
                .Where(r => r.PatientDeviceId == device && r.HasUsableValue() && r.Timestamp >= from && r.Timestamp <= to)
                .OrderByDescending(r => r.Timestamp).ToList());
        return new CanonicalGlucoseService(
            repo.Object,
            new DemoReadScope(
                Mock.Of<IDemoModeService>(d => !d.IsEnabled),
                new SettableTenantAccessor(new TenantContext(Guid.NewGuid(), "t", "T", true, false))),
            Named(primary),
            new FakeTimeProvider(new DateTimeOffset(Now)));
    }

    private static IPrimaryCgm Named(Guid? primary) =>
        Mock.Of<IPrimaryCgm>(p => p.InUseAsync(It.IsAny<CancellationToken>()) == Task.FromResult(primary));

    private static PredictionServiceTests.TestablePredictionService Service(
        Guid? primary, SensorGlucose[] stored, double? mealMinutesAgo = null)
    {
        var entries = new Mock<IEntryService>();
        entries.Setup(e => e.QueryEntriesAsync(It.IsAny<EntryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((EntryQuery query, CancellationToken _) => CanonicalOf(stored)
                .Select(EntryProjection.FromSensorGlucose)
                .Where(e => e.Mills >= query.FromMills && e.Mills <= query.ToMills)
                .OrderByDescending(e => e.Mills).ToList());
        IReadOnlyList<Treatment> meals = mealMinutesAgo is { } ago
            ? [new Treatment { EventType = TreatmentTypes.CarbCorrection, Carbs = 40, Mills = Now.AddMinutes(-ago).ToMills() }]
            : [];
        return new PredictionServiceTests.TestablePredictionService(
            entries.Object,
            Canonical(primary, stored),
            Named(primary),
            Mock.Of<ITreatmentService>(t =>
                t.GetTreatmentsByRangeAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CancellationToken>()) == Task.FromResult(meals)),
            PredictionServiceTests.Delivered(),
            PredictionServiceTests.Calculator(null),
            Mock.Of<IBasalRateResolver>(),
            Mock.Of<ISensitivityResolver>(s =>
                s.FindSensitivityAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()) == Task.FromResult<double?>(45)),
            Mock.Of<ICarbRatioResolver>(c =>
                c.GetCarbRatioAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()) == Task.FromResult<double?>(10)),
            PredictionServiceTests.TargetsSet(),
            PredictionServiceTests.SettingsWithDia().Object,
            Mock.Of<IPatientInsulinRepository>(),
            new FakeTimeProvider(new DateTimeOffset(Now)),
            NullLogger<PredictionService>.Instance)
        {
            Version = "test",
            RunThrough = true,
        };
    }
}
