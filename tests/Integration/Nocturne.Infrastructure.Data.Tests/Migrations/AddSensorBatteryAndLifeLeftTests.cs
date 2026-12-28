using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Migrations;

public class AddSensorBatteryAndLifeLeftFixture : IAsyncLifetime
{
    private const string PriorMigration = "20261224080000_StopMappingDiscrepancyTables";
    private const string Migration = "20261225022353_AddSensorBatteryAndLifeLeft";

    internal static readonly string[] Added =
    [
        "ix_sensor_state_reports_tenant_sensor_life_left_minutes",
        "ix_sensor_state_reports_tenant_transmitter_battery_percent",
        "sensor_life_left_minutes",
        "transmitter_battery_percent",
    ];

    internal List<string> AfterUp { get; private set; } = [];
    internal List<string> AfterRestart { get; private set; } = [];
    internal List<string> AfterDown { get; private set; } = [];

    public async Task InitializeAsync()
    {
        var database = await SharedPostgres.CreateDatabaseAtMigrationAsync(PriorMigration, "sensor_battery");
        var migrator = database.MigratorConnectionString;

        await MigrateToAsync(migrator, Migration);
        AfterUp = await AddedAsync(migrator);

        await NpgsqlTestCommands.ExecuteAsync(migrator, $"""
            DELETE FROM "__EFMigrationsHistory" WHERE "MigrationId" = '{Migration}';
            DROP INDEX {Added[0]};
            """);
        await MigrateToAsync(migrator, Migration);
        AfterRestart = await AddedAsync(migrator);

        await MigrateToAsync(migrator, PriorMigration);
        AfterDown = await AddedAsync(migrator);
    }

    public Task DisposeAsync() => Task.CompletedTask;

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

[Trait("Category", "Integration")]
public class AddSensorBatteryAndLifeLeftTests(AddSensorBatteryAndLifeLeftFixture fixture)
    : IClassFixture<AddSensorBatteryAndLifeLeftFixture>
{
    [Fact]
    public void Up_AddsBothColumnsWithTheirIndexes() =>
        fixture.AfterUp.Should().Equal(AddSensorBatteryAndLifeLeftFixture.Added);

    [Fact]
    public void ABootKilledDuringAnIndexBuildRunsTheWholeMigrationAgain() =>
        fixture.AfterRestart.Should().Equal(AddSensorBatteryAndLifeLeftFixture.Added);

    [Fact]
    public void Down_RemovesThem() => fixture.AfterDown.Should().BeEmpty();
}
