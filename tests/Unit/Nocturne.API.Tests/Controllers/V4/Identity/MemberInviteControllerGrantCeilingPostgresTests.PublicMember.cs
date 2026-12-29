using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Moq;
using Nocturne.API.Controllers.V4.Identity;
using Nocturne.API.Extensions;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Identity;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V4.Identity;

/// <summary>
/// The Public member is what the share link shows, so a caller gives it only the categories they can read, with no
/// more history than they have, and may always take a category away. A role is judged as on any other member.
/// </summary>
public sealed partial class MemberInviteControllerGrantCeilingPostgresTests
{
    private const string TreatmentsNotHeld = "Cannot grant 'treatments.read' because the caller does not hold it.";

    private static readonly string[] GlucoseManagerScopes = [Scope.GlucoseRead, Scope.MembersManage];

    /// <summary>Makes the target the Public member of a link that is on, with these direct permissions and this limit.</summary>
    private async Task SeedPublicMemberAsync(bool limited, params string[] permissions)
    {
        await MakeTargetThePublicSubjectAsync();
        await ChangePublicMemberAsync(limited, permissions);
        await TurnLinkAsync(on: true);
    }

    private async Task TurnLinkAsync(bool on)
    {
        var tenant = await _dbContext.Tenants.FirstAsync(t => t.Id == _tenantId);
        tenant.ShareToken = on ? $"link-{_tenantId:N}" : null;
        await _dbContext.SaveChangesAsync();
        _dbContext.ChangeTracker.Clear();
    }

    private MemberInviteController BuildLimitedController()
    {
        var controller = BuildController(Scope.GlucoseRead, Scope.TreatmentsRead, Scope.MembersManage);
        controller.HttpContext.RequestServices = TestRequestServices.HistoryClamped();
        return controller;
    }

    private async Task ChangePublicMemberAsync(bool limited, params string[] permissions)
    {
        var member = await _dbContext.TenantMembers.FirstAsync(m => m.Id == _targetMemberId);
        member.LimitTo24Hours = limited;
        member.DirectPermissions = [.. permissions];
        await _dbContext.SaveChangesAsync();
        _dbContext.ChangeTracker.Clear();
    }

    private Task<IActionResult> LiftTargetLimitAsync(MemberInviteController controller) =>
        UpdateTargetAsync(controller, new UpdateMemberRequest { LimitTo24Hours = false });

    [Fact]
    public async Task ThePublicMember_isGivenNoCategoryTheCallerLacks()
    {
        await SeedPublicMemberAsync(limited: true, Scope.GlucoseRead);
        var before = await TargetStateAsync();

        var result = await UpdateTargetAsync(
            BuildController(GlucoseManagerScopes),
            new UpdateMemberRequest { DirectPermissions = [Scope.GlucoseRead, Scope.TreatmentsRead] });

        ShouldRefuse(result, StatusCodes.Status403Forbidden, TreatmentsNotHeld);
        (await TargetStateAsync()).Should().Be(before);
    }

    [Fact]
    public async Task ThePublicMember_isGivenACategoryTheCallerHolds()
    {
        await SeedPublicMemberAsync(limited: true, Scope.TreatmentsRead);

        var result = await UpdateTargetAsync(
            BuildController(GlucoseManagerScopes),
            new UpdateMemberRequest { DirectPermissions = [Scope.GlucoseRead, Scope.TreatmentsRead] });

        result.Should().BeOfType<NoContentResult>("the category the caller lacks was shared before");
        (await TargetPermissionsAsync()).Should().BeEquivalentTo([Scope.GlucoseRead, Scope.TreatmentsRead]);
    }

    [Fact]
    public async Task ThePublicMember_keepsACategoryTheCallerCouldNotGrant()
    {
        await SeedPublicMemberAsync(limited: false, Scope.GlucoseRead, Scope.TreatmentsRead);
        var before = await TargetStateAsync();

        var result = await UpdateTargetAsync(
            BuildController(GlucoseManagerScopes), new UpdateMemberRequest { DirectPermissions = [Scope.GlucoseRead] });

        ShouldRefuse(result, StatusCodes.Status403Forbidden, HttpContextExtensions.UngrantablePermissionRemovalDetail);
        (await TargetStateAsync()).Should().Be(before);
    }

    [Fact]
    public async Task ThePublicMember_losesACategoryTheCallerHolds()
    {
        await SeedPublicMemberAsync(limited: false, Scope.GlucoseRead, Scope.TreatmentsRead);

        var result = await UpdateTargetAsync(
            BuildController(GlucoseManagerScopes), new UpdateMemberRequest { DirectPermissions = [Scope.TreatmentsRead] });

        result.Should().BeOfType<NoContentResult>();
        (await TargetPermissionsAsync()).Should().Equal(Scope.TreatmentsRead);
    }

