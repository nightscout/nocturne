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
/// The insulin AAPS sends with a dose or a profile switch is what a follower works out its insulin on board with, so it
/// reads back, as the record holds it now.
/// </summary>
[Collection(ApiIntegrationShards.Eight)]
[Trait("Category", "Integration")]
public class AapsInsulinReadBackIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private readonly long _at = DateTimeOffset.UtcNow.AddMinutes(-40).ToUnixTimeMilliseconds();

    private static JsonObject Icfg(string label = "My Lyumjev", long end = 21_600_000, long peak = 2_700_000, double? concentration = 2)
    {
        var icfg = new JsonObject { ["insulinLabel"] = label, ["insulinEndTime"] = end, ["insulinPeakTime"] = peak };
        if (concentration is not null)
            icfg["concentration"] = concentration;
        return icfg;
    }

    private JsonObject Document(string kind, JsonObject? icfg)
    {
        var document = new JsonObject { ["date"] = _at, ["utcOffset"] = 0, ["app"] = "AAPS", ["device"] = "AAPS", ["eventType"] = kind };
        switch (kind)
        {
            case "Meal Bolus":
                (document["insulin"], document["carbs"]) = (5, 40);
                break;
            case "Correction Bolus":
                document["insulin"] = 5;
                break;
            default:
                (document["profile"], document["originalProfileName"], document["profileJson"]) =
                    ("Day", "Day", AapsProfileSwitchReadbackIntegrationTests.ProfileJson);
                (document["originalPercentage"], document["originalTimeshift"], document["originalDuration"], document["originalEnd"]) = (100, 0, 0, _at);
                break;
        }

        if (icfg is not null)
            document["icfg"] = icfg;
        return document;
    }

    private async Task<string> CreateAsync(JsonObject document)
    {
        var response = await AuthenticatedClient.PostAsJsonAsync("/api/v3/treatments", document);
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return JsonNode.Parse(await response.Content.ReadAsStringAsync())!["identifier"]!.GetValue<string>();
    }

    private async Task ShouldServeAsync(string id, JsonObject? expected)
    {
        await SettleHistoryAsync();
        async Task<JsonNode> ReadAsync(string path) => JsonNode.Parse(await AuthenticatedClient.GetStringAsync(path))!;

        JsonNode[] served =
        [
            (await ReadAsync($"/api/v3/treatments/{id}"))["result"]!,
            (await ReadAsync("/api/v3/treatments/history/0"))["result"]!.AsArray().Single(t => t!["isValid"]?.GetValue<bool>() != false)!,
            (await ReadAsync("/api/v1/treatments")).AsArray().Single()!,
        ];
        foreach (var treatment in served)
            JsonNode.DeepEquals(treatment["icfg"], expected).Should().BeTrue($"{treatment.ToJsonString()} should hold {expected?.ToJsonString()}");
    }

    [Theory]
    [InlineData("Meal Bolus")]
    [InlineData("Correction Bolus")]
    [InlineData("Profile Switch")]
    [InlineData("Note")]
    public async Task TheInsulinOfAnAapsRecordReadsBackAsSent_AlsoAfterAnEditOfAnotherField(string kind)
    {
        var id = await CreateAsync(Document(kind, Icfg()));
        await ShouldServeAsync(id, Icfg());

        (await AuthenticatedClient.PatchAsJsonAsync($"/api/v3/treatments/{id}", new { notes = "edited" })).StatusCode.Should().Be(HttpStatusCode.OK);

        await ShouldServeAsync(id, Icfg());
    }

    [Fact]
    public async Task ADoseSentWithoutAConcentrationIsServedNone_AndOneSentWithoutAnInsulinIsServedNone()
    {
        await ShouldServeAsync(await CreateAsync(Document("Correction Bolus", Icfg(concentration: null))), Icfg(concentration: null));
        var other = Document("Correction Bolus", null);
        other["date"] = _at + 60_000;
        var id = await CreateAsync(other);

        JsonNode.Parse(await AuthenticatedClient.GetStringAsync($"/api/v3/treatments/{id}"))!["result"]!["icfg"].Should().BeNull();
    }

    [Fact]
    public async Task TheInsulinOfAnotherAppsDoseIsNotServed()
    {
        var document = Document("Correction Bolus", Icfg());
        (document["app"], document["device"]) = ("Trio", "Trio");

        await ShouldServeAsync(await CreateAsync(document), null);
    }

    [Fact]
    public async Task AnInsulinAPersonPicksIsServedInPlaceOfTheSentOne()
    {
        await SetPrimaryBolusInsulinAsync();
        var id = await CreateAsync(Document("Correction Bolus", Icfg()));
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        var bolus = db.Boluses.Single();
        var insulin = db.PatientInsulins.Single(i => i.Name == "Humalog");

        var edited = await AuthenticatedClient.PutAsJsonAsync($"/api/v4/insulin/boluses/{bolus.Id}", new
        {
            timestamp = DateTimeOffset.FromUnixTimeMilliseconds(_at),
            insulin = 5.0,
            app = "AAPS",
            device = "AAPS",
            patientInsulinId = insulin.Id,
        });

        edited.IsSuccessStatusCode.Should().BeTrue(await edited.Content.ReadAsStringAsync());
        await ShouldServeAsync(id, Icfg("Humalog", 14_400_000, 4_500_000, 1));

        var resent = Document("Correction Bolus", Icfg());
        resent["identifier"] = id;
        (await AuthenticatedClient.PostAsJsonAsync("/api/v3/treatments", resent)).StatusCode.Should().Be(HttpStatusCode.OK);
        await ShouldServeAsync(id, Icfg("Humalog", 14_400_000, 4_500_000, 1));

        (await AuthenticatedClient.PatchAsJsonAsync($"/api/v3/treatments/{id}", new { notes = "edited" })).StatusCode.Should().Be(HttpStatusCode.OK);
        await db.Entry(bolus).ReloadAsync();
        bolus.InsulinContextJson.Should().Contain(insulin.Id.ToString()).And.Contain("rapid-acting");
    }
}
