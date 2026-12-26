using Nocturne.Core.Clinical.Treatments;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Mocks;

namespace Nocturne.Core.Clinical.Tests.Treatments;

/// <summary>
/// The chart's carbs on board and the live figure read the same settings for a meal when a profile switch falls
/// between the meal, the reading and the end of its absorption.
/// </summary>
public class CobAcrossAProfileSwitchTests
{
    private const long Minute = 60 * 1000;
    private const long Now = 1_750_000_200_000;
    private const long Meal = Now - 80 * Minute;
    private const double Grams = 60;

    private static TherapySnapshot Therapy(double rate, double ratio = 10, double? percentage = null, double sensitivity = 50) => new(
        dia: 3.0,
        carbsPerHour: rate,
        timezone: null,
        ccpPercentage: percentage,
        ccpTimeshiftMs: 0,
        sensitivityEntries: [new ScheduleEntry { TimeAsSeconds = 0, Value = sensitivity }],
        carbRatioEntries: [new ScheduleEntry { TimeAsSeconds = 0, Value = ratio }]);

    private static TherapyTimeline Switch(TherapySnapshot before, TherapySnapshot after, long at) =>
        new([new TherapySegment(Now - 24 * 60 * Minute, at, before), new TherapySegment(at, Now + 24 * 60 * Minute, after)]);

    private static CarbIntake Carbs => new() { Timestamp = Meal.ToUtcDateTime(), Carbs = Grams };

    private static List<Bolus> Boluses(double units) =>
        units > 0 ? [new Bolus { Timestamp = Meal.ToUtcDateTime(), Insulin = units }] : [];

    private static async Task<(CobResult Live, List<IobCobTick> Ticks)> ReadAsync(
        TherapyTimeline timeline, double units, long from = Now, CarbIntake? meal = null)
    {
        meal ??= Carbs;
        var settings = new Mock<ITherapySettingsResolver>();
        settings.Setup(s => s.GetDIAAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((long t, string? _, CancellationToken _) => timeline.SnapshotAt(t).Dia);
        settings.Setup(s => s.GetCarbAbsorptionRateAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((long t, string? _, CancellationToken _) => timeline.SnapshotAt(t).CarbsPerHour);
        var sensitivity = new Mock<ISensitivityResolver>();
        sensitivity.Setup(s => s.FindSensitivityAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((long t, string? _, CancellationToken _) => timeline.SnapshotAt(t).FindSensitivityAt(t));
        var ratio = new Mock<ICarbRatioResolver>();
        ratio.Setup(s => s.GetCarbRatioAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((long t, string? _, CancellationToken _) => timeline.SnapshotAt(t).CarbRatioAt(t));
        var aps = Mock.Of<IApsSnapshotRepository>();
        var iob = new IobCalculator(
            settings.Object, sensitivity.Object, MockBasalSegments.Flat(1.0).Object, aps, Mock.Of<IPumpSnapshotRepository>(),
            MockStateSpans.Empty().Object);
        var cob = new CobCalculator(iob, sensitivity.Object, ratio.Object, settings.Object, aps);

        var live = await cob.CalculateFromTreatmentsAsync([meal], Boluses(units), null, PumpSuspensions.None, Now);
        var ticks = IobCobSeries.Build(
            iob, cob, Boluses(units), [meal], [], PumpSuspensions.None, timeline, new ScheduledBasal([], []), null,
            from, Now, Now, 5 * Minute);
        return (live!, ticks);
    }

    [Theory]
    [InlineData(20, 30, 10, 10, 0, 40)]
    [InlineData(30, 20, 10, 10, 0, 30)]
    [InlineData(30, 30, 10, 20, 6, 31)]
    public async Task AMealBeforeTheSwitch_AbsorbsByTheProfileItWasEatenUnder(
        double rateBefore, double rateAfter, double ratioBefore, double ratioAfter, double units, double grams)
    {
        var (live, ticks) = await ReadAsync(
            Switch(Therapy(rateBefore, ratioBefore), Therapy(rateAfter, ratioAfter), Now - 30 * Minute), units);

        Assert.Equal(grams, live.Cob, 6);
        Assert.Equal(grams, Assert.Single(ticks).Cob!.Value, 6);
    }

    [Fact]
    public async Task AMealOfSevenHoursAgo_StillAbsorbsByTheProfileItWasEatenUnder()
    {
        var meal = new CarbIntake { Timestamp = (Now - 7 * 60 * Minute).ToUtcDateTime(), Carbs = 140 };

        var (live, ticks) = await ReadAsync(Switch(Therapy(20), Therapy(30), Now - 3 * 60 * Minute), units: 0, meal: meal);

        Assert.Equal(20.0 / 3, live.Cob, 6);
        Assert.Equal(live.Cob, Assert.Single(ticks).Cob!.Value, 6);
    }

    [Fact]
    public async Task TheLine_DoesNotStepAtTheSwitch()
    {
        var (_, ticks) = await ReadAsync(
            Switch(Therapy(20), Therapy(30), Now - 30 * Minute), units: 0, from: Now - 40 * Minute);

        var fallen = ticks.Zip(ticks.Skip(1), (a, b) => a.Cob!.Value - b.Cob!.Value);
        Assert.All(fallen, grams => Assert.Equal(20.0 / 12, grams, 6));
    }

    [Theory]
    [InlineData(-30)]
    [InlineData(20)]
    public async Task APercentageSwitchBeforeOrAfterTheReading_GivesTheLiveFigureOnTheChart(int switchMinutes)
    {
        var (live, ticks) = await ReadAsync(
            Switch(Therapy(30), Therapy(30, percentage: 50), Now + switchMinutes * Minute), units: 12);
        var (steady, _) = await ReadAsync(Switch(Therapy(30), Therapy(30), Now), units: 12);

        Assert.NotEqual(steady.Cob, live.Cob);
        Assert.Equal(live.Cob, Assert.Single(ticks).Cob!.Value, 6);
    }

    [Fact]
    public async Task TheCarbImpact_IsReadByTheSettingsAtTheReading()
    {
        var timeline = Switch(Therapy(30), Therapy(20, ratio: 8, sensitivity: 40), Now - 30 * Minute);
        var (live, _) = await ReadAsync(timeline, units: 0);

        var chart = new CobCalculator(
                new IobCalculator(
                    Mock.Of<ITherapySettingsResolver>(), Mock.Of<ISensitivityResolver>(), Mock.Of<IBasalSegmentService>(),
                    Mock.Of<IApsSnapshotRepository>(), Mock.Of<IPumpSnapshotRepository>(), MockStateSpans.Empty().Object),
                Mock.Of<ISensitivityResolver>(), Mock.Of<ICarbRatioResolver>(), Mock.Of<ITherapySettingsResolver>(),
                Mock.Of<IApsSnapshotRepository>())
            .FromCarbIntakes([Carbs], [], null, timeline, (_, _) => null, Now)!;

        Assert.Equal((20.0, 40.0 / 8 * 20 / 60), (chart.CarbsHr!.Value, chart.RawCarbImpact!.Value));
        Assert.Equal((live.Cob, live.DecayedBy, live.CarbsHr, live.RawCarbImpact), (chart.Cob, chart.DecayedBy, chart.CarbsHr, chart.RawCarbImpact));
    }
}
