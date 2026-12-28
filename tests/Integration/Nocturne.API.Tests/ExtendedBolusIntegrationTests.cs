using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Nocturne.API.Tests.Integration.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// How a dual bolus was given survives the store and an edit through v3, which serves neither its duration nor the
/// part given at once.
/// </summary>
[Collection(ApiIntegrationShards.Five)]
[Trait("Category", "Integration")]
public class ExtendedBolusIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    [Fact]
    public async Task A_v3_patch_of_the_amount_keeps_how_a_dual_bolus_was_given()
    {
        var created = await AuthenticatedClient.PostAsJsonAsync("/api/v4/insulin/boluses", new
        {
            timestamp = DateTimeOffset.UtcNow.AddHours(-1),
            insulin = 6.0,
            programmed = 6.0,
            bolusType = "Dual",
            duration = 240,
            immediateInsulin = 2.0,
        });
        var body = await created.Content.ReadAsStringAsync();
        created.IsSuccessStatusCode.Should().BeTrue(body);
        var id = JsonSerializer.Deserialize<JsonElement>(body).GetProperty("id").GetString();

        var patched = await AuthenticatedClient.PatchAsJsonAsync($"/api/v3/treatments/{id}", new { insulin = 5.5 });
        patched.IsSuccessStatusCode.Should().BeTrue(await patched.Content.ReadAsStringAsync());

        var stored = await AuthenticatedClient.GetFromJsonAsync<JsonElement>("/api/v4/insulin/boluses");
        var bolus = stored.GetProperty("data").EnumerateArray().Single();
        bolus.GetProperty("insulin").GetDouble().Should().Be(5.5);
        bolus.GetProperty("bolusType").GetString().Should().Be("Dual");
        bolus.GetProperty("duration").GetDouble().Should().Be(240);
        bolus.GetProperty("immediateInsulin").GetDouble().Should().Be(2);
    }

    [Fact]
    public async Task An_immediate_part_larger_than_the_bolus_is_refused()
    {
        var refused = await AuthenticatedClient.PostAsJsonAsync("/api/v4/insulin/boluses", new
        {
            timestamp = DateTimeOffset.UtcNow,
            insulin = 2.0,
            bolusType = "Dual",
            duration = 60,
            immediateInsulin = 3.0,
        });

        ((int)refused.StatusCode).Should().Be(400);
    }
}
