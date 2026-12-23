using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Nocturne.API.Tests.Integration.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>A treatment reads back from v1 and v3 with the fields it was sent with, as Nightscout 15.0.9 serves it.</summary>
[Collection(ApiIntegrationShards.Five)]
[Trait("Category", "Integration")]
public class TreatmentUploadedShapeIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private static readonly DateTimeOffset At = DateTimeOffset.UtcNow.AddHours(-2);

    private static string Iso(DateTimeOffset at) => at.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");

    private async Task<JsonObject> UploadAsync(string treatment)
    {
        var document = JsonNode.Parse(treatment)!.AsObject();
        document["created_at"] ??= Iso(At);
        var response = await AuthenticatedClient.PostAsJsonAsync("/api/v1/treatments", document);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsArray().Single()!.AsObject();
    }

    private async Task<JsonObject> ReadAsync(string version)
    {
        var body = JsonNode.Parse(await AuthenticatedClient.GetStringAsync($"/api/{version}/treatments"))!;
        return (body is JsonObject envelope ? envelope["result"]! : body).AsArray().Should().ContainSingle().Subject!.AsObject();
    }

    private static void Hold(JsonObject served, string sent)
    {
        foreach (var (name, value) in JsonNode.Parse(sent)!.AsObject())
            JsonNode.DeepEquals(served[name], value).Should().BeTrue($"{name} was sent as {value} and served as {served[name]}");
    }

    [Theory]
    [InlineData("""{"eventType":"Correction Bolus","type":"square","insulin":1.5,"duration":30}""")]
    [InlineData("""{"eventType":"Correction Bolus","type":"square","insulin":1.5,"duration":0.7}""")]
    [InlineData("""{"eventType":"Combo Bolus","insulin":1.2,"relative":0.8,"splitNow":60,"splitExt":40,"enteredinsulin":2,"duration":60}""")]
    [InlineData("""{"eventType":"Meal Bolus","type":"dual","insulin":4,"carbs":40,"duration":90}""")]
    [InlineData("""{"eventType":"Bolus Wizard","insulin":4,"carbs":40,"duration":90,"splitNow":70,"splitExt":30}""")]
    [InlineData("""{"eventType":"Note","notes":"n","duration":30}""")]
    [InlineData("""{"eventType":"Note","notes":"n","duration":4.5}""")]
    [InlineData("""{"eventType":"BG Check","glucose":100,"glucoseType":"Finger","units":"mg/dL"}""")]
    [InlineData("""{"eventType":"BG Check","glucose":100,"glucoseType":"Finger","units":"mg/dl"}""")]
    [InlineData("""{"eventType":"BG Check","glucose":5.5,"glucoseType":"Finger","units":"mmol/L"}""")]
    [InlineData("""{"eventType":"BG Check","glucose":5.5,"glucoseType":"Finger","units":"mmol"}""")]
    public async Task A_treatment_reads_back_as_sent(string sent)
    {
        Hold(await UploadAsync(sent), sent);

        Hold(await ReadAsync("v1"), sent);
        Hold(await ReadAsync("v3"), sent);
    }

    [Fact]
    public async Task A_bolus_given_over_a_time_has_no_basal_rate()
    {
        const string sent = """{"eventType":"Correction Bolus","type":"square","insulin":1.5,"duration":30}""";

        foreach (var served in new[] { await UploadAsync(sent), await ReadAsync("v1"), await ReadAsync("v3") })
        {
            served["rate"].Should().BeNull();
            served["absolute"].Should().BeNull();
            served["relative"].Should().BeNull();
        }
    }

    [Theory]
    [InlineData(90, 90)]
    [InlineData(null, 45)]
    public async Task A_v3_patch_changes_the_duration_it_names_and_keeps_one_it_does_not(int? patched, double expected)
    {
        var created = await UploadAsync("""{"eventType":"Correction Bolus","type":"square","insulin":1.5,"duration":45}""");
        var patch = new Dictionary<string, object> { ["insulin"] = 2.0 };
        if (patched is { } minutes)
            patch["duration"] = minutes;

        var response = await AuthenticatedClient.PatchAsJsonAsync($"/api/v3/treatments/{created["_id"]}", patch);
        response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync());

        (await ReadAsync("v1"))["duration"]!.GetValue<double>().Should().Be(expected);
        var stored = (await AuthenticatedClient.GetFromJsonAsync<JsonElement>("/api/v4/insulin/boluses")).GetProperty("data")[0];
        stored.GetProperty("duration").GetDouble().Should().Be(expected);
        stored.GetProperty("bolusType").GetString().Should().Be("Square");
    }

    [Fact]
    public async Task An_event_time_dates_the_treatment_and_is_not_kept()
    {
        var eventTime = At.AddHours(-3);
        var sent = $$"""{"eventType":"Note","notes":"earlier","created_at":"{{Iso(At)}}","eventTime":"{{Iso(eventTime)}}"}""";

        foreach (var served in new[] { await UploadAsync(sent), await ReadAsync("v1") })
        {
            served["created_at"]!.GetValue<string>().Should().Be(Iso(eventTime));
            served["eventTime"].Should().BeNull();
        }
    }

    [Fact]
    public async Task An_event_time_that_does_not_parse_leaves_the_treatment_at_its_own_time()
    {
        await UploadAsync($$"""{"eventType":"Note","notes":"n","created_at":"{{Iso(At)}}","eventTime":"soon"}""");

        (await ReadAsync("v1"))["created_at"]!.GetValue<string>().Should().Be(Iso(At));
    }
}
