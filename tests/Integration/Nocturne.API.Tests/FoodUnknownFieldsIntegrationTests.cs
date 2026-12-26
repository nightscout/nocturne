using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using Nocturne.API.Tests.Integration.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// A top-level food field Nocturne names no property for, such as the <c>app</c> of a v3 upload, is served back as
/// sent by v1 and v3, and an edit in Nocturne keeps it.
/// </summary>
[Collection(ApiIntegrationShards.Four)]
[Trait("Category", "Integration")]
public class FoodUnknownFieldsIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const string Id = "5f8d0c1e8a7b4c3d9e5f7b01";
    private const long Date = 1_773_144_000_000;

    private const string Unknown = """
        { "app": "it", "device": "it-kitchen", "brand": "Mill & Co", "rating": 4.50, "vegan": true, "none": null, "labels": { "eu": ["a", 1] } }
        """;

    private static JsonObject Food(string? unknown = Unknown)
    {
        var food = new JsonObject { ["type"] = "food", ["name"] = "Oats", ["carbs"] = 60, ["date"] = Date, ["utcOffset"] = 0 };
        foreach (var (key, value) in unknown is null ? [] : JsonNode.Parse(unknown)!.AsObject())
            food[key] = value?.DeepClone();
        return food;
    }

    private static void ShouldServe(JsonObject served, string unknown, string path)
    {
        foreach (var (key, value) in JsonNode.Parse(unknown)!.AsObject())
        {
            served.ContainsKey(key).Should().BeTrue($"{key} was sent ({path})");
            (served[key]?.ToJsonString()).Should().Be(value?.ToJsonString(), $"{key} is served as sent ({path})");
        }
    }

    private async Task<JsonObject> V3Async() =>
        JsonNode.Parse(await AuthenticatedClient.GetStringAsync($"/api/v3/food/{Id}"))!["result"]!.AsObject();

    private async Task<JsonObject> V1Async() =>
        JsonNode.Parse(await AuthenticatedClient.GetStringAsync("/api/v1/food"))!.AsArray().Single()!.AsObject();

    private async Task<string> SendAsync(HttpMethod method, string url, JsonNode body, HttpStatusCode expected)
    {
        var response = await AuthenticatedClient.SendAsync(new HttpRequestMessage(method, url)
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        });
        var answer = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(expected, answer);
        return answer;
    }

    private async Task CreateAsync(string version)
    {
        var food = Food();
        food[version == "v1" ? "_id" : "identifier"] = Id;
        await SendAsync(HttpMethod.Post, $"/api/{version}/food", food, version == "v1" ? HttpStatusCode.OK : HttpStatusCode.Created);
    }

    [Theory]
    [InlineData("v1")]
    [InlineData("v3")]
    public async Task AnUploadIsServedAsSentByEveryLegacyRead(string version)
    {
        await CreateAsync(version);
        await SettleHistoryAsync();

        ShouldServe(await V1Async(), Unknown, "v1");
        ShouldServe(await V3Async(), Unknown, "v3");
        ShouldServe(
            JsonNode.Parse(await AuthenticatedClient.GetStringAsync("/api/v3/food/history/0"))!["result"]![0]!.AsObject(), Unknown, "history");
        JsonNode.Parse(await AuthenticatedClient.GetStringAsync("/api/v3/food?app$eq=it"))!["result"]!.AsArray().Should().ContainSingle();
    }

    [Theory]
    [InlineData("app")]
    [InlineData("device")]
    public async Task AV3PutThatChangesWhereAFoodCameFromIsRefused(string field)
    {
        await CreateAsync("v3");
        var food = Food();
        food[field] = "another";

        (await SendAsync(HttpMethod.Put, $"/api/v3/food/{Id}", food, HttpStatusCode.BadRequest))
            .Should().Contain($"Field {field} cannot be modified by the client");

        food[field] = JsonNode.Parse(Unknown)![field]!.DeepClone();
        food["carbs"] = 61;
        await SendAsync(HttpMethod.Put, $"/api/v3/food/{Id}", food, HttpStatusCode.OK);
        (await V3Async())["carbs"]!.GetValue<double>().Should().Be(61);
    }

    [Fact]
    public async Task AFoodRestatedWithMarkupInItsDeviceIsNotAChange()
    {
        var food = Food("""{ "app": "it", "device": "<unknown> kitchen" }""");
        food["identifier"] = Id;
        await SendAsync(HttpMethod.Post, "/api/v3/food", food, HttpStatusCode.Created);

        await SendAsync(HttpMethod.Post, "/api/v3/food", food, HttpStatusCode.OK);
        await SendAsync(HttpMethod.Put, $"/api/v3/food/{Id}", food, HttpStatusCode.OK);
    }

    [Fact]
    public async Task APatchThatNamesAFieldInAnotherCaseStoresNoSecondOne()
    {
        await CreateAsync("v3");

        await SendAsync(HttpMethod.Patch, $"/api/v3/food/{Id}", new JsonObject { ["Carbs"] = 5 }, HttpStatusCode.OK);

        (await V3Async()).ContainsKey("Carbs").Should().BeFalse();
    }

    [Fact]
    public async Task APatchMergesTheFieldsItNames()
    {
        await CreateAsync("v3");

        await SendAsync(HttpMethod.Patch, $"/api/v3/food/{Id}", new JsonObject { ["brand"] = "Other", ["shelf"] = 2 }, HttpStatusCode.OK);

        var served = await V3Async();
        served["brand"]!.GetValue<string>().Should().Be("Other");
        served["shelf"]!.GetValue<int>().Should().Be(2);
        served["app"]!.GetValue<string>().Should().Be("it");
        served["rating"]!.ToJsonString().Should().Be("4.50");
    }

    [Theory]
    [InlineData("/api/v1/food")]
    [InlineData("/api/v1/food/" + Id)]
    [InlineData("/api/v3/food/" + Id)]
    public async Task AReplaceDropsTheFieldsItDoesNotSend(string url)
    {
        await CreateAsync("v1");
        var food = Food("""{ "app": "it" }""");
        food["_id"] = Id;

        await SendAsync(HttpMethod.Put, url, food, HttpStatusCode.OK);

        var served = await V3Async();
        served["app"]!.GetValue<string>().Should().Be("it");
        served.ContainsKey("brand").Should().BeFalse();
    }

    [Fact]
    public async Task AnEditInNocturneKeepsThem()
    {
        await CreateAsync("v3");

        await SendAsync(
            HttpMethod.Put, $"/api/v4/foods/{Id}", new JsonObject { ["type"] = "food", ["name"] = "Rolled oats", ["carbs"] = 58, ["portion"] = 100, ["unit"] = "g" },
            HttpStatusCode.OK);

        var served = await V3Async();
        served["name"]!.GetValue<string>().Should().Be("Rolled oats");
        ShouldServe(served, Unknown, "after the edit");
    }

    [Fact]
    public async Task ACredentialIsNotKept()
    {
        var food = Food("""{ "app": "it", "secret": "s3cret", "token": "it-0123456789abcdef" }""");
        food["_id"] = Id;
        await SendAsync(HttpMethod.Post, "/api/v1/food", food, HttpStatusCode.OK);

        var served = await V1Async();
        served.ContainsKey("app").Should().BeTrue();
        served.ContainsKey("secret").Should().BeFalse();
        served.ContainsKey("token").Should().BeFalse();
    }

    [Fact]
    public async Task ATextTheDatabaseCannotHoldDoesNotFailTheUpload()
    {
        var food = Food();
        food["_id"] = Id;
        food["brand"] = "a\0b";
        food["bad\0key"] = 1;

        await SendAsync(HttpMethod.Post, "/api/v1/food", food, HttpStatusCode.OK);

        (await V1Async())["app"]!.GetValue<string>().Should().Be("it");
    }
}
