using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Clinical.Tests.Statistics;

public class StatisticsServiceReportsTests
{
    private readonly StatisticsService _service = new(TimeProvider.System);
    private static readonly DateTime June1 = new(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTimeOffset Now = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static SensorGlucose Reading(DateTime at, double mgdl, Guid? device = null) =>
        new() { Timestamp = at, Mgdl = mgdl, PatientDeviceId = device };

    private PunchCardResponse PunchCard(
        IEnumerable<SensorGlucose> glucose,
        DateOnly from,
        DateOnly to,
        TimeZoneInfo? zone = null,
        DateTimeOffset? now = null,
        IEnumerable<Bolus>? boluses = null,
        IEnumerable<CarbIntake>? carbs = null) =>
        _service.CalculatePunchCard(
            glucose, boluses ?? [], [], carbs ?? [], [], PumpSuspensions.None, [],
            from, to, zone ?? TimeZoneInfo.Utc, now ?? Now);

    [Fact]
    public void PunchCard_MarksTheEntryAfterMissingReadings()
    {
        var midnight = new DateTime(2026, 1, 5, 0, 0, 0, DateTimeKind.Utc);
        double[] minutes = [0, 5, 10, 15, 60, 65, 70];

        var card = PunchCard(
            minutes.Select(m => new SensorGlucose { Timestamp = midnight.AddMinutes(m), Mgdl = 110 }).Reverse(),
            new DateOnly(2026, 1, 5), new DateOnly(2026, 1, 5));

        card.Months.Single().Days.Single().Entries.Select(e => e.StartsRun)
            .Should().Equal(false, false, false, false, true, false, false);
    }

    [Fact]
    public void Buckets_PutARecordInEveryWindowContainingIt()
    {
        PunchCardDayWindow[] windows = [new(0, 99), new(60, 159), new(100, 199)];
        long[] records = [10, 70, 99, 100, 120, 160, 250];

        var buckets = PunchCardDayBuckets.Bucket(records, windows, r => r);

        buckets.Select(b => b.ToArray()).Should().BeEquivalentTo(
            windows.Select(w => records.Where(r => r >= w.StartMs && r <= w.EndMs).ToArray()),
            options => options.WithStrictOrdering());
    }

    [Fact]
    public void Buckets_HandleWindowsThatAreNotAscending()
    {
        PunchCardDayWindow[] windows = [new(100, 199), new(0, 149), new(120, 130), new(300, 399)];
        long[] records = [5, 100, 125, 149, 150, 199, 200, 350, 400];

        var buckets = PunchCardDayBuckets.Bucket(records, windows, r => r);

        buckets.Select(b => b.ToArray()).Should().BeEquivalentTo(
            windows.Select(w => records.Where(r => r >= w.StartMs && r <= w.EndMs).ToArray()),
            options => options.WithStrictOrdering());
    }

    [Fact]
    public void ContributingDevices_CountsEachCgmsReadingsAndTheUnattributedOnes()
    {
        var a = new PatientDevice { Id = Guid.NewGuid(), DeviceCategory = DeviceCategory.CGM, Model = "A" };
        var idle = new PatientDevice { Id = Guid.NewGuid(), DeviceCategory = DeviceCategory.CGM, Model = "Idle" };
        var pump = new PatientDevice { Id = Guid.NewGuid(), DeviceCategory = DeviceCategory.InsulinPump, Model = "P" };

        var result = _service.CalculateContributingDevices(
            [(a.Id, 2), (null, 1), (pump.Id, 1)],
            [a, idle, pump]);

        result.Select(d => (d.PatientDeviceId, d.Name, d.ReadingCount))
            .Should().Equal((a.Id, (string?)"A", 2), (null, (string?)null, 1));
    }

    [Fact]
    public void ContributingDevices_IsEmptyWithoutReadings()
    {
        _service.CalculateContributingDevices([], [new PatientDevice { Id = Guid.NewGuid(), DeviceCategory = DeviceCategory.CGM }])
            .Should().BeEmpty();
    }

    [Theory]
    [InlineData(9, false)]
    [InlineData(10, true)]
    public void HasSufficientPeriodData_NeedsTenReadings(int count, bool expected) =>
        StatisticsService.HasSufficientPeriodData(count).Should().Be(expected);

    private PeriodStatistics Period(
        int readings,
        IReadOnlyCollection<Bolus>? boluses = null,
        IReadOnlyCollection<CarbIntake>? carbs = null,
        DiabetesPopulation? population = null,
        IReadOnlyCollection<SensorGlucose>? entries = null) =>
        _service.CalculatePeriodStatistics(
            1, June1, June1.AddDays(1),
            entries ?? Enumerable.Range(0, readings).Select(i => Reading(June1.AddMinutes(5 * i), 120)).ToList(),
            boluses ?? [], [], [], PumpSuspensions.None, [], carbs ?? [], [], population ?? TargetGroups.Default,
            new DateTimeOffset(June1.AddDays(1), TimeSpan.Zero).ToUnixTimeMilliseconds(), TimeZoneInfo.Utc);

    [Theory]
    [InlineData(DiabetesPopulation.PregnancyType1, 140, 50)]
    [InlineData(DiabetesPopulation.Type1Adult, 180, 100)]
    public void PeriodStatistics_JudgeTimeInRangeByThePopulationTheyAreGiven(
        DiabetesPopulation population, double targetTop, double percentInTarget)
    {
        var entries = Enumerable.Range(0, 288)
            .Select(i => Reading(June1.AddMinutes(5 * i), i % 2 == 0 ? 120 : 160))
            .ToList();

        var analytics = Period(288, population: population, entries: entries).Analytics!;

        analytics.TimeInRange.Thresholds!.TargetTop.Should().Be(targetTop);
        analytics.TimeInRange.Percentages.Target.Should().BeApproximately(percentInTarget, 0.5);
    }

    [Fact]
    public void PeriodStatistics_BelowTheReadingMinimum_HasItsInsulinAndCarbsButNoGlucoseFigure()
    {
        var period = Period(
            9,
            [new Bolus { Timestamp = June1, Insulin = 1 }],
            [new CarbIntake { Timestamp = June1, Carbs = 10 }]);

        period.HasSufficientData.Should().BeFalse();
        period.EntryCount.Should().Be(9);
        period.TreatmentCount.Should().Be(2);
        period.Analytics.Should().BeNull();
        period.Gmi.Should().BeNull();
        period.InsulinDelivery!.Tdd.Should().Be(1);
        period.TreatmentSummary!.Totals.Food.Carbs.Should().Be(10);
        period.PeriodDays.Should().Be(1);
    }

    [Fact]
    public void PeriodStatistics_AtTheMinimumDerivesGmiFromTheMeanAndSharesItsReliability()
    {
        var period = Period(10);

        period.HasSufficientData.Should().BeTrue();
        period.Gmi!.Value.Should().Be(_service.CalculateGMI(120).Value);
        period.Reliability.Should().BeSameAs(period.Analytics!.Reliability);
        period.Gmi.Reliability.Should().BeSameAs(period.Reliability);
        period.TreatmentSummary.Should().NotBeNull();
        period.InsulinDelivery.Should().NotBeNull();
    }

    [Fact]
    public void PunchCardRange_EndsOneTickBeforeTheNextLocalMidnight()
    {
        var sydney = TimeZoneInfo.FindSystemTimeZoneById("Australia/Sydney");

        var (start, end) = StatisticsService.PunchCardRange(new DateOnly(2026, 9, 1), new DateOnly(2026, 9, 30), sydney);

        start.Should().Be(new DateTime(2026, 8, 31, 14, 0, 0, DateTimeKind.Utc));
        end.Should().Be(new DateTime(2026, 9, 30, 14, 0, 0, DateTimeKind.Utc).AddTicks(-1));
    }

    [Theory]
    [InlineData(2026, 10, 25, 1792879200000L, 1792969200000L)]
    [InlineData(2026, 3, 29, 1774738800000L, 1774821600000L)]
    [InlineData(2026, 6, 10, 1781042400000L, 1781128800000L)]
    public void PunchCard_BoundsEachDayByItsOwnLocalMidnights(int year, int month, int day, long start, long end)
    {
        var berlin = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");
        var date = new DateOnly(year, month, day);

        var punchCardDay = PunchCard([], date, date, berlin).Months.Single().Days.Single();

        punchCardDay.Timestamp.Should().Be(start);
        punchCardDay.EndTimestamp.Should().Be(end);
    }

    [Fact]
    public void PunchCard_TakesDayBoundsFromTheTenantZoneNotTheHostZone()
    {
        var auckland = TimeZoneInfo.FindSystemTimeZoneById("Pacific/Auckland");
        var date = new DateOnly(2026, 6, 10);

        var punchCardDay = PunchCard([], date, date, auckland).Months.Single().Days.Single();

        punchCardDay.Timestamp.Should().Be(new DateTimeOffset(2026, 6, 10, 0, 0, 0, TimeSpan.FromHours(12)).ToUnixTimeMilliseconds());
        punchCardDay.EndTimestamp.Should().Be(new DateTimeOffset(2026, 6, 11, 0, 0, 0, TimeSpan.FromHours(12)).ToUnixTimeMilliseconds());
    }

    [Fact]
    public void PunchCard_ReportsAnEmptyDayAsZeroesAndAMonthWithoutReadingsWithoutSummary()
    {
        var withData = PunchCard([Reading(June1.AddHours(1), 100)], new DateOnly(2026, 6, 1), new DateOnly(2026, 6, 2));
        var empty = withData.Months.Single().Days.Single(d => d.Date == "2026-06-02");

        empty.TotalReadings.Should().Be(0);
        empty.AverageGlucose.Should().Be(0);
        empty.InRangePercent.Should().Be(0);
        withData.Months.Single().Summary!.DayCount.Should().Be(1);

        var none = PunchCard([], new DateOnly(2026, 6, 1), new DateOnly(2026, 6, 2));
        none.Months.Single().Summary.Should().BeNull();
        none.GlobalMaxInsulin.Should().Be(0);
    }

    [Fact]
    public void PunchCard_DerivesEachBandsCountFromItsPercentage()
    {
        double[] values = [50, 65, 100, 100, 150, 200, 300];
        var readings = values.Select((v, i) => Reading(June1.AddMinutes(5 * i), v)).ToList();
        readings.Add(Reading(June1.AddDays(1).AddHours(1), 100));

        var month = PunchCard(readings, new DateOnly(2026, 6, 1), new DateOnly(2026, 6, 2)).Months.Single();

        var day = month.Days.First();
        (day.VeryLowCount, day.LowCount, day.InRangeCount, day.HighCount, day.VeryHighCount)
            .Should().Be((1, 1, 3, 1, 1));
        month.Summary!.TotalReadings.Should().Be(8);
        month.Summary.InRangePercent.Should().BeApproximately(4.0 / 8 * 100, 1e-9);
        month.Summary.AvgGlucose.Should().BeApproximately((values.Sum() + 100) / 8, 1e-9);
    }

    [Fact]
    public void PunchCard_WeighsTheMonthByCoveredTimeAcrossASensorSwap()
    {
        // A one-minute sensor with a 100-minute low on the first day, a five-minute sensor in range
        // on the second.
        var oneMinute = Enumerable.Range(0, 1440)
            .Select(m => Reading(June1.AddMinutes(m), m is >= 180 and < 280 ? 60 : 120));
        var fiveMinute = Enumerable.Range(0, 288)
            .Select(i => Reading(June1.AddDays(1).AddMinutes(i * 5), 120));

        var summary = PunchCard(
            oneMinute.Concat(fiveMinute), new DateOnly(2026, 6, 1), new DateOnly(2026, 6, 2))
            .Months.Single().Summary!;

        summary.LowPercent.Should().BeApproximately(100.0 / 2880 * 100, 0.01);
        summary.InRangePercent.Should().BeApproximately(100 - 100.0 / 2880 * 100, 0.01);
    }

    [Fact]
    public void PunchCard_AveragesTddOverTheDaysOfTheCurrentMonthThatAreOver()
    {
        var bolus = new Bolus { Timestamp = June1.AddHours(12), Insulin = 12 };
        var readings = Enumerable.Range(1, 10).Select(d => Reading(June1.AddDays(d - 1).AddHours(1), 100)).ToList();

        var summary = PunchCard(
            readings, new DateOnly(2026, 6, 1), new DateOnly(2026, 6, 30),
            now: new DateTimeOffset(2026, 6, 10, 12, 0, 0, TimeSpan.Zero),
            boluses: [bolus]).Months.Single().Summary!;

        summary.Tdd.Should().BeApproximately(12.0 / 9, 1e-9);
    }

    [Fact]
    public void PunchCard_SplitsMonthsAtLocalMidnightAndTakesGlobalMaximaAcrossThem()
    {
        var sydney = TimeZoneInfo.FindSystemTimeZoneById("Australia/Sydney");
        var lastOfSeptember = TimeZoneInfo.ConvertTimeToUtc(new DateTime(2026, 9, 30, 23, 59, 0), sydney);
        var firstOfOctober = TimeZoneInfo.ConvertTimeToUtc(new DateTime(2026, 10, 1, 0, 0, 0), sydney);

        var response = PunchCard(
            [Reading(lastOfSeptember, 100), Reading(firstOfOctober, 200)],
            new DateOnly(2026, 9, 30), new DateOnly(2026, 10, 1), sydney,
            carbs:
            [
                new CarbIntake { Timestamp = lastOfSeptember, Carbs = 30 },
                new CarbIntake { Timestamp = firstOfOctober, Carbs = 10 },
            ]);

        response.Months.Select(m => m.MonthName).Should().Equal("September", "October");
        response.Months.Select(m => m.MaxCarbs).Should().Equal(30, 10);
        response.GlobalMaxCarbs.Should().Be(30);
        response.DateRange.From.Should().Be(new DateTime(2026, 9, 29, 14, 0, 0, DateTimeKind.Utc).ToString("o"));
    }

    private static IEnumerable<SensorGlucose> Every(int minutes, DateTime from, double hours) =>
        Enumerable.Range(0, (int)(hours * 60 / minutes)).Select(i => Reading(from.AddMinutes(i * minutes), 120));

    [Fact]
    public void PunchCard_CoverageFollowsTheSensorsCadenceAndMarksADayUnderSeventyPercentLow()
    {
        var response = PunchCard(
            [.. Every(15, June1, 24), .. Every(5, June1.AddDays(1), 8)],
            new DateOnly(2026, 6, 1), new DateOnly(2026, 6, 3));

        var days = response.Months.SelectMany(m => m.Days).OrderBy(d => d.Timestamp).ToList();
        days[0].CoveragePercent.Should().Be(100, "a reading every 15 minutes covers the day as one every 5 minutes would");
        days[0].IsLowCoverage.Should().BeFalse();
        days[1].CoveragePercent.Should().BeApproximately(33.3, 0.5);
        days[1].IsLowCoverage.Should().BeTrue();
        days[2].CoveragePercent.Should().Be(0);
        days[2].IsLowCoverage.Should().BeFalse("a day with no readings has no figures to wash out");
    }

    [Fact]
    public void PunchCard_CoverageOfTodayRunsToNowAndADayToComeHasNone()
    {
        var response = PunchCard(
            Every(5, June1, 12), new DateOnly(2026, 6, 1), new DateOnly(2026, 6, 2), now: June1.AddHours(12));

        var days = response.Months.SelectMany(m => m.Days).OrderBy(d => d.Timestamp).ToList();
        days[0].CoveragePercent.Should().Be(100);
        days[0].IsLowCoverage.Should().BeFalse();
        days[1].CoveragePercent.Should().BeNull();
        days[1].IsLowCoverage.Should().BeFalse();
    }

    [Fact]
    public void PunchCard_ADayCoveredExactlySeventyPercentIsNotLow()
    {
        var response = PunchCard(
            Every(5, June1, 7), new DateOnly(2026, 6, 1), new DateOnly(2026, 6, 1), now: June1.AddHours(11));

        var day = response.Months.Single().Days.Single();
        day.CoveragePercent.Should().Be(70, "seven hours of readings over the ten hours to an hour before now");
        day.IsLowCoverage.Should().BeFalse("the minimum is the least coverage that is enough");
    }

    [Theory]
    [InlineData(6.75, 100)]
    [InlineData(7, 100)]
    [InlineData(9, 75)]
    public void PunchCard_TodayDoesNotCountUpToAnHourAfterItsLastReading(double nowHours, double coverage)
    {
        var response = PunchCard(
            Every(5, June1, 6), new DateOnly(2026, 6, 1), new DateOnly(2026, 6, 1), now: June1.AddHours(nowHours));

        response.Months.Single().Days.Single().CoveragePercent.Should().Be(coverage,
            "the readings after the last one may not be uploaded yet, for an hour at most");
    }

    [Fact]
    public void PunchCard_APastDayCountsTheTimeAfterItsLastReading()
    {
        var response = PunchCard(Every(5, June1, 23.5), new DateOnly(2026, 6, 1), new DateOnly(2026, 6, 1));

        response.Months.Single().Days.Single().CoveragePercent.Should().BeApproximately(97.9, 0.05);
    }

    [Theory]
    [InlineData(2026, 10, 4, 23)]
    [InlineData(2026, 4, 5, 25)]
    public void PunchCard_CoverageMeasuresADaylightSavingDayByItsOwnLength(int year, int month, int day, double hours)
    {
        var sydney = TimeZoneInfo.FindSystemTimeZoneById("Australia/Sydney");
        var midnight = TimeZoneInfo.ConvertTimeToUtc(new DateTime(year, month, day), sydney);
        var date = new DateOnly(year, month, day);

        var full = PunchCard(Every(5, midnight, hours), date, date, sydney);
        var hourShort = PunchCard(Every(5, midnight, hours - 1), date, date, sydney);

        full.Months.Single().Days.Single().CoveragePercent.Should().Be(100);
        hourShort.Months.Single().Days.Single().CoveragePercent.Should().BeApproximately(
            (hours - 1) / hours * 100, 0.05);
    }

    [Fact]
    public void PunchCard_ADayThatStartsNowHasNoCoverageYet()
    {
        var response = PunchCard(
            Every(5, June1, 24), new DateOnly(2026, 6, 1), new DateOnly(2026, 6, 2), now: June1.AddDays(1));

        var days = response.Months.SelectMany(m => m.Days).OrderBy(d => d.Timestamp).ToList();
        days[0].CoveragePercent.Should().Be(100);
        days[1].CoveragePercent.Should().BeNull();
        days[1].IsLowCoverage.Should().BeFalse();
    }

    [Fact]
    public void PunchCard_StopsWhenCancelled()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var act = () => _service.CalculatePunchCard(
            [], [], [], [], [], PumpSuspensions.None, [], new DateOnly(2026, 6, 1), new DateOnly(2026, 6, 2),
            TimeZoneInfo.Utc, Now, cts.Token);

        act.Should().Throw<OperationCanceledException>();
    }

