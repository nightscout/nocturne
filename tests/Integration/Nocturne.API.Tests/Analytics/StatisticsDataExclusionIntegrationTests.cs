using System.Net;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Services.Wrapped;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Clinical.Wrapped;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Sleep;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration.Analytics;

/// <summary>
/// Every statistics path leaves out the readings under a <see cref="StateSpanCategory.DataExclusion"/> span as missing
/// data; the legacy reads and the readings the chart and alerts use keep them.
/// </summary>
/// <remarks>
/// The fixture is an hour of readings in range, then an hour before it of false lows that a span covers. A statistic
/// that still counts a low reads a lower mean, time below range, or more readings.
/// </remarks>
[Collection(ApiIntegrationShards.Three)]
[Trait("Category", "Integration")]
public class StatisticsDataExclusionIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const int Kept = 12;
    private const double InRange = 120;
    private const double FalseLow = 45;

    private DateTimeOffset _now;
    private HttpClient _owner = null!;
    private StateSpan _falseLows = null!;

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        _now = DateTimeOffset.UtcNow;

        await using var conn = await OpenPostgresAsync();
        var tenantId = await AuthTestHelpers.GetTenantIdAsync(conn);
        var slug = await conn.ScalarAsync<string>("SELECT slug FROM tenants WHERE id = @id;", ("id", tenantId));
        var (subject, _) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(conn, tenantId, "Exclusion owner");
        _owner = AuthTestHelpers.CreateTenantBearerClient(
            Fixture, slug!, AuthTestHelpers.GetBaseDomain(ApiClient), await AuthTestHelpers.IssueSessionTokenAsync(Fixture, subject));

        // The zone comes from a profile, which the fixture empties after each test; a patient record's zone would
        // outlive it and move the next test's days.
        (await _owner.PostAsJsonAsync("/api/v1/profile", new
        {
            defaultProfile = "Default",
            startDate = "2024-01-01T00:00:00.000Z",
            mills = new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds(),
            units = "mg/dl",
            store = new Dictionary<string, object> { ["Default"] = new { dia = 4, timezone = "UTC", units = "mg/dl" } },
        })).EnsureSuccessStatusCode();

        var entries = Enumerable.Range(1, 2 * Kept)
            .Select(i => new { type = "sgv", sgv = i <= Kept ? InRange : FalseLow, date = At(i).ToUnixTimeMilliseconds() })
            .ToArray();
        (await _owner.PostAsJsonAsync("/api/v1/entries", entries)).EnsureSuccessStatusCode();

        _falseLows = await ExcludeAsync(At(2 * Kept).AddMinutes(-1), At(Kept).AddMinutes(-1));
    }

    private Task<StateSpan> ExcludeAsync(DateTimeOffset from, DateTimeOffset to) =>
        WithTenantScopeAsync(services => services.GetRequiredService<IStateSpanService>().UpsertStateSpanAsync(new StateSpan
        {
            Category = StateSpanCategory.DataExclusion,
            State = nameof(DataExclusionState.SensorError),
            StartTimestamp = from.UtcDateTime,
            EndTimestamp = to.UtcDateTime,
            Source = "test",
        }, WriteOrigin.Live));

    /// <summary>Noon on the 15th of the latest month whose 15th is before <paramref name="at"/>, so a month holds the whole fixture.</summary>
    private static DateTimeOffset MidMonthBefore(DateTimeOffset at)
    {
        var mid = new DateTimeOffset(at.Year, at.Month, 15, 12, 0, 0, TimeSpan.Zero);
        return mid < at ? mid : mid.AddMonths(-1);
    }

    public override async Task DisposeAsync()
    {
        _owner.Dispose();
        await base.DisposeAsync();
    }

    /// <summary>The <paramref name="i"/>th reading back from now, five minutes apart.</summary>
    private DateTimeOffset At(int i) => _now.AddMinutes(-5 * i);

    [Fact]
    public async Task Period_statistics_leave_out_the_excluded_readings()
    {
        var lastDay = (await GetAsync("/api/v4/statistics/periods")).GetProperty("lastDay");

        lastDay.GetProperty("entryCount").GetInt32().Should().Be(Kept);
        Basic(lastDay.GetProperty("analytics")).GetProperty("min").GetDouble().Should().Be(InRange);
    }

    [Fact]
    public async Task Range_analytics_and_the_averaged_day_leave_out_the_excluded_readings()
    {
        var result = await GetAsync(
            $"/api/v4/statistics/range-analytics?startDate={_now.AddHours(-3).UtcDateTime:O}&endDate={_now.UtcDateTime:O}");

        Basic(result.GetProperty("analysis")).GetProperty("count").GetInt32().Should().Be(Kept);
        TimeBelow(result.GetProperty("analysis")).Should().Be(0);
        result.GetProperty("averagedStats").EnumerateArray()
            .Where(h => h.GetProperty("count").GetInt32() > 0)
            .Should().OnlyContain(h => h.GetProperty("min").GetDouble() == InRange);
    }

    [Fact]
    public async Task The_calendar_leaves_out_the_excluded_readings()
    {
        var path = $"/api/v4/statistics/punch-card?startDate={_now.AddDays(-1):yyyy-MM-dd}&endDate={_now.AddDays(1):yyyy-MM-dd}";

        var days = (await GetAsync(path)).GetProperty("months").EnumerateArray()
            .SelectMany(m => m.GetProperty("days").EnumerateArray()).ToList();

        days.Sum(d => d.GetProperty("totalReadings").GetInt32()).Should().Be(Kept);
        days.Sum(d => d.GetProperty("lowCount").GetInt32() + d.GetProperty("veryLowCount").GetInt32()).Should().Be(0);
    }

    [Fact]
    public async Task The_calendar_says_that_all_the_readings_of_a_day_are_excluded()
    {
        var noon = new DateTimeOffset(_now.UtcDateTime.Date.AddDays(-10).AddHours(12), TimeSpan.Zero);
        var entries = Enumerable.Range(0, Kept)
            .Select(i => new { type = "sgv", sgv = FalseLow, date = noon.AddMinutes(5 * i).ToUnixTimeMilliseconds() }).ToArray();
        (await _owner.PostAsJsonAsync("/api/v1/entries", entries)).EnsureSuccessStatusCode();
        // The span reaches into the day before, which has no reading.
        await ExcludeAsync(noon.AddDays(-1), noon.AddHours(2));

        var path = $"/api/v4/statistics/punch-card?startDate={noon.AddDays(-1):yyyy-MM-dd}&endDate={noon:yyyy-MM-dd}";
        var days = (await GetAsync(path)).GetProperty("months").EnumerateArray()
            .SelectMany(m => m.GetProperty("days").EnumerateArray()).OrderBy(d => d.GetProperty("date").GetString()).ToList();

        days.Select(d => d.GetProperty("totalReadings").GetInt32()).Should().Equal(0, 0);
        days.Select(d => d.GetProperty("hasOnlyExcludedReadings").GetBoolean()).Should().Equal(false, true);
    }

    [Fact]
    public async Task Posted_readings_leave_out_those_in_excluded_time()
    {
        var posted = Enumerable.Range(1, 2 * Kept)
            .Select(i => new { timestamp = At(i).UtcDateTime, mgdl = i <= Kept ? InRange : FalseLow })
            .ToArray();

        var response = await _owner.PostAsJsonAsync("/api/v4/statistics/time-in-range", new { entries = posted });
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);

        var percentages = JsonDocument.Parse(body).RootElement.GetProperty("percentages");
        (percentages.GetProperty("veryLow").GetDouble() + percentages.GetProperty("low").GetDouble()).Should().Be(0);
        percentages.GetProperty("target").GetDouble().Should().Be(100);
    }

    [Fact]
    public async Task The_year_overview_leaves_out_the_excluded_readings()
    {
        var anchor = MidMonthBefore(_now.AddDays(-1));
        var entries = Enumerable.Range(0, 100)
            .Select(i => new { type = "sgv", sgv = InRange, date = anchor.AddMinutes(-5 * i).ToUnixTimeMilliseconds() })
            .Concat(Enumerable.Range(1, Kept)
                .Select(i => new { type = "sgv", sgv = FalseLow, date = anchor.AddMinutes(5 * i).ToUnixTimeMilliseconds() }))
            .ToArray();
        (await _owner.PostAsJsonAsync("/api/v1/entries", entries)).EnsureSuccessStatusCode();
        await ExcludeAsync(anchor.AddMinutes(1), anchor.AddMinutes(5 * Kept + 1));
        var year = anchor.Year;
        var gri = (await GetAsync($"/api/v4/year-overview/gri-timeline?year={year}")).GetProperty("periods").EnumerateArray()
            .Where(p => p.GetProperty("readingCount").GetInt32() > 0).ToList();
        var daily = (await GetAsync($"/api/v4/year-overview/daily-summary?year={year}")).GetProperty("days").EnumerateArray()
            .Where(d => d.GetProperty("averageGlucoseMgdl").ValueKind == JsonValueKind.Number).ToList();
        var eA1c = (await GetAsync($"/api/v4/year-overview/ehba1c-timeline?year={year}")).GetProperty("points").EnumerateArray().ToList();

        gri.Should().NotBeEmpty().And.OnlyContain(p => p.GetProperty("averageGlucoseMgdl").GetDouble() == InRange);
        daily.Should().NotBeEmpty().And.OnlyContain(d => d.GetProperty("averageGlucoseMgdl").GetDouble() == InRange);
        eA1c.Should().NotBeEmpty().And.OnlyContain(p =>
            p.GetProperty("weightedAverageGlucoseMgdl").GetDouble() == InRange
            && p.GetProperty("estimatedA1cPercent").GetDouble() == ScaledRounding.Round(GlucoseStatistics.EstimatedA1C(InRange), 2));
    }

    [Fact]
    public async Task A_night_of_sleep_leaves_out_the_excluded_readings()
    {
        var session = await WithTenantScopeAsync(services => services.GetRequiredService<ISleepService>().UpsertSessionAsync(new SleepSession
        {
            StartTime = At(2 * Kept + 1).UtcDateTime,
            EndTime = _now.UtcDateTime,
            Type = SleepSessionType.Overnight,
            DetectionMethod = SleepDetectionMethod.Manual,
            Source = SleepSource.Manual,
            DurationMs = (long)(_now - At(2 * Kept + 1)).TotalMilliseconds,
            TotalSleepMs = (long)(_now - At(2 * Kept + 1)).TotalMilliseconds,
        }));

        var tir = (await GetAsync($"/api/v4/sleep/report/single-night/{session.Id}")).GetProperty("overnightTir");

        tir.GetProperty("meanBg").GetInt32().Should().Be((int)InRange);
        (tir.GetProperty("veryLowPct").GetDouble() + tir.GetProperty("lowPct").GetDouble()).Should().Be(0);
    }

    [Fact]
    public async Task The_year_in_review_reads_no_excluded_reading()
    {
        var today = DateOnly.FromDateTime(_now.UtcDateTime);
        var request = new WrappedReadRequest(
            At(2 * Kept + 1).UtcDateTime, _now.UtcDateTime, new WrappedWindow(today.AddDays(-1), today), TimeZoneInfo.Utc,
            new WrappedAccess(Glucose: true, Treatments: false, Devices: false, Steps: false, HeartRate: false, Sleep: false,
                Alerts: false, Therapy: false, Members: false),
            ViewerSubjectId: null);

        var sources = await WithTenantScopeAsync(services =>
            services.GetRequiredService<WrappedDataReader>().ReadAsync(request, CancellationToken.None));

        sources.Glucose.Should().HaveCount(Kept).And.OnlyContain(r => r.Mgdl == InRange);
        sources.FirstReadingUtc.Should().Be(
            DateTimeOffset.FromUnixTimeMilliseconds(At(2 * Kept).ToUnixTimeMilliseconds()).UtcDateTime,
            "the first reading is a date, not a statistic");
    }

    [Fact]
    public async Task A_persons_mark_leaves_its_readings_out_at_once_and_its_removal_counts_them_again()
    {
        (await EntryCountAsync()).Should().Be(Kept, "the period statistics are now cached");

        var start = At(Kept).AddMinutes(-1);
        var mark = new { startMills = start.ToUnixTimeMilliseconds(), endMills = At(Kept / 2).AddMinutes(-1).ToUnixTimeMilliseconds() };
        var created = await _owner.PostAsJsonAsync("/api/v4/erroneous-readings/marks", mark);
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var id = JsonDocument.Parse(await created.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetString();

        (await EntryCountAsync()).Should().Be(Kept - Kept / 2, "the mark covers the older half of the readings in range");
        var day = await GetAsync($"/api/v4/erroneous-readings/day?date={start.UtcDateTime:yyyy-MM-dd}");
        day.GetProperty("episodes").EnumerateArray()
            .Should().Contain(e => e.GetProperty("kind").GetString() == "Marked" && e.GetProperty("id").GetString() == id);

        var moved = await _owner.PutAsJsonAsync($"/api/v4/erroneous-readings/marks/{id}",
            new { mark.startMills, endMills = At(Kept - 1).AddMinutes(-1).ToUnixTimeMilliseconds() });
        moved.StatusCode.Should().Be(HttpStatusCode.OK, await moved.Content.ReadAsStringAsync());
        (await EntryCountAsync()).Should().Be(Kept - 1);

        (await _owner.DeleteAsync($"/api/v4/erroneous-readings/marks/{id}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await EntryCountAsync()).Should().Be(Kept);
    }

    [Fact]
    public async Task A_span_the_state_spans_endpoint_moves_out_of_the_exclusions_counts_its_readings_at_once()
    {
        (await EntryCountAsync()).Should().Be(Kept, "the period statistics are now cached");

        var moved = await _owner.PutAsJsonAsync($"/api/v4/state-spans/{_falseLows.Id}", new { category = "Exercise" });
        moved.StatusCode.Should().Be(HttpStatusCode.OK, await moved.Content.ReadAsStringAsync());

        (await EntryCountAsync()).Should().Be(2 * Kept);
    }

    [Fact]
    public async Task An_open_exclusion_is_listed_outside_its_range_and_is_removed_restored_and_ended()
    {
        var start = At(Kept / 2).AddMinutes(-1);
        var id = Guid.CreateVersion7();
        await using (var conn = await OpenPostgresAsync())
            await conn.ExecuteAsync(
                """
                INSERT INTO state_spans (id, tenant_id, category, state, source, original_id, start_timestamp)
                VALUES (@id, @tenant, 'DataExclusion', 'SensorError', 'test', @key, @start)
                """,
                ("id", id), ("tenant", Fixture.TenantId), ("key", $"exclusion_{id:N}"), ("start", start.UtcDateTime));
        const int beforeIt = Kept - Kept / 2;
        (await EntryCountAsync()).Should().Be(beforeIt, "every reading after its start is left out");

        var open = (await OpenExclusionsAsync()).Should().ContainSingle("the report is for a week before it").Subject;
        open.GetProperty("startMills").GetInt64().Should().Be(start.ToUnixTimeMilliseconds());
        open.GetProperty("state").GetString().Should().Be(nameof(DataExclusionState.SensorError));
        var openId = open.GetProperty("id").GetString();

        (await _owner.DeleteAsync($"/api/v4/erroneous-readings/open/{openId}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await EntryCountAsync()).Should().Be(Kept);

        var restored = await _owner.PostAsync($"/api/v4/state-spans/{openId}/restore", null);
        restored.StatusCode.Should().Be(HttpStatusCode.OK, await restored.Content.ReadAsStringAsync());
        (await OpenExclusionsAsync()).Should().ContainSingle().Which.GetProperty("id").GetString().Should().Be(openId);
        (await EntryCountAsync()).Should().Be(beforeIt);

        (await EndAsync(start)).StatusCode.Should().Be(HttpStatusCode.BadRequest, "an end must be after the start");
        var ended = await EndAsync(At(3).AddMinutes(-1));
        ended.StatusCode.Should().Be(HttpStatusCode.OK, await ended.Content.ReadAsStringAsync());
        (await OpenExclusionsAsync()).Should().BeEmpty();
        (await EntryCountAsync()).Should().Be(Kept - 3);

        Task<HttpResponseMessage> EndAsync(DateTimeOffset end) => _owner.PutAsJsonAsync(
            $"/api/v4/erroneous-readings/open/{openId}/end", new { endMills = end.ToUnixTimeMilliseconds() });
    }

    private async Task<List<JsonElement>> OpenExclusionsAsync()
    {
        var report = await GetAsync(
            $"/api/v4/erroneous-readings?startDate={_now.AddDays(-14).UtcDateTime:O}&endDate={_now.AddDays(-7).UtcDateTime:O}");
        return [.. report.GetProperty("openExclusions").EnumerateArray()];
    }

    [Fact]
    public async Task A_sensor_error_is_not_a_mark_a_person_can_move_or_remove()
    {
        var sensorError = await ExcludeAsync(At(2), At(1));
        var period = new { startMills = At(3).ToUnixTimeMilliseconds(), endMills = At(1).ToUnixTimeMilliseconds() };

        (await _owner.PutAsJsonAsync($"/api/v4/erroneous-readings/marks/{sensorError.Id}", period)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await _owner.DeleteAsync($"/api/v4/erroneous-readings/marks/{sensorError.Id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await _owner.PostAsJsonAsync("/api/v4/erroneous-readings/marks", new { startMills = 5, endMills = 5 }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    private async Task<int> EntryCountAsync() =>
        (await GetAsync("/api/v4/statistics/periods")).GetProperty("lastDay").GetProperty("entryCount").GetInt32();

    [Fact]
    public async Task A_clock_face_summary_leaves_out_the_excluded_readings()
    {
        var face = new { rows = new[] { new { elements = new[] { new { type = "summary", hours = 3 } } } } };

        var response = await _owner.PostAsJsonAsync("/api/v4/clockfaces/preview/data", face);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);

        var summary = JsonDocument.Parse(body).RootElement.GetProperty("summaries")[0];
        summary.GetProperty("readings").GetInt32().Should().Be(Kept);
        summary.GetProperty("belowPercent").GetDouble().Should().Be(0);
    }

    [Fact]
    public async Task A_report_leaves_the_excluded_readings_out_of_its_figures_and_keeps_them_on_its_chart()
    {
        var spec = new
        {
            version = 1,
            title = "Exclusions",
            panels = new object[]
            {
                new
                {
                    kind = "chart",
                    range = new { hours = 3 },
                    tracks = new[] { new { layers = new[] { new { dataset = new { name = "glucose_series" }, mark = "line", bindings = new { y = new[] { "glucose" } } } } } },
                },
                new { kind = "stat_tiles", dataset = new { name = "glucose_statistics" }, range = new { hours = 3 } },
            },
        };

        var response = await _owner.PostAsJsonAsync("/api/v4/reports/custom/run", new { spec });
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        var panels = JsonDocument.Parse(body).RootElement.GetProperty("result").GetProperty("panels");

        var chart = panels[0];
        chart.GetProperty("context").GetString().Should().EndWith($"{Kept} readings.");
        chart.GetProperty("summary").GetString().Should().Contain("Below: 0%.");
        chart.GetRawText().Should().Contain($"\"glucose\":{FalseLow}", "the chart still draws the readings under the span");
        panels[1].GetProperty("rows")[0].GetProperty("readings").GetInt32().Should().Be(Kept);
    }

    [Fact]
    public async Task The_dashboard_chart_shades_the_excluded_time_and_still_draws_its_readings()
    {
        var chart = await GetAsync(
            $"/api/v4/chartdata/dashboard?startTime={_now.AddHours(-3).ToUnixTimeMilliseconds()}&endTime={_now.ToUnixTimeMilliseconds()}");

        var span = chart.GetProperty("dataExclusionSpans").EnumerateArray().Should().ContainSingle().Subject;
        span.GetProperty("startMills").GetInt64().Should().Be(At(2 * Kept).AddMinutes(-1).ToUnixTimeMilliseconds());
        span.GetProperty("endMills").GetInt64().Should().Be(At(Kept).AddMinutes(-1).ToUnixTimeMilliseconds());
        chart.GetProperty("glucoseData").EnumerateArray().Should().Contain(p => p.GetProperty("sgv").GetDouble() == FalseLow);
    }

    [Fact]
    public async Task A_report_period_says_how_much_time_statistics_leave_out()
    {
        var excluded = await GetAsync(
            $"/api/v4/statistics/excluded-time?startDate={_now.AddHours(-3).UtcDateTime:O}&endDate={_now.UtcDateTime:O}");

        excluded.GetProperty("minutes").GetDouble().Should().Be(5 * Kept);
        excluded.GetProperty("periods").GetInt32().Should().Be(1);
    }

    [Fact]
    public async Task The_legacy_reads_and_the_alert_reads_keep_the_excluded_readings()
    {
        var v1 = await _owner.GetFromJsonAsync<JsonElement>($"/api/v1/entries.json?count={4 * Kept}");
        var v3 = await GetAsync($"/api/v3/entries?limit={4 * Kept}");
        var alertSeries = await WithTenantScopeAsync(async services =>
        {
            var glucose = services.GetRequiredService<ISensorGlucoseRepository>();
            return (await glucose.GetTrustedAsync(null, null, 4 * Kept, 0, descending: true)).ToList();
        });

        v1.GetArrayLength().Should().Be(2 * Kept);
        v3.GetProperty("result").GetArrayLength().Should().Be(2 * Kept);
        alertSeries.Should().HaveCount(2 * Kept).And.Contain(r => r.Mgdl == FalseLow);
    }

    private async Task<JsonElement> GetAsync(string path)
    {
        var response = await _owner.GetAsync(path);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, $"{path}: {body}");
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    private static JsonElement Basic(JsonElement analytics) => analytics.GetProperty("basicStats");

    private static double TimeBelow(JsonElement analytics)
    {
        var percentages = analytics.GetProperty("timeInRange").GetProperty("percentages");
        return percentages.GetProperty("veryLow").GetDouble() + percentages.GetProperty("low").GetDouble();
    }
}
