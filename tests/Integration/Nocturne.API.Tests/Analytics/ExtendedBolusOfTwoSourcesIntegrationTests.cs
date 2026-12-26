using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Xunit;
using Xunit.Abstractions;
using BolusType = Nocturne.Core.Models.V4.BolusType;

namespace Nocturne.API.Tests.Integration.Analytics;

/// <summary>
/// A dual bolus of 5 U, 2 of them at once and 3 over two hours, that a pump connector reports as a bolus and AAPS as a
/// temp basal over the 1.0 U/h schedule. Every calculation gives the figures of a day on which the pump reported the
/// bolus and the scheduled basal under it.
/// </summary>
[Collection(ApiIntegrationShards.Eight)]
[Trait("Category", "Integration")]
public class ExtendedBolusOfTwoSourcesIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : LoopAnalysisIntegrationTestBase(fixture, output)
{
    private static readonly DateTime OneSource = new(2024, 6, 10, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime TwoSources = new(2024, 6, 17, 0, 0, 0, DateTimeKind.Utc);

    private static long Mills(DateTime at) => new DateTimeOffset(at).ToUnixTimeMilliseconds();

    private Task StoreBolusAsync(DateTime at, double? atOnce = 2) => WithTenantScopeAsync(async sp =>
        await sp.GetRequiredService<IBolusRepository>().CreateAsync(
            new Bolus
            {
                Timestamp = at,
                Insulin = 5,
                ImmediateInsulin = atOnce,
                BolusType = BolusType.Dual,
                Duration = 120,
                DataSource = "mylife-connector",
                LegacyId = $"bolus-{Mills(at)}",
            },
            WriteOrigin.Backfill));

    private async Task UploadFromAapsAsync(DateTime at)
    {
        var response = await AuthenticatedClient.PostAsJsonAsync("/api/v1/treatments", new Dictionary<string, object>
        {
            ["eventType"] = "Temp Basal",
            ["created_at"] = at.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture),
            ["enteredBy"] = "openaps://AndroidAPS",
            ["duration"] = 120,
            ["rate"] = 2.5,
            ["absolute"] = 2.5,
            ["type"] = "FAKE_EXTENDED",
        });
        response.EnsureSuccessStatusCode();
    }

    private Task<TempBasal> StoredTempAsync(DateTime at) => WithTenantScopeAsync(async sp =>
        (await sp.GetRequiredService<ITempBasalRepository>().GetAsync(
            at.AddSeconds(-1), at.AddSeconds(1), null, null, 10, 0, true, CancellationToken.None)).Single());

    private async Task SeedAsync(double? atOnce = 2)
    {
        await SeedProfileAsync("UTC");
        // The basal before the first pump record of a loop is unknown, so one stands well before both days.
        await StoreScheduledBasalAsync(OneSource.AddDays(-5));
        await StoreBolusAsync(OneSource.AddHours(10));
        await StoreScheduledBasalAsync(OneSource.AddHours(10));
        await StoreBolusAsync(TwoSources.AddHours(10), atOnce);
        await UploadFromAapsAsync(TwoSources.AddHours(10));
        (await StoredTempAsync(TwoSources.AddHours(10))).Origin.Should().Be(TempBasalOrigin.ExtendedBolus);
    }

    private Task StoreScheduledBasalAsync(DateTime at) => WithTenantScopeAsync(async sp =>
        await sp.GetRequiredService<ITempBasalRepository>().CreateAsync(
            new TempBasal
            {
                StartTimestamp = at,
                EndTimestamp = at.AddHours(2),
                Rate = 1.0,
                ScheduledRate = 1.0,
                Origin = TempBasalOrigin.Scheduled,
                OriginEvidence = TempBasalOriginEvidence.Reported,
                DataSource = "aaps",
            },
            WriteOrigin.Backfill));

    /// <summary>What only draws the bolus in the basal area too, on the day two sources report it.</summary>
    private static readonly HashSet<string> Drawing =
        ["pumpRate", "extendedBolusRate", "countedByBolus", "extendedPartInBasal", "maxBasalRate"];

