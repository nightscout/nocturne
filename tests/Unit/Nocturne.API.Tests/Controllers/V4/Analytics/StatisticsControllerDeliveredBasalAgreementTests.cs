using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Controllers.V4.Analytics;
using Nocturne.API.Extensions;
using Nocturne.API.Reports;
using Nocturne.API.Reports.Datasets;
using Nocturne.API.Services.Analytics;
using Nocturne.API.Services.Caching;
using Nocturne.API.Services.Wrapped;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.API.Tests.Services.Wrapped;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Clinical.Wrapped;
using Nocturne.Core.Contracts.Analytics;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Basal;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Mocks;

namespace Nocturne.API.Tests.Controllers.V4.Analytics;

/// <summary>One person's local day, read by every reader of basal delivery, has one total and one exactness.</summary>
public partial class StatisticsControllerTests
{
    private static readonly TimeZoneInfo NewYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");

    public static TheoryData<string> DaysAroundTheClockChanges => new() { "2026-03-07", "2026-03-08", "2026-10-31", "2026-11-01" };

    private sealed record LocalDay(DateOnly Date, DateTime Start, DateTime End)
    {
        public double Hours => (End - Start).TotalHours;

        public static LocalDay Of(string date)
        {
            var day = DateOnly.ParseExact(date, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
            DateTime Midnight(DateOnly d) => StatisticsService.PunchCardRange(d, d, NewYork).StartUtc;
            return new LocalDay(day, Midnight(day), Midnight(day.AddDays(1)));
        }

        public TempBasal Temp(double fromHours, double toHours, double rate, string? device = null, TempBasalOriginEvidence? evidence = null) => new()
        {
            StartTimestamp = Start.AddHours(fromHours),
            EndTimestamp = Start.AddHours(toHours),
            Rate = rate,
            ScheduledRate = 1.0,
            Origin = TempBasalOrigin.Algorithm,
            OriginEvidence = evidence,
            Device = device,
        };
    }

    [Theory]
    [MemberData(nameof(DaysAroundTheClockChanges))]
    public async Task EveryReader_OfAPumpWithASuspension_CountsTheSameBasal(string date)
    {
        var day = LocalDay.Of(date);
        SetupPerson(
            day,
            temps: [day.Temp(-3, -2, 2.0), day.Temp(2, 4, 2.0)],
            spans: [MockStateSpans.Suspension(Mills(day.Start.AddHours(10)), Mills(day.Start.AddHours(13)))]);

        await EveryReaderShouldCountAsync(day, day.Hours - 5 + 4, onPump: true);
    }

    [Theory]
    [MemberData(nameof(DaysAroundTheClockChanges))]
    public async Task EveryReader_OfAPumpWithGapsBetweenItsTemps_CountsTheSameBasal(string date)
    {
        var day = LocalDay.Of(date);
        SetupPerson(day, temps: [day.Temp(-3, 1, 2.0), day.Temp(5, 6, 0.5), day.Temp(20, 21, 3.0)]);

        await EveryReaderShouldCountAsync(day, day.Hours - 3 + 2 + 0.5 + 3, onPump: true);
    }

    /// <summary>The mirror holds more records, so only the evidence that the other stream is the loop's own ranks it lower.</summary>
    [Theory]
    [MemberData(nameof(DaysAroundTheClockChanges))]
    public async Task EveryReader_OfALoopAndAMirrorOfIt_CountsTheLoopsBasal(string date)
    {
        var day = LocalDay.Of(date);
        SetupPerson(day, temps:
        [
            day.Temp(-3, -2, 2.0, "loop", TempBasalOriginEvidence.Snapshot),
            day.Temp(5, 9, 2.0, "loop", TempBasalOriginEvidence.Snapshot),
            day.Temp(5, 6, 0.5, "mirror"),
            day.Temp(6, 7, 0.5, "mirror"),
            day.Temp(7, 8, 0.5, "mirror"),
        ]);

        await EveryReaderShouldCountAsync(day, day.Hours - 4 + 8, onPump: true);
    }

    [Theory]
    [MemberData(nameof(DaysAroundTheClockChanges))]
    public async Task EveryReader_OfInjectionsWithADoseTheEveningBefore_CountsTheSameBasal(string date)
    {
        var day = LocalDay.Of(date);
        SetupPerson(day, doses:
        [
            new BasalInjection { Timestamp = day.Start.AddHours(-2), Units = 20 },
            new BasalInjection { Timestamp = day.End.AddHours(-2), Units = 20 },
        ]);

        await EveryReaderShouldCountAsync(day, 20, onPump: false);
    }

