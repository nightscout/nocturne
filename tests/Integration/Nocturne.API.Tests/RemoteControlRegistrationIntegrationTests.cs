using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// An uploader on V4 registers what a caregiver app needs to send it remote commands, and the legacy profile
/// reads LoopFollow and Loop Caregiver poll serve it on the newest profile document as Trio uploads it to
/// Nightscout.
/// </summary>
[Collection(ApiIntegrationShards.Two)]
[Trait("Category", "Integration")]
public class RemoteControlRegistrationIntegrationTests : ApiIntegrationTestBase
{
    public RemoteControlRegistrationIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
        : base(fixture, output) { }

    private const string Route = "/api/v4/profile/remote-control/trio";

    /// <summary>Trio's output: optional fields left out, <c>paused</c> only when true, the token empty until APNs gives one.</summary>
    private const string TrioFields = """
        {
          "bundleIdentifier": "org.example.Trio",
          "deviceToken": "0a1b2c3d4e5f60718293a4b5c6d7e8f90a1b2c3d4e5f60718293a4b5c6d7e8f9",
          "expirationDate": "2027-03-01T10:00:00.000Z",
          "isAPNSProduction": true,
          "overridePresets": [
            { "duration": 60, "name": "Exercise", "percentage": 80, "target": 140 },
            { "name": "Sick", "percentage": 120 }
          ],
          "profileEditLimits": {
            "units": "mg/dL", "maxBasal": 3, "basalRates": [0.05, 0.1], "basalMinimum": 0.05,
            "carbRatio": { "min": 1, "max": 99, "step": 0.1 },
            "sensitivity": { "min": 9, "max": 540, "step": 1 },
            "target": { "min": 72, "max": 180, "step": 1 },
            "maxSegments": 48, "segmentSeconds": 1800
          },
          "remoteCommands": ["bolus", "tempTarget", "override", "meal", "profileSwitch"],
          "scheduledSwitches": [
            { "id": "A1", "profile": "Weekend", "weekday": 7, "time": 28800, "paused": true },
            { "id": "A2", "profile": "Default", "weekday": 2, "time": 0 }
          ],
          "scheduledSwitchesFingerprint": "f1ngerpr1nt",
          "teamID": "ABCDE12345"
        }
        """;

    private static string Registration(string? deviceToken = null)
    {
        var body = JsonNode.Parse(TrioFields)!.AsObject();
        if (deviceToken is not null)
            body["deviceToken"] = deviceToken;
        body["extraFields"] = new JsonObject { ["watchDeviceToken"] = "fake-watch-token" };
        return body.ToJsonString();
    }

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

    private static async Task<JsonObject> PutAsync(HttpClient client, string body, HttpStatusCode expected)
    {
        var response = await client.PutAsync(Route, Json(body));
        response.StatusCode.Should().Be(expected, await response.Content.ReadAsStringAsync());
        return JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
    }

