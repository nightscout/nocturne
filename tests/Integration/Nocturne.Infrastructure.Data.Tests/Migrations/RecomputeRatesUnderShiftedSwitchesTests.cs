using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Nocturne.Infrastructure.Data.Migrations;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Migrations;

/// <summary>
/// Runs <c>RecomputeRatesUnderShiftedSwitches</c> on a real PostgreSQL as the migrator, over tenants with a
/// switch shifted either way, one whose job ran before, one whose shifted switch is deleted, one with an unshifted
/// switch and one with none; then runs its SQL again.
/// </summary>
public class RecomputeRatesUnderShiftedSwitchesFixture : IAsyncLifetime
{
    private const string PriorMigration = "20261224080000_StopMappingDiscrepancyTables";
    private const string Migration = "20261225033014_RecomputeRatesUnderShiftedSwitches";

    internal static readonly Guid Later = Guid.CreateVersion7();
    internal static readonly Guid Earlier = Guid.CreateVersion7();
    internal static readonly Guid RanBefore = Guid.CreateVersion7();
    private static readonly Guid Deleted = Guid.CreateVersion7();
    private static readonly Guid Unshifted = Guid.CreateVersion7();
    private static readonly Guid Empty = Guid.CreateVersion7();

    private string _migrator = string.Empty;

    internal List<Guid> DueAfterUp { get; private set; } = [];
    internal List<Guid> DueAfterSecondRun { get; private set; } = [];

    public async Task InitializeAsync()
    {
        _migrator = (await SharedPostgres.CreateDatabaseAtMigrationAsync(PriorMigration, "recompute_shifted_rates"))
            .MigratorConnectionString;
        foreach (var tenant in new[] { Later, Earlier, RanBefore, Deleted, Unshifted, Empty })
            await NpgsqlTestCommands.SeedTenantAsync(_migrator, tenant, $"rs-{tenant:N}", "rs");
        await SwitchAsync(Later, 7_200_000);
        await SwitchAsync(Later, 3_600_000);
        await SwitchAsync(Earlier, -3_600_000);
        await SwitchAsync(RanBefore, 3_600_000);
        await SwitchAsync(Deleted, 7_200_000, deleted: true);
        await SwitchAsync(Unshifted, 0);
        await NpgsqlTestCommands.ExecuteAsync(_migrator, $"""
            INSERT INTO job_ledger (id, job, tenant_id, last_completed_at, attempts)
            VALUES (gen_random_uuid(), '{RecomputeRatesUnderShiftedSwitches.JobName}', '{RanBefore}', now(), 0);
            """);

        await using (var context = new NocturneDbContext(TestContexts.MigrationsOptions(_migrator)))
            await context.GetService<IMigrator>().MigrateAsync(Migration);
        DueAfterUp = await DueAsync();

        await NpgsqlTestCommands.ExecuteAsync(_migrator, RecomputeRatesUnderShiftedSwitches.RequestSql);
        DueAfterSecondRun = await DueAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private Task SwitchAsync(Guid tenant, long timeshiftMs, bool deleted = false) =>
        NpgsqlTestCommands.ExecuteAsTenantAsync(_migrator, tenant, $"""
            INSERT INTO profile_activations
                (id, tenant_id, start_timestamp, phase, origin, base_profile_name, percentage, timeshift_ms,
                 snapshot_is_customized, deleted_at, deleted_by_user)
            VALUES ('{Guid.CreateVersion7()}', '{tenant}', now(), 'Requested', 'Manual', 'Default', 100, {timeshiftMs},
                    false, {(deleted ? "now()" : "NULL")}, {deleted});
            """);

    private async Task<List<Guid>> DueAsync()
    {
        await using var conn = new NpgsqlConnection(_migrator);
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

[Trait("Category", "Integration")]
public class RecomputeRatesUnderShiftedSwitchesTests(RecomputeRatesUnderShiftedSwitchesFixture fixture)
    : IClassFixture<RecomputeRatesUnderShiftedSwitchesFixture>
{
    private static readonly Guid[] Shifted =
    [
        RecomputeRatesUnderShiftedSwitchesFixture.Later,
        RecomputeRatesUnderShiftedSwitchesFixture.Earlier,
        RecomputeRatesUnderShiftedSwitchesFixture.RanBefore,
    ];

    [Fact]
    public void Up_requests_the_job_once_for_each_tenant_with_a_live_shifted_switch() =>
        fixture.DueAfterUp.Should().BeEquivalentTo(Shifted);

    [Fact]
    public void Running_it_again_leaves_one_due_row_per_tenant() =>
        fixture.DueAfterSecondRun.Should().BeEquivalentTo(Shifted);
}