    /// <summary>The schedule ends six hours into the day, and a temp of 2 U/h runs from the eighth hour to the tenth.</summary>
    [Theory]
    [MemberData(nameof(DaysAroundTheClockChanges))]
    public async Task EveryReader_OfADayWithNoSchedulePastTheMorning_LeavesOutTheSameHours(string date)
    {
        var day = LocalDay.Of(date);
        SetupPerson(day, temps: [day.Temp(-3, -2, 2.0), day.Temp(8, 10, 2.0)]);
        var ends = Mills(day.Start.AddHours(6));
        _basalSegmentsMock
            .Setup(s => s.GetSegmentsAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .Returns((long from, long to, CancellationToken _) =>
                AsAsync(from < ends ? [new BasalSegment(from, Math.Min(to, ends), 1.0, 1.0, "Default")] : Array.Empty<BasalSegment>()));
        var time = new FakeTimeProvider(new DateTimeOffset(day.End));
        var statistics = new StatisticsService(time);
        var controller = CreateController(statisticsService: statistics, timeProvider: time);
        var reader = InsulinDeliveryReaders.Over(
            _tempBasalRepoMock.Object, _basalInjectionRepoMock.Object, time, _bolusRepoMock.Object,
            _stateSpanRepoMock.Object, _basalSegmentsMock.Object);

        var delivery = Served(await controller.GetInsulinDeliveryStatistics(day.Start, day.End));
        var analysis = Served(await controller.GetBasalAnalysis(day.Start, day.End));
        var square = Served(await controller.GetPunchCardData(day.Date, day.Date)).Months.Single().Days.Single();
        var overview = (await YearOverview(reader, statistics, time).GetDailySummaryAsync(day.Date.Year)).Days
            .Single(d => d.Date == day.Date.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));
        var card = Served(await controller.GetPunchCardData(day.Date, day.Date)).Months.Single().Summary!;
        var ratios = Served(await controller.GetDailyBasalBolusRatios(day.Start, day.End));
        var hourly = Served(await controller.GetHourlyInsulinDelivery(day.Start, day.End));
        var figures = new List<(double Basal, double Missing)>
        {
            (card.Tdd!.Value, card.BasalScheduleMissingHours),
            (ratios.DailyData.Sum(d => d.Basal), ratios.BasalScheduleMissingHours),
            (hourly.BasalPeriods.DailyTotal, hourly.BasalScheduleMissingHours),
            (delivery.TotalBasal, delivery.BasalScheduleMissingHours),
            (analysis.Stats.TotalDelivered, analysis.BasalScheduleMissingHours),
            (square.TotalBasal!.Value, square.BasalScheduleMissingHours),
            (overview.TotalBasalUnits ?? double.NaN, overview.BasalScheduleMissingHours),
        };
        if (day.Hours == 24)
        {
            var lastDay = Served(await controller.GetMultiPeriodStatistics()).LastDay!.InsulinDelivery!;
            figures.Add((lastDay.TotalBasal, lastDay.BasalScheduleMissingHours));
        }

        figures.Should().AllSatisfy(f =>
        {
            f.Basal.Should().BeApproximately(6 + 4, 0.011);
            f.Missing.Should().Be(day.Hours - 8);
        });
    }

