using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using Nocturne.API.Tests.Integration.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// The fields Trio uploads for caregiver apps, which LoopFollow reads back from
/// <c>/api/v1/profiles.json</c> and <c>/api/v1/devicestatus.json</c> to send remote commands, edit
/// profiles and show the IOB forecast, are served as uploaded.
/// </summary>
[Collection(ApiIntegrationShards.Two)]
[Trait("Category", "Integration")]
public class TrioFollowerFieldsIntegrationTests : ApiIntegrationTestBase
{
    public TrioFollowerFieldsIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
        : base(fixture, output) { }

    private static readonly string Now =
        DateTimeOffset.UtcNow.AddMinutes(-5).ToString("yyyy-MM-ddTHH:mm:ss.fffZ");

    private const string FollowerFields = """
        "bundleIdentifier": "org.example.Trio",
        "deviceToken": "0a1b2c3d4e5f60718293a4b5c6d7e8f90a1b2c3d4e5f60718293a4b5c6d7e8f9",
        "isAPNSProduction": true,
        "teamID": "ABCDE12345",
        "expirationDate": "2027-03-01T10:00:00Z",
        "overridePresets": [{ "name": "Exercise", "duration": 60, "percentage": 80, "target": 140 }],
        "remoteCommands": ["profileSwitch", "profileSave"],
        "profileEditLimits": {
          "units": "mg/dL", "maxBasal": 3, "basalRates": [0.05, 0.1], "basalMinimum": 0.05,
          "carbRatio": { "min": 1, "max": 99, "step": 0.1 },
          "sensitivity": { "min": 9, "max": 540, "step": 1 },
          "target": { "min": 72, "max": 180, "step": 1 },
          "maxSegments": 48, "segmentSeconds": 1800
        },
        "scheduledSwitches": [{ "id": "A1", "profileName": "Weekend", "weekday": 7, "time": 28800, "paused": false }],
        "scheduledSwitchesFingerprint": "f1ngerpr1nt",
        "profileFingerprints": { "default": "a1b2c3d4e5f60718", "Weekend": "0f1e2d3c4b5a6978" }
        """;

    private static string Store(string name) => $$"""
        "{{name}}": {
          "dia": 5, "carbs_hr": 17, "delay": 0, "timezone": "Europe/Berlin", "units": "mg/dl",
          "basal": [{ "time": "00:00", "value": 0.9, "timeAsSeconds": 0 }],
          "carbratio": [{ "time": "00:00", "value": 8.3, "timeAsSeconds": 0 }],
          "sens": [{ "time": "00:00", "value": 35, "timeAsSeconds": 0 }],
          "target_low": [{ "time": "00:00", "value": 100, "timeAsSeconds": 0 }],
          "target_high": [{ "time": "00:00", "value": 100, "timeAsSeconds": 0 }]
        }
        """;

    private static string TrioProfile(string id) => $$"""
        {
          "_id": "{{id}}",
          "defaultProfile": "default",
          "startDate": "{{Now}}",
          "units": "mg/dl",
          "enteredBy": "Trio",
          "store": { {{Store("default")}}, {{Store("Weekend")}} },
          {{FollowerFields}}
        }
        """;

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

    [Theory]
    [InlineData("/api/v1/profile.json")]
    [InlineData("/api/v1/profiles.json")]
    public async Task ProfileReads_KeepZeroDelayAndZeroBasalRate(string path)
    {
        var client = CreateAuthenticatedClient();
        var profile = JsonNode.Parse(TrioProfile("5f8d0c1e8a7b4c3d9e5f7103"))!;
        profile["store"]!["default"]!["basal"]![0]!["value"] = 0;
        (await client.PostAsync("/api/v1/profile.json", Json(profile.ToJsonString())))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        var profiles = JsonNode.Parse(await client.GetStringAsync($"{path}?count=1"))!;
        var store = profiles[0]!["store"]!["default"]!;
        (store["delay"]?.GetValue<int>()).Should().Be(0);
        (store["basal"]![0]!["value"]?.GetValue<double>()).Should().Be(0);
    }

