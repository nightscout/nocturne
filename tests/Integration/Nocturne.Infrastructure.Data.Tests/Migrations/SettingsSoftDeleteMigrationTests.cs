using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Migrations;

/// <summary>
/// Runs <c>SettingsSoftDelete</c> on a real PostgreSQL as the migrator over a setting stored before it
/// with a <c>srv_modified</c>, which must stay live; then deletes one setting of each of two tenants and
/// migrates back down, which must drop the deleted ones rather than let them read as live.
/// </summary>
public class SettingsSoftDeleteMigrationFixture : IAsyncLifetime
{
    private const string PriorMigration = "20261203004118_MoveNocturneSettingsOutOfV3Settings";

    internal static readonly Guid TenantA = Guid.Parse("a1111111-1111-7111-8111-111111104941");
    internal static readonly Guid TenantB = Guid.Parse("b2222222-2222-7222-8222-222222204941");

    private string _migrator = string.Empty;

    internal Dictionary<Guid, List<(string Key, bool Deleted, bool ByUser)>> SettingsAfterUp { get; } = [];
    internal Dictionary<Guid, List<string>> SettingsKeysAfterDown { get; } = [];
    internal List<DateTime?> SrvModifiedAfterDown { get; private set; } = [];

    public async Task InitializeAsync()
    {
        var database = await SharedPostgres.CreateDatabaseAtMigrationAsync(PriorMigration, "settings_soft_delete");
        _migrator = database.MigratorConnectionString;

        foreach (var tenant in new[] { TenantA, TenantB })
        {
            await NpgsqlTestCommands.SeedTenantAsync(_migrator, tenant, $"settings-soft-{tenant:N}", "settings-soft");
            foreach (var key in new[] { "aaps", "aaps_clientcontrol_key_c1" })
            {
                await NpgsqlTestCommands.ExecuteAsTenantAsync(_migrator, tenant,
                    """
                    INSERT INTO settings (tenant_id, id, key, value, mills, srv_modified)
                    VALUES (@tenant, @id, @key, '"v"', 0, '2026-01-02T03:04:05Z')
                    """,
                    ("tenant", tenant), ("id", Guid.CreateVersion7()), ("key", key));
            }
        }

        await MigrateAsync();

        foreach (var tenant in new[] { TenantA, TenantB })
        {
            SettingsAfterUp[tenant] = await NpgsqlTestCommands.QueryAsTenantAsync(
                _migrator, tenant, "SELECT key, deleted_at IS NOT NULL, deleted_by_user FROM settings ORDER BY key",
                r => (r.GetString(0), r.GetBoolean(1), r.GetBoolean(2)));
            await NpgsqlTestCommands.ExecuteAsTenantAsync(_migrator, tenant,
                "UPDATE settings SET deleted_at = now(), deleted_by_user = true WHERE key = 'aaps_clientcontrol_key_c1'");
        }

        await MigrateAsync(PriorMigration);

        foreach (var tenant in new[] { TenantA, TenantB })
        {
            SettingsKeysAfterDown[tenant] = await NpgsqlTestCommands.QueryAsTenantAsync(
                _migrator, tenant, "SELECT key FROM settings ORDER BY key", r => r.GetString(0));
        }

        SrvModifiedAfterDown = await NpgsqlTestCommands.QueryAsTenantAsync(
            _migrator, TenantA, "SELECT srv_modified FROM settings",
            r => r.IsDBNull(0) ? (DateTime?)null : r.GetDateTime(0));
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private async Task MigrateAsync(string? target = null)
    {
        await using var context = new NocturneDbContext(TestContexts.MigrationsOptions(_migrator));
        await context.GetService<IMigrator>().MigrateAsync(target);
    }
}

[Trait("Category", "Integration")]
public class SettingsSoftDeleteMigrationTests(SettingsSoftDeleteMigrationFixture fixture)
    : IClassFixture<SettingsSoftDeleteMigrationFixture>
{
    public static TheoryData<Guid> Tenants() =>
        new() { SettingsSoftDeleteMigrationFixture.TenantA, SettingsSoftDeleteMigrationFixture.TenantB };

    [Theory]
    [MemberData(nameof(Tenants))]
    public void Up_leaves_every_stored_setting_live(Guid tenant) =>
        fixture.SettingsAfterUp[tenant].Should().Equal(
            ("aaps", false, false), ("aaps_clientcontrol_key_c1", false, false));

    [Theory]
    [MemberData(nameof(Tenants))]
    public void Down_drops_the_deleted_settings_and_keeps_the_live_ones(Guid tenant) =>
        fixture.SettingsKeysAfterDown[tenant].Should().Equal("aaps");

    [Fact]
    public void Down_brings_back_an_empty_srv_modified() =>
        fixture.SrvModifiedAfterDown.Should().Equal([null]);
}
