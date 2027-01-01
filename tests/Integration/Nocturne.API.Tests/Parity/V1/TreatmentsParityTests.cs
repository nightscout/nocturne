using System.Net.Http.Json;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Models;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration.Parity.V1;

/// <summary>
/// Parity tests for /api/v1/treatments endpoints.
/// Covers: GET, GET/{id}, POST, PUT/{id}, DELETE/{id}, DELETE (bulk)
/// </summary>
[Collection(ParityShards.One)]
public class TreatmentsParityTests : ParityTestBase
{
    public TreatmentsParityTests(ParityTestFixture fixture, ITestOutputHelper output)
        : base(fixture, output) { }

    protected override ComparisonOptions GetComparisonOptions()
    {
        return ComparisonOptions.Default.WithIgnoredFields(
            "connection" // MongoDB driver internal state leaked in Nightscout delete responses
        );
    }

    #region Credentials in a body

    [Fact]
    public Task PostTreatment_SecretOnlyInBody_IsRefused() =>
        AssertParityAsync(
            HttpMethod.Post, "/api/v1/treatments",
            JsonContent.Create(new { eventType = "Note", created_at = TestTimeProvider.GetTestTime().ToString("o"), secret = NocturneClient.DefaultRequestHeaders.GetValues("api-secret").Single() }),
            new() { ["api-secret"] = "" });

    [Fact]
    public async Task GetTreatments_UploadedWithCredentials_ReturnsSameShape()
    {
        var treatment = new
        {
            eventType = "Correction Bolus",
            insulin = 1.0,
            created_at = IsoTimestamp.Format(TestTimeProvider.GetTestTime().UtcDateTime),
            secret = "example-secret",
            token = "script-0123456789abcdef",
            kept = "other",
        };
        (await NightscoutClient.PostAsJsonAsync("/api/v1/treatments", treatment)).EnsureSuccessStatusCode();
        (await NocturneClient.PostAsJsonAsync("/api/v1/treatments", treatment)).EnsureSuccessStatusCode();

        await AssertGetParityAsync("/api/v1/treatments");
    }

    #endregion

    #region GET /api/v1/treatments

    [Fact]
    public async Task GetTreatments_Empty_ReturnsSameShape()
    {
        await AssertGetParityAsync("/api/v1/treatments");
    }

    [Fact]
    public async Task GetTreatments_WithData_ReturnsSameShape()
    {
        var treatments = new[]
        {
            TestDataFactory.CreateTreatment(eventType: "Correction Bolus", insulin: 2.0),
            TestDataFactory.CreateTreatment(
                eventType: "Meal Bolus",
                insulin: 3.5,
                timestamp: TestTimeProvider.GetTestTime().AddMinutes(-30))
        };
        await SeedTreatmentsAsync(treatments);

        await AssertGetParityAsync("/api/v1/treatments");
    }

    [Fact]
    public async Task GetTreatments_WithCount_ReturnsSameShape()
    {
        var treatments = Enumerable.Range(0, 10)
            .Select(i => TestDataFactory.CreateTreatment(
                timestamp: TestTimeProvider.GetTestTime().AddMinutes(-i * 15),
                insulin: 1.0 + i * 0.5))
            .ToArray();
        await SeedTreatmentsAsync(treatments);

        await AssertGetParityAsync("/api/v1/treatments?count=5");
    }

    [Fact]
    public async Task GetTreatments_WithFindFilter_ReturnsSameShape()
    {
        var treatments = new[]
        {
            TestDataFactory.CreateTreatment(eventType: "Correction Bolus", insulin: 2.0),
            TestDataFactory.CreateTreatment(eventType: "Meal Bolus", insulin: 5.0),
            TestDataFactory.CreateTreatment(eventType: "Carb Correction")
        };
        await SeedTreatmentsAsync(treatments);

        await AssertGetParityAsync("/api/v1/treatments?find[eventType]=Meal%20Bolus");
        await AssertGetParityAsync("/api/v1/treatments?find[insulin][$gte]=3");
    }

    [Fact]
    public async Task GetTreatments_WithEventTypeFilter_ReturnsSameShape()
    {
        // Note: Nightscout deduplicates by created_at + eventType, so each entry needs a unique timestamp
        // Also note: Temp Basal treatments go through StateSpan handling in Nocturne, so use regular treatments
        var baseTime = TestTimeProvider.GetTestTime();
        var treatments = new[]
        {
            TestDataFactory.CreateTreatment(eventType: "Meal Bolus", timestamp: baseTime),
            TestDataFactory.CreateTreatment(eventType: "Correction Bolus", timestamp: baseTime.AddMinutes(-5)),
            TestDataFactory.CreateTreatment(eventType: "Meal Bolus", timestamp: baseTime.AddMinutes(-10))
        };
        await SeedTreatmentsAsync(treatments);

        await AssertGetParityAsync("/api/v1/treatments?find[eventType]=Meal%20Bolus");
    }

