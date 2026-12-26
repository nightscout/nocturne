using Nocturne.Core.Clinical.Treatments;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Mocks;

namespace Nocturne.Core.Clinical.Tests.Treatments;

/// <summary>Which carbs and which basal each tick of an <see cref="IobCobSeries"/> counts.</summary>
public class IobCobSeriesTickTests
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
            var single = await _cob.CalculateFromTreatmentsAsync(meals, boluses, temps, PumpSuspensions.None, tick.Mills);
            Assert.Equal(single!.Cob, tick.Cob!.Value, 9);
        }

        var withoutTemps = Series(boluses, meals, [], Now - 2 * Hour, Now, Now);
        Assert.True(ticks[^1].Cob > withoutTemps[^1].Cob, "the insulin of the temp basal holds the carbs back");
    }

    /// <summary>
    /// The series keeps the activity of past insulin between its ticks. Each tick must still give what a reading of the
    /// day before it alone gives, also under a DIA so long that hardly any of it may be kept.
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData(22.0)]
    public async Task ADayOfTicks_EachGivesWhatAReadingAloneGives(double? ownDia)
    {
        var context = ownDia is { } dia ? new TreatmentInsulinContext { Dia = dia } : null;
        List<CarbIntake> meals = [.. new[] { 47, 40, 34, 30, 28, 22, 16, 10, 9, 4, 1 }.Select(h => Carbs(Now - h * Hour, 30 + h * 3))];
        List<Bolus> boluses = [.. Enumerable.Range(0, 95).Select(i => new Bolus
        {
            Timestamp = At(Now - i * 30 * Minute), Insulin = i % 9 == 0 ? 6 : 0.4, InsulinContext = context,
        })];
        List<TempBasal> temps = [.. Enumerable.Range(1, 40).Select(i => Temp(Now - i * Hour, Now - i * Hour + 40 * Minute, rate: i % 4))];

        foreach (var tick in Series(boluses, meals, temps, Now - 23 * Hour, Now, Now, 20 * Minute))
        {
            var from = tick.Mills - 24 * Hour;
            var alone = await _cob.CalculateFromTreatmentsAsync(
                [.. meals.Where(m => m.Mills >= from)], [.. boluses.Where(b => b.Mills >= from && b.Mills <= tick.Mills)],
                [.. temps.Where(t => t.EndMills > from && t.StartMills <= tick.Mills)], PumpSuspensions.None, tick.Mills);
            Assert.Equal(alone!.Cob, tick.Cob!.Value, 9);
        }
    }

    [Fact]
    public void ALongerActionTimeThatEndedBeforeTheFirstTick_ChangesNoLaterTick()
    {
        var first = Now - 23 * Hour;
        var longer = new TherapySnapshot(14, 30, null, null, 0, [new ScheduleEntry { TimeAsSeconds = 0, Value = 50 }],
            [new ScheduleEntry { TimeAsSeconds = 0, Value = 20 }]);
        var timeline = new TherapyTimeline(
            [new TherapySegment(Now - 48 * Hour, first - 5 * Minute, longer), new TherapySegment(first - 5 * Minute, Now + 24 * Hour, Therapy)]);
        // The oldest meal ends hours later, and a bolus leaves the look-back while it is still in it. The delay is in whole
        // minutes, so the doses are large.
        List<CarbIntake> meals = [.. Enumerable.Range(18, 28).Select(h => Carbs(Now - h * Hour, 200))];
        List<Bolus> boluses = [.. Enumerable.Range(18, 29).Select(h => new Bolus { Timestamp = At(Now - h * Hour - 30 * Minute), Insulin = 20 })];

        foreach (var tick in IobCobSeries.Build(
                     _iob, _cob, boluses, meals, [], PumpSuspensions.None, timeline, Scheduled(), null, first, Now, Now, 20 * Minute))
        {
            var alone = _cob.FromCarbIntakes(
                [.. meals.Where(c => c.Mills >= tick.Mills - 24 * Hour && c.Mills <= tick.Mills)],
                [.. boluses.Where(b => b.Mills >= tick.Mills - 24 * Hour && b.Mills <= tick.Mills)],
                null, timeline, (_, _) => null, tick.Mills);
            Assert.Equal(alone?.Cob ?? 0, tick.Cob!.Value, 9);
        }
    }

    [Fact]
    public void ATick_CountsNoCarbsEatenMoreThanADayBeforeIt()
    {
        // 900 g at 30 g/h last over thirty hours.
        var ticks = Series([], [Carbs(Now - 25 * Hour, 900)], [], Now - Hour, Now, Now, Hour);

        Assert.Equal([190, 0], ticks.Select(t => Math.Round(t.Cob!.Value, 9)));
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
            _iob, _cob, [], [], [], PumpSuspensions.None, new TherapyTimeline([new TherapySegment(Now - Hour, Now + Hour, Therapy)]),
            Scheduled(), device, Now - 3 * Minute, Now, Now, 3 * Minute);

        Assert.Equal([IobCobSource.Calculated, IobCobSource.Device], ticks.Select(t => t.IobSource));
    }

    [Fact]
    public void NoDia_ATempBasalLeavesTheTicksPastItsReachKnown()
    {
        var noDia = new TherapySnapshot(null, null, null, null, 0, null, null);

        var ticks = IobCobSeries.Build(
            _iob, _cob, [], [], [Temp(Now - 8 * Hour, Now - 7 * Hour, rate: 2)], PumpSuspensions.None,
            new TherapyTimeline([new TherapySegment(Now - 24 * Hour, Now + 24 * Hour, noDia)]),
            Scheduled(), null, Now, Now + 2 * Hour, Now, 2 * Hour);

        Assert.Equal([null, 0.0], ticks.Select(t => t.Iob));
    }

    [Fact]
    public void ATickBeforeAProfileSwitch_ReadsTheActionTimeInForceAtTheTick()
    {
        var longer = new TherapySnapshot(5, 30, null, null, 0, null, null);
        List<Bolus> boluses = [new() { Timestamp = At(Now - 2 * Hour), Insulin = 6 }];

        var ticks = IobCobSeries.Build(
            _iob, _cob, boluses, [], [], PumpSuspensions.None,
            new TherapyTimeline([new TherapySegment(Now - 24 * Hour, Now, Therapy), new TherapySegment(Now, Now + Hour, longer)]),
            Scheduled(), null, Now - 10 * Minute, Now, Now, 10 * Minute);

        Assert.Equal(_iob.FromBoluses(boluses, Therapy, Now - 10 * Minute, Now - 10 * Minute).Iob, ticks[0].Iob);
        Assert.Equal(_iob.FromBoluses(boluses, longer, Now, Now).Iob, ticks[1].Iob);
        Assert.True(ticks[1].Iob > ticks[0].Iob);
    }

    [Fact]
    public async Task ATempBasal_IsOnBoardUntilTheActionTimeAfterItsLastInsulin()
    {
        // 4 U/h above the schedule for two hours, ended 20 minutes short of the action time ago.
        List<TempBasal> temps = [Temp(Now - 280 * Minute, Now - 160 * Minute, rate: 5)];

        var tick = Series([], [], temps, Now, Now, Now).Single();
        var single = await _iob.CalculateFromTreatmentsAsync([], temps, PumpSuspensions.None, Now);

        Assert.Equal(single.BasalIob, tick.BasalIob);
        Assert.True(tick.BasalIob > 0);
    }

    private readonly IobCalculator _iob = NewIob();
    private readonly CobCalculator _cob = new(
        NewIob(),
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
        new(MockBasalSegments.Over(Now - 48 * Hour, Now + 24 * Hour, [new ScheduleEntry { TimeAsSeconds = 0, Value = 1 }]), []);

    private List<IobCobTick> Series(
        List<Bolus> boluses, List<CarbIntake> carbs, List<TempBasal> temps, long from, long to, long now, long interval = 10 * Minute) =>
        IobCobSeries.Build(
            _iob, _cob, boluses, carbs, temps, PumpSuspensions.None,
            new TherapyTimeline([new TherapySegment(Now - 48 * Hour, Now + 24 * Hour, Therapy)]),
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
