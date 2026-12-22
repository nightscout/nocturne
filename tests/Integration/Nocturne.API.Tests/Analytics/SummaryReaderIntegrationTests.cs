using System.Net;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration.Analytics;

/// <summary>
/// The basal, the loop and the insulin and carbs on board of <c>GET /api/v4/summary</c> for a token without
/// therapy or device access and a history-clamped member, on PostgreSQL. A public share is refused. The schedule
/// of the profile is 1 U/h.
/// </summary>
[Collection(ApiIntegrationShards.Five)]
[Trait("Category", "Integration")]
public class SummaryReaderIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : LoopAnalysisIntegrationTestBase(fixture, output)
{
    private const string Summary = "/api/v4/summary";

    [Fact]
    public async Task A_treatments_token_reads_the_pumps_basal_and_neither_the_schedule_nor_the_loop()
    {
        var now = DateTime.UtcNow;
        await SeedProfileAsync("UTC");
        await SeedAsync(Temp(now.AddMinutes(-10), now.AddMinutes(20), 2.5), Cycle(now.AddMinutes(-2)));
        using var reader = await CreateTokenClientAsync(Scope.GlucoseRead, Scope.TreatmentsRead);

        var body = await GetOkAsync(reader, Summary);

        using var _ = new AssertionScope();
        var basal = body.GetProperty("basal");
        basal.GetProperty("rate").GetDouble().Should().Be(2.5);
        Absent(basal, "scheduledRate").Should().BeTrue();
        Absent(basal, "profileName").Should().BeTrue();
        Absent(body, "loop").Should().BeTrue();
    }

    [Fact]
    public async Task A_treatments_token_with_no_pump_records_has_no_basal_rather_than_the_schedules()
    {
        await SeedProfileAsync("UTC");
        await SeedAsync(null, Cycle(DateTime.UtcNow.AddMinutes(-2)));
        using var reader = await CreateTokenClientAsync(Scope.GlucoseRead, Scope.TreatmentsRead);

        Absent(await GetOkAsync(reader, Summary), "basal").Should().BeTrue();
    }

    [Fact]
    public async Task A_public_share_is_refused()
    {
        using var share = await CreateShareClientAsync();

        (await share.GetAsync(Summary)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task A_clamped_member_reads_the_basal_the_loop_and_the_device_totals_in_its_window()
    {
        var now = DateTime.UtcNow;
        await SeedProfileAsync("UTC");
        await SeedAsync(Temp(now.AddMinutes(-10), now.AddMinutes(20), 2.5), Cycle(now.AddMinutes(-2)));
        using var clamped = await CreateHistoryClampedClientAsync();

        var body = await GetOkAsync(clamped, Summary);

        using var _ = new AssertionScope();
        var basal = body.GetProperty("basal");
        basal.GetProperty("rate").GetDouble().Should().Be(2.5);
        basal.GetProperty("scheduledRate").GetDouble().Should().Be(1.0);
        body.GetProperty("loop").GetProperty("iob").GetDouble().Should().Be(1.25);
        body.GetProperty("iob").GetDouble().Should().Be(1.25);
        Absent(body, "iobDetail").Should().BeFalse();
        Absent(body, "cobDetail").Should().BeFalse();
    }

    [Fact]
    public async Task A_clamped_member_is_not_served_a_temp_basal_that_began_before_its_window()
    {
        var now = DateTime.UtcNow;
        await SeedProfileAsync("UTC");
        await SeedAsync(Temp(now.AddHours(-25), now.AddHours(1), 2.5), Cycle(now.AddMinutes(-2)));
        using var clamped = await CreateHistoryClampedClientAsync();

        var basal = (await GetOkAsync(clamped, Summary)).GetProperty("basal");

        basal.GetProperty("rate").GetDouble().Should().Be(1.0);
        Absent(basal, "startMills").Should().BeTrue();
    }

    private static TempBasalEntity Temp(DateTime start, DateTime end, double rate) => new()
    {
        Id = Guid.NewGuid(),
        Timestamp = start,
        EndTimestamp = end,
        Rate = rate,
        Origin = "Algorithm",
        Device = "pump",
        DataSource = "test",
    };

    private static ApsSnapshotEntity Cycle(DateTime at) => new()
    {
        Id = Guid.NewGuid(),
        Timestamp = at,
        AidAlgorithm = "Trio",
        Iob = 1.25,
        Cob = 20,
        DataSource = "test",
    };

    private async Task SeedAsync(TempBasalEntity? temp, ApsSnapshotEntity cycle)
    {
        using var scope = TenantScope();
        await using var context = await scope.ServiceProvider.GetRequiredService<INocturneDbContextFactory>().CreateAsync();
        if (temp is not null)
            context.TempBasals.Add(temp);
        context.ApsSnapshots.Add(cycle);
        await context.SaveChangesAsync();
    }
}
