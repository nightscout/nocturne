using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Controllers.V4.Identity;
using Nocturne.API.Extensions;
using Nocturne.API.Middleware;
using Nocturne.API.Services.Auth;
using Nocturne.API.Services.Identity;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.Core.Contracts.Identity;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Identity;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Services.Identity;

/// <summary>
/// The member actions at a site whose members hold team reasons: what a direct reason that has ended
/// still counts for, and who stops a team's access without being an owner.
/// </summary>
public partial class TeamAccessEndPostgresTests
{
    private MemberInviteController MemberActions(Site site, AuthContext caller, GrantCeiling ceiling)
    {
        var http = new DefaultHttpContext { RequestServices = TestRequestServices.Build(clamped: ceiling.HistoryClamped) };
        http.Items["AuthContext"] = caller;
        http.Items["GrantedScopes"] = ceiling.Scopes;
        http.SetGrantCeiling(ceiling);
        return new MemberInviteController(
            Mock.Of<IMemberInviteService>(),
            Tenants(site, site.Owner),
            RolesThatMayBeGiven(),
            Mock.Of<ITenantMemberService>(),
            SettableTenantAccessor.Resolved(site.Tenant),
            Members(site.Tenant))
        {
            ControllerContext = new ControllerContext { HttpContext = http },
        };
    }

    /// <summary>
    /// A staff member whose own way in has ended and gave what the caller could not (full history, or a
    /// permission), and whose team reason in force gives less.
    /// </summary>
    private async Task<(Site Site, Guid Staff)> StaffWithLapsedDirectReasonAsync(bool fullHistory)
    {
        var site = await SiteAsync($"lapsed-above-{fullHistory}");
        var role = (await Members(site.Tenant).CreateRoleAsync(
            new NewTenantRole(
                site.Tenant, "Helper", $"helper-{Guid.NewGuid():N}", null,
                fullHistory ? [Scope.GlucoseRead] : [Scope.GlucoseRead, Scope.AuditManage], IsSystem: false),
            Ct)).Id;
        var staff = await NewSubjectAsync("staff");
        (await Members(site.Tenant).AddMemberAsync(
                new NewTenantMember(site.Tenant, staff, [role]) { How = MembershipJoinHow.Direct, By = null }, Ct))
            .Should().BeTrue();
        await LapseDirectReasonAsync(site, staff);

        var team = await TeamAsync("Clinic");
        await FollowAsync(team, site, Gives(site, [site.ViewerRole], limit: fullHistory));
        await JoinStaffAsync(team, staff);

        var member = (await Members(site.Tenant).FindMemberAsync(site.Tenant, staff, Ct))!;
        member.LimitTo24Hours.Should().Be(fullHistory);
        member.EffectivePermissions().Should().NotContain(Scope.AuditManage);
        return (site, staff);
    }

    [Theory]
    [InlineData("remove", false)]
    [InlineData("access-end", false)]
    [InlineData("remove", true)]
    [InlineData("access-end", true)]
    public async Task A_direct_reason_that_ended_above_the_caller_still_keeps_them_from_removing_the_member_or_moving_the_end(
        string action, bool fullHistory)
    {
        var (site, staff) = await StaffWithLapsedDirectReasonAsync(fullHistory);
        var controller = MemberActions(
            site,
            new AuthContext { IsAuthenticated = true, SubjectId = Guid.CreateVersion7(), TenantId = site.Tenant },
            new GrantCeiling(RoleSeeds.Permissions[RoleSeeds.Admin].ToHashSet(), null, HistoryClamped: fullHistory));
        var held = await KindsAsync(site, staff);

        var member = (await controller.GetMembers(Ct)).Should().BeOfType<OkObjectResult>().Subject.Value
            .Should().BeAssignableTo<List<TenantMemberDto>>().Subject.Single(m => m.SubjectId == staff);
        member.AboveCaller.Should().Be(fullHistory ? MemberAboveCaller.History : MemberAboveCaller.Permissions);

        var result = action == "remove"
            ? await controller.RemoveMember(staff, Ct)
            : await controller.SetMemberAccessEnd(
                member.Id, new SetMemberAccessEndRequest(new DateTimeOffset(Now.AddDays(5))),
                new FakeTimeProvider(new DateTimeOffset(Now)), Ct);

        var problem = result.Should().BeOfType<ObjectResult>().Subject;
        problem.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        problem.Value.Should().BeOfType<ProblemDetails>().Which.Detail.Should().Be(
            fullHistory ? HttpContextExtensions.MemberReadsMoreHistoryDetail : HttpContextExtensions.MemberHoldsMoreDetail);
        (await KindsAsync(site, staff)).Should().Equal(held, "a refusal writes nothing");
        (await Members(site.Tenant).FindMemberAsync(site.Tenant, staff, Ct))!.DirectReason!.AccessEndsAt
            .Should().Be(Now.AddDays(-1));
    }

