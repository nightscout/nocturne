using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Models.Responses;
using Nocturne.API.Services.Analytics;
using Nocturne.API.Services.Identity;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.Analytics;

[Trait("Category", "Unit")]
public class TimeInRangeTrendReaderTests
{
    /// <summary>13:00 on 25 December in Sydney, which is still 24 December in the Americas.</summary>
    private static readonly DateTimeOffset Now = new(2026, 12, 25, 2, 0, 0, TimeSpan.Zero);

    private static readonly TimeZoneInfo Sydney = TimeZoneInfo.FindSystemTimeZoneById("Australia/Sydney");

    private readonly Mock<ISensorGlucoseRepository> _glucose = new();
    private readonly Mock<IPatientRecordRepository> _records = new();
    private readonly StatisticsService _statistics = new(new FakeTimeProvider(Now));
    private List<SensorGlucose> _readings = [];
    private DiabetesPopulation _population = TargetGroups.Default;

    private static DateOnly Day(int year, int month, int day) => new(year, month, day);

    private static IReadOnlyList<DateOnly> FirstDays(
        TrendPeriod period, TrendBucketSize size, DateOnly today, DayOfWeek weekStart = DayOfWeek.Monday) =>
        TimeInRangeTrendReader.FirstDays(period, size, today, weekStart);

    [Fact]
    public void Twelve_months_in_December_are_January_to_December()
    {
        var days = FirstDays(TrendPeriod.TwelveMonths, TrendBucketSize.Month, Day(2026, 12, 25));

        days.Should().Equal(Enumerable.Range(0, 13).Select(m => Day(2026, 1, 1).AddMonths(m)));
    }

    [Fact]
    public void A_period_of_months_holds_that_many_month_buckets_on_every_day_of_the_year()
    {
        for (var today = Day(2027, 1, 1); today <= Day(2028, 12, 31); today = today.AddDays(1))
        {
            FirstDays(TrendPeriod.ThreeMonths, TrendBucketSize.Month, today).Should().HaveCount(4, $"today is {today}");
            FirstDays(TrendPeriod.SixMonths, TrendBucketSize.Month, today).Should().HaveCount(7, $"today is {today}");
            FirstDays(TrendPeriod.TwelveMonths, TrendBucketSize.Month, today).Should().HaveCount(13, $"today is {today}");
        }
    }

    [Theory]
    [InlineData(DayOfWeek.Monday, 28, 21)]
    [InlineData(DayOfWeek.Sunday, 27, 20)]
    public void Weeks_start_on_the_first_day_of_the_week_and_the_last_holds_today(DayOfWeek weekStart, int first, int last)
    {
        var days = FirstDays(TrendPeriod.ThreeMonths, TrendBucketSize.Week, Day(2026, 12, 25), weekStart);

        days[0].Should().Be(Day(2026, 9, first));
        days[^2].Should().Be(Day(2026, 12, last));
        days[^1].Should().Be(Day(2026, 12, last).AddDays(7));
        days.Should().OnlyContain(d => d.DayOfWeek == weekStart);
    }

    [Fact]
    public void Six_weeks_are_six_weeks_or_forty_two_days_whatever_today_is()
    {
        for (var today = Day(2026, 12, 21); today <= Day(2026, 12, 27); today = today.AddDays(1))
        {
            FirstDays(TrendPeriod.SixWeeks, TrendBucketSize.Week, today).Should().HaveCount(7, $"today is {today}");
            var days = FirstDays(TrendPeriod.SixWeeks, TrendBucketSize.Day, today);
            days.Should().HaveCount(43);
            days[^2].Should().Be(today);
        }
    }

    [Theory]
    [InlineData(TrendPeriod.SixWeeks, true)]
    [InlineData(TrendPeriod.ThreeMonths, true)]
    [InlineData(TrendPeriod.SixMonths, false)]
    [InlineData(TrendPeriod.TwelveMonths, false)]
    public void Daily_buckets_go_up_to_three_months(TrendPeriod period, bool allowed)
    {
        TimeInRangeTrendReader.Allows(period, TrendBucketSize.Day).Should().Be(allowed);
        TimeInRangeTrendReader.Allows(period, TrendBucketSize.Week).Should().BeTrue();
        TimeInRangeTrendReader.Allows(period, TrendBucketSize.Month).Should().BeTrue();
    }

