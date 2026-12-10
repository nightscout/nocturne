using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Nocturne.Infrastructure.Data.Migrations;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Migrations;

/// <summary>
/// Runs <c>AddStateSpanSysUpdatedAt</c> on a real PostgreSQL as the migrator, which row level security binds,
/// over two tenants and a tenant with more than a page of spans: each span's history stamps start as its
/// created and updated times, the history index replaces the one on <c>updated_at</c>, running the
/// backfill again moves nothing, and a boot killed before the history row re-runs the whole migration.
/// </summary>
public class AddStateSpanSysUpdatedAtFixture : IAsyncLifetime
{
    private const string PriorMigration = "20261208121911_AddInferenceHiddenToDeviceEvents";
    private const string Migration = "20261209081404_AddStateSpanSysUpdatedAt";

    internal static readonly Guid TenantA = Guid.Parse("a1000000-0000-7000-8000-000000000001");
    internal static readonly Guid TenantB = Guid.Parse("b2000000-0000-7000-8000-000000000002");
    internal static readonly Guid Bulk = Guid.Parse("c3000000-0000-7000-8000-000000000003");

    internal static readonly Guid InA = Row(1);
    internal static readonly Guid DeletedInA = Row(2);
    internal static readonly Guid InB = Row(3);

    internal static readonly DateTime Created = new(2026, 3, 1, 10, 0, 0, DateTimeKind.Utc);
    internal static readonly DateTime Updated = new(2026, 3, 2, 11, 30, 0, 123, DateTimeKind.Utc);

    internal const int BulkRows = AddStateSpanSysUpdatedAt.PageSize + 5;

    private string _migrator = string.Empty;

    internal sealed record Stamps(DateTime Created, DateTime Updated, DateTime SysCreated, DateTime SysUpdated);

    internal Dictionary<Guid, Stamps> AfterUp { get; private set; } = [];
    internal Dictionary<Guid, Stamps> AfterSecondRun { get; private set; } = [];
    internal long BulkBackfilled { get; private set; }
    internal Dictionary<Guid, Stamps> AfterRestart { get; private set; } = [];
    internal List<string> IndexesAfterRestart { get; private set; } = [];
    internal List<string> Indexes { get; private set; } = [];
    internal List<string> IndexesAfterDown { get; private set; } = [];

