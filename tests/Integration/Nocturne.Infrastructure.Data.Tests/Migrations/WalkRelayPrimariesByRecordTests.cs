using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Migrations;

/// <summary>
/// Runs <c>WalkRelayPrimariesByRecord</c> on a real PostgreSQL over a finished ledger row and a leased one part way,
/// then takes it back after an older version enrolled a row of the old name again.
/// </summary>
public class WalkRelayPrimariesByRecordFixture : IAsyncLifetime
{
    private const string PriorMigration = "20261226052455_LeadEveryRecordIndexWithTheTenant";
    private const string Migration = "20261226091057_WalkRelayPrimariesByRecord";

    private string _migrator = string.Empty;

    internal List<(string Job, bool Due, bool Leased, string? Cursor)> AfterUp { get; private set; } = [];
    internal List<(string Job, bool Due, bool Leased, string? Cursor)> AfterDown { get; private set; } = [];

    public async Task InitializeAsync()
    {
        _migrator = (await SharedPostgres.CreateDatabaseAtMigrationAsync(PriorMigration, "walk_relay_primaries")).MigratorConnectionString;
        var (finished, partWay) = (Guid.Parse("a7717000-0000-7000-8000-000000000001"), Guid.Parse("a7717000-0000-7000-8000-000000000002"));
        await NpgsqlTestCommands.SeedTenantAsync(_migrator, finished, "finished", "finished");
        await NpgsqlTestCommands.SeedTenantAsync(_migrator, partWay, "part-way", "part way");
        await NpgsqlTestCommands.ExecuteAsync(_migrator, $$"""
            INSERT INTO job_ledger (id, job, tenant_id, next_due_at, lease_holder, lease_until, attempts, cursor) VALUES
              (gen_random_uuid(), 'duplicate-relay-primary-repick-v2', '{{finished}}', NULL, NULL, NULL, 0, NULL),
              (gen_random_uuid(), 'duplicate-relay-primary-repick-v2', '{{partWay}}', now(), 'old', now() + interval '1 minute', 0,
               '{"id": "00000000-0000-7000-8000-0000000000bb", "page": 3}');
            """);

        await MigrateAsync(Migration);
        AfterUp = await ReadAsync();

        await NpgsqlTestCommands.ExecuteAsync(_migrator, $"""
            INSERT INTO job_ledger (id, job, tenant_id, next_due_at, attempts)
            VALUES (gen_random_uuid(), 'duplicate-relay-primary-repick-v2', '{finished}', now(), 0);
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

    private async Task<List<(string, bool, bool, string?)>> ReadAsync()
    {
        await using var conn = await NpgsqlTestCommands.OpenAsync(_migrator);
        return await conn.QueryAsync(
            "SELECT job, next_due_at IS NOT NULL, lease_holder IS NOT NULL, cursor::text FROM job_ledger ORDER BY tenant_id",
            r => (r.GetString(0), r.GetBoolean(1), r.GetBoolean(2), r.IsDBNull(3) ? null : r.GetString(3)));
    }
}

[Trait("Category", "Integration")]
public class WalkRelayPrimariesByRecordTests(WalkRelayPrimariesByRecordFixture fixture)
    : IClassFixture<WalkRelayPrimariesByRecordFixture>
{
    [Fact]
    public void A_finished_row_stays_finished_and_one_part_way_starts_its_record_type_again() =>
        fixture.AfterUp.Should().Equal(
            ("duplicate-relay-primary-repick-v3", false, false, null),
            ("duplicate-relay-primary-repick-v3", true, false, """{"page": 3}"""));

    [Fact]
    public void Down_keeps_the_state_of_the_renamed_rows_over_one_enrolled_again() =>
        fixture.AfterDown.Should().Equal(
            ("duplicate-relay-primary-repick-v2", false, false, null),
            ("duplicate-relay-primary-repick-v2", true, false, """{"page": 3}"""));
}
