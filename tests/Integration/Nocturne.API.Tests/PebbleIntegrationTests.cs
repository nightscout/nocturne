using System.Net.Http.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Nocturne.API.Tests.Integration.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>What <c>/pebble</c> and the other reads a watch or a follower polls answer from uploads.</summary>
[Collection(ApiIntegrationShards.Four)]
[Trait("Category", "Integration")]
public class PebbleIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private readonly DateTimeOffset _now = DateTimeOffset.UtcNow;

    private string Iso(double minutesAgo) => _now.AddMinutes(-minutesAgo).ToString("yyyy-MM-ddTHH:mm:ss.fffZ");

    private async Task PostAsync(string url, object body)
    {
        var response = await AuthenticatedClient.PostAsJsonAsync(url, body);
        response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync());
    }

    private Task PostReadingAsync(double minutesAgo, string? direction) => PostAsync("/api/v1/entries", new[]
    {
        new
        {
            type = "sgv", sgv = 150, direction, dateString = Iso(minutesAgo),
            date = _now.AddMinutes(-minutesAgo).ToUnixTimeMilliseconds(),
        },
    });

    private async Task<JsonNode> GetAsync(string url) =>
        JsonNode.Parse(await AuthenticatedClient.GetStringAsync(url))!;

    [Fact]
    public async Task ADose_IsOnBoardInTheNextRead()
    {
        await SetPrimaryBolusInsulinAsync();
        await PostReadingAsync(1, "Flat");
        async Task<double[]> IobAsync() =>
        [
            double.Parse((await GetAsync("/pebble"))["bgs"]![0]!["iob"]!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture),
            (await GetAsync("/api/v2/properties/iob"))["iob"]!["iob"]!.GetValue<double>(),
            (await GetAsync("/api/v2/summary"))["state"]!["iob"]!.GetValue<double>(),
            (await GetAsync("/api/v1/iob"))["iob"]!.GetValue<double>(),
        ];
        Task DoseAsync(double units, double minutesAgo) => PostAsync("/api/v1/treatments", new[]
        {
            new { eventType = "Correction Bolus", insulin = units, created_at = Iso(minutesAgo), enteredBy = "integration" },
        });
        await DoseAsync(1, 30);
        var before = await IobAsync();
        before.Should().AllSatisfy(iob => iob.Should().BeInRange(0.5, 1));

        await DoseAsync(3, 0);

        (await IobAsync()).Zip(before, (after, held) => after - held).Should().AllSatisfy(added => added.Should().BeInRange(2.9, 3.01));
    }

    [Fact]
    public async Task ASensorErrorAndAnUnknownDirection_AreServedAsUploaded_AndAMissingOneIsLeftOut()
    {
        await PostReadingAsync(11, null);
        await PostReadingAsync(6, "sideways");
        await PostReadingAsync(1, "CGM ERROR");

        var bgs = (await GetAsync("/pebble?count=3"))["bgs"]!;
        bgs[0]!["direction"]!.GetValue<string>().Should().Be("CGM ERROR");
        bgs[0]!["trend"]!.GetValue<int>().Should().Be(8);
        bgs[1]!["direction"]!.GetValue<string>().Should().Be("sideways");
        bgs[2]!.AsObject().ContainsKey("direction").Should().BeFalse();
        (await GetAsync("/api/v1/entries.json?count=1"))[0]!["direction"]!.GetValue<string>().Should().Be("CGM ERROR");
        (await GetAsync("/api/v4/glucose/sensor?limit=1"))["data"]![0]!["direction"]!.GetValue<string>().Should().Be("CgmError");
    }

    /// <summary>
    /// The upload sent again, which v3 stores over the first, keeps the answer. A change is of the key it names.
    /// </summary>
    [Fact]
    public async Task OfBothBatteries_TheFlattenedOneIsServed_AfterAResendToo_UntilAChangeOfTheOther()
    {
        await PostReadingAsync(1, "Flat");
        var upload = new
        {
            app = "integration", device = "phone", date = _now.AddMinutes(-1).ToUnixTimeMilliseconds(),
            uploader = new { battery = 60 }, uploaderBattery = 40,
        };
        async Task<string> BatteryAsync() => (await GetAsync("/pebble"))["bgs"]![0]!["battery"]!.GetValue<string>();

        for (var sent = 0; sent < 3; sent++)
        {
            await PostAsync("/api/v3/devicestatus", upload);
            (await BatteryAsync()).Should().Be("40", $"it was sent {sent + 1} times");
        }

        var stored = (await GetAsync("/api/v3/devicestatus?limit=10"))["result"]!.AsArray();
        var id = stored.Should().ContainSingle().Subject!["identifier"]!.GetValue<string>();
        async Task PatchAsync(object change)
        {
            var answer = await AuthenticatedClient.PatchAsJsonAsync($"/api/v3/devicestatus/{id}", change);
            answer.IsSuccessStatusCode.Should().BeTrue(await answer.Content.ReadAsStringAsync());
        }

        await PatchAsync(new { uploader = new { battery = 55 } });
        (await BatteryAsync()).Should().Be("55");
        await PatchAsync(new { uploaderBattery = 30 });
        (await BatteryAsync()).Should().Be("30");
        await PatchAsync(new { uploader = new { battery = 70 }, uploaderBattery = 20 });
        (await BatteryAsync()).Should().Be("20");

        var read = (await GetAsync($"/api/v3/devicestatus/{id}"))["result"]!.AsObject();
        read["uploaderBattery"]!.GetValue<int>().Should().Be(20);
        read["app"] = "integration";
        read["uploader"]!["battery"] = 45;
        var put = await AuthenticatedClient.PutAsJsonAsync($"/api/v3/devicestatus/{id}", read);
        put.IsSuccessStatusCode.Should().BeTrue(await put.Content.ReadAsStringAsync());
        (await BatteryAsync()).Should().Be("45");
    }
}