    private static TempBasal Temp(double fromHours, double toHours, double rate, double schedule, TempBasalOrigin origin, string device) => new()
    {
        Id = Guid.NewGuid(),
        StartTimestamp = June1.AddHours(fromHours),
        EndTimestamp = June1.AddHours(toHours),
        Rate = rate,
        ScheduledRate = schedule,
        Origin = origin,
        Device = device,
    };

    [Fact]
    public void PunchCard_PairsADinnerWithTheExtendedBolusPiecesOnBothSidesOfMidnightAndCountsItsInsulin()
    {
        var extended = Temp(23.75, 25.75, 2.0, 1.0, TempBasalOrigin.ExtendedBolus, "pump");
        var loop = new[]
        {
            Temp(24.5, 24 + 40 / 60.0, 1.0, 1.0, TempBasalOrigin.Algorithm, "loop"),
            Temp(24 + 40 / 60.0, 24.75, 1.0, 1.0, TempBasalOrigin.Algorithm, "loop"),
        };
        var dinner = new CarbIntake { Id = Guid.NewGuid(), Carbs = 50, Timestamp = June1.AddHours(23 + 40 / 60.0) };

        var card = _service.CalculatePunchCard(
            [], [], [], [dinner], [extended, .. loop], PumpSuspensions.None, [],
            new DateOnly(2026, 6, 1), new DateOnly(2026, 6, 2), TimeZoneInfo.Utc, Now);

        var days = card.Months.SelectMany(m => m.Days).OrderBy(d => d.Timestamp).ToList();
        days[0].CarbToInsulinRatio.Should().Be(28.6, "50 g over the 0.75 U before and 1 U after the loop's records, which take 00:30 to 00:45");
        days[1].CarbToInsulinRatio.Should().BeNull();
        days[0].TotalBolus.Should().Be(0.25, "the 0.75 U piece runs 15 of its 45 minutes before midnight");
        days[0].TotalInsulin.Should().Be(0.5, "0.25 U of extended bolus and 0.25 U of its scheduled part");
        days[1].TotalBolus.Should().Be(1.5);
    }

