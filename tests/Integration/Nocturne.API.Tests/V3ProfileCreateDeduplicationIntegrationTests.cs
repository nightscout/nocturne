using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Nocturne.API.Tests.Integration.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// A v3 profile create whose identifier names a stored profile replaces it as a PUT does and is answered as a
/// deduplication; a create whose identifier names a deleted profile writes nothing.
/// </summary>
[Collection(ApiIntegrationShards.Five)]
[Trait("Category", "Integration")]
public class V3ProfileCreateDeduplicationIntegrationTests : ApiIntegrationTestBase
{
    private readonly string Id = Guid.NewGuid().ToString("N")[..24];

    public V3ProfileCreateDeduplicationIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
        : base(fixture, output) { }

    private static readonly string CreatedAt = DateTimeOffset.UtcNow.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
    private static readonly long Date = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private static readonly string StartDate = DateTimeOffset.UtcNow.AddHours(-1).UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");

    private static object StoreData(double dia) => new
    {
        dia,
        carbratio = new[] { new { time = "00:00", value = 10, timeAsSeconds = 0 } },
        sens = new[] { new { time = "00:00", value = 50, timeAsSeconds = 0 } },
        basal = new[] { new { time = "00:00", value = 1.0, timeAsSeconds = 0 } },
        target_low = new[] { new { time = "00:00", value = 80, timeAsSeconds = 0 } },
        target_high = new[] { new { time = "00:00", value = 120, timeAsSeconds = 0 } },
        units = "mg/dl",
        timezone = "UTC",
    };

    private JsonObject Document(string idField, params string[] stores)
    {
        var document = JsonSerializer.SerializeToNode(new
        {
            created_at = CreatedAt,
            date = Date,
            defaultProfile = stores[0],
            startDate = StartDate,
            store = stores.ToDictionary(store => store, _ => StoreData(3)),
        })!.AsObject();
        document[idField] = Id;
        return document;
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    private async Task<string[]> StoresAsync(HttpClient client)
    {
        var response = await client.GetAsync($"/api/v3/profile/{Id}");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return (await ReadAsync(response)).GetProperty("result").GetProperty("store").EnumerateObject()
            .Select(store => store.Name).Order().ToArray();
    }

    [Theory]
    [InlineData("_id")]
    [InlineData("identifier")]
    public async Task ACreateOfAStoredId_ReplacesTheDocument_AndAnswersADeduplication(string idField)
    {
        var client = CreateAuthenticatedClient();
        var first = await client.PostAsJsonAsync("/api/v3/profile", Document(idField, "A", "B"));
        first.StatusCode.Should().Be(HttpStatusCode.Created, await first.Content.ReadAsStringAsync());
        (await StoresAsync(client)).Should().Equal("A", "B");

        var second = await client.PostAsJsonAsync("/api/v3/profile", Document(idField, "A"));

        second.StatusCode.Should().Be(HttpStatusCode.OK, await second.Content.ReadAsStringAsync());
        var answer = await ReadAsync(second);
        answer.GetProperty("isDeduplication").GetBoolean().Should().BeTrue();
        answer.GetProperty("identifier").GetString().Should().Be(Id);
        (await StoresAsync(client)).Should().Equal(["A"], "the store the second document dropped is deleted");
        var listed = (await ReadAsync(await client.GetAsync("/api/v3/profile?limit=100"))).GetProperty("result").EnumerateArray();
        listed.Should().ContainSingle();
    }

    [Fact]
    public async Task ACreateOfAStoredId_ThatChangesAnImmutableField_IsRefusedAsAPutIs()
    {
        var client = CreateAuthenticatedClient();
        (await client.PostAsJsonAsync("/api/v3/profile", Document("_id", "A", "B"))).StatusCode.Should().Be(HttpStatusCode.Created);
        var changed = Document("_id", "A");
        changed["date"] = Date - 60_000;

        var response = await client.PostAsJsonAsync("/api/v3/profile", changed);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, await response.Content.ReadAsStringAsync());
        (await StoresAsync(client)).Should().Equal("A", "B");
    }

