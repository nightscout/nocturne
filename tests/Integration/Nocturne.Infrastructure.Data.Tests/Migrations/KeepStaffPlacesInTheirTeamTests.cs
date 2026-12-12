using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Migrations;

public class KeepStaffPlacesInTheirTeamFixture()
    : TeamTablesFixture("20261211212624_NarrowPinnedTeamWrites", "keep_staff_places")
{
    /// <summary>A place written before the migration whose team is its group's.</summary>
    internal Guid KeptPlace { get; private set; }

    /// <summary>A place written before the migration whose team is not its group's.</summary>
    internal Guid StrayPlace { get; private set; }

    protected override async Task SeedBeforeMigrationAsync()
    {
        var team = await NewTeamAsync();
        var member = await NewMemberAsync(team, await NewSubjectAsync(), "staff");
        KeptPlace = await NewStaffPlaceAsync(team, await NewGroupAsync(team, "Birch"), member);
        StrayPlace = await NewStaffPlaceAsync(await NewTeamAsync(), await NewGroupAsync(team, "Oak"), member);
    }
}

/// <summary>
/// Runs <c>KeepStaffPlacesInTheirTeam</c> on a real PostgreSQL over a place written before it, then writes staff places whose team is not their group's
/// or their staff member's, as the runtime role and the migrator, pinned to a manager, to a staff member and to nobody.
/// A second database runs it up and back down.
/// </summary>
[Trait("Category", "Integration")]
public class KeepStaffPlacesInTheirTeamTests(KeepStaffPlacesInTheirTeamFixture fixture) : IClassFixture<KeepStaffPlacesInTheirTeamFixture>
{
    /// <summary>
    /// A team with a manager, a staff member in its group Birch and not in its group Oak, and a second team the staff
    /// member manages, with a group and a staff member of its own.
    /// </summary>
    private sealed record Camp(
        Guid Team, Guid Manager, Guid Staff, Guid StaffMember, Guid Birch, Guid Oak,
        Guid OtherTeam, Guid OtherGroup, Guid OtherStaffMember);

    private async Task<Camp> CampAsync()
    {
        var team = await fixture.NewTeamAsync();
        var manager = await fixture.NewSubjectAsync();
        var staff = await fixture.NewSubjectAsync();
        await fixture.NewMemberAsync(team, manager, "manager");
        var staffMember = await fixture.NewMemberAsync(team, staff, "staff");
        var birch = await fixture.NewGroupAsync(team, "Birch");
        var oak = await fixture.NewGroupAsync(team, "Oak");
        await fixture.NewPersonAsync(oak, await fixture.NewSiteAsync());
        await fixture.NewStaffPlaceAsync(team, birch, staffMember);

        var otherTeam = await fixture.NewTeamAsync();
        await fixture.NewMemberAsync(otherTeam, staff, "manager");
        var otherGroup = await fixture.NewGroupAsync(otherTeam, "Elm");
        var otherStaffMember = await fixture.NewMemberAsync(otherTeam, await fixture.NewSubjectAsync(), "staff");
        return new Camp(team, manager, staff, staffMember, birch, oak, otherTeam, otherGroup, otherStaffMember);
    }

    private static string Place(Guid id, Guid group, Guid team, Guid member) =>
        $"INSERT INTO team_group_staff (id, team_group_id, team_id, team_member_id) VALUES ('{id}', '{group}', '{team}', '{member}')";

    private static string Place(Guid group, Guid team, Guid member) => Place(Guid.CreateVersion7(), group, team, member);

    private static readonly (string, string) Refused =
        (PostgresErrorCodes.CheckViolation, "A staff place must be of its group's team and its staff member's team");

    private static Task<(string? State, string? Message)> FailureOf(string connection, Guid? subject, string sql) =>
        TeamTablesFixture.FailureOf(() => TeamTablesFixture.ExecuteAsync(connection, subject, sql));

    [Fact]
    public async Task A_staff_member_who_manages_another_team_cannot_place_themselves_in_their_own_teams_other_group()
    {
        var camp = await CampAsync();
        var oak = $"SELECT count(*) FROM team_group_people WHERE team_group_id = '{camp.Oak}'";
        (await TeamTablesFixture.CountAsync(fixture.App, camp.Staff, oak)).Should().Be(0, "they are not in Oak");

        (await FailureOf(fixture.App, camp.Staff, Place(camp.Oak, camp.OtherTeam, camp.StaffMember)))
            .Should().Be(Refused, "the place names the team they manage, but Oak is of the team they staff");

        foreach (var group in new[] { camp.Oak, camp.Birch })
            (await FailureOf(fixture.App, camp.Staff, Place(group, camp.OtherTeam, camp.OtherStaffMember)))
                .Should().Be(Refused, "the staff member is of the team they manage, but the group is not");

        (await FailureOf(fixture.App, camp.Staff, Place(camp.OtherGroup, camp.OtherTeam, camp.StaffMember)))
            .Should().Be(Refused, "their membership on the place is of the team they staff");

        (await TeamTablesFixture.CountAsync(fixture.App, camp.Staff, oak)).Should().Be(0);
        (await TeamTablesFixture.CountAsync(fixture.Migrator, null, $"""
            SELECT count(*) FROM team_group_staff WHERE team_group_id IN ('{camp.Oak}', '{camp.OtherGroup}')
            """)).Should().Be(0);
    }

