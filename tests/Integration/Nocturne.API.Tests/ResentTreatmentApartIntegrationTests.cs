using System.Net.Http.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

[Collection(ApiIntegrationShards.Two)]
[Trait("Category", "Integration")]
public class ResentTreatmentApartIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private readonly string _at = DateTime.UtcNow.AddHours(-1).ToString("yyyy-MM-ddTHH:mm:ss.fffZ");

    [Theory]
    [InlineData("post", true, 0, false)]
    [InlineData("post", true, 0, true)]
    [InlineData("post", true, 10, false)]
    [InlineData("post", true, 10, true)]
    [InlineData("post", true, -1, false)]
    [InlineData("post", true, -1, true)]
    [InlineData("post", false, 0, false)]
    [InlineData("post", false, 0, true)]
    [InlineData("post", false, 10, false)]
    [InlineData("post", false, 10, true)]
    [InlineData("post", false, -1, false)]
    [InlineData("post", false, -1, true)]
    [InlineData("put", true, 0, false)]
    [InlineData("put", true, 0, true)]
    [InlineData("put", true, 10, false)]
    [InlineData("put", true, 10, true)]
    [InlineData("put", true, -1, false)]
    [InlineData("put", true, -1, true)]
    [InlineData("put", false, 0, false)]
    [InlineData("put", false, 0, true)]
    [InlineData("put", false, 10, false)]
    [InlineData("put", false, 10, true)]
    [InlineData("put", false, -1, false)]
    [InlineData("put", false, -1, true)]
    [InlineData("v3", true, 0, false)]
    [InlineData("v3", true, 0, true)]
    [InlineData("v3", true, 10, false)]
    [InlineData("v3", true, 10, true)]
    [InlineData("v3", true, -1, false)]
    [InlineData("v3", true, -1, true)]
    [InlineData("v3", false, 0, false)]
    [InlineData("v3", false, 0, true)]
    [InlineData("v3", false, 10, false)]
    [InlineData("v3", false, 10, true)]
    [InlineData("v3", false, -1, false)]
    [InlineData("v3", false, -1, true)]
    [InlineData("bulk", true, 0, false)]
    [InlineData("bulk", true, 0, true)]
    [InlineData("bulk", true, 10, false)]
    [InlineData("bulk", true, 10, true)]
    [InlineData("bulk", true, -1, false)]
    [InlineData("bulk", true, -1, true)]
    [InlineData("bulk", false, 0, false)]
    [InlineData("bulk", false, 0, true)]
    [InlineData("bulk", false, 10, false)]
    [InlineData("bulk", false, 10, true)]
    [InlineData("bulk", false, -1, false)]
    [InlineData("bulk", false, -1, true)]
    public async Task Calc(string way, bool both, double carbs, bool named)
    {
        await PostAsync("v1", Wizard(1, 10));
        await RowsAsync("sent");
        var group = Guid.CreateVersion7();
        await RegroupAsync("insulin/boluses", group);
        if (both) await RegroupAsync("nutrition/carbs", group);
        var moved = await ServedAsync();
        Dump("moved", moved);
        await RowsAsync("moved");
        var doc = carbs < 0 ? Wizard(1, 10) : Wizard(null, carbs == 0 ? null : carbs);
        if (named) doc[way is "v3" ? "identifier" : "_id"] = moved.Single(t => t!["eventType"]!.GetValue<string>() == "Bolus Wizard")!["_id"]!.GetValue<string>();
        await PostAsync(way, doc);
        Dump("resent", await ServedAsync());
        await RowsAsync("resent");
        true.Should().BeFalse();
    }

    private async Task RowsAsync(string name)
    {
        await using var conn = await OpenPostgresAsync();
        await conn.PinTenantAsync(Fixture.TenantId);
        foreach (var (t, v) in new[] { ("boluses", "insulin"), ("carb_intakes", "carbs"), ("bolus_calculations", "carb_input") })
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"SELECT id::text, right(correlation_id::text,6), right(legacy_id,8), {v}::text, deleted_at IS NOT NULL FROM {t} ORDER BY id";
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync()) Output.WriteLine($"   ROW {name} {t} {r[0].ToString()![..18]} g={r[1]} k={r[2]} v={r[3]} del={r[4]}");
        }
    }

    [Theory]
    [InlineData("v3", 2)]
    [InlineData("v3", 1)]
    [InlineData("post", 2)]
    [InlineData("v3", 5)]
    public async Task Two(string way, double resent)
    {
        var group = Guid.CreateVersion7();
        foreach (var insulin in new[] { 1, 2 })
            (await AuthenticatedClient.PostAsJsonAsync("/api/v4/insulin/boluses", new JsonObject { ["timestamp"] = _at, ["insulin"] = insulin, ["correlationId"] = group.ToString() })).IsSuccessStatusCode.Should().BeTrue();
        (await AuthenticatedClient.PostAsJsonAsync("/api/v4/nutrition/carbs", new JsonObject { ["timestamp"] = _at, ["carbs"] = 10, ["correlationId"] = group.ToString() })).IsSuccessStatusCode.Should().BeTrue();
        var served = await ServedAsync();
        Dump("sent", served);
        foreach (var type in served.Select(t => t!["eventType"]!.GetValue<string>()).Distinct().ToList())
        {
            var response = await PostAsync(way, new JsonObject { ["eventType"] = type, ["created_at"] = _at, ["date"] = DateTimeOffset.Parse(_at).ToUnixTimeMilliseconds(), ["insulin"] = resent });
            Dump("resent " + type, await ServedAsync());
        }
        true.Should().BeFalse();
    }

    private void Dump(string name, JsonArray a) => Output.WriteLine(name + ": " + string.Join(" | ", a.Select(t => string.Join(",", new[] { "_id", "id", "identifier", "eventType", "insulin", "carbs", "app", "enteredBy", "correlationId","legacyId" }.Where(k => t![k] is not null).Select(k => k + "=" + t![k])))));

    private JsonObject Wizard(double? insulin, double? carbs)
    {
        var t = new JsonObject { ["eventType"] = "Bolus Wizard", ["created_at"] = _at, ["date"] = DateTimeOffset.Parse(_at).ToUnixTimeMilliseconds(), ["boluscalc"] = new JsonObject { ["carbs"] = 10, ["insulin"] = 1.2 }, ["bg"] = 120, ["units"] = "mg/dl" };
        if (insulin is not null) t["insulin"] = insulin;
        if (carbs is not null) t["carbs"] = carbs;
        return t;
    }

    private async Task<HttpResponseMessage> PostAsync(string way, JsonObject t)
    {
        var r = way switch
        {
            "put" => await AuthenticatedClient.PutAsJsonAsync("/api/v1/treatments", t),
            "v3" => await AuthenticatedClient.PostAsJsonAsync("/api/v3/treatments", t),
            "bulk" => await AuthenticatedClient.PostAsJsonAsync("/api/v3/treatments/bulk", new JsonArray(t.DeepClone())),
            _ => await AuthenticatedClient.PostAsJsonAsync("/api/v1/treatments", new JsonArray(t.DeepClone())),
        };
        Output.WriteLine(way + " " + (int)r.StatusCode + " " + (await r.Content.ReadAsStringAsync()));
        return r;
    }

    private async Task RegroupAsync(string route, Guid group)
    {
        foreach (var row in await V4Async(route))
        {
            var body = row!.DeepClone().AsObject();
            body["timestamp"] = _at;
            body["correlationId"] = group.ToString();
            var r = await AuthenticatedClient.PutAsJsonAsync($"/api/v4/{route}/{row["id"]}", body);
            Output.WriteLine(route + " " + (int)r.StatusCode + (r.IsSuccessStatusCode ? "" : await r.Content.ReadAsStringAsync()));
        }
    }

    private async Task<JsonArray> ServedAsync() => JsonNode.Parse(await AuthenticatedClient.GetStringAsync("/api/v1/treatments?count=50"))!.AsArray();

    private async Task<JsonArray> V4Async(string route) =>
        JsonNode.Parse(await AuthenticatedClient.GetStringAsync($"/api/v4/{route}"))!["data"]!.AsArray();
}
