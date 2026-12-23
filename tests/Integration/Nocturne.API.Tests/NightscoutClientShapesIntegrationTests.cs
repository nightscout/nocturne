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
/// a record without, a batch it would send again forever, an id it edits and deletes by.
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

    [Fact]
    public async Task ATreatmentWithANumericCreatedAt_IsStoredAtThatTimeWithTheRestOfItsBatch()
    {
        var earlier = Recent.AddMinutes(-5);
        await PostAsync("/api/v1/treatments", new object[]
        {
            new { eventType = "Correction Bolus", insulin = 1.0, created_at = Recent.ToUnixTimeMilliseconds() },
            new { eventType = "Carb Correction", carbs = 12, created_at = earlier.ToString("O") },
        });

        (await CreatedAtsAsync("/api/v1/treatments")).Should().Equal(Wire(Recent), Wire(earlier));
    }

    [Fact]
    public async Task ADeviceStatusWithANumericCreatedAt_IsStoredAtThatTime()
    {
        await PostAsync("/api/v1/devicestatus",
            new { device = "test://phone", uploaderBattery = 50, created_at = Recent.ToUnixTimeMilliseconds() });

        (await CreatedAtsAsync("/api/v1/devicestatus")).Should().Equal(Wire(Recent));
    }

    [Fact]
    public async Task ADeviceStatus_KeepsTheTransmitterAndRadioKeysNocturneDoesNotModel()
    {
        await PostAsync("/api/v1/devicestatus", new
        {
            device = "xdripjs://rig",
            created_at = Recent.ToString("O"),
            xdripjs = new { state = 6, stateString = "OK", stateStringShort = "ok", txId = "8ABCDE", voltagea = 300 },
            radioAdapter = new { pumpRSSI = -60, hardware = "RileyLink", frequency = 916.6 },
        });

        var served = (await GetAsync("/api/v1/devicestatus")).EnumerateArray().Should().ContainSingle().Subject;

        served.GetProperty("xdripjs").GetProperty("state").GetInt32().Should().Be(6);
        served.GetProperty("xdripjs").GetProperty("stateStringShort").GetString().Should().Be("ok");
        served.GetProperty("xdripjs").GetProperty("txId").GetString().Should().Be("8ABCDE");
        served.GetProperty("radioAdapter").GetProperty("pumpRSSI").GetInt32().Should().Be(-60);
        served.GetProperty("radioAdapter").GetProperty("hardware").GetString().Should().Be("RileyLink");
        served.GetProperty("radioAdapter").GetProperty("frequency").GetDouble().Should().Be(916.6);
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

    [Theory]
    [InlineData("?pretty")]
    [InlineData("?pretty=1")]
    [InlineData("?pretty=true")]
    public async Task Properties_TakeAnyValueOfPretty(string query)
    {
        (await GetAsync("/api/v2/properties" + query)).ValueKind.Should().Be(JsonValueKind.Object);
        (await GetAsync("/api/v2/properties/bgnow" + query)).ValueKind.Should().Be(JsonValueKind.Object);
    }

    private static string Wire(DateTimeOffset time) => time.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");

    private async Task<string?[]> CreatedAtsAsync(string path) =>
        [.. (await GetAsync(path)).EnumerateArray().Select(d => d.GetProperty("created_at").GetString())];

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