    [Fact]
    public void PeriodStatistics_TreatmentSummaryRatioMatchesTheDeliveryRatioForAnExtendedBolusMeal()
    {
        var extended = Temp(12, 14, 2.0, 1.0, TempBasalOrigin.ExtendedBolus, "pump");
        var meal = new CarbIntake { Id = Guid.NewGuid(), Carbs = 50, Timestamp = June1.AddHours(12) };
        var entries = Enumerable.Range(0, 20)
            .Select(i => Reading(June1.AddMinutes(5 * i), 120))
            .ToList();

        var statistics = _service.CalculatePeriodStatistics(
            1, June1, June1.AddDays(1), entries, [], [], [extended], PumpSuspensions.None, [], [meal], [], TargetGroups.Default,
            new DateTimeOffset(June1.AddDays(1)).ToUnixTimeMilliseconds(), TimeZoneInfo.Utc);

        statistics.InsulinDelivery!.IcRatio.Should().Be(25.0);
        statistics.TreatmentSummary!.CarbToInsulinRatio.Should().Be(statistics.InsulinDelivery.IcRatio);
    }

    private static SensorGlucose Past(DateTime at, SensorRangeSide side) =>
        new() { Timestamp = at, Mgdl = side == SensorRangeSide.Below ? 39 : 401, OutsideSensorRange = side };

