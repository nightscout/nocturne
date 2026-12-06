using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Tests.Integration.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// With no insulin set, a bolus that names no insulin of its own has no curve, so insulin on board is
/// unknown, and so are carbs on board beside it. The v1 to v3 and Pebble reads then leave IOB and COB
/// out as Nightscout does with its iob and cob plugins off: <c>sandbox.offerProperty</c> sets no
/// property, <c>pebble.js</c> sets no <c>iob</c> or <c>cob</c> on the first reading, and
/// the bolus wizard reports <c>Missing IOB property</c>.
/// </summary>
[Collection(ApiIntegrationShards.Four)]
[Trait("Category", "Integration")]
public class UnknownIobIntegrationTests : ApiIntegrationTestBase
{
    public UnknownIobIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
        : base(fixture, output) { }

    private readonly DateTimeOffset _now = DateTimeOffset.UtcNow;

    private async Task SeedAsync(bool carbs)
    {
        var client = AuthenticatedClient;
        var reading = await client.PostAsJsonAsync("/api/v1/entries", new JsonArray(new JsonObject
        {
            ["type"] = "sgv",
            ["sgv"] = 150,
            ["direction"] = "Flat",
            ["date"] = _now.AddMinutes(-1).ToUnixTimeMilliseconds(),
            ["dateString"] = _now.AddMinutes(-1).ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
        }));
        reading.EnsureSuccessStatusCode();

        var treatment = new JsonObject
        {
            ["eventType"] = carbs ? "Meal Bolus" : "Correction Bolus",
            ["insulin"] = 2.0,
            ["created_at"] = _now.AddMinutes(-30).ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
            ["date"] = _now.AddMinutes(-30).ToUnixTimeMilliseconds(),
            ["enteredBy"] = "integration",
        };
        if (carbs)
            treatment["carbs"] = 40;
        var upload = await client.PostAsJsonAsync("/api/v1/treatments", new JsonArray(treatment));
        upload.EnsureSuccessStatusCode();

        (await client.PostAsJsonAsync("/api/v1/profile", ProfileWithNoDia())).EnsureSuccessStatusCode();

        ForgetLiveReadings();
    }

    /// <summary>
    /// A profile that sets the carb settings COB needs but no DIA, so only the insulin is missing.
    /// </summary>
    private static JsonObject ProfileWithNoDia()
    {
        static JsonArray Flat(double value) => new(new JsonObject { ["time"] = "00:00", ["value"] = value });
        return new JsonObject
        {
            ["defaultProfile"] = "Default",
            ["startDate"] = "2024-01-01T00:00:00.000Z",
            ["units"] = "mg/dl",
            ["store"] = new JsonObject
            {
                ["Default"] = new JsonObject
                {
                    ["timezone"] = "UTC",
                    ["units"] = "mg/dl",
                    ["carbs_hr"] = 30,
                    ["basal"] = Flat(1.0),
                    ["carbratio"] = Flat(10),
                    ["sens"] = Flat(50),
                    ["target_low"] = Flat(90),
                    ["target_high"] = Flat(140),
                },
            },
        };
    }

    /// <summary>A live IOB and COB reading is held for a minute, and a test before this one may have read it.</summary>
    private void ForgetLiveReadings()
    {
        if (Fixture.Services.GetRequiredService<IMemoryCache>() is MemoryCache local)
            local.Compact(1.0);
    }

    private async Task<JsonNode> GetAsync(string url)
    {
        var response = await AuthenticatedClient.GetAsync(url);
        var body = await response.Content.ReadAsStringAsync();
        response.IsSuccessStatusCode.Should().BeTrue($"{url} answered {(int)response.StatusCode}: {body}");
        return JsonNode.Parse(body)!;
    }

    private async Task SetPrimaryInsulinAsync()
    {
        await SetPrimaryBolusInsulinAsync();
        ForgetLiveReadings();
    }

    [Fact]
    public async Task V1Iob_LeavesIobAndItsDisplayOut()
    {
        await SeedAsync(carbs: false);

        foreach (var url in new[] { "/api/v1/iob", "/api/v1/iob/treatments" })
        {
            var body = (await GetAsync(url)).AsObject();
            body.Count.Should().Be(0, $"{url} has no insulin on board to report");
        }
    }

