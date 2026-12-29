using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.BackgroundServices;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Interceptors;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models.Connectors;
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

    private NocturneDbContext Context(params IInterceptor[] interceptors) =>
        TestContexts.Context(database.AppConnectionString, interceptors: interceptors);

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

        (await ExpiredAsync(tenant, table)).Should().Equal(bySystem);
    }

    /// <summary>
    /// Allowing a re-import clears the flag that blocks one, but the delete stays a person's: the row is erased,
    /// and leaves no block, so its source can still send the record.
    /// </summary>
    [Theory]
    [MemberData(nameof(PatientRecordTables))]
    public async Task RunAsync_ErasesAUserDeleteReleasedForReimport(string table)
    {
        var tenant = Guid.NewGuid();
        await SeedTenantAsync(tenant, retentionDays: null, deletedDaysAgo: 1);
        var id = await SeedExpiredAsync(tenant, table, byUser: true);
        await OnTableAsync(tenant, table, nameof(ReleaseAsync), id);

        await RunForAsync(tenant);

        (await ExpiredAsync(tenant, table)).Should().BeEmpty();
        await using var db = Context();
        db.TenantId = tenant;
        (await db.RecreationBlocks.AnyAsync(b => b.RecordTable == table)).Should().BeFalse();
    }

    /// <summary>A released row that is live again and is then deleted by a sync is the sync's delete, and stays.</summary>
    [Theory]
    [MemberData(nameof(PatientRecordTables))]
    public async Task RunAsync_KeepsAReleasedRowThatWasLiveAgainAndThenDeletedByASync(string table)
    {
        var tenant = Guid.NewGuid();
        await SeedTenantAsync(tenant, retentionDays: null, deletedDaysAgo: 1);
        var id = await SeedExpiredAsync(tenant, table, byUser: true);
        await OnTableAsync(tenant, table, nameof(ReleaseAsync), id);
        await OnTableAsync(tenant, table, nameof(ReviveAsync), id);
        (await ReleasedAtAsync(tenant, table, id)).Should().BeNull("a live row keeps no mark");
        await OnTableAsync(tenant, table, nameof(SyncDeleteAsync), id);
        await AgeAsync(tenant, table);

        await RunForAsync(tenant);

        (await ExpiredAsync(tenant, table)).Should().Equal(id);
    }

    /// <summary>
    /// A version of Nocturne from before the mark, serving beside this one, makes a row live again without
    /// clearing it: the later sync delete has another time, so the row stays.
    /// </summary>
    [Fact]
    public async Task RunAsync_KeepsASyncDeleteOfARowWhoseMarkWasNotCleared()
    {
        const string table = "heart_rates";
        var tenant = Guid.NewGuid();
        await SeedTenantAsync(tenant, retentionDays: null, deletedDaysAgo: 1);
        var id = await SeedExpiredAsync(tenant, table, byUser: true);
        await OnTableAsync(tenant, table, nameof(ReleaseAsync), id);
        await ExecuteAsync(tenant, $"UPDATE {table} SET deleted_at = NULL WHERE tenant_id = @tenant");
        await OnTableAsync(tenant, table, nameof(SyncDeleteAsync), id);
        await AgeAsync(tenant, table);
        (await ReleasedAtAsync(tenant, table, id)).Should().NotBeNull();

        await RunForAsync(tenant);

        (await ExpiredAsync(tenant, table)).Should().Equal(id);
    }

    /// <summary>
    /// The whole path of one record through its repositories: deleted with its source by a person who allowed a
    /// re-import, sent again under the same id, then withdrawn by the source.
    /// </summary>
    [Fact]
    public async Task RunAsync_AHeartRateSentAgainAfterAnAllowedReimportAndWithdrawnByItsSource_Stays()
    {
        const string source = "watch";
        var tenant = Guid.NewGuid();
        await SeedTenantAsync(tenant, retentionDays: null, deletedDaysAgo: 1);
        var contexts = new SuppliedContextFactory(() =>
        {
            var context = Context(new MutationAuditInterceptor());
            context.TenantId = tenant;
            return context;
        });
        var heartRates = new HeartRateRepository(contexts, TimeProvider.System);
        var sources = new SourceOwnedDataRepository(
            contexts, new TestAuditActor { SubjectName = "tester" }, Mock.Of<IStatusOverrideKeeper>());
        HeartRate Sent(string id) => new() { Id = id, Mills = 1_780_000_000_000, Bpm = 60, DataSource = source };
        const string again = "0197a0000000000000000001", gone = "0197a0000000000000000002";
        await heartRates.UpsertAsync([Sent(again), Sent(gone)]);
        await sources.SoftDeleteAsync(RecordSelector.ForSource(source), CancellationToken.None);
        await sources.AllowReimportAsync(RecordSelector.ForSource(source), CancellationToken.None);

        await heartRates.UpsertAsync([Sent(again)]);
        Guid live;
        await using (var db = Context())
        {
            db.TenantId = tenant;
            live = (await db.HeartRates.SingleAsync()).Id;
        }

        (await heartRates.RetireAsync(source, [live], deletedAt: null)).Should().Be(1);
        await AgeAsync(tenant, "heart_rates");

        await RunForAsync(tenant);

        (await ExpiredAsync(tenant, "heart_rates")).Should().Equal(live);
    }

    /// <summary>
    /// A person who deletes everything of a source claims what a sync had deleted of it: the row is erased, and
    /// leaves no block, as the person never deleted that record itself.
    /// </summary>
    [Theory]
    [MemberData(nameof(PatientRecordTables))]
    public async Task RunAsync_ErasesASyncDeleteThatAPersonClaimed(string table)
    {
        var tenant = Guid.NewGuid();
        await SeedTenantAsync(tenant, retentionDays: null, deletedDaysAgo: 1);
        var id = await SeedExpiredAsync(tenant, table, byUser: false);
        await OnTableAsync(tenant, table, nameof(ClaimAsSystemAsync), id);
        await RunForAsync(tenant);
        (await ExpiredAsync(tenant, table)).Should().Equal([id], "a system actor claims nothing");

        await OnTableAsync(tenant, table, nameof(ClaimAsync), id);
        await RunForAsync(tenant);

        (await ExpiredAsync(tenant, table)).Should().BeEmpty();
        await using var db = Context();
        db.TenantId = tenant;
        (await db.RecreationBlocks.AnyAsync(b => b.RecordTable == table)).Should().BeFalse();
    }

    /// <summary>
    /// A source withdrew records before a person deletes all its data, with or without allowing a re-import:
    /// those are erased too, but the source may still send them again. What another source withdrew stays, and a
    /// person's delete of one record claims nothing.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunAsync_ErasesWhatASourceWithdrewBeforeAPersonDeletedItsData(bool allowReimport)
    {
        const string source = "watch", other = "band";
        var tenant = Guid.NewGuid();
        await SeedTenantAsync(tenant, retentionDays: null, deletedDaysAgo: 1);
        var contexts = new SuppliedContextFactory(() =>
        {
            var context = Context(new MutationAuditInterceptor());
            context.TenantId = tenant;
            return context;
        });
        var heartRates = new HeartRateRepository(contexts, TimeProvider.System);
        var sources = new SourceOwnedDataRepository(
            contexts, new TestAuditActor { SubjectName = "tester" }, Mock.Of<IStatusOverrideKeeper>());
        HeartRate Sent(int bpm, string from) => new()
        {
            Id = $"0197a00000000000000000{bpm}", Mills = 1_780_000_000_000 + bpm * 60_000, Bpm = bpm, DataSource = from,
        };
        const int withdrawn = 61, resent = 62, live = 63, others = 64, single = 65;
        await heartRates.UpsertAsync(
            [Sent(withdrawn, source), Sent(resent, source), Sent(live, source), Sent(others, other), Sent(single, other)]);
        Dictionary<int, Guid> ids;
        await using (var db = Context())
        {
            db.TenantId = tenant;
            ids = await db.HeartRates.ToDictionaryAsync(h => h.Bpm, h => h.Id);
        }

        (await heartRates.RetireAsync(source, [ids[withdrawn], ids[resent]], deletedAt: null)).Should().Be(2);
        (await heartRates.RetireAsync(other, [ids[others]], deletedAt: null)).Should().Be(1);
        await OnTableAsync(tenant, "heart_rates", nameof(UserDeleteAsync), ids[single]);

        await sources.SoftDeleteAsync(RecordSelector.ForSource(source), CancellationToken.None);
        if (allowReimport)
            await sources.AllowReimportAsync(RecordSelector.ForSource(source), CancellationToken.None);

        await heartRates.UpsertAsync([Sent(resent, source), Sent(live, source)]);
        await using (var db = Context())
        {
            db.TenantId = tenant;
            (await db.HeartRates.Select(h => h.Bpm).ToListAsync()).Should().BeEquivalentTo(
                allowReimport ? [resent, live] : new[] { resent }, "the claim blocks no re-import");
        }

        await AgeAsync(tenant, "heart_rates");
        await RunForAsync(tenant);

        (await ExpiredAsync(tenant, "heart_rates")).Should().Equal(ids[others]);
    }

    private async Task OnTableAsync(Guid tenant, string table, string operation, Guid id)
    {
        await using var db = Context(new MutationAuditInterceptor());
        db.TenantId = tenant;
        var entity = SoftDeleteCleanupJob.SoftDeletableTables(db.Model).Single(t => t.Table == table).Entity.ClrType;
        await (Task)typeof(SoftDeleteCleanupPostgresTests)
            .GetMethod(operation, BindingFlags.NonPublic | BindingFlags.Static)!
            .MakeGenericMethod(entity).Invoke(null, [db, id])!;
    }

    private static IQueryable<T> Row<T>(NocturneDbContext db, Guid id) where T : class, ISoftDeletable =>
        db.Set<T>().IncludingDeleted().Where(e => EF.Property<Guid>(e, "Id") == id);

    private static async Task ReleaseAsync<T>(NocturneDbContext db, Guid id) where T : class, ITenantScoped, ISoftDeletable =>
        (await db.AuditedAllowReimportAsync(Row<T>(db, id), new TestAuditActor { SubjectName = "tester" }, "test")).Should().Be(1);

    private static async Task ClaimAsync<T>(NocturneDbContext db, Guid id) where T : class, ITenantScoped, ISoftDeletable =>
        (await db.ClaimHiddenDeletesAsync(Row<T>(db, id), new TestAuditActor { SubjectName = "tester" }, "test")).Should().Be(1);

    private static async Task ClaimAsSystemAsync<T>(NocturneDbContext db, Guid id) where T : class, ITenantScoped, ISoftDeletable =>
        (await db.ClaimHiddenDeletesAsync(Row<T>(db, id), auditContext: null, "test")).Should().Be(0);

    private static async Task UserDeleteAsync<T>(NocturneDbContext db, Guid id) where T : class, ISoftDeletable =>
        (await db.AuditedSoftDeleteAsync(Row<T>(db, id), new TestAuditActor { SubjectName = "tester" }, "test")).Should().Be(1);

    private static async Task ReviveAsync<T>(NocturneDbContext db, Guid id) where T : class, ISoftDeletable
    {
        (await Row<T>(db, id).SingleAsync()).DeletedAt = null;
        await db.SaveChangesAsync();
    }

    private static async Task SyncDeleteAsync<T>(NocturneDbContext db, Guid id) where T : class, ISoftDeletable =>
        (await db.AuditedSoftDeleteAsync(Row<T>(db, id), auditContext: null, "test")).Should().Be(1);

    /// <summary>Moves every delete of <paramref name="table"/>, and its mark, 40 days back.</summary>
    private Task AgeAsync(Guid tenant, string table) => ExecuteAsync(tenant, $"""
        UPDATE {table} SET deleted_at = deleted_at - interval '40 days', released_delete_at = released_delete_at - interval '40 days'
        WHERE tenant_id = @tenant
        """);

    private async Task ExecuteAsync(Guid tenant, string sql)
    {
        await using var conn = new NpgsqlConnection(database.MigratorConnectionString);
        await conn.OpenAsync();
        await conn.PinTenantAsync(tenant);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.Add(new NpgsqlParameter("@tenant", tenant));
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<object?> ReleasedAtAsync(Guid tenant, string table, Guid id)
    {
        await using var conn = new NpgsqlConnection(database.MigratorConnectionString);
        await conn.OpenAsync();
        await conn.PinTenantAsync(tenant);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT released_delete_at FROM {table} WHERE id = @id";
        cmd.Parameters.Add(new NpgsqlParameter("@id", id));
        var value = await cmd.ExecuteScalarAsync();
        return value is DBNull ? null : value;
    }

    /// <summary>The rows of <paramref name="table"/> left that were deleted more than 30 days ago.</summary>
    private async Task<List<Guid>> ExpiredAsync(Guid tenant, string table)
    {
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
        return left;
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