    public async Task InitializeAsync()
    {
        var database = await SharedPostgres.CreateDatabaseAtMigrationAsync(PriorMigration, "state_span_sys_updated_at");
        _migrator = database.MigratorConnectionString;

        foreach (var tenant in new[] { TenantA, TenantB, Bulk })
            await NpgsqlTestCommands.SeedTenantAsync(_migrator, tenant, $"ss-{tenant:N}", "ss");

        await InsertAsync(TenantA, InA);
        await InsertAsync(TenantA, DeletedInA, deleted: true);
        await InsertAsync(TenantB, InB);
        await NpgsqlTestCommands.ExecuteAsTenantAsync(_migrator, Bulk, $$"""
            INSERT INTO state_spans (id, tenant_id, category, state, start_timestamp, created_at, updated_at)
            SELECT gen_random_uuid(), '{{Bulk}}', 'Override', 'Custom', now() - make_interval(secs => n),
                   '{{Created:O}}'::timestamptz + make_interval(secs => n), '{{Updated:O}}'::timestamptz + make_interval(secs => n)
            FROM generate_series(1, {{BulkRows}}) AS n;
            """);

        await MigrateToAsync(Migration);
        AfterUp = await ReadAsync();
        BulkBackfilled = await BulkCountAsync("sys_updated_at = updated_at AND sys_created_at = created_at");
        Indexes = await IndexNamesAsync();

        await NpgsqlTestCommands.ExecuteAsync(_migrator, AddStateSpanSysUpdatedAt.BackfillSql);
        AfterSecondRun = await ReadAsync();

        await NpgsqlTestCommands.ExecuteAsync(_migrator, $"DELETE FROM \"__EFMigrationsHistory\" WHERE \"MigrationId\" = '{Migration}'");
        await MigrateToAsync(Migration);
        AfterRestart = await ReadAsync();
        IndexesAfterRestart = await IndexNamesAsync();

        await MigrateToAsync(PriorMigration);
        IndexesAfterDown = await IndexNamesAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private Task InsertAsync(Guid tenant, Guid id, bool deleted = false) =>
        NpgsqlTestCommands.ExecuteAsTenantAsync(_migrator, tenant, $"""
            INSERT INTO state_spans (id, tenant_id, category, state, start_timestamp, created_at, updated_at, deleted_at)
            VALUES ('{id}', '{tenant}', 'Override', 'Custom', now(), '{Created:O}', '{Updated:O}', {(deleted ? "now()" : "NULL")});
            """);

    private async Task<Dictionary<Guid, Stamps>> ReadAsync()
    {
        var rows = new Dictionary<Guid, Stamps>();
        foreach (var tenant in new[] { TenantA, TenantB })
        {
            await using var conn = await NpgsqlTestCommands.OpenAsync(_migrator);
            await conn.PinTenantAsync(tenant);
            var read = await conn.QueryAsync(
                "SELECT id, created_at, updated_at, sys_created_at, sys_updated_at FROM state_spans",
                r => (r.GetGuid(0), new Stamps(r.GetDateTime(1), r.GetDateTime(2), r.GetDateTime(3), r.GetDateTime(4))));
            foreach (var (id, row) in read)
                rows[id] = row;
        }

        return rows;
    }

    private async Task<long> BulkCountAsync(string condition)
    {
        await using var conn = await NpgsqlTestCommands.OpenAsync(_migrator);
        await conn.PinTenantAsync(Bulk);
        return await conn.ScalarAsync<long>($"SELECT count(*) FROM state_spans WHERE {condition}");
    }

    private async Task<List<string>> IndexNamesAsync()
    {
        await using var conn = await NpgsqlTestCommands.OpenAsync(_migrator);
        return await conn.QueryAsync(
            "SELECT indexname FROM pg_indexes WHERE tablename = 'state_spans' AND indexname LIKE 'ix_state_spans_tenant_category_%' ORDER BY indexname",
            r => r.GetString(0));
    }

    private static Guid Row(int n) => Guid.Parse($"e4000000-0000-7000-8000-{n:D12}");

    private async Task MigrateToAsync(string target)
    {
        await using var context = new NocturneDbContext(TestContexts.MigrationsOptions(_migrator));
        await context.GetService<IMigrator>().MigrateAsync(target);
    }
}

[Trait("Category", "Integration")]
public class AddStateSpanSysUpdatedAtTests(AddStateSpanSysUpdatedAtFixture fixture)
    : IClassFixture<AddStateSpanSysUpdatedAtFixture>
{
    [Fact]
    public void Up_starts_each_history_stamp_at_the_edit_and_creation_time_of_a_live_and_a_deleted_span()
    {
        foreach (var id in new[] { AddStateSpanSysUpdatedAtFixture.InA, AddStateSpanSysUpdatedAtFixture.DeletedInA })
        {
            var stamps = fixture.AfterUp[id];
            stamps.SysUpdated.Should().Be(AddStateSpanSysUpdatedAtFixture.Updated, id.ToString());
            stamps.SysCreated.Should().Be(AddStateSpanSysUpdatedAtFixture.Created, id.ToString());
            stamps.Updated.Should().Be(AddStateSpanSysUpdatedAtFixture.Updated, "the edit time is not touched");
        }
    }

    [Fact]
    public void Up_backfills_the_spans_of_every_tenant() =>
        fixture.AfterUp[AddStateSpanSysUpdatedAtFixture.InB].SysUpdated.Should().Be(AddStateSpanSysUpdatedAtFixture.Updated);

    [Fact]
    public void Up_backfills_every_page_of_a_tenant() =>
        fixture.BulkBackfilled.Should().Be(AddStateSpanSysUpdatedAtFixture.BulkRows);

    [Fact]
    public void Up_swaps_the_history_index_onto_the_new_stamp() =>
        fixture.Indexes.Should().Contain("ix_state_spans_tenant_category_sys_updated_at")
            .And.NotContain("ix_state_spans_tenant_category_updated_at");

    [Fact]
    public void Running_the_backfill_again_changes_nothing() =>
        fixture.AfterSecondRun.Should().BeEquivalentTo(fixture.AfterUp);

    [Fact]
    public void A_boot_killed_before_the_history_row_runs_the_whole_migration_again_to_the_same_state()
    {
        fixture.AfterRestart.Should().BeEquivalentTo(fixture.AfterUp);
        fixture.IndexesAfterRestart.Should().Equal(fixture.Indexes);
    }

    [Fact]
    public void Down_restores_the_index_on_the_edit_time() =>
        fixture.IndexesAfterDown.Should().Contain("ix_state_spans_tenant_category_updated_at")
            .And.NotContain("ix_state_spans_tenant_category_sys_updated_at");
}