    [Fact]
    public async Task A_role_only_a_lapsed_reason_gives_counts_as_held_with_full_history()
    {
        var (site, staff) = await StaffWithLapsedDirectReasonAsync(fullHistory: true);
        var member = (await Members(site.Tenant).FindMemberAsync(site.Tenant, staff, Ct))!;
        var lapsedRole = member.DirectReason!.Roles.Should().ContainSingle().Subject.RoleId;
        member.Roles.Should().NotContain(r => r.RoleId == lapsedRole);
        var invites = new Mock<IMemberInviteRepository>();
        invites.Setup(i => i.GetForTenantAsync(site.Tenant, It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var contexts = Contexts(site.Tenant);
        var roles = new TenantRoleService(
            Members(site.Tenant),
            new FakeTimeProvider(new DateTimeOffset(Now)),
            invites.Object,
            new TeamRepository(contexts),
            contexts,
            new GrantRevocationService(NewSessions(), new MemoryCache(new MemoryCacheOptions())));

        (await roles.GetRoleHoldersAsync(site.Tenant, callerEnd: null, callerLimited: true, Ct))
            .HeldWithFullHistory.Should().Contain(lapsedRole);
        (await roles.GetRoleHoldersAsync(site.Tenant, callerEnd: null, callerLimited: false, Ct))
            .HeldWithFullHistory.Should().BeEmpty();
    }

    [Theory]
    [InlineData(AuthType.InstanceKey)]
    [InlineData(AuthType.PlatformAccess)]
    public async Task The_platform_stops_a_teams_access_without_an_owner_role(AuthType authType)
    {
        var (site, team, access, _) = await StaffWithReasonAsync($"platform-stop-{authType}");
        var caller = new AuthContext { IsAuthenticated = true, AuthType = authType, TenantId = site.Tenant };
        if (authType == AuthType.PlatformAccess)
        {
            var subject = await NewSubjectAsync("platform-member");
            await DirectMemberAsync(site, subject, endsAt: null);
            caller.SubjectId = subject;
        }

        var controller = MemberActions(site, caller, new GrantCeiling(new HashSet<string> { Scope.FullAccess }, null, false));
        if (caller.SubjectId is { } platformSubject)
            new RequestMembership(platformSubject, site.Tenant, null).StoreOn(controller.HttpContext);

        var listed = (await controller.GetTeamAccess(
                new TeamRepository(Contexts(site.Tenant)), new FakeTimeProvider(new DateTimeOffset(Now)), Ct))
            .Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeAssignableTo<List<TenantTeamAccess>>().Subject;
        listed.Should().ContainSingle().Which.OnlyOwnersMayStop.Should().BeFalse();

        (await controller.StopTeamAccess(team.Id, Service(site.Tenant, site.Owner), Ct)).Should().BeOfType<NoContentResult>();
        (await AccessExistsAsync(access)).Should().BeFalse();
    }
}
