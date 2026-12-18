using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Migrations;

public class NarrowPinnedTeamWritesFixture()
    : TeamTablesFixture("20261211093021_AddSensorStateReportTenantHistoryIndex", "narrow_pinned_team_writes");

/// <summary>
/// Runs <c>NarrowPinnedTeamWrites</c> on a real PostgreSQL, then writes teams and memberships as the runtime role pinned
/// to a manager, to a staff member and to nobody. A second database runs it up and back down.
/// </summary>
[Trait("Category", "Integration")]
public class NarrowPinnedTeamWritesTests(NarrowPinnedTeamWritesFixture fixture) : IClassFixture<NarrowPinnedTeamWritesFixture>
{
    /// <summary>A team with a manager and a staff member, a team the staff member manages, and a team neither is in.</summary>
    private sealed record Camp(Guid Team, Guid Manager, Guid Staff, Guid ManagedTeam, Guid OtherTeam);

    private async Task<Camp> CampAsync()
    {
        var team = await fixture.NewTeamAsync();
        var manager = await fixture.NewSubjectAsync();
        var staff = await fixture.NewSubjectAsync();
        await fixture.NewMemberAsync(team, manager, "manager");
        await fixture.NewMemberAsync(team, staff, "staff");
        var managedTeam = await fixture.NewTeamAsync();
        await fixture.NewMemberAsync(managedTeam, staff, "manager");
        return new Camp(team, manager, staff, managedTeam, await fixture.NewTeamAsync());
    }

    [Fact]
    public async Task A_staff_member_neither_deletes_nor_changes_their_team_on_their_pinned_context_but_deletes_the_team_they_manage()
    {
        var camp = await CampAsync();
        var team = $"SELECT count(*) FROM teams WHERE id = '{camp.Team}'";
        (await TeamTablesFixture.CountAsync(fixture.App, camp.Staff, team)).Should().Be(1, "the staff member reads their team");

        (await TeamTablesFixture.ExecuteAsync(fixture.App, camp.Staff, $"DELETE FROM teams WHERE id = '{camp.Team}'")).Should().Be(0);
        (await TeamTablesFixture.RefusalOf(() => TeamTablesFixture.ExecuteAsync(
            fixture.App, camp.Staff, $"UPDATE teams SET name = 'Taken' WHERE id = '{camp.Team}'")))
            .Should().Be(PostgresErrorCodes.InsufficientPrivilege);

        (await NpgsqlTestCommands.ScalarAsync<string>(fixture.Migrator, $"SELECT name FROM teams WHERE id = '{camp.Team}'"))
            .Should().Be("Camp");
        (await MembershipsAsync(camp)).Should().HaveCount(2);

        (await TeamTablesFixture.ExecuteAsync(fixture.App, camp.Staff, $"DELETE FROM teams WHERE id = '{camp.ManagedTeam}'"))
            .Should().Be(1, "they manage it");
        (await TeamTablesFixture.CountAsync(fixture.Migrator, null, $"SELECT count(*) FROM teams WHERE id IN ('{camp.Team}', '{camp.ManagedTeam}')"))
            .Should().Be(1);
    }

    [Fact]
    public async Task A_manager_changes_and_deletes_their_team_on_their_pinned_context()
    {
        var camp = await CampAsync();

        (await TeamTablesFixture.ExecuteAsync(fixture.App, camp.Manager, $"UPDATE teams SET name = 'Renamed' WHERE id = '{camp.Team}'"))
            .Should().Be(1);
        (await TeamTablesFixture.ExecuteAsync(fixture.App, camp.Manager, $"DELETE FROM teams WHERE id = '{camp.Team}'")).Should().Be(1);

        (await TeamTablesFixture.CountAsync(fixture.Migrator, null, $"SELECT count(*) FROM teams WHERE id = '{camp.Team}'")).Should().Be(0);
        (await MembershipsAsync(camp)).Should().BeEmpty("the team's memberships go with it");
    }