    #endregion

    #region POST /api/v1/treatments

    [Fact]
    public async Task PostTreatment_Single_ReturnsSameShape()
    {
        var treatment = new
        {
            eventType = "Correction Bolus",
            insulin = 2.5,
            created_at = TestTimeProvider.GetTestTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
            enteredBy = "Test",
            notes = "Parity test"
        };

        await AssertPostParityAsync("/api/v1/treatments", treatment);
    }

    [Fact]
    public async Task PostTreatment_WithCarbs_ReturnsSameShape()
    {
        var treatment = new
        {
            eventType = "Meal Bolus",
            insulin = 4.0,
            carbs = 45,
            created_at = TestTimeProvider.GetTestTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
            enteredBy = "Test"
        };

        await AssertPostParityAsync("/api/v1/treatments", treatment);
    }

    [Fact]
    public async Task PostTreatment_TempBasal_ReturnsSameShape()
    {
        var treatment = new
        {
            eventType = "Temp Basal",
            duration = 30,
            percent = -50,
            created_at = TestTimeProvider.GetTestTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
            enteredBy = "Test"
        };

        await AssertPostParityAsync("/api/v1/treatments", treatment);
    }

    [Fact]
    public async Task PostTreatment_ProfileSwitch_ReturnsSameShape()
    {
        var treatment = new
        {
            eventType = "Profile Switch",
            profile = "Default",
            created_at = TestTimeProvider.GetTestTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
            enteredBy = "Test"
        };

        await AssertPostParityAsync("/api/v1/treatments", treatment);
    }

    #endregion

    #region DELETE /api/v1/treatments

    [Fact]
    public async Task DeleteTreatments_Bulk_ReturnsSameShape()
    {
        // Note: Nightscout deduplicates by created_at + eventType, so each entry needs a unique timestamp
        var baseTime = TestTimeProvider.GetTestTime();
        var treatments = new[]
        {
            TestDataFactory.CreateTreatment(eventType: "Note", timestamp: baseTime),
            TestDataFactory.CreateTreatment(eventType: "Note", timestamp: baseTime.AddMinutes(-5))
        };
        await SeedTreatmentsAsync(treatments);

        await AssertDeleteParityAsync("/api/v1/treatments?find[eventType]=Note");
    }

    #endregion

    #region Error Cases

    [Fact]
    public async Task GetTreatments_InvalidCount_ReturnsSameShape()
    {
        await AssertGetParityAsync("/api/v1/treatments?count=-1");
    }

    [Fact]
    public async Task GetTreatments_ZeroCountOverADateWindow_ReturnsSameShape()
    {
        var testTime = TestTimeProvider.GetTestTime();
        var treatments = Enumerable.Range(-3, 18)
            .Select(i => TestDataFactory.CreateTreatment(
                timestamp: testTime.AddHours(-i),
                insulin: 1.0 + i * 0.5))
            .ToArray();
        await SeedTreatmentsAsync(treatments);
        var from = Uri.EscapeDataString(testTime.AddHours(-12).ToString("yyyy-MM-ddTHH:mm:ss.fffZ"));
        var to = Uri.EscapeDataString(testTime.AddHours(1).ToString("yyyy-MM-ddTHH:mm:ss.fffZ"));

        await AssertGetParityAsync(
            $"/api/v1/treatments?count=0&find[created_at][$gte]={from}&find[created_at][$lte]={to}",
            GetComparisonOptions().WithComparedHeaders("Deprecation", "Warning"));
    }

    [Fact]
    public async Task GetTreatments_ZeroCount_ReturnsSameShape()
    {
        var treatments = Enumerable.Range(0, 12)
            .Select(i => TestDataFactory.CreateTreatment(
                timestamp: TestTimeProvider.GetTestTime().AddMinutes(-i * 15),
                insulin: 1.0 + i * 0.5))
            .ToArray();
        await SeedTreatmentsAsync(treatments);

        await AssertGetParityAsync("/api/v1/treatments?count=0", GetComparisonOptions().WithComparedHeaders("Deprecation", "Warning"));
    }

    [Fact]
    public async Task PostTreatment_MissingEventType_ReturnsSameShape()
    {
        var treatment = new
        {
            insulin = 2.0,
            created_at = TestTimeProvider.GetTestTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ")
        };

        await AssertPostParityAsync("/api/v1/treatments", treatment);
    }

    #endregion
}
