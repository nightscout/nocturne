using System.Net.Http.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Models;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// Two edits of one document that name different fields, the second one sent before each statement of the first in
/// turn.
/// </summary>
/// <remarks>NIGHTSCOUT-COMPAT: a v3 PATCH and a <c>dbUpdate</c> are each a <c>$set</c> of the sent fields, so the two do not meet.</remarks>
[Collection(ApiIntegrationShards.Seven)]
[Trait("Category", "Integration")]
public class OverlappingEditsIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private readonly DateTimeOffset _at = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.AddHours(-20).ToUnixTimeSeconds());

    private const string Dose = """{"eventType":"Correction Bolus","insulin":5}""";
    private const string Meal = """{"eventType":"Meal Bolus","insulin":5,"carbs":40}""";
    private const string Reading = """{"type":"sgv","sgv":120,"direction":"Flat"}""";
    private const string Pizza = """{"type":"food","name":"Pizza","carbs":30,"portion":1,"unit":"g"}""";
    private const string Status = """{"uploader":{"battery":80},"pump":{"reservoir":95,"manufacturer":"Tandem","model":"X2"}}""";

    private const string Therapy = """
        {"defaultProfile":"Day","units":"mg/dl","store":{"Day":{"dia":5,"units":"mg/dl","timezone":"UTC",
        "basal":[{"time":"00:00","value":1,"timeAsSeconds":0}],"carbratio":[{"time":"00:00","value":10,"timeAsSeconds":0}],
        "sens":[{"time":"00:00","value":50,"timeAsSeconds":0}],"target_low":[{"time":"00:00","value":80,"timeAsSeconds":0}],
        "target_high":[{"time":"00:00","value":120,"timeAsSeconds":0}]}}}
        """;

    public static TheoryData<string, string, string, string> Edits => new()
    {
        { "treatments", Dose, """{"insulin":3}""", """{"notes":"edited"}""" },
        { "treatments", Dose, """{"notes":"edited"}""", """{"carbs":20}""" },
        { "treatments", Meal, """{"carbs":20}""", """{"insulin":3}""" },
        { "entries", Reading, """{"sgv":150}""", """{"direction":"SingleUp"}""" },
        { "food", Pizza, """{"name":"Pie"}""", """{"carbs":45}""" },
        { "devicestatus", Status, """{"uploader":{"battery":70}}""", """{"pump":{"reservoir":50,"manufacturer":"Tandem","model":"X2"}}""" },
        { "profile", Therapy, """{"shelf":1}""", """{"rack":2}""" },
        { "settings", """{"color":"red","size":1}""", """{"color":"blue"}""", """{"size":2}""" },
    };

    [Theory]
    [MemberData(nameof(Edits))]
    public Task Two_overlapping_v3_patches_of_other_fields_are_both_kept(string collection, string document, string first, string second) =>
        MeetsAsync(collection, document, first, second, PatchAsync, PatchAsync);

    [Theory]
    [InlineData("treatments", Dose, """{"notes":"edited"}""", """{"insulin":3}""")]
    [InlineData("entries", Reading, """{"sgv":150}""", """{"direction":"SingleUp"}""")]
    [InlineData("food", Pizza, """{"name":"Pie"}""", """{"carbs":45}""")]
    [InlineData("devicestatus", Status, """{"uploader":{"battery":70}}""", """{"pump":{"reservoir":50,"manufacturer":"Tandem","model":"X2"}}""")]
    public Task A_patch_that_overlaps_a_socket_update_of_another_field_is_kept_with_it(
        string collection, string document, string first, string second) =>
        MeetsAsync(collection, document, first, second, UpdateAsync, PatchAsync);

    /// <summary>A write from outside the legacy API, as a correction a connector pulls or an edit in the app is.</summary>
    [Fact]
    public async Task A_dose_corrected_during_a_patch_of_its_notes_keeps_the_correction()
    {
        async Task CorrectAsync(string _, string id, JsonObject fields)
        {
            var stored = JsonNode.Parse(await AuthenticatedClient.GetStringAsync("/api/v4/insulin/boluses?limit=1&sort=timestamp_desc"))!["data"]![0]!;
            using var answer = await AuthenticatedClient.PutAsJsonAsync($"/api/v4/insulin/boluses/{stored["id"]}", new JsonObject
            {
                ["timestamp"] = stored["timestamp"]!.DeepClone(), ["insulin"] = fields["insulin"]!.DeepClone(),
            });
            answer.IsSuccessStatusCode.Should().BeTrue(await answer.Content.ReadAsStringAsync());
        }

        await MeetsAsync("treatments", Dose, """{"notes":"edited"}""", """{"insulin":3}""", PatchAsync, CorrectAsync);
    }

    private async Task MeetsAsync(
        string collection, string document, string first, string second,
        Func<string, string, JsonObject, Task> sendFirst, Func<string, string, JsonObject, Task> sendSecond)
    {
        var hook = Fixture.Services.GetRequiredService<StatementHook>();
        var expected = JsonNode.Parse(first)!.AsObject();
        foreach (var (name, value) in JsonNode.Parse(second)!.AsObject())
            expected[name] = value!.DeepClone();

        var lost = new List<string>();
        // An edit loses the other in a run of statements, each run longer than this.
        var step = collection switch { "treatments" => 9, "entries" => 1, _ => 2 };
        var statement = 0;
        for (var met = true; met; statement += step)
        {
            var id = await CreateAsync(collection, document, statement);
            met = await hook.MeetAsync(
                statement,
                () => sendFirst(collection, id, JsonNode.Parse(first)!.AsObject()),
                () => sendSecond(collection, id, JsonNode.Parse(second)!.AsObject()));
            if (!met)
                break;

            var stored = JsonNode.Parse(await AuthenticatedClient.GetStringAsync($"/api/v3/{collection}/{id}"))!["result"]!;
            lost.AddRange(expected.Where(field => !Holds(stored[field.Key], field.Value!))
                .Select(field => $"{statement}: {field.Key} is {stored[field.Key]?.ToJsonString() ?? "gone"}"));
        }

        Output.WriteLine($"{statement} statements met");
        statement.Should().BeGreaterThan(3);
        lost.Should().BeEmpty("both edits were answered as made");
    }

    private static bool Holds(JsonNode? stored, JsonNode expected) => expected is JsonObject fields
        ? stored is JsonObject inner && fields.All(field => Holds(inner[field.Key], field.Value!))
        : stored is not null && stored.ToString() == expected.ToString();

    private async Task<string> CreateAsync(string collection, string document, int number)
    {
        var body = JsonNode.Parse(document)!.AsObject();
        var at = _at.AddMinutes(10 * number);
        var id = MongoObjectId.NewObjectId();
        body["identifier"] = id;
        body["app"] = "AAPS";
        body["device"] = "phone";
        body["date"] = at.ToUnixTimeMilliseconds();
        body["created_at"] = at.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
        if (collection == "profile")
            body["startDate"] = body["created_at"]!.DeepClone();
        if (collection == "food")
            body["name"] = $"{body["name"]} {number}";

        using var created = await AuthenticatedClient.PostAsJsonAsync($"/api/v3/{collection}", body);
        var answer = await created.Content.ReadAsStringAsync();
        created.IsSuccessStatusCode.Should().BeTrue(answer);
        return JsonNode.Parse(answer)!["identifier"]!.GetValue<string>();
    }

    private async Task PatchAsync(string collection, string id, JsonObject fields)
    {
        using var answer = await AuthenticatedClient.PatchAsJsonAsync($"/api/v3/{collection}/{id}", fields);
        answer.IsSuccessStatusCode.Should().BeTrue(await answer.Content.ReadAsStringAsync());
    }

    private async Task UpdateAsync(string collection, string id, JsonObject fields)
    {
        using var answer = await AuthenticatedClient.PostAsJsonAsync("/api/v4/legacy-socket", new JsonObject
        {
            ["event"] = "dbUpdate",
            ["authorized"] = true,
            ["message"] = new JsonObject { ["collection"] = collection, ["_id"] = id, ["data"] = fields },
        });
        var body = await answer.Content.ReadAsStringAsync();
        answer.IsSuccessStatusCode.Should().BeTrue(body);
        JsonNode.Parse(body)!["result"]!.GetValue<string>().Should().Be("success");
    }
}
