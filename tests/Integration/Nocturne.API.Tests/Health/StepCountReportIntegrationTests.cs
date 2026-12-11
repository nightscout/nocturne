using System.Text.Json;
using FluentAssertions;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Constants;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;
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
    private const int DeviceNumberWithBit2 = 585775070;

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
                source = DeviceNumberWithBit2,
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

    [Fact]
    public async Task A_v4_update_that_names_no_type_keeps_an_xdrip_running_total_out_of_the_actogram()
    {
        var day = new DateTimeOffset(2026, 3, 11, 0, 0, 0, TimeSpan.Zero);
        var id = await StoreAsync(day.AddHours(9), StepCount.XDripStepsTotalType);

        var updated = await AuthenticatedClient.PutAsJsonAsync($"/api/v4/StepCount/{id}", new
        {
            timestamp = day.AddHours(9),
            metric = 9100,
            source = StepCount.PossibleRunningTotalFlag,
            device = "xDrip",
        });
        updated.EnsureSuccessStatusCode();

        var stored = await AuthenticatedClient.GetFromJsonAsync<JsonElement>($"/api/v4/StepCount/{id}");
        stored.GetProperty("type").GetString().Should().Be(StepCount.XDripStepsTotalType);
        stored.GetProperty("metric").GetInt32().Should().Be(9100);

        var report = await AuthenticatedClient.GetFromJsonAsync<JsonElement>(
            $"/api/v4/Actogram?startTime={day.ToUnixTimeMilliseconds()}&endTime={day.AddDays(1).ToUnixTimeMilliseconds()}");
        report.GetProperty("stepCounts").GetArrayLength().Should().Be(0);
        report.GetProperty("stepSummary").GetProperty("totalSteps").GetInt32().Should().Be(0);
    }

    [Fact]
    public async Task A_v4_update_keeps_the_stored_type_of_a_heart_rate()
    {
        var at = new DateTimeOffset(2026, 3, 12, 9, 0, 0, TimeSpan.Zero);
        var id = Guid.CreateVersion7();
        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
        {
            db.HeartRates.Add(new HeartRateEntity
            {
                Id = id,
                TenantId = Fixture.TenantId,
                Timestamp = at.UtcDateTime,
                Bpm = 60,
                Type = "hr-bpm",
            });
            await db.SaveChangesAsync();
        }

        var updated = await AuthenticatedClient.PutAsJsonAsync($"/api/v4/HeartRate/{id}", new
        {
            timestamp = at,
            bpm = 72,
        });
        updated.EnsureSuccessStatusCode();

        var stored = await AuthenticatedClient.GetFromJsonAsync<JsonElement>($"/api/v4/HeartRate/{id}");
        stored.GetProperty("type").GetString().Should().Be("hr-bpm");
        stored.GetProperty("bpm").GetInt32().Should().Be(72);
    }

    private async Task<Guid> StoreAsync(DateTimeOffset at, string type)
    {
        var id = Guid.CreateVersion7();
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        db.StepCounts.Add(new StepCountEntity
        {
            Id = id,
            TenantId = Fixture.TenantId,
            Timestamp = at.UtcDateTime,
            Metric = 8000,
            Source = StepCount.PossibleRunningTotalFlag,
            Type = type,
            DataSource = DataSources.XDrip,
        });
        await db.SaveChangesAsync();
        return id;
    }
}
