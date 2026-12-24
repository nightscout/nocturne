using Nocturne.Core.Clinical.Treatments;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Mocks;

namespace Nocturne.Core.Clinical.Tests.Treatments;

/// <summary>What a reading of insulin on board at one time takes from the settings, the overrides, the insulin and the device.</summary>
public class InsulinReadingTests
{
    private const long Minute = 60 * 1000;
    private const long Now = 1_750_000_200_000;

    private readonly Mock<IApsSnapshotRepository> _aps = new();

    [Fact]
    public async Task NetBasal_ReadsTheActionTimeAndTheSensitivityOfTheReading_NotOfTheTempOrOfTheLastDelivery()
    {
        // The carb delay asks for a time after the last insulin that was given, so all three times differ.
        var lastDelivery = Now - 10 * Minute;
        List<TempBasal> temps = [Temp(-120, null, rate: 3)];
        Task<IobResult> Read(IobCalculator calculator) =>
            calculator.CalculateTotalAsync([], temps, PumpSuspensions.None, Now, deliveredUntil: lastDelivery);

        var changed = await Read(Calculator(dia: t => t >= Now ? 5 : 3, sensitivity: t => t >= Now ? 40 : 80));
        var always = await Read(Calculator(dia: _ => 5, sensitivity: _ => 40));

        always.Iob.Should().BeGreaterThan(2);
        changed.Iob.Should().Be(always.Iob);
        changed.Activity.Should().Be(always.Activity);
    }

    [Fact]
    public async Task AnOverrideThatEndedBeforeTheReading_StillScalesTheScheduleItRanOver()
    {
        // 0.5 U/h is the schedule of 1 U/h under a 50 % override, so the temp gave nothing above it.
        var spans = new Mock<IStateSpanRepository>();
        var halved = new StateSpan
        {
            Category = StateSpanCategory.Override,
            StartTimestamp = At(-150),
            EndTimestamp = At(-30),
            Metadata = new Dictionary<string, object> { ["insulinNeedsScaleFactor"] = 0.5 },
        };
        spans
            .Setup(s => s.GetByCategories(
                It.IsAny<IEnumerable<StateSpanCategory>>(), It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<StateSpanCategory> _, DateTime? from, DateTime? to, CancellationToken _) =>
                new Dictionary<StateSpanCategory, List<StateSpan>>
                {
                    [StateSpanCategory.Override] = halved.StartTimestamp <= to && halved.EndTimestamp >= from ? [halved] : [],
                });

        var result = await Calculator(spans: spans.Object).CalculateTotalAsync(
            [], [Temp(-150, -30, rate: 0.5)], PumpSuspensions.None, Now);

        result.BasalIob.Should().Be(0);
    }

    /// <summary>10 U on oref0's exponential curve, worked out apart from the calculator.</summary>
    [Theory]
    [InlineData(45, 5, 60, 5.882)]
    [InlineData(120, 6, 120, 6.208)]
    public void InsulinWithAnEarlyOrALatePeak_KeepsTheCurveOfThatPeak(int peak, double dia, int minutesAgo, double expected)
    {
        var bolus = BolusOf(minutesAgo, 10);
        bolus.InsulinContext = new TreatmentInsulinContext { Dia = dia, Peak = peak };

        Calculator().FromBoluses([bolus], Now).Iob.Should().Be(expected);
    }

    [Fact]
    public void TheLastBolus_IsTheNewestByTime_WhateverTheOrder()
    {
        var newest = BolusOf(20, 1);

        Calculator().FromBoluses([BolusOf(90, 2), newest, BolusOf(150, 4)], Now).LastBolus.Should().BeSameAs(newest);
    }

    [Fact]
    public async Task BesideADevicesTotal_TheTreatmentsPart_IsTheBolusesAlone()
    {
        _aps
            .Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new ApsSnapshot { Timestamp = At(-2), Iob = 0.8, BasalIob = -1.2 }]);
        List<Bolus> boluses = [BolusOf(30, 2)];

        var result = await Calculator().CalculateTotalAsync(boluses, [Temp(-60, null, rate: 3)], PumpSuspensions.None, Now);

        result.Iob.Should().Be(0.8);
        result.TreatmentIob.Should().Be(Calculator().FromBoluses(boluses, Now).Iob).And.BeGreaterThan(1.5);
    }

    [Fact]
    public async Task TheForecastsBasalSteps_MeasureALongExtendedBolusAgainstTheRateItBeganOn()
    {
        // It began at 09:10 on 1 U/h and is measured against that rate, before the time the forecast asks for.
        var schedule = MockBasalSegments.Of(
            new ScheduleEntry { TimeAsSeconds = 0, Value = 1 }, new ScheduleEntry { TimeAsSeconds = 10 * 3600, Value = 2 });
        var temp = Temp(-360, null, rate: 1.5);
        temp.Origin = TempBasalOrigin.ExtendedBolus;

        var steps = await Calculator(schedule: schedule.Object).NetBasalStepsAsync([temp], PumpSuspensions.None, Now, since: Now - 180 * Minute);

        steps.Should().HaveCount(36).And.OnlyContain(s => s.AboveSchedule == 0.5);
    }

    private IobCalculator Calculator(
        Func<long, double?>? dia = null, Func<long, double?>? sensitivity = null, IStateSpanRepository? spans = null,
        IBasalSegmentService? schedule = null)
    {
        var settings = new Mock<ITherapySettingsResolver>();
        settings
            .Setup(t => t.GetDIAAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((long t, string? _, CancellationToken _) => dia is null ? 3 : dia(t));
        var sensitivities = new Mock<ISensitivityResolver>();
        sensitivities
            .Setup(s => s.FindSensitivityAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((long t, string? _, CancellationToken _) => sensitivity is null ? 50 : sensitivity(t));
        return new IobCalculator(
            settings.Object, sensitivities.Object, schedule ?? MockBasalSegments.Flat(1).Object, _aps.Object,
            Mock.Of<IPumpSnapshotRepository>(), spans ?? MockStateSpans.Empty().Object);
    }

    private static DateTime At(int minutesFromNow) =>
        DateTimeOffset.FromUnixTimeMilliseconds(Now + minutesFromNow * Minute).UtcDateTime;

    private static Bolus BolusOf(int minutesAgo, double units) => new() { Timestamp = At(-minutesAgo), Insulin = units };

    private static TempBasal Temp(int start, int? end, double rate) => new()
    {
        StartTimestamp = At(start),
        EndTimestamp = end is { } e ? At(e) : null,
        Rate = rate,
        Origin = TempBasalOrigin.Algorithm,
    };
}