    /// <summary>The share is of time, so a one-minute sensor's LOW does not outweigh a five-minute sensor's readings.</summary>
    [Fact]
    public void ThePartOfThePeriodPastTheSensorsRange_IsSaidBesideTheFiguresItMakesEstimates()
    {
        SensorGlucose[] readings =
        [
            .. Enumerable.Range(0, 12).Select(i => Reading(June1.AddMinutes(5 * i), 110)),
            .. Enumerable.Range(12, 9).Select(i => Past(June1.AddMinutes(5 * i), SensorRangeSide.Above)),
            .. Enumerable.Range(21, 3).Select(i => Past(June1.AddMinutes(5 * i), SensorRangeSide.Below)),
        ];

        var analysis = _service.AnalyzeGlucoseDataExtended(readings, [], [], 1, June1, June1.AddDays(1));

        analysis.TimeInRange.OutsideSensorRange.Should().Be(new SensorRangeShare(12.5, 37.5));
        analysis.BasicStats.MinOutsideSensorRange.Should().Be(SensorRangeSide.Below);
        analysis.BasicStats.MaxOutsideSensorRange.Should().Be(SensorRangeSide.Above);
        analysis.BasicStats.Count.Should().Be(24, "the readings still count");
        analysis.TimeInRange.Percentages.VeryHigh.Should().Be(37.5);

        var day = PunchCard(readings, new DateOnly(2026, 6, 1), new DateOnly(2026, 6, 1)).Months.Single();
        day.Days.Single().OutsideSensorRange.Should().Be(new SensorRangeShare(12.5, 37.5));
    }

