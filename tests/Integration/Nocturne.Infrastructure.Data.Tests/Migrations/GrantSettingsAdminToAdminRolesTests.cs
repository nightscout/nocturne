using System.Text.Json;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Nocturne.Infrastructure.Data.Migrations;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Migrations;

/// <summary>
/// Runs <c>GrantSettingsAdminToAdminRoles</c> on a real PostgreSQL as the migrator over the built-in Admin, an edited
/// one, one that already holds <c>settings.admin</c>, a custom role of that slug, and the Caretaker, Clinician, Viewer
/// and Owner. A second database runs it up and back down.
/// </summary>
public class GrantSettingsAdminToAdminRolesFixture : IAsyncLifetime
{
    private const string PriorMigration = "20261202015613_AddPeerKeyBlocks";
    private const string ThisMigration = "20261202220526_GrantSettingsAdminToAdminRoles";

    internal static readonly Guid Admin = Guid.CreateVersion7();
    internal static readonly Guid EditedAdmin = Guid.CreateVersion7();
    internal static readonly Guid AdminWithSettingsAdmin = Guid.CreateVersion7();
    internal static readonly Guid CustomAdmin = Guid.CreateVersion7();
    internal static readonly Guid Caretaker = Guid.CreateVersion7();
    internal static readonly Guid Clinician = Guid.CreateVersion7();
    internal static readonly Guid Viewer = Guid.CreateVersion7();
    internal static readonly Guid Owner = Guid.CreateVersion7();

    internal static readonly Guid[] Granted = [Admin, EditedAdmin];

    internal Dictionary<Guid, string[]> Before { get; private set; } = [];
    internal Dictionary<Guid, string[]> After { get; private set; } = [];
    internal int RowsChangedBySecondRun { get; private set; }
    internal Dictionary<Guid, string[]> AfterSecondRun { get; private set; } = [];
    internal Dictionary<Guid, string[]> AfterDown { get; private set; } = [];

    public async Task InitializeAsync()
    {
        var database = await SharedPostgres.CreateDatabaseAtMigrationAsync(PriorMigration, "settings_admin");
        var migrator = database.MigratorConnectionString;
        await SeedAsync(migrator);
        Before = await ReadAsync(migrator);
        await MigrateAsync(migrator, ThisMigration);
        After = await ReadAsync(migrator);
        RowsChangedBySecondRun = await NpgsqlTestCommands.ExecuteAsync(migrator, GrantSettingsAdminToAdminRoles.GrantSql);
        AfterSecondRun = await ReadAsync(migrator);

        var down = await SharedPostgres.CreateDatabaseAtMigrationAsync(PriorMigration, "settings_admin_down");
        await SeedAsync(down.MigratorConnectionString);
        await MigrateAsync(down.MigratorConnectionString, ThisMigration);
        await MigrateAsync(down.MigratorConnectionString, PriorMigration);
        AfterDown = await ReadAsync(down.MigratorConnectionString);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private static async Task SeedAsync(string connectionString)
    {
        string[] reads = ["glucose.read", "therapy.read"];
        (Guid Id, string Slug, bool IsSystem, string[] Permissions)[] roles =
        [
            (Admin, "admin", true, ["therapy.readwrite", "tenant.settings", "members.manage"]),
            (EditedAdmin, "admin", true, reads),
            (AdminWithSettingsAdmin, "admin", true, [.. reads, "settings.admin"]),
            (CustomAdmin, "admin", false, reads),
            (Caretaker, "caretaker", true, [.. reads, "treatments.readwrite"]),
            (Clinician, "clinician", true, reads),
            (Viewer, "viewer", true, ["glucose.read"]),
            (Owner, "owner", true, ["*"]),
        ];

        foreach (var (id, slug, isSystem, permissions) in roles)
        {
            var tenant = Guid.CreateVersion7();
            await NpgsqlTestCommands.SeedTenantAsync(connectionString, tenant, $"settings-admin-{tenant:N}", "Site");
            await NpgsqlTestCommands.ExecuteAsync(connectionString, $"""
                INSERT INTO tenant_roles (id, tenant_id, name, slug, permissions, is_system, sys_created_at, sys_updated_at)
                VALUES ('{id}', '{tenant}', '{slug}', '{slug}', '{JsonSerializer.Serialize(permissions)}', {(isSystem ? "true" : "false")}, now(), now());
                """);
        }
    }

    private static async Task<Dictionary<Guid, string[]>> ReadAsync(string connectionString)
    {
        var rows = new Dictionary<Guid, string[]>();
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("SELECT id, permissions::text FROM tenant_roles", conn);
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            rows[reader.GetGuid(0)] = JsonSerializer.Deserialize<string[]>(reader.GetString(1))!;
        return rows;
    }

    private static async Task MigrateAsync(string connectionString, string target)
    {
        var options = TestContexts.MigrationsOptions(connectionString);
        await using var context = new NocturneDbContext(options);
        await context.GetService<IMigrator>().MigrateAsync(target);
    }
}

[Trait("Category", "Integration")]
public class GrantSettingsAdminToAdminRolesTests(GrantSettingsAdminToAdminRolesFixture fixture)
    : IClassFixture<GrantSettingsAdminToAdminRolesFixture>
{
    private const string SettingsAdmin = "settings.admin";

    public static TheoryData<Guid> Granted => new(GrantSettingsAdminToAdminRolesFixture.Granted);

    public static TheoryData<Guid> Untouched => new(
        GrantSettingsAdminToAdminRolesFixture.AdminWithSettingsAdmin,
        GrantSettingsAdminToAdminRolesFixture.CustomAdmin,
        GrantSettingsAdminToAdminRolesFixture.Caretaker,
        GrantSettingsAdminToAdminRolesFixture.Clinician,
        GrantSettingsAdminToAdminRolesFixture.Viewer,
        GrantSettingsAdminToAdminRolesFixture.Owner);

    public static TheoryData<Guid> UntouchedByDown => new(
        GrantSettingsAdminToAdminRolesFixture.CustomAdmin,
        GrantSettingsAdminToAdminRolesFixture.Caretaker,
        GrantSettingsAdminToAdminRolesFixture.Clinician,
        GrantSettingsAdminToAdminRolesFixture.Viewer,
        GrantSettingsAdminToAdminRolesFixture.Owner);

    [Theory]
    [MemberData(nameof(Granted))]
    public void A_built_in_admin_gains_settings_admin_and_keeps_the_rest(Guid role)
    {
        fixture.Before[role].Should().NotContain(SettingsAdmin);
        fixture.After[role].Should().Equal([.. fixture.Before[role], SettingsAdmin]);
    }

    [Theory]
    [MemberData(nameof(Untouched))]
    public void Any_other_role_is_unchanged(Guid role) =>
        fixture.After[role].Should().Equal(fixture.Before[role]);

    [Fact]
    public void A_second_run_changes_nothing()
    {
        fixture.RowsChangedBySecondRun.Should().Be(0);
        fixture.AfterSecondRun.Should().BeEquivalentTo(fixture.After);
    }

    [Theory]
    [MemberData(nameof(Granted))]
    public void Down_takes_settings_admin_back(Guid role) =>
        fixture.AfterDown[role].Should().Equal(fixture.Before[role]);

    [Theory]
    [MemberData(nameof(UntouchedByDown))]
    public void Down_leaves_any_role_that_is_not_a_built_in_admin(Guid role) =>
        fixture.AfterDown[role].Should().Equal(fixture.Before[role]);
}
