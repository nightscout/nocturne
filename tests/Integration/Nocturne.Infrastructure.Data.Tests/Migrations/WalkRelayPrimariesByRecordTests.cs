using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Migrations;

/// <summary>What <c>WalkRelayPrimariesByRecord</c> makes of the ledger rows of the job it renames, on a real PostgreSQL.</summary>
[Trait("Category", "Integration")]
public class WalkRelayPrimariesByRecordTests
{
    private const string PriorMigration = "20261226052455_LeadEveryRecordIndexWithTheTenant";
    private const string Migration = "20261226091057_WalkRelayPrimariesByRecord";

    [Fact]
    public async Task A_finished_row_stays_finished_and_one_part_way_starts_its_record_type_again()
    {
        var migrator = (await SharedPostgres.CreateDatabaseAtMigrationAsync(PriorMigration, "walk_relay_primaries")).MigratorConnectionString;
        await NpgsqlTestCommands.ExecuteAsync(migrator, """
            INSERT INTO job_ledger (id, job, last_completed_at, next_due_at, lease_holder, lease_until, attempts, cursor) VALUES
              ('00000000-0000-7000-8000-000000000001', 'duplicate-relay-primary-repick-v2', now(), NULL, NULL, NULL, 0, NULL);
            """);
        await NpgsqlTestCommands.ExecuteAsync(migrator, """
            INSERT INTO tenants (id, slug, display_name) VALUES ('00000000-0000-7000-8000-0000000000aa', 'part-way', 'Part way');
            INSERT INTO job_ledger (id, job, tenant_id, next_due_at, lease_holder, lease_until, attempts, cursor) VALUES
              ('00000000-0000-7000-8000-000000000002', 'duplicate-relay-primary-repick-v2', '00000000-0000-7000-8000-0000000000aa',
               now(), 'old', now() + interval '1 minute', 0, '{"id": "00000000-0000-7000-8000-0000000000bb", "page": 3}');
            """);

        await using (var context = new NocturneDbContext(TestContexts.MigrationsOptions(migrator)))
            await context.GetService<IMigrator>().MigrateAsync(Migration);

        await using var conn = await NpgsqlTestCommands.OpenAsync(migrator);
        (await conn.QueryAsync(
            "SELECT job, next_due_at IS NOT NULL, lease_holder IS NOT NULL, cursor::text FROM job_ledger ORDER BY id",
            r => (r.GetString(0), Due: r.GetBoolean(1), Leased: r.GetBoolean(2), Cursor: r.IsDBNull(3) ? null : r.GetString(3))))
            .Should().Equal(
                ("duplicate-relay-primary-repick-v3", false, false, null),
                ("duplicate-relay-primary-repick-v3", true, false, """{"page": 3}"""));
    }
}
