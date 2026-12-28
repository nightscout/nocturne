using Nocturne.Core.Clinical.Treatments;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.Basal;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Mocks;

namespace Nocturne.Core.Clinical.Tests.Treatments;

/// <summary>
/// <see cref="IobCobSeries"/> over the real <see cref="IobCalculator"/>. Its resolvers and the COB
/// calculator are strict mocks with nothing set up, so a tick that reaches past the timeline throws.
/// </summary>
public class IobCobSeriesTests
{
    private const long Minute = 60 * 1000;
    private const long Now = 1_750_000_200_000;

    private static readonly IobCalculator Calculator = new(
        new Mock<ITherapySettingsResolver>(MockBehavior.Strict).Object,
        new Mock<ISensitivityResolver>(MockBehavior.Strict).Object,
        new Mock<IBasalSegmentService>(MockBehavior.Strict).Object,
        new Mock<IApsSnapshotRepository>(MockBehavior.Strict).Object,
        new Mock<IPumpSnapshotRepository>(MockBehavior.Strict).Object,
        new Mock<IStateSpanRepository>(MockBehavior.Strict).Object);

    private const long TimelineStart = Now - 24 * 60 * Minute;

    private static TherapyTimeline Timeline() =>
        new([new TherapySegment(TimelineStart, Now + 1, new TherapySnapshot(
            dia: 3.0,
            carbsPerHour: 30.0,
            timezone: null,
            ccpPercentage: null,
            ccpTimeshiftMs: 0,
            sensitivityEntries: [new ScheduleEntry { TimeAsSeconds = 0, Value = 95.0 }],
            carbRatioEntries: null))]);

    private static ScheduledBasal Flat(double basalRate) =>
        new(MockBasalSegments.Over(TimelineStart, Now + 1, [new ScheduleEntry { TimeAsSeconds = 0, Value = basalRate }]), []);

    private static TempBasal Temp(long start, long? end, double rate, TempBasalOrigin origin = TempBasalOrigin.Algorithm) => new()
    {
        StartTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(start).UtcDateTime,
        EndTimestamp = end is { } e ? DateTimeOffset.FromUnixTimeMilliseconds(e).UtcDateTime : null,
        Rate = rate,
        Origin = origin,
    };

    private static IobCobTick TickAtNow(IEnumerable<Bolus> boluses, IEnumerable<TempBasal> temps, ScheduledBasal scheduled) =>
        IobCobSeries.Build(
                Calculator, new Mock<ICobCalculator>(MockBehavior.Strict).Object, boluses, [], temps, PumpSuspensions.None, Timeline(), scheduled, null,
                Now, Now, Now, 5 * Minute)
            .Single();

    [Fact]
    public void SuspendStartedBeforeDiaButStillRunning_CountsIt()
    {
        // Suspended 4 h ago on a 1 U/h schedule and still running at the tick. With DIA 3 h the 35 chunks
        // from 5 to 175 minutes old are on the curve, each -1/12 U: before the 75 min peak
        // sum (1 - 0.001852 k(k+1)) for k = 1..14 = 11.92576, after it
        // sum (0.001323 x^2 - 0.054233 x + 0.55556) for x = 0..20 = 4.07484, so -16.0006 / 12 = -1.333.
        var tick = TickAtNow([], [Temp(Now - 240 * Minute, end: null, rate: 0, TempBasalOrigin.Suspended)], Flat(1.0));

        Assert.Equal(-1.333, tick.Iob!.Value, 9);
        Assert.Equal(-1.333, tick.BasalIob);
    }

    [Fact]
    public void ScheduleChangeBetweenChunks_ReadsEachChunksSegment()
    {
        // 1 U/h for 30 minutes. The schedule is 2 U/h until 20 minutes ago and 1 U/h after, so only the
        // chunks 30 and 25 minutes old withhold 1/12 U: -(0.922216 + 0.94444) / 12 = -0.155555. Read at
        // the tick, every chunk is at the schedule and the tick is 0.
        var switchAt = Now - 20 * Minute;
        var scheduled = new ScheduledBasal(
        [
            new BasalSegment(TimelineStart, switchAt, 2.0, 2.0, "Default"),
            new BasalSegment(switchAt, Now + 1, 1.0, 1.0, "Default"),
        ], []);

        var tick = TickAtNow([], [Temp(Now - 30 * Minute, Now, rate: 1.0)], scheduled);

        Assert.Equal(-0.156, tick.Iob!.Value, 9);
    }