    [Fact]
    public async Task ThePublicMember_isGivenNothingOutsideWhatALinkSharesWhateverTheCallerSaw()
    {
        await SeedPublicMemberAsync(limited: true, Scope.GlucoseRead);
        var before = await TargetStateAsync();

        var result = await UpdateTargetAsync(BuildController(Scope.FullAccess), new UpdateMemberRequest
        {
            DirectPermissions = [Scope.GlucoseRead, Scope.MembersManage],
            SeenDirectPermissions = [Scope.GlucoseRead],
        });

        ShouldRefuse(result, StatusCodes.Status400BadRequest, $"Public access cannot be granted: {Scope.MembersManage}.");
        (await TargetStateAsync()).Should().Be(before);
    }

    [Fact]
    public async Task ThePublicMember_changedFromAnOldPage_keepsACategoryTurnedOffElsewhereOff()
    {
        await SeedPublicMemberAsync(limited: true, Scope.GlucoseRead);

        var result = await UpdateTargetAsync(BuildController(Scope.FullAccess), new UpdateMemberRequest
        {
            DirectPermissions = [Scope.GlucoseRead, Scope.TreatmentsRead, Scope.FoodRead],
            SeenDirectPermissions = [Scope.GlucoseRead, Scope.TreatmentsRead],
        });

        result.Should().BeOfType<NoContentResult>();
        (await TargetPermissionsAsync()).Should().BeEquivalentTo([Scope.GlucoseRead, Scope.FoodRead]);
    }

    [Fact]
    public async Task ThePublicMember_keepsARoleTheCallerCouldNotGrant()
    {
        await SeedPublicMemberAsync(limited: true, Scope.GlucoseRead);
        await GiveCaretakerRoleAsync(_targetMemberId);
        var before = await TargetStateAsync();

        var result = await UpdateTargetAsync(
            BuildController(GlucoseManagerScopes), new UpdateMemberRequest { RoleIds = [] });

        ShouldRefuse(result, StatusCodes.Status403Forbidden, "Cannot remove a role you cannot grant.");
        (await TargetStateAsync()).Should().Be(before);
    }

    [Fact]
    public async Task ThePublicMember_isGivenNoRoleThatHoldsMoreThanTheCaller()
    {
        await SeedPublicMemberAsync(limited: true, Scope.GlucoseRead);
        var before = await TargetStateAsync();

        var result = await UpdateTargetAsync(
            BuildController(GlucoseManagerScopes), new UpdateMemberRequest { RoleIds = [_caretakerRoleId] });

        result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        (await TargetStateAsync()).Should().Be(before);
    }

    [Fact]
    public async Task LiftingThePublicMembersLimit_isRefusedForACategoryTheCallerLacks()
    {
        await SeedPublicMemberAsync(limited: true, Scope.GlucoseRead, Scope.TreatmentsRead);

        var result = await LiftTargetLimitAsync(BuildController(GlucoseManagerScopes));

        ShouldRefuse(result, StatusCodes.Status403Forbidden, TreatmentsNotHeld);
        (await TargetClampAsync()).Should().BeTrue();
    }

    [Fact]
    public async Task LiftingThePublicMembersLimit_countsTheReadAWritePermissionOfARoleShares()
    {
        await SeedPublicMemberAsync(limited: true, Scope.GlucoseRead);
        await GiveCaretakerRoleAsync(_targetMemberId);
        var everyCategoryButTreatments = Scope.PublicShareScopes.Except([Scope.TreatmentsRead]).Append(Scope.MembersManage);

        var result = await LiftTargetLimitAsync(BuildController([.. everyCategoryButTreatments]));

        ShouldRefuse(result, StatusCodes.Status403Forbidden, TreatmentsNotHeld);
        (await TargetClampAsync()).Should().BeTrue();
    }

    [Fact]
    public async Task LiftingThePublicMembersLimit_whileTakingACategoryTheCallerLacks_isRefused()
    {
        await SeedPublicMemberAsync(limited: true, Scope.GlucoseRead, Scope.TreatmentsRead);
        var before = await TargetStateAsync();

        var result = await UpdateTargetAsync(
            BuildController(GlucoseManagerScopes),
            new UpdateMemberRequest { DirectPermissions = [Scope.GlucoseRead], LimitTo24Hours = false });

        ShouldRefuse(result, StatusCodes.Status403Forbidden, HttpContextExtensions.UngrantablePermissionRemovalDetail);
        (await TargetStateAsync()).Should().Be(before);
    }

    [Fact]
    public async Task LiftingThePublicMembersLimit_byAClampedCaller_isRefused()
    {
        await SeedPublicMemberAsync(limited: true, Scope.GlucoseRead);
        var controller = BuildController(GlucoseManagerScopes);
        controller.HttpContext.RequestServices = TestRequestServices.HistoryClamped();

        var result = await LiftTargetLimitAsync(controller);

        ShouldRefuse(result, StatusCodes.Status403Forbidden, HttpContextExtensions.HistoryCeilingDetail);
        (await TargetClampAsync()).Should().BeTrue();
    }

    private static void ShouldSayTheLinkIsOff(IActionResult result)
    {
        ShouldRefuse(result, StatusCodes.Status409Conflict, ShareLinkProblemCodes.ChangeWhileOffDetail);
        ShareLinkControllerTests.ShouldSayTheLinkIsOff(result);
    }