    [Fact]
    public async Task ProfilesJson_ServesTheFieldsTrioUploadsForFollowers()
    {
        var client = CreateAuthenticatedClient();
        (await client.PostAsync("/api/v1/profile", Json(TrioProfile("5f8d0c1e8a7b4c3d9e5f7101"))))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        var response = await client.GetAsync("/api/v1/profiles.json?count=1");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var served = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsArray()[0]!.AsObject();

        var uploaded = JsonNode.Parse($"{{{FollowerFields}}}")!.AsObject();
        foreach (var (key, value) in uploaded)
        {
            served.ContainsKey(key).Should().BeTrue($"{key} was uploaded");
            JsonNode.DeepEquals(served[key], value).Should().BeTrue(
                $"{key} is served as uploaded, not as {served[key]?.ToJsonString()}");
        }
    }

    [Fact]
    public async Task ProfilesJson_WithoutTheFields_ServesNoneOfThem()
    {
        var client = CreateAuthenticatedClient();
        var plain = $$"""
            {
              "_id": "5f8d0c1e8a7b4c3d9e5f7102", "defaultProfile": "default", "startDate": "{{Now}}",
              "units": "mg/dl", "enteredBy": "Nightscout", "store": { {{Store("default")}} }
            }
            """;
        (await client.PostAsync("/api/v1/profile", Json(plain))).StatusCode.Should().Be(HttpStatusCode.OK);

        var response = await client.GetAsync("/api/v1/profiles.json?count=1");
        var served = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsArray()[0]!.AsObject();

        foreach (var key in JsonNode.Parse($"{{{FollowerFields}}}")!.AsObject().Select(kvp => kvp.Key))
            served.ContainsKey(key).Should().BeFalse($"{key} was not uploaded");
    }

    [Fact]
    public async Task DeviceStatusJson_ServesTheFieldsTrioUploadsForFollowers()
    {
        var client = CreateAuthenticatedClient();
        var status = $$"""
            {
              "device": "Trio",
              "created_at": "{{Now}}",
              "openaps": {
                "iob": { "iob": 1.25, "basaliob": 0.4, "bolusiob": 0.85, "activity": 0.012, "time": "{{Now}}" },
                "version": "1.0.2",
                "recommendedBolus": 0.5,
                "dosingMode": "open",
                "iobForecast": { "iob": [1.25, 1.2, 1.15], "activity": [0.012, 0.0118, 0.0115] }
              },
              "pump": { "clock": "{{Now}}", "reservoir": 120.5, "bolusIncrement": 0.05 },
              "uploader": { "battery": 64, "isCharging": true },
              "watchBattery": { "battery": 81, "isCharging": false }
            }
            """;
        (await client.PostAsync("/api/v1/devicestatus", Json(status))).StatusCode.Should().Be(HttpStatusCode.OK);

        var response = await client.GetAsync("/api/v1/devicestatus.json?count=1");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var served = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsArray()[0]!.AsObject();

        var openaps = served["openaps"]!.AsObject();
        openaps["dosingMode"]!.GetValue<string>().Should().Be("open");
        openaps["recommendedBolus"]!.GetValue<double>().Should().Be(0.5);
        openaps["iobForecast"]!.ToJsonString().Should().Be("""{"iob":[1.25,1.2,1.15],"activity":[0.012,0.0118,0.0115]}""");
        openaps["iob"]!["activity"]!.GetValue<double>().Should().Be(0.012);
        openaps["iob"]!["time"]!.GetValue<string>().Should().NotBeNullOrEmpty();
        served["uploader"]!["isCharging"]!.GetValue<bool>().Should().BeTrue();
        served["watchBattery"]!.ToJsonString().Should().Be("""{"battery":81,"isCharging":false}""");
    }
}