    [Fact]
    public async Task ACreateOfADeletedId_AnswersADeduplication_AndWritesNothing()
    {
        var client = CreateAuthenticatedClient();
        (await client.PostAsJsonAsync("/api/v3/profile", Document("_id", "A", "B"))).StatusCode.Should().Be(HttpStatusCode.Created);
        (await client.DeleteAsync($"/api/v3/profile/{Id}")).StatusCode.Should().Be(HttpStatusCode.OK);
        var defaultBefore = await DefaultsAsync(client);

        var response = await client.PostAsJsonAsync("/api/v3/profile", Document("_id", "A", "C"));

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var answer = await ReadAsync(response);
        answer.GetProperty("isDeduplication").GetBoolean().Should().BeTrue();
        answer.GetProperty("identifier").GetString().Should().Be(Id);
        (await client.GetAsync($"/api/v3/profile/{Id}")).StatusCode.Should().Be(HttpStatusCode.Gone, "the store the re-post added is not written");
        (await ReadAsync(await client.GetAsync("/api/v3/profile?limit=100"))).GetProperty("result").EnumerateArray().Should().BeEmpty();
        (await DefaultsAsync(client)).Should().Be(defaultBefore);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACreateOfAnErasedDocument_UnderItsServedIdOrItsStoredIdWithANewStore_AnswersADeduplication_AndWritesNothing(
        bool underServedId)
    {
        var stored = Guid.NewGuid().ToString();
        var sentAs = underServedId ? Nocturne.Core.Models.MongoObjectId.Coerce(stored)! : stored;
        var client = CreateAuthenticatedClient();
        var original = Document("_id", "A");
        original["_id"] = stored;
        (await client.PostAsJsonAsync("/api/v3/profile", original)).StatusCode.Should().Be(HttpStatusCode.Created);
        (await client.DeleteAsync($"/api/v3/profile/{stored}?permanent=true")).StatusCode.Should().Be(HttpStatusCode.OK);
        var resent = Document("_id", "A", "C");
        resent["_id"] = sentAs;

        var response = await client.PostAsJsonAsync("/api/v3/profile", resent);

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var answer = await ReadAsync(response);
        answer.GetProperty("isDeduplication").GetBoolean().Should().BeTrue();
        answer.GetProperty("identifier").GetString().Should().Be(Nocturne.Core.Models.MongoObjectId.Coerce(stored), "a v3 answer names a document by the id it is served as");
        (await ReadAsync(await client.GetAsync("/api/v3/profile?limit=100"))).GetProperty("result").EnumerateArray().Should().BeEmpty();
    }

    [Theory]
    [InlineData("")]
    [InlineData("Snapshot@@@@@1700000000")]
    public async Task ACreateOfADeletedId_WithNoWritableStore_AnswersADeduplication_AndWritesNothing(string switchStore)
    {
        var client = CreateAuthenticatedClient();
        (await client.PostAsJsonAsync("/api/v3/profile", Document("_id", "A"))).StatusCode.Should().Be(HttpStatusCode.Created);
        (await client.DeleteAsync($"/api/v3/profile/{Id}")).StatusCode.Should().Be(HttpStatusCode.OK);
        var resent = Document("_id", "A");
        resent["store"] = switchStore.Length == 0
            ? new JsonObject()
            : new JsonObject { [switchStore] = JsonSerializer.SerializeToNode(StoreData(3)) };

        var response = await client.PostAsJsonAsync("/api/v3/profile", resent);

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        (await ReadAsync(response)).GetProperty("isDeduplication").GetBoolean().Should().BeTrue();
        (await client.GetAsync($"/api/v3/profile/{Id}")).StatusCode.Should().Be(HttpStatusCode.Gone);
        (await ReadAsync(await client.GetAsync("/api/v3/profile?limit=100"))).GetProperty("result").EnumerateArray().Should().BeEmpty();
    }

    [Fact]
    public async Task ACreateOfADeletedId_DoesNotMoveTheDefaultProfileOfAnotherDocument()
    {
        var client = CreateAuthenticatedClient();
        var other = new JsonObject
        {
            ["_id"] = Guid.NewGuid().ToString("N")[..24],
            ["created_at"] = CreatedAt,
            ["date"] = Date,
            ["defaultProfile"] = "Other",
            ["startDate"] = DateTimeOffset.UtcNow.AddHours(-3).UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
            ["store"] = JsonSerializer.SerializeToNode(new Dictionary<string, object> { ["Other"] = StoreData(3) }),
        };
        (await client.PostAsJsonAsync("/api/v3/profile", other)).StatusCode.Should().Be(HttpStatusCode.Created);
        (await client.PostAsJsonAsync("/api/v3/profile", Document("_id", "A"))).StatusCode.Should().Be(HttpStatusCode.Created);
        (await client.DeleteAsync($"/api/v3/profile/{Id}")).StatusCode.Should().Be(HttpStatusCode.OK);
        var defaultBefore = await DefaultsAsync(client);

        (await client.PostAsJsonAsync("/api/v3/profile", Document("_id", "A"))).StatusCode.Should().Be(HttpStatusCode.OK);

        (await DefaultsAsync(client)).Should().Be(defaultBefore);
        defaultBefore.Should().Contain("Other");
    }

    private static async Task<string> DefaultsAsync(HttpClient client)
    {
        var listed = (await ReadAsync(await client.GetAsync("/api/v3/profile?limit=100"))).GetProperty("result").EnumerateArray();
        return string.Join(",", listed.Select(d => d.GetProperty("identifier").GetString() + ":" + d.GetProperty("defaultProfile").GetString()));
    }
}
