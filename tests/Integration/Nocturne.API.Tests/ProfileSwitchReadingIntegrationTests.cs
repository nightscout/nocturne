using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// One uploaded profile switch, +2 h at 150%, read over HTTP as Nightscout 15.0.9 reads it on v1 and v2, by
/// what the switch was uploaded with, and stored and read as AAPS reads it everywhere else. The basal changes
/// every hour, so a lookup shifted another way reads another value.
/// </summary>
[Collection(ApiIntegrationShards.Seven)]
[Trait("Category", "Integration")]
public class ProfileSwitchReadingIntegrationTests : ApiIntegrationTestBase
{
    public ProfileSwitchReadingIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
        : base(fixture, output) { }

    public enum Upload
    {
        CircadianFlag,
        ProfileJson,
        Neither,
    }

    private const double Scale = 1.5;

    private static double Stored(int hour) => ((hour + 24) % 24 + 1) * 0.25;

    private static int HourOf(DateTimeOffset at) =>
        DateTimeOffset.FromUnixTimeMilliseconds(ScheduleShift.NearestMinute(at.ToUnixTimeMilliseconds())).Hour;

    private static double AsAaps(DateTimeOffset at) => Stored(HourOf(at) - 2) * Scale;

    private static double AsNightscout(Upload upload, DateTimeOffset at) => upload switch
    {
        Upload.CircadianFlag => Stored(HourOf(at)) * Scale,
        Upload.ProfileJson => Stored(HourOf(at) - 2) * Scale,
        _ => Stored(HourOf(at)),
    };

    private static string Iso(DateTimeOffset at) => at.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");

    private static JsonArray Every(Func<int, double> value) =>
    [
        .. Enumerable.Range(0, 24).Select(h => (JsonNode)new JsonObject
        {
            ["time"] = $"{h:00}:00", ["timeAsSeconds"] = h * 3600, ["value"] = value(h),
        }),
    ];

    private static JsonObject Profile() => new()
    {
        ["dia"] = 4,
        ["timezone"] = "UTC",
        ["units"] = "mg/dl",
        ["basal"] = Every(Stored),
        ["carbratio"] = Every(_ => 10),
        ["sens"] = Every(_ => 50),
        ["target_low"] = Every(_ => 80),
        ["target_high"] = Every(_ => 120),
    };

