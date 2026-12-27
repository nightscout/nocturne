using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.BackgroundServices;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Interceptors;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.API.Tests.Services.Jobs;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Repositories.Health;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Tests.Services.BackgroundServices;

/// <summary>
/// <see cref="SoftDeleteCleanupJob"/> on PostgreSQL under the runtime role and Row Level
/// Security: each tenant's own retention row decides how long its soft-deleted records survive.
/// </summary>
[Trait("Category", "Integration")]
public class SoftDeleteCleanupPostgresTests(SoftDeleteCleanupPostgresTests.Database database)
    : IClassFixture<SoftDeleteCleanupPostgresTests.Database>
{
    public sealed class Database() : MigratedDatabase("soft_delete_cleanup");

    /// <summary>Runs the job for <paramref name="tenant"/> in a scope resolved to it.</summary>
    private async Task RunForAsync(Guid tenant)
    {
        await using var services = new ServiceCollection()
            .AddSingleton<INocturneDbContextFactory>(new SuppliedContextFactory(() =>
            {
                var context = Context();
                context.TenantId = tenant;
                return context;
            }))
            .AddSingleton(TimeProvider.System)
            .AddScoped<IAuditConfigStore, AuditConfigRepository>()
            .BuildServiceProvider();
        var job = new SoftDeleteCleanupJob(new ConfigurationBuilder().Build(), NullLogger<SoftDeleteCleanupJob>.Instance);

        var outcome = await job.RunAsync(
            JobRuns.For(tenant, services),
            CancellationToken.None);

        outcome.Should().BeOfType<JobOutcome.Resumed>().Which.Cursor.Should().BeNull();
    }

    private NocturneDbContext Context() =>
        TestContexts.Context(database.AppConnectionString);

    private async Task SeedTenantAsync(Guid tenant, int? retentionDays, int deletedDaysAgo)
    {
        await using var conn = new NpgsqlConnection(database.MigratorConnectionString);
        await conn.OpenAsync();
        await conn.SeedTenantAsync(tenant, $"soft-delete-{tenant:N}", "soft-delete-cleanup-test");
        await conn.PinTenantAsync(tenant);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO tenant_data_retention_config (id, tenant_id, soft_delete_retention_days, created_at, updated_at)
            SELECT gen_random_uuid(), @tenant, @days, now(), now() WHERE @days IS NOT NULL;
            INSERT INTO body_weights (id, tenant_id, mills, weight_kg, sys_created_at, sys_updated_at, deleted_at, deleted_by_user)
            VALUES (gen_random_uuid(), @tenant, 0, 70, now(), now(), now() - make_interval(days => @ago), true);
            """;
        cmd.Parameters.Add(new NpgsqlParameter("@tenant", tenant));
        cmd.Parameters.Add(new NpgsqlParameter("@days", NpgsqlTypes.NpgsqlDbType.Integer)
        {
            Value = (object?)retentionDays ?? DBNull.Value
        });
        cmd.Parameters.Add(new NpgsqlParameter("@ago", deletedDaysAgo));
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<long> BodyWeightCountAsync(Guid tenant)
    {
        await using var conn = new NpgsqlConnection(database.MigratorConnectionString);
        await conn.OpenAsync();
        await conn.PinTenantAsync(tenant);
        return await conn.ScalarAsync<long>(
            "SELECT count(*) FROM body_weights WHERE tenant_id = @tenant;", ("tenant", tenant));
    }

    /// <summary>
    /// The tables behind the v3 collections keep their tombstones past the window, with their links,
    /// so a v3 history read can still send the deleted document.
    /// </summary>
    [Fact]
    public async Task RunAsync_KeepsTheTombstonesOfTheV3CollectionTables()
    {
        var tenant = Guid.NewGuid();
        await SeedTenantAsync(tenant, retentionDays: null, deletedDaysAgo: 40);
        var expired = Guid.CreateVersion7();
        await using (var seed = Context())
        {
            seed.TenantId = tenant;
            seed.Boluses.Add(new BolusEntity
            {
                Id = expired,
                TenantId = tenant,
                Insulin = 1,
                Timestamp = DateTime.UtcNow,
                DeletedAt = DateTime.UtcNow.AddDays(-40),
            });
            seed.LinkedRecords.Add(Link(tenant, "bolus", expired));
            await seed.SaveChangesAsync();
        }

        await RunForAsync(tenant);

        await using var db = Context();
        db.TenantId = tenant;
        (await db.Boluses.IgnoreQueryFilters().Where(b => b.TenantId == tenant).Select(b => b.Id).ToListAsync())
            .Should().Equal(expired);
        (await db.LinkedRecords.Select(l => l.RecordId).ToListAsync()).Should().Equal(expired);
        (await BodyWeightCountAsync(tenant)).Should().Be(0, "a table outside the v3 collections is still purged");
    }

    /// <summary>
    /// A purged row the user deleted leaves a data-free block for each of its identities, which stops a
    /// resync of the record; a row the system deleted stays and leaves none, so its record may come back.
    /// </summary>
    [Fact]
    public async Task RunAsync_LeavesBlocksForTheUserDeletesItPurges()
    {
        var tenant = Guid.NewGuid();
        await SeedTenantAsync(tenant, retentionDays: null, deletedDaysAgo: 1);
        await using (var conn = new NpgsqlConnection(database.MigratorConnectionString))
        {
            await conn.OpenAsync();
            await conn.PinTenantAsync(tenant);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO body_weights (id, tenant_id, mills, weight_kg, data_source, sync_identifier, sys_created_at, sys_updated_at, deleted_at, deleted_by_user)
                VALUES (gen_random_uuid(), @tenant, 0, 81.5, 'scale', 'by-user', now(), now(), now() - interval '40 days', true),
                       (gen_random_uuid(), @tenant, 0, 82.5, 'scale', 'by-system', now(), now(), now() - interval '40 days', false);
                """;
            cmd.Parameters.Add(new NpgsqlParameter("@tenant", tenant));
            await cmd.ExecuteNonQueryAsync();
        }

        await RunForAsync(tenant);

        await using (var db = Context())
        {
            db.TenantId = tenant;
            (await db.BodyWeights.IgnoreQueryFilters().Where(b => b.DataSource == "scale").Select(b => b.SyncIdentifier).ToListAsync())
                .Should().Equal("by-system");
            var blocks = await db.RecreationBlocks.ToListAsync();
            blocks.Should().ContainSingle(b => b.KeyKind == RecreationBlockKind.SyncKey)
                .Which.Should().BeEquivalentTo(new { RecordTable = "body_weights", Key = "scale|by-user", DataSource = "scale" });
            blocks.Should().OnlyContain(b => b.RecordTable == "body_weights");
        }

        var repository = new BodyWeightRepository(new SuppliedContextFactory(() =>
        {
            var context = Context();
            context.TenantId = tenant;
            return context;
        }), TimeProvider.System);
        await repository.UpsertAsync(
        [
            new BodyWeight { Mills = 1, WeightKg = 81.5m, DataSource = "scale", SyncIdentifier = "by-user" },
            new BodyWeight { Mills = 1, WeightKg = 82.5m, DataSource = "scale", SyncIdentifier = "by-system" },
        ]);

        await using var after = Context();
        after.TenantId = tenant;
        (await after.BodyWeights.Where(b => b.DataSource == "scale").Select(b => b.SyncIdentifier).ToListAsync())
            .Should().Equal("by-system");
    }

    /// <summary>The purged tables that hold patient records.</summary>
    public static TheoryData<string> PatientRecordTables =>
    [
        "basal_injections", "body_weights", "devices", "fluid_intakes", "heart_rates", "lab_hba1c_results",
        "patient_devices", "patient_insulins", "patient_records", "sensor_state_reports", "site_placements",
        "sleep_sessions", "step_counts",
    ];

    /// <summary>
    /// A record a connector, a sync or a job deleted is kept past the window, still deleted; one a user
    /// deleted is erased.
    /// </summary>
    [Theory]
    [MemberData(nameof(PatientRecordTables))]
    public async Task RunAsync_ErasesOnlyTheUserDeletesOfAPatientRecordTable(string table)
    {
        var tenant = Guid.NewGuid();
        await SeedTenantAsync(tenant, retentionDays: null, deletedDaysAgo: 1);
        var bySystem = await SeedExpiredAsync(tenant, table, byUser: false);
        await SeedExpiredAsync(tenant, table, byUser: true);

        await RunForAsync(tenant);

        await using var conn = new NpgsqlConnection(database.MigratorConnectionString);
        await conn.OpenAsync();
        await conn.PinTenantAsync(tenant);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT id FROM {table} WHERE tenant_id = @tenant AND deleted_at < now() - interval '30 days'";
        cmd.Parameters.Add(new NpgsqlParameter("@tenant", tenant));
        var left = new List<Guid>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            left.Add(reader.GetGuid(0));
        left.Should().Equal(bySystem);
    }

    /// <summary>
    /// Adds a row of <paramref name="table"/> deleted 40 days ago, with a filler in every column the table
    /// requires and gives no default.
    /// </summary>
    private async Task<Guid> SeedExpiredAsync(Guid tenant, string table, bool byUser)
    {
        await using var conn = new NpgsqlConnection(database.MigratorConnectionString);
        await conn.OpenAsync();
        await conn.PinTenantAsync(tenant);

        var values = new Dictionary<string, string>
        {
            ["id"] = "@id",
            ["tenant_id"] = "@tenant",
            ["deleted_at"] = "now() - interval '40 days'",
            ["deleted_by_user"] = "@byUser",
        };
        await using (var columns = conn.CreateCommand())
        {
            columns.CommandText = """
                SELECT column_name, data_type FROM information_schema.columns
                WHERE table_schema = 'public' AND table_name = @table
                  AND is_nullable = 'NO' AND column_default IS NULL AND is_generated = 'NEVER' AND is_identity = 'NO'
                """;
            columns.Parameters.Add(new NpgsqlParameter("@table", table));
            await using var reader = await columns.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                values.TryAdd(reader.GetString(0), reader.GetString(1) switch
                {
                    "uuid" => "gen_random_uuid()",
                    "boolean" => "false",
                    "timestamp with time zone" => "now()",
                    "date" => "current_date",
                    "jsonb" => "'{}'::jsonb",
                    "text" or "character varying" => "'x'",
                    _ => "1",
                });
            }
        }

        var id = Guid.CreateVersion7();
        await using var insert = conn.CreateCommand();
        insert.CommandText = $"INSERT INTO {table} ({string.Join(", ", values.Keys)}) VALUES ({string.Join(", ", values.Values)})";
        insert.Parameters.Add(new NpgsqlParameter("@id", id));
        insert.Parameters.Add(new NpgsqlParameter("@tenant", tenant));
        insert.Parameters.Add(new NpgsqlParameter("@byUser", byUser));
        (await insert.ExecuteNonQueryAsync()).Should().Be(1);
        return id;
    }

    private static LinkedRecordEntity Link(Guid tenant, string recordType, Guid recordId) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenant,
        CanonicalId = Guid.CreateVersion7(),
        RecordType = recordType,
        RecordId = recordId,
        SourceTimestamp = 0,
        DataSource = "test",
        IsPrimary = true,
        SysCreatedAt = DateTime.UtcNow,
    };

    [Fact]
    public async Task RunAsync_AppliesEachTenantsOwnRetention()
    {
        var longRetention = Guid.NewGuid();
        var defaultRetention = Guid.NewGuid();
        await SeedTenantAsync(longRetention, retentionDays: 60, deletedDaysAgo: 40);
        await SeedTenantAsync(defaultRetention, retentionDays: null, deletedDaysAgo: 40);

        await RunForAsync(longRetention);
        await RunForAsync(defaultRetention);

        (await BodyWeightCountAsync(longRetention)).Should().Be(1);
        (await BodyWeightCountAsync(defaultRetention)).Should().Be(0);
    }
}
