using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Nocturne.API.Tests.Integration.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// AAPS's client-control pairing over the v3 settings collection, as Nightscout v15.0.9 serves it:
/// the phone writes a pairing secret, erases it with <c>DELETE ?permanent=true</c> and writes the
/// same identifier again. A plain delete keeps the document, which answers 410 and reaches the
/// history with <c>isValid: false</c>; a repeat delete answers 200.
/// </summary>
[Collection(ApiIntegrationShards.Three)]
[Trait("Category", "Integration")]
public class V3SettingsPairingIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const string Secret = "/api/v3/settings/aaps_clientcontrol_key_pairing";

    private static object Document(string secret) =>
        new { date = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), app = "AAPS", key = new { secret } };

    [Fact]
    public async Task A_pairing_secret_erased_with_permanent_true_is_written_again()
    {
        var client = CreateAuthenticatedClient();

        var first = await client.PutAsJsonAsync(Secret, Document("s1"));
        first.StatusCode.Should().Be(HttpStatusCode.Created, await first.Content.ReadAsStringAsync());

        var erased = await client.DeleteAsync($"{Secret}?permanent=true");
        erased.StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync(Secret)).StatusCode.Should().Be(HttpStatusCode.NotFound);

        var again = await client.PutAsJsonAsync(Secret, Document("s2"));
        again.StatusCode.Should().Be(HttpStatusCode.Created, await again.Content.ReadAsStringAsync());
        var read = await client.GetFromJsonAsync<JsonElement>(Secret);
        read.GetProperty("result").GetProperty("key").GetProperty("secret").GetString().Should().Be("s2");
    }

    [Fact]
    public async Task A_deleted_setting_answers_410_and_reaches_the_history_whole()
    {
        var client = CreateAuthenticatedClient();
        (await client.PutAsJsonAsync(Secret, Document("s1"))).StatusCode.Should().Be(HttpStatusCode.Created);

        (await client.DeleteAsync(Secret)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.DeleteAsync(Secret)).StatusCode.Should().Be(HttpStatusCode.OK, "a repeat delete is not a 404");

        (await client.GetAsync(Secret)).StatusCode.Should().Be(HttpStatusCode.Gone);
        (await client.PutAsJsonAsync(Secret, Document("s2"))).StatusCode.Should().Be(HttpStatusCode.Gone);
        (await client.PatchAsJsonAsync(Secret, new { app = "x" })).StatusCode.Should().Be(HttpStatusCode.Gone);

        var history = await client.GetAsync("/api/v3/settings/history/0");
        history.StatusCode.Should().Be(HttpStatusCode.OK);
        var deleted = (await history.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("result")
            .EnumerateArray().Should().ContainSingle().Subject;
        deleted.GetProperty("identifier").GetString().Should().Be("aaps_clientcontrol_key_pairing");
        deleted.GetProperty("isValid").GetBoolean().Should().BeFalse();
        deleted.GetProperty("key").GetProperty("secret").GetString().Should().Be("s1");
        history.Headers.ETag!.Tag.Should().Be($"\"{deleted.GetProperty("srvModified").GetInt64()}\"");
    }
}
