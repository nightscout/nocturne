using System.Net.Http.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Models;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>A device status is read with <c>isCharging</c> only where it was sent, so an edit of either one takes effect.</summary>
[Collection(ApiIntegrationShards.Seven)]
[Trait("Category", "Integration")]
public class DeviceStatusChargingIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const string OnlyUploader = """{"uploader":{"battery":50,"isCharging":true}}""";
    private const string OnlyTopLevel = """{"uploader":{"battery":50},"isCharging":true}""";
    private const string NoUploader = """{"pump":{"reservoir":50},"isCharging":true}""";
    private const string Both = """{"uploader":{"battery":50,"isCharging":true},"isCharging":true}""";

    private async Task<string> PostStatusAsync(string shape)
    {
        var id = MongoObjectId.NewObjectId();
        var body = JsonNode.Parse(shape)!.AsObject();
        body["_id"] = id;
        body["device"] = "phone";
        body["created_at"] = DateTimeOffset.UtcNow.AddMinutes(-2).ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
        await SendAsync(HttpMethod.Post, "/api/v1/devicestatus", body);
        return id;
    }

    private async Task SendAsync(HttpMethod method, string url, JsonNode body)
    {
        using var request = new HttpRequestMessage(method, url) { Content = JsonContent.Create(body) };
        using var response = await AuthenticatedClient.SendAsync(request);
        response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync());
    }

    private async Task<JsonNode> GetAsync(string url) => JsonNode.Parse(await AuthenticatedClient.GetStringAsync(url))!;

    private async Task<JsonObject> ReadV3Async(string id) =>
        (await GetAsync($"/api/v3/devicestatus/{id}"))["result"]!.AsObject();

    private static void ShouldChargeAs(JsonObject read, string expected)
    {
        var sent = JsonNode.Parse(expected)!.AsObject();
        ShouldMatch(read, sent);
        ShouldMatch(read["uploader"] as JsonObject ?? [], sent["uploader"] as JsonObject ?? []);

        void ShouldMatch(JsonObject actual, JsonObject wanted)
        {
            actual.ContainsKey("isCharging").Should().Be(wanted.ContainsKey("isCharging"), read.ToJsonString());
            JsonNode.DeepEquals(actual["isCharging"], wanted["isCharging"]).Should().BeTrue(read.ToJsonString());
        }
    }

    [Theory]
    [InlineData(OnlyUploader)]
    [InlineData(OnlyTopLevel)]
    [InlineData(Both)]
    [InlineData("""{"uploader":{"battery":50,"isCharging":true},"isCharging":false}""")]
    [InlineData("""{"uploader":{"battery":50,"isCharging":false},"isCharging":true}""")]
    [InlineData("""{"uploader":{"battery":50,"isCharging":false}}""")]
    [InlineData("""{"uploader":{"battery":50}}""")]
    [InlineData("""{"uploaderBattery":50,"isCharging":true}""")]
    [InlineData("""{"uploader":{"battery":50,"isCharging":true},"uploaderBattery":50}""")]
    [InlineData("""{"uploader":null,"uploaderBattery":50,"isCharging":true}""")]
    [InlineData("""{"uploader":"phone","uploaderBattery":50,"isCharging":true}""")]
    [InlineData("""{"pump":{"reservoir":50},"isCharging":true}""")]
    [InlineData("""{"pump":{"reservoir":50},"isCharging":false}""")]
    public async Task AStatus_IsReadWithIsChargingWhereItWasSent_AlsoAfterItIsWrittenBack(string shape)
    {
        var id = await PostStatusAsync(shape);

        ShouldChargeAs((await GetAsync("/api/v1/devicestatus?count=1"))[0]!.AsObject(), shape);
        var read = await ReadV3Async(id);
        ShouldChargeAs(read, shape);

        read["app"] = "integration";
        await SendAsync(HttpMethod.Put, $"/api/v3/devicestatus/{id}", read);

        ShouldChargeAs(await ReadV3Async(id), shape);
    }

    [Theory]
    [InlineData(OnlyUploader, """{"uploader":{"battery":50,"isCharging":false}}""", """{"uploader":{"isCharging":false}}""", false)]
    [InlineData(Both, """{"uploader":{"battery":50,"isCharging":false}}""", """{"uploader":{"isCharging":false},"isCharging":true}""", true)]
    [InlineData(OnlyTopLevel, """{"isCharging":false}""", """{"isCharging":false}""", false)]
    [InlineData(Both, """{"isCharging":false}""", """{"uploader":{"isCharging":true},"isCharging":false}""", false)]
    [InlineData(NoUploader, """{"isCharging":false,"uploaderBattery":50}""", """{"isCharging":false}""", false)]
    [InlineData(NoUploader, """{"uploader":{"battery":50,"isCharging":true},"isCharging":null}""", OnlyUploader, true)]
    [InlineData(Both, """{"isCharging":null}""", """{"uploader":{"isCharging":true}}""", true)]
    [InlineData("""{"uploader":{"battery":40,"isCharging":true},"uploaderBattery":40}""", """{"uploader":{"battery":50,"isCharging":true},"uploaderBattery":50}""", OnlyUploader, true)]
    public async Task AnEditOfOneKey_TakesEffect(string shape, string edit, string expected, bool charging)
    {
        var id = await PostStatusAsync(shape);
        await SendAsync(HttpMethod.Patch, $"/api/v3/devicestatus/{id}", JsonNode.Parse(edit)!);
        ShouldChargeAs(await ReadV3Async(id), expected);

        id = await PostStatusAsync(shape);
        var read = await ReadV3Async(id);
        foreach (var (key, value) in JsonNode.Parse(edit)!.AsObject())
            read[key] = value?.DeepClone();
        read["app"] = "integration";
        await SendAsync(HttpMethod.Put, $"/api/v3/devicestatus/{id}", read);
        ShouldChargeAs(await ReadV3Async(id), expected);

        var upbat = (await GetAsync("/api/v2/properties/upbat"))["upbat"]!;
        upbat["display"]!.GetValue<string>().Should().Be(charging ? "50%⚡" : "50%");
    }

    [Fact]
    public async Task ChargingWithoutAnUploader_MakesNoUploader()
    {
        var id = await PostStatusAsync(NoUploader);

        (await ReadV3Async(id)).ContainsKey("uploader").Should().BeFalse();
        (await GetAsync("/api/v4/device-status/uploader"))["data"]!.AsArray().Should().BeEmpty();
        (await GetAsync("/api/v4/battery/readings")).AsArray().Should().NotContain(r => r!["isCharging"]!.GetValue<bool>());
        var upbat = (await GetAsync("/api/v2/properties/upbat"))["upbat"]!;
        upbat["display"]!.GetValue<string>().Should().Be("?%");
        upbat["devices"]!.AsObject().Count.Should().Be(0);
    }

    [Fact]
    public async Task AStatusThatLosesItsUploader_KeepsTheChargingSent()
    {
        var id = await PostStatusAsync("""{"pump":{"reservoir":50},"uploader":{"battery":50},"isCharging":true}""");
        var read = await ReadV3Async(id);
        read.Remove("uploader");
        read["isCharging"] = false;
        read["app"] = "integration";
        await SendAsync(HttpMethod.Put, $"/api/v3/devicestatus/{id}", read);

        read = await ReadV3Async(id);
        read.ContainsKey("uploader").Should().BeFalse();
        ShouldChargeAs(read, """{"isCharging":false}""");
    }

    [Fact]
    public async Task ChargingAlone_IsRead()
    {
        await PostStatusAsync("""{"isCharging":true}""");

        ShouldChargeAs((await GetAsync("/api/v1/devicestatus?count=1"))[0]!.AsObject(), """{"isCharging":true}""");
    }
}