    [Fact]
    public async Task ThePublicMember_isNotChangedByAClampedCallerWhileItsLinkGivesFullHistory()
    {
        await SeedPublicMemberAsync(limited: false, Scope.GlucoseRead);
        var before = await TargetStateAsync();

        var result = await UpdateTargetAsync(
            BuildLimitedController(),
            new UpdateMemberRequest { DirectPermissions = [Scope.GlucoseRead, Scope.TreatmentsRead] });

        ShouldRefuse(result, StatusCodes.Status403Forbidden, HttpContextExtensions.MemberReadsMoreHistoryDetail);
        (await TargetStateAsync()).Should().Be(before);
        (await TargetAuditAsync()).Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(PublicMemberEdits))]
    public async Task ThePublicMember_isNotChangedWhileItsLinkIsOff(string edit)
    {
        await SeedPublicMemberAsync(limited: false, Scope.GlucoseRead);
        await TurnLinkAsync(on: false);
        var before = await TargetStateAsync();

        var result = await EditTargetAsync(BuildController(Scope.FullAccess), edit);

        ShouldSayTheLinkIsOff(result);
        (await TargetStateAsync()).Should().Be(before);
        (await TargetAuditAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task ThePublicMember_isNotChangedWhenItsLinkWasTurnedOffAfterItWasRead()
    {
        await SeedPublicMemberAsync(limited: true, Scope.GlucoseRead);
        var before = await TargetStateAsync();
        var turnedOff = 0;
        var members = new ChangedAfterLinkRead(_dbContext.AsFactory(), async () =>
        {
            await TurnLinkAsync(on: false);
            turnedOff++;
        });

        var result = await UpdateTargetAsync(
            BuildController(Mock.Of<IMemberInviteService>(), members, [Scope.FullAccess]),
            new UpdateMemberRequest { DirectPermissions = [Scope.GlucoseRead, Scope.TreatmentsRead] });

        turnedOff.Should().Be(1, "the first judge read the link while it was on");
        ShouldSayTheLinkIsOff(result);
        (await TargetStateAsync()).Should().Be(before);
        (await TargetAuditAsync()).Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ThePublicMember_isListedWithTheLimitOfItsLink(bool linkOn)
    {
        await SeedPublicMemberAsync(limited: false, Scope.GlucoseRead);
        await TurnLinkAsync(linkOn);

        var tenant = await TestTenantService.Build(_dbContext.AsFactory()).GetByIdAsync(_tenantId);

        tenant!.Members.Single(m => m.Id == _targetMemberId).LimitTo24Hours.Should().Be(!linkOn);
    }

    /// <summary>Runs <paramref name="change"/> once the link of the member is read, before the change is made.</summary>
    private sealed class ChangedAfterLinkRead(INocturneDbContextFactory contexts, Func<Task> change)
        : TenantMembershipRepository(contexts, AccountLinkRoutes.Off)
    {
        public override async Task<bool> IsShareLinkOffAsync(TenantMemberRecord member, CancellationToken ct)
        {
            var read = await base.IsShareLinkOffAsync(member, ct);
            await change();
            return read;
        }
    }

    [Fact]
    public async Task LimitingThePublicMember_isNotRefusedForACategoryTheCallerLacks()
    {
        await SeedPublicMemberAsync(limited: false, Scope.GlucoseRead, Scope.TreatmentsRead);

        var result = await UpdateTargetAsync(
            BuildController(GlucoseManagerScopes), new UpdateMemberRequest { LimitTo24Hours = true });

        result.Should().BeOfType<NoContentResult>();
        (await TargetClampAsync()).Should().BeTrue();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ThePublicMember_isGivenEveryCategoryAndAllHistoryByAnAdministratorOrAnOwner(bool owner)
    {
        await SeedPublicMemberAsync(limited: true, Scope.GlucoseRead);

        var result = await UpdateTargetAsync(
            BuildController(owner ? [Scope.FullAccess] : AdministratorScopes),
            new UpdateMemberRequest
            {
                RoleIds = [_caretakerRoleId],
                DirectPermissions = [.. Scope.PublicShareScopes],
                LimitTo24Hours = false,
            });

        result.Should().BeOfType<NoContentResult>();
        (await TargetPermissionsAsync()).Should().BeEquivalentTo(Scope.PublicShareScopes);
        (await TargetRoleIdsAsync()).Should().Equal(_caretakerRoleId);
        (await TargetClampAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task LiftingThePublicMembersLimit_isRefusedForACategoryAddedAfterTheMemberWasRead()
    {
        await SeedPublicMemberAsync(limited: true, Scope.GlucoseRead);
        var added = 0;
        var members = new ChangedAfterRolesRead(_dbContext.AsFactory(), async () =>
        {
            await ChangePublicMemberAsync(limited: true, Scope.GlucoseRead, Scope.TreatmentsRead);
            added++;
        });

        var result = await LiftTargetLimitAsync(
            BuildController(Mock.Of<IMemberInviteService>(), members, GlucoseManagerScopes));

        added.Should().Be(1, "the first judge read the member before the category was added");
        ShouldRefuse(result, StatusCodes.Status403Forbidden, TreatmentsNotHeld);
        (await TargetClampAsync()).Should().BeTrue();
    }
}