    [Fact]
    public void TickCanBeNegative_WhenASuspendOutweighsBoluses()
    {
        // A 0.5 U bolus 30 minutes ago keeps 0.5 * 0.922216 = 0.461108. A suspend over the same 30
        // minutes on a 1 U/h schedule withholds -5.792576 / 12 = -0.482715. The tick is
        // 0.461 - 0.483 = -0.022.
        var bolus = new Bolus { Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(Now - 30 * Minute).UtcDateTime, Insulin = 0.5 };

        var tick = TickAtNow([bolus], [Temp(Now - 30 * Minute, Now, rate: 0, TempBasalOrigin.Suspended)], Flat(1.0));

        Assert.Equal(0.461, tick.BolusIob);
        Assert.Equal(-0.483, tick.BasalIob);
        Assert.Equal(-0.022, tick.Iob!.Value, 9);
        Assert.Equal(IobCobSource.Calculated, tick.IobSource);
    }

    private static List<IobCobTick> TwoTicks(DeviceReadings device, long nowMills) =>
        IobCobSeries.Build(
            Calculator, new Mock<ICobCalculator>(MockBehavior.Strict).Object, [], [], null, PumpSuspensions.None, Timeline(), Flat(1.0), device,
            Now - 5 * Minute, Now, nowMills, 5 * Minute);

    private static DateTime At(long minutesFromNow) =>
        DateTimeOffset.FromUnixTimeMilliseconds(Now + minutesFromNow * Minute).UtcDateTime;

    [Fact]
    public void OnlyTheTickHoldingNow_TakesASnapshotStampedAfterIt()
    {
        // Now is a minute after the last tick. A snapshot stamped three minutes after it is that
        // tick's device clock running ahead; for the tick five minutes earlier it is later data.
        var device = DeviceReadings.Of([SeriesPoints.Aps(At(3), 2.5, 20)], null);

        var ticks = TwoTicks(device, nowMills: Now + Minute);

        Assert.Equal((0.0, IobCobSource.Calculated), (ticks[0].Iob, ticks[0].IobSource));
        Assert.Equal((2.5, IobCobSource.Device), (ticks[1].Iob, ticks[1].IobSource));
        Assert.Equal((20.0, IobCobSource.Device), (ticks[1].Cob, ticks[1].CobSource));
    }

    [Fact]
    public void APastTick_TakesNoSnapshotStampedAfterIt()
    {
        var device = DeviceReadings.Of([SeriesPoints.Aps(At(3), 2.5, 20)], null);

        var ticks = TwoTicks(device, nowMills: Now + 60 * Minute);

        Assert.All(ticks, tick => Assert.Equal(IobCobSource.Calculated, tick.IobSource));
    }

    [Fact]
    public void ATick_TakesIobFromThePumpAndCobFromTheAps_WhenTheApsReportsNoIob()
    {
        var device = DeviceReadings.Of([SeriesPoints.Aps(At(-2), null, 15)], [SeriesPoints.Pump(At(-1), 0.9)]);

        var tick = TwoTicks(device, nowMills: Now + 60 * Minute)[1];

        Assert.Equal((0.9, IobCobSource.Device), (tick.Iob, tick.IobSource));
        Assert.Equal((15.0, IobCobSource.Device), (tick.Cob, tick.CobSource));
        Assert.Null(tick.BolusIob);
    }

    [Fact]
    public void ATick_TakesTheDeviceIobWithTheLatestIobTime_NotTheLatestStatus()
    {
        ApsSnapshot Status(long statusMinutes, long iobMinutes, double iob) => new()
        {
            Timestamp = At(statusMinutes),
            AidAlgorithm = AidAlgorithm.Loop,
            Iob = iob,
            LoopJson = $$$"""{"iob":{"timestamp":"{{{At(iobMinutes):O}}}"}}""",
        };
        var device = DeviceReadings.Of([.. new[] { Status(-1, -8, 1.1), Status(-5, -5, 2.2) }.Select(ApsStoredColumns.IobCobPoint)], null);

        var tick = TwoTicks(device, nowMills: Now + 60 * Minute)[1];

        Assert.Equal((2.2, IobCobSource.Device), (tick.Iob, tick.IobSource));
    }

    [Fact]
    public void ABolusWithItsOwnLongerDia_IsInTheSeriesForAsLongAsTheSingleTickCountsIt()
    {
        var bolus = new Bolus
        {
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(Now - 6 * 60 * Minute).UtcDateTime,
            Insulin = 4,
            InsulinContext = new TreatmentInsulinContext { Dia = 7, Peak = 75 },
        };
        var tick = TickAtNow([bolus], [], Flat(1.0));

        var single = Calculator.CalcBolus(bolus, Timeline().SnapshotAt(Now), Now).Value().IobContrib;
        Assert.True(single > 0);
        Assert.Equal(single, tick.BolusIob!.Value, 3);
    }

