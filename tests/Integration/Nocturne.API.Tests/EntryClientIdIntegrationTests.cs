using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Models;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// An entry stored under a text id is served under an ObjectId derived from it, and both ids name it for every read,
/// edit and delete.
/// </summary>
[Collection(ApiIntegrationShards.Seven)]
[Trait("Category", "Integration")]
public class EntryClientIdIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private readonly long _at = DateTimeOffset.UtcNow.AddMinutes(-15).ToUnixTimeMilliseconds();

    [Theory]
    [InlineData("sgv", "v1")]
    [InlineData("mbg", "v1")]
    [InlineData("cal", "v1")]
    [InlineData("sgv", "v3")]
    [InlineData("mbg", "v3")]
    [InlineData("cal", "v3")]
    public async Task The_served_id_reads_the_entry(string type, string version)
    {
        var served = await StoreAsync(type);

        var response = await AuthenticatedClient.GetAsync(
            version == "v1" ? $"/api/v1/entries.json?find[_id]={served}" : $"/api/v3/entries/{served}");

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        var entry = version == "v1" ? body.AsArray().Should().ContainSingle().Which : body["result"];
        entry![version == "v1" ? "_id" : "identifier"]!.GetValue<string>().Should().Be(served);
    }

    [Theory]
    [InlineData("v1 put")]
    [InlineData("v3 put")]
    [InlineData("v3 patch")]
    [InlineData("v3 post")]
    public async Task A_write_by_the_served_id_changes_the_entry(string write)
    {
        var served = await StoreAsync("sgv");
        var document = Document(null, "sgv", 150);
        if (write == "v3 post")
            document["identifier"] = served;

        var response = write switch
        {
            "v1 put" => await AuthenticatedClient.PutAsJsonAsync($"/api/v1/entries/{served}", document),
            "v3 put" => await AuthenticatedClient.PutAsJsonAsync($"/api/v3/entries/{served}", document),
            "v3 post" => await AuthenticatedClient.PostAsJsonAsync("/api/v3/entries", document),
            _ => await AuthenticatedClient.PatchAsJsonAsync($"/api/v3/entries/{served}", new JsonObject { ["sgv"] = 150 }),
        };

        response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync());
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.SensorGlucose.Select(r => new { r.LegacyId, r.Mgdl }).ToListAsync())
            .Should().ContainSingle().Which.Should().Be(new { LegacyId = (string?)"reading-1", Mgdl = 150d });
    }

    [Theory]
    [InlineData("v1")]
    [InlineData("v3")]
    public async Task A_delete_by_the_served_id_deletes_the_entry(string version)
    {
        var served = await StoreAsync("sgv");

        var response = await AuthenticatedClient.DeleteAsync($"/api/{version}/entries/{served}");

        response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync());
        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
            (await db.SensorGlucose.CountAsync()).Should().Be(0);
        (await AuthenticatedClient.GetAsync($"/api/v3/entries/{served}")).StatusCode.Should().Be(HttpStatusCode.Gone);
    }

    [Theory]
    [InlineData("/api/v1/entries")]
    [InlineData("/api/v3/entries")]
    [InlineData("/api/v3/entries/bulk")]
    public async Task An_upload_that_deletes_by_the_served_id_deletes_the_entry(string path)
    {
        var document = Document(await StoreAsync("sgv"), "sgv", 120);
        document["isValid"] = false;

        var response = await AuthenticatedClient.PostAsJsonAsync(path, path == "/api/v3/entries" ? (JsonNode)document : new JsonArray(document));

        response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync());
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.SensorGlucose.CountAsync()).Should().Be(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_socket_add_under_the_served_id_leaves_the_entry(bool invalid)
    {
        var document = Document(await StoreAsync("sgv"), "sgv", 200);
        if (invalid)
            document["isValid"] = false;

        var response = await AuthenticatedClient.PostAsJsonAsync("/api/v4/legacy-socket", new JsonObject
        {
            ["event"] = "dbAdd",
            ["message"] = new JsonObject { ["collection"] = "entries", ["data"] = document },
            ["authorized"] = true,
        });

        (await response.Content.ReadAsStringAsync()).Should().Be("[]");
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.SensorGlucose.Select(r => r.Mgdl).ToListAsync()).Should().Equal(120);
    }

    private async Task<string> StoreAsync(string type)
    {
        var post = await AuthenticatedClient.PostAsJsonAsync("/api/v1/entries", new JsonArray(Document("reading-1", type, 120)));
        post.StatusCode.Should().Be(HttpStatusCode.OK, await post.Content.ReadAsStringAsync());
        return MongoObjectId.Coerce("reading-1")!;
    }

    private JsonObject Document(string? id, string type, int value)
    {
        var document = new JsonObject
        {
            ["type"] = type,
            ["date"] = _at,
            ["device"] = "test://client-id",
            ["app"] = "test",
        };
        if (type == "cal")
            (document["slope"], document["intercept"], document["scale"]) = (850, 30000, 1);
        else
            document[type] = value;
        if (id is not null)
            document["_id"] = id;
        return document;
    }
}
