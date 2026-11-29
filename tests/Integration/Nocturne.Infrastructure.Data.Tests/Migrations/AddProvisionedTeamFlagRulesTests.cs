using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Nocturne.Core.Models.Identity;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Migrations;

/// <summary>
/// Runs <c>AddProvisionedTeamFlagRules</c> on a real PostgreSQL as the migrator, then writes the rules of a team a demo
/// host names as its clinic, and of one people made, through <see cref="FlagRuleRepository.LockProvisionedRulesAsync"/>
/// and by hand as the runtime role. A second database runs it up and back down.
/// </summary>
public class AddProvisionedTeamFlagRulesFixture : IAsyncLifetime
{
    internal const string PriorMigration = "20261129052451_AddClockFaceLastSeen";

    internal string Migrator { get; private set; } = string.Empty;

    internal string App { get; private set; } = string.Empty;

    internal string DownMigrator { get; private set; } = string.Empty;

    public async Task InitializeAsync()
    {
        var database = await SharedPostgres.CreateDatabaseAtMigrationAsync(PriorMigration, "add_provisioned_team_flag_rules");
        Migrator = database.MigratorConnectionString;
        App = database.AppConnectionString;
        await MigrateAsync(Migrator);

        var down = await SharedPostgres.CreateDatabaseAtMigrationAsync(PriorMigration, "add_provisioned_team_flag_rules_down");
        DownMigrator = down.MigratorConnectionString;
        await MigrateAsync(DownMigrator);
        await MigrateAsync(DownMigrator, PriorMigration);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    internal async Task<Guid> NewSubjectAsync()
    {
        var subject = Guid.CreateVersion7();
        await NpgsqlTestCommands.ExecuteAsync(Migrator, $"""
            INSERT INTO subjects (id, name, is_active, is_system_subject, created_at, updated_at, approval_status)
            VALUES ('{subject}', 'provisioned-rules-{subject:N}', true, false, now(), now(), 'Approved');
            """);
        return subject;
    }

    internal async Task<Guid> NewTeamAsync()
    {
        var team = Guid.CreateVersion7();
        await NpgsqlTestCommands.ExecuteAsync(Migrator, $"INSERT INTO teams (id, name) VALUES ('{team}', 'Clinic');");
        return team;
    }

    /// <summary>A team a demo host names as its clinic, as provisioning leaves it.</summary>
    internal async Task<Guid> NewClinicTeamAsync()
    {
        var team = await NewTeamAsync();
        var host = Guid.CreateVersion7();
        await NpgsqlTestCommands.ExecuteAsync(Migrator, $"""
            INSERT INTO tenants (id, slug, display_name, is_active, sys_created_at, sys_updated_at)
            VALUES ('{host}', 'ptfr-{host:N}', 'Demo', true, now(), now());
            INSERT INTO tenant_demo_config (tenant_id, access_mode, backfill_days, interval_minutes, reset_interval_minutes, kind, clinic_team_id)
            VALUES ('{host}', 'open', 90, 5, 0, 'host', '{team}');
            """);
        return team;
    }

    internal Task NewMemberAsync(Guid team, Guid subject, string kind) =>
        NpgsqlTestCommands.ExecuteAsync(Migrator, $"""
            INSERT INTO team_members (id, team_id, subject_id, kind, limit_to_24_hours)
            VALUES ('{Guid.CreateVersion7()}', '{team}', '{subject}', '{kind}', false);
            """);

    internal FlagRuleRepository Repository() => new(new SuppliedContextFactory(() => TestContexts.Context(App)));

    /// <summary>Runs <see cref="FlagRuleRepository.LockProvisionedRulesAsync"/> on a platform unit, as provisioning does.</summary>
    internal async Task<int> ProvisionAsync(Guid team, IReadOnlyList<FlagRuleDraft> rules)
    {
        await using var unit = await DbUnitOfWork.OpenPlatformAsync(new SuppliedContextFactory(() => TestContexts.Context(App)));
        return await unit.CommitAsync(token => FlagRuleRepository.LockProvisionedRulesAsync(unit, team, rules, token));
    }

    private static async Task MigrateAsync(string connectionString, string? target = null)
    {
        var options = TestContexts.MigrationsOptions(connectionString);
        await using var context = new NocturneDbContext(options);
        await context.GetService<IMigrator>().MigrateAsync(target);
    }
}

[Trait("Category", "Integration")]
public class AddProvisionedTeamFlagRulesTests(AddProvisionedTeamFlagRulesFixture fixture)
    : IClassFixture<AddProvisionedTeamFlagRulesFixture>
{
    private static readonly FlagRuleDraft VeryLow =
        new("glucose_statistics", "timeVeryLow", 14, FlagRuleComparison.Above, 1, NotificationUrgency.Warn);

    private static readonly FlagRuleDraft Wear =
        new("glucose_statistics", "sensorWornPercent", 14, FlagRuleComparison.Below, 70, NotificationUrgency.Info);

    /// <summary>Refused by row level security, whether raised by hand or wrapped by EF's save.</summary>
    private static async Task ShouldViolateAsync(Func<Task> write)
    {
        var thrown = (await write.Should().ThrowAsync<Exception>()).Which;
        (thrown as PostgresException ?? thrown.InnerException as PostgresException)
            .Should().NotBeNull().And.Subject.As<PostgresException>().SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);
    }

