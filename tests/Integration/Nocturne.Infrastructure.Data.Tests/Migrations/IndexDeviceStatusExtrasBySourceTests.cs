using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Nocturne.Core.Constants;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Migrations;

/// <summary>
/// Runs <c>IndexDeviceStatusExtrasBySource</c> on a real PostgreSQL as the migrator over a device name that no index
/// entry holds: it is cut in every tenant, so both indexes are built, and a name that fits is kept.
/// </summary>
public class IndexDeviceStatusExtrasBySourceFixture : IAsyncLifetime
{
    private const string PriorMigration = "20261228171358_AddDeviceStatusExtrasSourceAndWriter";

    internal string TooLong { get; } = Incompressible(8000);

    internal List<List<string?>> DevicesAfterUp { get; } = [];

    internal long ValidIndexes { get; private set; }

    public async Task InitializeAsync()
    {
        var database = await SharedPostgres.CreateDatabaseAtMigrationAsync(PriorMigration, "index_status_extras_source");
        var migrator = database.MigratorConnectionString;
        Guid[] tenants = [Guid.NewGuid(), Guid.NewGuid()];
        foreach (var tenant in tenants)
        {
            await NpgsqlTestCommands.SeedTenantAsync(migrator, tenant, $"extras-{tenant:N}", "extras");
            foreach (var device in new[] { TooLong, "rig" })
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
            DevicesAfterUp.Add(await db.DeviceStatusExtras.Select(e => e.Device).ToListAsync());
        }

        ValidIndexes = await NpgsqlTestCommands.ScalarAsync<long>(migrator, """
            SELECT count(*) FROM pg_index WHERE indisvalid AND indexrelid IN (
                to_regclass('ix_device_status_extras_tenant_device_source'),
                to_regclass('ix_device_status_extras_tenant_source_timestamp'))
            """);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private static string Incompressible(int length)
    {
        var random = new Random(1);
        return string.Concat(Enumerable.Range(0, length).Select(_ => (char)random.Next('!', '~')));
    }
}

[Trait("Category", "Integration")]
public class IndexDeviceStatusExtrasBySourceTests(IndexDeviceStatusExtrasBySourceFixture fixture)
    : IClassFixture<IndexDeviceStatusExtrasBySourceFixture>
{
    [Fact]
    public void A_name_too_long_to_index_is_cut_in_every_tenant()
    {
        fixture.DevicesAfterUp.Should().HaveCount(2).And.AllSatisfy(devices =>
            devices.Should().BeEquivalentTo(fixture.TooLong[..RecordColumnLengths.Provenance], "rig"));
    }

    [Fact]
    public void Both_indexes_are_built() => fixture.ValidIndexes.Should().Be(2);
}
