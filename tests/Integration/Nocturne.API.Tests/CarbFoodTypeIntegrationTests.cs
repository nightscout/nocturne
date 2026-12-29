using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Models;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// A carb uploaded through v1 with a <c>foodType</c> shows the same label on the v4 carb reads.
/// Each test anchors at its own year so the rows one test writes sit outside every window another reads.
/// </summary>
[Collection(ApiIntegrationShards.Five)]
[Trait("Category", "Integration")]
public class CarbFoodTypeIntegrationTests : ApiIntegrationTestBase
{
    public CarbFoodTypeIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
        : base(fixture, output) { }

    private static DateTimeOffset Anchor(int year) => new(year, 6, 1, 12, 0, 0, TimeSpan.Zero);

    private static string At(DateTimeOffset time) =>
        time.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

    private async Task PostCarbAsync(DateTimeOffset time, string? foodType)
    {
        var response = await CreateAuthenticatedClient().PostAsJsonAsync("/api/v1/treatments", new
        {
            eventType = "Carb Correction",
            carbs = 6,
            foodType,
            created_at = At(time),
            enteredBy = "test",
        });
        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private async Task<JsonElement[]> ReadV4CarbsAsync(DateTimeOffset time)
    {
        var from = Uri.EscapeDataString(At(time.AddHours(-1)));
        var to = Uri.EscapeDataString(At(time.AddHours(1)));
        var response = await CreateAuthenticatedClient().GetAsync($"/api/v4/nutrition/carbs?from={from}&to={to}");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("data").EnumerateArray().Select(e => e.Clone()).ToArray();
    }

    private async Task<string?> ReadV1FoodTypeAsync(DateTimeOffset time)
    {
        var from = Uri.EscapeDataString(At(time.AddHours(-1)));
        var to = Uri.EscapeDataString(At(time.AddHours(1)));
        var response = await CreateAuthenticatedClient().GetAsync(
            $"/api/v1/treatments?find[created_at][$gte]={from}&find[created_at][$lte]={to}");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var treatment = doc.RootElement.EnumerateArray().Single();
        return treatment.TryGetProperty("foodType", out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    [Fact]
    public async Task V1UploadedFoodType_IsOnTheV4ListAndById_AndMatchesV1()
    {
        var time = Anchor(2031);
        await PostCarbAsync(time, "🌮");

        var carbs = await ReadV4CarbsAsync(time);

        var carb = carbs.Should().ContainSingle().Subject;
        carb.GetProperty("foodType").GetString().Should().Be("🌮");
        (await ReadV1FoodTypeAsync(time)).Should().Be("🌮");

        var byId = await CreateAuthenticatedClient().GetAsync($"/api/v4/nutrition/carbs/{carb.GetProperty("id").GetGuid()}");
        byId.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await byId.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("foodType").GetString().Should().Be("🌮");
    }

    [Fact]
    public async Task SeveralFoodLines_GiveTheSameLabelOnV1AndV4()
    {
        var time = Anchor(2033);
        await PostCarbAsync(time, "🌮");
        var carbId = (await ReadV4CarbsAsync(time)).Single().GetProperty("id").GetGuid();

        var added = await CreateAuthenticatedClient().PostAsJsonAsync(
            $"/api/v4/nutrition/carbs/{carbId}/foods", new { carbs = 4, note = "rice" });
        added.StatusCode.Should().Be(HttpStatusCode.OK);

        var v4 = (await ReadV4CarbsAsync(time)).Single().GetProperty("foodType").GetString();
        v4.Should().Contain("🌮").And.Contain("rice").And.Contain(", ");
        (await ReadV1FoodTypeAsync(time)).Should().Be(v4);
    }

    [Fact]
    public async Task DeletedCarb_KeepsItsFoodTypeOnTheDeletedListAndAfterRestore()
    {
        var time = Anchor(2034);
        await PostCarbAsync(time, "🌮");
        var carbId = (await ReadV4CarbsAsync(time)).Single().GetProperty("id").GetGuid();
        var client = CreateAuthenticatedClient();

        (await client.DeleteAsync($"/api/v4/nutrition/carbs/{carbId}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await ReadV4CarbsAsync(time)).Should().BeEmpty();

        var deleted = await client.GetAsync("/api/v4/nutrition/carbs/deleted?limit=1000");
        deleted.StatusCode.Should().Be(HttpStatusCode.OK);
        using (var doc = JsonDocument.Parse(await deleted.Content.ReadAsStringAsync()))
        {
            doc.RootElement.GetProperty("data").EnumerateArray()
                .Should().ContainSingle(e => e.GetProperty("id").GetGuid() == carbId)
                .Which.GetProperty("foodType").GetString().Should().Be("🌮");
        }

        var restored = await client.PostAsync($"/api/v4/nutrition/carbs/{carbId}/restore", null);
        restored.StatusCode.Should().Be(HttpStatusCode.OK);
        using (var doc = JsonDocument.Parse(await restored.Content.ReadAsStringAsync()))
            doc.RootElement.GetProperty("foodType").GetString().Should().Be("🌮");

        (await ReadV4CarbsAsync(time)).Should().ContainSingle()
            .Which.GetProperty("foodType").GetString().Should().Be("🌮");
    }

    [Fact]
    public async Task BulkRestore_BringsDeletedCarbsBackWithTheirFoodType()
    {
        var time = Anchor(2035);
        await PostCarbAsync(time, "🌮");
        var carbId = (await ReadV4CarbsAsync(time)).Single().GetProperty("id").GetGuid();
        var client = CreateAuthenticatedClient();
        (await client.DeleteAsync($"/api/v4/nutrition/carbs/{carbId}")).StatusCode.Should().Be(HttpStatusCode.NoContent);

        var response = await client.PostAsJsonAsync("/api/v4/nutrition/carbs/restore", new[] { carbId, Guid.NewGuid() });

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("restored").EnumerateArray().Should().ContainSingle()
            .Which.GetProperty("foodType").GetString().Should().Be("🌮");
        doc.RootElement.GetProperty("conflicts").EnumerateArray().Should().BeEmpty();
        (await ReadV4CarbsAsync(time)).Should().ContainSingle();
    }

    [Fact]
    public async Task CarbWithNoFoodType_HasNullFoodTypeOnV4()
    {
        var time = Anchor(2032);
        await PostCarbAsync(time, null);

        var carbs = await ReadV4CarbsAsync(time);

        carbs.Should().ContainSingle().Which.GetProperty("foodType").ValueKind.Should().Be(JsonValueKind.Null);
    }

    private const string LoopId = "5e0000aa00000000000000f1";

    private async Task WriteLoopCarbAsync(HttpMethod method, DateTimeOffset time, double carbs, string? foodType)
    {
        var document = new JsonObject
        {
            ["_id"] = LoopId,
            ["eventType"] = "Carb Correction",
            ["carbs"] = carbs,
            ["created_at"] = At(time),
            ["enteredBy"] = "loop://iPhone",
            ["syncIdentifier"] = "food-label",
        };
        if (foodType is not null)
            document["foodType"] = foodType;
        var response = await AuthenticatedClient.SendAsync(
            new HttpRequestMessage(method, "/api/v1/treatments") { Content = JsonContent.Create(document) });
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
    }

    private async Task<JsonNode> BreakdownAsync(DateTimeOffset time)
    {
        var id = (await ReadV4CarbsAsync(time)).Single().GetProperty("id").GetGuid();
        return JsonNode.Parse(await AuthenticatedClient.GetStringAsync($"/api/v4/nutrition/carbs/{id}/foods"))!;
    }

    private static void ShouldHold(JsonNode breakdown, double unspecified, double excess, params (string? Label, double Carbs)[] lines)
    {
        breakdown["foods"]!.AsArray().Select(f => (f!["note"]?.GetValue<string>(), f["carbs"]!.GetValue<double>())).Should().BeEquivalentTo(lines);
        (breakdown["unspecifiedCarbs"]!.GetValue<double>(), breakdown["excessCarbs"]!.GetValue<double>()).Should().Be((unspecified, excess));
    }

    [Theory]
    [InlineData("Pasta", "Apple")]
    [InlineData("Pasta", "Pasta")]
    [InlineData("Pasta", null)]
    [InlineData(null, "Apple")]
    [InlineData(null, null)]
    public async Task TheLineAnUploadMade_FollowsAnEditOfItsApp(string? first, string? second)
    {
        var time = Anchor(2036);
        await WriteLoopCarbAsync(HttpMethod.Post, time, 45, first);
        await WriteLoopCarbAsync(HttpMethod.Put, time, 30, second);

        (await ReadV1FoodTypeAsync(time)).Should().Be(second);
        if (second is null)
            ShouldHold(await BreakdownAsync(time), 30, 0);
        else
            ShouldHold(await BreakdownAsync(time), 0, 0, (second, 30));

        await WriteLoopCarbAsync(HttpMethod.Put, time, 20, "Rice");
        ShouldHold(await BreakdownAsync(time), 0, 0, ("Rice", 20));
    }

    [Fact]
    public async Task ALineAPersonAdded_WhereTheUploadMadeNone_Stays()
    {
        var time = Anchor(2039);
        await WriteLoopCarbAsync(HttpMethod.Post, time, 45, null);
        await AgeRowsAsync();
        var id = (await ReadV4CarbsAsync(time)).Single().GetProperty("id").GetGuid();
        (await AuthenticatedClient.PostAsJsonAsync($"/api/v4/nutrition/carbs/{id}/foods", new { carbs = 45, note = "Lasagne" }))
            .IsSuccessStatusCode.Should().BeTrue();

        await WriteLoopCarbAsync(HttpMethod.Post, time, 45, null);
        ShouldHold(await BreakdownAsync(time), 0, 0, ("Lasagne", 45));
        await WriteLoopCarbAsync(HttpMethod.Put, time, 30, "Apple");
        ShouldHold(await BreakdownAsync(time), 0, 15, ("Lasagne", 45));
    }

    [Fact]
    public async Task ALineOfCarbsAPersonEntered_StaysWhenAnAppEditsThem()
    {
        var time = Anchor(2042);
        var created = await AuthenticatedClient.PostAsJsonAsync("/api/v4/nutrition/carbs", new { timestamp = time, carbs = 45 });
        created.IsSuccessStatusCode.Should().BeTrue(await created.Content.ReadAsStringAsync());
        var id = JsonNode.Parse(await created.Content.ReadAsStringAsync())!["id"]!.GetValue<Guid>();
        (await AuthenticatedClient.PostAsJsonAsync($"/api/v4/nutrition/carbs/{id}/foods", new { carbs = 45, note = "Pasta" }))
            .IsSuccessStatusCode.Should().BeTrue();

        var edited = await AuthenticatedClient.PutAsJsonAsync("/api/v1/treatments", new
        {
            _id = MongoObjectId.FromGuid(id),
            eventType = "Carb Correction",
            carbs = 30,
            created_at = At(time),
        });

        edited.StatusCode.Should().Be(HttpStatusCode.OK, await edited.Content.ReadAsStringAsync());
        ShouldHold(await BreakdownAsync(time), 0, 15, ("Pasta", 45));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ALineFromBeforeItsLabelWasKept_FollowsWhenTheUploadMadeIt(bool byTheUpload)
    {
        var time = Anchor(2040);
        await WriteLoopCarbAsync(HttpMethod.Post, time, 45, "Pasta");
        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
        {
            await db.Database.ExecuteSqlAsync($"UPDATE carb_intakes SET additional_properties = additional_properties - 'uploadedFoodType' WHERE legacy_id = {LoopId}");
        }
        if (!byTheUpload)
            await AgeRowsAsync();

        await WriteLoopCarbAsync(HttpMethod.Put, time, 30, "Apple");

        ShouldHold(await BreakdownAsync(time), 0, byTheUpload ? 0 : 15, byTheUpload ? ("Apple", 30) : ("Pasta", 45));
    }

    [Fact]
    public async Task AnUntouchedLine_FollowsAlsoAfterAPersonChangedTheCarbs()
    {
        var time = Anchor(2041);
        await WriteLoopCarbAsync(HttpMethod.Post, time, 45, "Pasta");
        var id = (await ReadV4CarbsAsync(time)).Single().GetProperty("id").GetGuid();
        (await AuthenticatedClient.PutAsJsonAsync($"/api/v4/nutrition/carbs/{id}", new { timestamp = time, carbs = 50 }))
            .IsSuccessStatusCode.Should().BeTrue();

        await WriteLoopCarbAsync(HttpMethod.Put, time, 30, "Apple");

        (await BreakdownAsync(time))["foods"]!.AsArray().Should().ContainSingle().Which!["note"]!.GetValue<string>().Should().Be("Apple");
    }

    private async Task AgeRowsAsync()
    {
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        await db.Database.ExecuteSqlAsync($"UPDATE carb_intakes SET sys_created_at = sys_created_at - interval '1 hour' WHERE legacy_id = {LoopId}");
    }

    [Theory]
    [InlineData("edit")]
    [InlineData("add")]
    public async Task ALineAPersonTouched_StaysAsTheyLeftIt_AndTheExcessIsSaid(string change)
    {
        var time = Anchor(2037);
        await WriteLoopCarbAsync(HttpMethod.Post, time, 45, "Pasta");
        var line = (await BreakdownAsync(time))["foods"]![0]!;
        var foods = $"/api/v4/nutrition/carbs/{line["carbIntakeId"]!.GetValue<Guid>()}/foods";
        var changed = change == "edit"
            ? await AuthenticatedClient.PutAsJsonAsync($"{foods}/{line["id"]!.GetValue<Guid>()}", new { carbs = 45, note = "Lasagne" })
            : await AuthenticatedClient.PostAsJsonAsync(foods, new { carbs = 5, note = "Bread" });
        changed.IsSuccessStatusCode.Should().BeTrue(await changed.Content.ReadAsStringAsync());

        for (var again = 0; again < 2; again++)
        {
            await WriteLoopCarbAsync(HttpMethod.Put, time, 30, again == 0 ? "Apple" : "Rice");
            if (change == "edit")
                ShouldHold(await BreakdownAsync(time), 0, 15, ("Lasagne", 45));
            else
                ShouldHold(await BreakdownAsync(time), 0, 20, ("Pasta", 45), ("Bread", 5));
        }
    }

    /// <summary>The edit of one treatment by an amount nobody eats leaves the others of its upload alone.</summary>
    [Fact]
    public async Task AnEditPastEveryAmount_LeavesTheRestOfItsUploadStored()
    {
        var time = Anchor(2039);
        var (carbId, tempId) = (Guid.NewGuid().ToString("N")[..24], Guid.NewGuid().ToString("N")[..24]);
        object Carbs(double grams) => new
        {
            _id = carbId, eventType = "Carb Correction", carbs = grams, foodType = "Pasta", created_at = At(time), enteredBy = "test",
        };
        var client = CreateAuthenticatedClient();
        (await client.PostAsJsonAsync("/api/v1/treatments", new[] { Carbs(45) })).StatusCode.Should().Be(HttpStatusCode.OK);

        var response = await client.PostAsJsonAsync("/api/v1/treatments", new[]
        {
            Carbs(1e300),
            new { _id = tempId, eventType = "Temp Basal", absolute = 1.2, duration = 30, created_at = At(time), enteredBy = "test" },
        });

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        await using var conn = await OpenPostgresAsync();
        await conn.PinTenantAsync(Fixture.TenantId);
        await using var command = conn.CreateCommand();
        command.CommandText = "SELECT count(*) FROM temp_basals WHERE legacy_id = @id AND deleted_at IS NULL";
        command.Parameters.AddWithValue("id", tempId);
        (await command.ExecuteScalarAsync()).Should().Be(1L);
    }

    [Fact]
    public async Task ALineAPersonRemoved_StaysRemoved()
    {
        var time = Anchor(2038);
        await WriteLoopCarbAsync(HttpMethod.Post, time, 45, "Pasta");
        var line = (await BreakdownAsync(time))["foods"]![0]!;
        (await AuthenticatedClient.DeleteAsync(
            $"/api/v4/nutrition/carbs/{line["carbIntakeId"]!.GetValue<Guid>()}/foods/{line["id"]!.GetValue<Guid>()}")).IsSuccessStatusCode.Should().BeTrue();

        await WriteLoopCarbAsync(HttpMethod.Put, time, 45, "Pasta");
        await WriteLoopCarbAsync(HttpMethod.Put, time, 30, "Apple");

        ShouldHold(await BreakdownAsync(time), 30, 0);
    }
}
