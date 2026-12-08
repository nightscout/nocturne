using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.API.Reports;
using Nocturne.API.Reports.Datasets;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Analytics;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.API.Tests.Reports;

/// <summary>
/// A run holds at most <see cref="ReportRunCache.MaxHeldReadings"/> glucose points, its raw readings and the glucose points of its
/// chart payloads together: the longest read a run makes, 273 days of a reading each minute, with a day to spare, and nothing past it. A read past it is refused, and its panel says why.
/// </summary>
public class ReportRunCacheLimitTests
{
    private static readonly DateTimeOffset Now = RecordDatasetTests.Now;

    /// <summary>The start of the longest read: a rolling_figures range of 183 days and a window of 90 before it.</summary>
    private static readonly DateTimeOffset LongestReadFrom = Now.AddDays(-RollingFiguresParameters.MaxRangeDays - RollingFiguresParameters.MaxWindowDays);

    /// <summary>The readings of a sensor that reads on each whole minute over the longest read, both of its ends included.</summary>
    private const int OnTheMinuteCount = 273 * 24 * 60 + 1;

    /// <summary>A reading on each whole minute over the longest read, both ends included, then <paramref name="extra"/> at its end.</summary>
    private static List<SensorGlucose> OnTheMinute(int extra) =>
    [
        .. Enumerable.Range(0, OnTheMinuteCount).Select(i => new SensorGlucose
        {
            Id = Guid.NewGuid(), Timestamp = LongestReadFrom.AddMinutes(i).UtcDateTime, Mgdl = 60 + i % 200,
        }),
        .. Enumerable.Range(0, extra).Select(_ => new SensorGlucose { Id = Guid.NewGuid(), Timestamp = Now.UtcDateTime, Mgdl = 120 }),
    ];

