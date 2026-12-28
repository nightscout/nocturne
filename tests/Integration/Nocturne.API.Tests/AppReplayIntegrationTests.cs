using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Nocturne.API.Tests.Integration.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>Requests an app sends in this order, with its own bodies, and what it reads back.</summary>
[Collection(ApiIntegrationShards.Two)]
[Trait("Category", "Integration")]
public class AppReplayIntegrationTests : ApiIntegrationTestBase
{
    /// <summary>What AAPS sends for a target or an exercise that runs until it is ended.</summary>
    private const long NoEndMinutes = 153722867280912;

    private const long NoEndMilliseconds = 9007199254740991;

    public AppReplayIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
        : base(fixture, output) { }

    [Theory]
    [InlineData("Temporary Target")]
    [InlineData("Temporary Override")]
    [InlineData("Exercise")]
    public async Task AapsStartsWithoutAnEndAndEndsItLater(string eventType)
    {
        var client = CreateAuthenticatedClient();
        var date = DateTimeOffset.UtcNow.AddMinutes(-30).ToUnixTimeMilliseconds();
        JsonObject Body(long minutes, long milliseconds) => new()
        {
            ["eventType"] = eventType, ["date"] = date, ["utcOffset"] = 60, ["app"] = "AAPS", ["isValid"] = true,
            ["duration"] = minutes, ["durationInMilliseconds"] = milliseconds,
            ["targetBottom"] = 140, ["targetTop"] = 140, ["units"] = "mg/dl", ["reason"] = "Activity",
        };

        var post = await client.PostAsJsonAsync("/api/v3/treatments", Body(NoEndMinutes, NoEndMilliseconds));
        post.StatusCode.Should().Be(HttpStatusCode.Created, await post.Content.ReadAsStringAsync());
        var identifier = (await post.Content.ReadFromJsonAsync<JsonObject>())!["identifier"]!.GetValue<string>();

        (await DurationAsync(client, identifier)).Should().Be(NoEndMinutes);
        (await GetAsync(client, $"/api/v3/treatments/{identifier}"))["result"]!["durationInMilliseconds"]!
            .GetValue<long>().Should().Be(NoEndMilliseconds);

        var put = await client.PutAsJsonAsync($"/api/v3/treatments/{identifier}", Body(20, 1_200_000));
        put.StatusCode.Should().Be(HttpStatusCode.OK, await put.Content.ReadAsStringAsync());

        (await DurationAsync(client, identifier)).Should().Be(20);
        (await GetAsync(client, "/api/v3/treatments"))["result"]!.AsArray().Should().ContainSingle();
    }

    [Fact]
    public async Task AapsReadsItsCalibrationBack()
    {
        var client = CreateAuthenticatedClient();
        var post = await client.PostAsJsonAsync("/api/v3/entries", new JsonObject
        {
            ["type"] = "mbg", ["mbg"] = 118, ["sensorMgdlAtPairing"] = 111.4, ["isCalibration"] = true,
            ["date"] = DateTimeOffset.UtcNow.AddMinutes(-10).ToUnixTimeMilliseconds(),
            ["utcOffset"] = 60, ["app"] = "AAPS", ["units"] = "mg/dl",
        });
        post.StatusCode.Should().Be(HttpStatusCode.Created, await post.Content.ReadAsStringAsync());
        var identifier = (await post.Content.ReadFromJsonAsync<JsonObject>())!["identifier"]!.GetValue<string>();
        await SettleHistoryAsync();

        JsonNode?[] reads =
        [
            (await GetAsync(client, $"/api/v3/entries/{identifier}"))["result"],
            (await GetAsync(client, "/api/v3/entries/history/0"))["result"]!.AsArray().Should().ContainSingle().Subject,
            (await GetAsync(client, "/api/v1/entries?find[type]=mbg")).AsArray().Should().ContainSingle().Subject,
        ];

        foreach (var read in reads)
        {
            read!["isCalibration"]!.GetValue<bool>().Should().BeTrue();
            read["sensorMgdlAtPairing"]!.GetValue<double>().Should().Be(111.4);
        }
    }

