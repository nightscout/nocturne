using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Nocturne.API.Tests.Integration.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>What an app or a person deletes is listed, and the listed id restores it.</summary>
[Collection(ApiIntegrationShards.Five)]
[Trait("Category", "Integration")]
public class DeletedTreatmentsIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private static readonly DateTimeOffset At = new(2036, 6, 1, 12, 0, 0, TimeSpan.Zero);

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.Clone();
    }

    private async Task<JsonElement[]> DeletedAsync(HttpClient client, string kind) =>
        [.. (await JsonAsync(await client.GetAsync($"/api/v4/treatment-log/deleted?kind={kind}")))
            .GetProperty("records").EnumerateArray()];

    [Theory]
    [InlineData("Carbs", "Carb Correction", "carbs", "/api/v4/nutrition/carbs/restore")]
    [InlineData("TempBasal", "Temp Basal", "tempBasal", "/api/v4/insulin/temp-basals/restore")]
    [InlineData("Override", "Temporary Override", "span", "/api/v4/state-spans/restore")]
    [InlineData("TemporaryTarget", "Temporary Target", "span", "/api/v4/state-spans/restore")]
    public async Task What_an_app_deleted_is_listed_and_its_id_restores_it(
        string kind, string eventType, string record, string restoreRoute)
    {
        var client = CreateAuthenticatedClient();
        var time = At.AddDays(kind.Length).ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
        var stored = await JsonAsync(await client.PostAsJsonAsync("/api/v1/treatments", new
        {
            eventType,
            created_at = time,
            enteredBy = "test",
            duration = 30,
            carbs = kind == "Carbs" ? 6 : (int?)null,
            absolute = kind == "TempBasal" ? 0.5 : (double?)null,
            targetTop = 140,
            targetBottom = 120,
            reason = "Exercise",
        }));
        var id = (stored.ValueKind == JsonValueKind.Array ? stored[0] : stored).GetProperty("_id").GetString();
        (await DeletedAsync(client, kind)).Should().BeEmpty();

        (await client.DeleteAsync($"/api/v1/treatments/{id}")).StatusCode.Should().Be(HttpStatusCode.OK);

        var deleted = (await DeletedAsync(client, kind)).Should().ContainSingle().Subject;
        deleted.GetProperty("kind").GetString().Should().Be(kind);
        deleted.GetProperty(record).ValueKind.Should().Be(JsonValueKind.Object);
        deleted.GetProperty("deletedBy").GetString().Should().Be("App");

        var restored = await JsonAsync(await client.PostAsJsonAsync(restoreRoute, new[] { deleted.GetProperty("id").GetString() }));

        restored.GetProperty("restored").GetArrayLength().Should().Be(1);
        restored.GetProperty("conflicts").GetArrayLength().Should().Be(0);
        (await DeletedAsync(client, kind)).Should().BeEmpty();
    }
}