    [Fact]
    public void AMonthsShare_WeighsEachDayByTheTimeItsReadingsCover()
    {
        SensorGlucose[] readings =
        [
            .. Enumerable.Range(0, 30).Select(i => Reading(June1.AddMinutes(5 * i), 110)),
            .. Enumerable.Range(0, 10).Select(i => Past(June1.AddDays(1).AddMinutes(5 * i), SensorRangeSide.Above)),
        ];

        var month = PunchCard(readings, new DateOnly(2026, 6, 1), new DateOnly(2026, 6, 2)).Months.Single();

        month.Days.Select(d => d.OutsideSensorRange).Should().Equal(null, new SensorRangeShare(0, 100));
        month.Summary!.OutsideSensorRange!.AbovePercent.Should().BeApproximately(25, 1e-9);
        month.Summary.OutsideSensorRange.BelowPercent.Should().Be(0);
    }

    [Fact]
    public void AValueAtTheEdgeThatTheSourceDidNotMark_IsAMeasurement()
    {
        SensorGlucose[] readings = [Reading(June1, 39), Reading(June1.AddMinutes(5), 401)];

        var analysis = _service.AnalyzeGlucoseDataExtended(readings, [], [], 1, June1, June1.AddDays(1));

        analysis.TimeInRange.OutsideSensorRange.Should().BeNull();
        analysis.BasicStats.MinOutsideSensorRange.Should().BeNull();
        analysis.BasicStats.MaxOutsideSensorRange.Should().BeNull();
    }

