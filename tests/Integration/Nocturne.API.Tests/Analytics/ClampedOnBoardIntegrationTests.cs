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
/// Insulin on board for a history-clamped member beside the owner's, on PostgreSQL, whose policies hide a dose given just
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
