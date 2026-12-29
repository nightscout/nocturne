using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.Core.Contracts.Identity;
using Nocturne.Core.Models.Identity;
using Nocturne.API.Controllers.V4.Identity;
using Nocturne.API.Extensions;
using Nocturne.API.Middleware;
using Nocturne.API.Services.Auth;
using Nocturne.API.Services.Identity;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V4.Identity;

/// <summary>
/// A caller whose own access ends on a date may change or delete only a role that no member
/// outlasting them holds, a caller limited to the last 24 hours only one that no member with full
/// history holds, and a change of any role drops the cached public access.
/// </summary>
public sealed class RoleControllerAccessEndTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 11, 22, 9, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime CallerEnd = Now.AddDays(10);

    private readonly NocturneDbContext _dbContext = TestDbContextFactory.CreateInMemoryContext();
    private readonly MemoryCache _cache = new(new MemoryCacheOptions());
    private readonly Guid _tenantId = Guid.CreateVersion7();
    private readonly Guid _callerSubjectId = Guid.CreateVersion7();
    private readonly Guid _callerMemberId = Guid.CreateVersion7();

    private readonly Guid _heldByLongerMember = Guid.CreateVersion7();
    private readonly Guid _heldByShorterMember = Guid.CreateVersion7();
    private readonly Guid _heldByNobody = Guid.CreateVersion7();
    private readonly Guid _heldByPublic = Guid.CreateVersion7();
    private readonly Guid _invitedPast = Guid.CreateVersion7();
    private readonly Guid _invitedWithin = Guid.CreateVersion7();
    private readonly Guid _invitedPastButRevoked = Guid.CreateVersion7();
    private readonly Mock<IMemberInviteRepository> _invites = new();

    public RoleControllerAccessEndTests()
    {
        _dbContext.TenantId = _tenantId;
        _dbContext.Tenants.Add(new TenantEntity
        {
            Id = _tenantId, Slug = "test", DisplayName = "Test Tenant", ShareToken = "link-on",
        });

        foreach (var (id, slug) in new[]
        {
            (_heldByLongerMember, "longer"), (_heldByShorterMember, "shorter"),
            (_heldByNobody, "nobody"), (_heldByPublic, "public-role"),
            (_invitedPast, "invited-past"), (_invitedWithin, "invited-within"), (_invitedPastButRevoked, "invited-revoked"),
        })
        {
            _dbContext.TenantRoles.Add(new TenantRoleEntity
            {
                Id = id, TenantId = _tenantId, Name = slug, Slug = slug, Permissions = [Scope.GlucoseRead],
            });
        }

        _dbContext.Subjects.Add(new SubjectEntity { Id = _callerSubjectId, Name = "Caller" });
        _dbContext.TenantMembers.Add(new TenantMemberEntity
        {
            Id = _callerMemberId, TenantId = _tenantId, SubjectId = _callerSubjectId,
            DirectPermissions = [Scope.RolesManage, Scope.GlucoseRead],
        });

        AddMember("Longer", null, _heldByLongerMember);
        AddMember("Shorter", Now.AddDays(3), _heldByShorterMember);
        AddMember(PublicSubjectFilter.PublicSubjectName, null, _heldByPublic, isSystem: true);

        _dbContext.SaveChanges();
        _dbContext.ChangeTracker.Clear();

        _invites
            .Setup(i => i.GetForTenantAsync(_tenantId, It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                Invite(_invitedPast, null, revoked: false),
                Invite(_invitedWithin, Now.AddDays(3), revoked: false, limitTo24Hours: true),
                Invite(_invitedPastButRevoked, null, revoked: true),
            ]);
    }

    private MemberInviteRecord Invite(Guid roleId, DateTime? accessEndsAt, bool revoked, bool limitTo24Hours = false) => new(
        Guid.CreateVersion7(), _tenantId, null, _callerSubjectId, null, [roleId], null, null, limitTo24Hours,
        Now.AddDays(7), null, 0, revoked ? Now : null, Now, [], accessEndsAt);

    private void AddMember(string name, DateTime? accessEndsAt, Guid roleId, bool isSystem = false)
    {
        var subject = new SubjectEntity { Id = Guid.CreateVersion7(), Name = name, IsSystemSubject = isSystem };
        var member = new TenantMemberEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = _tenantId,
            SubjectId = subject.Id,
            AccessEndsAt = accessEndsAt,
            DirectPermissions = [Scope.GlucoseRead],
        };
        _dbContext.Subjects.Add(subject);
        _dbContext.TenantMembers.Add(member);
        _dbContext.TenantMemberRoles.Add(new TenantMemberRoleEntity
        {
            Id = Guid.CreateVersion7(), TenantMemberId = member.Id, TenantRoleId = roleId,
        });
    }

    private RoleController BuildController(DateTime? callerEnd)
    {
        var tenantAccessor = SettableTenantAccessor.Resolved(_tenantId);

        var scopes = new HashSet<string>([Scope.RolesManage, Scope.GlucoseRead]);
        var httpContext = new DefaultHttpContext();
        httpContext.Items["GrantedScopes"] = (IReadOnlySet<string>)scopes;
        httpContext.Items["AuthContext"] = new AuthContext
        {
            IsAuthenticated = true, SubjectId = _callerSubjectId, TenantId = _tenantId,
        };
        new RequestMembership(
                _callerSubjectId,
                _tenantId,
                new MembershipFacts(_callerMemberId, new TenantMemberAccess(scopes, false, callerEnd), new TenantMemberAccess(scopes, false, callerEnd), null))
            .StoreOn(httpContext);

        return new RoleController(
            new TenantRoleService(
                new TenantMembershipRepository(_dbContext.AsFactory(), AccountLinkRoutes.Off), new FakeTimeProvider(Now), _invites.Object,
                new Nocturne.Infrastructure.Data.Repositories.TeamRepository(_dbContext.AsFactory()), _dbContext.AsFactory(), new GrantRevocationService(new GuestSessionCacheService(_cache), _cache)),
            tenantAccessor)
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext },
        };
    }

    private PublicAccessCacheService PublicAccess() => new(
        _cache,
        new TenantMembershipRepository(_dbContext.AsFactory(), AccountLinkRoutes.Off),
        NullLogger<PublicAccessCacheService>.Instance);

    private async Task PrimePublicAccessAsync() =>
        (await PublicAccess().GetPublicAccessAsync(_tenantId)).Should().NotBeNull();

    private bool PublicAccessIsCached() => _cache.TryGetValue($"public-permissions:{_tenantId}", out _);

    private static UpdateRoleRequest Edit(Guid roleId) =>
        new("Renamed " + roleId.ToString("N")[^8..], "edited", [Scope.GlucoseRead]);

    private async Task<string> RoleStateAsync(Guid roleId)
    {
        var role = await _dbContext.TenantRoles.AsNoTracking().FirstOrDefaultAsync(r => r.Id == roleId);
        return role is null ? "deleted" : role.Name + "|" + string.Join(",", role.Permissions);
    }

    private static void ShouldRefuse(IActionResult result, string detail = HttpContextExtensions.RoleHeldPastCallerDetail)
    {
        var problem = result.Should().BeOfType<ObjectResult>().Subject;
        problem.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        problem.Value.Should().BeOfType<ProblemDetails>()
            .Which.Detail.Should().Be(detail);
    }

    private Task<IActionResult> ChangeAsync(RoleController controller, string action, Guid roleId) =>
        action == "update"
            ? controller.UpdateRole(roleId, Edit(roleId), CancellationToken.None)
            : controller.DeleteRole(roleId, CancellationToken.None);

    [Theory]
    [InlineData("update", true)]
    [InlineData("delete", true)]
    [InlineData("update", false)]
    [InlineData("delete", false)]
    public async Task ChangingARole_byACallerWhoseAccessEnds_isRefusedWhenAMemberWhoOutlastsThemHoldsIt(string action, bool heldByPublic)
    {
        var roleId = heldByPublic ? _heldByPublic : _heldByLongerMember;
        await PrimePublicAccessAsync();
        var before = await RoleStateAsync(roleId);

        var result = await ChangeAsync(BuildController(CallerEnd), action, roleId);

        ShouldRefuse(result);
        (await RoleStateAsync(roleId)).Should().Be(before, "a refusal writes nothing");
        PublicAccessIsCached().Should().BeTrue("a refusal evicts nothing");
    }

    [Theory]
    [InlineData("update")]
    [InlineData("delete")]
    public async Task ChangingARole_byACallerWhoseAccessEnds_isRefusedWhenALiveInviteThatOutlastsThemGivesIt(string action)
    {
        var before = await RoleStateAsync(_invitedPast);

        var result = await ChangeAsync(BuildController(CallerEnd), action, _invitedPast);

        ShouldRefuse(result, HttpContextExtensions.RoleInvitedPastCallerDetail);
        (await RoleStateAsync(_invitedPast)).Should().Be(before, "a refusal writes nothing");
    }

    [Theory]
    [InlineData("update", true)]
    [InlineData("delete", true)]
    [InlineData("update", false)]
    [InlineData("delete", false)]
    public async Task ChangingARole_isAllowedWhenTheInviteIsWithinReachRevokedOrTheCallerHasNoEnd(string action, bool withinReach)
    {
        var roleId = withinReach ? _invitedWithin : _invitedPastButRevoked;
        var before = await RoleStateAsync(roleId);

        var result = await ChangeAsync(BuildController(CallerEnd), action, roleId);

        result.Should().BeAssignableTo<IStatusCodeActionResult>().Which.StatusCode.Should().BeInRange(200, 204);
        (await RoleStateAsync(roleId)).Should().NotBe(before);

        var before2 = await RoleStateAsync(_invitedPast);
        var open = await ChangeAsync(BuildController(null), action, _invitedPast);
        open.Should().BeAssignableTo<IStatusCodeActionResult>().Which.StatusCode.Should().BeInRange(200, 204);
        (await RoleStateAsync(_invitedPast)).Should().NotBe(before2);
    }

    [Theory]
    [InlineData("update", "shorter")]
    [InlineData("delete", "shorter")]
    [InlineData("update", "nobody")]
    [InlineData("delete", "nobody")]
    public async Task ChangingARole_byACallerWhoseAccessEnds_isAllowedWhenOnlyMembersWithinReachHoldIt(string action, string held)
    {
        var roleId = held == "shorter" ? _heldByShorterMember : _heldByNobody;
        var before = await RoleStateAsync(roleId);

        var result = await ChangeAsync(BuildController(CallerEnd), action, roleId);

        result.Should().BeAssignableTo<IStatusCodeActionResult>().Which.StatusCode.Should().BeInRange(200, 204);
        (await RoleStateAsync(roleId)).Should().NotBe(before);
    }

    [Theory]
    [InlineData("update")]
    [InlineData("delete")]
    public async Task ChangingARole_byACallerWithNoEnd_isNeverRefusedForIt(string action)
    {
        var before = await RoleStateAsync(_heldByLongerMember);

        var result = await ChangeAsync(BuildController(null), action, _heldByLongerMember);

        result.Should().BeAssignableTo<IStatusCodeActionResult>().Which.StatusCode.Should().BeInRange(200, 204);
        (await RoleStateAsync(_heldByLongerMember)).Should().NotBe(before);
    }

    [Fact]
    public async Task CreateRole_byACallerWhoseAccessEnds_isUnaffected()
    {
        var result = await BuildController(CallerEnd)
            .CreateRole(new CreateRoleRequest("Helpers", null, [Scope.GlucoseRead]), CancellationToken.None);

        result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status201Created);
    }

    [Fact]
    public async Task GetRoles_marksTheRolesAMemberWhoOutlastsACallerWhoseAccessEndsHolds_andHidesNone()
    {
        var result = await BuildController(CallerEnd).GetRoles(new TenantMembershipRepository(_dbContext.AsFactory(), AccountLinkRoutes.Off), TimeProvider.System, CancellationToken.None);

        var roles = result.Should().BeOfType<OkObjectResult>().Subject.Value
            .Should().BeAssignableTo<List<TenantRoleDto>>().Subject;
        roles.Should().HaveCount(7);
        roles.Where(r => r.OutlastsCaller).Select(r => r.Id)
            .Should().BeEquivalentTo([_heldByLongerMember, _heldByPublic]);
        roles.Where(r => r.InviteOutlastsCaller).Select(r => r.Id).Should().BeEquivalentTo([_invitedPast]);
    }

    [Fact]
    public async Task GetRoles_forACallerWithNoEnd_marksNone()
    {
        var result = await BuildController(null).GetRoles(new TenantMembershipRepository(_dbContext.AsFactory(), AccountLinkRoutes.Off), TimeProvider.System, CancellationToken.None);

        var roles = result.Should().BeOfType<OkObjectResult>().Subject.Value
            .Should().BeAssignableTo<List<TenantRoleDto>>().Subject;
        roles.Should().HaveCount(7).And.OnlyContain(r => !r.OutlastsCaller && !r.InviteOutlastsCaller);
    }

    [Theory]
    [InlineData("update")]
    [InlineData("delete")]
    public async Task ChangingARoleThePublicMemberHolds_evictsThePublicAccessCache(string action)
    {
        await PrimePublicAccessAsync();

        var result = await ChangeAsync(BuildController(null), action, _heldByPublic);

        result.Should().BeAssignableTo<IStatusCodeActionResult>().Which.StatusCode.Should().BeInRange(200, 204);
        PublicAccessIsCached().Should().BeFalse();
    }

    [Theory]
    [InlineData("update")]
    [InlineData("delete")]
    public async Task ChangingARoleThePublicMemberDoesNotHoldWhenItIsRead_evictsThePublicAccessCache(string action)
    {
        await PrimePublicAccessAsync();

        var result = await ChangeAsync(BuildController(null), action, _heldByLongerMember);

        result.Should().BeAssignableTo<IStatusCodeActionResult>().Which.StatusCode.Should().BeInRange(200, 204);
        PublicAccessIsCached().Should().BeFalse("the share can be given the role until the change commits");
    }

    private RoleController BuildMixedController(GrantCeiling? ceiling)
    {
        var controller = BuildController(null);
        controller.HttpContext.SetGrantCeiling(ceiling);
        return controller;
    }

    [Fact]
    public async Task MixedMember_mayNotPutAPermissionOnlyTheTeamGivesInARole()
    {
        var controller = BuildMixedController(new GrantCeiling(new HashSet<string> { Scope.RolesManage }, null, false));

        var created = await controller.CreateRole(new CreateRoleRequest("Helpers", null, [Scope.GlucoseRead]), CancellationToken.None);
        var updated = await controller.UpdateRole(
            _heldByNobody, new UpdateRoleRequest("Helpers", null, [Scope.GlucoseRead, Scope.TreatmentsRead]), CancellationToken.None);

        ShouldRefuse(created, "Cannot grant 'glucose.read' because the caller does not hold it.");
        ShouldRefuse(updated, "Cannot grant 'treatments.read' because the caller does not hold it.");
    }

    private async Task<Guid> RoleAboveTheCallerAsync()
    {
        var id = Guid.CreateVersion7();
        _dbContext.TenantRoles.Add(new TenantRoleEntity
        {
            Id = id, TenantId = _tenantId, Name = "auditor", Slug = "auditor", Permissions = [Scope.GlucoseRead, Scope.AuditManage],
        });
        await _dbContext.SaveChangesAsync();
        _dbContext.ChangeTracker.Clear();
        return id;
    }

    [Fact]
    public async Task ARoleHoldingAPermissionTheCallerCouldNotGrant_isNeitherDeletedNorLosesIt()
    {
        var roleId = await RoleAboveTheCallerAsync();
        var before = await RoleStateAsync(roleId);

        ShouldRefuse(await ChangeAsync(BuildController(null), "delete", roleId), HttpContextExtensions.RoleHoldsMoreDetail);
        ShouldRefuse(
            await ChangeAsync(BuildController(null), "update", roleId), HttpContextExtensions.UngrantablePermissionRemovalDetail);

        (await RoleStateAsync(roleId)).Should().Be(before, "a refusal writes nothing");
    }

    [Fact]
    public async Task ARoleHoldingAPermissionTheCallerCouldNotGrant_mayHaveTheRestChanged()
    {
        var roleId = await RoleAboveTheCallerAsync();

        var result = await BuildController(null).UpdateRole(
            roleId, new UpdateRoleRequest("Auditors", null, [Scope.AuditManage]), CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>();
        (await RoleStateAsync(roleId)).Should().Be("Auditors|" + Scope.AuditManage);
    }

    private async Task StoreAsync(Guid roleId, params string[] permissions)
    {
        (await _dbContext.TenantRoles.SingleAsync(r => r.Id == roleId)).Permissions = [.. permissions];
        await _dbContext.SaveChangesAsync();
        _dbContext.ChangeTracker.Clear();
    }

    [Fact]
    public async Task AnEditFromAnOldPage_changesOnlyWhatTheEditorChanged()
    {
        await StoreAsync(_heldByNobody, Scope.RolesManage);
        var seen = new SeenRole("nobody", null, [Scope.RolesManage, Scope.TreatmentsRead]);

        var result = await BuildController(null).UpdateRole(
            _heldByNobody,
            new UpdateRoleRequest("nobody", null, [Scope.RolesManage, Scope.TreatmentsRead, Scope.GlucoseRead], seen),
            CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>("the caller cannot give treatments, and this edit does not");
        (await RoleStateAsync(_heldByNobody)).Should().Be($"nobody|{Scope.RolesManage},{Scope.GlucoseRead}");
    }

    [Fact]
    public async Task AnEditWithoutWhatWasSeen_setsTheRoleWhole()
    {
        await StoreAsync(_heldByNobody, Scope.RolesManage);

        await BuildController(null).UpdateRole(
            _heldByNobody, new UpdateRoleRequest("nobody", null, [Scope.GlucoseRead]), CancellationToken.None);

        (await RoleStateAsync(_heldByNobody)).Should().Be("nobody|" + Scope.GlucoseRead);
    }

    [Fact]
    public async Task AnEditFromAnOldPage_leavesANameAndADescriptionChangedElsewhere()
    {
        var role = await _dbContext.TenantRoles.SingleAsync(r => r.Id == _heldByNobody);
        (role.Name, role.Description) = ("Renamed", "described");
        await _dbContext.SaveChangesAsync();
        _dbContext.ChangeTracker.Clear();

        var result = await BuildController(null).UpdateRole(
            _heldByNobody, new UpdateRoleRequest("nobody", null, [Scope.RolesManage], new SeenRole("nobody", null, [Scope.GlucoseRead])),
            CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeEquivalentTo(
            new { Name = "Renamed", Description = "described", Permissions = new[] { Scope.RolesManage } });
    }

    /// <summary>What the editor says they saw gives them nothing.</summary>
    [Theory]
    [InlineData(new[] { Scope.GlucoseRead }, new[] { Scope.GlucoseRead, Scope.AuditManage }, new[] { Scope.GlucoseRead, Scope.AuditManage }, null)]
    [InlineData(new[] { Scope.GlucoseRead }, new[] { Scope.GlucoseRead }, new[] { Scope.GlucoseRead, Scope.AuditManage }, "Cannot grant 'audit.manage' because the caller does not hold it.")]
    [InlineData(new[] { Scope.GlucoseRead, Scope.AuditManage }, new[] { Scope.AuditManage }, new string[0], HttpContextExtensions.UngrantablePermissionRemovalDetail)]
    [InlineData(new[] { Scope.RolesManage, Scope.GlucoseReadWrite }, new[] { Scope.GlucoseRead }, new string[0], HttpContextExtensions.UngrantablePermissionRemovalDetail)]
    public async Task AnEdit_isJudgedOnWhatItChangesOfWhatIsStored(string[] stored, string[] seen, string[] wanted, string? refusal)
    {
        await StoreAsync(_heldByNobody, stored);
        var before = await RoleStateAsync(_heldByNobody);

        var result = await BuildController(null).UpdateRole(
            _heldByNobody, new UpdateRoleRequest("nobody", null, [.. wanted], new SeenRole("nobody", null, [.. seen])),
            CancellationToken.None);

        if (refusal is null)
            result.Should().BeOfType<OkObjectResult>();
        else
            ShouldRefuse(result, refusal);
        (await RoleStateAsync(_heldByNobody)).Should().Be(before, "it gives nothing, and a refusal writes nothing");
    }

    [Fact]
    public async Task GetRoles_saysWhichRolesAreAboveTheCallerAndWhatTheyMayNotChange()
    {
        var roleId = await RoleAboveTheCallerAsync();

        var result = await BuildController(null).GetRoles(new TenantMembershipRepository(_dbContext.AsFactory(), AccountLinkRoutes.Off), TimeProvider.System, CancellationToken.None);

        var roles = result.Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeAssignableTo<List<TenantRoleDto>>().Subject;
        roles.Where(r => r.AboveCaller).Select(r => r.Id).Should().Equal(roleId);
        roles.Should().OnlyContain(r => r.LockedPermissions.Contains(Scope.AuditManage) && !r.LockedPermissions.Contains(Scope.GlucoseRead));
    }

    [Fact]
    public async Task MixedMember_whoseDirectReasonEnds_mayNotChangeARoleAMemberWhoOutlastsItHolds()
    {
        var controller = BuildMixedController(new GrantCeiling(new HashSet<string> { Scope.RolesManage, Scope.GlucoseRead }, CallerEnd, false));
        var before = await RoleStateAsync(_heldByLongerMember);

        ShouldRefuse(await ChangeAsync(controller, "update", _heldByLongerMember));
        (await RoleStateAsync(_heldByLongerMember)).Should().Be(before);
    }

    private RoleController BuildLimitedController() =>
        BuildMixedController(new GrantCeiling(new HashSet<string> { Scope.RolesManage, Scope.GlucoseRead }, null, HistoryClamped: true));

    private async Task TurnLinkOffAsync()
    {
        (await _dbContext.Tenants.SingleAsync(t => t.Id == _tenantId)).ShareToken = null;
        await _dbContext.SaveChangesAsync();
        _dbContext.ChangeTracker.Clear();
    }

    private async Task LimitShorterMemberAsync()
    {
        var member = await _dbContext.TenantMembers.SingleAsync(
            m => m.TenantId == _tenantId && m.MemberRoles.Any(r => r.TenantRoleId == _heldByShorterMember));
        member.LimitTo24Hours = true;
        await _dbContext.SaveChangesAsync();
        _dbContext.ChangeTracker.Clear();
    }

    [Theory]
    [InlineData("update", "member", HttpContextExtensions.RoleHeldWithFullHistoryDetail)]
    [InlineData("delete", "member", HttpContextExtensions.RoleHeldWithFullHistoryDetail)]
    [InlineData("update", "public", HttpContextExtensions.RoleHeldWithFullHistoryDetail)]
    [InlineData("delete", "public", HttpContextExtensions.RoleHeldWithFullHistoryDetail)]
    [InlineData("update", "invite", HttpContextExtensions.RoleInvitedWithFullHistoryDetail)]
    [InlineData("delete", "invite", HttpContextExtensions.RoleInvitedWithFullHistoryDetail)]
    public async Task ChangingARole_byACallerLimitedTo24Hours_isRefusedWhenFullHistoryIsReadThroughIt(string action, string held, string detail)
    {
        var roleId = held switch { "member" => _heldByLongerMember, "public" => _heldByPublic, _ => _invitedPast };
        var before = await RoleStateAsync(roleId);

        ShouldRefuse(await ChangeAsync(BuildLimitedController(), action, roleId), detail);

        (await RoleStateAsync(roleId)).Should().Be(before, "a refusal writes nothing");
    }

    [Theory]
    [InlineData("update", "limited-member")]
    [InlineData("delete", "limited-member")]
    [InlineData("update", "limited-invite")]
    [InlineData("delete", "limited-invite")]
    [InlineData("update", "public-link-off")]
    [InlineData("delete", "public-link-off")]
    [InlineData("update", "nobody")]
    [InlineData("delete", "nobody")]
    public async Task ChangingARole_byACallerLimitedTo24Hours_isAllowedWhenOnlyLimitedAccessUsesIt(string action, string held)
    {
        await LimitShorterMemberAsync();
        if (held == "public-link-off")
            await TurnLinkOffAsync();
        var roleId = held switch { "public-link-off" => _heldByPublic, "limited-member" => _heldByShorterMember, "limited-invite" => _invitedWithin, _ => _heldByNobody };
        var before = await RoleStateAsync(roleId);

        var result = await ChangeAsync(BuildLimitedController(), action, roleId);

        result.Should().BeAssignableTo<IStatusCodeActionResult>().Which.StatusCode.Should().BeInRange(200, 204);
        (await RoleStateAsync(roleId)).Should().NotBe(before);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARoleGainsAPermissionThatLiftsTheLimit_onlyFromACallerWithFullHistory(bool limited)
    {
        await LimitShorterMemberAsync();
        (await _dbContext.TenantMembers.SingleAsync(m => m.Id == _callerMemberId)).DirectPermissions =
            [Scope.RolesManage, Scope.GlucoseRead, Scope.TenantSettings];
        await _dbContext.SaveChangesAsync();
        _dbContext.ChangeTracker.Clear();
        var controller = BuildMixedController(new GrantCeiling(
            new HashSet<string> { Scope.RolesManage, Scope.GlucoseRead, Scope.TenantSettings }, null, HistoryClamped: limited));
        var before = await RoleStateAsync(_heldByShorterMember);

        var result = await controller.UpdateRole(
            _heldByShorterMember, new UpdateRoleRequest("Helpers", null, [Scope.GlucoseRead, Scope.TenantSettings]),
            CancellationToken.None);

        if (limited)
        {
            ShouldRefuse(result, HttpContextExtensions.HistoryCeilingDetail);
            (await RoleStateAsync(_heldByShorterMember)).Should().Be(before, "a refusal writes nothing");
        }
        else
        {
            result.Should().BeOfType<OkObjectResult>();
        }
    }

    [Fact]
    public async Task GetRoles_saysWhichRolesGiveMoreHistoryThanALimitedCallerCan()
    {
        await LimitShorterMemberAsync();
        async Task<List<TenantRoleDto>> ReadAsync(RoleController controller) =>
            (await controller.GetRoles(new TenantMembershipRepository(_dbContext.AsFactory(), AccountLinkRoutes.Off), TimeProvider.System, CancellationToken.None))
                .Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeAssignableTo<List<TenantRoleDto>>().Subject;

        var limited = await ReadAsync(BuildLimitedController());
        limited.Where(r => r.HeldWithFullHistory).Select(r => r.Id).Should().BeEquivalentTo([_heldByLongerMember, _heldByPublic]);
        limited.Where(r => r.InvitedWithFullHistory).Select(r => r.Id).Should().BeEquivalentTo([_invitedPast]);

        await TurnLinkOffAsync();
        (await ReadAsync(BuildLimitedController())).Where(r => r.HeldWithFullHistory).Select(r => r.Id)
            .Should().Equal(_heldByLongerMember);

        foreach (var unmarked in new[] { BuildController(null), BuildMixedController(null) })
            (await ReadAsync(unmarked)).Should().OnlyContain(r => !r.HeldWithFullHistory && !r.InvitedWithFullHistory);
    }

    [Fact]
    public async Task MixedMember_mayPutWhatTheDirectReasonHoldsInARole()
    {
        var controller = BuildMixedController(new GrantCeiling(new HashSet<string> { Scope.RolesManage, Scope.GlucoseRead }, null, false));

        var result = await controller.CreateRole(new CreateRoleRequest("Helpers", null, [Scope.GlucoseRead]), CancellationToken.None);

        result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status201Created);
    }

    [Fact]
    public async Task TeamOnlyMember_givesNothing()
    {
        var controller = BuildMixedController(null);
        var before = await RoleStateAsync(_heldByNobody);

        GrantCeilingAssertions.ShouldRefuseAsAccessFromTeam(
            await controller.CreateRole(new CreateRoleRequest("Helpers", null, [Scope.GlucoseRead]), CancellationToken.None));
        GrantCeilingAssertions.ShouldRefuseAsAccessFromTeam(await ChangeAsync(controller, "update", _heldByNobody));
        GrantCeilingAssertions.ShouldRefuseAsAccessFromTeam(await ChangeAsync(controller, "delete", _heldByNobody));
        (await RoleStateAsync(_heldByNobody)).Should().Be(before);

        var roles = (await controller.GetRoles(new TenantMembershipRepository(_dbContext.AsFactory(), AccountLinkRoutes.Off), TimeProvider.System, CancellationToken.None))
            .Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeAssignableTo<List<TenantRoleDto>>().Subject;
        roles.Should().OnlyContain(r => !r.CanGrant);
    }

    public void Dispose()
    {
        _dbContext.Dispose();
        _cache.Dispose();
    }
}
