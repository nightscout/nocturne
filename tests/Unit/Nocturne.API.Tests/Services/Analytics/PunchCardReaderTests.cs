using Nocturne.API.Tests.TestDoubles;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.API.Services.Analytics;
using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Mocks;
using Microsoft.Extensions.Time.Testing;

namespace Nocturne.API.Tests.Services.Analytics;

[Trait("Category", "Unit")]
public class PunchCardReaderTests
{
    private static readonly DateOnly Day = new(2026, 6, 1);
    private static readonly TimeZoneInfo Zone = TimeZoneInfo.FindSystemTimeZoneById("Pacific/Auckland");
    private static readonly (DateTime Start, DateTime End) Window = StatisticsService.PunchCardRange(Day, Day, Zone);

    private readonly Mock<ISensorGlucoseRepository> _glucose = new();
    private readonly Mock<IBolusRepository> _boluses = new();
    private readonly Mock<ICarbIntakeRepository> _carbs = new();
    private readonly Mock<ITempBasalRepository> _tempBasals = new();
    private readonly Mock<IBasalInjectionRepository> _injections = new();
    private readonly Mock<IStateSpanRepository> _spans = MockStateSpans.Empty();
    private readonly StatisticsService _statistics = new(TimeProvider.System);

    public PunchCardReaderTests()
    {
        _glucose
            .Setup(r => r.GetForAnalyticsAsync(
                Window.Start, Window.End, null, null, int.MaxValue, 0, false, null, null, It.IsAny<CancellationToken>(), null, GlucoseStreams.Canonical))
            .ReturnsAsync(
            [
                new SensorGlucose { Timestamp = Window.Start.AddHours(8), Mgdl = 110 },
                new SensorGlucose { Timestamp = Window.Start.AddHours(9), Mgdl = 130 },
            ]);
        _boluses
            .Setup(r => r.GetAsync(
                Window.Start, Window.End, null, null, int.MaxValue, 0, false, BolusKind.Manual, null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new Bolus { Timestamp = Window.Start.AddHours(8), Insulin = 4 }]);
        _carbs
            .Setup(r => r.GetAsync(
                Window.Start, Window.End, null, null, int.MaxValue, 0, false, null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new CarbIntake { Timestamp = Window.Start.AddHours(8), Carbs = 45 }]);
    }

    private PunchCardReader ReaderOver(Mock<IBasalSegmentService> schedule, TimeProvider? time = null) =>
        new(
            _glucose.Object,
            _carbs.Object,
            new InsulinDeliveryReader(
                _boluses.Object,
                _carbs.Object,
                _tempBasals.Object,
                _injections.Object,
                MockStateSpans.Empty().Object,
                Mock.Of<IPumpSnapshotRepository>(),
                schedule.Object, ExtendedBolusSchedules.Of(schedule.Object),
                _statistics,
                new CategoryReadContext(),
                time ?? TimeProvider.System),
            _spans.Object,
            _statistics,
            time ?? TimeProvider.System);

    /// <summary>A person on a pump with no basal schedule, read on the second day of the card.</summary>
    [Fact]
    public async Task ReadAsync_TheMonthsHoursWithoutASchedule_AreThoseOfTheDaysItsTddCovers()
    {
        var range = StatisticsService.PunchCardRange(Day, Day.AddDays(1), Zone);
        _glucose
            .Setup(r => r.GetForAnalyticsAsync(
                range.StartUtc, range.EndUtc, null, null, int.MaxValue, 0, false, null, null, It.IsAny<CancellationToken>(), null, GlucoseStreams.Canonical))
            .ReturnsAsync([new SensorGlucose { Timestamp = Window.Start.AddHours(8), Mgdl = 110 }]);
        ServeTemps(Temp(-2, -1, 1.0), Temp(8, 10, 2.0), Temp(25, 26, 1.0));

        var read = await ReaderOver(MockBasalSegments.None(), new FakeTimeProvider(new DateTimeOffset(Window.End.AddHours(6))))
            .ReadAsync(Day, Day.AddDays(1), Zone, treatments: true, schedule: true, excludedDays: false, CancellationToken.None);

        var month = read.Card.Months.Should().ContainSingle().Subject;
        month.Days.Select(d => d.BasalScheduleMissingHours).Should().Equal(22, 5);
        month.Summary!.BasalScheduleMissingHours.Should().Be(22, "today is in neither");
    }

    private static TempBasal Temp(double fromHours, double toHours, double rate, double? scheduledRate = 1.0) => new()
    {
        StartTimestamp = Window.Start.AddHours(fromHours),
        EndTimestamp = Window.Start.AddHours(toHours),
        Rate = rate,
        ScheduledRate = scheduledRate,
        Origin = TempBasalOrigin.Algorithm,
    };

    private void ServeTemps(params TempBasal[] temps) =>
        _tempBasals
            .Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, null, int.MaxValue, 0, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(temps);

    private async Task<PunchCardRead> ReadDayAsync(Mock<IBasalSegmentService> schedule) =>
        await ReaderOver(schedule).ReadAsync(Day, Day, Zone, treatments: true, schedule: true, excludedDays: true, CancellationToken.None);