    [Theory]
    [InlineData(TrendBucketSize.Day)]
    [InlineData(TrendBucketSize.Week)]
    [InlineData(TrendBucketSize.Month)]
    public async Task Each_bucket_has_the_figures_of_the_same_days_in_the_other_reports(TrendBucketSize size)
    {
        _population = DiabetesPopulation.Pregnancy;
        // Six-minute and hourly stretches, so a share by reading differs from a share by time.
        _readings = Series(Day(2026, 9, 20), Day(2026, 12, 25), i => 45 + i * 37 % 260);

        var trend = await ReadAsync(TrendPeriod.ThreeMonths, size);

        trend.BucketSize.Should().Be(size);
        trend.Buckets.Should().NotBeEmpty();
        foreach (var bucket in trend.Buckets)
        {
            var start = LocalSlotBinning.DayStartMills(bucket.FirstDay, Sydney).ToUtcDateTime();
            var end = LocalSlotBinning.DayStartMills(bucket.LastDay.AddDays(1), Sydney).ToUtcDateTime();
            var expected = _statistics.AnalyzeGlucoseDataExtended(
                _readings.Where(r => r.Timestamp >= start && r.Timestamp < end), [], [],
                StatisticsService.WindowDays(start, end), start, end, _population, Sydney);

            bucket.TimeInRange.Should().BeEquivalentTo(expected.TimeInRange.Percentages, bucket.FirstDay.ToString());
            bucket.CoefficientOfVariation.Should().Be(expected.GlycemicVariability!.CoefficientOfVariation);
            bucket.StandardDeviation.Should().Be(expected.GlycemicVariability.StandardDeviation);
            bucket.CoveragePercent.Should().Be(expected.DataQuality.CgmActivePercent);
        }
        trend.Thresholds.Should().BeEquivalentTo(_statistics.HourlyBandThresholds(_population));
    }

    [Fact]
    public async Task A_reading_belongs_to_the_patients_local_day()
    {
        var midnight = LocalSlotBinning.DayStartMills(Day(2026, 12, 10), Sydney).ToUtcDateTime();
        _readings =
        [
            new() { Timestamp = midnight.AddMilliseconds(-1), Mgdl = 50 },
            new() { Timestamp = midnight, Mgdl = 120 },
        ];

        var trend = await ReadAsync(TrendPeriod.SixWeeks, TrendBucketSize.Day);

        trend.Buckets.Single(b => b.FirstDay == Day(2026, 12, 9)).TimeInRange!.VeryLow.Should().Be(100);
        trend.Buckets.Single(b => b.FirstDay == Day(2026, 12, 10)).TimeInRange!.Target.Should().Be(100);
        trend.Buckets.Count(b => b.TimeInRange is not null).Should().Be(2);
    }

    [Fact]
    public async Task Only_the_bucket_that_holds_today_is_in_progress_and_its_coverage_counts_the_time_up_to_now()
    {
        _readings = Series(Day(2026, 11, 1), Day(2026, 12, 25), _ => 120, minutes: 5);

        var trend = await ReadAsync(TrendPeriod.ThreeMonths, TrendBucketSize.Month);

        trend.From.Should().Be(Day(2026, 10, 1));
        trend.To.Should().Be(Day(2026, 12, 25));
        trend.Buckets.Select(b => (b.FirstDay, b.LastDay, b.IsInProgress)).Should().Equal(
            (Day(2026, 10, 1), Day(2026, 10, 31), false),
            (Day(2026, 11, 1), Day(2026, 11, 30), false),
            (Day(2026, 12, 1), Day(2026, 12, 31), true));
        trend.Buckets[2].CoveragePercent.Should().BeApproximately(100, 0.1);
        trend.Buckets[2].IsLowCoverage.Should().BeFalse();
    }

    [Fact]
    public async Task Today_is_in_progress_and_yesterday_is_not()
    {
        var trend = await ReadAsync(TrendPeriod.SixWeeks, TrendBucketSize.Day);

        trend.Buckets.Select(b => b.IsInProgress).Should().Equal([.. Enumerable.Repeat(false, 41), true]);
    }

    [Fact]
    public async Task A_bucket_states_a_low_coverage_and_one_without_readings_has_no_figures()
    {
        _readings = Series(Day(2026, 11, 1), Day(2026, 11, 15), _ => 120, minutes: 5);

        var trend = await ReadAsync(TrendPeriod.ThreeMonths, TrendBucketSize.Month);

        trend.Buckets[1].CoveragePercent.Should().BeApproximately(50, 0.5);
        trend.Buckets[1].IsLowCoverage.Should().BeTrue();
        trend.Buckets[0].Should().BeEquivalentTo(new TimeInRangeTrendBucket
        {
            FirstDay = Day(2026, 10, 1),
            LastDay = Day(2026, 10, 31),
        });
    }

    [Theory]
    [InlineData(20, true)]
    [InlineData(22, false)]
    public async Task A_bucket_has_a_low_coverage_below_seventy_percent(int daysOfThirty, bool low)
    {
        _readings = Series(Day(2026, 11, 1), Day(2026, 11, daysOfThirty), _ => 120, minutes: 5);

        var trend = await ReadAsync(TrendPeriod.ThreeMonths, TrendBucketSize.Month);

        trend.Buckets[1].IsLowCoverage.Should().Be(low);
    }