    /// <summary><paramref name="glucose"/> reading <paramref name="readings"/> as the repository does: bounds inclusive, in order, paged by cursor.</summary>
    private static Mock<ISensorGlucoseRepository> Store(Mock<ISensorGlucoseRepository> glucose, List<SensorGlucose> readings)
    {
        var ordered = readings.OrderBy(r => r.Timestamp).ThenBy(r => r.Id).ToList();
        glucose.Setup(g => g.GetForAnalyticsAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, null, It.IsAny<int>(), It.IsAny<int>(),
                It.IsAny<bool>(), It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>(), It.IsAny<Guid?>(), It.IsAny<GlucoseStreams>()))
            .ReturnsAsync((DateTime? from, DateTime? to, string? _, string? _, int limit, int offset, bool _, DateTime? afterAt, Guid? afterId,
                CancellationToken _, Guid? _, GlucoseStreams _) =>
            {
                var rows = ordered.Where(r => r.Timestamp >= from && r.Timestamp <= to);
                rows = afterAt is { } at && afterId is { } id
                    ? rows.Where(r => r.Timestamp > at || (r.Timestamp == at && r.Id.CompareTo(id) > 0))
                    : rows.Skip(offset);
                return rows.Take(limit).ToList();
            });
        return glucose;
    }

    private static ReportDatasetRequest Request(IServiceProvider services, DateTimeOffset from, DateTimeOffset to, ReportRunCache cache) =>
        new(new GlucoseStatisticsParameters(), ReportPanelKind.StatTiles, from, to, false, new HashSet<string> { Scope.GlucoseRead },
            services, new ReportReadLog(), RunCache: cache, Now: Now);

    [Fact]
    public void The_limit_is_274_days_of_a_reading_each_minute()
    {
        ReportRunCache.MaxHeldReadings.Should().Be(274 * 24 * 60, "273 days of a reading each minute, and a day to spare");
        (Now - LongestReadFrom).Should().Be(TimeSpan.FromDays(273));
    }

    private static IServiceProvider Reader(List<SensorGlucose> readings) =>
        new ServiceCollection().AddSingleton(PatientRecords.Judging(TargetGroups.Default)).AddSingleton(Store(new Mock<ISensorGlucoseRepository>(), readings).Object).BuildServiceProvider();

    [Fact]
    public async Task The_longest_read_of_a_sensor_on_each_whole_minute_is_held_and_so_is_the_limit_but_not_one_reading_more()
    {
        var spare = ReportRunCache.MaxHeldReadings - OnTheMinuteCount;

        var longest = await new ReportRunCache().GlucoseAsync(Request(Reader(OnTheMinute(0)), LongestReadFrom, Now, new ReportRunCache()), CancellationToken.None);
        var atLimit = await new ReportRunCache().GlucoseAsync(Request(Reader(OnTheMinute(spare)), LongestReadFrom, Now, new ReportRunCache()), CancellationToken.None);
        var refused = () => new ReportRunCache().GlucoseAsync(Request(Reader(OnTheMinute(spare + 1)), LongestReadFrom, Now, new ReportRunCache()), CancellationToken.None);

        longest.Should().HaveCount(OnTheMinuteCount, "a reading on each end of the 273 days is in the read");
        longest[0].Timestamp.Should().Be(LongestReadFrom.UtcDateTime);
        longest[^1].Timestamp.Should().Be(Now.UtcDateTime);
        atLimit.Should().HaveCount(ReportRunCache.MaxHeldReadings);
        (await refused.Should().ThrowAsync<ReportReadTooLargeException>()).Which.Message.Should().Be(ReportReadTooLargeException.Note);
        ReportReadTooLargeException.Note.Should().Be(
            "Not shown: this report must keep more than 394,560 glucose readings, the limit for one report. "
            + "Make the range shorter, or put the panels that have different ranges in different reports.");
    }

    [Fact]
    public async Task The_limit_counts_every_read_held_except_those_a_wider_read_replaces()
    {
        var readings = Enumerable.Range(0, 240).Select(i => new SensorGlucose
        {
            Id = Guid.NewGuid(), Timestamp = Now.AddMinutes(-5 * i).UtcDateTime, Mgdl = 100,
        }).ToList();
        var services = new ServiceCollection().AddSingleton(PatientRecords.Judging(TargetGroups.Default)).AddSingleton(Store(new Mock<ISensorGlucoseRepository>(), readings).Object).BuildServiceProvider();
        var cache = new ReportRunCache(maxHeldReadings: 100);

        (await cache.GlucoseAsync(Request(services, Now.AddHours(-5), Now, cache), CancellationToken.None)).Should().HaveCount(61);
        var disjoint = () => cache.GlucoseAsync(Request(services, Now.AddHours(-15), Now.AddHours(-11), cache), CancellationToken.None);
        await disjoint.Should().ThrowAsync<ReportReadTooLargeException>("61 held and 49 more pass 100");
        (await cache.GlucoseAsync(Request(services, Now.AddHours(-8), Now, cache), CancellationToken.None))
            .Should().HaveCount(97, "the read of the last 5 hours it replaces is not counted");
        (await cache.GlucoseAsync(Request(services, Now.AddHours(-2), Now, cache), CancellationToken.None))
            .Should().HaveCount(25, "a range inside a held read reads nothing");
    }

    [Fact]
    public async Task A_report_past_the_limit_draws_its_other_panels_and_says_why_the_one_past_it_is_not_drawn()
    {
        var spec = """
            { "version": 1, "panels": [
              { "id": "trend", "kind": "table", "dataset": { "name": "rolling_figures", "windowDays": 90, "every": "month" },
                "range": { "from": "2026-04-29T12:00:00Z", "to": "2026-10-29T12:00:00Z" } },
              { "id": "today", "kind": "stat_tiles", "dataset": { "name": "glucose_statistics" }, "range": { "hours": 24 } } ] }
            """;
        var validation = RecordDatasetTests.Validator.Validate(JsonDocument.Parse(spec).RootElement);
        validation.Errors.Should().BeEmpty();
        (Now - new DateTimeOffset(2026, 4, 29, 12, 0, 0, TimeSpan.Zero)).Should().Be(TimeSpan.FromDays(183), "the range is the longest a series covers");

        // The runner's deadline is a timer of its time provider; on a fake one it never fires, so the panels' states
        // depend on the readings alone and not on how fast the machine analyses them.
        async Task<ReportResult> RunAsync(int extra)
        {
            var harness = new RecordDatasetTests.Harness();
            Store(harness.Glucose, OnTheMinute(extra));
            var (_, context, _) = harness.Arrange(Scope.GlucoseRead);
            var runner = new ReportSpecRunner(ReportSpecValidatorTests.Registry, new FakeTimeProvider(Now));
            return await runner.RunAsync(validation.Spec!, context, CancellationToken.None);
        }

        var drawn = await RunAsync(0);
        var refused = await RunAsync(ReportRunCache.MaxHeldReadings - OnTheMinuteCount + 1);

        drawn.Panels[0].Status.Should().Be(ReportPanelStatus.Ok, "seven monthly windows of 90 days span 273 days, a reading on each whole minute of them");
        drawn.Panels[0].Rows.Should().HaveCount(7);
        refused.Panels[0].Status.Should().Be(ReportPanelStatus.Failed);
        refused.Panels[0].Summary.Should().Be(ReportReadTooLargeException.Note);
        refused.Panels[0].Rows.Should().BeEmpty();
        refused.Panels[1].Status.Should().Be(ReportPanelStatus.Ok);
        refused.Panels[1].Rows.Should().ContainSingle();
    }

    private const int Cap = 100;

    /// <summary>A reader whose chart payload holds <paramref name="chartPoints"/> glucose points and whose readings are one every five minutes before <see cref="Now"/>.</summary>
    private static (IServiceProvider Services, Mock<IChartDataService> Chart, ReportRunCache Cache) CappedRun(int chartPoints)
    {
        var readings = Enumerable.Range(0, 240).Select(i => new SensorGlucose
        {
            Id = Guid.NewGuid(),
            Timestamp = Now.AddMinutes(-5 * i).UtcDateTime,
            Mgdl = 100,
        }).ToList();
        var chart = new Mock<IChartDataService>();
        chart.Setup(c => c.GetDashboardChartDataAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new DashboardChartData
            {
                GlucoseData = [.. Enumerable.Range(0, chartPoints).Select(i => new GlucosePointDto { Time = i, Sgv = 100 })],
            });
        var services = new ServiceCollection()
            .AddSingleton(PatientRecords.Judging(TargetGroups.Default))
            .AddSingleton(Store(new Mock<ISensorGlucoseRepository>(), readings).Object)
            .AddSingleton(chart.Object)
            .BuildServiceProvider();
        return (services, chart, new ReportRunCache(Cap));
    }

    [Fact]
    public async Task A_chart_payload_that_takes_the_held_readings_past_the_limit_is_refused_and_not_kept()
    {
        var (services, chart, cache) = CappedRun(chartPoints: 40);
        (await cache.GlucoseAsync(Request(services, Now.AddHours(-5), Now, cache), CancellationToken.None)).Should().HaveCount(61);

        var refused = () => cache.ChartAsync(Request(services, Now.AddHours(-2), Now, cache), CancellationToken.None);

        (await refused.Should().ThrowAsync<ReportReadTooLargeException>("61 readings held and 40 chart points pass 100"))
            .Which.Message.Should().Be(ReportReadTooLargeException.Note);
        (await cache.GlucoseAsync(Request(services, Now.AddHours(-5), Now, cache), CancellationToken.None)).Should().HaveCount(61);
        chart.Invocations.Should().ContainSingle();
    }

    [Fact]
    public async Task A_chart_payload_that_brings_the_held_readings_to_the_limit_is_kept()
    {
        var (services, _, cache) = CappedRun(chartPoints: 39);
        await cache.GlucoseAsync(Request(services, Now.AddHours(-5), Now, cache), CancellationToken.None);

        (await cache.ChartAsync(Request(services, Now.AddHours(-2), Now, cache), CancellationToken.None))
            .GlucoseData.Should().HaveCount(39, "61 readings held and 39 chart points make 100");
    }

    [Fact]
    public async Task A_read_of_the_readings_that_takes_the_held_chart_points_past_the_limit_is_refused_and_not_kept()
    {
        var (services, _, cache) = CappedRun(chartPoints: 60);
        await cache.ChartAsync(Request(services, Now.AddHours(-2), Now, cache), CancellationToken.None);

        var refused = () => cache.GlucoseAsync(Request(services, Now.AddHours(-5), Now, cache), CancellationToken.None);

        (await refused.Should().ThrowAsync<ReportReadTooLargeException>("60 chart points held and 61 readings pass 100"))
            .Which.Message.Should().Be(ReportReadTooLargeException.Note);
        (await cache.GlucoseAsync(Request(services, Now.AddMinutes(-195), Now, cache), CancellationToken.None))
            .Should().HaveCount(40, "nothing was kept for the refused read, so 60 and 40 make 100");
    }

    [Fact]
    public async Task A_chart_payload_asked_for_again_is_counted_once()
    {
        var (services, chart, cache) = CappedRun(chartPoints: 60);
        var asked = Request(services, Now.AddHours(-2), Now, cache);
        await cache.ChartAsync(asked, CancellationToken.None);
        await cache.ChartAsync(asked, CancellationToken.None);

        (await cache.GlucoseAsync(Request(services, Now.AddMinutes(-195), Now, cache), CancellationToken.None))
            .Should().HaveCount(40, "60 chart points held once and 40 readings make 100");
        chart.Invocations.Should().ContainSingle("the second ask is served from the first");
    }

    [Fact]
    public async Task A_refused_chart_payload_is_not_counted_against_the_readings_read_after_it()
    {
        var (services, _, cache) = CappedRun(chartPoints: 150);

        var refused = () => cache.ChartAsync(Request(services, Now.AddHours(-2), Now, cache), CancellationToken.None);

        await refused.Should().ThrowAsync<ReportReadTooLargeException>();
        (await cache.GlucoseAsync(Request(services, Now.AddHours(-5), Now, cache), CancellationToken.None)).Should().HaveCount(61);
    }

    [Fact]
    public async Task The_chart_payloads_of_different_ranges_count_together()
    {
        var (services, _, cache) = CappedRun(chartPoints: 60);
        await cache.ChartAsync(Request(services, Now.AddHours(-2), Now, cache), CancellationToken.None);

        var refused = () => cache.ChartAsync(Request(services, Now.AddHours(-4), Now.AddHours(-3), cache), CancellationToken.None);

        await refused.Should().ThrowAsync<ReportReadTooLargeException>("60 chart points held and 60 more pass 100");
    }

    [Fact]
    public async Task A_read_of_the_readings_that_starts_where_a_held_one_does_replaces_it()
    {
        var (services, _, cache) = CappedRun(chartPoints: 0);
        (await cache.GlucoseAsync(Request(services, Now.AddHours(-8), Now.AddHours(-3), cache), CancellationToken.None)).Should().HaveCount(61);

        (await cache.GlucoseAsync(Request(services, Now.AddHours(-8), Now, cache), CancellationToken.None))
            .Should().HaveCount(97, "the read it replaces is not counted, so 97 is within 100");
    }

    [Fact]
    public async Task A_refused_chart_payload_is_refused_again_without_reading_it_again()
    {
        var (services, chart, cache) = CappedRun(chartPoints: 150);
        var asked = Request(services, Now.AddHours(-2), Now, cache);

        var first = () => cache.ChartAsync(asked, CancellationToken.None);
        var again = () => cache.ChartAsync(asked, CancellationToken.None);

        await first.Should().ThrowAsync<ReportReadTooLargeException>();
        await again.Should().ThrowAsync<ReportReadTooLargeException>();
        chart.Invocations.Should().ContainSingle("the second ask is refused from the first");
    }
}
