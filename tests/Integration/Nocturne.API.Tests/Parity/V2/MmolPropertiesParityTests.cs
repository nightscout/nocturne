using System.Net.Http.Json;
using Nocturne.API.Tests.Integration.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration.Parity.V2;

/// <summary>
/// The glucose fields of <c>/api/v2/properties</c> on a site in mmol/L. The shard's Nightscout is in mg/dL, so this
/// class starts one of its own beside it, and sets the units of the shard's tenant for as long as its test runs.
/// </summary>
[Collection(ParityShards.Two)]
public class MmolPropertiesParityTests(ParityTestFixture fixture, ITestOutputHelper output) : ParityTestBase(fixture, output)
{
    private readonly NightscoutContainer _nightscout = new(units: "mmol");

    protected override HttpClient NightscoutClient => _nightscout.Client;

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        await _nightscout.StartAsync();
        await Fixture.SetTenantUnitsAsync("mmol");
    }

    public override async Task DisposeAsync()
    {
        try
        {
            await Fixture.SetTenantUnitsAsync(null);
        }
        finally
        {
            await _nightscout.DisposeAsync();
        }
    }

    [Fact]
    public async Task GlucoseFields_FollowTheUnitsOfTheSite()
    {
        object[] At(double value) => [new { time = "00:00", value }];
        var profile = new
        {
            defaultProfile = "Default",
            startDate = DateTimeOffset.UtcNow.AddDays(-1).ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
            units = "mmol",
            store = new Dictionary<string, object>
            {
                ["Default"] = new
                {
                    dia = 3,
                    carbs_hr = 20,
                    timezone = "UTC",
                    units = "mmol",
                    basal = At(0.5),
                    carbratio = At(10),
                    sens = At(2.8),
                    target_low = At(4.0),
                    target_high = At(5.0),
                },
            },
        };
        foreach (var client in new[] { NightscoutClient, NocturneClient })
            (await client.PostAsJsonAsync("/api/v1/profile", profile)).EnsureSuccessStatusCode();

        var newest = Recently();
        var older = TestDataFactory.CreateEntry(sgv: 147, timestamp: newest.AddMinutes(-5));
        await SeedEntriesAsync(older, TestDataFactory.CreateEntry(sgv: 150, timestamp: newest));
        await SeedTreatmentsAsync(FreshBolus("Correction Bolus", 1.0));
        await WaitForNightscoutReloadAsync("/api/v2/summary", sgvs: 2, treatments: 1, withProfile: true);

        // Nightscout calculates the insulin of the preview from the rounded mmol/L reading, Nocturne from mg/dL.
        var options = GetComparisonOptions()
            .WithPresenceOnlyFields("bolusEstimate", "bolusEstimateDisplay", "avgLoss", "thirtymin", "onehour")
            .WithIgnoredPaths(["Body.bwp.displayLine"])
            .WithReloadLagTolerance();
        await AssertGetParityAsync("/api/v2/properties/bgnow,delta,buckets,ar2,bwp", options);
    }
}
