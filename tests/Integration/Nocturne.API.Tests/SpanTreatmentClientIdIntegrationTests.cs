using System.Net;
using System.Text.Json.Nodes;
using FluentAssertions;
using Nocturne.API.Tests.Integration.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// A v1 or v3 PUT of a treatment stored as a state span keeps the client id it omits, or sends null or
/// empty, as a PUT of a decomposed record does (<see cref="Nocturne.Core.Models.TreatmentClientId.KeepStored"/>).
/// </summary>
[Collection(ApiIntegrationShards.Two)]
[Trait("Category", "Integration")]
public class SpanTreatmentClientIdIntegrationTests : ApiIntegrationTestBase
{
    private const string ClientId = "0B6F7E4A-1C2D-4E3F-8A9B-0C1D2E3F4A5B";

    public SpanTreatmentClientIdIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
        : base(fixture, output) { }

    public static TheoryData<string, string, string> Puts()
    {
        var puts = new TheoryData<string, string, string>();
        foreach (var type in new[] { "Temporary Override", "Temporary Target" })
        {
            foreach (var version in new[] { "v1", "v3" })
            {
                foreach (var id in new[] { "omitted", "null", "empty" })
                    puts.Add(type, version, id);
            }
        }
        return puts;
    }

    private static JsonObject Span(string type, string createdAt) => type == "Temporary Override"
        ? new JsonObject
        {
            ["eventType"] = type,
            ["created_at"] = createdAt,
            ["enteredBy"] = "Trio",
            ["reason"] = "Running",
            ["duration"] = 60,
            ["targetTop"] = 140,
            ["targetBottom"] = 120,
        }
        : new JsonObject
        {
            ["eventType"] = type,
            ["created_at"] = createdAt,
            ["enteredBy"] = "Trio",
            ["reason"] = "Activity",
            ["duration"] = 45,
            ["targetTop"] = 8.0,
            ["targetBottom"] = 8.0,
            ["units"] = "mmol",
        };

    [Theory]
    [MemberData(nameof(Puts))]
    public async Task Put_ThatOmitsTheClientIdOrSendsItNullOrEmpty_KeepsTheStoredOne(string type, string version, string id)
    {
        var client = CreateAuthenticatedClient();
        var createdAt = DateTime.UtcNow.AddMinutes(-30).ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
        var upload = Span(type, createdAt);
        upload["id"] = ClientId;
        var post = await client.PostAsJsonAsync("/api/v1/treatments", new[] { upload });
        post.StatusCode.Should().Be(HttpStatusCode.OK, await post.Content.ReadAsStringAsync());
        var stored = await ServedAsync(client);
        ClientIdOf(stored).Should().Be(ClientId);

        var edit = Span(type, createdAt);
        edit["reason"] = "Edited";
        if (id != "omitted")
            edit["id"] = id == "empty" ? "" : null;
        HttpResponseMessage put;
        if (version == "v1")
        {
            edit["_id"] = stored["_id"]!.GetValue<string>();
            put = await client.PutAsJsonAsync("/api/v1/treatments", edit);
        }
        else
        {
            put = await client.PutAsJsonAsync($"/api/v3/treatments/{await IdentifierAsync(client)}", edit);
        }
        put.IsSuccessStatusCode.Should().BeTrue(await put.Content.ReadAsStringAsync());

        var served = await ServedAsync(client);
        served["reason"]!.GetValue<string>().Should().Be("Edited");
        ClientIdOf(served).Should().Be(ClientId);
    }

    private static string? ClientIdOf(JsonObject served) =>
        served["id"] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static async Task<string> IdentifierAsync(HttpClient client)
    {
        var response = await client.GetAsync("/api/v3/treatments");
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return JsonNode.Parse(await response.Content.ReadAsStringAsync())!["result"]!.AsArray()
            .Should().ContainSingle().Subject!["identifier"]!.GetValue<string>();
    }

    private async Task<JsonObject> ServedAsync(HttpClient client)
    {
        await SettleHistoryAsync();
        var response = await client.GetAsync("/api/v1/treatments");
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsArray()
            .Should().ContainSingle().Subject!.AsObject();
    }
}
