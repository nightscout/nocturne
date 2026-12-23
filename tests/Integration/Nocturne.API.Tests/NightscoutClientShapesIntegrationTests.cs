using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Nocturne.API.Tests.Integration.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// Shapes Nightscout 15.0.9 takes and answers on v1 and v2 that a client depends on: a field it refuses
/// a record without, an empty queue it uploads, an id it edits and deletes by.
/// </summary>
[Collection(ApiIntegrationShards.Five)]
[Trait("Category", "Integration")]
public class NightscoutClientShapesIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private static readonly DateTimeOffset Recent =
        DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.AddMinutes(-30).ToUnixTimeSeconds());

    /// <summary>NightscoutKit reads no bolus without <c>programmed</c>, so LoopCaregiver lists none.</summary>
    [Theory]
    [InlineData("Correction Bolus", null)]
    [InlineData("Meal Bolus", 20.0)]
    public async Task ABolus_IsServedWithTheProgrammedAndUnabsorbedInsulinItWasSentWith(string eventType, double? carbs)
    {
        await PostAsync("/api/v1/treatments", new
        {
            eventType, carbs, insulin = 1.05, programmed = 1.5, unabsorbed = 0.25, type = "normal",
            enteredBy = "loop://iPhone", syncIdentifier = "client-shape-bolus",
            created_at = Recent.ToString("O"), timestamp = Recent.ToString("O"),
        });

        var v1 = (await GetAsync("/api/v1/treatments")).EnumerateArray().Should().ContainSingle().Subject;
        var v3 = (await GetAsync("/api/v3/treatments")).GetProperty("result").EnumerateArray().Should().ContainSingle().Subject;

        foreach (var served in new[] { v1, v3 })
        {
            served.GetProperty("programmed").GetDouble().Should().Be(1.5);
            served.GetProperty("unabsorbed").GetDouble().Should().Be(0.25);
        }
    }

    [Fact]
    public async Task ABolusSentWithNoProgrammedInsulin_IsServedWithNone()
    {
        await PostAsync("/api/v1/treatments",
            new { eventType = "Correction Bolus", insulin = 1.0, created_at = Recent.ToString("O") });

        var served = (await GetAsync("/api/v1/treatments")).EnumerateArray().Should().ContainSingle().Subject;

        served.TryGetProperty("programmed", out _).Should().BeFalse();
        served.TryGetProperty("unabsorbed", out _).Should().BeFalse();
    }

    [Theory]
    [InlineData("entries")]
    [InlineData("treatments")]
    [InlineData("devicestatus")]
    [InlineData("food")]
    [InlineData("activity")]
    public async Task AnEmptyUpload_IsAnsweredWithAnEmptyList(string collection)
    {
        var answer = await PostAsync($"/api/v1/{collection}", Array.Empty<object>());

        answer.ValueKind.Should().Be(JsonValueKind.Array);
        answer.GetArrayLength().Should().Be(0);
    }

    [Theory]
    [InlineData("treatments")]
    [InlineData("devicestatus")]
    [InlineData("food")]
    [InlineData("activity")]
    public async Task AnUploadOfNullsAlone_IsRefused(string collection)
    {
        using var response = await AuthenticatedClient.PostAsJsonAsync($"/api/v1/{collection}", new object?[] { null });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task AV3EditOfABolus_KeepsItsProgrammedInsulin()
    {
        await PostAsync("/api/v1/treatments",
            new { eventType = "Correction Bolus", insulin = 1.0, programmed = 1.5, created_at = Recent.ToString("O") });
        var id = (await GetAsync("/api/v3/treatments")).GetProperty("result")[0].GetProperty("identifier").GetString();

        using var patch = await AuthenticatedClient.PatchAsJsonAsync($"/api/v3/treatments/{id}", new { insulin = 1.2 });
        patch.IsSuccessStatusCode.Should().BeTrue(await patch.Content.ReadAsStringAsync());

        var served = (await GetAsync("/api/v1/treatments")).EnumerateArray().Should().ContainSingle().Subject;
        served.GetProperty("insulin").GetDouble().Should().Be(1.2);
        served.GetProperty("programmed").GetDouble().Should().Be(1.5);
    }

    [Fact]
    public async Task ASubject_IsListedUpdatedAndDeletedByItsUnderscoreId()
    {
        const string subjects = "/api/v2/authorization/subjects";
        var id = (await PostAsync(subjects, new { name = "client shape", roles = new[] { "readable" } }))
            .GetProperty("_id").GetString();
        id.Should().NotBeNullOrEmpty();

        var listed = (await GetAsync(subjects)).EnumerateArray().Single(s => s.GetProperty("name").GetString() == "client shape");
        listed.GetProperty("_id").GetString().Should().Be(id);

        using var update = await AuthenticatedClient.PutAsJsonAsync(
            subjects, new { _id = id, name = "client shape 2", roles = new[] { "readable" } });
        update.StatusCode.Should().Be(HttpStatusCode.OK, await update.Content.ReadAsStringAsync());

        using var delete = await AuthenticatedClient.DeleteAsync($"{subjects}/{id}");
        delete.IsSuccessStatusCode.Should().BeTrue();
        (await GetAsync(subjects)).EnumerateArray()
            .Should().NotContain(s => s.GetProperty("_id").GetString() == id);
    }

    [Fact]
    public async Task ARole_IsListedWithItsUnderscoreId() =>
        (await GetAsync("/api/v2/authorization/roles")).EnumerateArray().Should().NotBeEmpty()
            .And.OnlyContain(r => !string.IsNullOrEmpty(r.GetProperty("_id").GetString()));

    [Theory]
    [InlineData("?pretty")]
    [InlineData("?pretty=1")]
    [InlineData("?pretty=true")]
    public async Task Properties_TakeAnyValueOfPretty(string query)
    {
        (await GetAsync("/api/v2/properties" + query)).ValueKind.Should().Be(JsonValueKind.Object);
        (await GetAsync("/api/v2/properties/bgnow" + query)).ValueKind.Should().Be(JsonValueKind.Object);
    }

    private async Task<JsonElement> PostAsync(string path, object body)
    {
        using var response = await AuthenticatedClient.PostAsJsonAsync(path, body);
        return await ReadAsync(response);
    }

    private async Task<JsonElement> GetAsync(string path)
    {
        using var response = await AuthenticatedClient.GetAsync(path);
        return await ReadAsync(response);
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        response.IsSuccessStatusCode.Should().BeTrue(body);
        return JsonSerializer.Deserialize<JsonElement>(body);
    }
}
