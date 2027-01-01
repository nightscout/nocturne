using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.BackgroundServices;
using Nocturne.API.Services.Jobs;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// Where the <c>trio-target-backfill-v2</c> job stops and goes on, against Postgres. What it writes is proven by
/// <c>TrioTargetBackfillTests</c>.
/// </summary>
[Collection(ApiIntegrationShards.Six)]
[Trait("Category", "Integration")]
public class TrioTargetBackfillJobIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const int Rows = 5;

    [Fact]
    public async Task A_run_goes_on_after_the_last_row_the_one_before_it_walked()
    {
        var tenant = await TrioTenantAsync();

        var first = await RunAsync(tenant, cursor: null);

        (await TargetsAsync(tenant)).Should().Equal(101, 102, null, null, null);
        var cursor = first.Should().BeOfType<JobOutcome.Resumed>().Subject.Cursor;

        await ExecuteAsync(tenant, "UPDATE aps_snapshots SET target_bg = NULL WHERE tenant_id = @tenant");
        while (cursor is not { Page: < 0 })
            cursor = (await RunAsync(tenant, cursor)).Should().BeOfType<JobOutcome.Resumed>().Subject.Cursor;

        (await TargetsAsync(tenant)).Should().Equal([null, null, 103, 104, 105], "the rows before the cursor are not read again");
    }

    [Fact]
    public async Task A_run_stopped_between_two_pages_keeps_the_first_and_its_retry_fills_the_rest()
    {
        var tenant = await TrioTenantAsync();
        using var shutdown = new CancellationTokenSource();
        var run = RunAsync(tenant, cursor: null, pagesPerRun: 20, pause: TimeSpan.FromHours(1), shutdown.Token);
        await Eventually.UntilAsync("the first page", async () => (await TargetsAsync(tenant)).Any(t => t is not null));

        await shutdown.CancelAsync();

        await FluentActions.Awaiting(() => run).Should().ThrowAsync<OperationCanceledException>();
        (await TargetsAsync(tenant)).Should().Equal(101, 102, null, null, null);

        await RunAsync(tenant, cursor: null, pagesPerRun: 20);
        (await TargetsAsync(tenant)).Should().Equal(101, 102, 103, 104, 105);
    }

    [Fact]
    public async Task What_an_older_version_stored_after_the_walks_gets_its_target_and_nothing_from_long_before_is_read()
    {
        var tenant = await TrioTenantAsync();
        var afterThird = new DateTimeOffset(2026, 12, 1, 0, 16, 0, TimeSpan.Zero);

        var outcome = await RunAsync(tenant, new JobCursor(At: afterThird.AddDays(1), Page: -1));

        (await TargetsAsync(tenant)).Should().Equal(null, null, null, 104, 105);
        outcome.Should().BeOfType<JobOutcome.Resumed>().Subject.Cursor.Should().Match<JobCursor>(c => c.Page == -1 && c.At > afterThird.AddDays(2));
    }

    private async Task<TenantContext> TrioTenantAsync()
    {
        var slug = "trio-" + Guid.NewGuid().ToString("N")[..8];
        var tenant = new TenantContext(await AuthTestHelpers.SeedTenantAsync(Fixture, slug, "Trio"), slug, "Trio", true, false);
        await ExecuteAsync(tenant, $$"""
            INSERT INTO aps_snapshots (id, tenant_id, "timestamp", aps_system, enacted, suggested_json, sys_updated_at)
            SELECT gen_random_uuid(), @tenant, now(), 'Trio', false, jsonb_build_object('current_target', 100 + n),
                   timestamptz '2026-12-01T00:00:00Z' + n * interval '5 minutes'
            FROM generate_series(1, {{Rows}}) n
            """);
        return tenant;
    }

    private async Task<JobOutcome> RunAsync(
        TenantContext tenant, JobCursor? cursor, int pagesPerRun = 1, TimeSpan pause = default, CancellationToken ct = default)
    {
        var job = new TrioTargetBackfillJob(NullLogger<TrioTargetBackfillJob>.Instance, pageSize: 2, pagesPerRun, pause);
        await using var scope = TenantJobScope.Open(Fixture.Services, tenant, JobScheduler.AuditEndpointOf(job.Name));
        return await job.RunAsync(new JobRun(tenant, cursor, 0, scope.ServiceProvider, DateTimeOffset.UtcNow), ct);
    }

    private async Task<List<double?>> TargetsAsync(TenantContext tenant)
    {
        await using var conn = await OpenPostgresAsync();
        return await conn.QueryAsync(
            "SELECT target_bg FROM aps_snapshots WHERE tenant_id = @tenant ORDER BY sys_updated_at",
            r => r.IsDBNull(0) ? (double?)null : r.GetDouble(0),
            ("tenant", tenant.TenantId));
    }

    private async Task ExecuteAsync(TenantContext tenant, string sql)
    {
        await using var conn = await OpenPostgresAsync();
        await using var command = conn.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("tenant", tenant.TenantId);
        await command.ExecuteNonQueryAsync();
    }
}
