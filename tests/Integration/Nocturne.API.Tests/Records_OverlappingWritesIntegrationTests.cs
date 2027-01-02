// Target project: tests/Integration/Nocturne.API.Tests
using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Nocturne.API.Tests.Integration.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>Writes that overlap, each repeated so that some round meets the window. A failure proves the race; a pass does not disprove it.</summary>
[Collection(ApiIntegrationShards.Seven)]
[Trait("Category", "Integration")]
public class Records_OverlappingWritesIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const int Rounds = 15;

    private readonly DateTimeOffset _at = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.AddHours(-5).ToUnixTimeSeconds());

    private static string Iso(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");

    private async Task<List<JsonNode>> TreatmentsAsync() =>
        [.. JsonNode.Parse(await AuthenticatedClient.GetStringAsync("/api/v1/treatments.json?count=1000"))!.AsArray().Select(t => t!)];

    /// <summary>A dose the app sends again while the first send is under way. viaSocket false is the control: v1 gives it an id made of its content.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_dose_sent_again_while_the_first_is_under_way_is_stored_once(bool viaSocket)
    {
        for (var round = 0; round < Rounds; round++)
        {
            var dose = new JsonObject
            {
                ["eventType"] = "Correction Bolus", ["insulin"] = 5.0, ["enteredBy"] = "openaps://AndroidAPS",
                ["created_at"] = Iso(_at.AddMinutes(10 * round)), ["NSCLIENT_ID"] = (1_700_000_000_000 + round).ToString(),
            };
            await Task.WhenAll(Enumerable.Range(0, 4).Select(async _ =>
            {
                using var response = viaSocket
                    ? await AuthenticatedClient.PostAsJsonAsync("/api/v4/legacy-socket", new JsonObject
                    {
                        ["event"] = "dbAdd", ["authorized"] = true,
                        ["message"] = new JsonObject { ["collection"] = "treatments", ["data"] = dose.DeepClone() },
                    })
                    : await AuthenticatedClient.PostAsJsonAsync("/api/v1/treatments", dose.DeepClone());
                output.WriteLine($"{round}: {(int)response.StatusCode}");
            }));
        }

        (await TreatmentsAsync()).Sum(t => t["insulin"]?.GetValue<double>() ?? 0).Should().Be(5.0 * Rounds);
    }

    /// <summary>NIGHTSCOUT-COMPAT: Nightscout's v3 PATCH is a $set of the sent fields, so the two do not meet.</summary>
    [Fact]
    public async Task Two_overlapping_patches_of_other_fields_are_both_kept()
    {
        var lost = new List<string>();
        for (var round = 0; round < Rounds; round++)
        {
            using var created = await AuthenticatedClient.PostAsJsonAsync("/api/v3/treatments", new JsonObject
            {
                ["eventType"] = "Correction Bolus", ["insulin"] = 5.0, ["app"] = "AAPS", ["device"] = "phone",
                ["date"] = _at.AddMinutes(10 * round).ToUnixTimeMilliseconds(), ["identifier"] = Guid.NewGuid().ToString(),
            });
            var body = await created.Content.ReadAsStringAsync();
            created.StatusCode.Should().Be(HttpStatusCode.Created, body);
            var path = $"/api/v3/treatments/{JsonNode.Parse(body)!["identifier"]!.GetValue<string>()}";

            var answers = await Task.WhenAll(
                AuthenticatedClient.PatchAsJsonAsync(path, new { insulin = 3.0 }),
                AuthenticatedClient.PatchAsJsonAsync(path, new { notes = "edited" }));
            if (answers.Any(a => a.StatusCode != HttpStatusCode.OK))
                continue;

            var stored = JsonNode.Parse(await AuthenticatedClient.GetStringAsync(path))!["result"]!;
            if (stored["insulin"]!.GetValue<double>() != 3.0 || stored["notes"]?.GetValue<string>() != "edited")
                lost.Add($"{round}: {stored.ToJsonString()}");
        }

        lost.Should().BeEmpty("both patches were answered 200");
    }

    /// <summary>The schedules of one document are one whole: a mix of two documents is a profile no one entered.</summary>
    [Fact]
    public async Task Two_overlapping_saves_of_a_profile_leave_one_of_them_whole()
    {
        const string id = "5f8d0c1e8a7b4c3d9e5f0a01";
        JsonObject Document(double basal, double sens) => new()
        {
            ["_id"] = id, ["defaultProfile"] = "Day", ["startDate"] = Iso(_at),
            ["store"] = new JsonObject
            {
                ["Day"] = new JsonObject
                {
                    ["dia"] = 5, ["units"] = "mg/dl", ["timezone"] = "UTC",
                    ["basal"] = At(basal), ["carbratio"] = At(10), ["sens"] = At(sens),
                    ["target_low"] = At(80), ["target_high"] = At(120),
                },
            },
        };
        static JsonArray At(double value) => [new JsonObject { ["time"] = "00:00", ["value"] = value, ["timeAsSeconds"] = 0 }];

        (await AuthenticatedClient.PostAsJsonAsync("/api/v1/profile", Document(1.0, 50))).EnsureSuccessStatusCode();
        var mixed = new List<string>();
        for (var round = 0; round < 2 * Rounds; round++)
        {
            await Task.WhenAll(
                AuthenticatedClient.PutAsJsonAsync("/api/v1/profile", Document(0.5, 90)),
                AuthenticatedClient.PutAsJsonAsync("/api/v1/profile", Document(2.0, 30)));
            var day = JsonNode.Parse(await AuthenticatedClient.GetStringAsync("/api/v1/profile?count=10"))!.AsArray()
                .Single(p => p!["_id"]!.GetValue<string>() == id)!["store"]!["Day"]!;
            var (basal, sens) = (double.Parse(day["basal"]![0]!["value"]!.ToString(), System.Globalization.CultureInfo.InvariantCulture),
                double.Parse(day["sens"]![0]!["value"]!.ToString(), System.Globalization.CultureInfo.InvariantCulture));
            if ((basal, sens) is not ((0.5, 90) or (2.0, 30)))
                mixed.Add($"{round}: basal {basal}, sens {sens}");
        }

        mixed.Should().BeEmpty();
    }
}
