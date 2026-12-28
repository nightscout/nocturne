using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Nocturne.API.Tests.Integration.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// The treatment fields AAPS uploads over v3 and a following AAPS reads back (<c>TreatmentMapper.kt</c>), served as
/// they were sent.
/// </summary>
[Collection(ApiIntegrationShards.Three)]
[Trait("Category", "Integration")]
public class V3TreatmentReadBackIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private static readonly long At = DateTimeOffset.UtcNow.AddHours(-3).ToUnixTimeMilliseconds();

    [Theory]
    [InlineData("""{"eventType":"Carb Correction","carbs":30,"duration":120,"durationInMilliseconds":7200000}""")]
    [InlineData("""{"eventType":"Carb Correction","carbs":30,"duration":1,"durationInMilliseconds":90000}""")]
    [InlineData("""{"eventType":"Bolus Wizard","carbs":25,"glucose":130,"units":"mg/dl","glucoseType":"Manual","bolusCalculatorResult":"{\"carbs\":25}"}""")]
    [InlineData("""{"eventType":"Bolus Wizard","glucose":7.2,"units":"mmol","glucoseType":"Sensor","bolusCalculatorResult":"{}"}""")]
    [InlineData("""{"eventType":"Temp Basal","duration":30,"durationInMilliseconds":1800000,"absolute":2.5,"rate":2.5,"extendedEmulated":{"eventType":"Combo Bolus","enteredinsulin":0.8,"duration":30}}""")]
    [InlineData("""{"eventType":"Temp Basal","duration":4,"durationInMilliseconds":271500,"absolute":0.8,"rate":0.8}""")]
    [InlineData("""{"eventType":"Temporary Target","duration":4,"durationInMilliseconds":271500,"targetTop":120,"targetBottom":120,"units":"mg/dl"}""")]
    [InlineData("""{"eventType":"Exercise","duration":4,"durationInMilliseconds":271500}""")]
    [InlineData("""{"eventType":"Correction Bolus","insulin":0.3,"isSMB":true,"type":"SMB"}""")]
    public async Task A_treatment_reads_back_as_sent(string sent)
    {
        var id = await CreateAsync(sent);

        Hold(await ReadAsync($"/api/v3/treatments/{id}"), sent);
        Hold(await ReadAsync($"/api/v3/treatments?identifier={id}"), sent);
        Hold(await ReadAsync($"/api/v1/treatments/{id}"), sent);

        await PatchAsync(id, """{"enteredBy":"someone"}""");

        Hold(await ReadAsync($"/api/v3/treatments/{id}"), sent);
    }

    /// <summary>A client that knows only one of the two fields must not leave the other saying the length it replaced.</summary>
    [Theory]
    [InlineData("""{"eventType":"Temp Basal","absolute":0.8,"duration":30,"durationInMilliseconds":1800000}""")]
    [InlineData("""{"eventType":"Temporary Target","targetTop":120,"targetBottom":120,"duration":30,"durationInMilliseconds":1800000}""")]
    [InlineData("""{"eventType":"Exercise","duration":30,"durationInMilliseconds":1800000}""")]
    [InlineData("""{"eventType":"Carb Correction","carbs":30,"duration":30,"durationInMilliseconds":1800000}""")]
    [InlineData("""{"eventType":"Profile Switch","profile":"Day","duration":30,"durationInMilliseconds":1800000}""")]
    public async Task An_edit_of_one_length_moves_the_other(string sent)
    {
        var id = await CreateAsync(sent);

        await PatchAsync(id, """{"duration":10}""");
        var shorter = await ReadAsync($"/api/v3/treatments/{id}");
        shorter["duration"]!.GetValue<double>().Should().Be(10);
        shorter["durationInMilliseconds"]!.GetValue<long>().Should().Be(600_000);

        await PatchAsync(id, """{"durationInMilliseconds":1200000}""");
        Hold(await ReadAsync($"/api/v3/treatments/{id}"), """{"duration":20,"durationInMilliseconds":1200000}""");
    }

    /// <summary>The treatment report of Nightscout changes <c>duration</c> and sends the rest back as it read it.</summary>
    [Theory]
    [InlineData("""{"eventType":"Temp Basal","absolute":0.8,"duration":30,"durationInMilliseconds":1800000}""")]
    [InlineData("""{"eventType":"Temporary Target","targetTop":120,"targetBottom":120,"duration":30,"durationInMilliseconds":1800000}""")]
    [InlineData("""{"eventType":"Carb Correction","carbs":30,"duration":30,"durationInMilliseconds":1800000}""")]
    public async Task A_v1_put_of_what_was_read_with_another_duration_has_that_duration(string sent)
    {
        var id = await CreateAsync(sent);
        var read = await ReadAsync($"/api/v1/treatments/{id}");
        read["duration"] = 60;

        var replaced = await AuthenticatedClient.PutAsJsonAsync("/api/v1/treatments", read);

        replaced.StatusCode.Should().Be(HttpStatusCode.OK, await replaced.Content.ReadAsStringAsync());
        Hold(await ReadAsync($"/api/v3/treatments/{id}"), """{"duration":60,"durationInMilliseconds":3600000}""");
    }

    /// <summary>Nightscout's replace takes the milliseconds of a body whose two lengths differ, and has the minutes follow.</summary>
    [Theory]
    [InlineData("\"eventType\":\"Temp Basal\",\"absolute\":0.8")]
    [InlineData("\"eventType\":\"Temporary Target\",\"targetTop\":120,\"targetBottom\":120")]
    [InlineData("\"eventType\":\"Carb Correction\",\"carbs\":30")]
    public async Task A_replace_with_two_lengths_has_the_one_in_milliseconds(string own)
    {
        var id = await CreateAsync($$"""{{{own}},"duration":30,"durationInMilliseconds":1800000}""");

        var replaced = await AuthenticatedClient.PutAsJsonAsync(
            $"/api/v3/treatments/{id}",
            JsonNode.Parse($$"""{{{own}},"duration":30,"durationInMilliseconds":600000,"date":{{At}},"app":"AAPS","utcOffset":0}"""));

        replaced.StatusCode.Should().Be(HttpStatusCode.OK, await replaced.Content.ReadAsStringAsync());
        Hold(await ReadAsync($"/api/v3/treatments/{id}"), """{"duration":10,"durationInMilliseconds":600000}""");
    }

    private async Task<string> CreateAsync(string sent)
    {
        var document = JsonNode.Parse(sent)!.AsObject();
        document["date"] = At;
        document["app"] = "AAPS";
        document["utcOffset"] = 0;
        var created = await AuthenticatedClient.PostAsJsonAsync("/api/v3/treatments", document);
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        return JsonNode.Parse(await created.Content.ReadAsStringAsync())!["identifier"]!.GetValue<string>();
    }

    private async Task PatchAsync(string id, string patch)
    {
        var patched = await AuthenticatedClient.PatchAsJsonAsync($"/api/v3/treatments/{id}", JsonNode.Parse(patch));
        patched.StatusCode.Should().Be(HttpStatusCode.OK, await patched.Content.ReadAsStringAsync());
    }

    private async Task<JsonObject> ReadAsync(string url)
    {
        var body = JsonNode.Parse(await AuthenticatedClient.GetStringAsync(url))!;
        var result = body is JsonObject envelope && envelope.ContainsKey("result") ? envelope["result"]! : body;
        return (result is JsonArray rows ? rows.Should().ContainSingle().Subject! : result).AsObject();
    }

    private static void Hold(JsonObject served, string sent)
    {
        foreach (var (name, value) in JsonNode.Parse(sent)!.AsObject())
            JsonNode.DeepEquals(served[name], value).Should().BeTrue($"{name} was sent as {value} and served as {served[name] ?? "none"}");
    }
}
