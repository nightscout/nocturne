using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Infrastructure.Data.Services.Deduplication;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests;

/// <summary>
/// <see cref="MissedLinks"/> against PostgreSQL under the runtime role and Row Level Security.
/// </summary>
[Trait("Category", "Integration")]
public class MissedLinksPostgresTests(MissedLinksPostgresTests.Database database)
    : IClassFixture<MissedLinksPostgresTests.Database>
{
    public sealed class Database() : MigratedDatabase("missed_links");

    private NocturneDbContext Context(Guid tenant) =>
        TestContexts.Context(database.AppConnectionString, tenant, npgsql: TestContexts.Retrying);

    private static DuplicateReconciler Service(NocturneDbContext context) => DeduplicationModules.Reconciler(context.AsFactory());

    [Fact]
    public async Task Two_passes_at_once_link_a_missed_pair_once_and_leave_another_tenants_alone()
    {
        var (tenant, other) = (await SeedTenantAsync(), await SeedTenantAsync());
        var (first, second) = await SeedPairAsync(tenant);
        await SeedPairAsync(other);
        await using var a = Context(tenant);
        await using var b = Context(tenant);

        var results = await Task.WhenAll(
            Task.Run(() => Service(a).LinkMissedAsync(null, 500, 4)),
            Task.Run(() => Service(b).LinkMissedAsync(null, 500, 4)));

        results.Sum(r => r.Linked).Should().Be(2);
        await using var check = Context(tenant);
        var links = await check.LinkedRecords.AsNoTracking().ToListAsync();
        links.Select(l => l.RecordId).Should().BeEquivalentTo([first, second]);
        links.Select(l => l.CanonicalId).Distinct().Should().ContainSingle();
        (await check.Boluses.AsNoTracking().Where(x => !x.IsDuplicate).Select(x => x.Id).ToListAsync()).Should().Equal(first);
        await using var elsewhere = Context(other);
        (await elsewhere.LinkedRecords.AnyAsync()).Should().BeFalse();
    }

    /// <summary>Readings of years, of which a run may read only those of the last day.</summary>
    [Fact]
    public async Task The_search_reads_the_rows_changed_in_its_window_and_not_the_table()
    {
        var tenant = await SeedTenantAsync();
        await SeedReadingsAsync(tenant, old: 40_000, today: 300);
        await using (var context = Context(tenant))
            (await Service(context).LinkMissedAsync(null, 500, 4)).Linked.Should().Be(0);

        await using var conn = new NpgsqlConnection(database.AppConnectionString);
        await conn.OpenAsync();
        await conn.PinTenantAsync(tenant);
        var now = DateTime.UtcNow;
        var window = new LinkedRecordTypes.MissedWindow(now.AddDays(-1), now, After: null, Take: 500);
        await using var ctx = TestContexts.ContextOver(conn, tenant);
        await using var command = LinkedRecordTypes.MissedOf(
            ctx.SensorGlucose, ctx, "sensorglucose", nameof(SensorGlucoseEntity.Id), nameof(SensorGlucoseEntity.SysCreatedAt), window)
            .CreateDbCommand();
        command.CommandText = "EXPLAIN " + command.CommandText;
        var plan = new List<string>();
        await using (var reader = await command.ExecuteReaderAsync())
            while (await reader.ReadAsync())
                plan.Add(reader.GetString(0));

        string.Join('\n', plan).Should().Contain("ix_sensor_glucose_tenant_history").And.NotContain("Seq Scan on sensor_glucose");
    }

    private async Task SeedReadingsAsync(Guid tenant, int old, int today)
    {
        await using var conn = new NpgsqlConnection(database.MigratorConnectionString);
        await conn.OpenAsync();
        await conn.PinTenantAsync(tenant);
        await using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = 300;
        cmd.CommandText = """
            WITH g AS MATERIALIZED (
                SELECT gen_random_uuid() AS id, i,
                       CASE WHEN i <= @today THEN now() - interval '10 minutes' - make_interval(mins => i)
                            ELSE now() - interval '2 days' - make_interval(mins => 5 * i) END AS ts
                FROM generate_series(1, @today + @old) i
            ), readings AS (
                INSERT INTO sensor_glucose (id, tenant_id, timestamp, mgdl, data_source, deleted_by_user, sys_created_at, sys_updated_at)
                SELECT id, @tid, ts, 100, 'source-a', false, ts, ts FROM g
            )
            INSERT INTO linked_records (id, tenant_id, canonical_id, record_type, record_id, data_source, is_primary, source_timestamp, sys_created_at)
            SELECT gen_random_uuid(), @tid, gen_random_uuid(), 'sensorglucose', id, 'source-a', true, (extract(epoch FROM ts) * 1000)::bigint, ts
            FROM g WHERE i <= @today;
            ANALYZE sensor_glucose, linked_records;
            """;
        cmd.Parameters.AddWithValue("tid", tenant);
        cmd.Parameters.AddWithValue("old", old);
        cmd.Parameters.AddWithValue("today", today);
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<(Guid First, Guid Second)> SeedPairAsync(Guid tenant)
    {
        var at = DateTime.UtcNow.AddHours(-1);
        await using var seed = Context(tenant);
        var (first, second) = (Bolus(tenant, at, "mylife-connector"), Bolus(tenant, at.AddSeconds(5), "glooko-connector"));
        seed.Boluses.AddRange(first, second);
        await seed.SaveChangesAsync();
        await seed.Boluses.ExecuteUpdateAsync(s => s.SetProperty(b => b.SysCreatedAt, DateTime.UtcNow.AddMinutes(-10)));
        return (first.Id, second.Id);
    }

    private static BolusEntity Bolus(Guid tenant, DateTime at, string source) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenant,
        Timestamp = at,
        Insulin = 2,
        DataSource = source,
    };

    private async Task<Guid> SeedTenantAsync()
    {
        var tenant = Guid.NewGuid();
        await using var conn = new NpgsqlConnection(database.MigratorConnectionString);
        await conn.OpenAsync();
        await conn.SeedTenantAsync(tenant, $"missed-{tenant:N}", "missed-links-test");
        return tenant;
    }
}