    private static SensorGlucose[] Series(params double[] mgdl) =>
        [.. mgdl.Select((v, i) => v switch
        {
            39 => Past(June1.AddMinutes(5 * i), SensorRangeSide.Below),
            401 => Past(June1.AddMinutes(5 * i), SensorRangeSide.Above),
            _ => Reading(June1.AddMinutes(5 * i), v),
        })];

    public static TheoryData<double[], SensorRangeSide?, SensorRangeSide?, SensorRangeSide?> MiddleReadings => new()
    {
        { [401, 401, 401, 401, 401], SensorRangeSide.Above, SensorRangeSide.Above, SensorRangeSide.Above },
        { [100, 200, 401, 401, 401], null, SensorRangeSide.Above, SensorRangeSide.Above },
        { [39, 39, 39, 200, 401], SensorRangeSide.Below, SensorRangeSide.Below, null },
        { [39, 39, 100, 401, 401], SensorRangeSide.Below, null, SensorRangeSide.Above },
        // The median is halfway between a measured reading and a stand-in, or between two different ones.
        { [100, 200, 401, 401], null, null, SensorRangeSide.Above },
        { [39, 401], null, null, null },
        { [100, 120, 140], null, null, null },
    };

    [Theory]
    [MemberData(nameof(MiddleReadings))]
    public void AMedianAndTheMiddleHalf_AreStandInsOnlyWhenTheReadingsTheyAreTakenFromAre(
        double[] mgdl, SensorRangeSide? p25, SensorRangeSide? p50, SensorRangeSide? p75)
    {
        var readings = Series(mgdl);

        foreach (var sides in new[]
        {
            _service.CalculateBasicStats(readings).Percentiles.OutsideSensorRange,
            _service.CalculateAveragedStats(readings, TimeZoneInfo.Utc).First().Percentiles.OutsideSensorRange,
            _service.CalculateHourlyPatterns(readings, TimeZoneInfo.Utc).Hours[0].Percentiles.OutsideSensorRange,
        })
            (sides?.P25, sides?.P50, sides?.P75).Should().Be((p25, p50, p75));
    }