    private static async Task CreateSettingsAsync(HttpClient client, string profileName, DateTimeOffset timestamp)
    {
        var response = await client.PostAsJsonAsync(
            "/api/v4/profile/settings",
            new { timestamp = timestamp.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"), profileName, dia = 4 });
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
    }

    private static async Task<JsonObject> NewestDocumentAsync(HttpClient client) =>
        JsonNode.Parse(await client.GetStringAsync("/api/v1/profiles.json?count=1"))!.AsArray()[0]!.AsObject();

    private static void ShouldServeTrioFields(JsonObject served, string because)
    {
        foreach (var (key, value) in JsonNode.Parse(TrioFields)!.AsObject())
        {
            served.ContainsKey(key).Should().BeTrue($"{key} was registered ({because})");
            JsonNode.DeepEquals(served[key], value).Should().BeTrue(
                $"{key} is served as registered, not as {served[key]?.ToJsonString()} ({because})");
        }

        served["watchDeviceToken"]!.GetValue<string>().Should().Be("fake-watch-token", because);
    }

    [Fact]
    public async Task ARegistration_IsServedOnEveryLegacyProfileRead_AsTrioUploadsIt()
    {
        var client = CreateAuthenticatedClient();
        await PutAsync(client, Registration(), HttpStatusCode.Created);
        await CreateSettingsAsync(client, "Default", DateTimeOffset.UtcNow.AddMinutes(-5));

        ShouldServeTrioFields(await NewestDocumentAsync(client), "profiles.json");
        ShouldServeTrioFields(
            JsonNode.Parse(await client.GetStringAsync("/api/v1/profile/current"))!.AsObject(), "profile/current");
        ShouldServeTrioFields(
            JsonNode.Parse(await client.GetStringAsync("/api/v3/profile?limit=1"))!["result"]![0]!.AsObject(), "v3 search");
    }

    [Fact]
    public async Task ARegistration_IsReplacedWhole_AndReadBackThroughV4()
    {
        var client = CreateAuthenticatedClient();
        await PutAsync(client, Registration(), HttpStatusCode.Created);

        var replacement = """{ "deviceToken": "fake-token-2", "bundleIdentifier": "org.example.Trio", "isAPNSProduction": false }""";
        var replaced = await PutAsync(client, replacement, HttpStatusCode.OK);

        replaced["dataSource"]!.GetValue<string>().Should().Be("trio");
        replaced.ContainsKey("scheduledSwitches").Should().BeFalse("a write replaces the whole registration");

        var one = JsonNode.Parse(await client.GetStringAsync(Route))!.AsObject();
        one["deviceToken"]!.GetValue<string>().Should().Be("fake-token-2");
        var all = JsonNode.Parse(await client.GetStringAsync("/api/v4/profile/remote-control"))!.AsArray();
        all.Select(r => r!["dataSource"]!.GetValue<string>()).Should().Equal("trio");

        await CreateSettingsAsync(client, "Default", DateTimeOffset.UtcNow.AddMinutes(-5));
        var served = await NewestDocumentAsync(client);
        served["deviceToken"]!.GetValue<string>().Should().Be("fake-token-2");
        served["isAPNSProduction"]!.GetValue<bool>().Should().BeFalse();
        served.ContainsKey("scheduledSwitches").Should().BeFalse();
        served.ContainsKey("watchDeviceToken").Should().BeFalse();
    }

    [Fact]
    public async Task ARegistration_SurvivesANewerProfileVersionAndADefaultSwitch()
    {
        var client = CreateAuthenticatedClient();
        await CreateSettingsAsync(client, "Default", DateTimeOffset.UtcNow.AddHours(-2));
        await PutAsync(client, Registration(), HttpStatusCode.Created);
        await CreateSettingsAsync(client, "Weekend", DateTimeOffset.UtcNow.AddHours(-1));

        ShouldServeTrioFields(await NewestDocumentAsync(client), "after a newer profile version");

        (await client.PostAsync("/api/v4/profile/set-default/Default", null)).StatusCode
            .Should().Be(HttpStatusCode.NoContent);

        ShouldServeTrioFields(await NewestDocumentAsync(client), "after a default switch");
        ShouldServeTrioFields(
            JsonNode.Parse(await client.GetStringAsync("/api/v1/profile/current"))!.AsObject(), "current after a default switch");
    }

    /// <summary>A Trio upload of a profile document carrying the fields with <paramref name="deviceToken"/>, its stores named <paramref name="stores"/>.</summary>
    private static Task LegacyUploadAsync(HttpClient client, string deviceToken, params string[] stores) =>
        PostAsync(client, LegacyUpload(deviceToken, stores));

    private static async Task PostAsync(HttpClient client, JsonObject upload) =>
        (await client.PostAsync("/api/v1/profile", Json(upload.ToJsonString()))).StatusCode.Should().Be(HttpStatusCode.OK);

    private static JsonObject LegacyUpload(string deviceToken, params string[] stores)
    {
        var upload = JsonNode.Parse(Registration(deviceToken))!.AsObject();
        upload.Remove("extraFields");
        upload["_id"] = "5f8d0c1e8a7b4c3d9e5f7201";
        upload["defaultProfile"] = "Default";
        upload["startDate"] = DateTimeOffset.UtcNow.AddMinutes(-1).ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
        upload["units"] = "mg/dl";
        var store = new JsonObject();
        foreach (var name in stores.Length == 0 ? new[] { "Default" } : stores)
        {
            store[name] = new JsonObject
            {
                ["dia"] = 5, ["carbs_hr"] = 17, ["delay"] = 0, ["timezone"] = "Europe/Berlin", ["units"] = "mg/dl",
                ["basal"] = new JsonArray(new JsonObject { ["time"] = "00:00", ["value"] = 0.9, ["timeAsSeconds"] = 0 }),
            };
        }

        upload["store"] = store;
        return upload;
    }

    private static async Task<string?> ServedTokenAsync(HttpClient client) =>
        JsonNode.Parse(await client.GetStringAsync("/api/v1/profile/current"))!["deviceToken"]?.GetValue<string>();

    [Fact]
    public async Task WhicheverWasWrittenLast_ALegacyUploadOrTheRegistration_IsServed()
    {
        var client = CreateAuthenticatedClient();
        await PutAsync(client, Registration(), HttpStatusCode.Created);

        await LegacyUploadAsync(client, "fake-token-v1");

        (await NewestDocumentAsync(client))["deviceToken"]!.GetValue<string>()
            .Should().Be("fake-token-v1", "the upload is newer than the registration");

        await PutAsync(client, Registration(deviceToken: "fake-token-v4"), HttpStatusCode.OK);

        var served = await NewestDocumentAsync(client);
        served["deviceToken"]!.GetValue<string>().Should().Be("fake-token-v4", "the registration is newer than the upload");
        served["watchDeviceToken"]!.GetValue<string>().Should().Be("fake-watch-token");
    }

    [Fact]
    public async Task ADelete_StopsServingTheRegistration()
    {
        var client = CreateAuthenticatedClient();
        await PutAsync(client, Registration(), HttpStatusCode.Created);
        await CreateSettingsAsync(client, "Default", DateTimeOffset.UtcNow.AddMinutes(-5));

        (await client.DeleteAsync(Route)).StatusCode.Should().Be(HttpStatusCode.NoContent);

        var served = await NewestDocumentAsync(client);
        foreach (var key in JsonNode.Parse(TrioFields)!.AsObject().Select(f => f.Key))
            served.ContainsKey(key).Should().BeFalse($"{key} was deleted with the registration");
        (await client.GetAsync(Route)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.DeleteAsync(Route)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task ARegistrationThatBreaksTheSwitchRules_IsRefused()
    {
        var client = CreateAuthenticatedClient();
        var body = JsonNode.Parse(Registration())!.AsObject();
        body["scheduledSwitches"]![0]!["time"] = 28830;

        (await client.PutAsync(Route, Json(body.ToJsonString()))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await client.GetAsync(Route)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task CurrentProfileLastModified_MovesWhenOnlyTheRegistrationChanges()
    {
        var client = CreateAuthenticatedClient();
        await CreateSettingsAsync(client, "Default", DateTimeOffset.UtcNow.AddHours(-1));
        await PastTheSecondAsync();

        var before = await client.GetAsync("/api/v1/profile/current");
        var firstModified = before.Content.Headers.LastModified!.Value;

        var registered = await PutAsync(client, Registration(), HttpStatusCode.Created);
        await PastTheSecondAsync();

        using var conditional = new HttpRequestMessage(HttpMethod.Get, "/api/v1/profile/current");
        conditional.Headers.IfModifiedSince = firstModified;
        var after = await client.SendAsync(conditional);

        after.StatusCode.Should().Be(HttpStatusCode.OK, "the registration changed what the document serves");
        var modifiedAt = DateTimeOffset.Parse(
            registered["modifiedAt"]!.GetValue<string>(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);
        after.Content.Headers.LastModified.Should().Be(DateTimeOffset.FromUnixTimeSeconds(modifiedAt.ToUnixTimeSeconds()));
        JsonNode.Parse(await after.Content.ReadAsStringAsync())!["deviceToken"]!.GetValue<string>()
            .Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task ARegistrationNewerThanAnUpload_SurvivesADefaultSwitchAndASettingsEditOfTheUploadedRows()
    {
        var client = CreateAuthenticatedClient();
        await LegacyUploadAsync(client, "fake-token-v1", "Default", "Weekend");
        await PutAsync(client, Registration(deviceToken: "fake-token-v4"), HttpStatusCode.Created);

        (await client.PostAsync("/api/v4/profile/set-default/Weekend", null)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await ServedTokenAsync(client)).Should().Be("fake-token-v4", "a default switch does not upload the fields again");

        var row = (await client.GetFromJsonAsync<JsonArray>("/api/v4/profile/settings/by-name/Default"))![0]!.AsObject();
        row["dia"] = 6;
        (await client.PutAsJsonAsync($"/api/v4/profile/settings/{row["id"]}", row)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await ServedTokenAsync(client)).Should().Be("fake-token-v4", "a settings edit does not upload the fields again");
    }

    [Fact]
    public async Task AReadSavedBackThroughV1_DoesNotOutliveTheRegistrationsDelete()
    {
        var client = CreateAuthenticatedClient();
        await PutAsync(client, Registration(), HttpStatusCode.Created);
        await CreateSettingsAsync(client, "Default", DateTimeOffset.UtcNow.AddMinutes(-5));

        var read = await client.GetStringAsync("/api/v1/profile/current");
        (await client.PutAsync("/api/v1/profile", Json(read))).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.DeleteAsync(Route)).StatusCode.Should().Be(HttpStatusCode.NoContent);

        var served = JsonNode.Parse(await client.GetStringAsync("/api/v1/profile/current"))!.AsObject();
        served.ContainsKey("deviceToken").Should().BeFalse("the saved-back fields were the registration's, which is deleted");
        served.ContainsKey("watchDeviceToken").Should().BeFalse();
        served.ContainsKey("isAPNSProduction").Should().BeFalse();
    }

    /// <summary>A profile document another server holds, carrying <paramref name="deviceToken"/>, last written at <paramref name="writtenAt"/>.</summary>
    private static Profile CopiedDocument(string deviceToken, DateTimeOffset writtenAt) => new()
    {
        Id = "5f8d0c1e8a7b4c3d9e5f7301",
        DefaultProfile = "Default",
        StartDate = writtenAt.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
        CreatedAt = writtenAt.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
        SrvModified = writtenAt.ToUnixTimeMilliseconds(),
        Units = "mg/dl",
        EnteredBy = "Trio",
        DeviceToken = deviceToken,
        BundleIdentifier = "org.example.Trio",
        Store = new Dictionary<string, ProfileData>
        {
            ["Default"] = new()
            {
                Dia = 5,
                CarbsHr = 20,
                Basal = [new() { Time = "00:00", Value = 0.9 }],
                CarbRatio = [new() { Time = "00:00", Value = 10 }],
                Sens = [new() { Time = "00:00", Value = 50 }],
                TargetLow = [new() { Time = "00:00", Value = 90 }],
                TargetHigh = [new() { Time = "00:00", Value = 110 }],
            },
        },
    };

    [Fact]
    public async Task AHistoryImport_OfAnOldToken_DoesNotOutrankTheRegistration()
    {
        var client = CreateAuthenticatedClient();
        await PutAsync(client, Registration(deviceToken: "fake-token-v4"), HttpStatusCode.Created);

        // The imported document is the newest one, dated after the registration, as an original start time may be.
        await WithTenantScopeAsync(async services => await services.GetRequiredService<IProfileDecomposer>()
            .DecomposeBatchAsync([CopiedDocument("fake-token-imported", DateTimeOffset.UtcNow.AddMinutes(1))], WriteOrigin.Backfill));

        (await ServedTokenAsync(client)).Should().Be("fake-token-v4", "an import is history, older than any registration");
    }

    [Theory]
    [InlineData(WriteOrigin.Live)]
    [InlineData(WriteOrigin.Backfill)]
    public async Task AConnectorsCopyOfAnUploadMadeBeforeTheRegistration_DoesNotOutrankIt(WriteOrigin origin)
    {
        var client = CreateAuthenticatedClient();
        await PutAsync(client, Registration(deviceToken: "fake-token-v4"), HttpStatusCode.Created);

        (await WithTenantScopeAsync(services => services.GetRequiredService<IMetadataPublisher>().PublishProfilesAsync(
            [CopiedDocument("fake-token-copied", DateTimeOffset.UtcNow.AddHours(-1))], "nightscout", origin)))
            .Should().BeTrue();

        (await ServedTokenAsync(client)).Should().Be(
            "fake-token-v4", "the copy was uploaded to the other server an hour before the registration");
    }

    [Fact]
    public async Task AConnectorsCopyOfAnUploadMadeAfterTheRegistration_IsServed()
    {
        var client = CreateAuthenticatedClient();
        await PutAsync(client, Registration(deviceToken: "fake-token-v4"), HttpStatusCode.Created);
        await Task.Delay(TimeSpan.FromMilliseconds(20));

        (await WithTenantScopeAsync(services => services.GetRequiredService<IMetadataPublisher>().PublishProfilesAsync(
            [CopiedDocument("fake-token-copied", DateTimeOffset.UtcNow)], "nightscout", WriteOrigin.Live)))
            .Should().BeTrue();

        (await ServedTokenAsync(client)).Should().Be("fake-token-copied", "the copy was uploaded after the registration");
    }

    [Fact]
    public async Task AReadSavedBackAfterANewerRegistration_DoesNotBringBackTheReplacedToken()
    {
        var client = CreateAuthenticatedClient();
        await CreateSettingsAsync(client, "Default", DateTimeOffset.UtcNow.AddMinutes(-5));
        await PutAsync(client, Registration(deviceToken: "fake-token-first-phone"), HttpStatusCode.Created);
        var read = await client.GetStringAsync("/api/v1/profile/current");

        await PutAsync(client, Registration(deviceToken: "fake-token-second-phone"), HttpStatusCode.OK);
        (await client.PutAsync("/api/v1/profile", Json(read))).StatusCode.Should().Be(HttpStatusCode.OK);

        (await ServedTokenAsync(client)).Should().Be(
            "fake-token-second-phone", "the save-back echoes a registration since replaced, not an upload");

        (await client.DeleteAsync(Route)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        var served = JsonNode.Parse(await client.GetStringAsync("/api/v1/profile/current"))!.AsObject();
        served.ContainsKey("deviceToken").Should().BeFalse("the replaced registration's fields were never kept");
        served.ContainsKey("watchDeviceToken").Should().BeFalse();
    }

    [Fact]
    public async Task ANewDocumentUploadedLikeARegistrationSinceReplaced_IsKeptAndServed()
    {
        var client = CreateAuthenticatedClient();
        var first = JsonNode.Parse(Registration(deviceToken: "fake-token-a"))!.AsObject();
        first.Remove("overridePresets");
        await PutAsync(client, first.ToJsonString(), HttpStatusCode.Created);
        await PutAsync(client, Registration(deviceToken: "fake-token-a"), HttpStatusCode.OK);

        var upload = LegacyUpload("fake-token-a");
        upload.Remove("overridePresets");
        await PostAsync(client, upload);

        var served = await NewestDocumentAsync(client);
        served["deviceToken"]!.GetValue<string>().Should().Be("fake-token-a");
        served.ContainsKey("overridePresets").Should().BeFalse(
            "Trio posts a new document with the fields it has now, which is an upload, not a read saved back");
    }

    [Fact]
    public async Task AReadSavedBackAfterTheLastRegistrationsDelete_DoesNotBringBackItsToken()
    {
        var client = CreateAuthenticatedClient();
        await PutAsync(client, Registration(), HttpStatusCode.Created);
        await CreateSettingsAsync(client, "Default", DateTimeOffset.UtcNow.AddMinutes(-5));
        var read = await client.GetStringAsync("/api/v1/profile/current");

        (await client.DeleteAsync(Route)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await client.PutAsync("/api/v1/profile", Json(read))).StatusCode.Should().Be(HttpStatusCode.OK);

        var served = JsonNode.Parse(await client.GetStringAsync("/api/v1/profile/current"))!.AsObject();
        served.ContainsKey("deviceToken").Should().BeFalse("the save-back echoes the deleted registration, not an upload");
        served.ContainsKey("watchDeviceToken").Should().BeFalse();
        served.ContainsKey("isAPNSProduction").Should().BeFalse();
    }

    /// <summary>The whole second <paramref name="registered"/>'s <c>modifiedAt</c> falls in, as <c>Last-Modified</c> names it.</summary>
    private static DateTimeOffset SecondOf(JsonObject registered) =>
        DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.Parse(
            registered["modifiedAt"]!.GetValue<string>(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal)
            .ToUnixTimeSeconds());

    /// <summary>Past the second of the last write, so a read sends a <c>Last-Modified</c>; the commit margin is zero here.</summary>
    private static Task PastTheSecondAsync() => Task.Delay(TimeSpan.FromMilliseconds(1100));

    [Fact]
    public async Task V1ProfileByIdLastModified_MovesWithTheRegistration()
    {
        var client = CreateAuthenticatedClient();
        await LegacyUploadAsync(client, "fake-token-v1");
        var registered = await PutAsync(client, Registration(deviceToken: "fake-token-v4"), HttpStatusCode.Created);
        await PastTheSecondAsync();

        var response = await client.GetAsync("/api/v1/profile/5f8d0c1e8a7b4c3d9e5f7201");

        JsonNode.Parse(await response.Content.ReadAsStringAsync())![0]!["deviceToken"]!.GetValue<string>()
            .Should().Be("fake-token-v4");
        response.Content.Headers.LastModified.Should().Be(SecondOf(registered), "the registration changed what it serves");
    }

    [Fact]
    public async Task V1ProfileListLastModified_MovesWithTheRegistration()
    {
        var client = CreateAuthenticatedClient();
        await CreateSettingsAsync(client, "Default", DateTimeOffset.UtcNow.AddHours(-1));
        var registered = await PutAsync(client, Registration(), HttpStatusCode.Created);
        await PastTheSecondAsync();

        var response = await client.GetAsync("/api/v1/profile");

        response.Content.Headers.LastModified.Should().Be(SecondOf(registered), "the registration changed what it serves");
    }

    [Fact]
    public async Task V1CurrentProfile_ConditionalOnTheLastModifiedItSent_IsNotModifiedUntilAChange()
    {
        var client = CreateAuthenticatedClient();
        await CreateSettingsAsync(client, "Default", DateTimeOffset.UtcNow.AddHours(-1));
        await PutAsync(client, Registration(), HttpStatusCode.Created);
        await PastTheSecondAsync();
        var lastModified = (await client.GetAsync("/api/v1/profile/current")).Content.Headers.LastModified!.Value;

        using (var unchanged = new HttpRequestMessage(HttpMethod.Get, "/api/v1/profile/current"))
        {
            unchanged.Headers.IfModifiedSince = lastModified;
            (await client.SendAsync(unchanged)).StatusCode.Should().Be(HttpStatusCode.NotModified, "nothing has changed");
        }

        await PutAsync(client, Registration(deviceToken: "fake-token-v4"), HttpStatusCode.OK);

        using var changed = new HttpRequestMessage(HttpMethod.Get, "/api/v1/profile/current");
        changed.Headers.IfModifiedSince = lastModified;
        var after = await client.SendAsync(changed);
        after.StatusCode.Should().Be(HttpStatusCode.OK, "the registration changed");
        JsonNode.Parse(await after.Content.ReadAsStringAsync())!["deviceToken"]!.GetValue<string>().Should().Be("fake-token-v4");
    }

    [Fact]
    public async Task TheChangeStamp_NeverMovesBack()
    {
        var client = CreateAuthenticatedClient();
        await PutAsync(client, Registration(), HttpStatusCode.Created);

        await using var conn = await OpenPostgresAsync();
        await conn.PinTenantAsync(Fixture.TenantId);
        var ahead = await conn.ScalarAsync<DateTime>(
            "UPDATE remote_control_changes SET changed_at = changed_at + interval '1 day' WHERE tenant_id = @tenant RETURNING changed_at",
            ("tenant", Fixture.TenantId));

        await PutAsync(client, Registration(deviceToken: "fake-token-v4"), HttpStatusCode.OK);

        (await conn.ScalarAsync<DateTime>(
                "SELECT changed_at FROM remote_control_changes WHERE tenant_id = @tenant", ("tenant", Fixture.TenantId)))
            .Should().BeAfter(ahead, "a write committed after another is stamped after it, whatever this instance's clock says");
    }

    [Fact]
    public async Task CurrentProfileLastModified_MovesForwardWhenTheRegistrationIsDeleted()
    {
        var client = CreateAuthenticatedClient();
        await CreateSettingsAsync(client, "Default", DateTimeOffset.UtcNow.AddHours(-1));
        await PutAsync(client, Registration(), HttpStatusCode.Created);
        await PastTheSecondAsync();
        var registeredModified = (await client.GetAsync("/api/v1/profile/current")).Content.Headers.LastModified!.Value;

        (await client.DeleteAsync(Route)).StatusCode.Should().Be(HttpStatusCode.NoContent);

        using var conditional = new HttpRequestMessage(HttpMethod.Get, "/api/v1/profile/current");
        conditional.Headers.IfModifiedSince = registeredModified;
        var after = await client.SendAsync(conditional);

        after.StatusCode.Should().Be(HttpStatusCode.OK, "a follower revalidating must learn the token is gone");
        JsonNode.Parse(await after.Content.ReadAsStringAsync())!.AsObject().ContainsKey("deviceToken").Should().BeFalse();
    }

    [Fact]
    public async Task V3LastModified_MovesWithTheRegistration()
    {
        var client = CreateAuthenticatedClient();
        await CreateSettingsAsync(client, "Default", DateTimeOffset.UtcNow.AddHours(-1));
        var before = await ProfileLastModifiedAsync(client);

        await Task.Delay(TimeSpan.FromMilliseconds(20));
        await PutAsync(client, Registration(), HttpStatusCode.Created);

        (await ProfileLastModifiedAsync(client)).Should().BeGreaterThan(before);
    }

    private static async Task<long> ProfileLastModifiedAsync(HttpClient client) =>
        (await client.GetFromJsonAsync<JsonElement>("/api/v3/lastModified"))
            .GetProperty("result").GetProperty("collections").GetProperty("profile").GetInt64();

    [Fact]
    public async Task EditLimitsAnUploaderLeavesOut_AreLeftOutWhenServed()
    {
        var client = CreateAuthenticatedClient();
        var body = JsonNode.Parse(Registration())!.AsObject();
        body["profileEditLimits"] = new JsonObject { ["units"] = "mg/dL", ["carbRatio"] = new JsonObject { ["step"] = 0.1 } };
        await PutAsync(client, body.ToJsonString(), HttpStatusCode.Created);
        await CreateSettingsAsync(client, "Default", DateTimeOffset.UtcNow.AddMinutes(-5));

        var served = (await NewestDocumentAsync(client))["profileEditLimits"]!;

        JsonNode.DeepEquals(served, JsonNode.Parse("""{ "units": "mg/dL", "carbRatio": { "step": 0.1 } }"""))
            .Should().BeTrue($"nothing the uploader left out is served as zero, not {served.ToJsonString()}");
    }

    [Fact]
    public async Task AnExtraFieldUnderAKeyTheDocumentNames_IsRefused()
    {
        var client = CreateAuthenticatedClient();
        var body = JsonNode.Parse(Registration())!.AsObject();
        body["extraFields"] = new JsonObject { ["defaultProfile"] = "Hijack" };

        (await client.PutAsync(Route, Json(body.ToJsonString()))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }
}
