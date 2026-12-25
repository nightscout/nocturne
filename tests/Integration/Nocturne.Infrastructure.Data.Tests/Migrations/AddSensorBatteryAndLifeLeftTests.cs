using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Migrations;

[Trait("Category", "Integration")]
public class AddSensorBatteryAndLifeLeftTests
{
    private const string PriorMigration = "20261224080000_StopMappingDiscrepancyTables";
    private const string Migration = "20261225022353_AddSensorBatteryAndLifeLeft";

    private static readonly string[] Added =
    [
        "ix_sensor_state_reports_tenant_sensor_life_left_minutes",
        "ix_sensor_state_reports_tenant_transmitter_battery_percent",
        "sensor_life_left_minutes",
        "transmitter_battery_percent",
    ];

    [Fact]
    public async Task ABootKilledDuringAnIndexBuildRunsTheWholeMigrationAgain()
    {
        var database = await SharedPostgres.CreateDatabaseAtMigrationAsync(PriorMigration, "sensor_battery");
        var migrator = database.MigratorConnectionString;

        await MigrateToAsync(migrator, Migration);
        (await AddedAsync(migrator)).Should().Equal(Added);

        await NpgsqlTestCommands.ExecuteAsync(migrator, $"""
            DELETE FROM "__EFMigrationsHistory" WHERE "MigrationId" = '{Migration}';
            DROP INDEX {Added[0]};
            """);
        await MigrateToAsync(migrator, Migration);
        (await AddedAsync(migrator)).Should().Equal(Added);

        await MigrateToAsync(migrator, PriorMigration);
        (await AddedAsync(migrator)).Should().BeEmpty();
    }

    private static async Task<List<string>> AddedAsync(string migrator)
    {
        await using var conn = await NpgsqlTestCommands.OpenAsync(migrator);
        return await conn.QueryAsync("""
            SELECT name FROM (
                SELECT indexname::text AS name FROM pg_indexes WHERE tablename = 'sensor_state_reports'
                UNION ALL
                SELECT column_name::text FROM information_schema.columns WHERE table_name = 'sensor_state_reports') AS found
            WHERE name LIKE '%sensor_life_left_minutes' OR name LIKE '%transmitter_battery_percent'
            ORDER BY name COLLATE "C"
            """, r => r.GetString(0));
    }

    private static async Task MigrateToAsync(string migrator, string target)
    {
        await using var context = new NocturneDbContext(TestContexts.MigrationsOptions(migrator));
        await context.GetService<IMigrator>().MigrateAsync(target);
    }
}
