using System.Data.Common;
using System.Diagnostics;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Nocturne.Core.Contracts.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit.Abstractions;

namespace Nocturne.Infrastructure.Data.Tests.Rls;

/// <summary>
/// What both legacy id case jobs ask of the database on a tenant with many records: a walk of everything, which a tenant
/// has twice, and the read of what changed since, which each has every day and at each start.
/// </summary>
[Trait("Category", "Integration")]
public class LegacyIdCaseBackfillLoadTests(ITestOutputHelper output) : MigratedDatabase("legacy_id_backfill_load")
{
    private const int Readings = 120_000;
    private const int Boluses = 30_000;
    private const int RowsPerStep = 5_000;

    [Fact]
    public async Task A_walk_reads_each_row_in_one_window_and_a_later_read_only_what_changed()
    {
        var tenant = Guid.NewGuid();
        await PlanTestSupport.SeedAsync(
            this, tenant, "sensor_glucose", "(id, tenant_id, timestamp, mgdl, data_source, legacy_id, sys_created_at, sys_updated_at)",
            "gen_random_uuid(), @tid, now() - make_interval(mins => 5 * g), 100, 'source', gen_random_uuid()::text, "
            + "now() - make_interval(days => 9, mins => g), now() - make_interval(days => 9, mins => g)",
            Readings);
        await using (var conn = await OpenMigratorConnectionAsync())
        {
            await conn.PinTenantAsync(tenant);
            await conn.ExecuteAsync(
                $"""
                INSERT INTO boluses (id, tenant_id, timestamp, insulin, automatic, bolus_kind, data_source, legacy_id, sys_created_at, sys_updated_at)
                SELECT gen_random_uuid(), @tid, now() - make_interval(mins => 30 * g), 1, false, 'Manual', 'source', gen_random_uuid()::text,
                       now() - make_interval(days => 9, mins => g), now() - make_interval(days => 9, mins => g)
                FROM generate_series(1, {Boluses}) g;
                ANALYZE boluses;
                """,
                ("tid", tenant));
        }

        var records = await WalkAsync(tenant, LegacyIdCaseScope.Records, TableWalkPosition.Start.At);
        var profiles = await WalkAsync(tenant, LegacyIdCaseScope.ProfileDocuments, TableWalkPosition.Start.At);
        var sinceRecords = await WalkAsync(tenant, LegacyIdCaseScope.Records, DateTime.UtcNow.AddDays(-2));
        var sinceProfiles = await WalkAsync(tenant, LegacyIdCaseScope.ProfileDocuments, DateTime.UtcNow.AddDays(-2));

        records.Windows.Should().Be(Readings / RowsPerStep + (Boluses / RowsPerStep) + sinceRecords.Windows);
        profiles.Windows.Should().Be(sinceProfiles.Windows);
        sinceRecords.Commands.Should().Be(sinceRecords.Windows, "with nothing changed, each table and the blocks cost one read");
        sinceProfiles.Commands.Should().Be(sinceProfiles.Windows);
    }

    /// <summary>After a long rollback every record of the time can be held twice.</summary>
    [Fact]
    public async Task A_window_of_records_held_twice_asks_no_more_for_each_of_them()
    {
        const int Pairs = 2_500;
        var tenant = Guid.NewGuid();
        await PlanTestSupport.SeedAsync(
            this, tenant, "carb_intakes", "(id, tenant_id, timestamp, carbs, data_source, legacy_id, sys_created_at, sys_updated_at)",
            "gen_random_uuid(), @tid, now() - make_interval(mins => g / 2), 1, 'source', "
            + "CASE WHEN g % 2 = 0 THEN upper(md5((g / 2)::text)) ELSE md5(((g + 1) / 2)::text) END, now(), now() - make_interval(secs => g)",
            2 * Pairs);

        var (_, commands) = await WalkAsync(tenant, LegacyIdCaseScope.Records, DateTime.UtcNow.AddDays(-2));

        await using var conn = await OpenMigratorConnectionAsync();
        await conn.PinTenantAsync(tenant);
        (await conn.QueryAsync("SELECT count(*) FROM carb_intakes WHERE deleted_at IS NULL AND legacy_id = lower(legacy_id)", r => r.GetInt64(0)))
            .Should().Equal(Pairs);
        commands.Should().BeLessThan(60);
    }

    private async Task<(int Windows, int Commands)> WalkAsync(Guid tenant, LegacyIdCaseScope scope, DateTime from)
    {
        await using var conn = await OpenAppConnectionAsync();
        await conn.PinTenantAsync(tenant);
        var counter = new CommandCounter();
        await using var ctx = TestContexts.ContextOver(conn, tenant, counter);
        var backfill = new LegacyIdCaseBackfill(new TestNocturneDbContextFactory(ctx), RowsPerStep);
        var position = TableWalkPosition.Start with { At = from };
        var windows = 0;
        var watch = Stopwatch.StartNew();
        for (TableWalkPosition? next = position; next is not null; windows++)
        {
            next = (await backfill.RunAsync(scope, next)).Next;
            if (next is { } start && start.After == Guid.Empty)
                next = start with { At = from };
        }

        output.WriteLine($"{scope} since {from:u}: {windows} windows, {counter.Count} commands, {watch.ElapsedMilliseconds} ms");
        return (windows, counter.Count);
    }

    private sealed class CommandCounter : DbCommandInterceptor
    {
        public int Count { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Count++;
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Count++;
            return ValueTask.FromResult(result);
        }
    }
}