    [Fact]
    public void AMeasuredReadingOfTheSameValueAsAStandIn_IsNotTakenForIt()
    {
        SensorGlucose[] readings =
        [
            Past(June1, SensorRangeSide.Above), Reading(June1.AddMinutes(5), 401), Reading(June1.AddMinutes(10), 401),
        ];

        var sides = _service.CalculateBasicStats(readings).Percentiles.OutsideSensorRange;

        sides?.P50.Should().BeNull("the stand-in is the highest of the three");
    }

    [Fact]
    public void AmongEqualValues_TheStandInsAreTheOutermost()
    {
        static SensorGlucose Showing(SensorRangeSide? side, double mgdl, int i) =>
            new() { Timestamp = June1.AddMinutes(5 * i), Mgdl = mgdl, OutsideSensorRange = side };
        SensorRangeSide?[] above = [SensorRangeSide.Above, SensorRangeSide.Above, SensorRangeSide.Above, null, null];
        SensorRangeSide?[] below = [null, null, SensorRangeSide.Below, SensorRangeSide.Below, SensorRangeSide.Below];

        var high = _service.CalculateBasicStats([.. above.Select((side, i) => Showing(side, 401, i))]).Percentiles.OutsideSensorRange;
        var low = _service.CalculateBasicStats([.. below.Select((side, i) => Showing(side, 39, i))]).Percentiles.OutsideSensorRange;

        (high?.P25, high?.P75).Should().Be(((SensorRangeSide?)null, (SensorRangeSide?)SensorRangeSide.Above));
        (low?.P25, low?.P75).Should().Be(((SensorRangeSide?)SensorRangeSide.Below, (SensorRangeSide?)null));
    }

