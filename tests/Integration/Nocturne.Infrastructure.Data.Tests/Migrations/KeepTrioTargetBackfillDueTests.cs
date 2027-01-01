using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Migrations;

/// <summary>
/// Runs <c>KeepTrioTargetBackfillDue</c> on a real PostgreSQL over a finished ledger row, a leased one part way through its
/// walk and one that waits, then takes it back after an older version enrolled a row of the old name and the third row's
/// first walk was done.
/// </summary>
public class KeepTrioTargetBackfillDueFixture : IAsyncLifetime
{
    private const string PriorMigration = "20270101011908_KeepWireHashBackfillDue";
    private const string Migration = "20270101051228_KeepTrioTargetBackfillDue";

    private string _migrator = string.Empty;

    internal List<(string Job, string Due, bool Leased, string? Cursor)> AfterUp { get; private set; } = [];
    internal List<(string Job, string Due, bool Leased, string? Cursor)> AfterDown { get; private set; } = [];

    public async Task InitializeAsync()
    {
        _migrator = (await SharedPostgres.CreateDatabaseAtMigrationAsync(PriorMigration, "keep_trio_target_due")).MigratorConnectionString;
        Guid[] tenants = [.. Enumerable.Range(1, 3).Select(i => Guid.Parse($"a8180000-0000-7000-8000-00000000000{i}"))];
        foreach (var tenant in tenants)
            await NpgsqlTestCommands.SeedTenantAsync(_migrator, tenant, $"t{tenant:N}", "tenant");
        await NpgsqlTestCommands.ExecuteAsync(_migrator, $$"""
            INSERT INTO job_ledger (id, job, tenant_id, next_due_at, last_completed_at, lease_holder, lease_until, attempts, cursor) VALUES
              (gen_random_uuid(), 'trio-target-backfill', '{{tenants[0]}}', NULL, '2026-12-28T10:00:00.123Z', NULL, NULL, 0, NULL),
              (gen_random_uuid(), 'trio-target-backfill', '{{tenants[1]}}', now() - interval '1 hour', now(), 'old', now() + interval '1 minute', 0,
               '{"at": "2026-12-01T00:00:00+00:00", "id": "00000000-0000-7000-8000-0000000000bb"}'),
              (gen_random_uuid(), 'trio-target-backfill', '{{tenants[2]}}', now() + interval '1 hour', NULL, NULL, NULL, 1, NULL);
            """);

        await MigrateAsync(Migration);
        AfterUp = await ReadAsync();

        await NpgsqlTestCommands.ExecuteAsync(_migrator, $$"""
            INSERT INTO job_ledger (id, job, tenant_id, next_due_at, attempts)
            VALUES (gen_random_uuid(), 'trio-target-backfill', '{{tenants[0]}}', now(), 0);
            UPDATE job_ledger SET cursor = '{"page": -1}' WHERE job = 'trio-target-backfill-v2' AND tenant_id = '{{tenants[2]}}';
            """);
        await MigrateAsync(PriorMigration);
        AfterDown = await ReadAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private async Task MigrateAsync(string migration)
    {
        await using var context = new NocturneDbContext(TestContexts.MigrationsOptions(_migrator));
        await context.GetService<IMigrator>().MigrateAsync(migration);
    }

    private async Task<List<(string, string, bool, string?)>> ReadAsync()
    {
        await using var conn = await NpgsqlTestCommands.OpenAsync(_migrator);
        return await conn.QueryAsync(
            """
            SELECT job, CASE WHEN next_due_at IS NULL THEN 'never' WHEN next_due_at <= now() THEN 'now' ELSE 'later' END,
                   lease_holder IS NOT NULL,
                   CASE WHEN cursor ? 'id' THEN 'walks' ELSE (cursor->>'page') || ' since ' || to_char((cursor->>'at')::timestamptz AT TIME ZONE 'UTC', 'YYYY-MM-DD HH24:MI:SS.MS') END
            FROM job_ledger ORDER BY tenant_id
            """,
            r => (r.GetString(0), r.GetString(1), r.GetBoolean(2), r.IsDBNull(3) ? null : r.GetString(3)));
    }
}

[Trait("Category", "Integration")]
public class KeepTrioTargetBackfillDueTests(KeepTrioTargetBackfillDueFixture fixture) : IClassFixture<KeepTrioTargetBackfillDueFixture>
{
    [Fact]
    public void A_finished_row_comes_due_to_read_what_changed_since_it_finished_and_the_others_go_on() =>
        fixture.AfterUp.Should().Equal(
            ("trio-target-backfill-v2", "now", false, "-1 since 2026-12-28 10:00:00.123"),
            ("trio-target-backfill-v2", "now", false, "walks"),
            ("trio-target-backfill-v2", "later", false, null));

    [Fact]
    public void Down_finishes_the_rows_whose_walk_is_done() =>
        fixture.AfterDown.Should().Equal(
            ("trio-target-backfill", "never", false, null),
            ("trio-target-backfill", "now", false, "walks"),
            ("trio-target-backfill", "never", false, null));
}