    [Theory]
    [InlineData("manager")]
    [InlineData("staff")]
    public async Task No_member_inserts_changes_or_deletes_a_membership_on_their_pinned_context(string kind)
    {
        var camp = await CampAsync();
        var subject = kind == "manager" ? camp.Manager : camp.Staff;
        var own = $"team_id = '{camp.Team}' AND subject_id = '{subject}'";
        (await TeamTablesFixture.CountAsync(fixture.App, subject, $"SELECT count(*) FROM team_members WHERE {own}"))
            .Should().Be(1, "they read their own membership");
        var before = await MembershipsAsync(camp);

        (await TeamTablesFixture.RefusalOf(() => TeamTablesFixture.ExecuteAsync(fixture.App, subject, $"""
            INSERT INTO team_members (id, team_id, subject_id, kind) VALUES ('{Guid.CreateVersion7()}', '{camp.OtherTeam}', '{subject}', 'manager')
            """))).Should().Be(PostgresErrorCodes.InsufficientPrivilege);
        (await TeamTablesFixture.ExecuteAsync(fixture.App, subject, $"""
            UPDATE team_members SET kind = CASE kind WHEN 'staff' THEN 'manager' ELSE 'staff' END WHERE {own}
            """)).Should().Be(0);
        (await TeamTablesFixture.ExecuteAsync(fixture.App, subject, $"DELETE FROM team_members WHERE {own}")).Should().Be(0);

        (await MembershipsAsync(camp)).Should().Equal(before);
    }

    [Fact]
    public async Task A_context_with_no_subject_pinned_still_writes_memberships_and_deletes_a_team()
    {
        var camp = await CampAsync();
        var joiner = await fixture.NewSubjectAsync();
        var member = Guid.CreateVersion7();

        (await TeamTablesFixture.ExecuteAsync(fixture.App, null, $"""
            INSERT INTO team_members (id, team_id, subject_id, kind) VALUES ('{member}', '{camp.Team}', '{joiner}', 'staff')
            """)).Should().Be(1);
        (await TeamTablesFixture.ExecuteAsync(fixture.App, null, $"UPDATE team_members SET kind = 'manager' WHERE id = '{member}'"))
            .Should().Be(1);
        (await TeamTablesFixture.ExecuteAsync(fixture.App, null, $"DELETE FROM team_members WHERE id = '{member}'")).Should().Be(1);
        (await TeamTablesFixture.ExecuteAsync(fixture.App, null, $"DELETE FROM teams WHERE id = '{camp.Team}'")).Should().Be(1);
    }

    [Fact]
    public async Task Up_adds_the_write_policies_and_Down_leaves_only_the_subject_pin()
    {
        (await TeamTablesFixture.PoliciesAsync(fixture.Migrator, "teams")).Should().Equal(
            "manager_delete restrictive d", "subject_pin permissive *");
        (await TeamTablesFixture.PoliciesAsync(fixture.Migrator, "team_members")).Should().Equal(
            "subject_pin permissive *", "unpinned_delete restrictive d", "unpinned_insert restrictive a", "unpinned_update restrictive w");

        (await TeamTablesFixture.PoliciesAsync(fixture.DownMigrator, "teams")).Should().Equal("subject_pin permissive *");
        (await TeamTablesFixture.PoliciesAsync(fixture.DownMigrator, "team_members")).Should().Equal("subject_pin permissive *");
    }

    /// <summary>The memberships of the camp's two teams as nobody pinned reads them, to compare before and after a write.</summary>
    private Task<List<string>> MembershipsAsync(Camp camp) => NpgsqlTestCommands.QueryAsync(fixture.Migrator, $"""
        SELECT team_id::text || ' ' || subject_id::text || ' ' || kind FROM team_members
         WHERE team_id IN ('{camp.Team}', '{camp.OtherTeam}') ORDER BY subject_id
        """, r => r.GetString(0));
}
