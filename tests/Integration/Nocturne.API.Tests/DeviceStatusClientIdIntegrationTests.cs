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
