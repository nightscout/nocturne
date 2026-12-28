using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Infrastructure.Data;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// An edit sent with <c>isValid: false</c> deletes the reading its id names in whichever table holds it,
/// whatever type the edit carries, as Nightscout, which holds an entry as one document, deletes that.
/// Only v1 PUT reaches it: v3 refuses any write that changes <c>isValid</c> of a stored entry
/// (<c>BaseV3Controller.ImmutableFieldRefusal</c>), as Nightscout 15.0.9 does.
/// </summary>
[Collection(ApiIntegrationShards.Four)]
[Trait("Category", "Integration")]
public class EntryInvalidRetypeIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private readonly DateTimeOffset _at = DateTimeOffset.UtcNow.AddMinutes(-30);

    [Theory]
    [InlineData("sgv", "mbg")]
    [InlineData("mbg", "sgv")]
    [InlineData("cal", "sgv")]
    public async Task An_invalid_edit_that_changes_the_type_leaves_no_live_reading(string from, string to)
    {
        var id = NewId();
        await UploadAsync(Document(from, id, 100));

        await EditAsync(id, to);

        (await RowsAsync(id)).Should().ContainSingle().Which.Should().Be(new Row(from, false), "the old row is deleted and none of the new type is stored");
        var served = await AuthenticatedClient.GetAsync($"/api/v1/entries/{id}");
        served.StatusCode.Should().Be(HttpStatusCode.OK);
        JsonNode.Parse(await served.Content.ReadAsStringAsync())!.AsArray().Should().BeEmpty("v1 does not serve a deleted reading");
        (await AuthenticatedClient.GetAsync($"/api/v3/entries/{id}")).StatusCode.Should().Be(HttpStatusCode.Gone);

        var delivered = (await HistoryAsync()).Where(d => d!["identifier"]!.GetValue<string>() == id).ToList();
        delivered.Should().NotBeEmpty();
        delivered.Last()!["isValid"]!.GetValue<bool>().Should().BeFalse("v3 history delivers the delete");
    }

    [Fact]
    public async Task An_invalid_edit_deletes_the_reading_in_every_table_that_holds_the_id()
    {
        var id = NewId();
        await UploadAsync(Document("sgv", id, 100));
        await UploadAsync(Document("mbg", id, 140));
        (await RowsAsync(id)).Where(r => r.Live).Select(r => r.Type).Should().BeEquivalentTo(["sgv", "mbg"], "the id is live in two tables");

        await EditAsync(id, "cal");

        (await RowsAsync(id)).Should().BeEquivalentTo([new Row("sgv", false), new Row("mbg", false)]);
        var delivered = (await HistoryAsync()).Where(d => d!["identifier"]!.GetValue<string>() == id).ToList();
        delivered.Should().NotBeEmpty();
        delivered.Last()!["isValid"]!.GetValue<bool>().Should().BeFalse();
    }

    [Theory]
    [InlineData("v3 put")]
    [InlineData("v3 patch")]
    public async Task A_v3_edit_that_sets_isValid_false_is_refused_and_leaves_the_reading(string edit)
    {
        var id = NewId();
        await UploadAsync(Document("sgv", id, 100));
        var document = Document("mbg", null, 140);
        document["isValid"] = false;
        document.Remove("dateString");

        var response = edit == "v3 put"
            ? await AuthenticatedClient.PutAsJsonAsync($"/api/v3/entries/{id}", document)
            : await AuthenticatedClient.PatchAsJsonAsync($"/api/v3/entries/{id}", new JsonObject { ["type"] = "mbg", ["isValid"] = false });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await RowsAsync(id)).Should().ContainSingle(r => r.Live).Which.Type.Should().Be("sgv");
    }

    private static string NewId() => Guid.NewGuid().ToString("N")[..24];

    private JsonObject Document(string type, string? id, double value)
    {
        var entry = new JsonObject
        {
            ["type"] = type,
            ["date"] = _at.ToUnixTimeMilliseconds(),
            ["dateString"] = _at.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
            ["device"] = "xDrip-DexcomG6",
        };
        if (id is not null)
            entry["_id"] = id;

        switch (type)
        {
            case "sgv":
                entry["sgv"] = value;
                entry["direction"] = "Flat";
                break;
            case "mbg":
                entry["mbg"] = value;
                break;
            case "cal":
                entry["slope"] = value * 10;
                entry["intercept"] = 30000.0;
                entry["scale"] = 1.0;
                break;
        }

        return entry;
    }

    private async Task UploadAsync(JsonObject entry)
    {
        var response = await AuthenticatedClient.PostAsJsonAsync("/api/v1/entries", new JsonArray(entry));
        response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync());
    }

    private async Task EditAsync(string id, string to)
    {
        var document = Document(to, null, 140);
        document["isValid"] = false;
        var response = await AuthenticatedClient.PutAsJsonAsync($"/api/v1/entries/{id}", document);
        response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync());
    }

    private async Task<JsonArray> HistoryAsync()
    {
        await SettleHistoryAsync();
        var response = await AuthenticatedClient.GetAsync("/api/v3/entries/history/0");
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return JsonNode.Parse(await response.Content.ReadAsStringAsync())!["result"]!.AsArray();
    }

    private sealed record Row(string Type, bool Live);

    private async Task<List<Row>> RowsAsync(string legacyId)
    {
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        return
        [
            .. await db.SensorGlucose.IncludingDeleted().AsNoTracking().Where(r => r.LegacyId == legacyId)
                .Select(r => new Row("sgv", r.DeletedAt == null)).ToListAsync(),
            .. await db.MeterGlucose.IncludingDeleted().AsNoTracking().Where(r => r.LegacyId == legacyId)
                .Select(r => new Row("mbg", r.DeletedAt == null)).ToListAsync(),
            .. await db.Calibrations.IncludingDeleted().AsNoTracking().Where(r => r.LegacyId == legacyId)
                .Select(r => new Row("cal", r.DeletedAt == null)).ToListAsync(),
        ];
    }
}
