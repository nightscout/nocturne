using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities.V4;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// A device status stored under an id that is no ObjectId is served under an identifier derived from it, and both ids
/// name it for every read, edit and delete, as both name a treatment.
/// </summary>
[Collection(ApiIntegrationShards.Seven)]
[Trait("Category", "Integration")]
public class DeviceStatusClientIdIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private readonly string _createdAt = DateTime.UtcNow.AddMinutes(-15).ToString("yyyy-MM-ddTHH:mm:ss.fffZ");

    public static TheoryData<string, bool> Ids()
    {
        var data = new TheoryData<string, bool>();
        foreach (var kind in new[] { "uuid", "dashless uuid", "text" })
        {
            data.Add(kind, false);
            data.Add(kind, true);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Ids))]
    public async Task Both_ids_read_the_status(string kind, bool byServedId)
    {
        var (sent, served) = await StoreAsync(kind);
        var id = byServedId ? served : sent;

        (await V3Async(id))!["identifier"]!.GetValue<string>().Should().Be(served);
        var v1 = await AuthenticatedClient.GetFromJsonAsync<JsonArray>($"/api/v1/devicestatus.json?find[_id]={id}");
        v1!.Should().ContainSingle().Which!["_id"]!.GetValue<string>().Should().Be(served);
    }

    [Theory]
    [MemberData(nameof(Ids))]
    public async Task Both_ids_replace_the_status_whichever_the_body_restates(string kind, bool byServedId)
    {
        var (sent, served) = await StoreAsync(kind);
        var (id, other) = byServedId ? (served, sent) : (sent, served);

        foreach (var (restated, battery) in new[] { (other, 41), (id, 42), (null, 43) })
        {
            var put = await AuthenticatedClient.PutAsJsonAsync($"/api/v3/devicestatus/{id}", Document(restated, battery));

            put.StatusCode.Should().Be(HttpStatusCode.OK, await put.Content.ReadAsStringAsync());
            (await BatteriesAsync()).Should().Equal(battery);
            (await V3Async(served))!["identifier"]!.GetValue<string>().Should().Be(served);
            (await V3Async(sent)).Should().NotBeNull("the status keeps the id it was stored under");
        }
    }

    [Theory]
    [MemberData(nameof(Ids))]
    public async Task Both_ids_patch_the_status(string kind, bool byServedId)
    {
        var (sent, served) = await StoreAsync(kind);

        var patch = await AuthenticatedClient.PatchAsJsonAsync(
            $"/api/v3/devicestatus/{(byServedId ? served : sent)}", new JsonObject { ["uploader"] = new JsonObject { ["battery"] = 44 } });

        patch.StatusCode.Should().Be(HttpStatusCode.OK, await patch.Content.ReadAsStringAsync());
        (await BatteriesAsync()).Should().Equal(44);
    }

    public static TheoryData<string, bool, string> Deletes()
    {
        var data = new TheoryData<string, bool, string>();
        foreach (var kind in new[] { "uuid", "dashless uuid", "text" })
        {
            foreach (var version in new[] { "v1", "v3" })
            {
                data.Add(kind, false, version);
                data.Add(kind, true, version);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Deletes))]
    public async Task Both_ids_delete_the_status(string kind, bool byServedId, string version)
    {
        var (sent, served) = await StoreAsync(kind);

        var delete = await AuthenticatedClient.DeleteAsync($"/api/{version}/devicestatus/{(byServedId ? served : sent)}");

        delete.StatusCode.Should().Be(HttpStatusCode.OK, await delete.Content.ReadAsStringAsync());
        (await BatteriesAsync()).Should().BeEmpty();
        foreach (var id in new[] { sent, served })
            (await AuthenticatedClient.GetAsync($"/api/v3/devicestatus/{id}")).StatusCode.Should().Be(HttpStatusCode.Gone);
    }

    [Fact]
    public async Task A_replace_that_names_another_status_in_its_body_is_refused()
    {
        var (sent, _) = await StoreAsync("text");

        var put = await AuthenticatedClient.PutAsJsonAsync($"/api/v3/devicestatus/{sent}", Document("another", 41));

        put.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await put.Content.ReadAsStringAsync()).Should().Contain("ID mismatch");
        (await BatteriesAsync()).Should().Equal(70);
    }

    [Theory]
    [InlineData("v1")]
    [InlineData("v3")]
    [InlineData("v3 array")]
    public async Task A_status_posted_again_under_its_served_id_is_stored_once(string version)
    {
        var (sent, served) = await StoreAsync("text");
        var again = Document(served, 41);

        var post = await AuthenticatedClient.PostAsJsonAsync(
            $"/api/{version[..2]}/devicestatus", version == "v3" ? (JsonNode)again : new JsonArray(again));

        post.IsSuccessStatusCode.Should().BeTrue(await post.Content.ReadAsStringAsync());
        (await BatteriesAsync()).Should().Equal(41);
        (await V3Async(sent))!["identifier"]!.GetValue<string>().Should().Be(served);
    }

    [Theory]
    [InlineData("0001-01-01T00:00:00.000Z")]
    [InlineData("9999-12-31T23:59:59.000Z")]
    public async Task A_status_with_a_date_at_the_end_of_time_does_not_keep_the_others_from_being_settled(string createdAt)
    {
        var (_, served) = await StoreAsync("text");
        var odd = Document(null, 10);
        odd["created_at"] = createdAt;

        var post = await AuthenticatedClient.PostAsJsonAsync("/api/v1/devicestatus", new JsonArray(odd, Document(served, 41)));

        post.IsSuccessStatusCode.Should().BeTrue(await post.Content.ReadAsStringAsync());
        (await BatteriesAsync()).Should().Contain(41).And.NotContain(70);
    }

    [Fact]
    public async Task A_socket_add_under_the_served_id_leaves_the_status()
    {
        var (_, served) = await StoreAsync("text");
        var document = Document(served, 41);
        document["created_at"] = DateTime.UtcNow.AddMinutes(-10).ToString("yyyy-MM-ddTHH:mm:ss.fffZ");

        var response = await AuthenticatedClient.PostAsJsonAsync("/api/v4/legacy-socket", new JsonObject
        {
            ["event"] = "dbAdd",
            ["message"] = new JsonObject { ["collection"] = "devicestatus", ["data"] = document },
            ["authorized"] = true,
        });

        (await response.Content.ReadAsStringAsync()).Should().Be("[]");
        (await BatteriesAsync()).Should().Equal(70);
    }

    [Fact]
    public async Task A_deleted_status_posted_again_under_its_served_id_stays_deleted()
    {
        var (sent, served) = await StoreAsync("text");
        (await AuthenticatedClient.DeleteAsync($"/api/v3/devicestatus/{sent}")).StatusCode.Should().Be(HttpStatusCode.OK);

        await AuthenticatedClient.PostAsJsonAsync("/api/v1/devicestatus", new JsonArray(Document(served, 41)));

        (await BatteriesAsync()).Should().BeEmpty();
    }

    /// <summary>
    /// A status with no legacy id is served under its row's uuid, and an uploader may store another under that uuid.
    /// </summary>
    [Theory]
    [InlineData("put")]
    [InlineData("delete")]
    public async Task A_write_by_a_uuid_reaches_the_status_a_read_by_it_serves(string write)
    {
        var at = DateTime.UtcNow.AddMinutes(-30);
        var row = Guid.CreateVersion7();
        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
        {
            db.UploaderSnapshots.Add(new UploaderSnapshotEntity
            {
                Id = row,
                TenantId = Fixture.TenantId,
                Timestamp = at,
                Battery = 10,
                Device = "connector",
                CorrelationId = Guid.CreateVersion7(),
            });
            await db.SaveChangesAsync();
        }

        var other = Document(null, 70);
        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
        {
            db.UploaderSnapshots.Add(new UploaderSnapshotEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = Fixture.TenantId,
                Timestamp = at.AddMinutes(5),
                Battery = 70,
                Device = "other",
                LegacyId = row.ToString(),
                CorrelationId = Guid.CreateVersion7(),
            });
            await db.SaveChangesAsync();
        }

        (await V3Async(row.ToString()))!["uploader"]!["battery"]!.GetValue<int>().Should().Be(10);

        other["created_at"] = at.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
        other["device"] = "connector";
        other["uploader"] = new JsonObject { ["battery"] = 11 };
        var response = write == "put"
            ? await AuthenticatedClient.PutAsJsonAsync($"/api/v3/devicestatus/{row}", other)
            : await AuthenticatedClient.DeleteAsync($"/api/v3/devicestatus/{row}");

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        (await BatteriesAsync()).Should().BeEquivalentTo(write == "put" ? new[] { 70, 11 } : [70]);
    }

    private async Task<(string Sent, string Served)> StoreAsync(string kind)
    {
        var sent = kind switch
        {
            "uuid" => Guid.NewGuid().ToString(),
            "dashless uuid" => Guid.NewGuid().ToString("N"),
            _ => $"status-{Guid.NewGuid():N}",
        };
        var response = await AuthenticatedClient.PostAsJsonAsync("/api/v3/devicestatus", Document(sent, 70));
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        var served = JsonNode.Parse(await response.Content.ReadAsStringAsync())!["identifier"]!.GetValue<string>();
        MongoObjectId.IsObjectId(served).Should().BeTrue();
        served.Should().NotBe(sent);
        return (sent, served);
    }

    private JsonObject Document(string? id, int battery)
    {
        var document = new JsonObject
        {
            ["app"] = "test",
            ["device"] = "test://client-id",
            ["created_at"] = _createdAt,
            ["uploader"] = new JsonObject { ["battery"] = battery },
        };
        if (id is not null)
            document["_id"] = id;
        return document;
    }

    private async Task<JsonNode?> V3Async(string id)
    {
        var response = await AuthenticatedClient.GetAsync($"/api/v3/devicestatus/{id}");
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return JsonNode.Parse(await response.Content.ReadAsStringAsync())!["result"];
    }

    private async Task<List<int>> BatteriesAsync()
    {
        var statuses = await AuthenticatedClient.GetFromJsonAsync<JsonArray>("/api/v1/devicestatus.json?count=10");
        return [.. statuses!.Select(s => s!["uploader"]!["battery"]!.GetValue<int>())];
    }
}
