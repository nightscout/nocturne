using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using Nocturne.API.Tests.Integration.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>v1 and v3 serve a food amount of 0 that a client sent, and leave out an amount nobody sent.</summary>
[Collection(ApiIntegrationShards.Four)]
[Trait("Category", "Integration")]
public class FoodZeroAmountsIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const string Id = "5f8d0c1e8a7b4c3d9e5f7b02";
    private const long Date = 1_773_144_000_000;
    private static readonly string[] Amounts = ["portion", "carbs", "fat", "protein", "energy"];

    private static JsonObject Food(string amounts)
    {
        var food = new JsonObject { ["_id"] = Id, ["type"] = "food", ["name"] = "Water", ["date"] = Date, ["utcOffset"] = 0 };
        foreach (var (key, value) in JsonNode.Parse(amounts)!.AsObject())
            food[key] = value?.DeepClone();
        return food;
    }

    private async Task SendAsync(HttpMethod method, string url, JsonNode body)
    {
        var response = await AuthenticatedClient.SendAsync(new HttpRequestMessage(method, url)
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        });
        response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync());
    }

    private async Task ShouldServeAsync(string expected)
    {
        await SettleHistoryAsync();
        JsonNode?[] reads =
        [
            JsonNode.Parse(await AuthenticatedClient.GetStringAsync("/api/v1/food"))!.AsArray().Single(),
            JsonNode.Parse(await AuthenticatedClient.GetStringAsync($"/api/v3/food/{Id}"))!["result"],
            JsonNode.Parse(await AuthenticatedClient.GetStringAsync("/api/v3/food"))!["result"]!.AsArray().Single(),
            JsonNode.Parse(await AuthenticatedClient.GetStringAsync("/api/v3/food/history/0"))!["result"]!.AsArray().Single(),
        ];
        foreach (var served in reads)
            Stated(served!.AsObject()).Should().Be(expected);
    }

    private static string Stated(JsonObject served) =>
        string.Join(' ', served.Where(field => Amounts.Contains(field.Key))
            .OrderBy(field => Array.IndexOf(Amounts, field.Key)).Select(field => $"{field.Key}={field.Value!.ToJsonString()}"));

    [Theory]
    [InlineData("v1", """{"carbs":0,"fat":0,"protein":0,"energy":0,"portion":0}""", "portion=0 carbs=0 fat=0 protein=0 energy=0")]
    [InlineData("v3", """{"carbs":0,"fat":0,"protein":0,"energy":0,"portion":0}""", "portion=0 carbs=0 fat=0 protein=0 energy=0")]
    [InlineData("v1", """{"portion":100,"fat":0}""", "portion=100 fat=0")]
    [InlineData("v3", """{"portion":100}""", "portion=100")]
    [InlineData("v1", """{"portion":"0","carbs":null,"fat":"","protein":" "}""", "portion=0")]
    public async Task AnUploadIsServedWithTheZerosItSent(string version, string amounts, string expected)
    {
        await SendAsync(HttpMethod.Post, $"/api/{version}/food", Food(amounts));
        await ShouldServeAsync(expected);

        await SendAsync(HttpMethod.Post, $"/api/{version}/food", Food(amounts));
        await ShouldServeAsync(expected);
    }

    [Theory]
    [InlineData("/api/v1/food")]
    [InlineData("/api/v1/food/" + Id)]
    [InlineData("/api/v3/food/" + Id)]
    public async Task AReplaceStatesOnlyItsOwnZeros(string url)
    {
        await SendAsync(HttpMethod.Post, "/api/v1/food", Food("""{"carbs":0,"fat":0,"energy":5}"""));

        await SendAsync(HttpMethod.Put, url, Food("""{"carbs":0,"protein":0}"""));

        await ShouldServeAsync("carbs=0 protein=0");
    }

    [Fact]
    public async Task APatchStatesTheZeroItNamesAndNoOther()
    {
        await SendAsync(HttpMethod.Post, "/api/v3/food", Food("""{"carbs":0,"portion":100}"""));

        await SendAsync(HttpMethod.Patch, $"/api/v3/food/{Id}", new JsonObject { ["fat"] = 0 });

        await ShouldServeAsync("portion=100 carbs=0 fat=0");
    }

    /// <summary>The editor sends every amount, also those v4 served as 0 because nobody stated them.</summary>
    [Fact]
    public async Task AnEditInNocturneStatesNoZeroNobodySent()
    {
        await SendAsync(HttpMethod.Post, "/api/v3/food", Food("""{"carbs":12,"fat":0,"portion":100}"""));
        var edited = JsonNode.Parse(await AuthenticatedClient.GetStringAsync($"/api/v4/foods/{Id}"))!.AsObject();
        edited["protein"]!.GetValue<double>().Should().Be(0);
        edited["name"] = "Still water";
        edited["carbs"] = 0;

        await SendAsync(HttpMethod.Put, $"/api/v4/foods/{Id}", edited);

        await ShouldServeAsync("portion=100 carbs=0 fat=0");
    }

    /// <summary>The food form asks for the carbs and the portion, and fills in 0 for the rest.</summary>
    [Theory]
    [InlineData("""{"carbs":0,"portion":0,"fat":0,"protein":0,"energy":0}""", "portion=0 carbs=0")]
    [InlineData("""{"portion":100,"fat":3}""", "portion=100 fat=3")]
    public async Task AFoodMadeInNocturneIsServedWithTheZerosAPersonTyped(string amounts, string expected)
    {
        var food = Food(amounts);
        food.Remove("_id");
        await SendAsync(HttpMethod.Post, "/api/v4/foods", food);

        var served = JsonNode.Parse(await AuthenticatedClient.GetStringAsync("/api/v1/food"))!.AsArray().Single()!.AsObject();
        Stated(served).Should().Be(expected);
    }

    [Fact]
    public async Task AQuickpickMadeOverV4StatesNoZeroOfItsFoods()
    {
        var pick = Food("""{"foods":[{"name":"Oats","portion":0,"carbs":0}]}""");
        pick.Remove("_id");
        pick["type"] = "quickpick";
        await SendAsync(HttpMethod.Post, "/api/v4/foods", pick);

        var item = JsonNode.Parse(await AuthenticatedClient.GetStringAsync("/api/v1/food"))!.AsArray().Single()!["foods"]![0]!.AsObject();
        item.ContainsKey("carbs").Should().BeFalse();
        item.ContainsKey("portion").Should().BeFalse();
    }

    [Fact]
    public async Task ASearchForZeroStillFindsAFoodThatDoesNotStateTheAmount()
    {
        await SendAsync(HttpMethod.Post, "/api/v3/food", Food("""{"carbs":12}"""));

        JsonNode.Parse(await AuthenticatedClient.GetStringAsync("/api/v3/food?fat$eq=0"))!["result"]!.AsArray().Should().ContainSingle();
    }

    [Fact]
    public async Task AFoodOfAQuickpickIsServedWithTheZerosItWasSentWith()
    {
        await SendAsync(HttpMethod.Post, "/api/v1/food", new JsonObject
        {
            ["_id"] = Id,
            ["type"] = "quickpick",
            ["name"] = "Drinks",
            ["position"] = 0,
            ["foods"] = JsonNode.Parse("""[{"name":"Water","carbs":0,"portions":0},{"name":"Tea","portion":0}]"""),
        });

        var served = JsonNode.Parse(await AuthenticatedClient.GetStringAsync("/api/v1/food/quickpicks"))!.AsArray().Single()!;
        served["position"]!.GetValue<int>().Should().Be(0);
        var (water, tea) = (served["foods"]![0]!.AsObject(), served["foods"]![1]!.AsObject());
        water["carbs"]!.GetValue<double>().Should().Be(0);
        water["portions"]!.GetValue<double>().Should().Be(0);
        water.ContainsKey("portion").Should().BeFalse();
        tea["portion"]!.GetValue<double>().Should().Be(0);
        tea.ContainsKey("carbs").Should().BeFalse();
    }
}