    [Fact]
    public async Task Temporary_tables_named_like_the_team_tables_do_not_stand_in_for_them()
    {
        var camp = await CampAsync();
        await using var conn = await TeamTablesFixture.OpenPinnedAsync(fixture.App, camp.Staff);
        await conn.ExecuteAsync($"""
            CREATE TEMP TABLE team_groups (id uuid, team_id uuid);
            CREATE TEMP TABLE team_members (id uuid, team_id uuid);
            INSERT INTO pg_temp.team_groups VALUES ('{camp.Oak}', '{camp.OtherTeam}');
            INSERT INTO pg_temp.team_members VALUES ('{camp.StaffMember}', '{camp.OtherTeam}');
            """);
        (await conn.ScalarAsync<Guid>($"SELECT team_id FROM team_groups WHERE id = '{camp.Oak}'"))
            .Should().Be(camp.OtherTeam, "an unqualified name reads the temporary table on this connection");

        (await TeamTablesFixture.FailureOf(() => conn.ExecuteAsync(Place(camp.Oak, camp.OtherTeam, camp.StaffMember))))
            .Should().Be(Refused, "the trigger reads the real tables, where Oak and the membership are of the team they staff");
    }

    [Fact]
    public async Task Up_deletes_a_place_written_before_it_whose_team_is_not_its_groups()
    {
        (await NpgsqlTestCommands.QueryAsync(fixture.Migrator, $"""
            SELECT id FROM team_group_staff WHERE id IN ('{fixture.KeptPlace}', '{fixture.StrayPlace}')
            """, r => r.GetGuid(0))).Should().Equal(fixture.KeptPlace);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_place_whose_team_is_not_its_groups_or_its_staff_members_is_refused_with_no_subject_pinned(bool asMigrator)
    {
        var camp = await CampAsync();
        var connection = asMigrator ? fixture.Migrator : fixture.App;
        var newcomer = await fixture.NewMemberAsync(camp.Team, await fixture.NewSubjectAsync(), "staff");
        Task<(string? State, string? Message)> Refusal(string sql) => FailureOf(connection, null, sql);

        (await Refusal(Place(camp.Oak, camp.OtherTeam, camp.OtherStaffMember)))
            .Should().Be(Refused, "Oak is of the first team");
        (await Refusal(Place(camp.Oak, camp.Team, camp.OtherStaffMember)))
            .Should().Be(Refused, "the staff member is of the other team");
        (await Refusal(Place(camp.OtherGroup, camp.OtherTeam, newcomer)))
            .Should().Be(Refused, "the staff member is of the first team");

        var place = Guid.CreateVersion7();
        (await TeamTablesFixture.ExecuteAsync(connection, null, Place(place, camp.Oak, camp.Team, newcomer))).Should().Be(1);
        (await Refusal($"UPDATE team_group_staff SET team_member_id = '{camp.OtherStaffMember}' WHERE id = '{place}'"))
            .Should().Be(Refused, "the staff member it moves to is of the other team");
        (await TeamTablesFixture.CountAsync(fixture.Migrator, null, $"""
            SELECT count(*) FROM team_group_staff WHERE team_group_id IN ('{camp.Oak}', '{camp.OtherGroup}')
            """)).Should().Be(1);
    }

    [Fact]
    public async Task A_manager_places_their_staff_in_their_teams_groups_and_the_policy_still_refuses_another_team_first()
    {
        var camp = await CampAsync();
        var newcomer = await fixture.NewMemberAsync(camp.Team, await fixture.NewSubjectAsync(), "staff");

        (await TeamTablesFixture.ExecuteAsync(fixture.App, camp.Manager, Place(camp.Oak, camp.Team, newcomer))).Should().Be(1);
        (await TeamTablesFixture.RefusalOf(() => TeamTablesFixture.ExecuteAsync(
            fixture.App, camp.Manager, Place(camp.Birch, camp.OtherTeam, newcomer))))
            .Should().Be(PostgresErrorCodes.InsufficientPrivilege, "they do not manage the other team");
    }

    [Fact]
    public async Task Up_adds_the_trigger_and_Down_drops_it_and_its_function()
    {
        const string triggers = "SELECT count(*) FROM pg_trigger WHERE tgname = 'in_one_team'";
        const string functions = "SELECT count(*) FROM pg_proc WHERE proname = 'team_group_staff_in_one_team'";
        (await TeamTablesFixture.CountAsync(fixture.Migrator, null, triggers)).Should().Be(1);
        (await TeamTablesFixture.CountAsync(fixture.DownMigrator, null, triggers)).Should().Be(0);
        (await TeamTablesFixture.CountAsync(fixture.DownMigrator, null, functions)).Should().Be(0);
    }
}
