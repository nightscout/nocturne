using System.Text.Json;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data.Interceptors;
using Nocturne.Infrastructure.Data.Migrations;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Migrations;

/// <summary>
/// Runs <c>AddFollowerRole</c> on a real PostgreSQL as the migrator over a tenant with the built-in roles, one with
/// an edited built-in role, one with no role, and tenants where an owner already has a role of that slug or name.
/// </summary>
public class AddFollowerRoleFixture : IAsyncLifetime
{
    private const string PriorMigration = "20261228085605_AddTenantDeletionStartedAt";
    private const string ThisMigration = "20261230090153_AddFollowerRole";

    internal static readonly Guid Plain = Guid.CreateVersion7();
    internal static readonly Guid Edited = Guid.CreateVersion7();
    internal static readonly Guid Empty = Guid.CreateVersion7();
    internal static readonly Guid OwnFollower = Guid.CreateVersion7();
    internal static readonly Guid RenamedToFollower = Guid.CreateVersion7();

    internal sealed record Role(Guid Id, Guid TenantId, string Name, string Slug, string Permissions, bool IsSystem);

    internal List<Role> Before { get; private set; } = [];
    internal List<Role> After { get; private set; } = [];
    internal int RowsAddedBySecondRun { get; private set; }
    internal List<Role> AfterDownAndUp { get; private set; } = [];

    public async Task InitializeAsync()
    {
        var database = await SharedPostgres.CreateDatabaseAtMigrationAsync(PriorMigration, "follower_role");
        var migrator = database.MigratorConnectionString;
        await SeedAsync(migrator);
        Before = await ReadAsync(migrator);
        await MigrateAsync(migrator, ThisMigration);
        After = await ReadAsync(migrator);
        RowsAddedBySecondRun = await NpgsqlTestCommands.ExecuteAsync(migrator, AddFollowerRole.UpSql);
        await MigrateAsync(migrator, PriorMigration);
        await MigrateAsync(migrator, ThisMigration);
        AfterDownAndUp = await ReadAsync(migrator);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private static async Task SeedAsync(string connectionString)
    {
        foreach (var tenant in new[] { Plain, Edited, Empty, OwnFollower, RenamedToFollower })
            await NpgsqlTestCommands.SeedTenantAsync(connectionString, tenant, $"follower-{tenant:N}", "Site");

        (Guid Tenant, string Name, string Slug, bool IsSystem, string[] Permissions)[] roles =
        [
            (Plain, "Viewer", "viewer", true, ["glucose.read", "reports.read"]),
            (Plain, "Owner", "owner", true, ["*"]),
            (Edited, "Viewer", "viewer", true, ["glucose.read", "alerts.read"]),
            (OwnFollower, "Family", "follower", false, ["glucose.read"]),
            (RenamedToFollower, " FOLLOWER", "viewer", true, ["glucose.read"]),
        ];
        foreach (var (tenant, name, slug, isSystem, permissions) in roles)
        {
            await NpgsqlTestCommands.ExecuteAsync(connectionString, $"""
                INSERT INTO tenant_roles (id, tenant_id, name, slug, permissions, is_system, sys_created_at, sys_updated_at)
                VALUES ('{Guid.CreateVersion7()}', '{tenant}', '{name}', '{slug}', '{JsonSerializer.Serialize(permissions)}',
                        {(isSystem ? "true" : "false")}, now(), now());
                """);
        }
    }

    private static async Task<List<Role>> ReadAsync(string connectionString)
    {
        var rows = new List<Role>();
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            "SELECT id, tenant_id, name, slug, permissions::text, is_system FROM tenant_roles ORDER BY id", conn);
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add(new Role(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetString(3),
                reader.GetString(4), reader.GetBoolean(5)));
        }

        return rows;
    }

    private static async Task MigrateAsync(string connectionString, string target)
    {
        await using var context = new NocturneDbContext(TestContexts.MigrationsOptions(connectionString));
        await context.GetService<IMigrator>().MigrateAsync(target);
    }
}

[Trait("Category", "Integration")]
public class AddFollowerRoleTests(AddFollowerRoleFixture fixture) : IClassFixture<AddFollowerRoleFixture>
{
    public static TheoryData<Guid> Given => new(AddFollowerRoleFixture.Plain, AddFollowerRoleFixture.Edited, AddFollowerRoleFixture.Empty);

    public static TheoryData<Guid> LeftOut => new(AddFollowerRoleFixture.OwnFollower, AddFollowerRoleFixture.RenamedToFollower);

    [Theory]
    [MemberData(nameof(Given))]
    public void A_tenant_without_a_follower_gets_the_role_a_new_tenant_is_seeded_with(Guid tenant)
    {
        var added = fixture.After.Where(r => r.TenantId == tenant).Except(fixture.Before).Should().ContainSingle().Subject;

        added.Slug.Should().Be(RoleSeeds.Follower);
        added.Name.Should().Be(RoleSeeds.DisplayNames[RoleSeeds.Follower]);
        added.IsSystem.Should().BeTrue();
        added.Id.Version.Should().Be(7);
        JsonSerializer.Deserialize<string[]>(added.Permissions).Should().Equal(RoleSeeds.Permissions[RoleSeeds.Follower]);
    }

    [Theory]
    [MemberData(nameof(LeftOut))]
    public void A_tenant_with_a_role_of_that_slug_or_name_gets_none(Guid tenant) =>
        fixture.After.Where(r => r.TenantId == tenant).Should().Equal(fixture.Before.Where(r => r.TenantId == tenant));

    [Fact]
    public void No_role_that_was_there_is_changed() => fixture.After.Should().Contain(fixture.Before);

    [Fact]
    public void A_second_run_adds_nothing()
    {
        fixture.RowsAddedBySecondRun.Should().Be(0);
        fixture.AfterDownAndUp.Should().Equal(fixture.After);
    }
}
