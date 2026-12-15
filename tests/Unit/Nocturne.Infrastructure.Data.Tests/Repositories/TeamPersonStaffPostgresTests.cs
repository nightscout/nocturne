using FluentAssertions;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Identity;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

/// <summary>
/// Which of a team's staff see one site the team follows, as a manager reads it through
/// <see cref="TeamRepository.GetPersonStaffAsync"/> on PostgreSQL as the runtime role. A site's stop and an
/// owner's decline read as a cannot with no reason, like any other cause on the site's side.
/// </summary>
[Trait("Category", "Integration")]
public class TeamPersonStaffPostgresTests(TeamPersonStaffPostgresTests.Database database)
    : IClassFixture<TeamPersonStaffPostgresTests.Database>
{
    public sealed class Database() : MigratedDatabase("team_person_staff");

    private sealed record Site(Guid Id, IReadOnlyDictionary<string, Guid> Roles);

    private sealed record Staff(Guid Id, string Name);

    private static readonly DateTime Now = WholeMicroseconds(DateTime.UtcNow);

    private static readonly TeamStaffNarrowing Everything = new(null, false, null);

    private static DateTime WholeMicroseconds(DateTime instant) =>
        new(instant.Ticks - instant.Ticks % TimeSpan.TicksPerMicrosecond, DateTimeKind.Utc);

    private NocturneDbContext Context(IAuditContext? actor = null) =>
        TestContexts.Context(database.AppConnectionString, Guid.Empty, npgsql: TestContexts.RetryingBriefly).ActingAs(actor);

    private SuppliedContextFactory Contexts(Guid? actor = null) =>
        new(() => Context(actor is { } id ? new TestAuditActor { SubjectId = id } : null));

    private TeamRepository Teams(Guid? actor = null) => new(Contexts(actor));

    private TenantMembershipRepository Members() => new(Contexts(), AccountLinkRoutes.Off);

    private SubjectRepository Subjects() => new(Contexts(), AccountLinkRoutes.Off, time: TimeProvider.System);

    private async Task<Staff> NewSubjectAsync(string name)
    {
        var unique = $"{name}-{Guid.NewGuid():N}";
        return new Staff(await Subjects().CreateAsync(new NewSubject(unique), default), unique);
    }

    private async Task<Site> NewSiteAsync()
    {
        var tenant = Guid.NewGuid();
        await using (var conn = new NpgsqlConnection(database.MigratorConnectionString))
        {
            await conn.OpenAsync();
            await conn.SeedTenantAsync(tenant, $"team-person-staff-{tenant:N}", "Site");
        }

        await Members().SeedRolesAsync(tenant, default);
        return new Site(tenant, (await Members().ListRolesAsync(tenant, default)).ToDictionary(r => r.Slug, r => r.Id));
    }

    private async Task OwnerOfAsync(Site site, Guid subject)
    {
        var owner = (await Members().FindRoleIdBySlugAsync(site.Id, RoleSeeds.Owner, default))!.Value;
        (await Members().AddMemberAsync(
            new NewTenantMember(site.Id, subject, [owner]) { How = MembershipJoinHow.Direct, By = null }, default)).Should().BeTrue();
    }

    private async Task<(Guid Team, Guid Manager)> TeamAsync()
    {
        var manager = (await NewSubjectAsync("manager")).Id;
        return ((await Teams(manager).CreateAsync(manager, "Camp", default)).Id, manager);
    }

    private async Task<string> AccessLinkAsync(Guid team, Guid manager)
    {
        var token = Guid.NewGuid().ToString("N");
        (await Teams(manager).CreateAccessLinkAsync(team, manager, new NewTeamAccessLink(
            token, null, Now.AddDays(1), null, new TeamAccessSuggestion(RoleSeeds.Caretaker, false, null)), default)).Should().NotBeNull();
        return token;
    }

    /// <summary>Gives the team access to a new site, as a new owner of it.</summary>
    private async Task<(Site Site, Guid Owner)> FollowAsync(
        Guid team, Guid manager, string staffRule = TeamStaffRule.TeamDecides, DateTime? accessEndsAt = null)
    {
        var site = await NewSiteAsync();
        var owner = (await NewSubjectAsync("owner")).Id;
        await OwnerOfAsync(site, owner);
        (await TeamWrites.ApproveAccessAsync(
            Contexts(owner),
            await AccessLinkAsync(team, manager),
            new TeamAccessApproverCredential(owner, AuthType.SessionCookie, new HashSet<string>(), false),
            new TeamAccessGrant(site.Id, [site.Roles[RoleSeeds.Viewer]], false, accessEndsAt, staffRule),
            Now)).Refusal.Should().BeNull();
        return (site, owner);
    }

    private async Task<string> StaffInviteAsync(Guid team, Guid manager, TeamStaffNarrowing narrowing)
    {
        var token = Guid.NewGuid().ToString("N");
        (await Teams(manager).CreateStaffInviteAsync(
            team, manager, new NewTeamStaffInvite(token, "Night shift", Now.AddDays(1), null, narrowing), default)).Should().NotBeNull();
        return token;
    }

    private async Task<Staff> JoinStaffAsync(Guid team, Guid manager, string name = "staff", TeamStaffNarrowing? narrowing = null)
    {
        var staff = await NewSubjectAsync(name);
        var token = await StaffInviteAsync(team, manager, narrowing ?? Everything);
        (await TeamWrites.JoinStaffAsync(Contexts(staff.Id), token, staff.Id, Now)).Refusal.Should().BeNull();
        return staff;
    }

    private Task<TeamPersonStaffList?> ReadAsync(Guid team, Guid caller, Guid tenant, DateTime? at = null) =>
        Teams(caller).GetPersonStaffAsync(team, caller, tenant, at ?? Now, default);

    private static TeamPersonStaff Row(Staff staff, string state, string? reason = null) =>
        new(staff.Id, staff.Name, state, reason);

    [Fact]
    public async Task A_manager_reads_the_site_with_its_staff()
    {
        var (team, manager) = await TeamAsync();
        var (site, _) = await FollowAsync(team, manager);
        var staff = await JoinStaffAsync(team, manager);

        var list = await ReadAsync(team, manager, site.Id);

        list.Should().NotBeNull();
        list!.TenantId.Should().Be(site.Id);
        list.DisplayName.Should().Be("Site");
        list.Staff.Should().Equal(Row(staff, TeamPersonStaffState.Sees));
    }

    [Fact]
    public async Task A_staff_member_and_a_non_member_read_nothing()
    {
        var (team, manager) = await TeamAsync();
        var (site, _) = await FollowAsync(team, manager);
        var staff = await JoinStaffAsync(team, manager);
        var stranger = await NewSubjectAsync("stranger");

        (await ReadAsync(team, staff.Id, site.Id)).Should().BeNull();
        (await ReadAsync(team, stranger.Id, site.Id)).Should().BeNull();
    }

    [Fact]
    public async Task A_site_the_team_does_not_follow_reads_nothing()
    {
        var (team, manager) = await TeamAsync();
        await JoinStaffAsync(team, manager);
        var (other, otherManager) = await TeamAsync();
        var (theirs, _) = await FollowAsync(other, otherManager);
        var unfollowed = await NewSiteAsync();

        (await ReadAsync(team, manager, theirs.Id)).Should().BeNull();
        (await ReadAsync(team, manager, unfollowed.Id)).Should().BeNull();
    }

    [Fact]
    public async Task A_staff_member_waits_where_the_owners_approve_each_one()
    {
        var (team, manager) = await TeamAsync();
        var (site, _) = await FollowAsync(team, manager, TeamStaffRule.OwnerApproves);
        var staff = await JoinStaffAsync(team, manager);

        (await ReadAsync(team, manager, site.Id))!.Staff.Should().Equal(Row(staff, TeamPersonStaffState.Waits));
    }

    [Fact]
    public async Task A_staff_member_outside_every_group_of_the_site_cannot_see_it_because_of_the_group()
    {
        var (team, manager) = await TeamAsync();
        var (site, _) = await FollowAsync(team, manager);
        var inGroup = await JoinStaffAsync(team, manager, "in");
        var outside = await JoinStaffAsync(team, manager, "out");
        var group = (await Teams(manager).CreateGroupAsync(team, manager, "Ward", default)).GroupId!.Value;
        (await TeamWrites.AddGroupPersonAsync(Contexts(manager), team, manager, group, site.Id, Now)).Should().Be(TeamGroupChange.Changed);
        (await TeamWrites.AddGroupStaffAsync(Contexts(manager), team, manager, group, inGroup.Id, Now)).Should().Be(TeamGroupChange.Changed);
        (await TeamWrites.SetStaffReachAsync(Contexts(manager), team, manager, TeamStaffReach.TheirGroups, Now))
            .Should().Be(TeamGroupChange.Changed);

        (await ReadAsync(team, manager, site.Id))!.Staff.Should().Equal(
            Row(inGroup, TeamPersonStaffState.Sees),
            Row(outside, TeamPersonStaffState.Cannot, TeamPersonStaffReason.NotInGroup));
    }

    [Fact]
    public async Task A_staff_member_whose_end_has_passed_cannot_see_the_site_because_it_ended()
    {
        var (team, manager) = await TeamAsync();
        var (site, _) = await FollowAsync(team, manager);
        var staff = await JoinStaffAsync(team, manager, narrowing: Everything with { EndsAt = Now.AddDays(1) });

        (await ReadAsync(team, manager, site.Id, Now.AddDays(2)))!.Staff.Should().Equal(
            Row(staff, TeamPersonStaffState.Cannot, TeamPersonStaffReason.Ended));
    }

    [Fact]
    public async Task No_staff_member_sees_the_site_once_the_team_access_to_it_has_ended()
    {
        var (team, manager) = await TeamAsync();
        var (site, _) = await FollowAsync(team, manager, accessEndsAt: Now.AddDays(1));
        var staff = await JoinStaffAsync(team, manager, narrowing: Everything);

        (await ReadAsync(team, manager, site.Id, Now))!.Staff.Should().Equal(Row(staff, TeamPersonStaffState.Sees));
        (await ReadAsync(team, manager, site.Id, Now.AddDays(2)))!.Staff.Should().Equal(
            Row(staff, TeamPersonStaffState.Cannot, TeamPersonStaffReason.Ended));
    }

    [Fact]
    public async Task A_staff_member_the_site_stopped_cannot_see_it_and_nothing_says_why()
    {
        var (team, manager) = await TeamAsync();
        var (site, owner) = await FollowAsync(team, manager);
        var staff = await JoinStaffAsync(team, manager);
        (await TeamWrites.BlockStaffAsync(Contexts(owner), site.Id, owner, staff.Id, Now)).Should().Be(OwnerDecision.Decided);

        var list = await ReadAsync(team, manager, site.Id);

        list.Should().BeEquivalentTo(
            new TeamPersonStaffList(site.Id, "Site", [Row(staff, TeamPersonStaffState.Cannot)]),
            options => options.ComparingRecordsByMembers().WithStrictOrdering());
    }

    [Fact]
    public async Task A_staff_member_an_owner_declined_cannot_see_it_and_nothing_says_why()
    {
        var (team, manager) = await TeamAsync();
        var (site, owner) = await FollowAsync(team, manager, TeamStaffRule.OwnerApproves);
        var staff = await JoinStaffAsync(team, manager);
        (await TeamWrites.DecideStaffAsync(Contexts(owner), site.Id, team, owner, staff.Id, TeamSiteStaffStatus.Declined, Now))
            .Should().Be(OwnerDecision.Decided);

        var list = await ReadAsync(team, manager, site.Id);

        list.Should().BeEquivalentTo(
            new TeamPersonStaffList(site.Id, "Site", [Row(staff, TeamPersonStaffState.Cannot)]),
            options => options.ComparingRecordsByMembers().WithStrictOrdering());
    }

    [Fact]
    public async Task The_staff_who_see_come_first_then_those_who_wait_then_those_who_cannot_each_by_name_ignoring_case()
    {
        var (team, manager) = await TeamAsync();
        var (site, owner) = await FollowAsync(team, manager, TeamStaffRule.OwnerApproves);
        var bob = await JoinStaffAsync(team, manager, "Bob");
        var amy = await JoinStaffAsync(team, manager, "amy");
        var zed = await JoinStaffAsync(team, manager, "Zed");
        var carl = await JoinStaffAsync(team, manager, "carl");
        var dan = await JoinStaffAsync(team, manager, "dan", Everything with { EndsAt = Now.AddDays(1) });
        var ann = await JoinStaffAsync(team, manager, "Ann");
        foreach (var approved in new[] { bob, amy })
            (await TeamWrites.DecideStaffAsync(Contexts(owner), site.Id, team, owner, approved.Id, TeamSiteStaffStatus.Approved, Now))
                .Should().Be(OwnerDecision.Decided);
        (await TeamWrites.DecideStaffAsync(Contexts(owner), site.Id, team, owner, ann.Id, TeamSiteStaffStatus.Declined, Now))
            .Should().Be(OwnerDecision.Decided);

        (await ReadAsync(team, manager, site.Id, Now.AddDays(2)))!.Staff.Should().Equal(
            Row(amy, TeamPersonStaffState.Sees),
            Row(bob, TeamPersonStaffState.Sees),
            Row(carl, TeamPersonStaffState.Waits),
            Row(zed, TeamPersonStaffState.Waits),
            Row(ann, TeamPersonStaffState.Cannot),
            Row(dan, TeamPersonStaffState.Cannot, TeamPersonStaffReason.Ended));
    }
}
