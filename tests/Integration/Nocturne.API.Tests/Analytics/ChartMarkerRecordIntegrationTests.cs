using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Models;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration.Analytics;

/// <summary>A marker of the chart names the record that a click on it reads, also for one uploaded through a Nightscout API.</summary>
[Collection(ApiIntegrationShards.Eight)]
[Trait("Category", "Integration")]
public class ChartMarkerRecordIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private static readonly DateTime At = new(2025, 3, 4, 12, 0, 0, DateTimeKind.Utc);

    private async Task UploadAsync(string id, string eventType, Dictionary<string, object> fields)
    {
        fields["_id"] = id;
        fields["eventType"] = eventType;
        fields["created_at"] = At.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
        fields["enteredBy"] = "an-app";
        (await AuthenticatedClient.PostAsJsonAsync("/api/v1/treatments", fields)).EnsureSuccessStatusCode();
    }

    private async Task<JsonElement> MarkerAsync(string list, string treatmentId, bool isOffset = false)
    {
        var chart = await AuthenticatedClient.GetFromJsonAsync<JsonElement>(
            $"/api/v4/chartdata/dashboard?startTime={At.AddHours(-3).ToMills()}&endTime={At.AddHours(3).ToMills()}");
        return chart.GetProperty(list).EnumerateArray().Single(marker =>
            marker.GetProperty("treatmentId").GetString() == treatmentId
            && (!marker.TryGetProperty("isOffset", out var offset) || offset.GetBoolean() == isOffset));
    }

    private async Task<string> OpenedLegacyIdAsync(string route, JsonElement marker)
    {
        var response = await AuthenticatedClient.GetAsync($"{route}/{marker.GetProperty("recordId").GetString()}");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("legacyId").GetString()!;
    }

    [Fact]
    public async Task Every_marker_of_an_uploaded_record_opens_it()
    {
        string meal = MongoObjectId.NewObjectId(), site = MongoObjectId.NewObjectId(), check = MongoObjectId.NewObjectId();
        await UploadAsync(meal, "Meal Bolus", new() { ["insulin"] = 4, ["carbs"] = 40 });
        await UploadAsync(site, "Site Change", []);
        await UploadAsync(check, "BG Check", new() { ["glucose"] = 110, ["glucoseType"] = "Finger", ["units"] = "mg/dl" });
        var carbs = await MarkerAsync("carbMarkers", meal);
        (await AuthenticatedClient.PostAsJsonAsync(
            $"/api/v4/nutrition/carbs/{carbs.GetProperty("recordId").GetString()}/foods",
            new { carbs = 10, note = "dessert", timeOffsetMinutes = 30 })).EnsureSuccessStatusCode();

        (await OpenedLegacyIdAsync("/api/v4/insulin/boluses", await MarkerAsync("bolusMarkers", meal))).Should().Be(meal);
        (await OpenedLegacyIdAsync("/api/v4/nutrition/carbs", carbs)).Should().Be(meal);
        (await OpenedLegacyIdAsync("/api/v4/nutrition/carbs", await MarkerAsync("carbMarkers", meal, isOffset: true))).Should().Be(meal);
        (await OpenedLegacyIdAsync("/api/v4/observations/device-events", await MarkerAsync("deviceEventMarkers", site))).Should().Be(site);
        (await OpenedLegacyIdAsync("/api/v4/observations/bg-checks", await MarkerAsync("bgCheckMarkers", check))).Should().Be(check);
    }
}
