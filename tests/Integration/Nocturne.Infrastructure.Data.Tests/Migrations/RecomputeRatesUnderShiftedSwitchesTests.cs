using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Nocturne.Infrastructure.Data.Migrations;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Migrations;

/// <summary>
/// Runs <c>RecomputeRatesUnderShiftedSwitches</c> on a real PostgreSQL as the migrator, over tenants with a
/// switch shifted either way, one whose shifted switch is deleted, one with an unshifted switch and one with none.
/// </summary>
[Trait("Category", "Integration")]
public class RecomputeRatesUnderShiftedSwitchesTests
{
    private const string PriorMigration = "20261224080000_StopMappingDiscrepancyTables";
    private const string Migration = "20261225033014_RecomputeRatesUnderShiftedSwitches";

    [Fact]
    public async Task It_requests_the_job_once_for_each_tenant_with_a_live_shifted_switch()
    {
        var migrator = (await SharedPostgres.CreateDatabaseAtMigrationAsync(PriorMigration, "recompute_shifted_rates"))
            .MigratorConnectionString;
        var (later, earlier, finished, deleted, unshifted, none) =
            (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
        foreach (var tenant in new[] { later, earlier, finished, deleted, unshifted, none })
            await NpgsqlTestCommands.SeedTenantAsync(migrator, tenant, $"rs-{tenant:N}", "rs");
        await SwitchAsync(migrator, later, 7_200_000);
        await SwitchAsync(migrator, later, 3_600_000);
        await SwitchAsync(migrator, earlier, -3_600_000);
        await SwitchAsync(migrator, finished, 3_600_000);
        await SwitchAsync(migrator, deleted, 7_200_000, deleted: true);
        await SwitchAsync(migrator, unshifted, 0);
        await NpgsqlTestCommands.ExecuteAsync(migrator, $"""
            INSERT INTO job_ledger (id, job, tenant_id, last_completed_at, attempts)
            VALUES (gen_random_uuid(), '{RecomputeRatesUnderShiftedSwitches.JobName}', '{finished}', now(), 0);
            """);

        await using (var context = new NocturneDbContext(TestContexts.MigrationsOptions(migrator)))
            await context.GetService<IMigrator>().MigrateAsync(Migration);
        (await DueAsync(migrator)).Should().BeEquivalentTo([later, earlier, finished]);

        await NpgsqlTestCommands.ExecuteAsync(migrator, RecomputeRatesUnderShiftedSwitches.RequestSql);
        (await DueAsync(migrator)).Should().BeEquivalentTo([later, earlier, finished]);
    }

    private static Task SwitchAsync(string migrator, Guid tenant, long timeshiftMs, bool deleted = false) =>
        NpgsqlTestCommands.ExecuteAsTenantAsync(migrator, tenant, $"""
            INSERT INTO profile_activations
                (id, tenant_id, start_timestamp, phase, origin, base_profile_name, percentage, timeshift_ms,
                 snapshot_is_customized, deleted_at, deleted_by_user)
            VALUES ('{Guid.CreateVersion7()}', '{tenant}', now(), 'Requested', 'Manual', 'Default', 100, {timeshiftMs},
                    false, {(deleted ? "now()" : "NULL")}, {deleted});
            """);

    private static async Task<List<Guid>> DueAsync(string migrator)
    {
        await using var conn = new NpgsqlConnection(migrator);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            $"SELECT tenant_id FROM job_ledger WHERE job = '{RecomputeRatesUnderShiftedSwitches.JobName}' AND next_due_at <= now()", conn);
        await using var reader = await cmd.ExecuteReaderAsync();
        var tenants = new List<Guid>();
        while (await reader.ReadAsync())
            tenants.Add(reader.GetGuid(0));
        return tenants;
    }
}