    private static PunchCardDay TheDay(PunchCardRead read) =>
        read.Card.Months.Should().ContainSingle().Subject.Days.Should().ContainSingle().Subject;

    [Fact]
    public async Task ReadAsync_WithTreatments_ReadsTheRecordsOfTheLocalDaysAndCountsThem()
    {
        var read = await ReaderOver(MockBasalSegments.None()).ReadAsync(Day, Day, Zone, treatments: true, schedule: true, excludedDays: true, CancellationToken.None);

        var day = read.Card.Months.Should().ContainSingle().Subject.Days.Should().ContainSingle().Subject;
        day.TotalReadings.Should().Be(2);
        day.AverageGlucose.Should().Be(120);
        day.TotalBolus.Should().Be(4);
        day.TotalCarbs.Should().Be(45);
        read.Glucose.Should().HaveCount(2);
        read.Carbs.Should().ContainSingle();
        read.Insulin.ManualBoluses.Should().ContainSingle();
        read.TreatmentRecordCount.Should().Be(2, "one manual bolus and one carb intake");
    }

    [Fact]
    public async Task ReadAsync_WithoutTreatments_ReadsNoInsulinOrCarbRecord_AndTheirFiguresAreNull()
    {
        var schedule = MockBasalSegments.Flat(1.0);
        var read = await ReaderOver(schedule).ReadAsync(Day, Day, Zone, treatments: false, schedule: true, excludedDays: true, CancellationToken.None);

        schedule.Invocations.Should().BeEmpty();
        read.ScheduleRead.Should().BeFalse();
        read.Card.IsBasalEstimated.Should().BeFalse("no basal is counted, so none is inexact");
        _boluses.Invocations.Should().BeEmpty();
        _carbs.Invocations.Should().BeEmpty();
        _tempBasals.Invocations.Should().BeEmpty();
        _injections.Invocations.Should().BeEmpty();
        var month = read.Card.Months.Should().ContainSingle().Subject;
        var day = month.Days.Should().ContainSingle().Subject;
        day.TotalReadings.Should().Be(2);
        new[]
        {
            day.TotalInsulin, day.TotalBolus, day.TotalBasal, day.TotalCarbs, day.CarbToInsulinRatio,
            month.MaxCarbs, month.MaxInsulin, month.MaxCarbInsulinDiff, month.Summary!.Tdd, month.Summary.AvgDailyCarbs,
            read.Card.GlobalMaxCarbs, read.Card.GlobalMaxInsulin, read.Card.GlobalMaxCarbInsulinDiff,
        }.Should().OnlyContain(figure => figure == null, "a 0 reads as none given");
        read.Carbs.Should().BeEmpty();
        read.TreatmentRecordCount.Should().Be(0);
    }

    [Fact]
    public async Task ReadAsync_WithTempsSeparatedByScheduledTime_CountsTheScheduleBetweenThem()
    {
        ServeTemps(Temp(0, 2, 2.0), Temp(12, 13, 0));

        var read = await ReadDayAsync(MockBasalSegments.Flat(1.0));

        TheDay(read).TotalBasal.Should().BeApproximately(25, 0.001);
        TheDay(read).TotalInsulin.Should().BeApproximately(29, 0.001);
        read.Card.IsBasalEstimated.Should().BeFalse();
        read.ScheduleRead.Should().BeTrue();
        read.Insulin.TempBasals.Should().HaveCount(2, "the fill is not a record read");
    }

    [Fact]
    public async Task ReadAsync_ForAPumpThatRecordsNoTemps_CountsTheScheduleAsItsBasal()
    {
        var read = await ReadDayAsync(MockBasalSegments.Flat(1.0));

        TheDay(read).TotalBasal.Should().BeApproximately(24, 0.001);
        read.Card.IsBasalEstimated.Should().BeFalse();
        read.TreatmentRecordCount.Should().Be(2, "one manual bolus and one carb intake, not the fill");
    }

    [Fact]
    public async Task ReadAsync_WithNoScheduleInForce_CountsTheDeliveredBasalAndSaysItIsNotExact()
    {
        ServeTemps(Temp(0, 2, 2.0, scheduledRate: null));

        var read = await ReadDayAsync(MockBasalSegments.None());

        TheDay(read).TotalBasal.Should().Be(4);
        read.Card.IsBasalEstimated.Should().BeTrue();
    }

    [Fact]
    public async Task ReadAsync_WithBasalInjections_DoesNotFillTheSchedule()
    {
        ServeADoseEachEvening();

        var read = await ReadDayAsync(MockBasalSegments.Flat(1.0));

        TheDay(read).TotalBasal.Should().Be(22);
        read.Card.IsBasalEstimated.Should().BeFalse();
        read.ScheduleRead.Should().BeFalse("the injections give the basal, so the schedule is not read");
    }

