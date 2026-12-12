using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Migrations;

public class RefuseTeamRowOwnerChangesFixture()
    : TeamTablesFixture("20261211212642_KeepStaffPlacesInTheirTeam", "refuse_team_owner_changes");

/// <summary>
/// Runs <c>RefuseTeamRowOwnerChanges</c> on a real PostgreSQL, then moves each kind of team-owned row to another owner
/// as the runtime role and the migrator, pinned to a manager of both owners and to nobody, and makes an ordinary change
/// to each. A second database runs it up and back down.
/// </summary>
[Trait("Category", "Integration")]
public class RefuseTeamRowOwnerChangesTests(RefuseTeamRowOwnerChangesFixture fixture) : IClassFixture<RefuseTeamRowOwnerChangesFixture>
{
    /// <summary>
    /// Two teams one subject manages. The first has groups Birch and Oak, a site and a staff member in Birch, a rule,
    /// and the manager a personal rule; the second has a group Elm and a staff member.
    /// </summary>
    private sealed record Estate(
        Guid Manager, Guid Team, Guid OtherTeam, Guid Birch, Guid Oak, Guid Elm, Guid Person, Guid Place, Guid OtherStaffMember,
        Guid TeamRule, Guid OwnRule);

    private async Task<Estate> EstateAsync()
    {
        var manager = await fixture.NewSubjectAsync();
        var team = await fixture.NewTeamAsync();
        var otherTeam = await fixture.NewTeamAsync();
        await fixture.NewMemberAsync(team, manager, "manager");
        await fixture.NewMemberAsync(otherTeam, manager, "manager");
        var staffMember = await fixture.NewMemberAsync(team, await fixture.NewSubjectAsync(), "staff");
        var birch = await fixture.NewGroupAsync(team, "Birch");
        var oak = await fixture.NewGroupAsync(team, "Oak");
        var elm = await fixture.NewGroupAsync(otherTeam, "Elm");
        var person = await fixture.NewPersonAsync(birch, await fixture.NewSiteAsync());
        var place = await fixture.NewStaffPlaceAsync(team, birch, staffMember);
        var otherStaffMember = await fixture.NewMemberAsync(otherTeam, await fixture.NewSubjectAsync(), "staff");
        var teamRule = await NewRuleAsync(manager, "NULL", $"'{team}'");
        var ownRule = await NewRuleAsync(manager, $"'{manager}'", "NULL");
        return new Estate(manager, team, otherTeam, birch, oak, elm, person, place, otherStaffMember, teamRule, ownRule);
    }

    /// <summary>A rule written as the migrator pinned to <paramref name="manager"/>, since no context without a subject reads or writes one.</summary>
    private async Task<Guid> NewRuleAsync(Guid manager, string subjectId, string teamId)
    {
        var rule = Guid.CreateVersion7();
        await TeamTablesFixture.ExecuteAsync(fixture.Migrator, manager, $"""
            INSERT INTO flag_rules (id, subject_id, team_id, dataset, field, comparison, value, level)
            VALUES ('{rule}', {subjectId}, {teamId}, 'glucose', 'time_in_range', 'below', 4, 'warn')
            """);
        return rule;
    }

    /// <summary>
    /// The table and row of each move, the change of owner, and an ordinary change to the same row. A staff place moves
    /// to another team with a staff member of that team, so the place stays in one team and only its owners change.
    /// </summary>
    private static (string Table, Guid Row, string Move, string Ordinary) MoveOf(string move, Estate estate) => move switch
    {
        "group to another team" => ("team_groups", estate.Birch, $"team_id = '{estate.OtherTeam}'", "name = 'Renamed'"),
        "person to another team's group" => ("team_group_people", estate.Person, $"team_group_id = '{estate.Elm}'", "sys_created_at = now()"),
        "staff place to another group of its team" => ("team_group_staff", estate.Place, $"team_group_id = '{estate.Oak}'", "sys_created_at = now()"),
        "staff place to another team" =>
            ("team_group_staff", estate.Place,
                $"team_group_id = '{estate.Elm}', team_id = '{estate.OtherTeam}', team_member_id = '{estate.OtherStaffMember}'", "team_id = team_id"),
        "team rule to another team" => ("flag_rules", estate.TeamRule, $"team_id = '{estate.OtherTeam}'", "value = 9, level = 'hazard'"),
        "team rule to its manager" => ("flag_rules", estate.TeamRule, $"team_id = NULL, subject_id = '{estate.Manager}'", "value = 9"),
        "personal rule to a team" => ("flag_rules", estate.OwnRule, $"subject_id = NULL, team_id = '{estate.Team}'", "value = 9"),
        _ => throw new ArgumentOutOfRangeException(nameof(move), move, null),
    };

    [Theory]
    [InlineData("group to another team")]
    [InlineData("person to another team's group")]
    [InlineData("staff place to another group of its team")]
    [InlineData("staff place to another team")]
    [InlineData("team rule to another team")]
    [InlineData("team rule to its manager")]
    [InlineData("personal rule to a team")]
    public async Task Moving_a_row_to_another_owner_is_refused_for_every_role_and_an_ordinary_change_is_not(string move)
    {
        var estate = await EstateAsync();
        var (table, row, change, ordinary) = MoveOf(move, estate);
        var before = await RowAsync(estate, table, row);
        var pins = table == "flag_rules" ? new Guid?[] { estate.Manager } : [estate.Manager, null];

        foreach (var connection in new[] { fixture.App, fixture.Migrator })
        {
            foreach (var pin in pins)
            {
                (await TeamTablesFixture.FailureOf(() => TeamTablesFixture.ExecuteAsync(
                    connection, pin, $"UPDATE {table} SET {change} WHERE id = '{row}'")))
                    .Should().Be((PostgresErrorCodes.CheckViolation, $"The owner of a row of {table} cannot change"), $"the {(connection == fixture.App ? "runtime role" : "migrator")} pinned to {pin?.ToString() ?? "nobody"} moves it");
                (await RowAsync(estate, table, row)).Should().Be(before);
            }
        }

        foreach (var connection in new[] { fixture.App, fixture.Migrator })
            foreach (var pin in pins)
                (await TeamTablesFixture.ExecuteAsync(connection, pin, $"UPDATE {table} SET {ordinary} WHERE id = '{row}'")).Should().Be(1);
    }

    [Fact]
    public async Task Up_adds_a_trigger_per_table_and_Down_drops_them_and_their_function()
    {
        const string triggers = "SELECT count(*) FROM pg_trigger WHERE tgname = 'owner_fixed'";
        (await TeamTablesFixture.CountAsync(fixture.Migrator, null, triggers)).Should().Be(4);
        (await TeamTablesFixture.CountAsync(fixture.DownMigrator, null, triggers)).Should().Be(0);
        (await TeamTablesFixture.CountAsync(fixture.DownMigrator, null, "SELECT count(*) FROM pg_proc WHERE proname = 'refuse_owner_change'"))
            .Should().Be(0);
    }

    /// <summary>The row, whole, as the migrator pinned to the manager of both teams reads it, to compare before and after a write.</summary>
    private async Task<string> RowAsync(Estate estate, string table, Guid row)
    {
        await using var conn = await TeamTablesFixture.OpenPinnedAsync(fixture.Migrator, estate.Manager);
        return await conn.ScalarAsync<string>($"SELECT row_to_json(t)::text FROM {table} t WHERE id = '{row}'");
    }
}