    /// <summary>
    /// Read at 08:00 for the whole day, with a temp of 2 U/h that has no end and runs since 02:00, or a dose of 24 U at
    /// midnight that acts for 24 hours. The readers of units, not of rates, count a dose whole when it is given.
    /// </summary>
    [Theory]
    [InlineData(true, 2 + 6 * 2)]
    [InlineData(false, 8)]
    public async Task ADayInProgress_CountsABasalRateUpToNow(bool onPump, double units)
    {
        var day = LocalDay.Of("2026-06-10");
        var running = day.Temp(2, 3, 2.0);
        running.EndTimestamp = null;
        if (onPump)
            SetupPerson(day, temps: [day.Temp(-3, -2, 2.0), running]);
        else
            SetupPerson(day, doses: [new BasalInjection { Timestamp = day.Start, Units = 24 }]);
        var time = new FakeTimeProvider(new DateTimeOffset(day.Start.AddHours(8)));
        var statistics = new StatisticsService(time);
        var controller = CreateController(statisticsService: statistics, timeProvider: time);

        var delivered = new Dictionary<string, double>
        {
            ["basal analysis"] = Served(await controller.GetBasalAnalysis(day.Start, day.End)).Stats.TotalDelivered,
            ["hourly"] = Served(await controller.GetHourlyInsulinDelivery(day.Start, day.End)).Hours.Sum(h => h.Basal),
        };
        if (onPump)
        {
            var reader = InsulinDeliveryReaders.Over(
                _tempBasalRepoMock.Object, _basalInjectionRepoMock.Object, time, _bolusRepoMock.Object,
                _stateSpanRepoMock.Object, _basalSegmentsMock.Object);
            delivered["insulin delivery"] = Served(await controller.GetInsulinDeliveryStatistics(day.Start, day.End)).TotalBasal;
            delivered["daily ratios"] = Served(await controller.GetDailyBasalBolusRatios(day.Start, day.End)).DailyData.Single().Basal;
            delivered["punch card"] = Served(await controller.GetPunchCardData(day.Date, day.Date)).Months.Single().Days.Single().TotalBasal!.Value;
            delivered["year overview"] = (await YearOverview(reader, statistics, time).GetDailySummaryAsync(day.Date.Year)).Days
                .Single(d => d.Date == "2026-06-10").TotalBasalUnits ?? double.NaN;
        }

        delivered.Should().AllSatisfy(d => d.Value.Should().BeApproximately(units, 0.011, d.Key));
    }

