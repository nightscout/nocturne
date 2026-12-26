using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Nocturne.API.Tests.Integration.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>A V4 record sent without its value is refused, and never read as zero; a zero that is sent is a value.</summary>
[Collection(ApiIntegrationShards.One)]
[Trait("Category", "Integration")]
public class V4ValueRequiredIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    [Theory]
    [InlineData("insulin/temp-basals", "rate")]
    [InlineData("glucose/meter", "mgdl")]
    [InlineData("glucose/sensor", "mgdl")]
    [InlineData("body-weight", "weightKg", "body-weight/batch")]
    [InlineData("HeartRate", "bpm", "HeartRate")]
    [InlineData("StepCount", "metric", "StepCount")]
    [InlineData("FluidIntake", "volumeMl", "FluidIntake")]
    public async Task ARecordIsRefusedOnlyWhenItsValueIsLeftOut(string route, string value, string? manyRoute = null)
    {
        var now = DateTimeOffset.UtcNow;
        JsonObject Without(int minutesAgo) => new()
        {
            ["timestamp"] = now.AddMinutes(-minutesAgo).ToString("O"),
            ["mills"] = now.AddMinutes(-minutesAgo).ToUnixTimeMilliseconds(),
        };
        JsonObject With(int minutesAgo, JsonNode? of)
        {
            var body = Without(minutesAgo);
            body[value] = of;
            return body;
        }

        var many = $"/api/v4/{manyRoute ?? $"{route}/bulk"}";
        var takesOne = manyRoute != route;
        var missing = $"/api/v4/{route}/{Guid.NewGuid()}";
        var client = AuthenticatedClient;

        List<HttpResponseMessage> refused =
        [
            await client.PostAsJsonAsync(many, new JsonArray(With(1, 1), Without(2))),
            await client.PostAsJsonAsync(many, new JsonArray(With(1, 1), With(2, null))),
            await client.PutAsJsonAsync(missing, Without(1)),
        ];
        if (takesOne)
            refused.Add(await client.PostAsJsonAsync($"/api/v4/{route}", Without(1)));

        foreach (var response in refused)
        {
            var body = await response.Content.ReadAsStringAsync();
            response.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
            body.Should().ContainEquivalentOf(value);
        }

        (await client.GetStringAsync($"/api/v4/{route}")).Should().NotContain($"\"{value}\"", "a refused request stores none of its records");

        (await client.PostAsJsonAsync(many, new JsonArray(With(1, 0)))).IsSuccessStatusCode.Should().BeTrue();
        (await client.PutAsJsonAsync(missing, With(1, 0))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        if (takesOne)
            (await client.PostAsJsonAsync($"/api/v4/{route}", With(3, 0))).StatusCode.Should().Be(HttpStatusCode.Created);
    }

    [Theory]
    [InlineData("smoothedMgdl")]
    [InlineData("unsmoothedMgdl")]
    public async Task ASensorReadingIsTheTypedValueItIsSentWith(string typed)
    {
        JsonObject At(int minutesAgo) => new() { ["timestamp"] = DateTimeOffset.UtcNow.AddMinutes(-minutesAgo).ToString("O"), [typed] = 125 };
        var client = AuthenticatedClient;

        var created = await client.PostAsJsonAsync("/api/v4/glucose/sensor", At(1));
        var bulk = await client.PostAsJsonAsync("/api/v4/glucose/sensor/bulk", new JsonArray(At(6)));

        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        bulk.StatusCode.Should().Be(HttpStatusCode.Created, await bulk.Content.ReadAsStringAsync());
        var id = JsonNode.Parse(await created.Content.ReadAsStringAsync())!["id"]!.GetValue<string>();
        (await client.PutAsJsonAsync($"/api/v4/glucose/sensor/{id}", At(2))).StatusCode.Should().Be(HttpStatusCode.OK);
        JsonNode.Parse(await client.GetStringAsync("/api/v4/glucose/sensor"))!["data"]!.AsArray()
            .Select(r => r!["mgdl"]!.GetValue<double>()).Should().Equal(125, 125);
    }

    [Fact]
    public async Task ACancelOfATempBasalNeedsNoRate()
    {
        var now = DateTimeOffset.UtcNow;
        var batch = new JsonArray(
            new JsonObject { ["timestamp"] = now.AddMinutes(-20).ToString("O"), ["rate"] = 1.5, ["durationMinutes"] = 60 },
            new JsonObject { ["timestamp"] = now.AddMinutes(-5).ToString("O"), ["isCancel"] = true });

        var response = await AuthenticatedClient.PostAsJsonAsync("/api/v4/insulin/temp-basals/bulk", batch);

        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        JsonNode.Parse(await AuthenticatedClient.GetStringAsync("/api/v4/insulin/temp-basals"))!["data"]!.AsArray()
            .Should().ContainSingle().Which!["rate"]!.GetValue<double>().Should().Be(1.5);
    }
}
