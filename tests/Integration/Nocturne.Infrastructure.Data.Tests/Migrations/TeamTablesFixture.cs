using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Migrations;

/// <summary>
/// A database migrated through <see cref="PriorMigration"/> and then to the latest migration, where the team tables are
/// written as the runtime role and as the migrator, each pinned to a subject or to nobody, and a second database run
/// up and back down to <see cref="PriorMigration"/>.
/// </summary>
public abstract class TeamTablesFixture(string priorMigration, string prefix) : IAsyncLifetime
{
    internal string PriorMigration { get; } = priorMigration;

    internal string Migrator { get; private set; } = string.Empty;

    internal string App { get; private set; } = string.Empty;

    internal string DownMigrator { get; private set; } = string.Empty;

    public async Task InitializeAsync()
    {
        var database = await SharedPostgres.CreateDatabaseAtMigrationAsync(PriorMigration, prefix);
        Migrator = database.MigratorConnectionString;
        App = database.AppConnectionString;
        await SeedBeforeMigrationAsync();
        await MigrateAsync(Migrator);

        var down = await SharedPostgres.CreateDatabaseAtMigrationAsync(PriorMigration, $"{prefix}_down");
        DownMigrator = down.MigratorConnectionString;
        await MigrateAsync(DownMigrator);
        await MigrateAsync(DownMigrator, PriorMigration);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    /// <summary>Writes rows as the migrator at <see cref="PriorMigration"/>, before the database is migrated to the latest.</summary>
    protected virtual Task SeedBeforeMigrationAsync() => Task.CompletedTask;

    internal async Task<Guid> NewSubjectAsync()
    {
        var subject = Guid.CreateVersion7();
        await NpgsqlTestCommands.ExecuteAsync(Migrator, $"""
            INSERT INTO subjects (id, name, is_active, is_system_subject, created_at, updated_at, approval_status)
            VALUES ('{subject}', '{prefix}-{subject:N}', true, false, now(), now(), 'Approved');
            """);
        return subject;
    }

    internal async Task<Guid> NewTeamAsync()
    {
        var team = Guid.CreateVersion7();
        await NpgsqlTestCommands.ExecuteAsync(Migrator, $"INSERT INTO teams (id, name) VALUES ('{team}', 'Camp');");
        return team;
    }

    internal async Task<Guid> NewMemberAsync(Guid team, Guid subject, string kind)
    {
        var member = Guid.CreateVersion7();
        await NpgsqlTestCommands.ExecuteAsync(Migrator, $"""
            INSERT INTO team_members (id, team_id, subject_id, kind, limit_to_24_hours)
            VALUES ('{member}', '{team}', '{subject}', '{kind}', false);
            """);
        return member;
    }

    internal async Task<Guid> NewGroupAsync(Guid team, string name)
    {
        var group = Guid.CreateVersion7();
        await NpgsqlTestCommands.ExecuteAsync(Migrator, $"INSERT INTO team_groups (id, team_id, name) VALUES ('{group}', '{team}', '{name}');");
        return group;
    }

    internal async Task<Guid> NewSiteAsync()
    {
        var tenant = Guid.CreateVersion7();
        await NpgsqlTestCommands.ExecuteAsync(Migrator, $"""
            INSERT INTO tenants (id, slug, display_name, is_active, sys_created_at, sys_updated_at)
            VALUES ('{tenant}', '{prefix}-{tenant:N}', 'Site', true, now(), now());
            """);
        return tenant;
    }

    internal async Task<Guid> NewPersonAsync(Guid group, Guid tenant)
    {
        var person = Guid.CreateVersion7();
        await NpgsqlTestCommands.ExecuteAsync(Migrator, $"""
            INSERT INTO team_group_people (id, team_group_id, tenant_id) VALUES ('{person}', '{group}', '{tenant}');
            """);
        return person;
    }

    internal async Task<Guid> NewStaffPlaceAsync(Guid team, Guid group, Guid member)
    {
        var place = Guid.CreateVersion7();
        await NpgsqlTestCommands.ExecuteAsync(Migrator, $"""
            INSERT INTO team_group_staff (id, team_group_id, team_id, team_member_id) VALUES ('{place}', '{group}', '{team}', '{member}');
            """);
        return place;
    }

    /// <summary>Runs <paramref name="sql"/> on <paramref name="connectionString"/> pinned to <paramref name="subject"/>, or to nobody, and returns the rows it changed.</summary>
    internal static async Task<int> ExecuteAsync(string connectionString, Guid? subject, string sql)
    {
        await using var conn = await OpenPinnedAsync(connectionString, subject);
        return await conn.ExecuteAsync(sql);
    }

    /// <summary>The count <paramref name="sql"/> reads on <paramref name="connectionString"/> pinned to <paramref name="subject"/>, or to nobody.</summary>
    internal static async Task<long> CountAsync(string connectionString, Guid? subject, string sql)
    {
        await using var conn = await OpenPinnedAsync(connectionString, subject);
        return await conn.ScalarAsync<long>(sql);
    }

    /// <summary>A connection with <c>app.current_subject_id</c> set for its life, to <paramref name="subject"/> or to nobody.</summary>
    internal static async Task<NpgsqlConnection> OpenPinnedAsync(string connectionString, Guid? subject)
    {
        var conn = await NpgsqlTestCommands.OpenAsync(connectionString);
        await conn.ExecuteAsync("SELECT set_config('app.current_subject_id', @subject, false)", ("subject", subject?.ToString() ?? string.Empty));
        return conn;
    }

    /// <summary>The SQLSTATE a write fails with, or null when it succeeds.</summary>
    internal static async Task<string?> RefusalOf(Func<Task> write) => (await FailureOf(write)).State;

    /// <summary>The SQLSTATE and message a write fails with, or nulls when it succeeds.</summary>
    internal static async Task<(string? State, string? Message)> FailureOf(Func<Task> write)
    {
        try
        {
            await write();
            return (null, null);
        }
        catch (PostgresException e)
        {
            return (e.SqlState, e.MessageText);
        }
    }

    /// <summary>The policies on <paramref name="table"/>, each as its name, whether it is permissive and its command.</summary>
    internal static Task<List<string>> PoliciesAsync(string connectionString, string table) => NpgsqlTestCommands.QueryAsync(connectionString, $"""
        SELECT p.polname || ' ' || CASE WHEN p.polpermissive THEN 'permissive' ELSE 'restrictive' END || ' ' || p.polcmd::text
          FROM pg_policy p JOIN pg_class c ON c.oid = p.polrelid
         WHERE c.relname = '{table}'
         ORDER BY p.polname
        """, r => r.GetString(0));

    private static async Task MigrateAsync(string connectionString, string? target = null)
    {
        var options = TestContexts.MigrationsOptions(connectionString);
        await using var context = new NocturneDbContext(options);
        await context.GetService<IMigrator>().MigrateAsync(target);
    }
}
