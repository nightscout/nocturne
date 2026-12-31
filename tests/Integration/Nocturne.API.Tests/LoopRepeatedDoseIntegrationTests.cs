using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Nocturne.API.Services.Migration;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.API.Tests.Integration.Migration;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>Two Loop uploads of one size seconds apart, from the document to what a person and a v1 client read.</summary>
[Collection(ApiIntegrationShards.Four)]
[Trait("Category", "Integration")]
public class LoopRepeatedDoseIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private readonly DateTimeOffset _at = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.AddHours(-2).ToUnixTimeSeconds());

    private JsonArray Doses(double insulin, int secondsApart, bool withSyncIds, string enteredBy)
    {
        JsonObject Dose(int number, int secondsLater)
        {
            var dose = new JsonObject
            {
                ["_id"] = $"65f0000000000000000000b{number}",
                ["eventType"] = "Correction Bolus",
                ["insulin"] = insulin,
                ["enteredBy"] = enteredBy,
                ["created_at"] = _at.AddSeconds(secondsLater).ToString("yyyy-MM-ddTHH:mm:ssZ"),
            };
            if (withSyncIds)
                dose["syncIdentifier"] = $"dose-{number}";
            return dose;
        }

        return [Dose(1, 0), Dose(2, secondsApart)];
    }

    [Theory]
    [InlineData(false, 5, 3, false, "loop://iPhone", 1)]
    [InlineData(false, 0.1, 20, false, "loop://iPhone", 2)]
    [InlineData(false, 5, 3, true, "loop://iPhone", 2)]
    [InlineData(false, 5, 3, false, "Careportal", 2)]
    [InlineData(true, 5, 3, false, "loop://iPhone", 1)]
    [InlineData(true, 0.1, 20, false, "loop://iPhone", 2)]
    [InlineData(true, 5, 3, true, "loop://iPhone", 2)]
    [InlineData(true, 5, 3, false, "Careportal", 2)]
    public async Task EqualDosesSecondsApart_ReadBackAsWhatAPumpCouldHaveGiven(
        bool imported, double insulin, int secondsApart, bool withSyncIds, string enteredBy, int doses)
    {
        var sent = Doses(insulin, secondsApart, withSyncIds, enteredBy);
        if (imported)
            await ImportAsync(sent);
        else
            (await AuthenticatedClient.PostAsJsonAsync("/api/v1/treatments", sent)).EnsureSuccessStatusCode();

        (await ReadAsync("/api/v4/insulin/boluses"))["data"]!.AsArray()
            .Select(row => row!["insulin"]!.GetValue<double>()).Should().Equal(Enumerable.Repeat(insulin, doses));
        (await ReadAsync("/api/v1/treatments.json?count=10")).AsArray()
            .Select(row => row!["insulin"]!.GetValue<double>()).Should().Equal(Enumerable.Repeat(insulin, doses));
    }

    [Fact]
    public async Task AHiddenCopyLoopCorrectsToAnotherDose_Counts()
    {
        var sent = Doses(5, 3, withSyncIds: false, "loop://iPhone");
        (await AuthenticatedClient.PostAsJsonAsync("/api/v1/treatments", sent)).EnsureSuccessStatusCode();
        sent[1]!["insulin"] = 3;

        (await AuthenticatedClient.PostAsJsonAsync("/api/v1/treatments", sent)).EnsureSuccessStatusCode();

        (await ReadAsync("/api/v4/insulin/boluses"))["data"]!.AsArray()
            .Select(row => row!["insulin"]!.GetValue<double>()).Should().BeEquivalentTo([5.0, 3.0]);
    }

    private async Task<JsonNode> ReadAsync(string path) => JsonNode.Parse(await AuthenticatedClient.GetStringAsync(path))!;

    private async Task ImportAsync(JsonArray treatments)
    {
        await using var source = await FakeNightscout.StartAsync(new Dictionary<string, Func<HttpContext, Task<string>>>
        {
            ["/api/v1/treatments.json"] = FakeNightscout.Body(() => treatments.ToJsonString()),
        });
        var start = await AuthenticatedClient.PostAsJsonAsync("/api/v4/migration/start", new StartMigrationRequest
        {
            Mode = MigrationMode.Api,
            NightscoutUrl = source.Url,
            Collections = ["treatments"],
        });
        start.StatusCode.Should().Be(HttpStatusCode.Accepted, await start.Content.ReadAsStringAsync());
        await MigrationJobPump.RunAsync(Fixture);
    }
}
