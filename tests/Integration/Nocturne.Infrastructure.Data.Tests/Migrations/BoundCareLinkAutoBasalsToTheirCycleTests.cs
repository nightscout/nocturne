using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Migrations;

/// <summary>
/// Runs <c>BoundCareLinkAutoBasalsToTheirCycle</c> over two tenants holding CareLink auto-basals
/// stretched across a gap, a stretched one a user deleted, ones of a normal length and another
/// source's long temp basal, then down and up again, on a real PostgreSQL as the migrator, which row level security binds.
/// </summary>
public class BoundCareLinkAutoBasalsToTheirCycleFixture : IAsyncLifetime
{
    /// <summary>The migration immediately before the one under test.</summary>
    private const string PriorMigration = "20261130105021_AddPeopleViewColumns";

    private string _migratorConnectionString = string.Empty;

    internal const string CareLink = "carelink-connector";
    internal const string Glooko = "glooko-connector";

    /// <summary>The last delivery before four and a half hours of manual mode on a captured 780G.</summary>
    internal static readonly DateTime StretchedStart = new(2026, 11, 30, 17, 53, 35, DateTimeKind.Utc);

    internal static readonly DateTime Older = new(2026, 11, 30, 0, 0, 0, DateTimeKind.Utc);

    internal static readonly Guid TenantA = Guid.Parse("a1111111-1111-7111-8111-111111111111");
    internal static readonly Guid TenantB = Guid.Parse("b2222222-2222-7222-8222-222222222222");

    internal static readonly Guid StretchedInA = Guid.Parse("c0000000-0000-7000-8000-000000000001");
    internal static readonly Guid FiveMinutesInA = Guid.Parse("c0000000-0000-7000-8000-000000000002");
    internal static readonly Guid SixMinutesInA = Guid.Parse("c0000000-0000-7000-8000-000000000003");
    internal static readonly Guid UserDeletedStretchedInA = Guid.Parse("c0000000-0000-7000-8000-000000000004");
    internal static readonly Guid GlookoLongInA = Guid.Parse("c0000000-0000-7000-8000-000000000005");
    internal static readonly Guid StretchedInB = Guid.Parse("c0000000-0000-7000-8000-000000000006");
    internal static readonly Guid NoRateInB = Guid.Parse("c0000000-0000-7000-8000-000000000007");
    internal static readonly Guid JustOverInB = Guid.Parse("c0000000-0000-7000-8000-000000000008");

    internal Dictionary<Guid, Row> Seeded { get; } = [];
    internal Dictionary<Guid, Row> AfterUp { get; } = [];
    internal Dictionary<Guid, Row> AfterSecondUp { get; } = [];

    internal sealed record Row(DateTime Start, DateTime? End, double? Rate, DateTime SysUpdatedAt, DateTime? DeletedAt);

