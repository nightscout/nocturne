using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Nocturne.API.Tests.Integration.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration.Health;

/// <summary>
/// A step count written through the v4 route with the device number Apple Health sends is counted by the step
/// reports: its <c>source</c> has bit 2 set, which marks a running total only on an xDrip <c>steps-total</c> upload.
/// </summary>
[Collection(ApiIntegrationShards.Eight)]
[Trait("Category", "Integration")]
public class StepCountReportIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const int AppleHealthDevice = 585775070;

    [Fact]
    public async Task A_v4_step_count_with_a_device_number_for_source_is_counted_in_the_actogram()
    {
        var day = new DateTimeOffset(2026, 3, 10, 0, 0, 0, TimeSpan.Zero);
        var posted = await AuthenticatedClient.PostAsJsonAsync("/api/v4/StepCount", new[]
        {
            new
            {
                timestamp = day.AddHours(9),
                metric = 4200,
                source = AppleHealthDevice,
                device = "Apple Health",
                dataSource = "HealthAutoExport",
            },
        });
        posted.EnsureSuccessStatusCode();

        var start = day.ToUnixTimeMilliseconds();
        var end = day.AddDays(1).ToUnixTimeMilliseconds();
        var report = await AuthenticatedClient.GetFromJsonAsync<JsonElement>(
            $"/api/v4/Actogram?startTime={start}&endTime={end}");

        report.GetProperty("stepCounts").EnumerateArray().Select(s => s.GetProperty("steps").GetInt32())
            .Should().Equal(4200);
        report.GetProperty("stepSummary").GetProperty("totalSteps").GetInt32().Should().Be(4200);
    }
}