    private async Task PostAsync(string path, object body)
    {
        var response = await CreateAuthenticatedClient().PostAsJsonAsync(path, body);
        response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync());
    }

    private async Task SwitchAsync(Upload upload, DateTimeOffset now)
    {
        await PostAsync("/api/v1/profile", new JsonObject
        {
            ["defaultProfile"] = "Hourly",
            ["startDate"] = Iso(now.AddDays(-2)),
            ["units"] = "mg/dl",
            ["store"] = new JsonObject { ["Hourly"] = Profile() },
        });
        var treatment = new JsonObject
        {
            ["eventType"] = "Profile Switch",
            ["created_at"] = Iso(now.AddHours(-3)),
            ["enteredBy"] = upload == Upload.ProfileJson ? "openaps://AndroidAPS" : "careportal",
            ["profile"] = "Hourly",
            ["percentage"] = 150,
            ["timeshift"] = upload == Upload.ProfileJson ? 7_200_000 : 2,
            ["duration"] = 0,
        };
        if (upload == Upload.CircadianFlag)
            treatment["CircadianPercentageProfile"] = true;
        if (upload == Upload.ProfileJson)
            treatment["profileJson"] = Profile().ToJsonString();
        await PostAsync("/api/v1/treatments", treatment);
    }

    /// <summary>The v2 <c>basal</c> property and an instant whose schedule hour it was read in.</summary>
    private async Task<(JsonElement Current, DateTimeOffset At)> BasalPropertyAsync()
    {
        while (true)
        {
            var before = DateTimeOffset.UtcNow;
            var properties = await CreateAuthenticatedClient().GetFromJsonAsync<JsonElement>("/api/v2/properties/basal");
            if (HourOf(before) == HourOf(DateTimeOffset.UtcNow))
                return (properties.GetProperty("basal").GetProperty("current"), before);
        }
    }

    [Theory]
    [InlineData(Upload.CircadianFlag)]
    [InlineData(Upload.ProfileJson)]
    [InlineData(Upload.Neither)]
    public async Task V2BasalReadsASwitchAsNightscoutDoes_AndV4AsAapsDoes(Upload upload)
    {
        await SwitchAsync(upload, DateTimeOffset.UtcNow);

        var (current, at) = await BasalPropertyAsync();

        current.GetProperty("basal").GetDouble().Should().BeApproximately(AsNightscout(upload, at), 1e-9);
        var v4 = await WithTenantScopeAsync(sp =>
            sp.GetRequiredService<IBasalRateResolver>().GetBasalRateAsync(at.ToUnixTimeMilliseconds()));
        v4.Should().BeApproximately(AsAaps(at), 1e-9);
    }

    [Theory]
    [InlineData(Upload.CircadianFlag)]
    [InlineData(Upload.ProfileJson)]
    [InlineData(Upload.Neither)]
    public async Task V1ServesTheProfileAsStoredAndTheSwitchAsUploaded(Upload upload)
    {
        await SwitchAsync(upload, DateTimeOffset.UtcNow);
        var client = CreateAuthenticatedClient();

        var profile = (await client.GetFromJsonAsync<JsonElement>("/api/v1/profile")).EnumerateArray().Single();
        var treatment = (await client.GetFromJsonAsync<JsonElement>("/api/v1/treatments")).EnumerateArray().Single();

        profile.GetProperty("store").GetProperty("Hourly").GetProperty("basal").EnumerateArray()
            .Select(e => double.Parse(e.GetProperty("value").ToString(), System.Globalization.CultureInfo.InvariantCulture))
            .Should().Equal(Enumerable.Range(0, 24).Select(Stored));
        treatment.GetProperty("percentage").GetDouble().Should().Be(150);
        treatment.GetProperty("timeshift").GetDouble().Should().Be(upload == Upload.ProfileJson ? 7_200_000 : 2);
        (treatment.TryGetProperty("CircadianPercentageProfile", out var flag) && flag.GetBoolean())
            .Should().Be(upload == Upload.CircadianFlag);
    }

    /// <summary>
    /// A percent temp basal stores the rate it sets on the basal v4 reads, by whichever API it arrives, while
    /// the v2 property works its own rate out from the percent.
    /// </summary>
    [Theory]
    [InlineData("/api/v1/treatments")]
    [InlineData("/api/v3/treatments")]
    public async Task APercentTempStoresTheRateOfTheBasalV4Reads(string path)
    {
        var now = DateTimeOffset.UtcNow;
        await SwitchAsync(Upload.Neither, now);
        var createdAt = DateTimeOffset.FromUnixTimeMilliseconds(now.AddMinutes(-5).ToUnixTimeMilliseconds());
        await PostAsync(path, new JsonObject
        {
            ["eventType"] = "Temp Basal",
            ["created_at"] = Iso(createdAt),
            ["date"] = createdAt.ToUnixTimeMilliseconds(),
            ["utcOffset"] = 0,
            ["app"] = "careportal",
            ["duration"] = 60,
            ["percent"] = -50,
        });

        var stored = await WithTenantScopeAsync(async sp =>
            (await sp.GetRequiredService<ITempBasalRepository>().GetAsync(
                from: createdAt.UtcDateTime.AddSeconds(-1), to: createdAt.UtcDateTime.AddSeconds(1), device: null,
                source: null, limit: 10, offset: 0, descending: true, ct: default)).Single());
        stored.ScheduledRate.Should().BeApproximately(AsAaps(createdAt), 1e-9);
        stored.Rate.Should().BeApproximately(AsAaps(createdAt) / 2, 1e-9);

        var (current, at) = await BasalPropertyAsync();
        current.GetProperty("tempbasal").GetDouble().Should().BeApproximately(AsNightscout(Upload.Neither, at) / 2, 1e-9);
    }
}
