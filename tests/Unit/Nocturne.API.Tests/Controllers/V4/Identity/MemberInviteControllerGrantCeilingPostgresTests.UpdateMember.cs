using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.API.Controllers.V4.Identity;
using Nocturne.API.Extensions;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V4.Identity;

/// <summary>
/// One request that changes several parts of a member: every part is stored or none is, and each is judged on what
/// the whole request leaves.
/// </summary>
public sealed partial class MemberInviteControllerGrantCeilingPostgresTests
{
    private const string NoRoleLeftReason = "Cannot remove all roles when member has no direct permissions";
    private const string NoPermissionLeftReason = "Cannot remove all permissions when member has no roles";

    private Task<IActionResult> UpdateTargetAsync(MemberInviteController controller, UpdateMemberRequest request) =>
        controller.UpdateMember(_targetMemberId, request, AccessEndClock, CancellationToken.None);

    /// <summary>Every part changed to what an Administrator may give the seeded target.</summary>
    private UpdateMemberRequest EveryPart() => new()
    {
        RoleIds = [_caretakerRoleId],
        DirectPermissions = [Scope.GlucoseRead, Scope.TreatmentsRead],
        LimitTo24Hours = true,
        AccessEndsAt = AccessEndNow.AddDays(5),
    };

    private Task<List<string>> TargetAuditAsync() =>
        _dbContext.AuthAuditLog.AsNoTracking()
            .Where(r => r.TargetSubjectId == _targetSubjectId)
            .Select(r => r.EventType)
            .ToListAsync();

    private async Task<DateTime> TargetUpdatedAtAsync() =>
        (await _dbContext.TenantMembers.AsNoTracking().FirstAsync(m => m.Id == _targetMemberId)).SysUpdatedAt;

    [Fact]
    public async Task UpdateMember_changesEveryPartAndAuditsEachOnce()
    {
        var link = await SeedGuestLinkMadeByTargetAsync(AccessEndNow.UtcDateTime.AddDays(30));

        var result = await UpdateTargetAsync(BuildController(AdministratorScopes), EveryPart());

        result.Should().BeOfType<NoContentResult>();
        (await TargetRoleIdsAsync()).Should().Equal(_caretakerRoleId);
        (await TargetPermissionsAsync()).Should().BeEquivalentTo([Scope.GlucoseRead, Scope.TreatmentsRead]);
        (await TargetClampAsync()).Should().BeTrue();
        (await TargetAccessEndAsync()).Should().Be(AccessEndNow.UtcDateTime.AddDays(5));
        (await GrantExpiryAsync(link)).Should().Be(AccessEndNow.UtcDateTime.AddDays(5));
        (await TargetAuditAsync()).Should().BeEquivalentTo(
        [
            AuthAuditEventType.RoleAssigned,
            AuthAuditEventType.RoleAssigned,
            AuthAuditEventType.HistoryLimitChanged,
            AuthAuditEventType.AccessEndChanged,
            AuthAuditEventType.GuestLinkCapped,
        ]);
    }