    [Fact]
    public void ABolusWithItsOwnPeak_AgreesWithTheSingleTickAtEveryTick()
    {
        // Its record DIA is 3 h, but its curve runs for 5 h, so the window must too.
        var bolus = new Bolus
        {
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(Now - 330 * Minute).UtcDateTime,
            Insulin = 4,
            InsulinContext = new TreatmentInsulinContext { Dia = 3, Peak = 55 },
        };
        var timeline = Timeline();

        var ticks = IobCobSeries.Build(
            Calculator, new Mock<ICobCalculator>(MockBehavior.Strict).Object, [bolus], [], [], PumpSuspensions.None, timeline,
            Flat(1.0), null, Now - 330 * Minute, Now, Now, 5 * Minute);

        Assert.Contains(ticks, tick => tick.Mills == Now - 60 * Minute && tick.BolusIob > 0);
        Assert.All(ticks, tick => Assert.Equal(
            Math.Round(Calculator.CalcBolus(bolus, timeline.SnapshotAt(tick.Mills), tick.Mills).Value().IobContrib, 3),
            tick.BolusIob!.Value,
            9));
    }

    [Fact]
    public void ATempBasalWithItsOwnLongerDia_IsInTheSeriesWhileItsInsulinIsOnBoard()
    {
        var temp = Temp(Now - 380 * Minute, Now - 350 * Minute, rate: 3);
        temp.InsulinContext = new TreatmentInsulinContext { Dia = 7, Peak = 75 };

        var tick = TickAtNow([], [temp], Flat(1.0));

        Assert.True(tick.BasalIob > 0);
    }

    private static TherapyTimeline TimelineWithoutDia() =>
        new([new TherapySegment(TimelineStart, Now + 1, new TherapySnapshot(
            dia: null,
            carbsPerHour: 30.0,
            timezone: null,
            ccpPercentage: null,
            ccpTimeshiftMs: 0,
            sensitivityEntries: [new ScheduleEntry { TimeAsSeconds = 0, Value = 95.0 }],
            carbRatioEntries: null))]);

    private static Bolus BolusAt(long mills, TreatmentInsulinContext? context = null) => new()
    {
        Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(mills).UtcDateTime,
        Insulin = 1,
        InsulinContext = context,
    };

    [Fact]
    public void NoDia_ABolusWithoutACurve_MakesEveryTickItCanReachUnknown()
    {
        // With no DIA its reach is the look-back the live reader reads it over.
        var ticks = IobCobSeries.Build(
            Calculator, new Mock<ICobCalculator>(MockBehavior.Strict).Object, [BolusAt(Now - 7 * 60 * Minute)], [], [],
            PumpSuspensions.None, TimelineWithoutDia(), Flat(1.0), null, Now - 8 * 60 * Minute, Now, Now, 60 * Minute);

        Assert.Equal(0.0, ticks[0].Iob);
        Assert.All(ticks.Skip(1), tick =>
        {
            Assert.Null(tick.Iob);
            Assert.Null(tick.BolusIob);
            Assert.Equal(IobCobSource.Calculated, tick.IobSource);
        });
    }

    [Fact]
    public void NoDia_ABolusWithoutACurve_LeavesATickPastItsReachKnown()
    {
        var ticks = IobCobSeries.Build(
            Calculator, new Mock<ICobCalculator>(MockBehavior.Strict).Object, [BolusAt(Now - 10 * 60 * Minute)], [], [],
            PumpSuspensions.None, TimelineWithoutDia(), Flat(1.0), null, Now - 60 * Minute, Now, Now, 60 * Minute);

        Assert.All(ticks, tick => Assert.Equal(0.0, tick.Iob));
    }

    [Fact]
    public void NoDia_ABolusWithItsOwnCurve_IsKnownAtEveryTick()
    {
        var bolus = BolusAt(Now - 60 * Minute, new TreatmentInsulinContext { Dia = 5, Peak = 55 });

        var withoutDia = IobCobSeries.Build(
            Calculator, new Mock<ICobCalculator>(MockBehavior.Strict).Object, [bolus], [], [], PumpSuspensions.None,
            TimelineWithoutDia(), Flat(1.0), null, Now - 120 * Minute, Now, Now, 5 * Minute);
        var withDia = IobCobSeries.Build(
            Calculator, new Mock<ICobCalculator>(MockBehavior.Strict).Object, [bolus], [], [], PumpSuspensions.None,
            Timeline(), Flat(1.0), null, Now - 120 * Minute, Now, Now, 5 * Minute);

        Assert.Equal(withDia.Select(t => t.Iob), withoutDia.Select(t => t.Iob));
        Assert.True(withoutDia[^1].Iob > 0);
    }

