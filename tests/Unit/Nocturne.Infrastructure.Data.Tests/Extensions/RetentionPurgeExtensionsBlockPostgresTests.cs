using Microsoft.EntityFrameworkCore.Metadata;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Extensions;

/// <summary>
/// <see cref="RetentionPurgeExtensions.PurgeOlderThanAsync"/> with re-creation blocks, on PostgreSQL
/// under the runtime role: each purged row the user deleted leaves a block for each identity it holds,
/// with its source, in the purge's own statement; a row the system deleted leaves none.
/// </summary>
[Trait("Category", "Integration")]
public class RetentionPurgeExtensionsBlockPostgresTests(RetentionPurgeExtensionsBlockPostgresTests.Database database)
    : IClassFixture<RetentionPurgeExtensionsBlockPostgresTests.Database>
{
    public sealed class Database() : MigratedDatabase("retention_purge_blocks");

    private NocturneDbContext Context(Guid tenant) => TestContexts.Context(database.AppConnectionString, tenant);

    private async Task<Guid> SeedAsync()
    {
        var tenant = Guid.NewGuid();
        await NpgsqlTestCommands.SeedTenantAsync(database.MigratorConnectionString, tenant);
        await using var conn = new NpgsqlConnection(database.MigratorConnectionString);
        await conn.OpenAsync();
        await conn.PinTenantAsync(tenant);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO body_weights (id, tenant_id, mills, weight_kg, data_source, sync_identifier, original_id, sys_created_at, sys_updated_at, deleted_at, deleted_by_user)
            VALUES (gen_random_uuid(), @tenant, 0, 81.5, 'scale', 'by-user', 'orig-user', now(), now(), now() - interval '40 days', true),
                   (gen_random_uuid(), @tenant, 0, 82.5, 'scale', 'by-system', 'orig-system', now(), now(), now() - interval '40 days', false),
                   (gen_random_uuid(), @tenant, 0, 83.5, 'scale', 'recent', 'orig-recent', now(), now(), now() - interval '1 day', true);
            """;
        cmd.Parameters.Add(new NpgsqlParameter("@tenant", tenant));
        await cmd.ExecuteNonQueryAsync();
        return tenant;
    }

    [Fact]
    public async Task PurgeOlderThanAsync_LeavesBlocksOnlyForTheUserDeletesItPurges()
    {
        var tenant = await SeedAsync();
        var factory = new SuppliedContextFactory(() => Context(tenant));
        IEntityType entity;
        await using (var model = Context(tenant))
            entity = model.Model.FindEntityType(typeof(BodyWeightEntity))!;

        var purged = await factory.PurgeOlderThanAsync(
            tenant, "body_weights", "deleted_at", TimeSpan.FromDays(30), userDeleteBlocksOf: entity);

        purged.Should().Be(2);
        await using var db = Context(tenant);
        (await db.BodyWeights.IncludingDeleted().Select(b => b.SyncIdentifier).ToListAsync()).Should().Equal("recent");
        var blocks = await db.RecreationBlocks
            .Select(b => new { b.RecordTable, b.KeyKind, b.Key, b.DataSource })
            .ToListAsync();
        blocks.Should().NotBeEmpty().And.OnlyContain(b => b.RecordTable == "body_weights" && b.DataSource == "scale");
        blocks.Should().ContainEquivalentOf(new { KeyKind = RecreationBlockKind.SyncKey, Key = "scale|by-user" });
        blocks.Should().ContainEquivalentOf(new { KeyKind = RecreationBlockKind.OriginalId, Key = "orig-user" });
        blocks.Should().NotContain(b => b.Key.Contains("system") || b.Key.Contains("recent"));
    }

    [Fact]
    public async Task ASleepSessionTheUserDeleted_IsNotImportedAgainAfterItsPurge()
    {
        var tenant = Guid.NewGuid();
        await NpgsqlTestCommands.SeedTenantAsync(database.MigratorConnectionString, tenant);
        var factory = new SuppliedContextFactory(() => Context(tenant));
        var sessions = new SleepSessionRepository(factory, TimeProvider.System);
        SleepSession Imported() => new()
        {
            StartTime = new DateTime(2026, 3, 1, 22, 0, 0, DateTimeKind.Utc),
            EndTime = new DateTime(2026, 3, 2, 6, 0, 0, DateTimeKind.Utc),
            Source = SleepSource.Oura,
            OriginalId = "night-1",
        };
        await sessions.UpsertSessionAsync(Imported());
        IEntityType entity;
        await using (var db = Context(tenant))
        {
            entity = db.Model.FindEntityType(typeof(SleepSessionEntity))!;
            var row = await db.SleepSessions.SingleAsync();
            row.DeletedAt = DateTime.UtcNow.AddDays(-40);
            db.Entry(row).Property("DeletedByUser").CurrentValue = true;
            await db.SaveChangesAsync();
        }

        (await factory.PurgeOlderThanAsync(
            tenant, "sleep_sessions", "deleted_at", TimeSpan.FromDays(30), userDeleteBlocksOf: entity)).Should().Be(1);

        await FluentActions.Awaiting(() => sessions.UpsertSessionAsync(Imported())).Should().ThrowAsync<RecreationBlockedException>();
    }

    private async Task LinkEveryRowAsync(Guid tenant)
    {
        await using var db = Context(tenant);
        var ids = await db.BodyWeights.IncludingDeleted().Select(b => b.Id).ToListAsync();
        db.LinkedRecords.AddRange(ids.Select(id => new LinkedRecordEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant,
            CanonicalId = Guid.CreateVersion7(),
            RecordType = LinkType,
            RecordId = id,
            DataSource = "scale",
            IsPrimary = true,
            SysCreatedAt = DateTime.UtcNow,
        }));
        await db.SaveChangesAsync();
    }

    private const string LinkType = "body_weight";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PurgeOlderThanAsync_WithALinkType_DeletesOnlyThePurgedRowsLinks(bool blocks)
    {
        var tenant = await SeedAsync();
        await LinkEveryRowAsync(tenant);
        var factory = new SuppliedContextFactory(() => Context(tenant));
        await using (var model = Context(tenant))
        {
            var entity = blocks ? model.Model.FindEntityType(typeof(BodyWeightEntity)) : null;
            (await factory.PurgeOlderThanAsync(
                    tenant, "body_weights", "deleted_at", TimeSpan.FromDays(30), linkedRecordType: LinkType, userDeleteBlocksOf: entity))
                .Should().Be(2);
        }

        await using var db = Context(tenant);
        var kept = await db.BodyWeights.IncludingDeleted().Select(b => b.Id).SingleAsync();
        (await db.LinkedRecords.Select(l => l.RecordId).ToListAsync()).Should().Equal(kept);
        (await db.RecreationBlocks.AnyAsync()).Should().Be(blocks);
    }

    [Fact]
    public async Task PurgeOlderThanAsync_WithoutBlocks_LeavesNone()
    {
        var tenant = await SeedAsync();
        var factory = new SuppliedContextFactory(() => Context(tenant));

        (await factory.PurgeOlderThanAsync(tenant, "body_weights", "deleted_at", TimeSpan.FromDays(30))).Should().Be(2);

        await using var db = Context(tenant);
        (await db.RecreationBlocks.AnyAsync()).Should().BeFalse();
    }
}
