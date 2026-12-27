using System.Net.Http.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Models;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>What a client of the classic socket is acked is what v1 reads then serve, by the id it was acked.</summary>
[Collection(ApiIntegrationShards.Seven)]
[Trait("Category", "Integration")]
public class ClassicSocketWriteIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private readonly DateTimeOffset _at = DateTimeOffset.UtcNow.AddMinutes(-20);

    private string At => _at.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");

    private async Task<JsonNode> SendAsync(string socketEvent, JsonObject message)
    {
        using var response = await AuthenticatedClient.PostAsJsonAsync("/api/v4/legacy-socket", new JsonObject
        {
            ["event"] = socketEvent, ["message"] = message, ["authorized"] = true,
        });
        var body = await response.Content.ReadAsStringAsync();
        response.IsSuccessStatusCode.Should().BeTrue(body);
        return JsonNode.Parse(body)!;
    }

    private Task<JsonNode> AddAsync(string collection, JsonObject data) =>
        SendAsync("dbAdd", new JsonObject { ["collection"] = collection, ["data"] = data });

    private async Task<string?> UpdateAsync(string collection, string id, string data) =>
        (await SendAsync("dbUpdate", new JsonObject
        {
            ["collection"] = collection, ["_id"] = id, ["data"] = JsonNode.Parse(data),
        }))["result"]?.GetValue<string>();

    private async Task<string?> RemoveAsync(string collection, string id) =>
        (await SendAsync("dbRemove", new JsonObject { ["collection"] = collection, ["_id"] = id }))["result"]?.GetValue<string>();

    private async Task<JsonArray> StoredAsync(string collection) =>
        JsonNode.Parse(await AuthenticatedClient.GetStringAsync($"/api/v1/{collection}.json?count=50"))!.AsArray();

    private static readonly string[] EventTypes =
    [
        "Note", "Exercise", "Site Change", "Sensor Start", "Announcement", "Question", "BG Check", "Carb Correction",
        "Correction Bolus", "Temp Basal", "Temporary Target", "Temporary Override", "Profile Switch", "My Own Type",
    ];

    public static TheoryData<string, string, bool> Changes()
    {
        var data = new TheoryData<string, string, bool>();
        foreach (var from in EventTypes)
            foreach (var to in EventTypes.Where(to => to != from))
                foreach (var ownId in new[] { false, true })
                    data.Add(from, to, ownId);
        return data;
    }

    private JsonObject Treatment(string eventType)
    {
        var data = new JsonObject { ["eventType"] = eventType, ["created_at"] = At, ["notes"] = "first" };
        switch (eventType)
        {
            case "BG Check": data["glucose"] = 100; data["glucoseType"] = "Finger"; data["units"] = "mg/dl"; break;
            case "Carb Correction": data["carbs"] = 10; break;
            case "Correction Bolus": data["insulin"] = 1; break;
            case "Temp Basal": data["absolute"] = 1; data["duration"] = 30; break;
            case "Temporary Target": data["targetTop"] = 120; data["targetBottom"] = 100; data["duration"] = 30; break;
            case "Temporary Override" or "Exercise": data["duration"] = 30; break;
            case "Profile Switch": data["profile"] = "Day"; data["duration"] = 0; break;
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(Changes))]
    public async Task ATreatment_KeepsItsIdWhenItsEventTypeChanges(string from, string to, bool ownId)
    {
        var data = Treatment(from);
        var sent = MongoObjectId.NewObjectId();
        if (ownId)
            data["_id"] = sent;
        var id = (await AddAsync("treatments", data))[0]!["_id"]!.GetValue<string>();
        if (ownId)
            id.Should().Be(sent);
        (await StoredAsync("treatments")).Should().ContainSingle().Which!["_id"]!.GetValue<string>().Should().Be(id);

        (await UpdateAsync("treatments", id, $$"""{"eventType":"{{to}}"}""")).Should().Be("success");
        var changed = (await StoredAsync("treatments")).Should().ContainSingle().Subject!;
        (changed["_id"]!.GetValue<string>(), changed["eventType"]!.GetValue<string>()).Should().Be((id, to));

        (await UpdateAsync("treatments", id, """{"notes":"second"}""")).Should().Be("success");
        changed = (await StoredAsync("treatments")).Should().ContainSingle().Subject!;
        (changed["_id"]!.GetValue<string>(), changed["notes"]?.GetValue<string>()).Should().Be((id, "second"));

        (await RemoveAsync("treatments", id)).Should().Be("success");
        (await StoredAsync("treatments")).Should().BeEmpty();
    }

    [Theory]
    [InlineData("""{"uploader":{"battery":50}}""")]
    [InlineData("""{"uploaderBattery":50}""")]
    [InlineData("""{"uploader":{"battery":50},"uploaderBattery":50}""")]
    [InlineData("""{"uploader":"phone"}""")]
    [InlineData("""{"pump":{"reservoir":50}}""")]
    public async Task AStatus_ServesTheBatteryItWasEditedTo(string shape)
    {
        var data = JsonNode.Parse(shape)!.AsObject();
        data["device"] = "phone";
        data["created_at"] = At;
        var id = (await AddAsync("devicestatus", data))[0]!["_id"]!.GetValue<string>();

        (await UpdateAsync("devicestatus", id, """{"uploaderBattery":12}""")).Should().Be("success");

        var stored = (await StoredAsync("devicestatus")).Should().ContainSingle().Subject!;
        (stored["_id"]!.GetValue<string>(), stored["uploaderBattery"]?.GetValue<int>()).Should().Be((id, 12));
        JsonNode.DeepEquals(stored["uploader"], data["uploader"]).Should().BeTrue(stored.ToJsonString());
    }

    [Theory]
    [InlineData("""{"$set":{"notes":"q"}}""")]
    [InlineData("""{"$set":{"notes":"q"},"notes":"w"}""")]
    [InlineData("""{"$inc":{"carbs":1}}""")]
    public async Task AnUpdateWithAnOperatorKey_IsRefusedWhole(string data)
    {
        var id = (await AddAsync("treatments", Treatment("Note")))[0]!["_id"]!.GetValue<string>();

        (await UpdateAsync("treatments", id, data)).Should().Be("Unable to process update");

        (await StoredAsync("treatments")).Should().ContainSingle().Which!["notes"]!.GetValue<string>().Should().Be("first");
    }

    [Theory]
    [InlineData("treatments", "notes")]
    [InlineData("entries", "device")]
    [InlineData("devicestatus", "device")]
    [InlineData("activity", "notes")]
    [InlineData("food", "name")]
    [InlineData("profile", "defaultProfile")]
    public async Task AnAdd_AcksTheTextItStored(string collection, string field)
    {
        var data = new JsonObject
        {
            ["created_at"] = At, ["date"] = _at.ToUnixTimeMilliseconds(), ["type"] = collection == "entries" ? "sgv" : "food",
            ["sgv"] = 120, ["eventType"] = "Note", ["startDate"] = At, ["carbs"] = 1,
        };
        data["custom"] = new JsonObject { ["deep"] = "<script>x</script><b>hi</b>" };
        data[field] = "<script>x</script><b>hi</b>";

        var acked = (await AddAsync(collection, data)).AsArray().Should().ContainSingle().Subject!;

        acked[field]!.GetValue<string>().Should().Be("<b>hi</b>");
        acked["custom"]!["deep"]!.GetValue<string>().Should().Be("<b>hi</b>");
    }

    [Theory]
    [InlineData("treatments")]
    [InlineData("entries")]
    [InlineData("devicestatus")]
    [InlineData("activity")]
    [InlineData("food")]
    [InlineData("profile")]
    public async Task ANumberAsIdOrTime_IsStored(string collection)
    {
        JsonObject Data() => new()
        {
            ["type"] = collection == "entries" ? "sgv" : "food", ["sgv"] = 120, ["date"] = _at.ToUnixTimeMilliseconds(),
            ["eventType"] = "Note", ["notes"] = "n", ["device"] = "d", ["name"] = "f", ["defaultProfile"] = "Day", ["startDate"] = At,
        };

        var byId = Data();
        byId["_id"] = 12345;
        byId["created_at"] = At;
        (await AddAsync(collection, byId)).AsArray().Should().ContainSingle($"{collection} by a number _id");
        var byTime = Data();
        byTime["startDate"] = _at.AddMinutes(-7).ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
        byTime["date"] = _at.AddMinutes(-7).ToUnixTimeMilliseconds();
        byTime["created_at"] = _at.AddMinutes(-7).ToUnixTimeMilliseconds();
        (await AddAsync(collection, byTime)).AsArray().Should().ContainSingle($"{collection} by a number created_at");
    }
}