    private static TherapySnapshot SnapshotWithDia(double? dia) => new(
        dia: dia,
        carbsPerHour: 30.0,
        timezone: null,
        ccpPercentage: null,
        ccpTimeshiftMs: 0,
        sensitivityEntries: [new ScheduleEntry { TimeAsSeconds = 0, Value = 95.0 }],
        carbRatioEntries: null);

    private static TherapyTimeline ChangingAt(long mills, double? before, double? after) =>
        new([
            new TherapySegment(TimelineStart, mills, SnapshotWithDia(before)),
            new TherapySegment(mills, Now + 1, SnapshotWithDia(after)),
        ]);

    [Fact]
    public void AnEarlierTicksLongerDia_ReachesABolusTheDiaAtTheEndDoesNot()
    {
        var timeline = ChangingAt(Now - 2 * 60 * Minute, before: 6, after: 3);
        var bolus = BolusAt(Now - 8 * 60 * Minute);

        var ticks = IobCobSeries.Build(
            Calculator, new Mock<ICobCalculator>(MockBehavior.Strict).Object, [bolus], [], [], PumpSuspensions.None,
            timeline, Flat(1.0), null, Now - 4 * 60 * Minute, Now, Now, 60 * Minute);

        var first = ticks[0];
        var expected = Calculator.CalcBolus(bolus, timeline.SnapshotAt(first.Mills), first.Mills).Value().IobContrib;
        Assert.True(expected > 0);
        Assert.Equal(Math.Round(expected, 3), first.Iob!.Value, 9);
        Assert.Equal(0.0, ticks[^1].Iob);
    }

    [Fact]
    public void ASegmentStartingAtTheLastTick_GovernsIt()
    {
        var timeline = ChangingAt(Now, before: 3, after: null);

        var ticks = IobCobSeries.Build(
            Calculator, new Mock<ICobCalculator>(MockBehavior.Strict).Object, [BolusAt(Now - 5 * 60 * Minute)], [], [],
            PumpSuspensions.None, timeline, Flat(1.0), null, Now - 60 * Minute, Now, Now, 60 * Minute);

        Assert.Null(ticks[^1].Iob);
    }

    [Fact]
    public void ADiaOverTheActingLookback_ReachesABolusPastIt()
    {
        var timeline = new TherapyTimeline([new TherapySegment(TimelineStart, Now + 1, SnapshotWithDia(10))]);
        var bolus = BolusAt(Now - 8 * 60 * Minute - 30 * Minute);

        var tick = IobCobSeries.Build(
                Calculator, new Mock<ICobCalculator>(MockBehavior.Strict).Object, [bolus], [], [], PumpSuspensions.None,
                timeline, Flat(1.0), null, Now, Now, Now, 5 * Minute)
            .Single();

        var expected = Calculator.CalcBolus(bolus, timeline.SnapshotAt(Now), Now).Value().IobContrib;
        Assert.True(expected > 0);
        Assert.Equal(Math.Round(expected, 3), tick.Iob!.Value, 9);
    }

    [Fact]
    public void WhenNoSegmentOverlapsTheRange_TheLastSegmentsDiaSizesTheLookback()
    {
        var rangeStart = Now - 60 * Minute;
        var timeline = new TherapyTimeline([new TherapySegment(TimelineStart, rangeStart, SnapshotWithDia(10))]);
        var bolus = BolusAt(Now - 8 * 60 * Minute - 30 * Minute);

        var tick = IobCobSeries.Build(
                Calculator, new Mock<ICobCalculator>(MockBehavior.Strict).Object, [bolus], [], [], PumpSuspensions.None,
                timeline, Flat(1.0), null, Now, Now, Now, 5 * Minute)
            .Single();

        Assert.True(tick.Iob > 0);
    }

    [Fact]
    public void ASegmentEndingAtTheFirstTick_DoesNotWidenTheLookbackOfANoDiaTick()
    {
        var timeline = ChangingAt(Now - 2 * 60 * Minute, before: 10, after: null);

        var ticks = IobCobSeries.Build(
            Calculator, new Mock<ICobCalculator>(MockBehavior.Strict).Object, [BolusAt(Now - 11 * 60 * Minute)], [], [],
            PumpSuspensions.None, timeline, Flat(1.0), null, Now - 2 * 60 * Minute, Now, Now, 60 * Minute);

        Assert.Equal(0.0, ticks[0].Iob);
        Assert.Equal(0.0, ticks[^1].Iob);
    }

