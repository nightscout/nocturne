using Nocturne.Core.Clinical.Treatments;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Mocks;

namespace Nocturne.Core.Clinical.Tests.Treatments;

/// <summary>Which carbs and which basal each tick of an <see cref="IobCobSeries"/> counts.</summary>
public class IobCobSeriesAgreementTests
{
    private const long Minute = 60 * 1000;
    private const long Hour = 60 * Minute;
    private const long Now = 1_750_000_200_000;

    private static readonly TherapySnapshot Therapy = new(
        dia: 3, carbsPerHour: 30, timezone: null, ccpPercentage: null, ccpTimeshiftMs: 0,
        sensitivityEntries: [new ScheduleEntry { TimeAsSeconds = 0, Value = 50 }],
        carbRatioEntries: [new ScheduleEntry { TimeAsSeconds = 0, Value = 20 }]);

    [Fact]
    public async Task EachTick_CountsTheMealsEatenBeforeIt_HeldBackByTheBolusAndTheTempBasal()
    {
        // The newest meal is listed first.
        List<CarbIntake> meals = [Carbs(Now - 40 * Minute, 30), Carbs(Now - 100 * Minute, 40)];
        List<Bolus> boluses = [new() { Timestamp = At(Now - 100 * Minute), Insulin = 3 }];
        List<TempBasal> temps = [Temp(Now - 130 * Minute, Now - 10 * Minute, rate: 5)];

        var ticks = Series(boluses, meals, temps, Now - 2 * Hour, Now, Now);

        Assert.Equal(13, ticks.Count);
        foreach (var tick in ticks)
        {
            var single = await Cob.CalculateFromTreatmentsAsync(meals, boluses, temps, PumpSuspensions.None, tick.Mills);
            Assert.Equal(single!.Cob, tick.Cob!.Value, 9);
        }

        var withoutTemps = Series(boluses, meals, [], Now - 2 * Hour, Now, Now);
        Assert.True(ticks[^1].Cob > withoutTemps[^1].Cob, "the insulin of the temp basal holds the carbs back");
    }

    [Fact]
    public void ATick_CountsNoCarbsEatenMoreThanSixHoursBeforeIt()
    {
        // 300 g at 30 g/h last over ten hours.
        var ticks = Series([], [Carbs(Now - 7 * Hour, 300)], [], Now - Hour, Now, Now, Hour);

        Assert.Equal([130, 0], ticks.Select(t => Math.Round(t.Cob!.Value, 9)));
    }

    [Fact]
    public void ARunningTempBasal_AddsNoInsulinPastNow()
    {
        var ticks = Series([], [], [Temp(Now - 30 * Minute, end: null, rate: 3)], Now, Now + Hour, Now, 30 * Minute);
        var endedNow = Series([], [], [Temp(Now - 30 * Minute, Now, rate: 3)], Now, Now + Hour, Now, 30 * Minute);

        Assert.Equal(endedNow.Select(t => t.BasalIob), ticks.Select(t => t.BasalIob));
        Assert.True(ticks[0].BasalIob > ticks[^1].BasalIob, "what is on board only decays after now");
    }

    [Fact]
    public void OnlyTheTickThatStartsAtNow_IsLive_NotTheOneThatEndsThere()
    {
        var device = DeviceReadings.Of([SeriesPoints.Aps(At(Now + 2 * Minute), 2.5, 20)], null);

        var ticks = IobCobSeries.Build(
            Iob, Cob, [], [], [], PumpSuspensions.None, new TherapyTimeline([new TherapySegment(Now - Hour, Now + Hour, Therapy)]),
            Scheduled(), device, Now - 3 * Minute, Now, Now, 3 * Minute);

        Assert.Equal([IobCobSource.Calculated, IobCobSource.Device], ticks.Select(t => t.IobSource));
    }

    [Fact]
    public void NoDia_ATempBasalLeavesTheTicksPastItsReachKnown()
    {
        var noDia = new TherapySnapshot(null, null, null, null, 0, null, null);

        var ticks = IobCobSeries.Build(
            Iob, Cob, [], [], [Temp(Now - 8 * Hour, Now - 7 * Hour, rate: 2)], PumpSuspensions.None,
            new TherapyTimeline([new TherapySegment(Now - 24 * Hour, Now + 24 * Hour, noDia)]),
            Scheduled(), null, Now, Now + 2 * Hour, Now, 2 * Hour);

        Assert.Equal([null, 0.0], ticks.Select(t => t.Iob));
    }

    private static readonly IobCalculator Iob = NewIob();
    private static readonly CobCalculator Cob = new(
        Iob,
        Mock.Of<ISensitivityResolver>(r =>
            r.FindSensitivityAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()) == Task.FromResult<double?>(50)),
        Mock.Of<ICarbRatioResolver>(r =>
            r.GetCarbRatioAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()) == Task.FromResult<double?>(20)),
        Mock.Of<ITherapySettingsResolver>(r =>
            r.GetCarbAbsorptionRateAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()) == Task.FromResult<double?>(30)),
        Mock.Of<IApsSnapshotRepository>());

    private static IobCalculator NewIob() => new(
        Mock.Of<ITherapySettingsResolver>(r =>
            r.GetDIAAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()) == Task.FromResult<double?>(3)),
        Mock.Of<ISensitivityResolver>(r =>
            r.FindSensitivityAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()) == Task.FromResult<double?>(50)),
        MockBasalSegments.Flat(1).Object,
        Mock.Of<IApsSnapshotRepository>(),
        Mock.Of<IPumpSnapshotRepository>(),
        MockStateSpans.Empty().Object);

    private static ScheduledBasal Scheduled() =>
        new(MockBasalSegments.Over(Now - 24 * Hour, Now + 24 * Hour, [new ScheduleEntry { TimeAsSeconds = 0, Value = 1 }]), []);

    private static List<IobCobTick> Series(
        List<Bolus> boluses, List<CarbIntake> carbs, List<TempBasal> temps, long from, long to, long now, long interval = 10 * Minute) =>
        IobCobSeries.Build(
            Iob, Cob, boluses, carbs, temps, PumpSuspensions.None,
            new TherapyTimeline([new TherapySegment(Now - 24 * Hour, Now + 24 * Hour, Therapy)]),
            Scheduled(), null, from, to, now, interval);

    private static DateTime At(long mills) => DateTimeOffset.FromUnixTimeMilliseconds(mills).UtcDateTime;

    private static CarbIntake Carbs(long mills, double grams) => new() { Timestamp = At(mills), Carbs = grams };

    private static TempBasal Temp(long start, long? end, double rate) => new()
    {
        StartTimestamp = At(start),
        EndTimestamp = end is { } e ? At(e) : null,
        Rate = rate,
        Origin = TempBasalOrigin.Algorithm,
    };
}
