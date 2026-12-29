using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Moq;
using Nocturne.API.Services.Identity;
using Nocturne.Core.Contracts.Identity;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Identity;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Logging;
using Nocturne.API.Tests.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Services.Identity;

[Trait("Category", "Unit")]
public sealed class AccessRequestServiceTests : IDisposable
{
    private static readonly string[] Granter = ["*"];

    private static readonly Guid Approver = Guid.CreateVersion7();

    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _dbContext;
    private readonly Mock<ITenantRoleService> _roles = new();
    private readonly Mock<ITeamRepository> _teams = new();
    private readonly ListLogger<AccessRequestService> _log = new();
    private readonly AccessRequestService _service;

    private readonly Guid _tenantId = Guid.CreateVersion7();

    public AccessRequestServiceTests()
    {
        _db = TestDbContextFactory.CreateSqlite();
        _dbContext = _db.CreateContext(_tenantId);

        _roles
            .Setup(s => s.ValidateRoleGrantAsync(
                It.IsAny<Guid>(), It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<IReadOnlyCollection<string>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(RoleGrantValidation.Valid);
        _roles
            .Setup(s => s.GetRolePermissionsAsync(
                It.IsAny<Guid>(), It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        _service = new AccessRequestService(
            new SubjectRepository(_dbContext.AsFactory(), AccountLinkRoutes.Off, time: TimeProvider.System),
            new TenantMembershipRepository(_dbContext.AsFactory(), AccountLinkRoutes.Off),
            new TenantRepository(_dbContext.AsFactory()),
            _roles.Object,
            TimeProvider.System,
            _log,
            TestDirectMembership.Build(_dbContext.AsFactory(), TimeProvider.System, announcer: InertTeamStaff.Announcer(_teams)));

        _dbContext.Tenants.Add(new TenantEntity { Id = _tenantId, Slug = "test", DisplayName = "Test" });
        _dbContext.Subjects.Add(new SubjectEntity { Id = Approver, Name = "Approver", IsActive = true, IsPlatformAdmin = true });
        _dbContext.SaveChanges();
    }

    public void Dispose()
    {
        _dbContext.Dispose();
        _db.Dispose();
    }

    [Fact]
    public async Task Approve_activatesTheSubjectAndAddsTheMembership()
    {
        var requestorId = await SeedPendingRequestAsync();

        var result = await Approve(requestorId, directPermissions: ["glucose.read"]);

        result.Outcome.Should().Be(ApproveAccessRequestOutcome.Approved);
        var subject = await _dbContext.Subjects.AsNoTracking().SingleAsync(s => s.Id == requestorId);
        subject.IsActive.Should().BeTrue();
        subject.ApprovalStatus.Should().Be("Approved");
        (await _dbContext.TenantMembers.AsNoTracking().SingleAsync(m => m.SubjectId == requestorId))
            .DirectPermissions.Should().Equal("glucose.read");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Approve_carriesLimitTo24HoursOntoTheMembership(bool limitTo24Hours)
    {
        var requestorId = await SeedPendingRequestAsync();

        await Approve(requestorId, directPermissions: ["glucose.read"], limitTo24Hours: limitTo24Hours);

        (await _dbContext.TenantMembers.AsNoTracking().SingleAsync(m => m.SubjectId == requestorId))
            .LimitTo24Hours.Should().Be(limitTo24Hours);
    }

    [Fact]
    public async Task Approve_carriesTheEndOntoTheMembership()
    {
        var requestorId = await SeedPendingRequestAsync();
        var end = new DateTime(2099, 1, 10, 9, 0, 0, DateTimeKind.Utc);

        await Approve(requestorId, directPermissions: ["glucose.read"], accessEndsAt: end);

        (await _dbContext.TenantMembers.AsNoTracking().SingleAsync(m => m.SubjectId == requestorId)).AccessEndsAt.Should().Be(end);
    }

    [Fact]
    public async Task Approve_ofAnOwnerWhoseAccessWouldEnd_writesNothing()
    {
        var requestorId = await SeedPendingRequestAsync();
        var ownerRole = new TenantRoleEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = _tenantId,
            Name = "Owner",
            Slug = RoleSeeds.Owner,
            Permissions = ["*"],
            IsSystem = true,
        };
        _dbContext.TenantRoles.Add(ownerRole);
        await _dbContext.SaveChangesAsync();

        var result = await Approve(requestorId, roleIds: [ownerRole.Id], accessEndsAt: new DateTime(2099, 1, 10, 9, 0, 0, DateTimeKind.Utc));

        result.Outcome.Should().Be(ApproveAccessRequestOutcome.OwnerAccessEnds);
        await ShouldBeLeftPendingAsync(requestorId);
    }

    [Fact]
    public async Task Approve_whenTheMembershipCannotBeWritten_leavesTheSubjectPending()
    {
        var requestorId = await SeedPendingRequestAsync();

        var act = () => Approve(requestorId, roleIds: [Guid.CreateVersion7()]);

        await act.Should().ThrowAsync<DbUpdateException>();
        var subject = await _dbContext.Subjects.AsNoTracking().SingleAsync(s => s.Id == requestorId);
        subject.IsActive.Should().BeFalse();
        subject.ApprovalStatus.Should().Be("Pending");
        (await _dbContext.TenantMembers.AnyAsync(m => m.SubjectId == requestorId)).Should().BeFalse();
    }

    [Fact]
    public async Task Approve_whenTheSubjectIsAlreadyAMember_leavesItPending()
    {
        var requestorId = await SeedPendingRequestAsync();
        _dbContext.TenantMembers.Add(new TenantMemberEntity
        {
            Id = Guid.CreateVersion7(), TenantId = _tenantId, SubjectId = requestorId,
        });
        await _dbContext.SaveChangesAsync();

        var result = await Approve(requestorId, directPermissions: ["glucose.read"]);

        result.Outcome.Should().Be(ApproveAccessRequestOutcome.AlreadyMember);
        (await _dbContext.Subjects.AsNoTracking().SingleAsync(s => s.Id == requestorId))
            .ApprovalStatus.Should().Be("Pending");
    }

    [Fact]
    public async Task Approve_recountsTheTeamStaffOfTheSiteAndARefusalDoesNot()
    {
        var already = await SeedPendingRequestAsync();
        _dbContext.TenantMembers.Add(new TenantMemberEntity { Id = Guid.CreateVersion7(), TenantId = _tenantId, SubjectId = already });
        await _dbContext.SaveChangesAsync();
        (await Approve(already, directPermissions: ["glucose.read"])).Outcome.Should().Be(ApproveAccessRequestOutcome.AlreadyMember);
        RecountedSite(Times.Never());

        (await Approve(await SeedPendingRequestAsync(), directPermissions: ["glucose.read"])).Outcome
            .Should().Be(ApproveAccessRequestOutcome.Approved);

        RecountedSite(Times.Once());
    }

    private void RecountedSite(Times times) =>
        _teams.Verify(t => t.ListAccessOfTenantAsync(_tenantId, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), times);

    [Fact]
    public async Task Approve_whenTheRolesExceedTheApprover_writesNothing()
    {
        var requestorId = await SeedPendingRequestAsync();
        var refusal = RoleGrantValidation.Refused(RoleGrantValidation.ExceedsGranter, "no");
        _roles
            .Setup(s => s.ValidateRoleGrantAsync(
                It.IsAny<Guid>(), It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<IReadOnlyCollection<string>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(refusal);

        var result = await Approve(requestorId, roleIds: [Guid.CreateVersion7()]);

        result.Should().Be(new ApproveAccessRequestResult(ApproveAccessRequestOutcome.GrantRefused, refusal.Refusal));
        (await _dbContext.Subjects.AsNoTracking().SingleAsync(s => s.Id == requestorId))
            .ApprovalStatus.Should().Be("Pending");
        (await _dbContext.TenantMembers.AnyAsync(m => m.SubjectId == requestorId)).Should().BeFalse();
    }

    [Theory]
    [InlineData("glucose.destroy", GrantCeilingViolation.UnknownPermission)]
    [InlineData("api:*:read", GrantCeilingViolation.UnknownPermission)]
    [InlineData(Scope.AuditManage, GrantCeilingViolation.ExceedsGranter)]
    [InlineData(Scope.FullAccess, GrantCeilingViolation.ExceedsGranter)]
    public async Task Approve_withADirectPermissionTheApproverMayNotGive_writesNothing(string permission, string code)
    {
        var requestorId = await SeedPendingRequestAsync();

        var result = await _service.ApproveAsync(
            requestorId, _tenantId, [], [Scope.GlucoseRead, permission], limitTo24Hours: false, accessEndsAt: null,
            [Scope.MembersManage, Scope.GlucoseRead], Approver, caller: null);

        result.Outcome.Should().Be(ApproveAccessRequestOutcome.GrantRefused);
        result.Refusal!.Code.Should().Be(code);
        result.Refusal.Description.Should().Contain(permission);
        await ShouldBeLeftPendingAsync(requestorId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Approve_withTheLimitAndAccessItDoesNotApplyTo_writesNothing(bool throughARole)
    {
        var requestorId = await SeedPendingRequestAsync();
        var roleId = Guid.CreateVersion7();
        _roles
            .Setup(s => s.GetRolePermissionsAsync(
                _tenantId, It.Is<IReadOnlyCollection<Guid>>(ids => ids.Contains(roleId)), It.IsAny<CancellationToken>()))
            .ReturnsAsync([Scope.TenantSettings]);

        var result = await Approve(
            requestorId,
            roleIds: throughARole ? [roleId] : [],
            directPermissions: throughARole ? null : [Scope.TenantSettings],
            limitTo24Hours: true);

        result.Outcome.Should().Be(ApproveAccessRequestOutcome.ExemptFromHistoryClamp);
        await ShouldBeLeftPendingAsync(requestorId);
    }

    private async Task ShouldBeLeftPendingAsync(Guid requestorId)
    {
        (await _dbContext.Subjects.AsNoTracking().SingleAsync(s => s.Id == requestorId))
            .ApprovalStatus.Should().Be("Pending");
        (await _dbContext.TenantMembers.AnyAsync(m => m.SubjectId == requestorId)).Should().BeFalse();
    }

    [Fact]
    public async Task Approve_withNothingToGrant_writesNothing()
    {
        var requestorId = await SeedPendingRequestAsync();

        var result = await Approve(requestorId);

        result.Outcome.Should().Be(ApproveAccessRequestOutcome.NothingGranted);
        (await _dbContext.Subjects.AsNoTracking().SingleAsync(s => s.Id == requestorId))
            .ApprovalStatus.Should().Be("Pending");
    }

    [Fact]
    public async Task Approve_ofASubjectThatIsNotPending_isNotFound()
    {
        var requestorId = await SeedPendingRequestAsync(approvalStatus: "Approved");

        (await Approve(requestorId, directPermissions: ["glucose.read"])).Outcome
            .Should().Be(ApproveAccessRequestOutcome.NotFound);
        (await Approve(Guid.CreateVersion7(), directPermissions: ["glucose.read"])).Outcome
            .Should().Be(ApproveAccessRequestOutcome.NotFound);
    }

    [Fact]
    public async Task Approve_decidesTheRequestTheSubjectFiledOnThatTenant()
    {
        var requestorId = await SeedPendingRequestAsync();
        var requestId = await FileRequestAsync(requestorId);

        (await Approve(requestorId, directPermissions: ["glucose.read"])).Outcome.Should().Be(ApproveAccessRequestOutcome.Approved);

        var request = await _dbContext.MembershipRequests.AsNoTracking().SingleAsync(r => r.Id == requestId);
        request.Status.Should().Be(MembershipRequestRecord.Approved, "the owner must not be left a request for a member");
        request.DecidedBySubjectId.Should().Be(Approver);
    }

    [Fact]
    public async Task Approve_byAnAdministratorWithNoSubject_decidesTheRequestWithNoDecider()
    {
        var requestorId = await SeedPendingRequestAsync();
        var requestId = await FileRequestAsync(requestorId);

        (await _service.ApproveAsync(requestorId, _tenantId, [], ["glucose.read"], limitTo24Hours: false, accessEndsAt: null, Granter, decidedBySubjectId: null, caller: null))
            .Outcome.Should().Be(ApproveAccessRequestOutcome.Approved);

        var request = await _dbContext.MembershipRequests.AsNoTracking().SingleAsync(r => r.Id == requestId);
        request.Status.Should().Be(MembershipRequestRecord.Approved);
        request.DecidedBySubjectId.Should().BeNull();
    }

    [Fact]
    public async Task Approve_ofARequestMadeOnAnotherSite_writesNothing()
    {
        var requestorId = await SeedPendingRequestAsync(madeOn: await SeedTenantAsync("other"));

        var result = await Approve(requestorId, directPermissions: ["glucose.read"]);

        result.Outcome.Should().Be(ApproveAccessRequestOutcome.SiteMismatch);
        await ShouldBeLeftPendingAsync(requestorId);
    }

    [Fact]
    public async Task Approve_logsTheSubjectByIdAndNotByNameOrUsername()
    {
        var requestorId = await SeedPendingRequestAsync(username: "sam-login");

        (await Approve(requestorId, directPermissions: ["glucose.read"])).Outcome.Should().Be(ApproveAccessRequestOutcome.Approved);

        _log.Messages.Should().ContainSingle(m => m.Contains(requestorId.ToString()));
        _log.Text.Should().NotContain(t => t.Contains("Requestor") || t.Contains("sam-login"));
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("same", null)]
    [InlineData("other", ApproveAccessRequestOutcome.SiteMismatch)]
    public async Task TheSiteOfARequest_isTheOneItNames_andNoOther(string? chosen, ApproveAccessRequestOutcome? refusal)
    {
        var other = await SeedTenantAsync("other");
        var requestorId = await SeedPendingRequestAsync();

        var site = await _service.ResolveSiteAsync(
            requestorId, chosen switch { null => null, "same" => _tenantId, _ => other });

        site.Should().Be((refusal is null ? _tenantId : (Guid?)null, refusal));
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, false, false)]
    public async Task TheSiteOfARequestThatNamesNone_isThatOfItsMembershipRequest_andNeverGuessed(
        bool filedHere, bool severalSites, bool known)
    {
        if (severalSites)
            await SeedTenantAsync("other");
        var requestorId = await SeedPendingRequestAsync(madeOn: Guid.Empty);
        if (filedHere)
            await FileRequestAsync(requestorId);

        (await _service.ResolveSiteAsync(requestorId, null)).Should().Be(
            known ? (_tenantId, (ApproveAccessRequestOutcome?)null) : (null, ApproveAccessRequestOutcome.SiteRequired));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARequestWhoseSiteIsGone_needsOneThatExists(bool deletionStarted)
    {
        await SeedTenantAsync("other");
        var gone = deletionStarted ? await SeedTenantAsync("going", deletionStarted: true) : Guid.CreateVersion7();
        var requestorId = await SeedPendingRequestAsync(madeOn: gone);

        (await _service.ResolveSiteAsync(requestorId, null)).Refusal.Should().Be(ApproveAccessRequestOutcome.SiteRequired);
        (await _service.ResolveSiteAsync(requestorId, gone)).Refusal.Should().Be(ApproveAccessRequestOutcome.SiteNotFound);
        (await _service.ResolveSiteAsync(requestorId, _tenantId)).Should().Be((_tenantId, null));
        (await Approve(requestorId, directPermissions: ["glucose.read"])).Outcome.Should().Be(ApproveAccessRequestOutcome.Approved);
        (await _dbContext.TenantMembers.AsNoTracking().SingleAsync(m => m.SubjectId == requestorId)).TenantId.Should().Be(_tenantId);
    }

    [Fact]
    public async Task ASubjectThatIsNotPending_hasNoSiteToAnswerFor() =>
        (await _service.ResolveSiteAsync(await SeedPendingRequestAsync(approvalStatus: "Approved"), _tenantId))
            .Should().Be((null, ApproveAccessRequestOutcome.NotFound));

    [Fact]
    public async Task ThePendingRequests_eachCarryTheirOwnSite()
    {
        var other = await SeedTenantAsync("other");
        var here = await SeedPendingRequestAsync();
        var elsewhere = await SeedPendingRequestAsync(madeOn: other);
        var filed = await SeedPendingRequestAsync(madeOn: Guid.Empty);
        await FileRequestAsync(filed);
        var unknown = await SeedPendingRequestAsync(madeOn: Guid.Empty);
        foreach (var subject in new[] { here, elsewhere, filed, unknown })
            _dbContext.PasskeyCredentials.Add(new PasskeyCredentialEntity
            {
                Id = Guid.CreateVersion7(), SubjectId = subject, CredentialId = subject.ToByteArray(), PublicKey = [1],
            });
        await _dbContext.SaveChangesAsync();

        (await _service.ListPendingAsync()).Select(r => (r.Requester.Id, r.Site?.Id)).Should().BeEquivalentTo(
            new (Guid, Guid?)[] { (here, _tenantId), (elsewhere, other), (filed, _tenantId), (unknown, null) });
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Approve_byASubjectWhoIsNoActiveAdministratorUnderTheLocks_writesNothing(bool active, bool admin)
    {
        var requestorId = await SeedPendingRequestAsync();
        await _dbContext.Subjects.Where(s => s.Id == Approver)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.IsActive, active).SetProperty(x => x.IsPlatformAdmin, admin));

        (await Approve(requestorId, directPermissions: ["glucose.read"])).Outcome
            .Should().Be(ApproveAccessRequestOutcome.ApproverNoLongerAdmin);
        await ShouldBeLeftPendingAsync(requestorId);
    }

    [Fact]
    public async Task Approve_intoASiteWhoseDeletionStartsMeanwhile_writesNothing()
    {
        var requestorId = await SeedPendingRequestAsync();
        _roles
            .Setup(s => s.ValidateRoleGrantAsync(
                It.IsAny<Guid>(), It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<IReadOnlyCollection<string>>(),
                It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                await _dbContext.Tenants.Where(t => t.Id == _tenantId)
                    .ExecuteUpdateAsync(t => t.SetProperty(x => x.DeletionStartedAt, DateTime.UtcNow));
                return RoleGrantValidation.Valid;
            });

        (await Approve(requestorId, directPermissions: ["glucose.read"])).Outcome.Should().Be(ApproveAccessRequestOutcome.SiteNotFound);
        await ShouldBeLeftPendingAsync(requestorId);
    }

    private async Task<Guid> SeedTenantAsync(string slug, bool deletionStarted = false)
    {
        var id = Guid.CreateVersion7();
        _dbContext.Tenants.Add(new TenantEntity
        {
            Id = id, Slug = slug, DisplayName = slug, DeletionStartedAt = deletionStarted ? DateTime.UtcNow : null,
        });
        await _dbContext.SaveChangesAsync();
        return id;
    }

    private async Task<Guid> FileRequestAsync(Guid subjectId)
    {
        var request = new MembershipRequestEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = _tenantId,
            SubjectId = subjectId,
            Status = MembershipRequestRecord.Pending,
            CreatedAt = DateTime.UtcNow,
        };
        _dbContext.MembershipRequests.Add(request);
        await _dbContext.SaveChangesAsync();
        return request.Id;
    }

    private Task<ApproveAccessRequestResult> Approve(
        Guid subjectId,
        List<Guid>? roleIds = null,
        List<string>? directPermissions = null,
        bool limitTo24Hours = false,
        DateTime? accessEndsAt = null) =>
        _service.ApproveAsync(subjectId, _tenantId, roleIds ?? [], directPermissions, limitTo24Hours, accessEndsAt, Granter, Approver, caller: null);

    /// <param name="madeOn">The site of the request: this one when null, and not known when empty.</param>
    private async Task<Guid> SeedPendingRequestAsync(
        string approvalStatus = "Pending", string? username = null, Guid? madeOn = null)
    {
        var subjectId = Guid.CreateVersion7();
        _dbContext.Subjects.Add(new SubjectEntity
        {
            Id = subjectId,
            Name = "Requestor",
            Username = username,
            IsActive = false,
            ApprovalStatus = approvalStatus,
            AccessRequestTenantId = madeOn == Guid.Empty ? null : madeOn ?? _tenantId,
        });
        await _dbContext.SaveChangesAsync();
        return subjectId;
    }

    private async Task SeedMemberAsync(string? membershipUsername, string? subjectUsername = null)
    {
        var subjectId = Guid.CreateVersion7();
        _dbContext.Subjects.Add(new SubjectEntity { Id = subjectId, Name = $"holder-{subjectId:N}", Username = subjectUsername, IsActive = true });
        _dbContext.TenantMembers.Add(new TenantMemberEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = _tenantId,
            SubjectId = subjectId,
            Username = membershipUsername,
        });
        await _dbContext.SaveChangesAsync();
    }

    private async Task<(string? Membership, string? Subject)> UsernamesAsync(Guid subjectId) =>
        ((await _dbContext.TenantMembers.AsNoTracking().SingleAsync(m => m.SubjectId == subjectId)).Username,
            (await _dbContext.Subjects.AsNoTracking().SingleAsync(s => s.Id == subjectId)).Username);

    [Fact]
    public async Task Approve_writesTheRequestsUsernameOnTheMembership()
    {
        var requestorId = await SeedPendingRequestAsync(username: "sam");

        (await Approve(requestorId, directPermissions: ["glucose.read"])).Outcome.Should().Be(ApproveAccessRequestOutcome.Approved);

        (await UsernamesAsync(requestorId)).Should().Be(("sam", "sam"));
    }

    [Theory]
    [InlineData("sam", null)]
    [InlineData(null, "sam")]
    public async Task Approve_whenAMemberHoldsTheUsername_givesTheMembershipAndTheSubjectTheFirstFreeVariant(
        string? membershipUsername, string? subjectUsername)
    {
        var requestorId = await SeedPendingRequestAsync(username: "sam");
        await SeedMemberAsync(membershipUsername, subjectUsername);

        (await Approve(requestorId, directPermissions: ["glucose.read"])).Outcome.Should().Be(ApproveAccessRequestOutcome.Approved);

        (await UsernamesAsync(requestorId)).Should().Be(("sam-2", "sam-2"));
    }

    [Fact]
    public async Task Approve_keepsAFreeUsernameThatBreaksTheRules()
    {
        var requestorId = await SeedPendingRequestAsync(username: "josé-smith");

        await Approve(requestorId, directPermissions: ["glucose.read"]);

        (await UsernamesAsync(requestorId)).Should().Be(("josé-smith", "josé-smith"));
    }

    [Fact]
    public async Task Approve_whenAMemberHoldsAUsernameThatBreaksTheRules_givesTheFirstFreeOneMadeFromIt()
    {
        var requestorId = await SeedPendingRequestAsync(username: "josé-smith");
        await SeedMemberAsync("josé-smith");

        await Approve(requestorId, directPermissions: ["glucose.read"]);

        (await UsernamesAsync(requestorId)).Should().Be(("jose-smith", "jose-smith"));
    }

    [Fact]
    public async Task Approve_ofARequestWithNoUsername_makesOneFromItsName()
    {
        var requestorId = await SeedPendingRequestAsync();

        await Approve(requestorId, directPermissions: ["glucose.read"]);

        (await UsernamesAsync(requestorId)).Should().Be(("requestor", "requestor"));
    }
}
