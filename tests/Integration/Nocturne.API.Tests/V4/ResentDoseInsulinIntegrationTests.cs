using System.Net.Http.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Nocturne.API.Tests.Integration.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration.V4;

/// <summary>
/// A dose sent again keeps the action time it was stored with when its insulin was changed or deleted since, for each
/// way a create finds the stored dose.
/// </summary>
[Collection(ApiIntegrationShards.Eight)]
[Trait("Category", "Integration")]
public class ResentDoseInsulinIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const string Boluses = "/api/v4/insulin/boluses";
    private const string Injections = "/api/v4/insulin/basal-injections";
    private const string Insulins = "/api/v4/patient-record/insulins";

    [Theory]
    [InlineData(Boluses, "single", true)]
    [InlineData(Boluses, "single", false)]
    [InlineData(Boluses, "bulk", true)]
    [InlineData(Boluses, "bulk", false)]
    [InlineData(Boluses, "repeat", true)]
    [InlineData(Boluses, "repeat", false)]
    [InlineData(Injections, "bulk", true)]
    [InlineData(Injections, "bulk", false)]
    [InlineData(Injections, "repeat", true)]
    [InlineData(Injections, "repeat", false)]
    public async Task A_dose_sent_again_keeps_its_stored_action_time(string route, string way, bool deleted)
    {
        JsonObject Insulin(double dia) => new()
        {
            ["name"] = "Test insulin",
            ["insulinCategory"] = "LongActing",
            ["role"] = "Both",
            ["dia"] = dia,
            ["peak"] = 55,
            ["curve"] = "rapid-acting",
            ["concentration"] = 100,
        };
        var insulin = await ReadAsync(await AuthenticatedClient.PostAsJsonAsync(Insulins, Insulin(5)));
        var insulinId = insulin["id"]!.GetValue<Guid>();
        var dose = new JsonObject
        {
            ["timestamp"] = DateTime.UtcNow.AddHours(-2),
            ["patientInsulinId"] = insulinId,
            [route == Boluses ? "insulin" : "units"] = 4.0,
        };
        if (way == "repeat")
        {
            dose["recordId"] = Guid.NewGuid();
        }
        else
        {
            dose["dataSource"] = "test-app";
            dose["syncIdentifier"] = $"sync-{Guid.NewGuid():N}";
        }
        var stored = await SendAsync(route, way, dose);
        stored["insulinContext"]!["dia"]!.GetValue<double>().Should().Be(5);

        (deleted
            ? await AuthenticatedClient.DeleteAsync($"{Insulins}/{insulinId}")
            : await AuthenticatedClient.PutAsJsonAsync($"{Insulins}/{insulinId}", Insulin(3))).EnsureSuccessStatusCode();
        dose[route == Boluses ? "insulin" : "units"] = 6.0;
        if (way == "repeat")
            dose["isRepeat"] = true;
        var again = await SendAsync(route, way, dose);

        again["id"]!.GetValue<Guid>().Should().Be(stored["id"]!.GetValue<Guid>());
        var read = await ReadAsync(await AuthenticatedClient.GetAsync($"{route}/{stored["id"]}"));
        read[route == Boluses ? "insulin" : "units"]!.GetValue<double>().Should().Be(6);
        read["insulinContext"]?["dia"]?.GetValue<double>().Should().Be(5);
        read["insulinContext"].Should().NotBeNull();
    }

    private async Task<JsonNode> SendAsync(string route, string way, JsonObject dose) => way == "bulk"
        ? (await ReadAsync(await AuthenticatedClient.PostAsJsonAsync($"{route}/bulk", new[] { dose }))).AsArray().Single()!
        : await ReadAsync(await AuthenticatedClient.PostAsJsonAsync(route, dose));

    private static async Task<JsonNode> ReadAsync(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        response.IsSuccessStatusCode.Should().BeTrue($"{(int)response.StatusCode}: {text}");
        return JsonNode.Parse(text)!;
    }
}