    [Theory]
    [InlineData("roles", StatusCodes.Status403Forbidden, null)]
    [InlineData("permissions", StatusCodes.Status403Forbidden, null)]
    [InlineData("limit", StatusCodes.Status400BadRequest, MemberScopeResolver.ExemptFromHistoryClampDetail)]
    [InlineData("access-end", StatusCodes.Status400BadRequest, AccessEndRequest.PastDetail)]
    public async Task UpdateMember_withOnePartRefused_leavesEveryPartAsItWas(string refused, int status, string? reason)
    {
        var before = await TargetWholeStateAsync();
        var request = refused switch
        {
            "roles" => EveryPart() with { RoleIds = [_ownerRoleId] },
            "permissions" => EveryPart() with { DirectPermissions = [Scope.GlucoseRead, Scope.AuditManage] },
            "limit" => EveryPart() with { DirectPermissions = [Scope.GlucoseRead, Scope.TenantSettings] },
            _ => EveryPart() with { AccessEndsAt = AccessEndNow },
        };

        var result = await UpdateTargetAsync(BuildController(AdministratorScopes), request);

        var problem = result.Should().BeOfType<ObjectResult>().Subject;
        problem.StatusCode.Should().Be(status);
        if (reason is not null)
            problem.Value.Should().BeOfType<ProblemDetails>().Which.Detail.Should().Be(reason);
        (await TargetWholeStateAsync()).Should().Be(before);
        (await TargetAuditAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task UpdateMember_givingTheOwnerRoleAndAnEnd_isRefusedAndLeavesEveryPartAsItWas()
    {
        var before = await TargetWholeStateAsync();

        var result = await UpdateTargetAsync(
            BuildController(Scope.FullAccess), EveryPart() with { RoleIds = [_ownerRoleId], LimitTo24Hours = null });

        ShouldRefuse(result, StatusCodes.Status400BadRequest, AccessEndRequest.OwnerDetail);
        (await TargetWholeStateAsync()).Should().Be(before);
        (await TargetAuditAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task UpdateMember_takingOwnerFromTheOnlyOwner_isRefusedAndLeavesEveryPartAsItWas()
    {
        await GiveOwnerRoleAsync(_targetMemberId);
        var before = await TargetWholeStateAsync();

        var result = await UpdateTargetAsync(BuildController(Scope.FullAccess), EveryPart());

        ShouldRefuse(result, StatusCodes.Status400BadRequest, TenantOwnerFilter.LastOwnerRefusal);
        (await TargetWholeStateAsync()).Should().Be(before);
        (await TargetAuditAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task UpdateMember_takingARoleTheCallerCouldNotGrant_isRefusedAndLeavesEveryPartAsItWas()
    {
        await GiveOwnerRoleAsync(_targetMemberId);
        await AddSecondOwnerAsync();
        var before = await TargetWholeStateAsync();

        var result = await UpdateTargetAsync(
            BuildController(AdministratorScopes),
            new UpdateMemberRequest { RoleIds = [_caretakerRoleId], DirectPermissions = [Scope.TreatmentsRead] });

        ShouldRefuse(result, StatusCodes.Status403Forbidden, "Cannot remove a role you cannot grant.");
        (await TargetWholeStateAsync()).Should().Be(before);
        (await TargetAuditAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task UpdateMember_byAClampedCaller_cannotLiftAClampBesideAnotherChange()
    {
        await ClampTargetAsync();
        var before = await TargetWholeStateAsync();
        var controller = BuildController(AdministratorScopes);
        controller.HttpContext.RequestServices = TestRequestServices.HistoryClamped();

        var result = await UpdateTargetAsync(
            controller, new UpdateMemberRequest { RoleIds = [_caretakerRoleId], LimitTo24Hours = false });

        ShouldRefuse(result, StatusCodes.Status403Forbidden, HistoryCeilingReason);
        (await TargetWholeStateAsync()).Should().Be(before);
    }

    [Fact]
    public async Task UpdateMember_swapsTheOnlyRoleForAPermission()
    {
        await GiveCaretakerRoleAsync(_targetMemberId);
        await GiveTargetPermissionsAsync();

        var result = await UpdateTargetAsync(
            BuildController(AdministratorScopes), new UpdateMemberRequest { RoleIds = [], DirectPermissions = [Scope.GlucoseRead] });

        result.Should().BeOfType<NoContentResult>();
        (await TargetRoleIdsAsync()).Should().BeEmpty();
        (await TargetPermissionsAsync()).Should().Equal(Scope.GlucoseRead);
    }

    [Fact]
    public async Task UpdateMember_takingTheLastRoleAndTheLastPermission_isRefused()
    {
        await GiveCaretakerRoleAsync(_targetMemberId);
        var before = await TargetWholeStateAsync();

        var result = await UpdateTargetAsync(
            BuildController(AdministratorScopes), new UpdateMemberRequest { RoleIds = [], DirectPermissions = [] });

        ShouldRefuse(result, StatusCodes.Status400BadRequest, NoRoleLeftReason);
        (await TargetWholeStateAsync()).Should().Be(before);
    }

    [Fact]
    public async Task UpdateMember_limitsAMemberWhoLosesWhatExemptedThem()
    {
        await GiveTargetPermissionsAsync(Scope.GlucoseRead, Scope.TenantSettings);

        var result = await UpdateTargetAsync(
            BuildController(AdministratorScopes),
            new UpdateMemberRequest { DirectPermissions = [Scope.GlucoseRead], LimitTo24Hours = true });

        result.Should().BeOfType<NoContentResult>();
        (await TargetPermissionsAsync()).Should().Equal(Scope.GlucoseRead);
        (await TargetClampAsync()).Should().BeTrue();
    }

    [Fact]
    public async Task UpdateMember_setsAnEndOnAMemberWhoStopsBeingAnOwner()
    {
        await GiveOwnerRoleAsync(_targetMemberId);
        await AddSecondOwnerAsync();

        var result = await UpdateTargetAsync(
            BuildController(Scope.FullAccess),
            new UpdateMemberRequest { RoleIds = [_caretakerRoleId], AccessEndsAt = AccessEndNow.AddDays(5) });

        result.Should().BeOfType<NoContentResult>();
        (await TargetRoleIdsAsync()).Should().Equal(_caretakerRoleId);
        (await TargetAccessEndAsync()).Should().Be(AccessEndNow.UtcDateTime.AddDays(5));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UpdateMember_makesAMemberWhoseAccessEndsAnOwnerOnlyWhenItClearsTheEnd(bool clears)
    {
        await GiveTargetAccessEndAsync(AccessEndNow.UtcDateTime.AddDays(5));
        var before = await TargetWholeStateAsync();

        var result = await UpdateTargetAsync(
            BuildController(Scope.FullAccess), new UpdateMemberRequest { RoleIds = [_ownerRoleId], ClearAccessEnd = clears });

        if (clears)
        {
            result.Should().BeOfType<NoContentResult>();
            (await TargetRoleIdsAsync()).Should().Equal(_ownerRoleId);
            (await TargetAccessEndAsync()).Should().BeNull();
        }
        else
        {
            ShouldRefuse(result, StatusCodes.Status400BadRequest, AccessEndRequest.ClearBeforeOwnerDetail);
            (await TargetWholeStateAsync()).Should().Be(before);
        }
    }

    [Fact]
    public async Task UpdateMember_leavesThePartsItDoesNotSend()
    {
        (await UpdateTargetAsync(BuildController(AdministratorScopes), EveryPart())).Should().BeOfType<NoContentResult>();

        var result = await UpdateTargetAsync(BuildController(AdministratorScopes), new UpdateMemberRequest { LimitTo24Hours = false });

        result.Should().BeOfType<NoContentResult>();
        (await TargetClampAsync()).Should().BeFalse();
        (await TargetRoleIdsAsync()).Should().Equal(_caretakerRoleId);
        (await TargetPermissionsAsync()).Should().BeEquivalentTo([Scope.GlucoseRead, Scope.TreatmentsRead]);
        (await TargetAccessEndAsync()).Should().Be(AccessEndNow.UtcDateTime.AddDays(5));
    }

    [Fact]
    public async Task UpdateMember_withAnEndAndItsRemoval_isRefused()
    {
        var before = await TargetWholeStateAsync();

        var result = await UpdateTargetAsync(BuildController(AdministratorScopes), EveryPart() with { ClearAccessEnd = true });

        ShouldRefuse(result, StatusCodes.Status400BadRequest, "Set an end date or clear it, not both.");
        (await TargetWholeStateAsync()).Should().Be(before);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UpdateMember_withNothingToChange_writesNothing(bool empty)
    {
        await UpdateTargetAsync(BuildController(AdministratorScopes), EveryPart());
        var updatedAt = await TargetUpdatedAtAsync();
        var audited = await TargetAuditAsync();

        var result = await BuildController(AdministratorScopes).UpdateMember(
            _targetMemberId, empty ? new UpdateMemberRequest() : EveryPart(),
            new FakeTimeProvider(AccessEndNow.AddMinutes(1)), CancellationToken.None);

        result.Should().BeOfType<NoContentResult>();
        (await TargetUpdatedAtAsync()).Should().Be(updatedAt);
        (await TargetAuditAsync()).Should().BeEquivalentTo(audited);
    }

    /// <summary>Runs <paramref name="change"/> once the added roles' permissions are read, before the change is made.</summary>
    private sealed class ChangedAfterRolesRead(INocturneDbContextFactory contexts, Func<Task> change)
        : TenantMembershipRepository(contexts, AccountLinkRoutes.Off)
    {
        public override async Task<IReadOnlyList<IReadOnlyList<string>>> ListRolePermissionsAsync(
            Guid tenantId, IReadOnlyCollection<Guid> roleIds, CancellationToken ct)
        {
            var read = await base.ListRolePermissionsAsync(tenantId, roleIds, ct);
            await change();
            return read;
        }
    }

    [Fact]
    public async Task UpdateMember_addingARoleWidenedAboveTheCallerAfterItWasRead_isRefusedOnWhatItGivesNow()
    {
        var before = await TargetWholeStateAsync();
        var widened = 0;
        var members = new ChangedAfterRolesRead(_dbContext.AsFactory(), async () =>
        {
            var role = await _dbContext.TenantRoles.FirstAsync(r => r.Id == _caretakerRoleId);
            role.Permissions = [.. role.Permissions, Scope.AuditManage];
            await _dbContext.SaveChangesAsync();
            _dbContext.ChangeTracker.Clear();
            widened++;
        });

        var result = await UpdateTargetAsync(
            BuildController(Mock.Of<IMemberInviteService>(), members, AdministratorScopes),
            new UpdateMemberRequest { RoleIds = [_caretakerRoleId] });

        widened.Should().Be(1, "the first judge read the role before it was widened");
        result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        (await TargetWholeStateAsync()).Should().Be(before);
        (await TargetAuditAsync()).Should().BeEmpty();
    }

    /// <summary>Both saves have read the member before either writes, so the second is judged on what the first left.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UpdateMember_twiceAtOnce_neverLeavesAMemberWithNoRoleAndNoPermission(bool rolesFirst)
    {
        await GiveCaretakerRoleAsync(_targetMemberId);
        UpdateMemberRequest noRoles = new() { RoleIds = [] };
        UpdateMemberRequest noPermissions = new() { DirectPermissions = [] };

        await using var holder = TestContexts.Context(database.AppConnectionString, _tenantId);
        await using var held = await holder.Database.BeginTransactionAsync();
        await holder.LockMembershipAsync(_tenantId, _targetSubjectId, CancellationToken.None);
        var first = UpdateTargetAsync(OnItsOwnContexts(), rolesFirst ? noRoles : noPermissions);
        await PostgresLockWaits.UntilWaitingAsync(database.AppConnectionString, 1, first);
        var second = UpdateTargetAsync(OnItsOwnContexts(), rolesFirst ? noPermissions : noRoles);
        await PostgresLockWaits.UntilWaitingAsync(database.AppConnectionString, 2, first, second);
        await held.RollbackAsync();

        (await first.WaitAsync(Eventually.DefaultPatience)).Should().BeOfType<NoContentResult>();
        ShouldRefuse(
            await second.WaitAsync(Eventually.DefaultPatience), StatusCodes.Status400BadRequest,
            rolesFirst ? NoPermissionLeftReason : NoRoleLeftReason);
        (await TargetRoleIdsAsync()).Should().HaveCount(rolesFirst ? 0 : 1);
        (await TargetPermissionsAsync() ?? []).Should().HaveCount(rolesFirst ? 1 : 0);
    }

    [Fact]
    public async Task UpdateMember_fromAnOldPage_leavesWhatWasTakenAwayElsewhereAway()
    {
        var result = await UpdateTargetAsync(BuildController(AdministratorScopes), new UpdateMemberRequest
        {
            RoleIds = [_ownerRoleId, _caretakerRoleId],
            SeenRoleIds = [_ownerRoleId],
            DirectPermissions = [Scope.GlucoseRead, Scope.AuditManage, Scope.TreatmentsRead],
            SeenDirectPermissions = [Scope.GlucoseRead, Scope.AuditManage],
        });

        result.Should().BeOfType<NoContentResult>("the caller could give neither the owner role nor audit.manage, and does not");
        (await TargetRoleIdsAsync()).Should().Equal(_caretakerRoleId);
        (await TargetPermissionsAsync()).Should().BeEquivalentTo([Scope.GlucoseRead, Scope.TreatmentsRead]);
    }

    [Fact]
    public async Task UpdateMember_fromAnOldPage_leavesWhatWasGivenElsewhereGiven()
    {
        await GiveCaretakerRoleAsync(_targetMemberId);

        var result = await UpdateTargetAsync(BuildController(AdministratorScopes), new UpdateMemberRequest
        {
            RoleIds = [],
            SeenRoleIds = [],
            DirectPermissions = [],
            SeenDirectPermissions = [Scope.TreatmentsRead],
        });

        result.Should().BeOfType<NoContentResult>();
        (await TargetRoleIdsAsync()).Should().Equal(_caretakerRoleId);
        (await TargetPermissionsAsync()).Should().BeEquivalentTo([Scope.GlucoseRead]);
    }

    [Fact]
    public async Task UpdateMember_takingACategoryAwayThatWasWidenedElsewhere_leavesNoneOfIt()
    {
        await UpdateTargetAsync(BuildController(AdministratorScopes), new UpdateMemberRequest
        {
            DirectPermissions = [Scope.GlucoseRead, Scope.GlucoseReadWrite, Scope.FoodRead],
        });
        UpdateMemberRequest noGlucose = new()
        {
            DirectPermissions = [Scope.FoodRead],
            SeenDirectPermissions = [Scope.GlucoseRead, Scope.FoodRead],
        };

        ShouldRefuse(
            await UpdateTargetAsync(BuildController(Scope.MembersManage, Scope.GlucoseRead), noGlucose),
            StatusCodes.Status403Forbidden, HttpContextExtensions.UngrantablePermissionRemovalDetail);
        (await UpdateTargetAsync(BuildController(AdministratorScopes), noGlucose)).Should().BeOfType<NoContentResult>();

        (await TargetPermissionsAsync()).Should().BeEquivalentTo([Scope.FoodRead]);
    }

    /// <summary>What the caller says they saw gives them nothing.</summary>
    [Fact]
    public async Task UpdateMember_sayingAPermissionWasSeen_neitherGivesItNorTakesOneTheCallerCouldNotGrant()
    {
        await GiveOwnerRoleAsync(_targetMemberId);
        var controller = BuildController(AdministratorScopes);

        (await UpdateTargetAsync(controller, new UpdateMemberRequest
        {
            DirectPermissions = [Scope.FullAccess],
            SeenDirectPermissions = [Scope.FullAccess],
        })).Should().BeOfType<NoContentResult>();
        (await TargetPermissionsAsync()).Should().BeEquivalentTo([Scope.GlucoseRead]);

        ShouldRefuse(
            await UpdateTargetAsync(controller, new UpdateMemberRequest
            {
                DirectPermissions = [Scope.FullAccess],
                SeenDirectPermissions = [Scope.GlucoseRead],
            }),
            StatusCodes.Status403Forbidden, "Cannot grant '*' because the caller does not hold it.");
        ShouldRefuse(
            await UpdateTargetAsync(controller, new UpdateMemberRequest { RoleIds = [], SeenRoleIds = [_ownerRoleId] }),
            StatusCodes.Status403Forbidden, "Cannot remove a role you cannot grant.");
        (await TargetRoleIdsAsync()).Should().Equal(_ownerRoleId);
    }

    [Fact]
    public async Task UpdateMember_fromAnOldPage_isRefusedWhenTheResultLeavesNoAccess()
    {
        ShouldRefuse(
            await UpdateTargetAsync(BuildController(AdministratorScopes), new UpdateMemberRequest
            {
                DirectPermissions = [Scope.TreatmentsRead],
                SeenDirectPermissions = [Scope.GlucoseRead, Scope.TreatmentsRead],
            }),
            StatusCodes.Status400BadRequest, NoPermissionLeftReason);

        (await TargetPermissionsAsync()).Should().BeEquivalentTo([Scope.GlucoseRead]);
    }

    /// <summary>The change waits for the member's lock while another save takes away what its page still shows.</summary>
    [Fact]
    public async Task UpdateMember_isMadeOnWhatTheMemberHoldsUnderTheLock()
    {
        await GiveCaretakerRoleAsync(_targetMemberId);
        await using var holder = TestContexts.Context(database.AppConnectionString, _tenantId);
        await using var held = await holder.Database.BeginTransactionAsync();
        await holder.LockMembershipAsync(_tenantId, _targetSubjectId, CancellationToken.None);
        var takes = UpdateTargetAsync(OnItsOwnContexts(), new UpdateMemberRequest
        {
            DirectPermissions = [],
            SeenDirectPermissions = [Scope.GlucoseRead],
        });
        await PostgresLockWaits.UntilWaitingAsync(database.AppConnectionString, 1, takes);
        var gives = UpdateTargetAsync(OnItsOwnContexts(), new UpdateMemberRequest
        {
            DirectPermissions = [Scope.GlucoseRead, Scope.TreatmentsRead],
            SeenDirectPermissions = [Scope.GlucoseRead],
        });
        await PostgresLockWaits.UntilWaitingAsync(database.AppConnectionString, 2, takes, gives);
        await held.RollbackAsync();

        await Task.WhenAll(takes, gives).WaitAsync(Eventually.DefaultPatience);

        (await gives).Should().BeOfType<NoContentResult>();
        (await TargetPermissionsAsync()).Should().BeEquivalentTo([Scope.TreatmentsRead]);
    }

    private MemberInviteController OnItsOwnContexts()
    {
        var contexts = new SuppliedContextFactory(() => TestContexts.Context(database.AppConnectionString, _tenantId));
        return BuildController(
            Mock.Of<IMemberInviteService>(), new TenantMembershipRepository(contexts, AccountLinkRoutes.Off), AdministratorScopes,
            TestTenantService.Build(contexts));
    }
}
