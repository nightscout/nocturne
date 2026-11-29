using System.Text.Json;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Nocturne.Infrastructure.Data.Migrations;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Migrations;

/// <summary>
/// Runs <c>AddGoals</c> on a real PostgreSQL as the migrator over the built-in Admin, Caretaker and Clinician, one of
/// them edited, a built-in that already holds <c>goals.write</c>, custom roles of those slugs, and the Viewer and Owner.
/// A second database runs it up and back down.
/// </summary>
public class AddGoalsFixture : IAsyncLifetime
{
    private const string PriorMigration = "20261129121723_DeleteRetiredAnonymousLoginRequestNotices";
    private const string ThisMigration = "20261129183118_AddGoals";

    internal static readonly Guid Admin = Guid.CreateVersion7();
    internal static readonly Guid Caretaker = Guid.CreateVersion7();
    internal static readonly Guid Clinician = Guid.CreateVersion7();
    internal static readonly Guid EditedCaretaker = Guid.CreateVersion7();
    internal static readonly Guid ClinicianWithGoals = Guid.CreateVersion7();
    internal static readonly Guid CustomAdmin = Guid.CreateVersion7();
    internal static readonly Guid CustomClinician = Guid.CreateVersion7();
    internal static readonly Guid Viewer = Guid.CreateVersion7();
    internal static readonly Guid Owner = Guid.CreateVersion7();

    internal static readonly Guid[] Granted = [Admin, Caretaker, Clinician, EditedCaretaker];

    private string _migrator = string.Empty;

    internal Dictionary<Guid, string[]> Before { get; private set; } = [];
    internal Dictionary<Guid, string[]> After { get; private set; } = [];
    internal int RowsChangedBySecondRun { get; private set; }
    internal Dictionary<Guid, string[]> AfterSecondRun { get; private set; } = [];
    internal Dictionary<Guid, string[]> AfterDown { get; private set; } = [];
    internal bool GoalTablesAfterDown { get; private set; }

    public async Task InitializeAsync()
    {
        var database = await SharedPostgres.CreateDatabaseAtMigrationAsync(PriorMigration, "add_goals");
        _migrator = database.MigratorConnectionString;
        await SeedAsync(_migrator);
        Before = await ReadAsync(_migrator);
        await MigrateAsync(_migrator, ThisMigration);
        After = await ReadAsync(_migrator);
        RowsChangedBySecondRun = await NpgsqlTestCommands.ExecuteAsync(_migrator, AddGoals.GrantSql);
        AfterSecondRun = await ReadAsync(_migrator);

        var down = await SharedPostgres.CreateDatabaseAtMigrationAsync(PriorMigration, "add_goals_down");
        await SeedAsync(down.MigratorConnectionString);
        await MigrateAsync(down.MigratorConnectionString, ThisMigration);
        await MigrateAsync(down.MigratorConnectionString, PriorMigration);
        AfterDown = await ReadAsync(down.MigratorConnectionString);
        await using var conn = new NpgsqlConnection(down.MigratorConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("SELECT to_regclass('goals') IS NOT NULL OR to_regclass('goal_events') IS NOT NULL", conn);
        GoalTablesAfterDown = (bool)(await cmd.ExecuteScalarAsync())!;
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private static async Task SeedAsync(string connectionString)
    {
        string[] reports = ["glucose.read", "reports.read"];
        (Guid Id, string Slug, bool IsSystem, string[] Permissions)[] roles =
        [
            (Admin, "admin", true, ["glucose.readwrite", "reports.read", "tenant.settings", "members.manage"]),
            (Caretaker, "caretaker", true, [.. reports, "treatments.readwrite"]),
            (Clinician, "clinician", true, [.. reports, "therapy.read"]),
            (EditedCaretaker, "caretaker", true, ["glucose.read"]),
            (ClinicianWithGoals, "clinician", true, [.. reports, "goals.write"]),
            (CustomAdmin, "admin", false, reports),
            (CustomClinician, "clinician", false, reports),
            (Viewer, "viewer", true, reports),
            (Owner, "owner", true, ["*"]),
        ];

        foreach (var (id, slug, isSystem, permissions) in roles)
        {
            var tenant = Guid.CreateVersion7();
            await NpgsqlTestCommands.SeedTenantAsync(connectionString, tenant, $"goals-{tenant:N}", "Site");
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

    private static async Task MigrateAsync(string connectionString, string? target)
    {
        var options = TestContexts.MigrationsOptions(connectionString);
        await using var context = new NocturneDbContext(options);
        await context.GetService<IMigrator>().MigrateAsync(target);
    }
}

[Trait("Category", "Integration")]
public class AddGoalsTests(AddGoalsFixture fixture) : IClassFixture<AddGoalsFixture>
{
    private const string GoalsWrite = "goals.write";

    public static TheoryData<Guid> Granted => new(AddGoalsFixture.Granted);

    public static TheoryData<Guid> Untouched => new(
        AddGoalsFixture.ClinicianWithGoals,
        AddGoalsFixture.CustomAdmin,
        AddGoalsFixture.CustomClinician,
        AddGoalsFixture.Viewer,
        AddGoalsFixture.Owner);

    public static TheoryData<Guid> UntouchedByDown => new(
        AddGoalsFixture.CustomAdmin,
        AddGoalsFixture.CustomClinician,
        AddGoalsFixture.Viewer,
        AddGoalsFixture.Owner);

    [Theory]
    [MemberData(nameof(Granted))]
    public void A_built_in_admin_caretaker_or_clinician_gains_goals_write_and_keeps_the_rest(Guid role)
    {
        fixture.Before[role].Should().NotContain(GoalsWrite);
        fixture.After[role].Should().Equal([.. fixture.Before[role], GoalsWrite]);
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
    public void Down_takes_goals_write_back(Guid role) =>
        fixture.AfterDown[role].Should().Equal(fixture.Before[role]);

    [Theory]
    [MemberData(nameof(UntouchedByDown))]
    public void Down_leaves_any_role_that_is_not_a_built_in_admin_caretaker_or_clinician(Guid role) =>
        fixture.AfterDown[role].Should().Equal(fixture.Before[role]);

    [Fact]
    public void Down_drops_the_goal_tables() => fixture.GoalTablesAfterDown.Should().BeFalse();
}