    [Fact]
    public async Task The_table_gains_the_instance_provision_policy_and_keeps_the_others()
    {
        var policies = await NpgsqlTestCommands.QueryAsync(fixture.Migrator, """
            SELECT p.polname || ':' || p.polcmd::text || ':' || p.polpermissive::text FROM pg_policy p JOIN pg_class c ON c.oid = p.polrelid
             WHERE c.relname = 'flag_rules' ORDER BY p.polname
            """, r => r.GetString(0));

        policies.Should().Equal(
            "instance_provision:*:true", "manager_delete:d:false", "manager_update:w:false", "subject_pin:*:true", "team_pin:*:true");
    }

    [Fact]
    public async Task Provisioning_brings_a_clinic_teams_rules_into_line_with_history_rows_and_a_second_run_writes_nothing()
    {
        var team = await fixture.NewClinicTeamAsync();

        (await fixture.ProvisionAsync(team, [VeryLow, Wear])).Should().Be(2);
        (await fixture.ProvisionAsync(team, [VeryLow, Wear])).Should().Be(0);
        (await fixture.ProvisionAsync(team, [VeryLow, Wear with { Value = 60 }])).Should().Be(2);

        var staff = await fixture.NewSubjectAsync();
        await fixture.NewMemberAsync(team, staff, "staff");
        var held = await fixture.Repository().GetOfTeamAsync(team, staff, DateTime.UtcNow, CancellationToken.None);
        held!.Select(r => (r.Field, r.Value)).Should().BeEquivalentTo([("timeVeryLow", 1.0), ("sensorWornPercent", 60.0)]);

        var history = await NpgsqlTestCommands.QueryAsync(fixture.Migrator, $"""
            SELECT event_type || ':' || (details->'flag_rule'->>'field') || ':' || (details->'flag_rule'->>'value')
              FROM auth_audit_log WHERE team_id = '{team}' ORDER BY id
            """, r => r.GetString(0));
        history.Should().Equal(
            "team_flag_rule_created:timeVeryLow:1",
            "team_flag_rule_created:sensorWornPercent:70",
            "team_flag_rule_deleted:sensorWornPercent:70",
            "team_flag_rule_created:sensorWornPercent:60");
    }

    [Fact]
    public async Task Provisioning_is_refused_for_a_team_people_made()
    {
        var team = await fixture.NewTeamAsync();

        await ShouldViolateAsync(() => fixture.ProvisionAsync(team, [VeryLow]));
    }

    [Fact]
    public async Task The_setting_admits_nothing_on_a_context_with_a_subject_pinned_or_for_another_team()
    {
        var team = await fixture.NewClinicTeamAsync();
        var other = await fixture.NewClinicTeamAsync();
        var subject = await fixture.NewSubjectAsync();
        await fixture.NewMemberAsync(team, subject, "staff");

        await ShouldViolateAsync(() => InsertAsync(team, provisioned: team, subject));
        await ShouldViolateAsync(() => InsertAsync(team, provisioned: other, subject: null));
        await ShouldViolateAsync(() => InsertAsync(team, provisioned: null, subject: null));
        await InsertAsync(team, provisioned: team, subject: null);
    }

