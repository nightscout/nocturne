using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Clinical.Treatments;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.Basal;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Mocks;

namespace Nocturne.Core.Clinical.Tests.Treatments;

/// <summary>The schedule and the time the basal above and below it is measured over.</summary>
public class NetBasalInsulinTests
{
    private const long Minute = 60 * 1000;
    private const long Now = 1_750_000_200_000;

    [Fact]
    public async Task NetBasalSteps_CoverTheTimeAskedFor_InFiveMinuteStepsFromTheStartOfTheTemp()
    {
        List<TempBasal> temps = [Temp(Now - 22 * Minute, end: Now + 30 * Minute, rate: 3)];

        var steps = await Calculator(MockBasalSegments.Flat(1)).NetBasalStepsAsync(
            temps, PumpSuspensions.None, Now, since: Now - 12 * Minute);

        Assert.Equal(
            [(-12, -7, 2.0), (-7, -2, 2.0), (-2, 0, 2.0)],
            steps.Select(s => ((int)((s.Start - Now) / Minute), (int)((s.Start - Now) / Minute + s.Minutes), s.AboveSchedule)));
    }

    [Fact]
    public async Task NetBasalSteps_BeforeATempStarts_AreNone()
    {
        var calculator = Calculator(MockBasalSegments.Flat(1));

        Assert.Empty(await calculator.NetBasalStepsAsync([], PumpSuspensions.None, Now, Now - 60 * Minute));
        Assert.Empty(await calculator.NetBasalStepsAsync(
            [Temp(Now, Now + 30 * Minute, rate: 3)], PumpSuspensions.None, Now, Now - 60 * Minute));
    }

    [Fact]
    public async Task ASecondReading_ReadsTheScheduleUnderItsOwnTemps_AndUpToItsOwnTime()
    {
        var calculator = Calculator(MockBasalSegments.Flat(1));
        List<TempBasal> later = [Temp(Now - 30 * Minute, end: null, rate: 3)];
        List<TempBasal> earlier = [Temp(Now - 90 * Minute, end: null, rate: 3)];

        await calculator.CalculateFromTreatmentsAsync([], later, PumpSuspensions.None, Now - 20 * Minute);
        var laterTime = await calculator.CalculateFromTreatmentsAsync([], later, PumpSuspensions.None, Now);
        var earlierTemp = await calculator.CalculateFromTreatmentsAsync([], earlier, PumpSuspensions.None, Now);

        async Task<double?> AloneAsync(List<TempBasal> temps) =>
            (await Calculator(MockBasalSegments.Flat(1)).CalculateFromTreatmentsAsync([], temps, PumpSuspensions.None, Now)).BasalIob;
        Assert.Equal(await AloneAsync(later), laterTime.BasalIob);
        Assert.Equal(await AloneAsync(earlier), earlierTemp.BasalIob);
        Assert.True(earlierTemp.BasalIob > laterTime.BasalIob);
    }

    [Fact]
    public async Task TheLastBolus_IsTheNewestWithUnits_AndIsNamedWhileTheInsulinOnBoardIsUnknown()
    {
        var calculator = Calculator(MockBasalSegments.None(), dia: null);
        List<Bolus> boluses =
        [
            new() { Timestamp = At(Now - 120 * Minute), Insulin = 3 },
            new() { Timestamp = At(Now - 5 * Minute), Insulin = 0 },
        ];

        var result = await calculator.CalculateFromTreatmentsAsync(boluses, null, PumpSuspensions.None, Now);

        Assert.Null(result.Iob);
        Assert.Equal(3, result.LastBolus!.Insulin);
    }

    [Fact]
    public async Task AnOverrideThatEnded_ScalesTheScheduleOnlyWhileItRan()
    {
        var spans = new[]
        {
            new StateSpan
            {
                Category = StateSpanCategory.Override,
                StartTimestamp = At(Now - 60 * Minute),
                EndTimestamp = At(Now - 30 * Minute),
                Metadata = new Dictionary<string, object> { ["insulinNeedsScaleFactor"] = 2.0 },
            },
        };

        var scheduled = new ScheduledBasal(
            [new BasalSegment(Now - 120 * Minute, Now, 1, 1, "Default")],
            await ScheduledBasal.OverridesAsync(MockStateSpans.With(spans).Object, Now - 120 * Minute, Now, default));

        Assert.Equal([1, 2, 1], new[] { 90, 45, 15 }.Select(minutes => scheduled.At(Now - minutes * Minute)));
    }

    [Theory]
    [InlineData(BasalDeliveryOrigin.Inferred)]
    [InlineData(BasalDeliveryOrigin.Suspended)]
    public void NetInsulin_BelowTheSchedule_IsNegative(BasalDeliveryOrigin origin)
    {
        var net = new NetInsulinAboveSchedule(
                [new DeliveredBasalSegment(Now, Now + 30 * Minute, 0.4, origin)], [new RateSegment(Now, Now + 60 * Minute, 1)], [])
            .Over(Now, Now + 60 * Minute);

        Assert.Equal(-0.3, net.Total, 9);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(75)]
    public void InsulinActivity_IsInProportionToTheUnits(int peak)
    {
        var therapy = new TherapySnapshot(
            dia: 5, null, null, null, 0, [new ScheduleEntry { TimeAsSeconds = 0, Value = 50 }], null);
        double? Activity(double units) => Calculator(MockBasalSegments.None())
            .CalcBolus(
                new Bolus
                {
                    Timestamp = At(Now - 60 * Minute),
                    Insulin = units,
                    InsulinContext = peak > 0 ? new TreatmentInsulinContext { Dia = 5, Peak = peak } : null,
                },
                therapy, Now)!.ActivityContrib;

        Assert.True(Activity(1) > 0);
        Assert.Equal(4 * Activity(1)!.Value, Activity(4)!.Value, 9);
    }

    private static IobCalculator Calculator(Mock<IBasalSegmentService> segments, double? dia = 3) => new(
        Mock.Of<ITherapySettingsResolver>(r =>
            r.GetDIAAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()) == Task.FromResult(dia)),
        Mock.Of<ISensitivityResolver>(),
        segments.Object,
        Mock.Of<IApsSnapshotRepository>(),
        Mock.Of<IPumpSnapshotRepository>(),
        MockStateSpans.Empty().Object);

    private static DateTime At(long mills) => DateTimeOffset.FromUnixTimeMilliseconds(mills).UtcDateTime;

    private static TempBasal Temp(long start, long? end, double rate) => new()
    {
        StartTimestamp = At(start),
        EndTimestamp = end is { } e ? At(e) : null,
        Rate = rate,
        Origin = TempBasalOrigin.Algorithm,
    };
}
