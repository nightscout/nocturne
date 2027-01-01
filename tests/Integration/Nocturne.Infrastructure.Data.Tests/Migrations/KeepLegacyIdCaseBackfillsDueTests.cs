using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Migrations;

/// <summary>
/// Runs <c>KeepLegacyIdCaseBackfillsDue</c> on a real PostgreSQL, for each of its jobs over a finished ledger row
/// enrolled days before, and a leased one part way through its walk, then takes it back after an older version enrolled a row of the old name.
/// </summary>
public class KeepLegacyIdCaseBackfillsDueFixture : IAsyncLifetime
{
    private const string PriorMigration = "20270101051228_KeepTrioTargetBackfillDue";
    private const string Migration = "20270101082659_KeepLegacyIdCaseBackfillsDue";

    internal static readonly string[] Jobs = ["legacy-id-case-backfill", "legacy-id-case-profile-backfill"];

    private string _migrator = string.Empty;

    internal List<(string Job, string Due, bool Leased, string? Cursor)> AfterUp { get; private set; } = [];
    internal List<(string Job, string Due, bool Leased, string? Cursor)> AfterDown { get; private set; } = [];

    public async Task InitializeAsync()
    {
        _migrator = (await SharedPostgres.CreateDatabaseAtMigrationAsync(PriorMigration, "keep_legacy_id_case_due")).MigratorConnectionString;
        Guid[] tenants = [.. Enumerable.Range(1, 2).Select(i => Guid.Parse($"a8190000-0000-7000-8000-00000000000{i}"))];
        foreach (var tenant in tenants)
            await NpgsqlTestCommands.SeedTenantAsync(_migrator, tenant, $"t{tenant:N}", "tenant");
        foreach (var job in Jobs)
        {
            await NpgsqlTestCommands.ExecuteAsync(_migrator, $$"""
                INSERT INTO job_ledger (id, job, tenant_id, next_due_at, last_completed_at, lease_holder, lease_until, attempts, cursor) VALUES
                  ('{{Enrolled()}}', '{{job}}', '{{tenants[0]}}', NULL, '2026-12-28T10:00:00.123Z', NULL, NULL, 0, NULL),
                  (gen_random_uuid(), '{{job}}', '{{tenants[1]}}', now() - interval '1 hour', now(), 'old', now() + interval '1 minute', 0,
                   '{"at": "2026-12-01T00:00:00+00:00", "id": "00000000-0000-7000-8000-0000000000bb", "page": 3}');
                """);
        }

        await MigrateAsync(Migration);
        AfterUp = await ReadAsync();

        foreach (var job in Jobs)
        {
            await NpgsqlTestCommands.ExecuteAsync(_migrator, $"""
                INSERT INTO job_ledger (id, job, tenant_id, next_due_at, attempts)
                VALUES (gen_random_uuid(), '{job}', '{tenants[0]}', now(), 0);
                """);
        }

        await MigrateAsync(PriorMigration);
        AfterDown = await ReadAsync();
    }

    private static Guid Enrolled() =>
        Guid.CreateVersion7(new DateTimeOffset(2026, 12, 20, 8, 0, 0, 456, TimeSpan.Zero));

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
                   (cursor->>'page') || CASE WHEN cursor ? 'id' THEN ' walks' ELSE ' since ' || to_char((cursor->>'at')::timestamptz AT TIME ZONE 'UTC', 'YYYY-MM-DD HH24:MI:SS.MS') END
            FROM job_ledger ORDER BY job COLLATE "C", tenant_id
            """,
            r => (r.GetString(0), r.GetString(1), r.GetBoolean(2), r.IsDBNull(3) ? null : r.GetString(3)));
    }
}

[Trait("Category", "Integration")]
public class KeepLegacyIdCaseBackfillsDueTests(KeepLegacyIdCaseBackfillsDueFixture fixture)
    : IClassFixture<KeepLegacyIdCaseBackfillsDueFixture>
{
    [Fact]
    public void A_finished_row_comes_due_to_read_what_changed_since_it_was_enrolled_and_one_in_its_walk_goes_on() =>
        fixture.AfterUp.Should().Equal(KeepLegacyIdCaseBackfillsDueFixture.Jobs.SelectMany(job => new (string, string, bool, string?)[]
        {
            (job + "-v2", "now", false, "-1 since 2026-12-20 08:00:00.456"),
            (job + "-v2", "now", false, "3 walks"),
        }));

    [Fact]
    public void Down_finishes_the_rows_whose_walk_is_done() =>
        fixture.AfterDown.Should().Equal(KeepLegacyIdCaseBackfillsDueFixture.Jobs.SelectMany(job => new (string, string, bool, string?)[]
        {
            (job, "never", false, null),
            (job, "now", false, "3 walks"),
        }));
}