    public async Task InitializeAsync()
    {
        var database = await SharedPostgres.CreateDatabaseAtMigrationAsync(
            PriorMigration, "bound_carelink_auto_basals");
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
            cmd.CommandText = "SELECT id, start_timestamp, end_timestamp, rate, sys_updated_at, deleted_at FROM temp_basals;";
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                rows[reader.GetGuid(0)] = new Row(
                    reader.GetDateTime(1),
                    reader.IsDBNull(2) ? null : reader.GetDateTime(2),
                    reader.IsDBNull(3) ? null : reader.GetDouble(3),
                    reader.GetDateTime(4),
                    reader.IsDBNull(5) ? null : reader.GetDateTime(5));
        }
    }

    private static string Key(DateTime start) =>
        $"carelink_autobasal_{new DateTimeOffset(start).ToUnixTimeMilliseconds()}";

    private async Task SeedAsync()
    {
        var fiveStart = StretchedStart.AddMinutes(-5);
        var sixStart = StretchedStart.AddMinutes(-11);
        var deletedStart = StretchedStart.AddDays(-1);
        var noRateStart = StretchedStart.AddDays(-2);
        var justOverStart = StretchedStart.AddDays(-3);

        await using var conn = new NpgsqlConnection(_migratorConnectionString);
        await conn.OpenAsync();
        await conn.SeedTenantAsync(TenantA, "tenant-a", "Tenant A");
        await conn.SeedTenantAsync(TenantB, "tenant-b", "Tenant B");
        await conn.PinTenantAsync(TenantA);
        await conn.ExecuteAsync($$"""
            INSERT INTO temp_basals
              (id, tenant_id, data_source, start_timestamp, end_timestamp, rate, origin, legacy_id, sync_identifier,
               sys_updated_at, deleted_at, deleted_by_user, is_duplicate)
            VALUES
              ('{{StretchedInA}}', '{{TenantA}}', '{{CareLink}}', '{{StretchedStart:O}}', '{{StretchedStart.AddMinutes(275):O}}',
               0.021818182, 'Algorithm', '{{Key(StretchedStart)}}', '{{Key(StretchedStart)}}', '{{Older:O}}', NULL, false, false),
              ('{{FiveMinutesInA}}', '{{TenantA}}', '{{CareLink}}', '{{fiveStart:O}}', '{{StretchedStart:O}}',
               2.142857, 'Algorithm', '{{Key(fiveStart)}}', '{{Key(fiveStart)}}', '{{Older:O}}', NULL, false, false),
              ('{{SixMinutesInA}}', '{{TenantA}}', '{{CareLink}}', '{{sixStart:O}}', '{{sixStart.AddMinutes(6):O}}',
               1.5, 'Algorithm', '{{Key(sixStart)}}', '{{Key(sixStart)}}', '{{Older:O}}', NULL, false, false),
              ('{{UserDeletedStretchedInA}}', '{{TenantA}}', '{{CareLink}}', '{{deletedStart:O}}', '{{deletedStart.AddMinutes(60):O}}',
               0.1, 'Algorithm', '{{Key(deletedStart)}}', '{{Key(deletedStart)}}', '{{Older:O}}', '{{Older:O}}', true, false),
              ('{{GlookoLongInA}}', '{{TenantA}}', '{{Glooko}}', '{{StretchedStart:O}}', '{{StretchedStart.AddMinutes(180):O}}',
               5.0, 'Manual', 'glooko_tempbasal_1', NULL, '{{Older:O}}', NULL, false, false);
            """);
        await conn.PinTenantAsync(TenantB);
        await conn.ExecuteAsync($$"""
            INSERT INTO temp_basals
              (id, tenant_id, data_source, start_timestamp, end_timestamp, rate, origin, legacy_id, sync_identifier,
               sys_updated_at, deleted_at, deleted_by_user, is_duplicate)
            VALUES
              ('{{StretchedInB}}', '{{TenantB}}', '{{CareLink}}', '{{StretchedStart:O}}', '{{StretchedStart.AddMinutes(60):O}}',
               0.3, 'Algorithm', '{{Key(StretchedStart)}}', '{{Key(StretchedStart)}}', '{{Older:O}}', NULL, false, false),
              ('{{NoRateInB}}', '{{TenantB}}', '{{CareLink}}', '{{noRateStart:O}}', '{{noRateStart.AddMinutes(60):O}}',
               NULL, 'Algorithm', '{{Key(noRateStart)}}', '{{Key(noRateStart)}}', '{{Older:O}}', NULL, false, false),
              ('{{JustOverInB}}', '{{TenantB}}', '{{CareLink}}', '{{justOverStart:O}}', '{{justOverStart.AddSeconds(361):O}}',
               1.0, 'Algorithm', '{{Key(justOverStart)}}', '{{Key(justOverStart)}}', '{{Older:O}}', NULL, false, false);
            """);
    }
}

/// <inheritdoc cref="BoundCareLinkAutoBasalsToTheirCycleFixture"/>
[Trait("Category", "Integration")]
public class BoundCareLinkAutoBasalsToTheirCycleTests(BoundCareLinkAutoBasalsToTheirCycleFixture fixture)
    : IClassFixture<BoundCareLinkAutoBasalsToTheirCycleFixture>
{
    [Theory]
    [MemberData(nameof(Stretched))]
    public void A_stretched_carelink_auto_basal_gets_its_own_cycle_at_the_rate_its_dose_had_over_it(Guid id, double rate)
    {
        var after = fixture.AfterUp[id];

        after.End.Should().Be(after.Start.AddMinutes(5));
        after.Rate!.Value.Should().BeApproximately(rate, 1e-6);
        after.SysUpdatedAt.Should().BeAfter(fixture.Seeded[id].SysUpdatedAt);
        after.DeletedAt.Should().Be(fixture.Seeded[id].DeletedAt);
    }

    public static TheoryData<Guid, double> Stretched() => new()
    {
        { BoundCareLinkAutoBasalsToTheirCycleFixture.StretchedInA, 1.2 },
        { BoundCareLinkAutoBasalsToTheirCycleFixture.StretchedInB, 3.6 },
        { BoundCareLinkAutoBasalsToTheirCycleFixture.UserDeletedStretchedInA, 1.2 },
        { BoundCareLinkAutoBasalsToTheirCycleFixture.JustOverInB, 361.0 / 300.0 },
    };

    [Theory]
    [MemberData(nameof(Kept))]
    public void A_row_the_mapper_still_writes_another_source_and_a_row_with_no_rate_are_kept(Guid id)
    {
        fixture.AfterUp[id].Should().Be(fixture.Seeded[id]);
    }

    public static TheoryData<Guid> Kept() => new()
    {
        BoundCareLinkAutoBasalsToTheirCycleFixture.FiveMinutesInA,
        BoundCareLinkAutoBasalsToTheirCycleFixture.SixMinutesInA,
        BoundCareLinkAutoBasalsToTheirCycleFixture.GlookoLongInA,
        BoundCareLinkAutoBasalsToTheirCycleFixture.NoRateInB,
    };

    [Fact]
    public void Running_it_again_changes_nothing()
    {
        fixture.AfterSecondUp.Should().BeEquivalentTo(fixture.AfterUp);
    }
}
