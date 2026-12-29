using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Controllers.V4.Identity;
using Nocturne.API.Extensions;
using Nocturne.API.Middleware;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Identity;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Services.Identity;

/// <summary>
/// The pause of a member who has access through a team: only an owner sets it, and no change of the team gives the
/// person access again, not even one that takes the membership the pause is on.
/// </summary>
public partial class TeamAccessEndPostgresTests
{
    private static CallerStanding Standing(Guid subject) =>
        new(subject, new FakeTimeProvider(new DateTimeOffset(Now)), _ => true);

    private async Task<MemberPauseOutcome> PauseAsync(Site site, Guid subject, Guid? by, bool paused = true) =>
        await Tenants(site, by ?? site.Owner).SetMemberPausedAsync(
            site.Tenant, (await Members(site.Tenant).FindMemberAsync(site.Tenant, subject, Ct))!.Id, paused, allows: null,
            by is { } caller ? Standing(caller) : null, Ct);

    private Task<bool> HasAccessAsync(Site site, Guid subject) => Members(site.Tenant).IsMemberAsync(site.Tenant, subject, Now, Ct);

    private async Task<List<string>> StopsNamedAsync(Site site, Guid subject) =>
        await ReadAsync($"SELECT coalesce(created_by_subject_id::text, 'nobody') FROM team_site_blocks WHERE tenant_id = '{site.Tenant}' AND subject_id = '{subject}'");

