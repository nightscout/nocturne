using Nocturne.API.Tests.Integration.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration.Parity.V2;

/// <summary>
/// Parity tests for /api/v2/summary endpoints.
/// V2 Summary API provides aggregated data:
/// - GET /api/v2/summary - Get summary data for time window
/// </summary>
[Collection(ParityShards.Two)]
public class SummaryParityTests : ParityTestBase
{
    public SummaryParityTests(ParityTestFixture fixture, ITestOutputHelper output)
        : base(fixture, output) { }

    protected override ComparisonOptions GetComparisonOptions()
    {
        // Summary responses contain dynamic timestamps and computed values
        return ComparisonOptions.Default.WithIgnoredFields(
            "serverTime",
            "serverTimeEpoch",
            "lastUpdated",
            "now"
        );
    }

    #region GET /api/v2/summary

    [Fact]
    public async Task GetSummary_Empty_ReturnsSameShape()
    {
        await WaitForNightscoutEmptyAsync();
        await AssertGetParityAsync("/api/v2/summary");
    }

    [Fact]
    public async Task GetSummary_DefaultHours_ReturnsSameShape()
    {
        // Seed data within the default 6-hour window
        await SeedEntrySequenceAsync(count: 10, startTime: Recently());

        await WaitForNightscoutReloadAsync("/api/v2/summary", sgvs: 10);
        await AssertGetParityAsync("/api/v2/summary");
    }

    [Fact]
    public async Task GetSummary_WithHoursParam_ReturnsSameShape()
    {
        await SeedEntrySequenceAsync(count: 10, startTime: Recently());

        await WaitForNightscoutReloadAsync("/api/v2/summary?hours=12", sgvs: 10);
        await AssertGetParityAsync("/api/v2/summary?hours=12");
    }

    [Fact]
    public async Task GetSummary_ShortWindow_ReturnsSameShape()
    {
        await SeedEntrySequenceAsync(count: 5, startTime: Recently());

        await WaitForNightscoutReloadAsync("/api/v2/summary?hours=1", sgvs: 5);
        await AssertGetParityAsync("/api/v2/summary?hours=1");
    }

    [Fact]
    public async Task GetSummary_LongWindow_ReturnsSameShape()
    {
        await SeedEntrySequenceAsync(count: 20, startTime: Recently());

        await WaitForNightscoutReloadAsync("/api/v2/summary?hours=24", sgvs: 20);
        await AssertGetParityAsync("/api/v2/summary?hours=24");
    }

    [Fact]
    public async Task GetSummary_WithTreatments_ReturnsSameShape()
    {
        // A profile that sets the boluses' DIA, so both servers calculate the same insulin on board
        await SeedProfileForTestAsync(flat: true);
        await SeedEntrySequenceAsync(count: 10, startTime: Recently());
        await SeedTreatmentsAsync(
            TestDataFactory.CreateTreatment(eventType: "Temp Basal", insulin: 0.0, timestamp: Recently().AddHours(-3)),
            FreshBolus("Correction Bolus", 0.5, secondsEarlier: 20),
            FreshBolus("Meal Bolus", 0.5));

        await WaitForNightscoutReloadAsync("/api/v2/summary", sgvs: 10, treatments: 2, withProfile: true);
        await AssertGetParityAsync("/api/v2/summary");
    }

    [Fact]
    public async Task GetSummary_WithProfile_ReturnsSameShape()
    {
        await SeedProfileForTestAsync(flat: true);
        await SeedEntrySequenceAsync(count: 10, startTime: Recently());

        await WaitForNightscoutReloadAsync("/api/v2/summary", sgvs: 10, withProfile: true);
        await AssertGetParityAsync("/api/v2/summary");
    }

    [Fact]
    public async Task GetSummary_WithDeviceStatus_ReturnsSameShape()
    {
        await SeedEntrySequenceAsync(count: 10, startTime: Recently());
        var deviceStatuses = new[]
        {
            TestDataFactory.CreateDeviceStatus(
                device: "openaps://TestPump",
                timestamp: Recently().AddMinutes(-5)),
            TestDataFactory.CreateDeviceStatus(
                device: "loop://TestLoop",
                timestamp: Recently().AddMinutes(-10))
        };
        await SeedDeviceStatusAsync(deviceStatuses);

        await WaitForNightscoutReloadAsync("/api/v2/summary", sgvs: 10);
        await AssertGetParityAsync("/api/v2/summary");
    }

    [Fact]
    public async Task GetSummary_ComprehensiveData_ReturnsSameShape()
    {
        await SeedProfileForTestAsync(flat: true);
        await SeedEntrySequenceAsync(count: 20, startTime: Recently());
        await SeedTreatmentsAsync(
            TestDataFactory.CreateTreatment(eventType: "Sensor Start", timestamp: Recently().AddDays(-5)),
            TestDataFactory.CreateTreatment(eventType: "Site Change", timestamp: Recently().AddDays(-2)));
        await SeedDeviceStatusAsync(
            TestDataFactory.CreateDeviceStatus(device: "openaps://TestPump", timestamp: Recently().AddMinutes(-5)));
        await SeedTreatmentsAsync(
            FreshBolus("Correction Bolus", 0.5, secondsEarlier: 20),
            FreshBolus("Meal Bolus", 0.5));

        await WaitForNightscoutReloadAsync("/api/v2/summary?hours=24", sgvs: 20, treatments: 2, withProfile: true);
        await AssertGetParityAsync("/api/v2/summary?hours=24");
    }

    #endregion

    #region Error Cases

    [Fact]
    public async Task GetSummary_InvalidHours_Zero_ReturnsSameShape()
    {
        await AssertGetParityAsync("/api/v2/summary?hours=0");
    }

    [Fact]
    public async Task GetSummary_InvalidHours_Negative_ReturnsSameShape()
    {
        await AssertGetParityAsync("/api/v2/summary?hours=-1");
    }

    [Fact]
    public async Task GetSummary_InvalidHours_String_ReturnsSameShape()
    {
        await AssertGetParityAsync("/api/v2/summary?hours=invalid");
    }

    [Fact]
    public async Task GetSummary_VeryLargeHours_ReturnsSameShape()
    {
        await SeedEntrySequenceAsync(count: 5, startTime: Recently());

        await WaitForNightscoutReloadAsync("/api/v2/summary?hours=10000", sgvs: 5);
        await AssertGetParityAsync("/api/v2/summary?hours=10000");
    }

    #endregion
}
