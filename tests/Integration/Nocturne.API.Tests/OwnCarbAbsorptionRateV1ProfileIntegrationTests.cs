using System.Net;
using System.Text.Json.Nodes;
using FluentAssertions;
using Nocturne.API.Tests.Integration.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// The carbs absorbed per hour a tenant sets outside the therapy profile never reaches a v1 profile read,
/// on real PostgreSQL.
/// </summary>
[Collection(ApiIntegrationShards.Seven)]
[Trait("Category", "Integration")]
public class OwnCarbAbsorptionRateV1ProfileIntegrationTests : ApiIntegrationTestBase
{
    public OwnCarbAbsorptionRateV1ProfileIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
        : base(fixture, output) { }

    private static object ProfileWithNoRate(DateTimeOffset startDate) => new
    {
        _id = "5f8d0c1e8a7b4c3d9e5f1901",
        defaultProfile = "Default",
        startDate = startDate.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
        mills = startDate.ToUnixTimeMilliseconds(),
        units = "mg/dl",
        store = new Dictionary<string, object>
        {
            ["Default"] = new
            {
                dia = 5,
                timezone = "UTC",
                units = "mg/dl",
                basal = new[] { new { time = "00:00", value = 0.8 } },
                carbratio = new[] { new { time = "00:00", value = 10.0 } },
                sens = new[] { new { time = "00:00", value = 45.0 } },
                target_low = new[] { new { time = "00:00", value = 100.0 } },
                target_high = new[] { new { time = "00:00", value = 120.0 } },
            },
        },
    };

    [Fact]
    public async Task TheTenantsOwnRate_IsNotServedAsCarbsHr_OnAV1ProfileRead()
    {
        var client = CreateAuthenticatedClient();
        (await client.PostAsJsonAsync("/api/v1/profile", ProfileWithNoRate(DateTimeOffset.UtcNow.AddDays(-1))))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.PutAsJsonAsync("/api/v4/patient-record/carb-absorption-rate", new { gramsPerHour = 25 }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetFromJsonAsync<JsonObject>("/api/v4/patient-record/carb-absorption-rate"))!["gramsPerHour"]!
            .GetValue<int>().Should().Be(25);

        var response = await client.GetAsync("/api/v1/profile");
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);

        var parsed = JsonNode.Parse(body)!;
        var documents = parsed is JsonObject wrapped && wrapped.ContainsKey("result") ? wrapped["result"]! : parsed;
        var document = documents.AsArray().Should().ContainSingle().Subject!.AsObject();
        document.ContainsKey("carbs_hr").Should().BeFalse();
        foreach (var (name, entry) in document["store"]!.AsObject())
            entry!.AsObject()["carbs_hr"]?.GetValue<double?>().Should().BeNull($"store {name} never set a rate");
    }
}