    /// <summary>The schedule covers the first of two days only, and a temp on each shows a pump.</summary>
    [Fact]
    public async Task ThePunchCard_NamesTheHoursWithNoScheduleOnTheirOwnDay()
    {
        var first = LocalDay.Of("2026-06-10");
        var second = LocalDay.Of("2026-06-11");
        SetupPerson(second, temps: [first.Temp(-3, -2, 2.0), first.Temp(8, 10, 1.0), second.Temp(8, 10, 2.0)]);
        var ends = Mills(first.End);
        _basalSegmentsMock
            .Setup(s => s.GetSegmentsAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .Returns((long from, long to, CancellationToken _) =>
                AsAsync(from < ends ? [new BasalSegment(from, Math.Min(to, ends), 1.0, 1.0, "Default")] : Array.Empty<BasalSegment>()));
        var time = new FakeTimeProvider(new DateTimeOffset(second.End));
        var controller = CreateController(statisticsService: new StatisticsService(time), timeProvider: time);

        var days = Served(await controller.GetPunchCardData(first.Date, second.Date)).Months.Single().Days;

        days.Select(d => (d.TotalBasal!.Value, d.BasalScheduleMissingHours, d.IsBasalEstimated)).Should().Equal((24, 0, false), (4, 22, true));
    }

    private static readonly LocalDay ExtendedDay = LocalDay.Of("2026-06-10");

    /// <summary>
    /// The schedule steps from 1.0 to 0.5 U/h at the day's start. One extended bolus of 2 U/h began an hour before the day
    /// and ends an hour into it, and another runs from the eighth hour to the tenth. Neither reports the rate it ran over.
    /// </summary>
    private void SetupExtendedBoluses(double? scheduledRate = null)
    {
        TempBasal Extended(double from, double to)
        {
            var temp = ExtendedDay.Temp(from, to, 2.0, "openaps://phone");
            (temp.ScheduledRate, temp.Origin, temp.DataSource) = (scheduledRate, TempBasalOrigin.ExtendedBolus, "aaps");
            return temp;
        }

        SetupPerson(ExtendedDay, temps: [ExtendedDay.Temp(-3, -2, 2.0, "openaps://phone"), Extended(-1, 1), Extended(8, 10)]);
        var step = Mills(ExtendedDay.Start);
        _basalSegmentsMock
            .Setup(s => s.GetSegmentsAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .Returns((long from, long to, CancellationToken _) => AsAsync(new BasalSegment[]
                {
                    new(from, Math.Min(to, step), 1.0, 1.0, "Default"),
                    new(Math.Max(from, step), to, 0.5, 0.5, "Default"),
                }.Where(s => s.EndMills > s.StartMills).ToArray()));
    }

    /// <summary>The basal of the day the pump reported, 1 U under each extended bolus, and with the schedule in the other 21 hours.</summary>
    private const double ExtendedDayRecorded = 2, ExtendedDayBasal = ExtendedDayRecorded + 21 * 0.5, ExtendedDayBolus = 4;

    private sealed record ExtendedReaders(
        StatisticsController Controller, InsulinDeliveryReader Reader, IStatisticsService Statistics, FakeTimeProvider Time);

    private ExtendedReaders ReadersOfTheExtendedDay(ICategoryReadContext? context = null)
    {
        var time = new FakeTimeProvider(new DateTimeOffset(ExtendedDay.End));
        var statistics = new StatisticsService(time);
        return new ExtendedReaders(
            CreateController(statisticsService: statistics, timeProvider: time, categoryReadContext: context),
            InsulinDeliveryReaders.Over(
                _tempBasalRepoMock.Object, _basalInjectionRepoMock.Object, time, _bolusRepoMock.Object,
                _stateSpanRepoMock.Object, _basalSegmentsMock.Object, context),
            statistics, time);
    }

    /// <summary>
    /// Each reader alone over records of its own, since one that fills them in place would hide that the next does not.
    /// </summary>
    [Theory]
    [InlineData("insulin delivery", ExtendedDayBasal)]
    [InlineData("multi-period", ExtendedDayBasal)]
    [InlineData("daily ratios", ExtendedDayBasal)]
    [InlineData("punch card", ExtendedDayBasal)]
    [InlineData("hourly", ExtendedDayBasal)]
    [InlineData("report", ExtendedDayBasal)]
    [InlineData("report without therapy.read", ExtendedDayRecorded)]
    [InlineData("year overview", ExtendedDayBasal)]
    [InlineData("year overview of one source", ExtendedDayRecorded)]
    [InlineData("year in review", ExtendedDayBasal)]
    [InlineData("year in review without therapy.read", ExtendedDayRecorded)]
    public async Task EveryReader_OfAnExtendedBolusWithNoScheduledRate_DividesItTheSame(string name, double basal)
    {
        SetupExtendedBoluses();
        var (controller, reader, statistics, time) = ReadersOfTheExtendedDay();
        var day = ExtendedDay;

        (double Basal, double Bolus) split = name switch
        {
            "insulin delivery" => Split(Served(await controller.GetInsulinDeliveryStatistics(day.Start, day.End))),
            "multi-period" => Split(Served(await controller.GetMultiPeriodStatistics()).LastDay!.InsulinDelivery!),
            "daily ratios" => Served(await controller.GetDailyBasalBolusRatios(day.Start, day.End)).DailyData
                .Select(d => (d.Basal, d.Bolus)).Single(),
            "punch card" => Served(await controller.GetPunchCardData(day.Date, day.Date)).Months.Single().Days
                .Select(d => (d.TotalBasal!.Value, d.TotalBolus!.Value)).Single(),
            "hourly" => Served(await controller.GetHourlyInsulinDelivery(day.Start, day.End)).Hours
                .Aggregate((Basal: 0.0, Bolus: 0.0), (sum, h) => (sum.Basal + h.Basal, sum.Bolus + h.ManualBolus)),
            "report" => Split(await ReportFiguresAsync(day, statistics, time)),
            "report without therapy.read" => Split(await ReportFiguresAsync(day, statistics, time, therapy: false)),
            "year overview" => await YearAsync(null),
            "year overview of one source" => await YearAsync(["aaps"]),
            "year in review" => await WrappedSplitAsync(day, reader, therapy: true),
            "year in review without therapy.read" => await WrappedSplitAsync(day, reader, therapy: false),
            _ => throw new ArgumentOutOfRangeException(nameof(name)),
        };

        split.Bolus.Should().BeApproximately(ExtendedDayBolus, 0.011);
        split.Basal.Should().BeApproximately(basal, 0.011);

        static (double Basal, double Bolus) Split(InsulinDeliveryStatistics s) => (s.TotalBasal, s.TotalBolus);

        async Task<(double Basal, double Bolus)> YearAsync(string[]? sources)
        {
            var date = (await YearOverview(reader, statistics, time).GetDailySummaryAsync(day.Date.Year, sources)).Days
                .Single(d => d.Date == "2026-06-10");
            return (date.TotalBasalUnits ?? double.NaN, date.TotalBolusUnits ?? double.NaN);
        }
    }

    /// <summary>
    /// A bolus of 2 U/h that the pump gives beside its basal for two hours, stored with no scheduled rate, alone over the
    /// schedule of 1 U/h or over a temp basal of 3 U/h.
    /// </summary>
    [Theory]
    [InlineData(false, 2)]
    [InlineData(true, 6)]
    public async Task ABolusGivenBesideTheBasal_LeavesTheBasalUnderItWhole(bool overATemp, double under)
    {
        var day = ExtendedDay;
        var beside = day.Temp(8, 10, 2.0, "pump");
        (beside.ScheduledRate, beside.ExtendedBolusRate, beside.Origin) = (null, 2.0, TempBasalOrigin.ExtendedBolus);
        SetupPerson(day, temps: [day.Temp(-3, -2, 2.0, "pump"), beside, .. overATemp ? [day.Temp(8, 10, 3.0, "pump")] : Array.Empty<TempBasal>()]);
        var (controller, _, statistics, time) = ReadersOfTheExtendedDay();

        var recorded = await ReportFiguresAsync(day, statistics, time, therapy: false);
        var ratios = Served(await controller.GetDailyBasalBolusRatios(day.Start, day.End)).DailyData.Single();

        (recorded.TotalBasal, recorded.TotalBolus).Should().Be((under, 4));
        (ratios.Basal, ratios.Bolus).Should().Be((22 + under, 4));
    }

    /// <summary>The schedule divides the dose for a token that may not read it, and the audit says that it was read.</summary>
    [Theory]
    [InlineData(null, new[] { "treatments", "profiles" })]
    [InlineData(1.0, new[] { "treatments" })]
    public async Task AReport_RecordsTheScheduleItDividesABolusBy(double? scheduledRate, string[] audited)
    {
        SetupExtendedBoluses(scheduledRate);
        var (_, _, statistics, time) = ReadersOfTheExtendedDay();
        var log = new ReportReadLog();

        await ReportFiguresAsync(ExtendedDay, statistics, time, therapy: false, log);

        log.Datasets.Should().Equal(audited);
    }

    /// <summary>The rate of the extended bolus above the schedule is no basal rate, so no figure of the page shows it.</summary>
    [Fact]
    public async Task BasalAnalysis_OfAnExtendedBolus_CountsItsBasalPart()
    {
        SetupExtendedBoluses();

        var analysis = Served(await ReadersOfTheExtendedDay().Controller.GetBasalAnalysis(ExtendedDay.Start, ExtendedDay.End));

        analysis.Stats.TotalDelivered.Should().Be(ExtendedDayBasal);
        analysis.Stats.MaxRate.Should().Be(1.0);
        analysis.HourlyPercentiles.Single(h => h.Hour == 8).Median.Should().Be(0.5);
    }

    /// <summary>No schedule is shared, so a share link divides only the extended boluses that report the rate they ran over.</summary>
    [Theory]
    [InlineData(null, 6, 0)]
    [InlineData(1.0, 3, 3)]
    public async Task AShareLink_DividesAnExtendedBolusByItsOwnRateOnly(double? scheduledRate, double basal, double bolus)
    {
        var context = new CategoryReadContext();
        context.MarkShare();
        SetupExtendedBoluses(scheduledRate);
        var controller = ReadersOfTheExtendedDay(context).Controller;
        controller.HttpContext.SetShareAccess();

        var delivery = Served(await controller.GetInsulinDeliveryStatistics(ExtendedDay.Start, ExtendedDay.End));
        var ratios = Served(await controller.GetDailyBasalBolusRatios(ExtendedDay.Start, ExtendedDay.End)).DailyData.Single();
        var analysis = Served(await controller.GetBasalAnalysis(ExtendedDay.Start, ExtendedDay.End));

        (delivery.TotalBasal, delivery.TotalBolus).Should().Be((basal, bolus));
        (ratios.Basal, ratios.Bolus).Should().Be((basal, bolus));
        analysis.Stats.TotalDelivered.Should().Be(6);
    }

    private void SetupPerson(LocalDay day, TempBasal[]? temps = null, StateSpan[]? spans = null, BasalInjection[]? doses = null)
    {
        SetupGlucose([.. Enumerable.Range(1, 24).Select(i => new SensorGlucose { Timestamp = day.End.AddMinutes(-5 * i), Mgdl = 120 })]);
        SetupEmptyTreatments();
        PumpDeliveryStores.HoldTempBasals(_tempBasalRepoMock, temps ?? []);
        PumpDeliveryStores.HoldBoluses(_bolusRepoMock);
        PumpDeliveryStores.HoldBasalInjections(_basalInjectionRepoMock, doses ?? []);
        PumpDeliveryStores.HoldPumpModeLikeTheRepository(_stateSpanRepoMock, spans ?? []);
        _therapySettingsResolverMock
            .Setup(r => r.GetTimezoneAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(NewYork.Id);
        _therapySettingsResolverMock
            .Setup(r => r.HasDataAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _basalSegmentsMock
            .Setup(s => s.GetSegmentsAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .Returns((long from, long to, CancellationToken _) => AsAsync([new BasalSegment(from, to, 1.0, 1.0, "Default")]));
    }

    private async Task EveryReaderShouldCountAsync(LocalDay day, double units, bool onPump)
    {
        var time = new FakeTimeProvider(new DateTimeOffset(day.End));
        var statistics = new StatisticsService(time);
        var controller = CreateController(statisticsService: statistics, timeProvider: time);
        var reader = InsulinDeliveryReaders.Over(
            _tempBasalRepoMock.Object, _basalInjectionRepoMock.Object, time, _bolusRepoMock.Object,
            _stateSpanRepoMock.Object, _basalSegmentsMock.Object);
        var key = day.Date.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        var totals = new Dictionary<string, (double Basal, bool IsEstimated)>();

        var delivery = Served(await controller.GetInsulinDeliveryStatistics(day.Start, day.End));
        totals["insulin delivery"] = (delivery.TotalBasal, delivery.IsBasalEstimated);

        var ratios = Served(await controller.GetDailyBasalBolusRatios(day.Start, day.End));
        totals["daily ratios"] = (ratios.DailyData.Single(d => d.Date == key).Basal, ratios.IsBasalEstimated);

        var card = Served(await controller.GetPunchCardData(day.Date, day.Date));
        var square = card.Months.Single().Days.Single();
        totals["punch card"] = (square.TotalBasal!.Value, square.IsBasalEstimated);

        // This one covers the 24 hours to now, which are the local day only when the clocks do not change in it.
        if (day.Hours == 24)
        {
            var lastDay = Served(await controller.GetMultiPeriodStatistics()).LastDay!.InsulinDelivery!;
            totals["multi-period"] = (lastDay.TotalBasal, lastDay.IsBasalEstimated);
        }

        var report = await ReportFiguresAsync(day, statistics, time);
        totals["report"] = (report.TotalBasal, report.IsBasalEstimated);

        totals["year in review"] = await WrappedBasalAsync(day, reader);

        var overview = (await YearOverview(reader, statistics, time).GetDailySummaryAsync(day.Date.Year)).Days.Single(d => d.Date == key);
        totals["year overview"] = (overview.TotalBasalUnits ?? double.NaN, overview.IsBasalEstimated);

        // These two spread a dose over the time to the next one, so on a day the clocks change they are not the units given.
        if (onPump || day.Hours == 24)
        {
            var analysis = Served(await controller.GetBasalAnalysis(day.Start, day.End));
            totals["basal analysis"] = (analysis.Stats.TotalDelivered, analysis.IsBasalEstimated);

            var hourly = Served(await controller.GetHourlyInsulinDelivery(day.Start, day.End));
            hourly.Hours.Sum(h => h.Basal).Should().BeApproximately(units, 24 * 0.01, "each hour is rounded to 0.01 U");
            hourly.IsBasalEstimated.Should().BeFalse();
        }

        if (onPump)
        {
            var pump = await reader.PumpDeliveredAsync(day.Start, day.End, 5000, CancellationToken.None);
            totals["reservoir"] = (pump.BasalUnits, pump.UncountedTime > TimeSpan.Zero);
        }

        totals.Should().AllSatisfy(t =>
        {
            t.Value.Basal.Should().BeApproximately(units, 0.011, t.Key);
            t.Value.IsEstimated.Should().BeFalse(t.Key);
        });
    }

    private static T Served<T>(ActionResult<T> result) =>
        result.Result.Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeOfType<T>().Subject;

    private async Task<InsulinDeliveryStatistics> ReportFiguresAsync(
        LocalDay day, IStatisticsService statistics, TimeProvider time, bool therapy = true, ReportReadLog? log = null)
    {
        await using var services = new ServiceCollection()
            .AddSingleton(_bolusRepoMock.Object)
            .AddSingleton(_carbIntakeRepoMock.Object)
            .AddSingleton(_tempBasalRepoMock.Object)
            .AddSingleton(_basalInjectionRepoMock.Object)
            .AddSingleton(_stateSpanRepoMock.Object)
            .AddSingleton(_basalSegmentsMock.Object)
            .AddSingleton(statistics)
            .AddSingleton(time)
            .AddAnalyticsReaders()
            .BuildServiceProvider();
        var request = new ReportDatasetRequest(
            new GlucoseStatisticsParameters(), ReportPanelKind.StatTiles, new DateTimeOffset(day.Start), new DateTimeOffset(day.End), false,
            new HashSet<string>([Scope.GlucoseRead, Scope.TreatmentsRead, .. therapy ? [Scope.TherapyRead] : Array.Empty<string>()]),
            services, log ?? new ReportReadLog(), RunCache: null, Now: time.GetUtcNow());
        return (await new ReportRunCache().InsulinFiguresAsync(request, CancellationToken.None))!;
    }

    private static async Task<WrappedSources> WrappedSourcesAsync(LocalDay day, InsulinDeliveryReader reader, bool therapy) =>
        await new WrappedDataReaderTests.Harness().Reader(reader).ReadAsync(
            new WrappedReadRequest(
                day.Start, day.End, new WrappedWindow(day.Date, day.Date), NewYork,
                WrappedAccess.Of(
                    new HashSet<string>(
                        [Scope.ReportsRead, Scope.GlucoseRead, Scope.TreatmentsRead, .. therapy ? [Scope.TherapyRead] : Array.Empty<string>()]),
                    true),
                Guid.NewGuid()),
            CancellationToken.None);

    private static async Task<(double Basal, double Bolus)> WrappedSplitAsync(LocalDay day, InsulinDeliveryReader reader, bool therapy)
    {
        var sources = await WrappedSourcesAsync(day, reader, therapy);
        var insulin = WrappedInsulin.Build(
            sources.Insulin!.Insulin.TempBasals.Concat(sources.ScheduledFill ?? []), [], Mills(day.End));
        var (from, to) = (Mills(day.Start), Mills(day.End));
        double Units(Func<BasalPiece, double?> rate) =>
            insulin.Pieces.Sum(p => (rate(p) ?? 0) * Math.Max(0, Math.Min(p.End, to) - Math.Max(p.Start, from)) / 3_600_000.0);
        return (Units(p => p.Basal), Units(p => p.Bolus));
    }

    private static async Task<(double Basal, bool IsEstimated)> WrappedBasalAsync(LocalDay day, InsulinDeliveryReader reader)
    {
        var sources = await WrappedSourcesAsync(day, reader, therapy: true);
        var records = sources.Insulin!.Insulin;
        var pump = StatisticsService.DeliveredWithin(
            records.TempBasals.Concat(sources.ScheduledFill ?? []), records.Suspensions, day.Start, Mills(day.End));
        var injected = records.BasalInjections.Where(i => i.Timestamp >= day.Start && i.Timestamp < day.End).Sum(i => i.Units);
        return (pump.Sum(p => StatisticsService.GetTempBasalInsulin(p) ?? 0) + injected, sources.ScheduledFill is null);
    }

    private DataOverviewService YearOverview(InsulinDeliveryReader reader, IStatisticsService statistics, TimeProvider time)
    {
        var database = $"agreement_{Guid.NewGuid()}";
        var tenant = Guid.NewGuid();
        var contexts = new Mock<INocturneDbContextFactory>();
        contexts.Setup(f => f.CreateAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            var context = TestDbContextFactory.CreateInMemoryContext(database);
            context.TenantId = tenant;
            return context;
        });
        return new DataOverviewService(
            DataOverviewReaders.Over(contexts.Object),
            new TenantClockResolver(
                _therapySettingsResolverMock.Object, new CategoryReadContext(), new ShareClockDouble(_therapySettingsResolverMock.Object),
                NullLogger<TenantClockResolver>.Instance),
            statistics,
            Mock.Of<IPatientRecordRepository>(),
            reader,
            TestTenantCache.Create(tenantId: tenant),
            time,
            NullLogger<DataOverviewService>.Instance);
    }
}
