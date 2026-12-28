using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Nocturne.Core.Constants;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Migrations;

/// <summary>
/// Runs <c>IndexDeviceStatusExtrasBySource</c> on a real PostgreSQL as the migrator over a device name that no index
/// entry holds: it is cut in every tenant, so both indexes are built, and a name that fits is kept.
/// </summary>
[Trait("Category", "Integration")]
public class IndexDeviceStatusExtrasBySourceTests
{
    private const string PriorMigration = "20261228171358_AddDeviceStatusExtrasSourceAndWriter";

    [Fact]
    public async Task A_name_too_long_to_index_is_cut_in_every_tenant_and_the_indexes_are_built()
    {
        var database = await SharedPostgres.CreateDatabaseAtMigrationAsync(PriorMigration, "index_status_extras_source");
        var migrator = database.MigratorConnectionString;
        var random = new Random(7913);
        var tooLong = string.Concat(Enumerable.Range(0, 8000).Select(_ => (char)random.Next('!', '~')));
        Guid[] tenants = [Guid.NewGuid(), Guid.NewGuid()];
        foreach (var tenant in tenants)
        {
            await NpgsqlTestCommands.SeedTenantAsync(migrator, tenant, $"extras-{tenant:N}", "extras");
            foreach (var device in new[] { tooLong, "rig" })
            {
                await NpgsqlTestCommands.ExecuteAsTenantAsync(migrator, tenant, """
                    INSERT INTO device_status_extras (id, tenant_id, correlation_id, "timestamp", device)
                    VALUES (gen_random_uuid(), @tenant, gen_random_uuid(), now(), @device);
                    """, ("tenant", tenant), ("device", device));
            }
        }

        await using (var context = new NocturneDbContext(TestContexts.MigrationsOptions(migrator)))
            await context.GetService<IMigrator>().MigrateAsync();

        foreach (var tenant in tenants)
        {
            await using var db = TestContexts.Context(database.AppConnectionString, tenant);
            (await db.DeviceStatusExtras.Select(e => e.Device).ToListAsync())
                .Should().BeEquivalentTo(tooLong[..RecordColumnLengths.Provenance], "rig");
        }

        (await NpgsqlTestCommands.ScalarAsync<long>(migrator, """
            SELECT count(*) FROM pg_index WHERE indisvalid AND indexrelid IN (
                to_regclass('ix_device_status_extras_tenant_device_source'),
                to_regclass('ix_device_status_extras_tenant_source_timestamp'))
            """)).Should().Be(2);
    }
}
