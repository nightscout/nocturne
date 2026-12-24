using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Services.Legacy.Socket;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Models;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// A top-level profile field Nocturne names no property for, such as the watch fields Trio uploads for
/// LoopFollow, is served back as uploaded by v1 and v3, with its JSON type.
/// </summary>
[Collection(ApiIntegrationShards.Two)]
[Trait("Category", "Integration")]
public class ProfileUnknownFieldsIntegrationTests : ApiIntegrationTestBase
{
    public ProfileUnknownFieldsIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
        : base(fixture, output) { }

    private static readonly string Now =
        DateTimeOffset.UtcNow.AddMinutes(-5).ToString("yyyy-MM-ddTHH:mm:ss.fffZ");

    private const string UnknownFields = """
        "watchDeviceToken": "9f8e7d6c5b4a39281706f5e4d3c2b1a09f8e7d6c5b4a39281706f5e4d3c2b1a0",
        "watchBundleIdentifier": "org.example.Trio.watchkitapp",
        "watchLevel": 3,
        "watchRatio": 1.50,
        "watchEnabled": true,
        "watchLimits": { "maxBolus": 5, "presets": [1, "two"] }
        """;

    private static string Profile(string id, string extra = UnknownFields) => $$"""
        {
          "_id": "{{id}}",
          "defaultProfile": "default",
          "startDate": "{{Now}}",
          "units": "mg/dl",
          "enteredBy": "Trio",
          "store": {
            "default": {
              "dia": 5, "carbs_hr": 17, "delay": 0, "timezone": "Europe/Berlin", "units": "mg/dl",
              "basal": [{ "time": "00:00", "value": 0.9, "timeAsSeconds": 0 }],
              "carbratio": [{ "time": "00:00", "value": 8.3, "timeAsSeconds": 0 }],
              "sens": [{ "time": "00:00", "value": 35, "timeAsSeconds": 0 }],
              "target_low": [{ "time": "00:00", "value": 100, "timeAsSeconds": 0 }],
              "target_high": [{ "time": "00:00", "value": 100, "timeAsSeconds": 0 }]
            }
          }{{(extra.Length > 0 ? "," + extra : "")}}
        }
        """;

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

    private static JsonObject Uploaded() => JsonNode.Parse($"{{{UnknownFields}}}")!.AsObject();

    private static void ShouldServeAsUploaded(JsonObject served, string path)
    {
        foreach (var (key, value) in Uploaded())
        {
            served.ContainsKey(key).Should().BeTrue($"{key} was uploaded ({path})");
            JsonNode.DeepEquals(served[key], value).Should().BeTrue(
                $"{key} is served as uploaded, not as {served[key]?.ToJsonString()} ({path})");
            served[key]!.GetValueKind().Should().Be(value!.GetValueKind(), $"{key} keeps its JSON type ({path})");
        }
    }

    /// <summary>AAPS reads <c>created_at</c> before <c>date</c>, and takes a later one for a newer profile to import.</summary>
    [Theory]
    [InlineData("v1", """ "created_at": "{0}" """)]
    [InlineData("v3", """ "date": {1}, "created_at": "{0}" """)]
    [InlineData("v3", """ "date": {1} """)]
    public async Task ACreatedAt_IsServedAsUploaded_AndStaysAfterAPatch(string version, string times)
    {
        var client = CreateAuthenticatedClient();
        var at = DateTimeOffset.UtcNow.AddMinutes(-5);
        var createdAt = IsoTimestamp.Format(at);
        var sent = times.Replace("{0}", createdAt).Replace("{1}", at.ToUnixTimeMilliseconds().ToString());
        const string id = "5f8d0c1e8a7b4c3d9e5f7207";
        (await client.PostAsync($"/api/{version}/profile", Json(Profile(id, $"\"app\": \"AAPS\", {sent}")))).IsSuccessStatusCode.Should().BeTrue();

        async Task ServesItAsync()
        {
            JsonNode.Parse(await client.GetStringAsync($"/api/v3/profile/{id}"))!["result"]!["created_at"]!.GetValue<string>().Should().Be(createdAt);
            JsonNode.Parse(await client.GetStringAsync("/api/v1/profile/current"))!["created_at"]!.GetValue<string>().Should().Be(createdAt);
        }

        await ServesItAsync();
        (await client.PatchAsync($"/api/v3/profile/{id}", Json("""{"units":"mmol"}"""))).StatusCode.Should().Be(HttpStatusCode.OK);
        await ServesItAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AProfileSentAgainWithoutACreatedAt_IsUnchanged_AndServesTheTimeItCame(bool bySocket)
    {
        var client = CreateAuthenticatedClient();
        const string id = "5f8d0c1e8a7b4c3d9e5f7208";
        async Task<(string CreatedAt, long Modified)> UploadAsync()
        {
            if (bySocket)
            {
                var answer = await WithTenantScopeAsync(services => services.GetRequiredService<LegacySocketWriteService>().HandleAsync(
                    LegacySocketEvent.DbAdd,
                    JsonDocument.Parse($$"""{"collection":"profile","data":{{Profile(id)}}}""").RootElement,
                    authorized: true, new LegacySocketPermissions(Read: true, Write: true, WriteTreatment: true), CancellationToken.None));
                answer.AsArray().Should().ContainSingle().Which!["created_at"].Should().NotBeNull("upstream answers the document with its time");
            }
            else
                (await client.PostAsync("/api/v1/profile", Json(Profile(id)))).StatusCode.Should().Be(HttpStatusCode.OK);

            var served = JsonNode.Parse(await client.GetStringAsync($"/api/v3/profile/{id}"))!["result"]!;
            return (served["created_at"]!.GetValue<string>(), served["srvModified"]!.GetValue<long>());
        }

        var first = await UploadAsync();
        var second = await UploadAsync();

        second.Should().Be(first);
        DateTimeOffset.Parse(first.CreatedAt).Should().BeCloseTo(DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1));
    }