    [Fact]
    public async Task One_reading_has_a_time_in_range_and_no_spread()
    {
        _readings = [new() { Timestamp = Now.UtcDateTime.AddHours(-1), Mgdl = 120 }];

        var bucket = (await ReadAsync(TrendPeriod.SixWeeks, TrendBucketSize.Day)).Buckets[^1];

        bucket.CoveragePercent.Should().BeInRange(0.1, 1);
        bucket.TimeInRange!.Target.Should().Be(100);
        bucket.CoefficientOfVariation.Should().BeNull();
        bucket.StandardDeviation.Should().BeNull();
    }

    [Fact]
    public async Task Weeks_start_where_the_callers_calendar_starts_them()
    {
        var trend = await ReadAsync(TrendPeriod.SixWeeks, TrendBucketSize.Week, region: "en-US");

        trend.Buckets.Should().OnlyContain(b => b.FirstDay.DayOfWeek == DayOfWeek.Sunday);
    }

    [Fact]
    public async Task Without_a_timezone_there_are_no_buckets_and_nothing_is_read()
    {
        var trend = await ReadAsync(TrendPeriod.SixWeeks, TrendBucketSize.Week, timezone: null);

        trend.Buckets.Should().BeEmpty();
        trend.From.Should().BeNull();
        trend.To.Should().BeNull();
        trend.TimeZoneUnavailableReason.Should().Be(TimeZoneUnavailableReason.NotConfigured);
        _glucose.VerifyNoOtherCalls();
    }

    /// <summary>Readings from the start of one local day to the end of another, up to now.</summary>
    private static List<SensorGlucose> Series(DateOnly from, DateOnly to, Func<int, double> mgdl, int? minutes = null)
    {
        var end = Math.Min(LocalSlotBinning.DayStartMills(to.AddDays(1), Sydney), Now.ToUnixTimeMilliseconds());
        var readings = new List<SensorGlucose>();
        var at = LocalSlotBinning.DayStartMills(from, Sydney);
        for (var i = 0; at < end; i++)
        {
            readings.Add(new SensorGlucose { Timestamp = at.ToUtcDateTime(), Mgdl = mgdl(i) });
            at += (minutes ?? (i / 40 % 2 == 0 ? 6 : 60)) * LocalSlotBinning.MinuteMs;
        }
        return readings;
    }

    private Task<TimeInRangeTrend> ReadAsync(
        TrendPeriod period, TrendBucketSize size, string? timezone = "Australia/Sydney", string? region = null)
    {
        // Only a canonical read is answered, so blended CGMs would leave every bucket empty.
        _glucose
            .Setup(r => r.GetForAnalyticsAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, null,
                int.MaxValue, 0, It.IsAny<bool>(), null, null, It.IsAny<CancellationToken>(), null, GlucoseStreams.Canonical))
            .Returns((DateTime? from, DateTime? to, string? _, string? _, int _, int _, bool _,
                DateTime? _, Guid? _, CancellationToken _, Guid? _, GlucoseStreams _) =>
                Task.FromResult<IEnumerable<SensorGlucose>>(
                    _readings.Where(r => r.Timestamp >= from && r.Timestamp <= to).ToList()));
        _records.Setup(r => r.GetTargetPopulationAsync(It.IsAny<CancellationToken>())).ReturnsAsync(_population);
        var therapy = new Mock<ITherapySettingsResolver>();
        therapy.Setup(r => r.GetTimezoneAsync(null, It.IsAny<CancellationToken>())).ReturnsAsync(timezone);

        var caller = new TestAuditActor { SubjectId = region is null ? null : Guid.NewGuid() };
        var subjects = new Mock<ISubjectRepository>();
        if (caller.SubjectId is { } id)
            subjects.Setup(s => s.GetAsync(id, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new SubjectRecord(
                    id, "Reader", null, null, null, null, true, false, false, SubjectKind.Local, false, "Approved", null,
                    PreferredLanguage: null, Preferences: $$"""{ "regionFormat": "{{region}}" }""",
                    null, default, default, null, []));

        return new TimeInRangeTrendReader(
            _glucose.Object,
            _records.Object,
            _statistics,
            new TenantClockResolver(
                therapy.Object, new CategoryReadContext(), new ShareClockDouble(therapy.Object),
                Mock.Of<ILogger<TenantClockResolver>>()),
            new CallerWeekStart(subjects.Object, caller),
            new FakeTimeProvider(Now)).ReadAsync(period, size, CancellationToken.None);
    }
}