    [Fact]
    public async Task ACalibrationSentAgainWithoutItsFieldsKeepsThem()
    {
        var client = CreateAuthenticatedClient();
        var reading = new JsonObject
        {
            ["type"] = "mbg", ["mbg"] = 118, ["device"] = "meter",
            ["date"] = DateTimeOffset.UtcNow.AddMinutes(-10).ToUnixTimeMilliseconds(),
        };
        var calibration = reading.DeepClone().AsObject();
        calibration["isCalibration"] = true;
        calibration["sensorMgdlAtPairing"] = 111.4;

        foreach (var body in new[] { calibration, reading })
            (await client.PostAsJsonAsync("/api/v1/entries", new[] { body })).StatusCode.Should().Be(HttpStatusCode.OK);

        var read = (await GetAsync(client, "/api/v1/entries?find[type]=mbg")).AsArray().Should().ContainSingle().Subject!;
        read["isCalibration"]!.GetValue<bool>().Should().BeTrue();
        read["sensorMgdlAtPairing"]!.GetValue<double>().Should().Be(111.4);

        reading["isCalibration"] = false;
        (await client.PostAsJsonAsync("/api/v1/entries", new[] { reading })).StatusCode.Should().Be(HttpStatusCode.OK);
        read = (await GetAsync(client, "/api/v1/entries?find[type]=mbg")).AsArray().Should().ContainSingle().Subject!;
        read["isCalibration"]!.GetValue<bool>().Should().BeFalse();
    }

    [Fact]
    public async Task ACalRetypedToAMeterReadingIsNoCalibration()
    {
        var client = CreateAuthenticatedClient();
        var post = await client.PostAsJsonAsync("/api/v3/entries", new JsonObject
        {
            ["type"] = "cal", ["slope"] = 800, ["intercept"] = 30000, ["scale"] = 1, ["app"] = "test",
            ["date"] = DateTimeOffset.UtcNow.AddMinutes(-10).ToUnixTimeMilliseconds(),
        });
        post.StatusCode.Should().Be(HttpStatusCode.Created, await post.Content.ReadAsStringAsync());
        var identifier = (await post.Content.ReadFromJsonAsync<JsonObject>())!["identifier"]!.GetValue<string>();

        var patch = await client.PatchAsJsonAsync($"/api/v3/entries/{identifier}", new { type = "mbg", mbg = 120 });
        patch.StatusCode.Should().Be(HttpStatusCode.OK, await patch.Content.ReadAsStringAsync());

        var read = (await GetAsync(client, "/api/v1/entries?find[type]=mbg")).AsArray().Should().ContainSingle().Subject!;
        read["isCalibration"].Should().BeNull();
    }

    [Fact]
    public async Task XDrip4IosDeletesTheReadingsItThinsOutByTheirDates()
    {
        var client = CreateAuthenticatedClient();
        var start = DateTimeOffset.UtcNow.AddMinutes(-30).ToUnixTimeMilliseconds();
        var dates = Enumerable.Range(0, 10).Select(i => start + i * 60_000L).ToArray();
        var post = await client.PostAsJsonAsync("/api/v1/entries", dates.Select(date => new JsonObject
        {
            ["type"] = "sgv", ["sgv"] = 120, ["date"] = date, ["device"] = "xDrip4iOS",
            ["dateString"] = DateTimeOffset.FromUnixTimeMilliseconds(date).ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
        }));
        post.StatusCode.Should().Be(HttpStatusCode.OK, await post.Content.ReadAsStringAsync());

        var thinned = dates[1..5];
        var find = string.Join("&", thinned.Select(date => $"find[date][$in][]={date}"));
        var delete = await client.DeleteAsync($"/api/v1/entries.json?find[type]=sgv&{find}");

        delete.StatusCode.Should().Be(HttpStatusCode.OK);
        (await delete.Content.ReadFromJsonAsync<JsonObject>())!["deletedCount"]!.GetValue<int>().Should().Be(4);
        (await GetAsync(client, "/api/v1/entries.json?count=50")).AsArray()
            .Select(entry => entry!["date"]!.GetValue<long>())
            .Should().BeEquivalentTo(dates.Except(thinned));
    }

    [Fact]
    public async Task NightguardSignsInWithTheWholeTokenOfItsLinkAndReadsV3()
    {
        var created = await CreateAuthenticatedClient().PostAsJsonAsync(
            "/api/v2/authorization/subjects", new { name = "nightguard", roles = new[] { "readable" } });
        created.IsSuccessStatusCode.Should().BeTrue(await created.Content.ReadAsStringAsync());
        var token = (await created.Content.ReadFromJsonAsync<JsonNode>())!["accessToken"]!.GetValue<string>();

        var signIn = await GetAsync(ApiClient, $"/api/v2/authorization/request/token={token}");

        using var read = new HttpRequestMessage(HttpMethod.Get, "/api/v3/entries");
        read.Headers.Authorization = new("Bearer", signIn["token"]!.GetValue<string>());
        (await ApiClient.SendAsync(read)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private static async Task<double> DurationAsync(HttpClient client, string identifier) =>
        (await GetAsync(client, $"/api/v3/treatments/{identifier}"))["result"]!["duration"]!.GetValue<double>();

    private static async Task<JsonNode> GetAsync(HttpClient client, string path)
    {
        var response = await client.GetAsync(path);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return JsonNode.Parse(body)!;
    }
}
