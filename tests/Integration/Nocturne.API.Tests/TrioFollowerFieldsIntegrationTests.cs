using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Xunit;
using Xunit.Abstractions;
using static Nocturne.API.Tests.Integration.Infrastructure.TrioProfileFixture;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// The fields Trio uploads for caregiver apps, which LoopFollow reads back from
/// <c>/api/v1/profiles.json</c> and <c>/api/v1/devicestatus.json</c> to send remote commands, edit
/// profiles and show the IOB forecast, are served as uploaded.
/// </summary>
[Collection(ApiIntegrationShards.Two)]
[Trait("Category", "Integration")]
[Trait("Compatibility", "TrioRemoteControl")]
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
        "scheduledSwitches": [{ "id": "A1", "profile": "Weekend", "weekday": 7, "time": 28800, "paused": false }],
        "scheduledSwitchesFingerprint": "f1ngerpr1nt",
        "profileFingerprints": { "default": "a1b2c3d4e5f60718", "Weekend": "0f1e2d3c4b5a6978" }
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

    private static async Task<JsonObject> SingleAsync(HttpClient client, string path)
    {
        var rows = await client.GetFromJsonAsync<JsonArray>(path);
        rows.Should().ContainSingle();
        return rows![0]!.AsObject();
    }

    private static void AssertRegistration(JsonObject profile, JsonObject expected)
    {
        foreach (var field in new[] { "deviceToken", "isAPNSProduction", "overridePresets" })
            JsonNode.DeepEquals(profile[field], expected[field]).Should().BeTrue($"{field} must belong to the selected profile");
    }

    [Fact]
    public async Task LoopFollow_SeesOnlyItsOwnLatestRegistration_WhenTrioRenewsOrClearsIt()
    {
        var now = DateTimeOffset.UtcNow;
        var query = $"/api/v1/profiles.json?count=1&find[startDate][$lte]={IsoTimestamp.Format(now.AddMinutes(1))}";
        var token = await LoopFollowRequests.TokenAsync(Fixture);
        var read = $"{query}&token={token}";
        using var trio = await CreateScopedApiClientAsync(Scope.TherapyReadWrite);
        const string upload = "/api/v1/profile.json";
        var expired = Registration(now.AddHours(-2), 'a', true, "Walk", -1);
        (await trio.PostAsJsonAsync(upload, expired)).EnsureSuccessStatusCode();
        AssertRegistration(await SingleAsync(ApiClient, read), expired);

        var slug = $"remote-{Guid.NewGuid():N}"[..20];
        var tenant = await AuthTestHelpers.SeedTenantAsync(Fixture, slug, "Other tenant");
        await using var conn = await OpenPostgresAsync();
        var (owner, session) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(conn, tenant, "Other owner");
        var otherToken = await LoopFollowRequests.TokenAsync(Fixture, owner, slug);
        var domain = AuthTestHelpers.GetBaseDomain(ApiClient);
        using var otherTrio = AuthTestHelpers.CreateTenantBearerClient(Fixture, slug, domain, session);
        using var otherFollower = AuthTestHelpers.CreateTenantClient(Fixture, slug, domain);
        var other = Registration(now.AddHours(-1), 'b', true, "Cycling", 45);
        (await otherTrio.PostAsJsonAsync(upload, other)).EnsureSuccessStatusCode();
        var otherRead = $"{query}&token={otherToken}";
        AssertRegistration(await SingleAsync(otherFollower, otherRead), other);
        (await otherFollower.GetAsync(read)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await ApiClient.GetAsync(otherRead)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        var renewed = Registration(now.AddHours(-1), 'c', false, "Run", 90);
        (await ApiClient.PostAsJsonAsync($"{upload}?token={token}", renewed)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await trio.PostAsJsonAsync(upload, renewed)).EnsureSuccessStatusCode();
        AssertRegistration(await SingleAsync(ApiClient, read), renewed);

        var cleared = Registration(now.AddMinutes(-5), 'c', false, "Run", 90);
        cleared["deviceToken"] = "";
        cleared["overridePresets"] = new JsonArray();
        (await trio.PostAsJsonAsync(upload, cleared)).EnsureSuccessStatusCode();
        var latest = await SingleAsync(ApiClient, read);
        string.IsNullOrEmpty(latest["deviceToken"]?.GetValue<string>()).Should().BeTrue();
        (latest["overridePresets"]?.AsArray().Count ?? 0).Should().Be(0);
        AssertRegistration(await SingleAsync(otherFollower, otherRead), other);
    }

    [Fact]
    public async Task LoopFollow_StatusFilterSkipsStaleDataAndNewerNonLoopUploads()
    {
        var token = await LoopFollowRequests.TokenAsync(Fixture);
        using var trio = await CreateScopedApiClientAsync(Scope.DevicesReadWrite);
        const string path = "/api/v1/devicestatus.json";
        var now = DateTimeOffset.UtcNow;
        var filtered = $"{path}?token={token}&count=1&find[created_at][$gte]={IsoTimestamp.Format(now.AddDays(-1))}"
            + "&find[$or][0][loop][$exists]=true&find[$or][1][openaps][$exists]=true";
        object Status(string at, double recommendation) => new
        {
            device = "Trio", created_at = at,
            openaps = new
            {
                iob = new { iob = 1.25, time = at },
                suggested = new { deliverAt = at, COB = 12, predBGs = new { IOB = new[] { 110, 112 } } },
                recommendedBolus = recommendation,
            },
            pump = new { clock = at, reservoir = 120.5, bolusIncrement = 0.05 },
        };
        // Keep the uppercase COB and IOB keys emitted by Trio.
        var old = Status(IsoTimestamp.Format(now.AddHours(-25)), 0.5);
        (await trio.PostAsJsonAsync(path, old, JsonSerializerOptions.Default)).EnsureSuccessStatusCode();
        var newer = new { device = "Other", created_at = IsoTimestamp.Format(now.AddMinutes(-1)), uploader = new { battery = 60 } };
        (await trio.PostAsJsonAsync(path, newer)).EnsureSuccessStatusCode();
        (await ApiClient.GetFromJsonAsync<JsonArray>(filtered)).Should().BeEmpty();

        var at = IsoTimestamp.Format(now.AddMinutes(-5));
        var recent = Status(at, 0);
        (await trio.PostAsJsonAsync(path, recent, JsonSerializerOptions.Default)).EnsureSuccessStatusCode();
        var served = await SingleAsync(ApiClient, filtered);
        var openaps = served["openaps"]!;
        openaps["suggested"]!["deliverAt"]!.GetValue<string>().Should().Be(at);
        openaps["recommendedBolus"]!.GetValue<double>().Should().Be(0);
        openaps["iob"]!["iob"]!.GetValue<double>().Should().Be(1.25);
        openaps["suggested"]!["COB"]!.GetValue<double>().Should().Be(12);
        openaps["suggested"]!["predBGs"]!["IOB"]![1]!.GetValue<int>().Should().Be(112);
        served["pump"]!["bolusIncrement"]!.GetValue<double>().Should().Be(0.05);
    }
}
