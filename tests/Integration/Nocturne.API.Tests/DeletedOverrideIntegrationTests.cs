using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Models;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// An override or a temporary target a person deleted stays deleted when the app that sent it sends it again, as the
/// same treatment or as the override its next device status reports.
/// </summary>
[Collection(ApiIntegrationShards.Three)]
[Trait("Category", "Integration")]
public class DeletedOverrideIntegrationTests : ApiIntegrationTestBase
{
    private readonly DateTime _t0 = RecordTime.AtMillisecond(DateTime.UtcNow.AddHours(-30));

    public DeletedOverrideIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
        : base(fixture, output) { }

    [Theory]
    [InlineData("overrides", """{"eventType":"Temporary Override","reason":"Jogging","insulinNeedsScaleFactor":0.8,"durationType":"indefinite","enteredBy":"Loop"}""")]
    [InlineData("overrides", """{"eventType":"Temporary Override","reason":"Jogging","insulinNeedsScaleFactor":0.8,"duration":4000,"enteredBy":"Loop"}""")]
    [InlineData("overrides", """{"eventType":"Exercise","notes":"Running","duration":4000,"enteredBy":"Trio"}""", false)]
    [InlineData("temporary-targets", """{"eventType":"Temporary Target","reason":"Eating Soon","targetTop":80,"targetBottom":80,"units":"mg/dl","duration":4000,"enteredBy":"AndroidAPS"}""")]
    public async Task A_deleted_treatment_span_stays_deleted_when_it_is_sent_again(string list, string sent, bool withId = true)
    {
        var treatment = JsonNode.Parse(sent)!.AsObject();
        if (withId)
            treatment["_id"] = "65a1b2c3d4e5f60718293a4b";
        treatment["created_at"] = Iso(0);
        await PostAsync(AuthenticatedClient, "/api/v1/treatments", treatment);
        await DeleteOnlyAsync(list);

        await PostAsync(AuthenticatedClient, "/api/v1/treatments", treatment);

        (await ListAsync(list)).Should().BeEmpty();
    }

    /// <summary>Trio ends a run by posting it again with no id and the length it had, which makes it another record.</summary>
    [Fact]
    public async Task The_run_Trio_posts_when_it_ends_a_deleted_override_is_listed_as_ended()
    {
        JsonObject Run(int duration) => new()
        {
            ["eventType"] = "Exercise", ["notes"] = "Running", ["enteredBy"] = "Trio", ["created_at"] = Iso(0), ["duration"] = duration,
        };
        await PostAsync(AuthenticatedClient, "/api/v1/treatments", Run(4000));
        await DeleteOnlyAsync("overrides");

        await PostAsync(AuthenticatedClient, "/api/v1/treatments", Run(25));

        (await ListAsync("overrides")).Should().ContainSingle().Which!["endMills"]!.GetValue<long>().Should().Be(Mills(25));
    }

    [Fact]
    public async Task A_canceled_target_is_listed_in_the_log_with_the_end_it_ran_to_and_its_cancel_is_not()
    {
        JsonObject Target(string type, int at, int duration) => new()
        {
            ["eventType"] = type, ["created_at"] = Iso(at), ["duration"] = duration, ["enteredBy"] = "AndroidAPS",
            ["targetTop"] = 80, ["targetBottom"] = 80, ["units"] = "mg/dl",
        };
        await PostAsync(AuthenticatedClient, "/api/v1/treatments", Target("Temporary Target", 0, 240));
        await PostAsync(AuthenticatedClient, "/api/v1/treatments", Target("Temporary Target Cancel", 10, 0));

        async Task<JsonArray> RanAsync(int from, int to) => (await AuthenticatedClient.GetFromJsonAsync<JsonArray>(
            $"/api/v4/state-spans/temporary-targets/ran?from={Iso(from)}&to={Iso(to)}&limit=10000"))!;

        (await RanAsync(-60, 5)).Should().ContainSingle().Which!["endMills"]!.GetValue<long>().Should().Be(Mills(10));
        (await RanAsync(60, 120)).Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_deleted_status_override_stays_deleted_while_the_app_reports_it(bool historyClamped)
    {
        await PostAsync(AuthenticatedClient, "/api/v1/devicestatus", Status(0, "Jogging"));
        await PostAsync(AuthenticatedClient, "/api/v1/devicestatus", Status(5, "Jogging"));
        await DeleteOnlyAsync("overrides");

        using var clamped = historyClamped ? await CreateHistoryClampedClientAsync("Clamped Uploader") : null;
        var uploader = clamped ?? AuthenticatedClient;
        await PostAsync(uploader, "/api/v1/devicestatus", Status(29 * 60, "Jogging"));
        (await ListAsync("overrides")).Should().BeEmpty();

        await PostAsync(uploader, "/api/v1/devicestatus", Status(29 * 60 + 5, null));
        await PostAsync(uploader, "/api/v1/devicestatus", Status(29 * 60 + 10, "Jogging"));
        (await ListAsync("overrides")).Should().ContainSingle()
            .Which!["startMills"]!.GetValue<long>().Should().Be(Mills(29 * 60 + 10));
    }

    private string Iso(int minutes) => _t0.AddMinutes(minutes).ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'");

    private long Mills(int minutes) => new DateTimeOffset(_t0.AddMinutes(minutes)).ToUnixTimeMilliseconds();

    private JsonObject Status(int minutes, string? overrideName) => new()
    {
        ["device"] = "loop://iPhone",
        ["created_at"] = Iso(minutes),
        ["loop"] = new JsonObject { ["timestamp"] = Iso(minutes), ["name"] = "Loop", ["version"] = "3.4" },
        ["override"] = overrideName is null
            ? new JsonObject { ["active"] = false, ["timestamp"] = Iso(minutes) }
            : new JsonObject { ["active"] = true, ["timestamp"] = Iso(minutes), ["name"] = overrideName, ["multiplier"] = 0.8 },
    };

    private static async Task PostAsync(HttpClient client, string path, JsonObject document)
    {
        var response = await client.PostAsJsonAsync(path, new JsonArray(document.DeepClone()));
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
    }

    private async Task<JsonArray> ListAsync(string list) =>
        (await AuthenticatedClient.GetFromJsonAsync<JsonObject>($"/api/v4/state-spans/{list}"))!["data"]!.AsArray();

    private async Task DeleteOnlyAsync(string list)
    {
        var id = (await ListAsync(list)).Should().ContainSingle().Which!["id"]!.GetValue<string>();
        (await AuthenticatedClient.DeleteAsync($"/api/v4/state-spans/{id}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
    }
}