    private async Task<Guid> ManagerAsync(Site site)
    {
        var admin = (await Members(site.Tenant).FindRoleIdBySlugAsync(site.Tenant, RoleSeeds.Admin, Ct))!.Value;
        var manager = await NewSubjectAsync("manager");
        (await Members(site.Tenant).AddMemberAsync(
            new NewTenantMember(site.Tenant, manager, [admin]) { How = MembershipJoinHow.Direct, By = null }, Ct)).Should().BeTrue();
        return manager;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Only_an_owner_pauses_and_resumes_a_person_who_has_access_through_a_team(bool alsoDirect)
    {
        var (site, team, _, staff) = await SiteAndTeamAsync($"pause-owner-only-{alsoDirect}");
        if (alsoDirect)
            await DirectMemberAsync(site, staff, endsAt: null);
        await JoinStaffAsync(team, staff);
        var manager = await ManagerAsync(site);

        (await PauseAsync(site, staff, manager)).Should().Be(MemberPauseOutcome.OwnerOnly);
        (await HasAccessAsync(site, staff)).Should().BeTrue();

        (await PauseAsync(site, staff, site.Owner)).Should().Be(MemberPauseOutcome.Done);
        (await HasAccessAsync(site, staff)).Should().BeFalse();
        (await PauseAsync(site, staff, manager, paused: false)).Should().Be(MemberPauseOutcome.OwnerOnly);
        (await HasAccessAsync(site, staff)).Should().BeFalse();

        (await PauseAsync(site, staff, site.Owner, paused: false)).Should().Be(MemberPauseOutcome.Done);
        (await HasAccessAsync(site, staff)).Should().BeTrue();
    }

    [Fact]
    public async Task The_owner_only_refusal_names_its_code()
    {
        var (site, _, _, staff) = await StaffWithReasonAsync("pause-code");
        var manager = await ManagerAsync(site);
        var controller = MemberActions(
            site,
            new AuthContext { IsAuthenticated = true, SubjectId = manager, TenantId = site.Tenant },
            new GrantCeiling(RoleSeeds.Permissions[RoleSeeds.Admin].ToHashSet(), null, HistoryClamped: false));
        (await RequestMembership.ReadAsync(Members(site.Tenant), manager, site.Tenant, Now, Ct)).Item1.StoreOn(controller.HttpContext);
        var member = (await Members(site.Tenant).FindMemberAsync(site.Tenant, staff, Ct))!;

        var problem = (await controller.PauseMember(member.Id, Ct)).Should().BeOfType<ObjectResult>().Subject;

        problem.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        problem.Value.Should().BeOfType<ProblemDetails>().Which.Extensions.Should().ContainKey("code")
            .WhoseValue.Should().Be(MemberPauseProblemCodes.OwnerOnly);
    }

    [Theory]
    [InlineData(Path.Stop)]
    [InlineData(Path.DeleteTeam)]
    [InlineData(Path.RemoveStaff)]
    public async Task A_paused_person_who_loses_their_last_team_gets_a_stop_that_names_who_paused_them(Path path)
    {
        var (site, team, _, staff) = await StaffWithReasonAsync($"pause-last-{path}");
        (await PauseAsync(site, staff, site.Owner)).Should().Be(MemberPauseOutcome.Done);

        await EndAsync(path, site, team, staff);

        (await Members(site.Tenant).FindMemberAsync(site.Tenant, staff, Ct)).Should().BeNull("the membership goes with its last reason");
        (await StopsNamedAsync(site, staff)).Should().Equal(site.Owner.ToString());
        (await RowsAsync(site.Tenant, staff)).Should().ContainSingle(r => r.EventType == AuthAuditEventType.TeamStaffBlocked);

        var again = await TeamAsync("Again");
        await FollowAsync(again, site);
        await JoinStaffAsync(again, staff);
        (await HasAccessAsync(site, staff)).Should().BeFalse("a team that adds them again gives no access");
        await ReconcileAsync();
        (await HasAccessAsync(site, staff)).Should().BeFalse("nor does the startup check");

        (await UnblockAsync(site, site.Owner, staff)).Should().Be(OwnerDecision.Decided);
        (await HasAccessAsync(site, staff)).Should().BeTrue("an owner who removes the stop lets them in, not paused");
    }

    [Theory]
    [InlineData(Path.Stop)]
    [InlineData(Path.DeleteTeam)]
    [InlineData(Path.RemoveStaff)]
    public async Task A_person_who_is_not_paused_gets_no_stop_when_their_last_team_goes(Path path)
    {
        var (site, team, _, staff) = await StaffWithReasonAsync($"resumed-last-{path}");
        await PauseAsync(site, staff, site.Owner);
        await PauseAsync(site, staff, site.Owner, paused: false);

        await EndAsync(path, site, team, staff);

        (await StopsNamedAsync(site, staff)).Should().BeEmpty();
    }

    [Fact]
    public async Task The_last_of_two_teams_to_go_leaves_one_stop()
    {
        var (site, first, _, second, _, staff) = await StaffOfTwoTeamsAsync("pause-two", TeamStaffRule.TeamDecides);
        await PauseAsync(site, staff, site.Owner);

        await EndAsync(Path.RemoveStaff, site, first, staff);

        (await HasAccessAsync(site, staff)).Should().BeFalse("the pause outlasts the team that went");
        (await StopsNamedAsync(site, staff)).Should().BeEmpty("the membership, and the pause on it, is still there");

        await EndAsync(Path.Stop, site, second, staff);

        (await StopsNamedAsync(site, staff)).Should().Equal(site.Owner.ToString());
    }

    [Fact]
    public async Task An_owner_who_stops_a_paused_person_leaves_one_stop()
    {
        var (site, _, _, staff) = await StaffWithReasonAsync("pause-block");
        await PauseAsync(site, staff, site.Owner);

        (await BlockAsync(site, site.Owner, staff)).Should().Be(OwnerDecision.Decided);

        (await StopsNamedAsync(site, staff)).Should().ContainSingle();
        (await AddDirectlyAsync(site, staff)).Should().BeTrue();
        (await HasAccessAsync(site, staff)).Should().BeFalse("the stricter step does not undo the pause");
        (await Members(site.Tenant).FindMemberAsync(site.Tenant, staff, Ct))!.Pause.Should().Be(new MembershipPause(Now, site.Owner));
    }

    [Fact]
    public async Task A_stop_names_no_one_when_the_platform_paused_the_person_or_the_account_that_did_is_held()
    {
        var (site, team, _, staff) = await StaffWithReasonAsync("pause-nobody");
        await PauseAsync(site, staff, by: null);
        await EndAsync(Path.RemoveStaff, site, team, staff);
        (await StopsNamedAsync(site, staff)).Should().Equal("nobody");

        var (held, heldTeam, _, heldStaff) = await StaffWithReasonAsync("pause-held");
        await PauseAsync(held, heldStaff, held.Owner);
        await using var deletion = Context(Guid.Empty, null);
        await using var transaction = await deletion.Database.BeginTransactionAsync(Ct);
        await deletion.LockSubjectRowAsync(held.Owner, Ct);

        await EndAsync(Path.RemoveStaff, held, heldTeam, heldStaff).WaitAsync(Eventually.DefaultPatience);

        (await StopsNamedAsync(held, heldStaff)).Should().Equal("nobody");
        await transaction.RollbackAsync(Ct);
    }

    [Fact]
    public async Task Removing_the_direct_access_of_a_paused_person_whom_a_team_also_lets_in_leaves_them_paused()
    {
        var (site, team, _, staff) = await SiteAndTeamAsync("pause-direct-removed");
        await DirectMemberAsync(site, staff, endsAt: null);
        await JoinStaffAsync(team, staff);
        await PauseAsync(site, staff, site.Owner);

        (await Tenants(site, site.Owner).RemoveMemberAsync(site.Tenant, staff, allows: null, Standing(site.Owner), Ct)).Ok.Should().BeTrue();

        (await KindsAsync(site, staff)).Should().ContainSingle();
        (await HasAccessAsync(site, staff)).Should().BeFalse();
        (await PauseAsync(site, staff, site.Owner, paused: false)).Should().Be(MemberPauseOutcome.Done);
        (await HasAccessAsync(site, staff)).Should().BeTrue();
    }

    [Fact]
    public async Task A_team_that_adds_a_paused_member_leaves_them_paused_and_so_does_an_invite()
    {
        var (site, team, _, staff) = await SiteAndTeamAsync("pause-added");
        await DirectMemberAsync(site, staff, endsAt: null);
        await PauseAsync(site, staff, site.Owner);

        await JoinStaffAsync(team, staff);

        (await KindsAsync(site, staff)).Should().HaveCount(2);
        (await HasAccessAsync(site, staff)).Should().BeFalse();

        var (other, otherTeam, _, teamOnly) = await StaffWithReasonAsync("pause-invited");
        await PauseAsync(other, teamOnly, other.Owner);
        (await Tenants(other, other.Owner).AddMemberAsync(other.Tenant, teamOnly, [other.ViewerRole], Standing(other.Owner), ct: Ct))
            .Should().BeTrue();
        await EndAsync(Path.RemoveStaff, other, otherTeam, teamOnly);

        (await KindsAsync(other, teamOnly)).Should().ContainSingle();
        (await HasAccessAsync(other, teamOnly)).Should().BeFalse();
        (await StopsNamedAsync(other, teamOnly)).Should().BeEmpty("the direct access keeps the membership");
    }

    private Task<bool> AddDirectlyAsync(Site site, Guid subject) =>
        Tenants(site, site.Owner).AddMemberAsync(site.Tenant, subject, [site.ViewerRole], Standing(site.Owner), ct: Ct);

    [Fact]
    public async Task A_paused_person_who_leaves_the_team_and_then_joins_directly_is_still_paused_until_the_resume()
    {
        var (site, team, _, staff) = await StaffWithReasonAsync("pause-leave");
        await PauseAsync(site, staff, site.Owner);
        (await Service(Guid.Empty, staff).RemoveStaffAsync(team.Id, staff, staff, Ct)).Should().BeTrue();

        (await Invites(site, staff).AcceptInviteAsync(await InviteAsync(site, site.ViewerRole), staff, site.Tenant)).Success.Should().BeTrue();

        (await HasAccessAsync(site, staff)).Should().BeFalse();
        (await Members(site.Tenant).FindMemberAsync(site.Tenant, staff, Ct))!.Pause.Should().Be(new MembershipPause(Now, site.Owner));

        (await PauseAsync(site, staff, site.Owner, paused: false)).Should().Be(MemberPauseOutcome.Done);
        (await HasAccessAsync(site, staff)).Should().BeTrue();
        (await Tenants(site, site.Owner).RemoveMemberAsync(site.Tenant, staff, allows: null, Standing(site.Owner), Ct)).Ok.Should().BeTrue();
        (await AddDirectlyAsync(site, staff)).Should().BeTrue();
        (await HasAccessAsync(site, staff)).Should().BeTrue("the stop gave the pause to the membership, which was resumed");
    }

    [Fact]
    public async Task An_invite_to_be_an_owner_is_refused_to_a_paused_person_and_keeps_its_use()
    {
        var (site, _, _, staff) = await StaffWithReasonAsync("pause-owner-invite");
        await PauseAsync(site, staff, site.Owner);
        var token = await InviteAsync(site, await OwnerRoleAsync(site));

        var refused = await Invites(site, staff).AcceptInviteAsync(token, staff, site.Tenant);

        refused.Success.Should().BeFalse();
        refused.ErrorCode.Should().Be(PausedOwnerException.Code);
        await PauseAsync(site, staff, site.Owner, paused: false);
        (await Invites(site, staff).AcceptInviteAsync(token, staff, site.Tenant)).Success.Should().BeTrue();
    }

    [Fact]
    public async Task An_owners_own_stop_does_not_pause_a_direct_membership()
    {
        var (site, _, _, staff) = await StaffWithReasonAsync("stop-then-direct");
        (await BlockAsync(site, site.Owner, staff)).Should().Be(OwnerDecision.Decided);

        (await AddDirectlyAsync(site, staff)).Should().BeTrue();

        (await HasAccessAsync(site, staff)).Should().BeTrue();
    }

    [Theory]
    [InlineData(Path.Stop)]
    [InlineData(Path.DeleteTeam)]
    public async Task An_end_that_meets_a_person_who_joined_while_it_waited_runs_again_and_ends_them_too(Path path)
    {
        var (site, team, access, staff) = await SiteAndTeamAsync($"pause-race-{path}");
        var token = await StaffInviteAsync(team, new TeamStaffNarrowing(null, false, null));
        await using var holder = Context(Guid.Empty, null);
        await using var held = await holder.Database.BeginTransactionAsync(Ct);
        await holder.LockTeamManagersAsync(team.Id, Ct);

        var join = Service(Guid.Empty, staff).JoinStaffAsync(token, staff, Ct);
        await PostgresLockWaits.UntilWaitingAsync(database.AppConnectionString, 1, join);
        var end = EndAsync(path, site, team, staff);
        await PostgresLockWaits.UntilWaitingAsync(database.AppConnectionString, 2, join, end);
        await held.RollbackAsync(Ct);
        await Task.WhenAll(join, end).WaitAsync(Eventually.DefaultPatience);

        (await KindsAsync(site, staff)).Should().BeEmpty();
        (await AccessExistsAsync(access)).Should().BeFalse();
    }
}