    /// <summary>Every number and flag of an answer by its path, without <see cref="Drawing"/>, with an instant as its time since <paramref name="day"/>.
    /// The end of the hourly IOB is the present, whatever day it starts on.</summary>
    private static Dictionary<string, string> Figures(JsonElement answer, DateTime day)
    {
        var figures = new Dictionary<string, string>();
        void Add(string path, JsonElement element)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Object:
                    foreach (var property in element.EnumerateObject().Where(p => p.Name != "endTime" && !Drawing.Contains(p.Name)))
                        Add($"{path}.{property.Name}", property.Value);
                    break;
                case JsonValueKind.Array:
                    var i = 0;
                    foreach (var item in element.EnumerateArray())
                        Add($"{path}[{i++}]", item);
                    break;
                case JsonValueKind.Number:
                    var number = element.GetDouble();
                    figures[path] = (number > 1e12 ? number - Mills(day) : number).ToString(CultureInfo.InvariantCulture);
                    break;
                case JsonValueKind.True or JsonValueKind.False:
                    figures[path] = element.ValueKind.ToString();
                    break;
            }
        }
        Add("", answer);
        return figures;
    }

    private static string Date(DateTime day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string Range(DateTime day) => $"startDate={Date(day)}T00:00:00Z&endDate={Date(day)}T23:59:59.999Z";

    private static string Window(DateTime day) => $"startTime={Mills(day)}&endTime={Mills(day.AddDays(1))}";

    public static TheoryData<string> Reads => new(Paths.Keys);

    private static readonly Dictionary<string, Func<DateTime, string>> Paths = new()
    {
        ["iob while it runs"] = day => $"/api/v1/iob/treatments?time={Mills(day.AddHours(11))}",
        ["iob after it"] = day => $"/api/v1/iob/treatments?time={Mills(day.AddHours(13))}",
        ["hourly iob"] = day => $"/api/v1/iob/hourly?startTime={Mills(day)}",
        ["retrospective instant"] = day => $"/api/v4/retrospective/at?time={Mills(day.AddHours(11))}",
        ["retrospective timeline"] = day => $"/api/v4/retrospective/timeline?date={Date(day)}",
        ["retrospective basal"] = day => $"/api/v4/retrospective/basal-timeline?date={Date(day)}",
        ["dashboard"] = day => $"/api/v4/chartdata/dashboard?{Window(day)}",
        ["basal series"] = day => $"/api/v4/chartdata/basal-series?{Window(day)}",
        ["basal spans"] = day => $"/api/v4/chartdata/basal-delivery-spans?{Window(day)}",
        ["insulin report"] = day => $"/api/v4/statistics/insulin-delivery-stats?{Range(day)}",
        ["basal analysis"] = day => $"/api/v4/statistics/basal-analysis?{Range(day)}",
        ["daily ratios"] = day => $"/api/v4/statistics/daily-basal-bolus-ratios?{Range(day)}",
        ["hourly insulin"] = day => $"/api/v4/statistics/hourly-insulin-delivery?{Range(day)}",
        ["daily profile"] = day => $"/api/v4/loop-analysis/daily-profile?startDate={Date(day)}&endDate={Date(day)}",
    };

    [Theory]
    [MemberData(nameof(Reads))]
    public async Task EveryCalculationCountsItOnce(string read)
    {
        await SeedAsync();

        var one = await ReadAsync(read, OneSource);
        one.Should().NotBeEmpty();
        (await ReadAsync(read, TwoSources)).Should().Equal(one);
    }

    private async Task<Dictionary<string, string>> ReadAsync(string read, DateTime day)
    {
        var response = await AuthenticatedClient.GetAsync(Paths[read](day));
        var body = await response.Content.ReadAsStringAsync();
        response.IsSuccessStatusCode.Should().BeTrue(body);
        return Figures(JsonSerializer.Deserialize<JsonElement>(body), day);
    }

    /// <summary>The marker says how much, and the basal area says when.</summary>
    [Theory]
    [InlineData(2.0)]
    [InlineData(null)]
    public async Task TheChartLinksTheBolusAndTheTempBasal(double? atOnce)
    {
        await SeedAsync(atOnce);

        var chart = await AuthenticatedClient.GetFromJsonAsync<JsonElement>(Paths["dashboard"](TwoSources));

        var marker = chart.GetProperty("bolusMarkers").EnumerateArray().Single();
        marker.GetProperty("insulin").GetDouble().Should().Be(5);
        marker.GetProperty("extendedPartInBasal").GetBoolean().Should().BeTrue();
        chart.GetProperty("maxBasalRate").GetDouble().Should().Be(2.5);
        foreach (var points in new[]
                 {
                     chart.GetProperty("basalSeries"),
                     (await AuthenticatedClient.GetFromJsonAsync<JsonElement>(Paths["basal series"](TwoSources))).GetProperty("points"),
                 })
        {
            var linked = points.EnumerateArray().Single(p => p.TryGetProperty("countedByBolus", out var b) && b.ValueKind == JsonValueKind.Object);
            linked.GetProperty("timestamp").GetInt64().Should().Be(Mills(TwoSources.AddHours(10)));
            (linked.GetProperty("rate").GetDouble(), linked.GetProperty("pumpRate").GetDouble()).Should().Be((1.0, 2.5));
            linked.GetProperty("countedByBolus").GetProperty("treatmentId").GetString()
                .Should().Be(marker.GetProperty("treatmentId").GetString());
        }

        var oneSource = await AuthenticatedClient.GetFromJsonAsync<JsonElement>(Paths["dashboard"](OneSource));
        oneSource.GetProperty("bolusMarkers").EnumerateArray().Single().GetProperty("extendedPartInBasal").GetBoolean().Should().BeFalse();
    }

    /// <summary>The temp basal gives the split, so the insulin acts as it does when the pump reports the split.</summary>
    [Theory]
    [InlineData("iob while it runs")]
    [InlineData("iob after it")]
    [InlineData("hourly iob")]
    [InlineData("retrospective timeline")]
    [InlineData("dashboard")]
    [InlineData("retrospective instant")]
    [InlineData("insulin report")]
    [InlineData("hourly insulin")]
    [InlineData("daily profile")]
    public async Task ADualBolusOfUnknownSplitCountsAsOneOfKnownSplit(string read)
    {
        await SeedAsync(atOnce: null);

        (await ReadAsync(read, TwoSources)).Should().Equal(await ReadAsync(read, OneSource));
    }

    [Fact]
    public async Task TheInsulinReportCountsFiveUnitsOfBolusAndTheScheduleUnderThem()
    {
        await SeedAsync();

        var report = await AuthenticatedClient.GetFromJsonAsync<JsonElement>(Paths["insulin report"](TwoSources));

        report.GetProperty("totalBolus").GetDouble().Should().Be(5);
        report.GetProperty("totalInsulin").GetDouble().Should().BeApproximately(
            5 + report.GetProperty("totalBasal").GetDouble(), 0.001);
        report.GetProperty("additionalBasal").GetDouble().Should().Be(0);
    }

    [Fact]
    public async Task TheYearOverviewCountsItOnce()
    {
        await SeedAsync();

        var days = (await AuthenticatedClient.GetFromJsonAsync<JsonElement>("/api/v4/year-overview/daily-summary?year=2024"))
            .GetProperty("days").EnumerateArray().ToDictionary(d => d.GetProperty("date").GetString()!);
        var (one, two) = (days[Date(OneSource)], days[Date(TwoSources)]);

        two.GetProperty("totalBolusUnits").GetDouble().Should().Be(5);
        two.GetProperty("totalBasalUnits").GetDouble().Should().Be(24).And.Be(one.GetProperty("totalBasalUnits").GetDouble());
        two.GetProperty("totalDailyDose").GetDouble().Should().Be(one.GetProperty("totalDailyDose").GetDouble());
    }

    [Fact]
    public async Task ACancelWritesTheStoredRateBack()
    {
        await SeedProfileAsync("UTC");
        var now = DateTimeOffset.UtcNow.UtcDateTime;
        var start = now.AddMinutes(-30);
        start = start.AddTicks(-(start.Ticks % TimeSpan.TicksPerSecond));
        await StoreBolusAsync(start);
        await UploadFromAapsAsync(start);

        var cancelled = await AuthenticatedClient.PostAsJsonAsync(
            "/api/v4/insulin/temp-basals/bulk", new[] { new { timestamp = now, isCancel = true } });
        cancelled.IsSuccessStatusCode.Should().BeTrue(await cancelled.Content.ReadAsStringAsync());

        var stored = await StoredTempAsync(start);
        (stored.Rate, stored.Origin).Should().Be((2.5, TempBasalOrigin.ExtendedBolus));
        stored.EndTimestamp.Should().BeCloseTo(now, TimeSpan.FromSeconds(1));
    }
}
