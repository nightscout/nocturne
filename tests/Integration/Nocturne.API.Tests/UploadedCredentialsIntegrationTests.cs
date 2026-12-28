using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Models;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// A <c>secret</c> or <c>token</c> at the top level of an uploaded record is in no answer, no read and no table,
/// whichever legacy write carried it.
/// </summary>
[Collection(ApiIntegrationShards.Three)]
[Trait("Category", "Integration")]
public class UploadedCredentialsIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private readonly string _marker = $"hidden{Guid.NewGuid():N}";
    private readonly DateTimeOffset _at = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.AddHours(-3).ToUnixTimeSeconds());

    public static TheoryData<string> Collections() => ["treatments", "devicestatus", "profile", "activity"];

    public static TheoryData<string> V3Collections() => ["treatments", "devicestatus", "profile"];

    private JsonObject Document(string collection, string id)
    {
        var at = IsoTimestamp.Format(_at.UtcDateTime);
        var document = JsonNode.Parse(collection switch
        {
            "treatments" => """{"eventType":"Note","notes":"synthetic"}""",
            "devicestatus" => """{"device":"synthetic","uploader":{"battery":80},"pump":{"reservoir":50,"token":"kept-nested"}}""",
            "activity" => """{"type":"exercise","duration":30}""",
            _ => """{"defaultProfile":"Default","units":"mg/dl","store":{"Default":{"dia":5,"timezone":"UTC","units":"mg/dl","basal":[{"time":"00:00","value":0.9}],"carbratio":[{"time":"00:00","value":8}],"sens":[{"time":"00:00","value":35}],"target_low":[{"time":"00:00","value":100}],"target_high":[{"time":"00:00","value":100}]}}}""",
        })!.AsObject();
        document["_id"] = id;
        document["created_at"] = at;
        document["app"] = "synthetic";
        if (collection == "profile")
            document["startDate"] = at;
        document["otherField"] = "kept-other";
        document["deviceToken"] = "kept-device";
        return document;
    }

    private JsonObject WithCredentials(JsonObject document)
    {
        document["secret"] = _marker;
        document["token"] = new JsonObject { ["a"] = _marker };
        return document;
    }

    private JsonObject V3(JsonObject document)
    {
        document["identifier"] = document["_id"]!.DeepClone();
        document.Remove("_id");
        document["date"] = _at.ToUnixTimeMilliseconds();
        return document;
    }

    private static StringContent Json(JsonNode body) => new(body.ToJsonString(), Encoding.UTF8, "application/json");

    private async Task SendAsync(HttpMethod method, string path, JsonNode body)
    {
        using var response = await AuthenticatedClient.SendAsync(new HttpRequestMessage(method, path) { Content = Json(body) });
        var answer = await response.Content.ReadAsStringAsync();
        response.IsSuccessStatusCode.Should().BeTrue($"{method} {path} answered {(int)response.StatusCode} {answer}");
        answer.Should().NotContain(_marker);
    }

    private Task SocketAsync(string socketEvent, string collection, string? id, JsonNode data) =>
        SendAsync(HttpMethod.Post, "/api/v4/legacy-socket", new JsonObject
        {
            ["event"] = socketEvent,
            ["message"] = new JsonObject { ["collection"] = collection, ["_id"] = id, ["data"] = data },
            ["authorized"] = true,
        });

    private async Task ShouldServeTheRestAsync(string collection, string id, bool v3 = true)
    {
        var served = await AuthenticatedClient.GetStringAsync($"/api/v1/{(collection == "profile" ? "profiles" : collection)}.json?count=50");
        served.Should().Contain("kept-other").And.Contain("kept-device").And.NotContain(_marker);
        if (collection == "devicestatus")
            served.Should().Contain("kept-nested");
        if (collection != "activity" && v3)
            (await AuthenticatedClient.GetStringAsync($"/api/v3/{collection}/{id}")).Should().Contain("kept-other").And.NotContain(_marker);
        (await CopiesAsync()).Should().BeEmpty();
    }

    /// <summary>
    /// Every table that holds the value anywhere. An edit of a device status replaces its extras row, and the old one
    /// stays, deleted and as it was, so only the live ones count.
    /// </summary>
    private async Task<List<string>> CopiesAsync()
    {
        await using var conn = await OpenPostgresAsync();
        await conn.PinTenantAsync(Fixture.TenantId);
        var columns = new List<(string Table, string Column)>();
        await using (var read = new NpgsqlCommand(
            """
            SELECT c.table_name, c.column_name FROM information_schema.columns c
            JOIN information_schema.tables t ON t.table_schema = c.table_schema AND t.table_name = c.table_name AND t.table_type = 'BASE TABLE'
            WHERE c.table_schema = 'public' AND c.data_type IN ('jsonb', 'json', 'text', 'character varying')
            """, conn))
        await using (var reader = await read.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
                columns.Add((reader.GetString(0), reader.GetString(1)));
        }

        columns.Should().Contain(("mutation_audit_log", "changes")).And.Contain(("notes", "additional_properties"));
        var copies = new List<string>();
        foreach (var table in columns.GroupBy(c => c.Table))
        {
            var holds = string.Join(" OR ", table.Select(c => $"\"{c.Column}\"::text LIKE '%{_marker}%'"));
            await using var find = new NpgsqlCommand($"SELECT count(*) FROM \"{table.Key}\" WHERE ({holds}){(table.Key == "device_status_extras" ? " AND deleted_at IS NULL" : "")}", conn);
            if ((long)(await find.ExecuteScalarAsync())! > 0)
                copies.Add(table.Key);
        }

        return copies;
    }

    [Theory]
    [MemberData(nameof(Collections))]
    public async Task AV1Write_StoresNeither(string collection)
    {
        var id = MongoObjectId.NewObjectId();

        await SendAsync(HttpMethod.Post, $"/api/v1/{collection}", WithCredentials(Document(collection, id)));
        await ShouldServeTheRestAsync(collection, id);

        // v1 has no PUT of a device status.
        if (collection == "devicestatus")
            return;
        await SendAsync(HttpMethod.Put, $"/api/v1/{collection}", WithCredentials(Document(collection, id)));
        await ShouldServeTheRestAsync(collection, id);
    }

    [Theory]
    [MemberData(nameof(V3Collections))]
    public async Task AV3Write_StoresNeither(string collection)
    {
        var id = MongoObjectId.NewObjectId();

        await SendAsync(HttpMethod.Post, $"/api/v3/{collection}", V3(WithCredentials(Document(collection, id))));
        await ShouldServeTheRestAsync(collection, id);

        await SendAsync(HttpMethod.Put, $"/api/v3/{collection}/{id}", V3(WithCredentials(Document(collection, id))));
        await ShouldServeTheRestAsync(collection, id);

        await SendAsync(HttpMethod.Patch, $"/api/v3/{collection}/{id}", new JsonObject { ["secret"] = _marker });
        await SendAsync(HttpMethod.Patch, $"/api/v3/{collection}/{id}", WithCredentials(new JsonObject { ["patched"] = 1 }));
        await ShouldServeTheRestAsync(collection, id);
    }

    [Theory]
    [MemberData(nameof(Collections))]
    public async Task ASocketWrite_StoresAndAnswersNeither(string collection)
    {
        var id = MongoObjectId.NewObjectId();

        await SocketAsync("dbAdd", collection, null, WithCredentials(Document(collection, id)));
        await ShouldServeTheRestAsync(collection, id, v3: false);

        await SocketAsync("dbUpdate", collection, id, WithCredentials(new JsonObject { ["patched"] = 1 }));
        await SocketAsync("dbUpdate", collection, id, new JsonObject { ["token"] = _marker });
        await SocketAsync("dbUpdate", collection, id, new JsonObject { ["token.a"] = _marker });
        await ShouldServeTheRestAsync(collection, id, v3: false);
    }

    [Fact]
    public async Task EveryDocumentOfAList_LosesThem()
    {
        var documents = new JsonArray([.. Enumerable.Range(0, 3).Select(i =>
        {
            var document = WithCredentials(Document("treatments", MongoObjectId.NewObjectId()));
            document["created_at"] = IsoTimestamp.Format(_at.AddMinutes(i).UtcDateTime);
            return (JsonNode)document;
        })]);

        await SendAsync(HttpMethod.Post, "/api/v1/treatments", documents);

        (await CopiesAsync()).Should().BeEmpty();
    }

    /// <summary>The columns a record stored before the removal holds them in, by the object they are under.</summary>
    private static readonly Dictionary<string, (string Table, string Column, string Path)> StoredIn = new()
    {
        ["treatments"] = ("notes", "additional_properties", "{uploadedRest,fields}"),
        ["devicestatus"] = ("device_status_extras", "extras", "{}"),
        ["activity"] = ("state_spans", "metadata", "{additionalProperties}"),
        ["profile"] = ("therapy_settings", "additional_properties", "{extensionData}"),
    };

    private async Task StoreAsBeforeAsync(string collection)
    {
        var (table, column, path) = StoredIn[collection];
        await using var conn = await OpenPostgresAsync();
        await conn.PinTenantAsync(Fixture.TenantId);
        var both = $$"""{"secret":"{{_marker}}","token":"{{_marker}}"}""";
        var value = path == "{}"
            ? $"{column} || '{both}'::jsonb"
            : $"jsonb_set({column}, '{path}', ({column} #> '{path}') || '{both}'::jsonb)";
        await using var write = new NpgsqlCommand($"UPDATE {table} SET {column} = {value} WHERE {column}::text LIKE '%kept-other%'", conn);
        (await write.ExecuteNonQueryAsync()).Should().BePositive();
        (await CopiesAsync()).Should().Equal(table);
    }

    [Theory]
    [MemberData(nameof(Collections))]
    public async Task AChangeOfAnotherField_RemovesTheStoredOnes_AndLeavesNoCopy(string collection)
    {
        var id = MongoObjectId.NewObjectId();
        await SendAsync(HttpMethod.Post, $"/api/v1/{collection}", Document(collection, id));

        if (collection != "activity")
        {
            await StoreAsBeforeAsync(collection);
            await SendAsync(HttpMethod.Patch, $"/api/v3/{collection}/{id}", new JsonObject { ["patched"] = 1 });
            await ShouldServeTheRestAsync(collection, id);
        }

        // The stored token is a text, which a dotted key could not run through.
        await StoreAsBeforeAsync(collection);
        await SocketAsync("dbUpdate", collection, id, new JsonObject { ["token.a"] = 1 });
        await ShouldServeTheRestAsync(collection, id, v3: false);
    }

    [Fact]
    public async Task AnUploadThatCannotBeRead_IsKeptWithoutThem()
    {
        var document = V3(WithCredentials(Document("treatments", MongoObjectId.NewObjectId())));
        document["insulin"] = "2,5U";

        using var response = await AuthenticatedClient.PostAsync("/api/v3/treatments", Json(document));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await AuthenticatedClient.GetStringAsync("/api/v4/rejected-uploads")).Should().Contain("2,5U").And.NotContain(_marker);
        (await CopiesAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task ASecretOnlyInTheBody_SignsNothingInAndStoresNothing()
    {
        var document = Document("treatments", MongoObjectId.NewObjectId());
        document["secret"] = TestApiSecret;
        document["notes"] = _marker;

        using var response = await ApiClient.PostAsync("/api/v1/treatments", Json(document));

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await CopiesAsync()).Should().BeEmpty();
    }
}
