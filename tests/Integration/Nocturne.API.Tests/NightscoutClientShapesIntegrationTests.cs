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

    private const string RigStatus =
        """
        {"device":"xdripjs://rig","created_at":"CREATED",
         "xdripjs":{"state":6,"txId":"80AB12","stateStringShort":"OK","rssi":-65},
         "radioAdapter":{"hardware":"mmeowlink","frequency":916.5,"pumpRSSI":-70}}
        """;

    /// <summary>A rig's status holds no loop, pump or uploader, so no snapshot carries its device or offset.</summary>
    [Fact]
    public async Task ARigStatus_IsServedAsItWasSentAndFoundByItsDevice()
    {
        await PostRigStatusAsync("+02:00");

        var served = (await GetAsync("/api/v1/devicestatus?find[device]=xdripjs://rig")).EnumerateArray()
            .Should().ContainSingle().Subject;

        served.GetProperty("device").GetString().Should().Be("xdripjs://rig");
        served.GetProperty("utcOffset").GetInt32().Should().Be(120);
        var xdripjs = served.GetProperty("xdripjs");
        xdripjs.GetProperty("state").GetInt32().Should().Be(6);
        xdripjs.GetProperty("txId").GetString().Should().Be("80AB12");
        xdripjs.GetProperty("stateStringShort").GetString().Should().Be("OK");
        xdripjs.GetProperty("rssi").GetInt32().Should().Be(-65);
        var radio = served.GetProperty("radioAdapter");
        radio.GetProperty("hardware").GetString().Should().Be("mmeowlink");
        radio.GetProperty("frequency").GetDouble().Should().Be(916.5);
        radio.GetProperty("pumpRSSI").GetInt32().Should().Be(-70);
        (await GetAsync("/api/v1/devicestatus?find[device]=xdripjs://other")).GetArrayLength().Should().Be(0);
        (await GetAsync("/api/v1/count/devicestatus/where?find[device]=xdripjs://rig"))[0]
            .GetProperty("count").GetInt32().Should().Be(1);
    }

    [Fact]
    public async Task ARigStatusSentAgain_IsStoredOnce()
    {
        await PostRigStatusAsync("+02:00");
        await PostRigStatusAsync("+02:00");

        (await GetAsync("/api/v1/devicestatus")).GetArrayLength().Should().Be(1);
    }

    [Theory]
    [InlineData("+02:00", null, 120)]
    [InlineData("-05:30", 60, -330)]
    [InlineData("Z", 60, 60)]
    [InlineData("Z", null, 0)]
    public async Task AStatusWithASnapshot_TakesTheOffsetItsCreatedAtNames(string zone, int? sent, int served)
    {
        await PostAsync("/api/v1/devicestatus", sent is { } offset
            ? new { device = "phone", created_at = CreatedAt(zone), utcOffset = offset, uploader = new { battery = 50 } }
            : new { device = "phone", created_at = CreatedAt(zone), uploader = new { battery = 50 } });

        var status = (await GetAsync("/api/v1/devicestatus")).EnumerateArray().Should().ContainSingle().Subject;

        status.GetProperty("utcOffset").GetInt32().Should().Be(served);
    }

    [Fact]
    public async Task XDripStepsAndHeartRates_AreServedWithTheFieldsXDripSends()
    {
        var mills = Recent.ToUnixTimeMilliseconds();
        await PostAsync("/api/v1/activity", new object[]
        {
            new { type = "steps-total", steps = 1234, timeStamp = mills, created_at = Recent.ToString("O") },
            new { type = "hr-bpm", bpm = 71, timeStamp = mills, created_at = Recent.ToString("O") },
        });

        var served = (await GetAsync("/api/v1/activity")).EnumerateArray().ToDictionary(a => a.GetProperty("type").GetString()!);

        served["steps-total"].GetProperty("steps").GetInt32().Should().Be(1234);
        served["steps-total"].GetProperty("timeStamp").GetInt64().Should().Be(mills);
        served["hr-bpm"].GetProperty("bpm").GetInt32().Should().Be(71);
        served["hr-bpm"].GetProperty("timeStamp").GetInt64().Should().Be(mills);
    }

    [Fact]
    public async Task SummaryTargets_RunOldestFirst()
    {
        foreach (var minutes in new[] { 0, 10, 5 })
            await PostAsync("/api/v1/treatments", new
            {
                eventType = "Temporary Target", duration = 1, targetTop = 100 + minutes, targetBottom = 100,
                created_at = Recent.AddMinutes(-minutes).ToString("O"),
            });

        (await GetAsync("/api/v2/summary")).GetProperty("treatments").GetProperty("targets").EnumerateArray()
            .Select(t => t.GetProperty("targetTop").GetInt32()).Should().Equal(110, 105, 100);
    }

    [Fact]
    public async Task Upbat_NamesEachUploaderByItsUri()
    {
        await PostAsync("/api/v1/devicestatus", new
        {
            device = "openaps://rig", created_at = DateTimeOffset.UtcNow.AddMinutes(-1).ToString("O"),
            uploader = new { battery = 25 },
        });

        var upbat = (await GetAsync("/api/v2/properties/upbat")).GetProperty("upbat");

        upbat.GetProperty("status").GetString().Should().Be("warn");
        upbat.GetProperty("min").GetProperty("battery").GetInt32().Should().Be(25);
        var device = upbat.GetProperty("devices").GetProperty("openaps://rig");
        device.GetProperty("name").GetString().Should().Be("rig");
        device.GetProperty("statuses").GetArrayLength().Should().Be(1);
        device.GetProperty("min").GetProperty("display").GetString().Should().Be("25%");
    }

    private static string CreatedAt(string zone) => Recent.ToString("yyyy-MM-ddTHH:mm:ss") + zone;

    private Task<JsonElement> PostRigStatusAsync(string zone) =>
        PostAsync("/api/v1/devicestatus", JsonSerializer.Deserialize<JsonElement>(RigStatus.Replace("CREATED", CreatedAt(zone))));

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
