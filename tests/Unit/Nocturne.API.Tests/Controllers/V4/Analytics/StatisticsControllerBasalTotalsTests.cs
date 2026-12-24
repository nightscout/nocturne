using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Extensions;
using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Basal;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Tests.Controllers.V4.Analytics;

public partial class StatisticsControllerTests
{
    private static readonly DateTime TotalsDay = new(2026, 4, 1, 0, 0, 0, DateTimeKind.Utc);

    private void SetupSchedule(params BasalSegment[] segments)
    {
        SetupEmptyTreatments();
        _therapySettingsResolverMock
            .Setup(r => r.HasDataAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        ReplaceSchedule(segments);
    }

    private void ReplaceSchedule(params BasalSegment[] segments) =>
        _basalSegmentsMock
            .Setup(s => s.GetSegmentsAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .Returns(() => AsAsync(segments));

    private void SetupFlatSchedule(DateTime start, int days, double rate) =>
        SetupSchedule(new BasalSegment(Mills(start), Mills(start.AddDays(days)), rate, rate, "Default"));

    private async Task<InsulinDeliveryStatistics> InsulinDeliveryOverAsync(DateTime start, int days)
    {
        var result = await CreateController(statisticsService: new StatisticsService(TimeProvider.System))
            .GetInsulinDeliveryStatistics(start, start.AddDays(days));
        return result.Result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeOfType<InsulinDeliveryStatistics>().Subject;
    }

    private async Task<DailyBasalBolusRatioResponse> DailyRatiosOverAsync(DateTime start, int days)
    {
        var result = await CreateController(statisticsService: new StatisticsService(TimeProvider.System))
            .GetDailyBasalBolusRatios(start, start.AddDays(days));
        return result.Result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeOfType<DailyBasalBolusRatioResponse>().Subject;
    }

    [Fact]
    public async Task GetInsulinDeliveryStatistics_WithTempsSeparatedByScheduledTime_CountsTheScheduleBetweenThem()
    {
        SetupFlatSchedule(TotalsDay, 1, 1.0);
        SetupTempBasals(TempsSeparatedByScheduledTime(TotalsDay));

        var delivery = await InsulinDeliveryOverAsync(TotalsDay, 1);

        delivery.TotalBasal.Should().Be(25);
        delivery.ScheduledBasal.Should().Be(23);
        delivery.AdditionalBasal.Should().Be(2);
        delivery.TotalInsulin.Should().Be(25);
        delivery.IsBasalEstimated.Should().BeFalse();
    }

    [Fact]
    public async Task GetInsulinDeliveryStatistics_ForAPumpThatRecordsNoTemps_CountsTheScheduleAsItsBasal()
    {
        SetupFlatSchedule(TotalsDay, 1, 1.0);
        SetupCarbs(TotalsDay.AddHours(12));

        var delivery = await InsulinDeliveryOverAsync(TotalsDay, 1);

        delivery.TotalBasal.Should().Be(24);
        delivery.ScheduledBasal.Should().Be(24);
        delivery.AdditionalBasal.Should().Be(0);
        delivery.IsBasalEstimated.Should().BeFalse();
    }

    [Fact]
    public async Task GetInsulinDeliveryStatistics_WithNoScheduleInForce_KnowsTheTotalButNotTheSplit()
    {
        SetupSchedule();
        SetupTempBasals(TempWithNoScheduledRate(TotalsDay));

        var delivery = await InsulinDeliveryOverAsync(TotalsDay, 1);

        delivery.TotalBasal.Should().Be(4);
        delivery.ScheduledBasal.Should().BeNull();
        delivery.AdditionalBasal.Should().BeNull();
        delivery.IsBasalEstimated.Should().BeTrue();
    }

    [Fact]
    public async Task GetInsulinDeliveryStatistics_WithBasalInjections_DoesNotFillTheSchedule()
    {
        SetupFlatSchedule(TotalsDay, 1, 1.0);
        _basalInjectionRepoMock
            .Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(),
                It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<BasalInjection> { new() { Timestamp = TotalsDay.AddHours(1), Units = 22 } });

        var delivery = await InsulinDeliveryOverAsync(TotalsDay, 1);

        delivery.TotalBasal.Should().Be(22);
        delivery.IsBasalEstimated.Should().BeTrue("no record tells what the basal of the first hour was");
    }

    [Fact]
    public async Task GetDailyBasalBolusRatios_WithTempsSeparatedByScheduledTime_CountsTheScheduleEachDayItRuns()
    {
        SetupFlatSchedule(TotalsDay, 2, 1.0);
        SetupTempBasals(TempsSeparatedByScheduledTime(TotalsDay));
        SetupCarbs(TotalsDay.AddHours(36));

        var ratios = await DailyRatiosOverAsync(TotalsDay, 2);

        ratios.DailyData.Select(d => (d.Date, d.Basal)).Should().Equal(("2026-04-01", 25.0), ("2026-04-02", 24.0));
        ratios.DaysWithData.Should().Be(2);
        ratios.IsBasalEstimated.Should().BeFalse();
    }

    [Fact]
    public async Task GetDailyBasalBolusRatios_ForAPumpThatRecordsNoTemps_CountsTheScheduleEachDay()
    {
        SetupFlatSchedule(TotalsDay, 2, 1.0);
        SetupCarbs(TotalsDay.AddHours(12), TotalsDay.AddHours(36));

        var ratios = await DailyRatiosOverAsync(TotalsDay, 2);

        ratios.DailyData.Select(d => (d.Date, d.Basal)).Should().Equal(("2026-04-01", 24.0), ("2026-04-02", 24.0));
        ratios.IsBasalEstimated.Should().BeFalse();
    }

    [Fact]
    public async Task GetDailyBasalBolusRatios_WithNoScheduleInForce_CountsTheDeliveredBasalAndSaysItIsNotExact()
    {
        SetupSchedule();
        SetupTempBasals(TempWithNoScheduledRate(TotalsDay));

        var ratios = await DailyRatiosOverAsync(TotalsDay, 1);

        ratios.DailyData.Select(d => (d.Date, d.Basal)).Should().Equal(("2026-04-01", 4.0));
        ratios.IsBasalEstimated.Should().BeTrue();
    }

    [Fact]
    public async Task GetMultiPeriodStatistics_WithNoScheduleBetweenTemps_SaysTheBasalTotalIsNotExact()
    {
        var start = DefaultNow.UtcDateTime.AddHours(-24);
        SetupMultiPeriodWithProfile([]);
        SetupTempBasals(TempsSeparatedByScheduledTime(start));

        var delivery = await MultiPeriodLastDayDelivery();

        delivery.IsBasalEstimated.Should().BeTrue();
    }

    [Fact]
    public async Task GetMultiPeriodStatistics_WithTheScheduleBetweenTemps_SaysTheBasalTotalIsExact()
    {
        var start = DefaultNow.UtcDateTime.AddHours(-24);
        SetupMultiPeriodWithProfile(
            [new BasalSegment(Mills(start), Mills(start.AddDays(1)), 1.0, 1.0, "Default")]);
        SetupTempBasals(TempsSeparatedByScheduledTime(start));

        var delivery = await MultiPeriodLastDayDelivery();

        delivery.IsBasalEstimated.Should().BeFalse();
    }

    [Fact]
    public async Task GetMultiPeriodStatistics_WithTooFewReadings_DoesNotReadTheSchedule()
    {
        SetupMultiPeriodWithProfile(
            [new BasalSegment(Mills(DefaultNow.UtcDateTime.AddDays(-1)), Mills(DefaultNow.UtcDateTime), 1.0, 1.0, "Default")]);
        SetupGlucose([]);

        await CreateController(statisticsService: new StatisticsService(TimeProvider.System)).GetMultiPeriodStatistics();

        _basalSegmentsMock.Verify(
            s => s.GetSegmentsAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task GetMultiPeriodStatistics_GivesEachPeriodTheDeviceEventsFromItsStartOn()
    {
        var now = DefaultNow.UtcDateTime;
        var recent = new DeviceEvent { Timestamp = now.AddHours(-1) };
        var older = new DeviceEvent { Timestamp = now.AddDays(-2) };
        var atTheStart = new DeviceEvent { Timestamp = now.AddDays(-1) };
        var passed = new Dictionary<int, List<DeviceEvent>>();
        _statsServiceMock
            .Setup(s => s.CalculatePeriodStatistics(
                It.IsAny<int>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<IReadOnlyCollection<SensorGlucose>>(),
                It.IsAny<IReadOnlyCollection<Bolus>>(), It.IsAny<IReadOnlyCollection<Bolus>>(), It.IsAny<IReadOnlyCollection<TempBasal>>(),
                It.IsAny<PumpSuspensions>(), It.IsAny<IReadOnlyCollection<BasalInjection>>(), It.IsAny<IReadOnlyCollection<CarbIntake>>(),
                It.IsAny<IReadOnlyCollection<DeviceEvent>>(), It.IsAny<DiabetesPopulation>(), It.IsAny<long>(), It.IsAny<TimeZoneInfo?>()))
            .Returns((int days, DateTime _, DateTime _, IReadOnlyCollection<SensorGlucose> _, IReadOnlyCollection<Bolus> _,
                IReadOnlyCollection<Bolus> _, IReadOnlyCollection<TempBasal> _, PumpSuspensions _, IReadOnlyCollection<BasalInjection> _,
                IReadOnlyCollection<CarbIntake> _, IReadOnlyCollection<DeviceEvent> events, DiabetesPopulation _, long _, TimeZoneInfo? _) =>
            {
                passed[days] = [.. events];
                return new PeriodStatistics();
            });
        SetupSchedule();
        var controller = CreateController();
        _deviceEventRepoMock
            .Setup(r => r.GetAllCopiesAsync(
                It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<IReadOnlyCollection<DeviceEventType>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([older, atTheStart, recent]);

        await controller.GetMultiPeriodStatistics();

        passed[1].Should().Equal(atTheStart, recent);
        passed[3].Should().Equal(older, atTheStart, recent);
    }

    [Fact]
    public async Task GetInsulinDeliveryStatistics_ForAPumpThatRecordsNoTemps_CountsNoFillPieceAsABasalRecord()
    {
        SetupSchedule(
            new BasalSegment(Mills(TotalsDay), Mills(TotalsDay.AddHours(6)), 0.8, 0.8, "Default"),
            new BasalSegment(Mills(TotalsDay.AddHours(6)), Mills(TotalsDay.AddHours(18)), 1.2, 1.2, "Default"),
            new BasalSegment(Mills(TotalsDay.AddHours(18)), Mills(TotalsDay.AddDays(1)), 0.9, 0.9, "Default"));
        SetupBoluses(BolusKind.Manual, [new() { Timestamp = TotalsDay.AddHours(2), Insulin = 4.5 }]);

        var delivery = await InsulinDeliveryOverAsync(TotalsDay, 1);

        delivery.TotalBasal.Should().Be(24.6);
        delivery.BasalCount.Should().Be(0);
        delivery.InsulinEventCount.Should().Be(1, "the bolus");
    }

    [Fact]
    public async Task GetPunchCardData_ForAPumpThatRecordsNoTemps_CountsTheSchedule()
    {
        SetupFlatSchedule(TotalsDay, 2, 1.0);
        SetupGlucose([]);
        SetupCarbs(TotalsDay.AddHours(12));

        var card = await PunchCard(new DateOnly(2026, 4, 1), new DateOnly(2026, 4, 1));

        card.Months.Single().Days.Single().TotalBasal.Should().BeApproximately(24, 0.001);
        card.IsBasalEstimated.Should().BeFalse();
    }

    private static T ValueOf<T>(ActionResult<T> result) =>
        result.Result.Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeAssignableTo<T>().Subject;

    [Fact]
    public async Task APeriodWithNothingRecorded_HasNoTotalOnAnyRoute()
    {
        SetupMultiPeriodWithProfile([]);
        SetupFlatSchedule(TotalsDay, 2, 1.0);
        SetupGlucose([]);
        var controller = CreateController(
            statisticsService: new StatisticsService(TimeProvider.System),
            timeProvider: new FakeTimeProvider(new DateTimeOffset(TotalsDay.AddDays(2))));
        var (from, to) = (TotalsDay, TotalsDay.AddDays(2));

        var delivery = ValueOf(await controller.GetInsulinDeliveryStatistics(from, to));
        delivery.NothingRecorded.Should().BeTrue();
        delivery.TotalInsulin.Should().Be(0);
        ValueOf(await controller.GetMultiPeriodStatistics()).LastDay!.InsulinDelivery.Should().BeNull();
        ValueOf(await controller.GetDailyBasalBolusRatios(from, to)).DailyData.Should().BeEmpty();
        ValueOf(await controller.GetHourlyInsulinDelivery(from, to)).DaysWithData.Should().Be(0);
        ValueOf(await controller.GetBasalAnalysis(from, to)).Stats.TotalDelivered.Should().Be(0);
        (await PunchCard(new DateOnly(2026, 4, 1), new DateOnly(2026, 4, 1))).Months.Single().Days.Single()
            .TotalInsulin.Should().BeNull();
    }

    [Fact]
    public async Task ADayWithNothingRecorded_HasNoTotalOfItsOwn_AndItsScheduleStaysInTheAverages()
    {
        SetupFlatSchedule(TotalsDay, 2, 1.0);
        SetupBoluses(BolusKind.Manual, [new() { Timestamp = TotalsDay.AddHours(12), Insulin = 10 }]);

        var ratios = await DailyRatiosOverAsync(TotalsDay, 2);
        var delivery = await InsulinDeliveryOverAsync(TotalsDay, 2);

        ratios.DailyData.Select(d => (d.Date, d.Total)).Should().Equal(("2026-04-01", 34.0));
        ratios.AverageTdd.Should().Be(29);
        delivery.Tdd.Should().Be(29);
        delivery.NothingRecorded.Should().BeFalse();
    }

    [Fact]
    public async Task AShare_IsToldTheHoursLeftToTheSchedule_AndNoSplit_OnEveryRoute()
    {
        SetupMultiPeriodWithProfile([]);
        SetupFlatSchedule(TotalsDay, 1, 1.0);
        SetupBoluses(BolusKind.Manual, [new() { Timestamp = TotalsDay.AddHours(12), Insulin = 10 }]);
        SetupGlucose([]);
        var reader = Mock.Of<ICategoryReadContext>(c => c.IsShare);
        var controller = CreateController(
            statisticsService: new StatisticsService(TimeProvider.System),
            categoryReadContext: reader,
            timeProvider: new FakeTimeProvider(new DateTimeOffset(TotalsDay.AddDays(1))));
        controller.HttpContext.SetShareAccess();
        var (from, to) = (TotalsDay, TotalsDay.AddDays(1));

        foreach (var delivery in new[]
                 {
                     ValueOf(await controller.GetInsulinDeliveryStatistics(from, to)),
                     ValueOf(await controller.GetMultiPeriodStatistics()).LastDay!.InsulinDelivery!,
                 })
        {
            delivery.Tdd.Should().Be(10);
            delivery.BasalScheduleWithheldHours.Should().Be(24);
            delivery.BasalScheduleMissingHours.Should().Be(0);
            (delivery.BasalPercent, delivery.BolusPercent).Should().Be((null, null));
        }

        var ratios = ValueOf(await controller.GetDailyBasalBolusRatios(from, to));
        ratios.BasalScheduleWithheldHours.Should().Be(24);
        (ratios.AverageBasalPercent, ratios.AverageBolusPercent).Should().Be((null, null));
        ratios.DailyData.Should().ContainSingle().Which.BolusPercent.Should().BeNull();

        var hourly = ValueOf(await controller.GetHourlyInsulinDelivery(from, to));
        hourly.BasalScheduleWithheldHours.Should().Be(24);
        hourly.TotalDeliveryPeriods.Afternoon.Units.Should().Be(10);
        hourly.TotalDeliveryPeriods.Afternoon.Percent.Should().BeNull();

        ValueOf(await controller.GetBasalAnalysis(from, to)).BasalScheduleWithheldHours.Should().Be(24);
        ValueOf(await controller.GetPunchCardData(new DateOnly(2026, 4, 1), new DateOnly(2026, 4, 1)))
            .Months.Single().Days.Single().BasalScheduleWithheldHours.Should().Be(24);
        _basalSegmentsMock.Invocations.Should().HaveCountLessThanOrEqualTo(1, "only the scheduled rate per hour asks for the schedule");
    }

    [Fact]
    public async Task GetBasalAnalysis_SaysWhetherTheScheduleLeftTimeUncounted()
    {
        SetupFlatSchedule(TotalsDay, 1, 1.0);
        SetupTempBasals(TempsSeparatedByScheduledTime(TotalsDay));
        var counted = await BasalAnalysisOverAsync();

        ReplaceSchedule();
        var uncounted = await BasalAnalysisOverAsync();

        counted.IsBasalEstimated.Should().BeFalse();
        uncounted.IsBasalEstimated.Should().BeTrue();
    }

    [Fact]
    public async Task GetHourlyInsulinDelivery_SaysWhetherTheScheduleLeftTimeUncounted()
    {
        SetupFlatSchedule(TotalsDay, 1, 1.0);
        SetupTempBasals(TempsSeparatedByScheduledTime(TotalsDay));
        var counted = await HourlyDeliveryOverAsync();

        ReplaceSchedule();
        var uncounted = await HourlyDeliveryOverAsync();

        counted.IsBasalEstimated.Should().BeFalse();
        uncounted.IsBasalEstimated.Should().BeTrue();
    }

    private async Task<BasalAnalysisResponse> BasalAnalysisOverAsync()
    {
        var result = await CreateController(statisticsService: new StatisticsService(TimeProvider.System))
            .GetBasalAnalysis(TotalsDay, TotalsDay.AddDays(1));
        return result.Result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeOfType<BasalAnalysisResponse>().Subject;
    }

    private async Task<HourlyInsulinDeliveryResponse> HourlyDeliveryOverAsync()
    {
        var result = await CreateController(statisticsService: new StatisticsService(TimeProvider.System))
            .GetHourlyInsulinDelivery(TotalsDay, TotalsDay.AddDays(1));
        return result.Result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeOfType<HourlyInsulinDeliveryResponse>().Subject;
    }
}
