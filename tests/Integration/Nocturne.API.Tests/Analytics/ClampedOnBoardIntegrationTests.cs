using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration.Analytics;

/// <summary>
/// Insulin on board and the basal for a history-clamped member beside the owner's, on PostgreSQL, whose policies hide a dose given just
/// before the 24-hour edge. The insulin action time is 4 hours.
/// </summary>
[Collection(ApiIntegrationShards.Five)]
[Trait("Category", "Integration")]
public class ClampedOnBoardIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : LoopAnalysisIntegrationTestBase(fixture, output)
{
    [Fact]
    public async Task A_clamped_member_gets_no_calculated_value_where_a_hidden_dose_can_act_and_the_owners_after_it()
    {
        await SeedProfileAsync("UTC");
        var now = DateTimeOffset.UtcNow;
        await SeedBolusesAsync((now.AddHours(-24).AddMinutes(-5), 10), (now.AddHours(-2), 3));
        using var clamped = await CreateHistoryClampedClientAsync();
        var soonAfterTheEdge = now.AddHours(-23).ToUnixTimeMilliseconds();
        var later = now.AddHours(-1).ToUnixTimeMilliseconds();

        var dashboard = $"/api/v4/chartdata/dashboard?startTime={soonAfterTheEdge}&endTime={now.ToUnixTimeMilliseconds()}&intervalMinutes=60";
        var ownersChart = Values(await GetOkAsync(AuthenticatedClient, dashboard));
        var clampedChart = Values(await GetOkAsync(clamped, dashboard));
        ownersChart[soonAfterTheEdge].Should().BeGreaterThan(5);
        clampedChart[soonAfterTheEdge].Should().BeNull();
        clampedChart[later].Should().BeGreaterThan(0).And.Be(ownersChart[later]);

        foreach (var path in new[] { "/api/v1/iob?time=", "/api/v1/iob/treatments?time=" })
        {
            (await GetOkAsync(AuthenticatedClient, path + soonAfterTheEdge)).GetProperty("iob").GetDouble().Should().BeGreaterThan(5);
            Absent(await GetOkAsync(clamped, path + soonAfterTheEdge), "iob").Should().BeTrue(path);
            (await GetOkAsync(clamped, path + later)).GetProperty("iob").GetDouble().Should().BeGreaterThan(0, path);
        }

        var hourly = await GetOkAsync(clamped, $"/api/v1/iob/hourly?intervalMinutes=60&hours=1&startTime={soonAfterTheEdge}");
        Absent(hourly.GetProperty("data")[0], "totalIOB").Should().BeTrue();

        (await GetOkAsync(clamped, "/api/v1/iob")).GetProperty("iob").GetDouble().Should().BeGreaterThan(0, "the present is whole");
    }

    [Fact]
    public async Task A_clamped_member_is_not_shown_the_schedule_where_a_hidden_temp_basal_ran()
    {
        await SeedProfileAsync("UTC");
        var now = DateTimeOffset.UtcNow;
        await SeedTempBasalAsync(now.AddHours(-24).AddMinutes(-5), now.AddHours(-20), 3);
        using var clamped = await CreateHistoryClampedClientAsync();
        var hidden = now.AddHours(-23).ToUnixTimeMilliseconds();
        var later = now.AddHours(-1).ToUnixTimeMilliseconds();

        foreach (var (client, rateThen) in new (HttpClient, double?)[] { (AuthenticatedClient, 3), (clamped, null) })
        {
            var range = $"startTime={hidden}&endTime={now.ToUnixTimeMilliseconds()}";
            foreach (var points in new[]
            {
                (await GetOkAsync(client, $"/api/v4/chartdata/dashboard?{range}&intervalMinutes=60")).GetProperty("basalSeries"),
                (await GetOkAsync(client, $"/api/v4/chartdata/basal-series?{range}")).GetProperty("points"),
            })
            {
                RateAt(points, hidden).Should().Be(rateThen);
                RateAt(points, later).Should().Be(1);
            }

            BasalRate(await GetOkAsync(client, $"/api/v4/retrospective/at?time={hidden}")).Should().Be(rateThen);
            BasalRate(await GetOkAsync(client, $"/api/v4/retrospective/at?time={later}")).Should().Be(1);
        }
    }

    private static double? RateAt(JsonElement points, long mills)
    {
        var point = points.EnumerateArray().Last(p => p.GetProperty("timestamp").GetInt64() <= mills);
        return Absent(point, "rate") ? null : point.GetProperty("rate").GetDouble();
    }

    private static double? BasalRate(JsonElement answer) =>
        Absent(answer, "basal") ? null : answer.GetProperty("basal").GetProperty("rate").GetDouble();

    private async Task SeedTempBasalAsync(DateTimeOffset start, DateTimeOffset end, double rate)
    {
        using var scope = TenantScope();
        await using var context = await scope.ServiceProvider.GetRequiredService<INocturneDbContextFactory>().CreateAsync();
        context.TempBasals.Add(new TempBasalEntity
        {
            Id = Guid.NewGuid(),
            StartTimestamp = start.UtcDateTime,
            EndTimestamp = end.UtcDateTime,
            Rate = rate,
            Origin = "Algorithm",
            DataSource = "test",
        });
        await context.SaveChangesAsync();
    }

    private static Dictionary<long, double?> Values(JsonElement chart) =>
        chart.GetProperty("iobSeries").EnumerateArray().ToDictionary(
            p => p.GetProperty("timestamp").GetInt64(),
            p => Absent(p, "value") ? (double?)null : p.GetProperty("value").GetDouble());

    private async Task SeedBolusesAsync(params (DateTimeOffset At, double Units)[] boluses)
    {
        using var scope = TenantScope();
        await using var context = await scope.ServiceProvider.GetRequiredService<INocturneDbContextFactory>().CreateAsync();
        foreach (var (at, units) in boluses)
            context.Boluses.Add(new BolusEntity { Id = Guid.NewGuid(), Timestamp = at.UtcDateTime, Insulin = units, BolusKind = "Manual", DataSource = "test" });
        await context.SaveChangesAsync();
    }
}
