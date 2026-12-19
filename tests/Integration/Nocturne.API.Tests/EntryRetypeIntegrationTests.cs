using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Infrastructure.Data;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// An edit that changes an entry's type moves the reading to the table of its new type, as Nightscout,
/// which holds an entry as one document, keeps one reading: the row of its old type is retired by the
/// system, so nothing reads the id as deleted and an upload of its old type is not refused.
/// </summary>
[Collection(ApiIntegrationShards.Four)]
[Trait("Category", "Integration")]
public class EntryRetypeIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private readonly DateTimeOffset _at = DateTimeOffset.UtcNow.AddMinutes(-30);

    public static TheoryData<string, string, string> Edits()
    {
        var data = new TheoryData<string, string, string>();
        foreach (var edit in new[] { "v1 put", "v3 put", "v3 patch" })
        {
            data.Add(edit, "sgv", "mbg");
            data.Add(edit, "mbg", "sgv");
            data.Add(edit, "sgv", "cal");
            data.Add(edit, "cal", "mbg");
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Edits))]
    public async Task An_edit_that_changes_the_type_leaves_one_live_reading(string edit, string from, string to)
    {
        var id = NewId();
        await UploadAsync(Document(from, id, 100));
        var before = await RowsAsync(id);

        await EditAsync(edit, id, from, to, 140);

        var rows = await RowsAsync(id);
        rows.Where(r => r.Live).Select(r => r.Type).Should().Equal([to], "the reading moved, and Nightscout keeps one document");
        rows.Where(r => !r.Live).Should().OnlyContain(r => r.Type == from && !r.ByUser, "a move is not a person's delete");
        rows.Single(r => r.Live).CorrelationId.Should().Be(before.Single().CorrelationId);

        var v1 = await GetAsync($"/api/v1/entries/{id}");
        v1.AsArray().Should().ContainSingle().Which!["type"]!.GetValue<string>().Should().Be(to);
        var v3 = await GetAsync($"/api/v3/entries/{id}");
        v3["result"]!["type"]!.GetValue<string>().Should().Be(to);
        (await HistoryAsync()).Where(d => d!["identifier"]!.GetValue<string>() == id)
            .Should().NotContain(d => d!["isValid"] != null && d["isValid"]!.GetValue<bool>() == false,
                "the id is live in its new type's table");
        (await WithTenantScopeAsync(sp => sp.GetRequiredService<IEntryService>().GetEntryTombstonesAsync(id)))
            .Should().BeEmpty();
    }

    [Theory]
    [InlineData("v1 put")]
    [InlineData("v3 patch")]
    public async Task A_reading_moved_back_to_its_first_type_is_one_live_reading(string edit)
    {
        var id = NewId();
        await UploadAsync(Document("sgv", id, 100));

        await EditAsync(edit, id, "sgv", "mbg", 120);
        await EditAsync(edit, id, "mbg", "sgv", 130);

        var rows = await RowsAsync(id);
        rows.Where(r => r.Live).Should().ContainSingle().Which.Should().Match<Row>(r => r.Type == "sgv" && r.Mgdl == 130);
        (await GetAsync($"/api/v1/entries/{id}")).AsArray().Should().ContainSingle()
            .Which!["sgv"]!.GetValue<double>().Should().Be(130);
        (await HistoryAsync()).Where(d => d!["identifier"]!.GetValue<string>() == id).Last()!["type"]!.GetValue<string>()
            .Should().Be("sgv");
    }

    [Fact]
    public async Task A_moved_reading_deleted_by_its_id_is_gone()
    {
        var id = NewId();
        await UploadAsync(Document("sgv", id, 100));
        await EditAsync("v1 put", id, "sgv", "mbg", 120);

        (await AuthenticatedClient.DeleteAsync($"/api/v3/entries/{id}")).StatusCode.Should().Be(HttpStatusCode.OK);

        (await RowsAsync(id)).Should().OnlyContain(r => !r.Live);
        (await AuthenticatedClient.GetAsync($"/api/v3/entries/{id}")).StatusCode.Should().Be(HttpStatusCode.Gone);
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

    private async Task EditAsync(string edit, string id, string from, string to, double value)
    {
        var document = Document(to, null, value);
        HttpResponseMessage response;
        switch (edit)
        {
            case "v1 put":
                response = await AuthenticatedClient.PutAsJsonAsync($"/api/v1/entries/{id}", document);
                break;
            case "v3 put":
                document.Remove("dateString");
                response = await AuthenticatedClient.PutAsJsonAsync($"/api/v3/entries/{id}", document);
                break;
            default:
                var patch = new JsonObject { ["type"] = to };
                foreach (var (name, field) in document.Where(f => f.Key is "sgv" or "mbg" or "slope" or "intercept" or "scale" or "direction"))
                    patch[name] = field!.DeepClone();
                if (from == "sgv")
                    patch["sgv"] = null;
                response = await AuthenticatedClient.PatchAsJsonAsync($"/api/v3/entries/{id}", patch);
                break;
        }

        response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync());
    }

    private async Task<JsonNode> GetAsync(string url)
    {
        var response = await AuthenticatedClient.GetAsync(url);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
    }

    private async Task<JsonArray> HistoryAsync()
    {
        await SettleHistoryAsync();
        return (await GetAsync("/api/v3/entries/history/0"))["result"]!.AsArray();
    }

    private sealed record Row(string Type, bool Live, bool ByUser, double? Mgdl, Guid? CorrelationId);

    private async Task<List<Row>> RowsAsync(string legacyId)
    {
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        return
        [
            .. await db.SensorGlucose.IncludingDeleted().AsNoTracking().Where(r => r.LegacyId == legacyId)
                .Select(r => new Row("sgv", r.DeletedAt == null, EF.Property<bool>(r, NocturneDbContext.DeletedByUserProperty), r.Mgdl, r.CorrelationId))
                .ToListAsync(),
            .. await db.MeterGlucose.IncludingDeleted().AsNoTracking().Where(r => r.LegacyId == legacyId)
                .Select(r => new Row("mbg", r.DeletedAt == null, EF.Property<bool>(r, NocturneDbContext.DeletedByUserProperty), r.Mgdl, r.CorrelationId))
                .ToListAsync(),
            .. await db.Calibrations.IncludingDeleted().AsNoTracking().Where(r => r.LegacyId == legacyId)
                .Select(r => new Row("cal", r.DeletedAt == null, EF.Property<bool>(r, NocturneDbContext.DeletedByUserProperty), null, r.CorrelationId))
                .ToListAsync(),
        ];
    }
}
