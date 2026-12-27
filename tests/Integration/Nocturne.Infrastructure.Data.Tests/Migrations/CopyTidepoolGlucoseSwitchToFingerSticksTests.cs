using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Migrations;

[Trait("Category", "Integration")]
public class CopyTidepoolGlucoseSwitchToFingerSticksTests
{
    private static readonly Guid[] Tenants = [.. Enumerable.Range(0, 5).Select(_ => Guid.CreateVersion7())];

    [Fact]
    public async Task OnlyATidepoolConnectorWithGlucoseOff_StartsWithFingerSticksOff()
    {
        var database = await SharedPostgres.CreateDatabaseAtMigrationAsync(
            "20261226193751_RetireStoredDoseMergeJobV1", "finger_stick_switch");
        var migrator = database.MigratorConnectionString;
        foreach (var tenant in Tenants)
            await NpgsqlTestCommands.SeedTenantAsync(migrator, tenant, $"sticks-{tenant:N}", "sticks");
        await InsertAsync(migrator, Tenants[0], "tidepool", """{"enabled":true,"syncGlucose":false,"syncBoluses":true,"server":"US"}""");
        await InsertAsync(migrator, Tenants[1], "tidepool", """{"enabled":true,"syncGlucose":true}""");
        await InsertAsync(migrator, Tenants[2], "tidepool", """{"SyncGlucose":false,"SyncManualBG":true}""");
        await InsertAsync(migrator, Tenants[3], "tidepool", "[]");
        await InsertAsync(migrator, Tenants[4], "tidepool", "{}");
        await InsertAsync(migrator, Tenants[0], "glooko", """{"syncGlucose":false}""");

        await using (var context = new NocturneDbContext(TestContexts.MigrationsOptions(migrator)))
            await context.GetService<IMigrator>().MigrateAsync("20261227015146_CopyTidepoolGlucoseSwitchToFingerSticks");

        await ShouldHoldAsync(migrator, Tenants[0], "tidepool", """{"enabled":true,"syncGlucose":false,"syncBoluses":true,"server":"US","syncManualBG":false}""");
        await ShouldHoldAsync(migrator, Tenants[1], "tidepool", """{"enabled":true,"syncGlucose":true}""");
        await ShouldHoldAsync(migrator, Tenants[2], "tidepool", """{"SyncGlucose":false,"syncManualBG":false}""");
        await ShouldHoldAsync(migrator, Tenants[3], "tidepool", "[]");
        await ShouldHoldAsync(migrator, Tenants[4], "tidepool", "{}");
        await ShouldHoldAsync(migrator, Tenants[0], "glooko", """{"syncGlucose":false}""");
    }

    private static Task InsertAsync(string migrator, Guid tenant, string connector, string configuration) =>
        NpgsqlTestCommands.ExecuteAsTenantAsync(migrator, tenant, $"""
            INSERT INTO connector_configurations (id, tenant_id, connector_name, configuration, secrets, schema_version, last_modified)
            VALUES ('{Guid.CreateVersion7()}', '{tenant}', '{connector}', '{configuration}'::jsonb, '{"{}"}'::jsonb, 1, now());
            """);

    private static async Task ShouldHoldAsync(string migrator, Guid tenant, string connector, string configuration)
    {
        await using var conn = new NpgsqlConnection(migrator);
        await conn.OpenAsync();
        await conn.PinTenantAsync(tenant);
        await using var cmd = new NpgsqlCommand(
            "SELECT configuration = @expected::jsonb FROM connector_configurations WHERE connector_name = @connector", conn);
        cmd.Parameters.AddWithValue("expected", configuration);
        cmd.Parameters.AddWithValue("connector", connector);
        (await cmd.ExecuteScalarAsync()).Should().Be(true, $"{connector} of tenant {Array.IndexOf(Tenants, tenant)}");
    }
}