    [Fact]
    public async Task AV1Upload_IsServedBackByV1AndV3AsUploaded()
    {
        var client = CreateAuthenticatedClient();
        const string id = "5f8d0c1e8a7b4c3d9e5f7201";
        (await client.PostAsync("/api/v1/profile", Json(Profile(id)))).StatusCode.Should().Be(HttpStatusCode.OK);
        await SettleHistoryAsync();

        foreach (var path in new[] { "/api/v1/profiles.json?count=1", "/api/v1/profile?count=1" })
            ShouldServeAsUploaded(
                JsonNode.Parse(await client.GetStringAsync(path))!.AsArray()[0]!.AsObject(), path);

        foreach (var path in new[] { $"/api/v3/profile/{id}", "/api/v3/profile?limit=1", "/api/v3/profile/history/0?limit=1" })
        {
            var result = JsonNode.Parse(await client.GetStringAsync(path))!["result"]!;
            ShouldServeAsUploaded((result is JsonArray list ? list[0]! : result).AsObject(), path);
        }
    }

    [Fact]
    public async Task AV3Upload_IsServedBackByV3AndV1AsUploaded()
    {
        var client = CreateAuthenticatedClient();
        const string id = "5f8d0c1e8a7b4c3d9e5f7202";
        var created = await client.PostAsync("/api/v3/profile", Json(Profile(id)));
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        await SettleHistoryAsync();

        ShouldServeAsUploaded(
            JsonNode.Parse(await client.GetStringAsync($"/api/v3/profile/{id}"))!["result"]!.AsObject(), "v3");
        ShouldServeAsUploaded(
            JsonNode.Parse(await client.GetStringAsync("/api/v1/profile?count=1"))!.AsArray()[0]!.AsObject(), "v1");
    }

    [Fact]
    public async Task AnUpdateThatDropsAField_StopsServingIt()
    {
        var client = CreateAuthenticatedClient();
        const string id = "5f8d0c1e8a7b4c3d9e5f7203";
        (await client.PostAsync("/api/v1/profile", Json(Profile(id)))).StatusCode.Should().Be(HttpStatusCode.OK);
        var updated = await client.PutAsync(
            "/api/v1/profile", Json(Profile(id, """ "watchBundleIdentifier": "org.example.Trio.watchkitapp" """)));
        updated.StatusCode.Should().Be(HttpStatusCode.OK, await updated.Content.ReadAsStringAsync());

        var served = JsonNode.Parse(await client.GetStringAsync("/api/v1/profile?count=1"))!.AsArray()[0]!.AsObject();

        served["watchBundleIdentifier"]!.GetValue<string>().Should().Be("org.example.Trio.watchkitapp");
        served.ContainsKey("watchDeviceToken").Should().BeFalse();
    }

    [Fact]
    public async Task AProfileWithoutUnknownFields_ServesNone()
    {
        var client = CreateAuthenticatedClient();
        (await client.PostAsync("/api/v1/profile", Json(Profile("5f8d0c1e8a7b4c3d9e5f7204", ""))))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        var served = JsonNode.Parse(await client.GetStringAsync("/api/v1/profile?count=1"))!.AsArray()[0]!.AsObject();

        foreach (var key in Uploaded().Select(kvp => kvp.Key))
            served.ContainsKey(key).Should().BeFalse($"{key} was not uploaded");
    }

    [Fact]
    public async Task AnIdentifierTheUploaderSends_IsTheRecordsIdentityAndNotAnUnknownField()
    {
        var client = CreateAuthenticatedClient();
        const string id = "5f8d0c1e8a7b4c3d9e5f7205";
        var body = Profile(id, """ "identifier": "client-uuid-1", "watchDeviceToken": "abc" """);
        (await client.PostAsync("/api/v3/profile", Json(body))).StatusCode.Should().Be(HttpStatusCode.Created);
        await SettleHistoryAsync();

        var v1 = JsonNode.Parse(await client.GetStringAsync("/api/v1/profile?count=1"))!.AsArray()[0]!.AsObject();
        v1.ContainsKey("identifier").Should().BeFalse();
        v1["watchDeviceToken"]!.GetValue<string>().Should().Be("abc");

        var v3 = JsonNode.Parse(await client.GetStringAsync("/api/v3/profile/client-uuid-1"))!["result"]!.AsObject();
        v3["identifier"]!.GetValue<string>().Should().Be(MongoObjectId.Coerce("client-uuid-1")).And.NotBe(id);
    }
}
