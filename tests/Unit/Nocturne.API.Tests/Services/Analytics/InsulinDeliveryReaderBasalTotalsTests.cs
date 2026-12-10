using Nocturne.API.Services.Analytics;
using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Mocks;

namespace Nocturne.API.Tests.Services.Analytics;

[Trait("Category", "Unit")]
public class InsulinDeliveryReaderBasalTotalsTests
{
    private static readonly DateTime Start = new(2026, 7, 4, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime End = Start.AddDays(1);

    private static TempBasal Temp(double fromHours, double toHours, double rate) => new()
    {
        StartTimestamp = Start.AddHours(fromHours),
        EndTimestamp = Start.AddHours(toHours),
        Rate = rate,
        ScheduledRate = 1.0,
        Origin = TempBasalOrigin.Algorithm,
    };

    private static InsulinDeliveryRecords Records(
        IEnumerable<TempBasal> temps, IEnumerable<BasalInjection>? injections = null) =>
        new(new InsulinRecords([], [], [.. temps], PumpSuspensions.None, [.. injections ?? []]), []);

    private static BasalInjection Injection(double atHours, double units) =>
        new() { Timestamp = Start.AddHours(atHours), Units = units };

    private static InsulinDeliveryReader ReaderOver(Mock<IBasalSegmentService> schedule) =>
        new(
            Mock.Of<IBolusRepository>(),
            Mock.Of<ICarbIntakeRepository>(),
            Mock.Of<ITempBasalRepository>(),
            Mock.Of<IBasalInjectionRepository>(),
            MockStateSpans.Empty().Object,
            schedule.Object,
            new StatisticsService(TimeProvider.System),
            TimeProvider.System);

    [Fact]
    public void Calculate_WithoutTheFill_CountsOnlyTheDeliveredBasalAndSaysItIsNotExact()
    {
        var schedule = MockBasalSegments.Flat(1.0);

        var statistics = ReaderOver(schedule).Calculate(Records([Temp(0, 2, 2.0)]), Start, End);

        statistics.TotalBasal.Should().Be(4);
        statistics.IsBasalEstimated.Should().BeTrue();
        schedule.Invocations.Should().BeEmpty("a caller that computes without the fill never reads the schedule");
    }

    [Fact]
    public void Calculate_WithoutTheFill_ForAPumpThatRecordsNoTemps_CountsNoBasalAndSaysItIsNotExact()
    {
        var statistics = ReaderOver(MockBasalSegments.Flat(1.0)).Calculate(Records([]), Start, End);

        statistics.TotalBasal.Should().Be(0);
        statistics.IsBasalEstimated.Should().BeTrue();
    }

    [Fact]
    public void Calculate_WithoutTheFill_WithBasalInjections_IsExact()
    {
        var statistics = ReaderOver(MockBasalSegments.None()).Calculate(Records([], [Injection(1, 22)]), Start, End);

        statistics.TotalBasal.Should().Be(22);
        statistics.IsBasalEstimated.Should().BeFalse();
    }

    [Fact]
    public void Calculate_WithAFillThatLeftTimeUncounted_SaysTheTotalIsNotExact()
    {
        var statistics = ReaderOver(MockBasalSegments.None())
            .Calculate(Records([Temp(0, 2, 2.0)]), Start, End, new ScheduledBasalFill([], UncountedTime: TimeSpan.FromHours(1)));

        statistics.IsBasalEstimated.Should().BeTrue();
    }

    [Fact]
    public void Calculate_WithAFillThatCountedEveryHour_SaysTheTotalIsExactWhateverTheInjections()
    {
        var statistics = ReaderOver(MockBasalSegments.None())
            .Calculate(Records([Temp(0, 2, 2.0)]), Start, End, ScheduledBasalFill.None);

        statistics.IsBasalEstimated.Should().BeFalse();
    }

    [Fact]
    public async Task TheFill_WithBasalInjectionsInTheWindow_IsEmptyAndTheScheduleIsNotRead()
    {
        var schedule = MockBasalSegments.Flat(1.0);

        var fill = await ReaderOver(schedule).ScheduledBasalFillUnlessInjectedAsync(
            [], [], PumpSuspensions.None, Start, End, [Injection(1, 22)], CancellationToken.None);

        fill.Pieces.Should().BeEmpty();
        fill.Uncounted.Should().BeFalse();
        schedule.Invocations.Should().BeEmpty();
    }

    [Fact]
    public async Task TheFill_WithAnInjectionAfterTheWindow_StillFillsTheSchedule()
    {
        var fill = await ReaderOver(MockBasalSegments.Flat(1.0)).ScheduledBasalFillUnlessInjectedAsync(
            [], [], PumpSuspensions.None, Start, End, [Injection(48, 22)], CancellationToken.None);

        fill.Pieces.Sum(p => StatisticsService.GetTempBasalInsulin(p)).Should().Be(24);
    }

    [Fact]
    public async Task Calculate_WithAFill_AddsItsPiecesToTheTempBasalsWithoutChangingTheRecords()
    {
        var reader = ReaderOver(MockBasalSegments.Flat(1.0));
        var records = Records([Temp(0, 2, 2.0)]);
        var fill = await reader.ScheduledBasalFillUnlessInjectedAsync(
            records.Insulin.TempBasals, [], PumpSuspensions.None, Start, End, [], CancellationToken.None);

        var statistics = reader.Calculate(records, Start, End, fill);

        statistics.TotalBasal.Should().Be(26, "the temp's 4 U and 22 hours of schedule at 1 U/h");
        statistics.BasalCount.Should().Be(1, "the fill is not a delivery record");
        statistics.IsBasalEstimated.Should().BeFalse();
        records.Insulin.TempBasals.Should().ContainSingle();
    }

    [Fact]
    public void TheFill_AddedTo_ListsTheTempsThenItsPiecesAndLeavesTheTempsAlone()
    {
        var temps = new List<TempBasal> { Temp(0, 2, 2.0) };
        var piece = Temp(2, 4, 1.0);

        var joined = new ScheduledBasalFill([piece], TimeSpan.Zero).AddedTo(temps);

        joined.Should().Equal([temps[0], piece]);
        temps.Should().ContainSingle();
    }

    [Fact]
    public async Task TheFill_SaysWhetherItReadTheSchedule()
    {
        var withNone = ScheduledBasalFill.None;
        var injected = await ReaderOver(MockBasalSegments.Flat(1.0)).ScheduledBasalFillUnlessInjectedAsync(
            [], [], PumpSuspensions.None, Start, End, [Injection(1, 22)], CancellationToken.None);
        var filled = await ReaderOver(MockBasalSegments.Flat(1.0)).ScheduledBasalFillUnlessInjectedAsync(
            [], [], PumpSuspensions.None, Start, End, [], CancellationToken.None);

        (withNone.ScheduleRead, injected.ScheduleRead, filled.ScheduleRead).Should().Be((false, false, true));
        ScheduledBasalFill.None.Pieces.Should().NotBeSameAs(withNone.Pieces, "each None holds a list of its own");
    }

    [Fact]
    public async Task TheFill_FromAScheduleHeldOverMoreThanTheWindow_CoversTheWindowOnly()
    {
        var reader = ReaderOver(MockBasalSegments.None());
        var held = new ProfileBasalSchedule([new Nocturne.Core.Models.Basal.BasalSegment(
            Start.AddDays(-1).ToMills(), End.AddDays(1).ToMills(), 1.0, 1.0, "Default")], []);

        var fill = await reader.ScheduledBasalFillUnlessInjectedAsync(
            [], [], PumpSuspensions.None, Start, End, [], CancellationToken.None, held.Segments, held.Overrides);

        fill.Pieces.Sum(p => StatisticsService.GetTempBasalInsulin(p)).Should().Be(24);
    }
}