    [Fact]
    public async Task Staff_of_a_clinic_team_cannot_change_or_delete_its_rules_and_a_manager_can()
    {
        var team = await fixture.NewClinicTeamAsync();
        await fixture.ProvisionAsync(team, [VeryLow]);
        var staff = await fixture.NewSubjectAsync();
        var manager = await fixture.NewSubjectAsync();
        await fixture.NewMemberAsync(team, staff, "staff");
        await fixture.NewMemberAsync(team, manager, "manager");

        (await RowsAsync(staff, $"UPDATE flag_rules SET value = 9 WHERE team_id = '{team}'")).Should().Be(0);
        (await RowsAsync(staff, $"DELETE FROM flag_rules WHERE team_id = '{team}'")).Should().Be(0);
        (await RowsAsync(staff, $"UPDATE flag_rules SET value = 9 WHERE team_id = '{team}'", provisioned: team)).Should()
            .Be(0, "the provisioning condition holds only with no subject pinned");
        (await RowsAsync(staff, $"DELETE FROM flag_rules WHERE team_id = '{team}'", provisioned: team)).Should()
            .Be(0, "the provisioning condition holds only with no subject pinned");
        (await RowsAsync(manager, $"DELETE FROM flag_rules WHERE team_id = '{team}'")).Should().Be(1);
    }

    [Fact]
    public async Task Down_restores_the_manager_policies_without_the_provisioning_condition()
    {
        var policies = await NpgsqlTestCommands.QueryAsync(fixture.DownMigrator, """
            SELECT p.polname || ':' || (coalesce(pg_get_expr(p.polqual, p.polrelid), '') LIKE '%provisioned_team_id%')::text
              FROM pg_policy p JOIN pg_class c ON c.oid = p.polrelid WHERE c.relname = 'flag_rules' ORDER BY p.polname
            """, r => r.GetString(0));

        policies.Should().Equal("manager_delete:false", "manager_update:false", "subject_pin:false", "team_pin:false");
    }

    /// <summary>Inserts a rule of <paramref name="team"/> in one transaction as the runtime role, with the settings given.</summary>
    private async Task InsertAsync(Guid team, Guid? provisioned, Guid? subject)
    {
        await using var conn = new NpgsqlConnection(fixture.App);
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await RunAsync(conn, tx, $"""
            SELECT set_config('app.current_subject_id', '{subject?.ToString() ?? string.Empty}', true),
                   set_config('app.provisioned_team_id', '{provisioned?.ToString() ?? string.Empty}', true)
            """);
        await RunAsync(conn, tx, $"""
            INSERT INTO flag_rules (id, team_id, dataset, field, days, comparison, value, level)
            VALUES ('{Guid.CreateVersion7()}', '{team}', 'glucose_statistics', 'timeBelow', 14, 'above', 4, 'warn')
            """);
        await tx.CommitAsync();
    }

    /// <summary>
    /// Runs <paramref name="sql"/> as the runtime role pinned to <paramref name="subject"/>, with the provisioning
    /// setting naming <paramref name="provisioned"/> when given; the rows it touched.
    /// </summary>
    private async Task<int> RowsAsync(Guid subject, string sql, Guid? provisioned = null)
    {
        await using var conn = new NpgsqlConnection(fixture.App);
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await RunAsync(conn, tx, $"""
            SELECT set_config('app.current_subject_id', '{subject}', true),
                   set_config('app.provisioned_team_id', '{provisioned?.ToString() ?? string.Empty}', true)
            """);
        var rows = await RunAsync(conn, tx, sql);
        await tx.CommitAsync();
        return rows;
    }

    private static async Task<int> RunAsync(NpgsqlConnection conn, NpgsqlTransaction tx, string sql)
    {
        await using var command = new NpgsqlCommand(sql, conn, tx);
        return await command.ExecuteNonQueryAsync();
    }
}