    [Fact]
    public void AnHourOfTwoSensorCadences_IsSharedByTimeAndNotByReadings()
    {
        SensorGlucose[] readings =
        [
            .. Enumerable.Range(0, 6).Select(i => Past(June1.AddMinutes(5 * i), SensorRangeSide.Above)),
            .. Enumerable.Range(30, 30).Select(i => Reading(June1.AddMinutes(i), 110)),
        ];

        var share = _service.CalculateHourlyPatterns(readings, TimeZoneInfo.Utc).Hours[0].OutsideSensorRange;

        share!.AbovePercent.Should().BeInRange(45, 55);
    }

    [Fact]
    public void AnHourAndTheWholeDay_SayHowMuchOfTheirTimeWasPastTheRange()
    {
        SensorGlucose[] readings =
        [
            .. Enumerable.Range(0, 12).Select(i => i < 3 ? Past(June1.AddMinutes(5 * i), SensorRangeSide.Below) : Reading(June1.AddMinutes(5 * i), 110)),
            .. Enumerable.Range(12, 12).Select(i => Reading(June1.AddMinutes(5 * i), 110)),
        ];

        var patterns = _service.CalculateHourlyPatterns(readings, TimeZoneInfo.Utc);

        patterns.Hours[0].OutsideSensorRange.Should().Be(new SensorRangeShare(25, 0));
        patterns.Hours[1].OutsideSensorRange.Should().BeNull();
        patterns.OutsideSensorRange.Should().Be(new SensorRangeShare(12.5, 0));
    }
}
