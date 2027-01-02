using System.Net.Http.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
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
            ["event"] = socketEvent,
            ["message"] = message,
            ["authorized"] = true,
        });
        var body = await response.Content.ReadAsStringAsync();
        response.IsSuccessStatusCode.Should().BeTrue(body);
        return JsonNode.Parse(body)!;
    }

    private Task<JsonNode> AddAsync(string collection, JsonObject data) =>
        SendAsync("dbAdd", new JsonObject { ["collection"] = collection, ["data"] = data.DeepClone() });

    private async Task<string?> UpdateAsync(string collection, string id, string data) =>
        (await SendAsync("dbUpdate", new JsonObject
        {
            ["collection"] = collection,
            ["_id"] = id,
            ["data"] = JsonNode.Parse(data),
        }))["result"]?.GetValue<string>();

    private async Task<string?> RemoveAsync(string collection, string id) =>
        (await SendAsync("dbRemove", new JsonObject { ["collection"] = collection, ["_id"] = id }))["result"]?.GetValue<string>();

    private async Task<JsonArray> StoredAsync(string collection) =>
        JsonNode.Parse(await AuthenticatedClient.GetStringAsync($"/api/v1/{collection}.json?count=50"))!.AsArray();

    private static JsonObject Store() => JsonNode.Parse(
        """{"Day":{"dia":5,"units":"mg/dl","basal":[{"time":"00:00","value":0.8}]}}""")!.AsObject();

    private static readonly string[] EventTypes =
    [
        "Note", "Exercise", "Site Change", "Sensor Start", "Announcement", "Question", "BG Check", "Carb Correction",
        "Correction Bolus", "Temp Basal", "Temporary Target", "Temporary Override", "Profile Switch", "My Own Type",
    ];

    /// <summary>
    /// Every type changed to the one after it, and to the one half the list on, so each kind of record is left for a
    /// record and for a span.
    /// </summary>
    public static TheoryData<string, string> Changes()
    {
        var data = new TheoryData<string, string>();
        for (var i = 0; i < EventTypes.Length; i++)
        {
            foreach (var step in new[] { 1, EventTypes.Length / 2 })
                data.Add(EventTypes[i], EventTypes[(i + step) % EventTypes.Length]);
        }
        return data;
    }

    private JsonObject Treatment(string eventType)
    {
        var data = new JsonObject { ["eventType"] = eventType, ["created_at"] = At, ["notes"] = "first" };
        switch (eventType)
        {
            case "BG Check": data["glucose"] = 100; data["glucoseType"] = "Finger"; data["units"] = "mg/dl"; break;
            case "Carb Correction": data["carbs"] = 10; break;
            case "Meal Bolus": data["carbs"] = 10; data["insulin"] = 1; data["foodType"] = "Pizza"; break;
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
    public async Task ATreatment_IsEditedAndRemovedByTheIdItWasAcked_AfterItsEventTypeChanged(string from, string to)
    {
        var id = (await AddAsync("treatments", Treatment(from)))[0]!["_id"]!.GetValue<string>();

        (await UpdateAsync("treatments", id, $$"""{"eventType":"{{to}}"}""")).Should().Be("success");
        (await StoredAsync("treatments")).Should().ContainSingle().Which!["eventType"]!.GetValue<string>().Should().Be(to);

        (await UpdateAsync("treatments", id, """{"notes":"second"}""")).Should().Be("success");
        (await StoredAsync("treatments")).Should().ContainSingle().Which!["notes"]?.GetValue<string>().Should().Be("second");

        (await RemoveAsync("treatments", id)).Should().Be("success");
        (await StoredAsync("treatments")).Should().BeEmpty();
    }

    /// <summary>Whatever kind of record it was when it was deleted, and whichever way it is sent again.</summary>
    [Theory]
    [MemberData(nameof(Changes))]
    public async Task ATreatmentDeletedAfterItsEventTypeChanged_StaysDeletedWhenItIsSentAgain(string from, string to)
    {
        var sent = Treatment(from);
        sent["_id"] = MongoObjectId.NewObjectId();
        await AddAsync("treatments", sent);
        var id = sent["_id"]!.GetValue<string>();
        await UpdateAsync("treatments", id, $$"""{"eventType":"{{to}}"}""");
        await RemoveAsync("treatments", id);

        (await AddAsync("treatments", sent)).AsArray().Should().BeEmpty();
        using var posted = await AuthenticatedClient.PostAsJsonAsync("/api/v1/treatments", new JsonArray(sent.DeepClone()));
        posted.IsSuccessStatusCode.Should().BeTrue();

        (await StoredAsync("treatments")).Should().BeEmpty();
    }

    private async Task PostAsync(JsonObject treatment)
    {
        using var posted = await AuthenticatedClient.PostAsJsonAsync("/api/v1/treatments", new JsonArray(treatment.DeepClone()));
        posted.IsSuccessStatusCode.Should().BeTrue(await posted.Content.ReadAsStringAsync());
    }

    /// <summary>A person deleted the carbs alone, so the insulin is written, also after its app took the meal back.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AMealSentAgain_KeepsItsInsulinWithoutTheCarbsAPersonDeleted(bool takenBackBetween)
    {
        var meal = Treatment("Correction Bolus");
        (meal["_id"], meal["eventType"], meal["carbs"]) = (MongoObjectId.NewObjectId(), "Meal Bolus", 10);
        await PostAsync(meal);
        using var deleted = await AuthenticatedClient.DeleteAsync($"/api/v4/nutrition/carbs/{await CarbsAsync()}");
        deleted.IsSuccessStatusCode.Should().BeTrue();
        if (takenBackBetween)
        {
            meal["isValid"] = false;
            await PostAsync(meal);
            (await StoredAsync("treatments")).Should().BeEmpty();
            meal.Remove("isValid");
        }

        meal["insulin"] = 2;
        await PostAsync(meal);

        var stored = (await StoredAsync("treatments")).Should().ContainSingle().Subject!;
        (stored["insulin"]!.GetValue<double>(), stored["carbs"]?.GetValue<double?>()).Should().Be((2, null));
    }

    [Fact]
    public async Task CarbsAPersonDeleted_SentAgainAsAMeal_LeaveItsInsulin()
    {
        var meal = Treatment("Carb Correction");
        meal["_id"] = MongoObjectId.NewObjectId();
        meal.Remove("notes");
        await PostAsync(meal);
        using var deleted = await AuthenticatedClient.DeleteAsync($"/api/v4/nutrition/carbs/{await CarbsAsync()}");
        deleted.IsSuccessStatusCode.Should().BeTrue();
        (await StoredAsync("treatments")).Should().BeEmpty();

        (meal["eventType"], meal["insulin"]) = ("Meal Bolus", 2);
        await PostAsync(meal);

        var stored = (await StoredAsync("treatments")).Should().ContainSingle().Subject!;
        (stored["insulin"]!.GetValue<double>(), stored["carbs"]?.GetValue<double?>()).Should().Be((2, null));
    }

    /// <summary>The app took the note back and a person deleted nothing, so it may be sent again as what it was.</summary>
    [Fact]
    public async Task ATreatmentItsAppTookBackAfterItsEventTypeChanged_IsStoredWhenItIsSentAgain()
    {
        var note = Treatment("Note");
        note["_id"] = MongoObjectId.NewObjectId();
        await PostAsync(note);
        note["eventType"] = "Exercise";
        await PostAsync(note);
        note["isValid"] = false;
        await PostAsync(note);
        note.Remove("isValid");
        note["eventType"] = "Note";

        await PostAsync(note);

        (await StoredAsync("treatments")).Should().ContainSingle();
    }

    [Fact]
    public async Task ATreatmentErasedAfterItsEventTypeChanged_StaysDeletedWhenItIsSentAgain()
    {
        var note = Treatment("Note");
        var id = MongoObjectId.NewObjectId();
        note["_id"] = id;
        await PostAsync(note);
        await UpdateAsync("treatments", id, """{"eventType":"Exercise"}""");
        var served = (await StoredAsync("treatments")).Should().ContainSingle().Which!["_id"]!.GetValue<string>();
        using var erased = await AuthenticatedClient.DeleteAsync($"/api/v3/treatments/{served}?permanent=true");
        erased.IsSuccessStatusCode.Should().BeTrue(await erased.Content.ReadAsStringAsync());

        await PostAsync(note);

        (await StoredAsync("treatments")).Should().BeEmpty();
    }

    [Fact]
    public async Task ATreatmentDeletedAfterItsEventTypeChanged_StaysDeletedForAWriterLimitedToADay()
    {
        var note = Treatment("Note");
        var id = MongoObjectId.NewObjectId();
        (note["_id"], note["created_at"]) = (id, _at.AddDays(-3).ToString("yyyy-MM-ddTHH:mm:ss.fffZ"));
        await PostAsync(note);
        await UpdateAsync("treatments", id, """{"eventType":"Site Change"}""");
        await RemoveAsync("treatments", id);
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");

        using var posted = await clamped.PostAsJsonAsync("/api/v1/treatments", new JsonArray(note.DeepClone()));

        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.Notes.CountAsync(n => n.LegacyId == id)).Should().Be(0);
    }

    [Fact]
    public async Task ATreatmentSentBesideADeletedOne_IsStored()
    {
        var deleted = Treatment("Note");
        deleted["_id"] = MongoObjectId.NewObjectId();
        await AddAsync("treatments", deleted);
        await UpdateAsync("treatments", deleted["_id"]!.GetValue<string>(), """{"eventType":"Exercise"}""");
        await RemoveAsync("treatments", deleted["_id"]!.GetValue<string>());
        var kept = Treatment("Correction Bolus");
        kept["_id"] = MongoObjectId.NewObjectId();

        using var posted = await AuthenticatedClient.PostAsJsonAsync(
            "/api/v1/treatments", new JsonArray(deleted.DeepClone(), kept.DeepClone()));

        (await StoredAsync("treatments")).Should().ContainSingle().Which!["eventType"]!.GetValue<string>()
            .Should().Be("Correction Bolus");
    }

    /// <summary>A client holds a treatment by the id it is served under, which is that of its stored record.</summary>
    [Theory]
    [InlineData("Note", "Exercise")]
    [InlineData("Exercise", "Site Change")]
    [InlineData("Site Change", "Note")]
    public async Task AChangeOfTheEventType_TellsClientsToDropTheTreatmentAndHoldTheNewOne(string from, string to)
    {
        var id = (await AddAsync("treatments", Treatment(from)))[0]!["_id"]!.GetValue<string>();
        var log = Fixture.Services.GetRequiredService<BroadcastLog>();
        log.Clear();

        await UpdateAsync("treatments", id, $$"""{"eventType":"{{to}}"}""");

        var now = (await StoredAsync("treatments")).Should().ContainSingle().Which!["_id"]!.GetValue<string>();
        log.DeletedTreatments.Select(MongoObjectId.Coerce).Should().Equal(id);
        log.CreatedTreatments.Select(MongoObjectId.Coerce).Should().Equal([now], "a client passes over an update of an id it does not hold");
    }

    /// <summary>
    /// An insulin or carb type under the id of a temp basal is refused, so that no bolus is stored beside the insulin
    /// the temp basal gave.
    /// </summary>
    [Fact]
    public async Task ATempBasal_StaysOneWhenItsEventTypeIsChangedToABolus()
    {
        var id = (await AddAsync("treatments", Treatment("Temp Basal")))[0]!["_id"]!.GetValue<string>();

        await UpdateAsync("treatments", id, """{"eventType":"Correction Bolus"}""");

        (await StoredAsync("treatments")).Should().ContainSingle().Which!["eventType"]!.GetValue<string>().Should().Be("Temp Basal");
    }

    [Fact]
    public async Task ATreatment_AddedAgainByTheIdItWasAcked_IsStoredOnceAfterItsEventTypeChanged()
    {
        var id = (await AddAsync("treatments", Treatment("Note")))[0]!["_id"]!.GetValue<string>();
        await UpdateAsync("treatments", id, """{"eventType":"Exercise"}""");
        var again = Treatment("Exercise");
        again["_id"] = id;
        // At another time, so that only the id says which treatment it is.
        again["created_at"] = _at.AddMinutes(-3).ToString("yyyy-MM-ddTHH:mm:ss.fffZ");

        (await AddAsync("treatments", again)).AsArray().Should().BeEmpty("Nightscout refuses an id it holds");

        (await StoredAsync("treatments")).Should().ContainSingle();
    }

    /// <summary>A v3 client is told the old id is deleted, and may repeat that delete.</summary>
    [Fact]
    public async Task AV3DeleteOfTheOldId_LeavesTheTreatmentWhoseEventTypeChanged()
    {
        var id = (await AddAsync("treatments", Treatment("Note")))[0]!["_id"]!.GetValue<string>();
        await UpdateAsync("treatments", id, """{"eventType":"Exercise"}""");

        using var response = await AuthenticatedClient.DeleteAsync($"/api/v3/treatments/{id}");

        (await StoredAsync("treatments")).Should().ContainSingle();
    }

    /// <summary>
    /// The carbs of a meal hold the legacy id of its bolus, so their own id must not reach it once an edit took them.
    /// </summary>
    [Fact]
    public async Task TheIdOfCarbsTheirMealLost_DoesNotRemoveTheBolus()
    {
        var meal = Treatment("Correction Bolus");
        meal["eventType"] = "Meal Bolus";
        meal["carbs"] = 10;
        meal["_id"] = MongoObjectId.NewObjectId();
        await AddAsync("treatments", meal);
        var carbs = await CarbsAsync();
        await UpdateAsync("treatments", meal["_id"]!.GetValue<string>(), """{"carbs":null}""");
        JsonNode.Parse(await AuthenticatedClient.GetStringAsync("/api/v4/nutrition/carbs?limit=10"))!["data"]!
            .AsArray().Should().BeEmpty();

        await RemoveAsync("treatments", MongoObjectId.FromGuid(carbs));

        (await StoredAsync("treatments")).Should().ContainSingle().Which!["insulin"]!.GetValue<double>().Should().Be(1);
    }

    private async Task<Guid> CarbsAsync() =>
        JsonNode.Parse(await AuthenticatedClient.GetStringAsync("/api/v4/nutrition/carbs?limit=10"))!["data"]!
            .AsArray().Should().ContainSingle().Which!["id"]!.GetValue<Guid>();

    [Fact]
    public async Task ADoseThatIsNoNumber_IsNotAckedAsStored()
    {
        var bolus = Treatment("Correction Bolus");
        bolus["insulin"] = "abc";

        (await AddAsync("treatments", bolus)).AsArray().Should().BeEmpty();
        (await StoredAsync("treatments")).Should().BeEmpty();
    }

    /// <summary>The carbs share the upload id of the bolus, which their own id must not reach once a person deleted them.</summary>
    [Fact]
    public async Task TheIdOfCarbsAPersonDeleted_DoesNotRemoveTheBolusOfTheirMeal()
    {
        var meal = Treatment("Correction Bolus");
        meal["eventType"] = "Meal Bolus";
        meal["carbs"] = 10;
        await AddAsync("treatments", meal);
        var carbs = await CarbsAsync();
        using var deleted = await AuthenticatedClient.DeleteAsync($"/api/v4/nutrition/carbs/{carbs}");
        deleted.IsSuccessStatusCode.Should().BeTrue();

        await RemoveAsync("treatments", MongoObjectId.FromGuid(carbs));

        (await StoredAsync("treatments")).Should().ContainSingle().Which!["insulin"]!.GetValue<double>().Should().Be(1);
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
            ["created_at"] = At,
            ["date"] = _at.ToUnixTimeMilliseconds(),
            ["type"] = collection == "entries" ? "sgv" : "food",
            ["sgv"] = 120,
            ["eventType"] = "Note",
            ["startDate"] = At,
            ["carbs"] = 1,
        };
        if (collection == "profile")
            data["store"] = Store();
        data["custom"] = new JsonObject { ["deep"] = "<script>x</script><b>hi</b>" };
        data[field] = "<script>x</script><b>hi</b>";

        var acked = (await AddAsync(collection, data)).AsArray().Should().ContainSingle().Subject!;

        acked[field]!.GetValue<string>().Should().Be("<b>hi</b>");
        acked["custom"]!["deep"]!.GetValue<string>().Should().Be("<b>hi</b>");
        (await StoredAsync(collection)).Should().ContainSingle().Which![field]!.GetValue<string>().Should().Be("<b>hi</b>");
    }

    [Theory]
    [InlineData("sleep", "dbUpdate", """{"notes":"slept badly"}""")]
    [InlineData("sleep", "dbUpdate", """{"duration":null}""")]
    [InlineData("sleep", "dbUpdateUnset", """{"duration":1}""")]
    [InlineData("exercise", "dbUpdate", """{"duration":null}""")]
    [InlineData("exercise", "dbUpdateUnset", """{"duration":1}""")]
    [InlineData("illness", "dbUpdateUnset", """{"duration":1}""")]
    public async Task AnActivityChangedWithoutALength_KeepsItsOwn(string type, string socketEvent, string data)
    {
        var id = (await AddAsync("activity", new JsonObject { ["type"] = type, ["created_at"] = At, ["duration"] = 390 }))
            .AsArray().Should().ContainSingle().Subject!["_id"]!.GetValue<string>();

        (await SendAsync(socketEvent, new JsonObject { ["collection"] = "activity", ["_id"] = id, ["data"] = JsonNode.Parse(data) }))
            ["result"]!.GetValue<string>().Should().Be("success");

        (await StoredAsync("activity")).Should().ContainSingle().Which!["duration"]!.GetValue<double>().Should().Be(390);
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
            ["store"] = Store(),
            ["uploaderBattery"] = 50,
            ["type"] = collection == "entries" ? "sgv" : "food",
            ["sgv"] = 120,
            ["date"] = _at.ToUnixTimeMilliseconds(),
            ["eventType"] = "Note",
            ["notes"] = "n",
            ["device"] = "d",
            ["name"] = "f",
            ["defaultProfile"] = "Day",
            ["startDate"] = At,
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
        if (collection is "treatments" or "devicestatus" or "activity")
        {
            (await StoredAsync(collection)).Select(stored => stored!["created_at"]!.GetValue<string>())
                .Should().BeEquivalentTo(At, _at.AddMinutes(-7).ToString("yyyy-MM-ddTHH:mm:ss.fffZ"));
        }

        (await UpdateAsync(collection, "12345", """{"custom":"x"}""")).Should().Be("success");
        await RemoveAsync(collection, "12345");
        (await StoredAsync(collection)).Should().ContainSingle("the number names the first");
    }

    [Theory]
    [InlineData("treatments", false)]
    [InlineData("treatments", true)]
    [InlineData("devicestatus", false)]
    [InlineData("devicestatus", true)]
    [InlineData("activity", false)]
    [InlineData("activity", true)]
    public async Task AnUpdateOfTheTime_MovesTheDocument_AsTextOrAsANumber(string collection, bool asNumber)
    {
        var data = new JsonObject
        {
            ["_id"] = "abc",
            ["eventType"] = "Note",
            ["notes"] = "n",
            ["device"] = "d",
            ["created_at"] = At,
            ["openaps"] = new JsonObject { ["iob"] = new JsonObject { ["iob"] = 1, ["time"] = At } },
        };
        await AddAsync(collection, data);
        var moved = _at.AddMinutes(-3);
        var text = moved.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");

        (await UpdateAsync(collection, "abc", new JsonObject
        {
            ["created_at"] = asNumber ? moved.ToUnixTimeMilliseconds() : text,
        }.ToJsonString())).Should().Be("success");

        (await StoredAsync(collection)).Should().ContainSingle().Which!["created_at"]!.GetValue<string>().Should().Be(text);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("6750d1f2a3b4c5d6e7f80912")]
    [InlineData("4b7f8a36-51f0-4a0e-9d2c-7f3f0f6f2a11")]
    [InlineData("my own id")]
    public async Task AStatusWithNoPumpLoopOrUploader_IsHeldByTheIdItWasSentWith(string? sent)
    {
        JsonObject Status(string value) => new() { ["device"] = "d", ["created_at"] = At, ["custom"] = value };
        var data = Status("first");
        if (sent is not null)
            data["_id"] = sent;
        var id = (await AddAsync("devicestatus", data)).AsArray().Should().ContainSingle().Which!["_id"]!.GetValue<string>();
        if (sent is not null)
            MongoObjectId.Coerce(id).Should().Be(MongoObjectId.Coerce(sent));
        var name = sent ?? id;
        (await StoredAsync("devicestatus")).Should().ContainSingle().Which!["_id"]!.GetValue<string>().Should().Be(MongoObjectId.Coerce(name));

        // At another time, so that only the id says which status it is.
        var again = Status("again");
        (again["_id"], again["created_at"]) = (name, _at.AddMinutes(-3).ToString("yyyy-MM-ddTHH:mm:ss.fffZ"));
        (await AddAsync("devicestatus", again)).AsArray().Should().BeEmpty("Nightscout refuses an id it holds");
        using var posted = await AuthenticatedClient.PostAsJsonAsync("/api/v1/devicestatus", again);
        posted.IsSuccessStatusCode.Should().Be(sent != "my own id", "v1 refuses a malformed _id");
        (await StoredAsync("devicestatus")).Should().ContainSingle().Which!["custom"]!.GetValue<string>().Should().Be("first");

        (await UpdateAsync("devicestatus", name, """{"custom":"second"}""")).Should().Be("success");
        (await StoredAsync("devicestatus")).Should().ContainSingle().Which!["custom"]!.GetValue<string>().Should().Be("second");

        await RemoveAsync("devicestatus", name);
        (await StoredAsync("devicestatus")).Should().BeEmpty();
        await AddAsync("devicestatus", again);
        (await StoredAsync("devicestatus")).Should().BeEmpty("a person deleted it");
    }

    /// <summary>
    /// Each dose is sent four times at once, and no send sees another. Repeated so that some round meets the window: a
    /// failure proves the race, a pass does not disprove it.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ADoseSentAgainWhileTheFirstSendIsOpen_IsStoredOnce(bool viaSocket)
    {
        const int rounds = 15;
        await SendFourTimesEachAsync(viaSocket, Enumerable.Range(0, rounds).Select(round =>
            Dose(_at.AddMinutes(-10 * round), clientId: round % 2 == 0 ? null : $"{1_700_000_000_000 + round}")));

        (await StoredAsync("treatments")).Select(t => t!["insulin"]!.GetValue<double>()).Should().Equal(Enumerable.Repeat(5.0, rounds));
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.Boluses.CountAsync()).Should().Be(rounds, "a read would hide a second row of one dose");
    }

    /// <summary>Every kind of record a treatment is stored as; each send is answered with an id that names the one stored.</summary>
    [Fact]
    public async Task ATreatmentOfAnyTypeSentAgainWhileTheFirstSendIsOpen_IsStoredOnceAndAckedToEachSend()
    {
        foreach (var eventType in EventTypes.Append("Meal Bolus"))
        {
            var answers = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => AddAsync("treatments", Treatment(eventType))));
            var ids = answers.Select(a => a.AsArray().Should().ContainSingle(eventType).Which!["_id"]!.GetValue<string>()).ToList();

            (await StoredAsync("treatments")).Should().ContainSingle(eventType);
            foreach (var (id, notes) in ids.Select((id, i) => (id, $"edit {i}")))
            {
                (await UpdateAsync("treatments", id, $$"""{"notes":"{{notes}}"}""")).Should().Be("success", eventType);
                (await StoredAsync("treatments")).Should().ContainSingle(eventType).Which!["notes"]!.GetValue<string>().Should().Be(notes, eventType);
            }

            await RemoveAsync("treatments", ids[^1]);
            (await StoredAsync("treatments")).Should().BeEmpty(eventType);
        }
    }

    [Fact]
    public async Task TwoDosesOfOneAmount_StayTwo_AlsoWhenEachIsSentAgainAtOnce()
    {
        JsonObject[] doses =
        [
            // Two at one instant that only the client's ids tell apart, and a third four seconds after them.
            Dose(_at, clientId: "1700000000001"), Dose(_at, clientId: "1700000000002"), Dose(_at.AddSeconds(4), clientId: null),
        ];

        for (var round = 0; round < 5; round++)
        {
            await Task.WhenAll(doses.Concat(doses).Select(dose => AddAsync("treatments", dose)));
            (await StoredAsync("treatments")).Sum(t => t!["insulin"]!.GetValue<double>()).Should().Be(15);
        }
    }

    /// <summary>A dose sent without an id is stored whatever became of the one sent like it before, as Nightscout inserts it.</summary>
    [Theory]
    [InlineData("moved")]
    [InlineData("moved and deleted")]
    [InlineData("without the client id")]
    public async Task ADoseLikeAnEarlierOneThatIsNoLongerThere_IsStoredBesideIt(string earlier)
    {
        var dose = Dose(_at, clientId: null);
        var id = (await AddAsync("treatments", dose))[0]!["_id"]!.GetValue<string>();
        if (earlier == "without the client id")
            dose["NSCLIENT_ID"] = "1700000000001";
        else
            await UpdateAsync("treatments", id, $$"""{"created_at":"{{_at.AddMinutes(-10):yyyy-MM-ddTHH:mm:ss.fffZ}}"}""");
        if (earlier == "moved and deleted")
            await RemoveAsync("treatments", id);

        (await AddAsync("treatments", dose)).AsArray().Should().ContainSingle();

        (await StoredAsync("treatments")).Sum(t => t!["insulin"]!.GetValue<double>()).Should().Be(earlier == "moved and deleted" ? 5 : 10);
    }

    [Fact]
    public async Task ADoseSentAgainWithItsClientId_IsStoredOnce_AlsoAfterItWasMoved()
    {
        var dose = Dose(_at, clientId: "1700000000001");
        var id = (await AddAsync("treatments", dose))[0]!["_id"]!.GetValue<string>();
        await UpdateAsync("treatments", id, $$"""{"created_at":"{{_at.AddMinutes(-10):yyyy-MM-ddTHH:mm:ss.fffZ}}"}""");

        (await AddAsync("treatments", dose)).AsArray().Should().ContainSingle().Which!["_id"]!.GetValue<string>().Should().Be(id);

        (await StoredAsync("treatments")).Should().ContainSingle();
    }

    [Fact]
    public async Task TwoDosesWithOneSyncIdentifier_StayTwo()
    {
        foreach (var minutes in new[] { 0, -10 })
        {
            var dose = Dose(_at.AddMinutes(minutes), clientId: null);
            dose["syncIdentifier"] = "one";
            await AddAsync("treatments", dose);
        }

        (await StoredAsync("treatments")).Sum(t => t!["insulin"]!.GetValue<double>()).Should().Be(10);
    }

    private static JsonObject Dose(DateTimeOffset at, string? clientId)
    {
        var dose = new JsonObject
        {
            ["eventType"] = "Correction Bolus", ["insulin"] = 5.0, ["enteredBy"] = "openaps://AndroidAPS",
            ["created_at"] = at.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
        };
        if (clientId is not null)
            dose["NSCLIENT_ID"] = clientId;
        return dose;
    }

    private async Task SendFourTimesEachAsync(bool viaSocket, IEnumerable<JsonObject> doses)
    {
        foreach (var dose in doses)
        {
            await Task.WhenAll(Enumerable.Range(0, 4).Select(async _ =>
            {
                if (viaSocket)
                {
                    (await AddAsync("treatments", dose)).AsArray().Should().ContainSingle();
                    return;
                }
                using var response = await AuthenticatedClient.PostAsJsonAsync("/api/v1/treatments", dose);
                response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync());
            }));
        }
    }

    /// <summary>
    /// With and without a snapshot, and with and without an id. Without an id, the classic socket alone names a status by
    /// what it holds; v1 recognises one only when it has no snapshot.
    /// </summary>
    [Theory]
    [InlineData(false, false, true)]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    [InlineData(true, true, false)]
    public async Task AStatusUploadedAgainWhileTheFirstUploadIsOpen_IsStoredOnce(bool withPump, bool withId, bool viaSocket)
    {
        const int rounds = 10;
        for (var round = 0; round < rounds; round++)
        {
            var status = new JsonObject
            {
                ["device"] = "d", ["custom"] = "value", ["created_at"] = _at.AddMinutes(-5 * round).ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
            };
            if (withPump)
                status["pump"] = new JsonObject { ["reservoir"] = 100.0 };
            if (withId)
                status["_id"] = $"6750d1f2a3b4c5d6e7f809{round:x2}";
            await Task.WhenAll(Enumerable.Range(0, 4).Select(async _ =>
            {
                if (viaSocket)
                {
                    await AddAsync("devicestatus", status);
                    return;
                }
                using var response = await AuthenticatedClient.PostAsJsonAsync("/api/v1/devicestatus", status);
                response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync());
            }));
        }

        (await StoredAsync("devicestatus")).Should().HaveCount(rounds);
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.DeviceStatusExtras.CountAsync()).Should().Be(rounds);
    }
}
