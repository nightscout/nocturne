using System.Net.Http.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Models;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// A device status is read with the <c>uploader</c> and <c>uploaderBattery</c> keys it was sent with, so a client that
/// writes back what it read moves no battery on <c>/pebble</c>.
/// </summary>
[Collection(ApiIntegrationShards.Seven)]
[Trait("Category", "Integration")]
public class DeviceStatusUploaderKeysIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private static readonly string[] Keys = ["uploader", "uploaderBattery"];

    private readonly DateTimeOffset _now = DateTimeOffset.UtcNow;

    private async Task<string> PostStatusAsync(string shape, double minutesAgo)
    {
        var id = MongoObjectId.NewObjectId();
        var body = JsonNode.Parse(shape)!.AsObject();
        body["_id"] = id;
        body["device"] = "phone";
        body["created_at"] = _now.AddMinutes(-minutesAgo).ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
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

    private Task PutAsync(string id, JsonObject body)
    {
        body["app"] = "integration";
        return SendAsync(HttpMethod.Put, $"/api/v3/devicestatus/{id}", body);
    }

    private Task PostReadingAsync() => SendAsync(HttpMethod.Post, "/api/v1/entries", new JsonArray(new JsonObject
    {
        ["type"] = "sgv",
        ["sgv"] = 150,
        ["date"] = _now.AddMinutes(-1).ToUnixTimeMilliseconds(),
        ["dateString"] = _now.AddMinutes(-1).ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
    }));

    private async Task<string?> PebbleBatteryAsync() => (await GetAsync("/pebble"))["bgs"]![0]!["battery"]?.GetValue<string>();

    [Theory]
    [InlineData("""{"uploaderBattery":65}""", "65")]
    [InlineData("""{"uploader":{"battery":65}}""", "65")]
    [InlineData("""{"uploader":{"battery":1},"uploaderBattery":65}""", "65")]
    [InlineData("""{"uploader":{},"uploaderBattery":65}""", "65")]
    [InlineData("""{"uploader":"GG-Host","uploaderBattery":81}""", "81")]
    [InlineData("""{"uploader":null,"uploaderBattery":65}""", "65")]
    [InlineData("""{"uploader":"GG-Host"}""", null)]
    [InlineData("""{"uploader":{"name":"phone"}}""", null)]
    [InlineData("""{"uploader":null}""", null)]
    public async Task AStatus_IsReadAsItWasSent_AndWrittenBackWithNoChangeOnPebble(string shape, string? battery)
    {
        await PostReadingAsync();
        await PostStatusAsync("""{"uploader":{"battery":50}}""", 10);
        var id = await PostStatusAsync(shape, 5);
        var sent = JsonNode.Parse(shape)!.AsObject();
        void ShouldBeAsSent(JsonObject read)
        {
            foreach (var key in Keys)
            {
                read.ContainsKey(key).Should().Be(sent.ContainsKey(key), $"of {key} in {read.ToJsonString()}");
                JsonNode.DeepEquals(read[key], sent[key]).Should().BeTrue($"of {key} in {read.ToJsonString()}");
            }
        }

        (await PebbleBatteryAsync()).Should().Be(battery);
        ShouldBeAsSent((await GetAsync("/api/v1/devicestatus?count=1"))[0]!.AsObject());
        var read = await ReadV3Async(id);
        ShouldBeAsSent(read);

        await PutAsync(id, read);

        ShouldBeAsSent(await ReadV3Async(id));
        (await PebbleBatteryAsync()).Should().Be(battery);
    }

    [Theory]
    [InlineData("""{"uploader":{"battery":65}}""", """{"uploader":{"battery":45}}""", "45")]
    [InlineData("""{"uploaderBattery":65}""", """{"uploaderBattery":45}""", "45")]
    [InlineData("""{"uploader":{"battery":1},"uploaderBattery":65}""", """{"uploaderBattery":45}""", "45")]
    [InlineData("""{"uploader":{"battery":1},"uploaderBattery":65}""", """{"uploader":{"battery":45}}""", "65")]
    [InlineData("""{"uploader":{"battery":65}}""", """{"uploader":null}""", null)]
    public async Task AnEditOfOneKey_IsTheBatteryNightscoutWouldSend(string shape, string edit, string? battery)
    {
        await PostReadingAsync();
        await PostStatusAsync("""{"uploader":{"battery":50}}""", 10);
        var replaced = await PostStatusAsync(shape, 5);

        var read = await ReadV3Async(replaced);
        foreach (var (key, value) in JsonNode.Parse(edit)!.AsObject())
            read[key] = value?.DeepClone();
        await PutAsync(replaced, read);
        (await PebbleBatteryAsync()).Should().Be(battery, "of a PUT");

        var patched = await PostStatusAsync(shape, 3);
        await SendAsync(HttpMethod.Patch, $"/api/v3/devicestatus/{patched}", JsonNode.Parse(edit)!);
        (await PebbleBatteryAsync()).Should().Be(battery, "of a PATCH");
    }

    [Fact]
    public async Task TheRuntimeReads_HoldTheFlattenedBatteryAsTheUploaders()
    {
        await PostReadingAsync();
        await PostStatusAsync("""{"uploaderBattery":65,"isCharging":true}""", 2);

        var upbat = (await GetAsync("/api/v2/properties/upbat"))["upbat"]!;
        upbat["display"]!.GetValue<string>().Should().StartWith("65%").And.HaveLength(4);
        var status = (await GetAsync("/api/v2/ddata"))["devicestatus"]!.AsArray().Should().ContainSingle().Subject!.AsObject();
        status["uploader"]!["battery"]!.GetValue<int>().Should().Be(65);
        status.ContainsKey("uploaderBattery").Should().BeFalse();
    }
}
