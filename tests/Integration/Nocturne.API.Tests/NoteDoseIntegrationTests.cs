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
/// Insulin and carbs sent on a Note or an Announcement are stored as doses, and the upload reads back as the one
/// treatment it was sent as, as in Nightscout.
/// </summary>
[Collection(ApiIntegrationShards.Three)]
[Trait("Category", "Integration")]
public class NoteDoseIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private readonly long _at = DateTimeOffset.UtcNow.AddMinutes(-20).ToUnixTimeMilliseconds();
    private readonly string _id = MongoObjectId.NewObjectId();

    private JsonObject Document(string eventType, double? insulin, double? carbs, string notes = "n")
    {
        var document = new JsonObject
        {
            ["_id"] = _id,
            ["eventType"] = eventType,
            ["notes"] = notes,
            ["enteredBy"] = "it",
            ["created_at"] = IsoTimestamp.FromUnixMilliseconds(_at),
        };
        if (insulin is not null)
            document["insulin"] = insulin;
        if (carbs is not null)
            document["carbs"] = carbs;
        return document;
    }

    private async Task UploadAsync(HttpMethod method, JsonObject document)
    {
        var response = await AuthenticatedClient.SendAsync(
            new HttpRequestMessage(method, "/api/v1/treatments") { Content = JsonContent.Create(document) });
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
    }

    private async Task<JsonNode> OnlyAsync(string path)
    {
        var body = JsonNode.Parse(await AuthenticatedClient.GetStringAsync(path))!;
        return (body as JsonArray ?? body["result"]!.AsArray()).Should().ContainSingle(body.ToJsonString()).Subject!;
    }

    private static void ShouldBe(JsonNode served, string eventType, double? insulin, double? carbs, string notes = "n")
    {
        (served["eventType"]!.GetValue<string>(), served["insulin"]?.GetValue<double>(), served["carbs"]?.GetValue<double>(), served["notes"]!.GetValue<string>())
            .Should().Be((eventType, insulin, carbs, notes), served.ToJsonString());
        (served["isAnnouncement"]?.GetValue<bool>() ?? false).Should().Be(eventType == "Announcement", served.ToJsonString());
    }

    public static TheoryData<string, double?, double?> Doses => new()
    {
        { "Note", 1, null }, { "Note", null, 10 }, { "Note", 1, 10 },
        { "Announcement", 1, null }, { "Announcement", null, 10 }, { "Announcement", 1, 10 },
    };

    [Theory]
    [MemberData(nameof(Doses))]
    public async Task ADoseOnANoteIsCountedAndReadsBackOnIt(string eventType, double? insulin, double? carbs)
    {
        await UploadAsync(HttpMethod.Post, Document(eventType, insulin, carbs));

        ShouldBe(await OnlyAsync("/api/v1/treatments"), eventType, insulin, carbs);
        ShouldBe(await OnlyAsync($"/api/v1/treatments?find[eventType]={eventType}"), eventType, insulin, carbs);
        ShouldBe(await OnlyAsync("/api/v3/treatments"), eventType, insulin, carbs);
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        db.Boluses.Select(b => b.Insulin).ToList().Should().Equal(insulin is { } units ? [units] : Array.Empty<double>());
        db.CarbIntakes.Select(c => c.Carbs).ToList().Should().Equal(carbs is { } grams ? [grams] : Array.Empty<double>());
    }

    [Theory]
    [InlineData("Note")]
    [InlineData("Announcement")]
    public async Task ANoteFollowsAnEditThatTakesItsDoseAway_AndADelete(string eventType)
    {
        await UploadAsync(HttpMethod.Post, Document(eventType, 1, 10));
        await UploadAsync(HttpMethod.Put, Document(eventType, 2, null, "changed"));
        ShouldBe(await OnlyAsync("/api/v1/treatments"), eventType, 2, null, "changed");

        await UploadAsync(HttpMethod.Put, Document(eventType, null, null));
        ShouldBe(await OnlyAsync("/api/v1/treatments"), eventType, null, null);

        await UploadAsync(HttpMethod.Put, Document(eventType, 1, null));
        ShouldBe(await OnlyAsync("/api/v1/treatments"), eventType, 1, null);
        (await AuthenticatedClient.DeleteAsync($"/api/v1/treatments/{_id}")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await AuthenticatedClient.GetStringAsync("/api/v1/treatments")).Should().Be("[]");
    }

    [Fact]
    public async Task ADoseOnANoteIsInsulinAndCarbsOnBoard_AndSentAgainItIsUnchanged()
    {
        await SetPrimaryBolusInsulinAsync();
        (await AuthenticatedClient.PostAsync("/api/v1/profile", new StringContent(
            """
            {"defaultProfile":"Day","startDate":"2026-01-01T00:00:00.000Z","units":"mg/dl","store":{"Day":{"dia":4,"carbs_hr":20,"timezone":"UTC","units":"mg/dl",
             "basal":[{"time":"00:00","value":0.8}],"carbratio":[{"time":"00:00","value":10}],"sens":[{"time":"00:00","value":50}],
             "target_low":[{"time":"00:00","value":100}],"target_high":[{"time":"00:00","value":100}]}}}
            """, System.Text.Encoding.UTF8, "application/json"))).StatusCode.Should().Be(HttpStatusCode.OK);
        await UploadAsync(HttpMethod.Post, Document("Note", 1, 10));

        var properties = JsonNode.Parse(await AuthenticatedClient.GetStringAsync("/api/v2/properties/iob,cob"))!;
        (properties["iob"]?["iob"], properties["cob"]?["cob"]).Should().NotBe((null, null), properties.ToJsonString());
        properties["iob"]!["iob"]!.GetValue<double>().Should().BeInRange(0.7, 1);
        properties["cob"]!["cob"]!.GetValue<double>().Should().BeInRange(1, 10);

        var first = (await OnlyAsync("/api/v3/treatments"))["srvModified"]!.GetValue<long>();
        await UploadAsync(HttpMethod.Post, Document("Note", 1, 10));
        (await OnlyAsync("/api/v3/treatments"))["srvModified"]!.GetValue<long>().Should().Be(first);
    }

    [Fact]
    public async Task AHistoryPageHoldsANoteWithItsDoseOnce()
    {
        await UploadAsync(HttpMethod.Post, Document("Announcement", 1, 10));
        await SettleHistoryAsync();

        var page = JsonNode.Parse(await AuthenticatedClient.GetStringAsync("/api/v3/treatments/history/0"))!["result"]!.AsArray();

        ShouldBe(
            page.Where(t => t!["isValid"]?.GetValue<bool>() != false).Should().ContainSingle(page.ToJsonString()).Subject!,
            "Announcement", 1, 10);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(10.0)]
    public async Task AnAmountOnANoteIsNoInsulin(double? carbs)
    {
        var document = Document("Note", null, carbs);
        document["amount"] = 0.5;

        await UploadAsync(HttpMethod.Post, document);

        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        db.Boluses.Should().BeEmpty();
        ShouldBe(await OnlyAsync("/api/v1/treatments"), "Note", null, carbs);
    }

    [Theory]
    [InlineData("Meal Bolus", "Finger")]
    [InlineData("Carb Correction", "Finger")]
    [InlineData("Correction Bolus", "Finger")]
    [InlineData("Snack Bolus", "Finger")]
    [InlineData("Combo Bolus", "Finger")]
    [InlineData("Bolus Wizard", "Finger")]
    [InlineData("Site Change", "Finger")]
    [InlineData("Sensor Start", "Finger")]
    [InlineData("Exercise", "Finger")]
    [InlineData("Temporary Target", "Finger")]
    [InlineData("Temporary Override", "Finger")]
    [InlineData("Profile Switch", "Finger")]
    [InlineData("Note", "Finger")]
    [InlineData("Announcement", "Finger")]
    [InlineData("BG Check", "Finger")]
    [InlineData("BG Check", "Sensor")]
    [InlineData("BG Check", "Manual")]
    public async Task AFingerstickReadsBackOnTheTreatmentItWasEnteredWith(string eventType, string glucoseType)
    {
        var isMeal = eventType is "Meal Bolus" or "Snack Bolus" or "Combo Bolus" or "Bolus Wizard" or "Note" or "Announcement";
        var document = Document(
            eventType, isMeal || eventType == "Correction Bolus" ? 3 : null, isMeal || eventType == "Carb Correction" ? 30 : null, notes: "");
        (document["glucose"], document["glucoseType"], document["units"]) = (180, glucoseType, "mg/dl");

        await UploadAsync(HttpMethod.Post, document);

        foreach (var version in new[] { "v1", "v3" })
        {
            var served = await OnlyAsync($"/api/{version}/treatments");
            (served["glucose"]?.GetValue<double>(), served["glucoseType"]?.GetValue<string>(), served["units"]?.GetValue<string>())
                .Should().Be((180, glucoseType, "mg/dl"), served.ToJsonString());
        }
    }
}
