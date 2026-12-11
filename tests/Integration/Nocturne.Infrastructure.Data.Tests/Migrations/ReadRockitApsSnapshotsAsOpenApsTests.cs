using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Migrations;

/// <summary>
/// Runs <c>ReadRockitApsSnapshotsAsOpenAps</c> over two tenants holding snapshots and patient devices named
/// <c>Rockit</c> beside ones named otherwise, then down and up again, on a real PostgreSQL as the migrator,
/// which row level security binds.
/// </summary>
public class ReadRockitApsSnapshotsAsOpenApsFixture : IAsyncLifetime
{
    /// <summary>The migration immediately before the one under test.</summary>
    private const string PriorMigration = "20261203004118_MoveNocturneSettingsOutOfV3Settings";

    private string _migratorConnectionString = string.Empty;

    internal static readonly DateTime Older = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);

    internal static readonly Guid TenantA = Guid.Parse("a1111111-1111-7111-8111-111111111111");
    internal static readonly Guid TenantB = Guid.Parse("b2222222-2222-7222-8222-222222222222");

    internal static readonly Guid RockitSnapshotInA = Guid.Parse("c0000000-0000-7000-8000-000000000001");
    internal static readonly Guid TrioSnapshotInA = Guid.Parse("c0000000-0000-7000-8000-000000000002");
    internal static readonly Guid RockitSnapshotInB = Guid.Parse("c0000000-0000-7000-8000-000000000003");
    internal static readonly Guid RockitDeviceInA = Guid.Parse("d0000000-0000-7000-8000-000000000001");
    internal static readonly Guid LoopDeviceInB = Guid.Parse("d0000000-0000-7000-8000-000000000002");
    internal static readonly Guid RockitDeviceInB = Guid.Parse("d0000000-0000-7000-8000-000000000003");

    internal Dictionary<Guid, Row> Seeded { get; } = [];
    internal Dictionary<Guid, Row> AfterUp { get; } = [];
    internal Dictionary<Guid, Row> AfterSecondUp { get; } = [];

    internal sealed record Row(string? Algorithm, string? DataSource, DateTime SysUpdatedAt);

    public async Task InitializeAsync()
    {
        var database = await SharedPostgres.CreateDatabaseAtMigrationAsync(
            PriorMigration, "read_rockit_aps_snapshots_as_openaps");
        _migratorConnectionString = database.MigratorConnectionString;

        await SeedAsync();
        await ReadAsync(Seeded);
        await MigrateToAsync(targetMigration: null);
        await ReadAsync(AfterUp);
        await MigrateToAsync(PriorMigration);
        await MigrateToAsync(targetMigration: null);
        await ReadAsync(AfterSecondUp);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private async Task MigrateToAsync(string? targetMigration)
    {
        var options = TestContexts.MigrationsOptions(_migratorConnectionString);

        await using var context = new NocturneDbContext(options);
        await context.GetService<IMigrator>().MigrateAsync(targetMigration);
    }

    private async Task ReadAsync(Dictionary<Guid, Row> rows)
    {
        await using var conn = new NpgsqlConnection(_migratorConnectionString);
        await conn.OpenAsync();
        foreach (var tenant in new[] { TenantA, TenantB })
        {
            await conn.PinTenantAsync(tenant);

            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT id, aps_system, data_source, sys_updated_at FROM aps_snapshots
                UNION ALL
                SELECT id, aid_algorithm, NULL, sys_updated_at FROM patient_devices;
                """;
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                rows[reader.GetGuid(0)] = new Row(
                    reader.IsDBNull(1) ? null : reader.GetString(1),
                    reader.IsDBNull(2) ? null : reader.GetString(2),
                    reader.GetDateTime(3));
        }
    }

    private async Task SeedAsync()
    {
        await using var conn = new NpgsqlConnection(_migratorConnectionString);
        await conn.OpenAsync();
        await conn.SeedTenantAsync(TenantA, "tenant-a", "Tenant A");
        await conn.SeedTenantAsync(TenantB, "tenant-b", "Tenant B");
        await conn.PinTenantAsync(TenantA);
        await conn.ExecuteAsync($$"""
            INSERT INTO aps_snapshots (id, tenant_id, timestamp, aps_system, enacted, data_source, sys_updated_at)
            VALUES
              ('{{RockitSnapshotInA}}', '{{TenantA}}', '2026-12-01T00:00:00Z', 'Rockit', true, 'rockit', '{{Older:O}}'),
              ('{{TrioSnapshotInA}}', '{{TenantA}}', '2026-12-01T00:05:00Z', 'Trio', true, 'trio', '{{Older:O}}');
            INSERT INTO patient_devices
              (id, tenant_id, device_category, manufacturer, model, aid_algorithm, is_current, sys_created_at, sys_updated_at)
            VALUES
              ('{{RockitDeviceInA}}', '{{TenantA}}', 'InsulinPump', 'Medtrum', 'Nano', 'Rockit', true, '{{Older:O}}', '{{Older:O}}');
            """);
        await conn.PinTenantAsync(TenantB);
        await conn.ExecuteAsync($$"""
            INSERT INTO aps_snapshots (id, tenant_id, timestamp, aps_system, enacted, data_source, sys_updated_at)
            VALUES
              ('{{RockitSnapshotInB}}', '{{TenantB}}', '2026-12-01T00:00:00Z', 'Rockit', true, 'rockit', '{{Older:O}}');
            INSERT INTO patient_devices
              (id, tenant_id, device_category, manufacturer, model, aid_algorithm, is_current, sys_created_at, sys_updated_at)
            VALUES
              ('{{LoopDeviceInB}}', '{{TenantB}}', 'InsulinPump', 'Insulet', 'Omnipod DASH', 'Loop', true, '{{Older:O}}', '{{Older:O}}'),
              ('{{RockitDeviceInB}}', '{{TenantB}}', 'InsulinPump', 'Insulet', 'Omnipod DASH', 'Rockit', false, '{{Older:O}}', '{{Older:O}}');
            """);
    }
}

/// <inheritdoc cref="ReadRockitApsSnapshotsAsOpenApsFixture"/>
[Trait("Category", "Integration")]
public class ReadRockitApsSnapshotsAsOpenApsTests(ReadRockitApsSnapshotsAsOpenApsFixture fixture)
    : IClassFixture<ReadRockitApsSnapshotsAsOpenApsFixture>
{
    [Theory]
    [MemberData(nameof(Rockit))]
    public void A_row_named_Rockit_is_named_OpenAps_and_keeps_its_data_source(Guid id)
    {
        var after = fixture.AfterUp[id];

        after.Algorithm.Should().Be("OpenAps");
        after.DataSource.Should().Be(fixture.Seeded[id].DataSource);
        after.SysUpdatedAt.Should().BeAfter(fixture.Seeded[id].SysUpdatedAt);
    }

    public static TheoryData<Guid> Rockit() => new()
    {
        ReadRockitApsSnapshotsAsOpenApsFixture.RockitSnapshotInA,
        ReadRockitApsSnapshotsAsOpenApsFixture.RockitSnapshotInB,
        ReadRockitApsSnapshotsAsOpenApsFixture.RockitDeviceInA,
        ReadRockitApsSnapshotsAsOpenApsFixture.RockitDeviceInB,
    };

    [Theory]
    [MemberData(nameof(Others))]
    public void A_row_with_another_algorithm_is_kept(Guid id)
    {
        fixture.AfterUp[id].Should().Be(fixture.Seeded[id]);
    }

    public static TheoryData<Guid> Others() => new()
    {
        ReadRockitApsSnapshotsAsOpenApsFixture.TrioSnapshotInA,
        ReadRockitApsSnapshotsAsOpenApsFixture.LoopDeviceInB,
    };

    [Fact]
    public void Running_it_again_changes_nothing()
    {
        fixture.AfterSecondUp.Should().BeEquivalentTo(fixture.AfterUp);
    }
}
