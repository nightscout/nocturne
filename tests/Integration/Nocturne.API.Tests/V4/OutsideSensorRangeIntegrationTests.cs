using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Infrastructure.Data.Entities;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration.V4;

/// <summary>
/// A reading that says it was past the sensor's range (<see cref="Nocturne.Core.Models.V4.SensorRangeSide"/>):
/// served back wherever it is read, no change since it, and the same alert as any reading of its value.
/// </summary>
[Collection(ApiIntegrationShards.Eight)]
[Trait("Category", "Integration")]
public class OutsideSensorRangeIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const string Readings = "/api/v4/glucose/sensor";
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    private async Task<JsonElement> UploadAsync(double minutesAgo, double mgdl, string? side)
    {
        var body = new JsonObject
        {
            ["timestamp"] = Now.AddMinutes(-minutesAgo).ToString("O"),
            ["mgdl"] = mgdl,
            ["dataSource"] = "client-app",
            ["syncIdentifier"] = $"r{minutesAgo}",
        };
        if (side is not null)
            body["outsideSensorRange"] = side;
        using var response = await AuthenticatedClient.PostAsJsonAsync(Readings, body);
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private Task<JsonElement> GetAsync(string path) => AuthenticatedClient.GetFromJsonAsync<JsonElement>(path);

    private static string? SideOf(JsonElement reading) =>
        reading.TryGetProperty("outsideSensorRange", out var side) ? side.GetString() : null;

    [Theory]
    [InlineData(39, "Below")]
    [InlineData(401, "Above")]
    [InlineData(401, null)]
    public async Task What_the_client_said_is_read_back_and_a_value_alone_says_nothing(double mgdl, string? side)
    {
        var id = (await UploadAsync(1, mgdl, side)).GetProperty("id").GetString();

        var one = await GetAsync($"{Readings}/{id}");
        SideOf(one).Should().Be(side);
        one.GetProperty("mgdl").GetDouble().Should().Be(mgdl, "the number stays beside it");
        SideOf((await GetAsync($"{Readings}/trusted")).GetProperty("data")[0]).Should().Be(side);
        var current = (await GetAsync("/api/v4/summary")).GetProperty("current");
        SideOf(current).Should().Be(side);
        current.GetProperty("sgv").GetDouble().Should().Be(mgdl);

        var entry = (await GetAsync("/api/v1/entries.json?count=1"))[0];
        entry.GetProperty("sgv").GetDouble().Should().Be(mgdl);
        SideOf(entry).Should().Be(side);
    }

    [Fact]
    public async Task An_edit_through_v3_keeps_it_and_a_v4_update_that_leaves_it_out_clears_it()
    {
        var created = await UploadAsync(1, 401, "Above");
        var id = created.GetProperty("id").GetString();
        var served = created.GetProperty("legacyApiId").GetString();

        using (var patched = await AuthenticatedClient.PatchAsJsonAsync($"/api/v3/entries/{served}", new { noise = 1 }))
            patched.IsSuccessStatusCode.Should().BeTrue(await patched.Content.ReadAsStringAsync());
        SideOf(await GetAsync($"{Readings}/{id}")).Should().Be("Above");

        using (var updated = await AuthenticatedClient.PutAsJsonAsync($"{Readings}/{id}", new { timestamp = Now.AddMinutes(-1), mgdl = 150 }))
            updated.IsSuccessStatusCode.Should().BeTrue(await updated.Content.ReadAsStringAsync());
        SideOf(await GetAsync($"{Readings}/{id}")).Should().BeNull();
    }

    [Theory]
    [InlineData("Above", "Above", null)]
    [InlineData(null, "Above", null)]
    [InlineData("Above", null, null)]
    [InlineData(null, null, 0.0)]
    public async Task The_change_since_or_to_such_a_reading_is_not_known(string? before, string? now, double? change)
    {
        await UploadAsync(6, 401, before);
        await UploadAsync(1, 401, now);

        var current = (await GetAsync("/api/v4/summary")).GetProperty("current");

        (current.TryGetProperty("delta", out var delta) && delta.ValueKind == JsonValueKind.Number ? delta.GetDouble() : (double?)null)
            .Should().Be(change);
    }

    [Fact]
    public async Task The_change_across_a_low_is_not_known()
    {
        await UploadAsync(11, 60, null);
        await UploadAsync(6, 39, "Below");
        await UploadAsync(1, 50, null);

        (await GetAsync("/api/v4/summary")).GetProperty("current").TryGetProperty("delta", out var delta);

        delta.ValueKind.Should().NotBe(JsonValueKind.Number, "60 to 50 would read as a fall, and glucose has just risen");
    }

    [Fact]
    public async Task The_chart_is_given_it()
    {
        await UploadAsync(6, 401, "Above");
        await UploadAsync(1, 380, null);

        var chart = await GetAsync(
            $"/api/v4/ChartData/dashboard?startTime={Now.AddHours(-1).ToUnixTimeMilliseconds()}&endTime={Now.ToUnixTimeMilliseconds()}");

        chart.GetProperty("glucoseData").EnumerateArray().Select(SideOf).Should().Equal("Above", null);
    }

    [Theory]
    [InlineData("<", 70, 39, "Below")]
    [InlineData(">", 250, 401, "Above")]
    public async Task Low_and_high_rules_fire_on_it(string op, int threshold, double mgdl, string side)
    {
        var ruleId = Guid.CreateVersion7();
        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
        {
            db.AlertRules.Add(new AlertRuleEntity
            {
                Id = ruleId,
                TenantId = Fixture.TenantId,
                Name = "Threshold",
                ConditionType = AlertConditionType.Threshold,
                ConditionParams = $$"""{"schema_version":2,"operator":"{{op}}","value":{{threshold}}}""",
                IsEnabled = true,
            });
            await db.SaveChangesAsync();
        }

        await UploadAsync(0, mgdl, side);

        var deadline = DateTime.UtcNow.AddSeconds(20);
        List<Guid> firing;
        do
        {
            firing = [.. (await GetAsync("/api/v4/alerts/active")).EnumerateArray().Select(e => e.GetProperty("alertRuleId").GetGuid())];
            if (firing.Count == 0)
                await Task.Delay(100);
        }
        while (firing.Count == 0 && DateTime.UtcNow < deadline);
        firing.Should().Equal(ruleId);
    }
}
