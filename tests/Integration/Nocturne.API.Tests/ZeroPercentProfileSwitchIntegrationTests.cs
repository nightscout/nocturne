using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Infrastructure.Cache.Abstractions;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// A v1 upload can store a <c>CircadianPercentageProfile</c> switch at 0%, which
/// <see cref="CircadianAdjustment"/> reads as no adjustment. Trio's onboarding import reads
/// <c>/api/v1/profile.json?count=1</c> and aborts on a basal, sensitivity or carb ratio at or below 0,
/// or a null one.
/// </summary>
[Collection(ApiIntegrationShards.Six)]
[Trait("Category", "Integration")]
public class ZeroPercentProfileSwitchIntegrationTests : ApiIntegrationTestBase
{
    private const double Basal = 0.8;
    private const double Sens = 50;
    private const double CarbRatio = 10;

    public ZeroPercentProfileSwitchIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
        : base(fixture, output) { }

    /// <remarks>The resolvers' tenant caches outlive the rows each test truncates.</remarks>
    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        (Fixture.Services.GetRequiredService<IMemoryCache>() as MemoryCache)?.Compact(1.0);
        await Fixture.Services.GetRequiredService<ICacheService>().RemoveByPatternAsync($"{Fixture.TenantId:D}:*");
    }

    private static string Iso(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");

    private async Task<(HttpClient Client, DateTimeOffset Inside)> SeedZeroPercentSwitchAsync(double percentage)
    {
        var now = DateTimeOffset.UtcNow;
        var client = CreateAuthenticatedClient();
        (await client.PostAsJsonAsync("/api/v1/profile", new
        {
            _id = "5f8d0c1e8a7b4c3d9e5f1a01",
            defaultProfile = "Default",
            startDate = Iso(now.AddDays(-2)),
            mills = now.AddDays(-2).ToUnixTimeMilliseconds(),
            store = new Dictionary<string, object>
            {
                ["Default"] = new
                {
                    dia = 5,
                    carbs_hr = 20,
                    timezone = "UTC",
                    units = "mg/dl",
                    basal = new[] { new { time = "00:00", value = Basal } },
                    carbratio = new[] { new { time = "00:00", value = CarbRatio } },
                    sens = new[] { new { time = "00:00", value = Sens } },
                    target_low = new[] { new { time = "00:00", value = 100 } },
                    target_high = new[] { new { time = "00:00", value = 110 } },
                },
            },
        })).StatusCode.Should().Be(HttpStatusCode.OK);

        var switchedAt = now.AddHours(-1);
        (await client.PostAsJsonAsync("/api/v1/treatments", new[]
        {
            new
            {
                eventType = "Profile Switch",
                profile = "Default",
                CircadianPercentageProfile = true,
                percentage,
                timeshift = 0,
                duration = 120,
                created_at = Iso(switchedAt),
                mills = switchedAt.ToUnixTimeMilliseconds(),
                enteredBy = "careportal",
            },
        })).StatusCode.Should().Be(HttpStatusCode.OK);

        return (client, switchedAt.AddMinutes(30));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-10)]
    public async Task TheV1ProfileDocument_KeepsPositiveSchedulesUnderAStoredZeroPercentSwitch(double percentage)
    {
        var (client, _) = await SeedZeroPercentSwitchAsync(percentage);

        var response = await client.GetAsync("/api/v1/profile.json?count=1");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var document = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsArray().Single()!;
        var store = document["store"]![document["defaultProfile"]!.GetValue<string>()]!;

        foreach (var (schedule, value) in new[] { ("basal", Basal), ("sens", Sens), ("carbratio", CarbRatio) })
        {
            store[schedule]!.AsArray().Select(e => e!["value"]?.GetValue<double>())
                .Should().Equal([value], schedule);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-10)]
    public async Task TheSharedResolvers_ReadAStoredZeroPercentSwitchAsNoAdjustment(double percentage)
    {
        var (_, inside) = await SeedZeroPercentSwitchAsync(percentage);
        var at = inside.ToUnixTimeMilliseconds();

        var (basal, sens, carbRatio) = await WithTenantScopeAsync(async services => (
            await services.GetRequiredService<IBasalRateResolver>().GetBasalRateAsync(at),
            await services.GetRequiredService<ISensitivityResolver>().FindSensitivityAsync(at),
            await services.GetRequiredService<ICarbRatioResolver>().GetCarbRatioAsync(at)));

        basal.Should().Be(Basal);
        sens.Should().Be(Sens);
        carbRatio.Should().Be(CarbRatio);
    }
}