    [Fact]
    public async Task ReadAsync_WithoutTheSchedule_DividesAnExtendedBolusByIt_AndSaysItWasRead()
    {
        var extended = Temp(0, 2, 2.0, scheduledRate: null);
        extended.Origin = TempBasalOrigin.ExtendedBolus;
        ServeTemps(extended);

        var read = await ReaderOver(MockBasalSegments.Flat(1.0))
            .ReadAsync(Day, Day, Zone, treatments: true, schedule: false, excludedDays: true, CancellationToken.None);

        TheDay(read).TotalBasal.Should().Be(2);
        read.Card.IsBasalEstimated.Should().BeTrue("the time the pump reported nothing is still left out");
        read.ScheduleRead.Should().BeTrue();
    }

    [Fact]
    public async Task ReadAsync_WithoutTheSchedule_CountsOnlyTheDeliveredBasal_ReadsNoSchedule_AndSaysItIsNotExact()
    {
        ServeTemps(Temp(0, 2, 2.0), Temp(12, 13, 0));
        var schedule = MockBasalSegments.Flat(1.0);

        var read = await ReaderOver(schedule).ReadAsync(Day, Day, Zone, treatments: true, schedule: false, excludedDays: true, CancellationToken.None);

        TheDay(read).TotalBasal.Should().Be(4);
        read.Card.IsBasalEstimated.Should().BeTrue();
        read.ScheduleRead.Should().BeFalse();
        schedule.Invocations.Should().BeEmpty();
    }

    [Fact]
    public async Task ReadAsync_WithoutTheSchedule_WithBasalInjections_IsExact()
    {
        ServeADoseEachEvening();

        var read = await ReaderOver(MockBasalSegments.Flat(1.0))
            .ReadAsync(Day, Day, Zone, treatments: true, schedule: false, excludedDays: true, CancellationToken.None);

        read.Card.IsBasalEstimated.Should().BeFalse();
    }

    [Fact]
    public async Task ReadAsync_SaysForEachDayWhetherItsOwnBasalIsExact()
    {
        ServeTemps(Temp(10, 12, 2.0), Temp(30, 31, 0));

        var read = await ReaderOver(MockBasalSegments.Flat(1.0))
            .ReadAsync(Day, Day.AddDays(1), Zone, treatments: true, schedule: true, excludedDays: true, CancellationToken.None);

        read.Card.Months.Single().Days.OrderBy(d => d.Date, StringComparer.Ordinal).Select(d => d.IsBasalEstimated)
            .Should().Equal([true, false], "the loop's first record is ten hours into the first day");
        read.Card.IsBasalEstimated.Should().BeTrue();
    }

    [Fact]
    public async Task ReadAsync_MarksADayWhoseReadingsAreAllExcluded_AndNoOtherEmptyDay()
    {
        // The second day has readings under a span, the third a span and no reading, the fourth a reading of its own
        // that statistics leave out for another reason and no span.
        ExcludeFrom(Window.Start.AddDays(1).AddHours(3), Window.Start.AddDays(3));
        HoldReadings(Window.Start.AddDays(1).AddHours(5), Window.Start.AddDays(3));

        var read = await ReaderOver(MockBasalSegments.None()).ReadAsync(
            Day, Day.AddDays(3), Zone, treatments: false, schedule: false, excludedDays: true, CancellationToken.None);

        read.Card.Months.Single().Days.Select(d => d.HasOnlyExcludedReadings).Should().Equal(false, true, false, false);
        _glucose.Verify(r => r.GetUsableTimesAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ReadAsync_DoesNotMarkADayThatKeepsAReading()
    {
        ExcludeFrom(Window.Start, Window.Start.AddHours(6));
        HoldReadings(Window.Start.AddHours(2));

        TheDay(await ReadDayAsync(MockBasalSegments.None())).HasOnlyExcludedReadings.Should().BeFalse();
    }

    [Fact]
    public async Task ReadAsync_WithoutGlucoseAccess_ReadsNoExclusion()
    {
        ExcludeFrom(Window.Start.AddDays(1), null);
        HoldReadings(Window.Start.AddDays(1).AddHours(2));

        var read = await ReaderOver(MockBasalSegments.None()).ReadAsync(
            Day.AddDays(1), Day.AddDays(1), Zone, treatments: false, schedule: false, excludedDays: false, CancellationToken.None);

        TheDay(read).HasOnlyExcludedReadings.Should().BeFalse();
        _spans.Verify(r => r.GetDataExclusionsAsync(
            It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private void ExcludeFrom(DateTime from, DateTime? to) =>
        MockStateSpans.Hold(
            _spans, new StateSpan { Category = StateSpanCategory.DataExclusion, StartTimestamp = from, EndTimestamp = to });

    private void HoldReadings(params DateTime[] times) =>
        _glucose.Setup(r => r.GetUsableTimesAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime from, DateTime to, CancellationToken _) => times.Where(t => t >= from && t <= to).ToList());

    private void ServeADoseEachEvening() =>
        _injections
            .Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, null, int.MaxValue, 0, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync([.. new[] { -2, 22 }.Select(h => new BasalInjection { Timestamp = Window.Start.AddHours(h), Units = 22 })]);
}
