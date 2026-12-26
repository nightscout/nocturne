using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Nocturne.API.Tests.Integration.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>A dose, carbs or a BG check without its amount is refused, not stored as 0. A 0 that is stated is an amount.</summary>
[Collection(ApiIntegrationShards.Six)]
[Trait("Category", "Integration")]
public class V4AmountRequiredIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const string At = "\"timestamp\":\"2026-03-01T08:30:00Z\"";

    [Theory]
    [InlineData("insulin/boluses", "insulin")]
    [InlineData("nutrition/carbs", "carbs")]
    [InlineData("observations/bg-checks", "glucose")]
    public async Task ACreateOrAnUpdateWithoutTheAmount_IsRefused_AndTheStoredAmountStays(string route, string field)
    {
        using var client = CreateAuthenticatedClient();
        var list = $"/api/v4/{route}?from=2026-03-01T00:00:00Z&to=2026-03-02T00:00:00Z";

        foreach (var missing in (string[])[$"{{{At}}}", $"{{{At},\"{field}\":null}}"])
        {
            (await SendAsync(client, HttpMethod.Post, $"/api/v4/{route}", missing)).Status.Should().Be(HttpStatusCode.BadRequest);
            (await SendAsync(client, HttpMethod.Post, $"/api/v4/{route}/bulk", $"[{{{At},\"{field}\":4}},{missing}]"))
                .Status.Should().Be(HttpStatusCode.BadRequest);
        }

        (await ReadAsync(client, list)).GetProperty("data").GetArrayLength().Should().Be(0, "one refused record fails its whole request");

        var (status, created) = await SendAsync(client, HttpMethod.Post, $"/api/v4/{route}", $"{{{At},\"{field}\":4}}");
        status.Should().Be(HttpStatusCode.Created);
        var stored = $"/api/v4/{route}/{created.GetProperty("id").GetString()}";

        (await SendAsync(client, HttpMethod.Put, stored, $"{{{At}}}")).Status.Should().Be(HttpStatusCode.BadRequest);
        (await ReadAsync(client, stored)).GetProperty(field).GetDouble().Should().Be(4);

        (await SendAsync(client, HttpMethod.Put, stored, $"{{{At},\"{field}\":0}}")).Status.Should().Be(HttpStatusCode.OK);
        (await ReadAsync(client, stored)).GetProperty(field).GetDouble().Should().Be(0);
    }

    [Theory]
    [InlineData("\"insulin\":2", HttpStatusCode.BadRequest)]
    [InlineData("\"carbs\":30", HttpStatusCode.BadRequest)]
    [InlineData("\"insulin\":0,\"carbs\":30", HttpStatusCode.Created)]
    public async Task AMeal_StatesBothItsAmounts(string amounts, HttpStatusCode expected)
    {
        using var client = CreateAuthenticatedClient();

        (await SendAsync(client, HttpMethod.Post, "/api/v4/nutrition/meals", $"{{{At},{amounts}}}")).Status.Should().Be(expected);
    }

    private static async Task<(HttpStatusCode Status, JsonElement Body)> SendAsync(
        HttpClient client, HttpMethod method, string route, string json)
    {
        using var message = new HttpRequestMessage(method, route) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        using var response = await client.SendAsync(message);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, text.Length == 0 ? default : JsonDocument.Parse(text).RootElement);
    }

    private static async Task<JsonElement> ReadAsync(HttpClient client, string route) =>
        JsonDocument.Parse(await client.GetStringAsync(route)).RootElement;
}