    [Fact]
    public async Task V1Iob_WithNothingOnBoard_WritesAZeroIob_SoItReadsApartFromAnUnknownOne()
    {
        ForgetLiveReadings();

        foreach (var url in new[] { "/api/v1/iob", "/api/v1/iob/treatments" })
        {
            var body = (await GetAsync(url)).AsObject();
            body["iob"]!.GetValue<double>().Should().Be(0, $"{url} knows there is no insulin on board");
            body["display"]!.GetValue<string>().Should().Be("0");
        }

        var ticks = (await GetAsync("/api/v1/iob/hourly?hours=1&intervalMinutes=5"))["data"]!.AsArray();
        ticks.Should().NotBeEmpty();
        ticks.Should().AllSatisfy(t =>
        {
            t!["totalIOB"]!.GetValue<double>().Should().Be(0);
            t["bolusIOB"]!.GetValue<double>().Should().Be(0);
            t["basalIOB"]!.GetValue<double>().Should().Be(0);
        });
    }

    [Fact]
    public async Task V1IobHourly_LeavesTheUnknownTicksOut()
    {
        await SeedAsync(carbs: false);

        var ticks = (await GetAsync("/api/v1/iob/hourly?hours=1&intervalMinutes=5"))["data"]!.AsArray();

        var afterTheBolus = ticks.Where(t => t!["timeSlot"]!.GetValue<long>() >= _now.AddMinutes(-25).ToUnixTimeMilliseconds()).ToList();
        afterTheBolus.Should().NotBeEmpty();
        afterTheBolus.Should().AllSatisfy(t =>
        {
            t!.AsObject().ContainsKey("totalIOB").Should().BeFalse();
            t.AsObject().ContainsKey("bolusIOB").Should().BeFalse();
        });
    }

    [Fact]
    public async Task V2Properties_LeaveIobAndCobOut_AndTheWizardReportsMissingIob()
    {
        await SeedAsync(carbs: true);

        var properties = (await GetAsync("/api/v2/properties")).AsObject();

        properties.ContainsKey("iob").Should().BeFalse();
        properties.ContainsKey("cob").Should().BeFalse();
        properties["bwp"]!["errors"]!.AsArray().Select(e => e!.GetValue<string>()).Should().Contain("Missing IOB property");
    }

    /// <summary>
    /// Nightscout's summary writes <c>Math.round(_.get(p, 'iob.iob') * 100) / 100</c>, NaN with the
    /// iob plugin off, which <c>JSON.stringify</c> writes as null; its bolus wizard answers a 0
    /// estimate beside its errors.
    /// </summary>
    [Fact]
    public async Task V2Summary_WritesANullIobAndCob_AndAZeroBolusEstimate()
    {
        await SeedAsync(carbs: true);

        var state = (await GetAsync("/api/v2/summary"))["state"]!.AsObject();

        state.ContainsKey("iob").Should().BeTrue();
        state["iob"].Should().BeNull();
        state.ContainsKey("cob").Should().BeTrue();
        state["cob"].Should().BeNull();
        state["bwp"]!.GetValue<double>().Should().Be(0);
    }

    [Fact]
    public async Task Pebble_LeavesIobAndCobOffTheFirstReading()
    {
        await SeedAsync(carbs: true);

        var first = (await GetAsync("/pebble"))["bgs"]![0]!.AsObject();

        first.ContainsKey("iob").Should().BeFalse();
        first.ContainsKey("cob").Should().BeFalse();
    }

    [Fact]
    public async Task ThePreludeProfileSnapshot_IsAConflictNamingTheMissingInsulin()
    {
        await SeedAsync(carbs: false);

        var response = await AuthenticatedClient.GetAsync("/api/v4/predictions/profile-snapshot");
        var body = await response.Content.ReadAsStringAsync();

        ((int)response.StatusCode).Should().Be(409, body);
        body.Should().Contain("no_insulin_set").And.NotContain("\"dia\"");
    }

    [Fact]
    public async Task OnceAnInsulinIsSet_IobAndCobAreReported()
    {
        await SeedAsync(carbs: true);
        await SetPrimaryInsulinAsync();

        (await GetAsync("/api/v1/iob"))["iob"]!.GetValue<double>().Should().BeInRange(0.1, 2.0);
        var properties = (await GetAsync("/api/v2/properties")).AsObject();
        properties["iob"]!["iob"]!.GetValue<double>().Should().BeInRange(0.1, 2.0);
        properties["cob"]!["cob"]!.GetValue<double>().Should().BeGreaterThan(0);
        (await GetAsync("/pebble"))["bgs"]![0]!["iob"]!.GetValue<string>().Should().NotBeNullOrEmpty();
    }
}