    [Fact]
    public void ATickUnderNoDia_ReadsABolusWithoutACurveAsUnknown_WhenTheDiaAtTheEndIsShorter()
    {
        var timeline = ChangingAt(Now - 2 * 60 * Minute, before: null, after: 3);

        var ticks = IobCobSeries.Build(
            Calculator, new Mock<ICobCalculator>(MockBehavior.Strict).Object, [BolusAt(Now - 9 * 60 * Minute)], [], [],
            PumpSuspensions.None, timeline, Flat(1.0), null, Now - 4 * 60 * Minute, Now, Now, 60 * Minute);

        Assert.Null(ticks[0].Iob);
        Assert.Equal(0.0, ticks[^1].Iob);
    }

    [Fact]
    public void NoDia_ADeviceTick_KeepsTheDevicesIob()
    {
        var device = DeviceReadings.Of([SeriesPoints.Aps(At(-1), 2.5, 20)], null);

        var tick = IobCobSeries.Build(
            Calculator, new Mock<ICobCalculator>(MockBehavior.Strict).Object, [BolusAt(Now - 60 * Minute)], [], [],
            PumpSuspensions.None, TimelineWithoutDia(), Flat(1.0), device, Now, Now, Now, 5 * Minute).Single();

        Assert.Equal((2.5, IobCobSource.Device), (tick.Iob, tick.IobSource));
    }

    [Fact]
    public void AnUnknownCob_IsAnUnknownTick()
    {
        var cob = new Mock<ICobCalculator>();
        cob.Setup(c => c.FromCarbIntakes(
                It.IsAny<List<CarbIntake>>(), It.IsAny<List<Bolus>?>(), It.IsAny<List<TempBasal>?>(),
                It.IsAny<TherapyTimeline>(), It.IsAny<Func<TempBasal, long, double?>>(), It.IsAny<long>(),
                It.IsAny<Action<IReadOnlyList<MissingTherapySetting>>?>(), It.IsAny<SettledInsulinActivity?>()))
            .Returns((CobResult?)null)
            .Callback((List<CarbIntake> _, List<Bolus>? _, List<TempBasal>? _, TherapyTimeline _,
                Func<TempBasal, long, double?> _, long _, Action<IReadOnlyList<MissingTherapySetting>>? onUnknown, SettledInsulinActivity? _) =>
                onUnknown!([MissingTherapySetting.CarbRatio, MissingTherapySetting.AbsorptionRate]));
        var carbs = new CarbIntake { Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(Now - 30 * Minute).UtcDateTime, Carbs = 40 };

        var tick = IobCobSeries.Build(
            Calculator, cob.Object, [], [carbs], [], PumpSuspensions.None, TimelineWithoutDia(), Flat(1.0), null,
            Now, Now, Now, 5 * Minute).Single();

        Assert.Null(tick.Cob);
        Assert.Equal(IobCobSource.Calculated, tick.CobSource);
        Assert.Equal([MissingTherapySetting.CarbRatio, MissingTherapySetting.AbsorptionRate], tick.CobMissingSettings);
    }

    [Fact]
    public void NoCarbRatio_CarbsOnBoard_AreAnUnknownTick_AndNoCarbsAreAKnownZero()
    {
        var cob = new CobCalculator(
            Calculator,
            new Mock<ISensitivityResolver>(MockBehavior.Strict).Object,
            new Mock<ICarbRatioResolver>(MockBehavior.Strict).Object,
            new Mock<ITherapySettingsResolver>(MockBehavior.Strict).Object,
            new Mock<IApsSnapshotRepository>(MockBehavior.Strict).Object);
        var carbs = new CarbIntake { Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(Now - 30 * Minute).UtcDateTime, Carbs = 40 };

        IobCobTick TickWith(IEnumerable<CarbIntake> intakes) => IobCobSeries.Build(
            Calculator, cob, [], intakes, [], PumpSuspensions.None, Timeline(), Flat(1.0), null,
            Now, Now, Now, 5 * Minute).Single();

        var unknown = TickWith([carbs]);
        Assert.Null(unknown.Cob);
        Assert.NotEmpty(unknown.CobMissingSettings!);
        var noCarbs = TickWith([]);
        Assert.Equal(0, noCarbs.Cob);
        Assert.Null(noCarbs.CobMissingSettings);
    }
}
