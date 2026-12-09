using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Nocturne.API.Tests.Integration.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// A v3 PATCH whose body the server cannot read answers 400 in the v3 error shape, as Nightscout
/// v15.0.9 does, for every collection that takes a merge patch.
/// </summary>
[Collection(ApiIntegrationShards.Three)]
[Trait("Category", "Integration")]
public class V3UnreadablePatchIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const string Settings = "/api/v3/settings/unreadable_patch";

    private static long NewDate() => DateTimeOffset.UtcNow.AddMinutes(-Random.Shared.Next(20, 100_000)).ToUnixTimeMilliseconds();

    public static TheoryData<string, string> UnreadableBodies => new()
    {
        { "treatments", "[]" },
        { "treatments", "null" },
        { "treatments", "5" },
        { "treatments", """{"insulin":"not a number"}""" },
        { "entries", "[]" },
        { "entries", "null" },
        { "entries", "5" },
        { "entries", """{"device":["not","a string"]}""" },
    };

    [Theory]
    [MemberData(nameof(UnreadableBodies))]
    public async Task An_unreadable_patch_answers_400_in_the_v3_shape(string collection, string body)
    {
        var id = await CreateAsync(collection);

        var response = await PatchAsync($"/api/v3/{collection}/{id}", body);

        await ExpectBadRequestAsync(response);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("5")]
    [InlineData("""{"app":["not","a string"]}""")]
    public async Task An_unreadable_settings_patch_answers_400_in_the_v3_shape(string body)
    {
        (await AuthenticatedClient.PutAsJsonAsync(Settings, new { date = NewDate(), app = "it", key = new { secret = "s" } }))
            .StatusCode.Should().Be(HttpStatusCode.Created);

        var response = await PatchAsync(Settings, body);

        await ExpectBadRequestAsync(response);
    }

    [Fact]
    public async Task A_readable_patch_still_applies()
    {
        var id = await CreateAsync("treatments");

        var response = await PatchAsync($"/api/v3/treatments/{id}", """{"notes":"patched"}""");

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var read = await AuthenticatedClient.GetAsync($"/api/v3/treatments/{id}");
        read.IsSuccessStatusCode.Should().BeTrue(await read.Content.ReadAsStringAsync());
        var treatment = (await read.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("result");
        treatment.GetProperty("notes").GetString().Should().Be("patched");
        treatment.GetProperty("eventType").GetString().Should().Be("Note");
    }

    private async Task<string> CreateAsync(string collection)
    {
        object document = collection == "entries"
            ? new { type = "sgv", sgv = 120, date = NewDate(), device = "it-patch", app = "it", utcOffset = 0 }
            : new { eventType = "Note", date = NewDate(), app = "it", utcOffset = 0, notes = "before" };
        var created = await AuthenticatedClient.PostAsJsonAsync($"/api/v3/{collection}", document);
        created.IsSuccessStatusCode.Should().BeTrue(await created.Content.ReadAsStringAsync());
        return (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("identifier").GetString()!;
    }

    private Task<HttpResponseMessage> PatchAsync(string url, string body) =>
        AuthenticatedClient.PatchAsync(url, new StringContent(body, Encoding.UTF8, "application/json"));

    private static async Task ExpectBadRequestAsync(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, text);
        var error = JsonDocument.Parse(text).RootElement;
        error.GetProperty("status").GetInt32().Should().Be(400, text);
        error.GetProperty("message").GetString().Should().NotBeNullOrEmpty(text);
    }
}
