using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Nocturne.API.Controllers.V4.PlatformAdmin;
using Nocturne.API.Extensions;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.Core.Contracts.Identity;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Logging;
using Xunit;

using Nocturne.Infrastructure.Data.Repositories;

namespace Nocturne.API.Tests.Controllers.V4.PlatformAdmin;

/// <summary>
/// How the approve action answers what the service reports, and which owners the deny path
/// archives the pending-request notification for.
/// </summary>
[Trait("Category", "Unit")]
public sealed class AccessRequestControllerTests : IDisposable
{
    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _dbContext;
    private readonly Mock<IAccessRequestService> _accessRequests = new();
    private readonly Mock<ISubjectDeletion> _subjectDeletion = new();
    private readonly Mock<ITenantRoleService> _roles = new();
    private readonly Mock<ITenantMemberService> _members = new();
    private readonly ListLogger<AccessRequestController> _log = new();
    private readonly AccessRequestController _controller;

    private readonly Guid _tenantId = Guid.CreateVersion7();
    private readonly Guid _approverId = Guid.CreateVersion7();

    public AccessRequestControllerTests()
    {
        _db = TestDbContextFactory.CreateSqlite();
        _dbContext = _db.CreateContext(_tenantId);
        _subjectDeletion
            .Setup(s => s.DeletePendingAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SubjectDeletionOutcome(new SubjectChange.Changed(), []));

        SiteIs(_tenantId);

        _controller = new AccessRequestController(
            new SubjectRepository(_dbContext.AsFactory(), AccountLinkRoutes.Off, time: TimeProvider.System),
            _subjectDeletion.Object,
            _accessRequests.Object,
            _roles.Object,
            _log)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    RequestServices = TestRequestServices.Build(
                        clamped: false, also: services => services.AddActiveSubjects().AddSingleton(_members.Object)),
                    Items = { ["AuthContext"] = Caller(AuthType.SessionCookie) },
                },
            },
        };

        _dbContext.Tenants.Add(new TenantEntity
        {
            Id = _tenantId,
            Slug = "test",
            DisplayName = "Test",
        });
        _dbContext.SaveChanges();
    }

    public void Dispose()
    {
        _dbContext.Dispose();
        _db.Dispose();
    }

    [Theory]
    [InlineData(ApproveAccessRequestOutcome.Approved, typeof(OkResult), null)]
    [InlineData(ApproveAccessRequestOutcome.NotFound, typeof(NotFoundResult), null)]
    [InlineData(ApproveAccessRequestOutcome.NothingGranted, typeof(ObjectResult), 400)]
    [InlineData(ApproveAccessRequestOutcome.AlreadyMember, typeof(ObjectResult), 409)]
    [InlineData(ApproveAccessRequestOutcome.SiteMismatch, typeof(ObjectResult), 409)]
    [InlineData(ApproveAccessRequestOutcome.SiteRequired, typeof(ObjectResult), 400)]
    [InlineData(ApproveAccessRequestOutcome.SiteNotFound, typeof(ObjectResult), 400)]
    [InlineData(ApproveAccessRequestOutcome.ExemptFromHistoryClamp, typeof(ObjectResult), 400)]
    [InlineData(ApproveAccessRequestOutcome.OwnerAccessEnds, typeof(ObjectResult), 400)]
    public async Task Approve_answersWhatTheServiceReports(
        ApproveAccessRequestOutcome outcome, Type resultType, int? status)
    {
        SetupApprove(new ApproveAccessRequestResult(outcome));

        var result = await _controller.Approve(
            Guid.CreateVersion7(), new ApproveAccessRequestRequest(), CancellationToken.None);

        result.Should().BeOfType(resultType);
        if (status is { } code)
            ((ObjectResult)result).StatusCode.Should().Be(code);
    }

    [Fact]
    public async Task Approve_byAnApproverWhoIsNoAdministratorAnyMore_isChallenged()
    {
        SetupApprove(new ApproveAccessRequestResult(ApproveAccessRequestOutcome.ApproverNoLongerAdmin));

        (await _controller.Approve(Guid.CreateVersion7(), new ApproveAccessRequestRequest(), CancellationToken.None))
            .Should().BeOfType<ChallengeResult>();
    }

    [Theory]
    [InlineData(RoleGrantValidation.ForeignRole, 400, "Bad Request")]
    [InlineData(RoleGrantValidation.ExceedsGranter, 403, "Forbidden")]
    [InlineData(GrantCeilingViolation.UnknownPermission, 400, "Bad Request")]
    public async Task Approve_answersARefusedGrantByItsCode(string code, int status, string title)
    {
        SetupApprove(new ApproveAccessRequestResult(
            ApproveAccessRequestOutcome.GrantRefused, new RoleGrantRefusal(code, "refused")));

        var result = await _controller.Approve(
            Guid.CreateVersion7(), new ApproveAccessRequestRequest(), CancellationToken.None);

        var problem = result.Should().BeOfType<ObjectResult>().Subject;
        problem.StatusCode.Should().Be(status);
        problem.Value.Should().BeOfType<ProblemDetails>().Which.Should().BeEquivalentTo(
            new { Detail = "refused", Title = title, Status = status });
    }

    /// <summary>The approver, signed in at <paramref name="openTenant"/>, or at the server's own address.</summary>
    private AuthContext Caller(AuthType type, Guid? openTenant = null) => new()
    {
        IsAuthenticated = true,
        IsPlatformAdmin = true,
        AuthType = type,
        SubjectId = type is AuthType.InstanceKey ? null : _approverId,
        SessionId = LiveSession.Id,
        TenantId = openTenant,
    };

    private void SignIn(AuthType type, Guid? openTenant = null) =>
        _controller.HttpContext.Items["AuthContext"] = Caller(type, openTenant);

    /// <summary>Gives the approver a membership of the request's site: directly, or through a team only.</summary>
    private void JoinTheSite(bool direct, IEnumerable<string> permissions, DateTime? ends = null, bool limited = false)
    {
        var access = new TenantMemberAccess(permissions.ToHashSet(), limited, ends);
        _members
            .Setup(m => m.GetMembershipFactsAsync(_approverId, _tenantId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TenantMembershipFacts(Guid.CreateVersion7(), access, direct ? access : null, null));
    }

    private void SiteIs(Guid? site, ApproveAccessRequestOutcome? refusal = null) =>
        _accessRequests
            .Setup(s => s.ResolveSiteAsync(It.IsAny<Guid>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((site, refusal));

    private sealed record Given(Guid Tenant, bool Limited, DateTime? Ends, IReadOnlyCollection<string> Scopes, Guid? By, CallerStanding? Caller);

    /// <summary>What an approval of glucose reading hands the service.</summary>
    private async Task<Given> GiveAsync()
    {
        Given? given = null;
        _accessRequests
            .Setup(s => s.ApproveAsync(
                It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<List<Guid>>(), It.IsAny<List<string>?>(),
                It.IsAny<bool>(), It.IsAny<DateTime?>(), It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<Guid?>(), It.IsAny<CallerStanding?>(), It.IsAny<CancellationToken>()))
            .Callback((Guid _, Guid tenant, List<Guid> _, List<string>? _, bool limited, DateTime? ends,
                IReadOnlyCollection<string> scopes, Guid? by, CallerStanding? caller, CancellationToken _) =>
                given = new Given(tenant, limited, ends, scopes, by, caller))
            .ReturnsAsync(new ApproveAccessRequestResult(ApproveAccessRequestOutcome.Approved));

        (await _controller.Approve(
                Guid.CreateVersion7(), new ApproveAccessRequestRequest { DirectPermissions = ["glucose.read"] }, CancellationToken.None))
            .Should().BeOfType<OkResult>();
        return given!;
    }

    public static TheoryData<bool> AtTheOpenSiteOrNot => new() { true, false };

    [Theory]
    [MemberData(nameof(AtTheOpenSiteOrNot))]
    public async Task AnApproverWithDirectAccess_givesWhatThatAccessGives_alsoWhenItIsLessThanData(bool atTheSite)
    {
        SignIn(AuthType.SessionCookie, atTheSite ? _tenantId : Guid.CreateVersion7());
        var ends = new DateTime(2099, 1, 10, 9, 0, 0, DateTimeKind.Utc);
        JoinTheSite(direct: true, [Scope.GlucoseRead, Scope.MembersInvite], ends, limited: true);

        var given = await GiveAsync();

        given.Tenant.Should().Be(_tenantId);
        given.Ends.Should().Be(ends);
        given.Limited.Should().BeTrue();
        given.By.Should().Be(_approverId);
        Scope.ValidateGrant([Scope.GlucoseRead, Scope.MembersInvite], given.Scopes).Should().BeNull();
        Scope.ValidateGrant([Scope.TreatmentsRead], given.Scopes).Should().NotBeNull();

        var same = new TenantMemberAccess(new HashSet<string> { Scope.GlucoseRead, Scope.MembersInvite }, true, ends);
        var less = new TenantMemberAccess(new HashSet<string> { Scope.GlucoseRead }, true, ends);
        given.Caller!.SubjectId.Should().Be(_approverId);
        given.Caller.Covers(new TenantMembershipFacts(Guid.Empty, same, same, null)).Should().BeTrue();
        given.Caller.Covers(new TenantMembershipFacts(Guid.Empty, less, less, null)).Should().BeFalse();
        given.Caller.Covers(new TenantMembershipFacts(Guid.Empty, same, null, null)).Should().BeFalse("a team's access gives nothing on");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("team")]
    public async Task AnApproverWithNoDirectAccess_givesDataOnly(string? through)
    {
        if (through is not null)
            JoinTheSite(direct: false, [Scope.GlucoseRead]);

        var given = await GiveAsync();

        given.Limited.Should().BeFalse();
        given.Ends.Should().BeNull();
        given.Caller.Should().BeNull();
        foreach (var permission in Scope.PermissionAtoms.Append(Scope.FullAccess))
            (Scope.ValidateGrant([permission], given.Scopes) is null).Should().Be(Scope.IsDataOnly([permission]), permission);
    }

    [Fact]
    public async Task TheInstanceKey_givesAnything_withNoDecider()
    {
        SignIn(AuthType.InstanceKey);

        var given = await GiveAsync();

        given.Scopes.Should().Equal(Scope.FullAccess);
        given.By.Should().BeNull();
        given.Caller.Should().BeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task APlatformAccessVisit_givesAnything_onThatSiteOnly(bool toThisSite)
    {
        SignIn(AuthType.PlatformAccess, toThisSite ? _tenantId : Guid.CreateVersion7());

        (await GiveAsync()).Scopes.Contains(Scope.FullAccess).Should().Be(toThisSite);
    }

    [Fact]
    public async Task Approve_handsTheChosenSiteOn_andAnswersItsRefusal()
    {
        var chosen = Guid.CreateVersion7();
        SiteIs(null, ApproveAccessRequestOutcome.SiteMismatch);

        var result = await _controller.Approve(
            _approverId, new ApproveAccessRequestRequest { DirectPermissions = ["glucose.read"], TenantId = chosen }, CancellationToken.None);

        result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(409);
        _accessRequests.Verify(s => s.ResolveSiteAsync(_approverId, chosen, It.IsAny<CancellationToken>()), Times.Once());
        _accessRequests.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Approve_byAnApproverWhoLostAccessMeanwhile_isJudgedAgainOnWhatTheyHold(bool stillMember)
    {
        JoinTheSite(direct: true, ["*"]);
        var asked = 0;
        IReadOnlyCollection<string>? scopes = null;
        _accessRequests
            .Setup(s => s.ApproveAsync(
                It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<List<Guid>>(), It.IsAny<List<string>?>(),
                It.IsAny<bool>(), It.IsAny<DateTime?>(), It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<Guid?>(), It.IsAny<CallerStanding?>(), It.IsAny<CancellationToken>()))
            .Returns((Guid _, Guid _, List<Guid> _, List<string>? _, bool _, DateTime? _,
                IReadOnlyCollection<string> given, Guid? _, CallerStanding? _, CancellationToken _) =>
            {
                scopes = given;
                if (asked++ > 0)
                    return Task.FromResult(new ApproveAccessRequestResult(ApproveAccessRequestOutcome.Approved));
                if (stillMember)
                    JoinTheSite(direct: true, [Scope.GlucoseRead]);
                else
                    _members.Reset();
                throw new CallerAccessLoweredException(stillMember);
            });

        var result = await _controller.Approve(
            Guid.CreateVersion7(), new ApproveAccessRequestRequest { DirectPermissions = ["glucose.read"] }, CancellationToken.None);

        result.Should().BeOfType<OkResult>();
        asked.Should().Be(2);
        scopes.Should().NotContain(Scope.FullAccess);
        Scope.ValidateGrant([Scope.TreatmentsRead], scopes!).Should().Match<GrantCeilingViolation?>(
            v => (v == null) == !stillMember, "without a membership the rule is data, with one it is what the membership gives");
    }

    [Fact]
    public async Task TheGrantOptions_areTheRolesOfTheSite_judgedByWhatTheApproverMayGiveThere()
    {
        _roles
            .Setup(r => r.GetRolesAsync(_tenantId, It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid _, IReadOnlyCollection<string> scopes, CancellationToken _) =>
            [
                Role("Viewer", [Scope.GlucoseRead], scopes), Role("Admin", [Scope.GlucoseRead, Scope.MembersManage], scopes),
                Role(RoleSeeds.Follower, [.. RoleSeeds.Permissions[RoleSeeds.Follower]], scopes),
            ]);

        var options = (await _controller.GetGrantOptions(Guid.CreateVersion7(), null, CancellationToken.None))
            .Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<AccessRequestGrantOptions>().Subject;

        options.Roles.Select(r => (r.Name, r.CanGrant)).Should().Equal(
            ("Viewer", true), ("Admin", false), (RoleSeeds.Follower, true));
        options.Roles[^1].Should().BeEquivalentTo(new
        {
            Slug = RoleSeeds.Follower,
            Permissions = RoleSeeds.Permissions[RoleSeeds.Follower],
            AccessLevel = RoleAccessLevel.ReadOnly,
        }, "the page says from these what a Follower sees");
        options.DataOnly.Should().BeTrue();
        options.LimitedTo24Hours.Should().BeFalse();
        options.RefusedPermissions.Should().BeEquivalentTo(Scope.AdministrativePermissions.Except([Scope.FullAccess]));
    }

    private static TenantRoleDto Role(string name, List<string> permissions, IReadOnlyCollection<string> scopes) =>
        new(Guid.CreateVersion7(), name, name, null, permissions, true, 0, default, Scope.ValidateGrant(permissions, scopes) is null);

    [Theory]
    [InlineData(ApproveAccessRequestOutcome.NotFound, 404)]
    [InlineData(ApproveAccessRequestOutcome.SiteRequired, 400)]
    [InlineData(ApproveAccessRequestOutcome.SiteMismatch, 409)]
    public async Task TheGrantOptions_ofARequestWithNoSiteToAnswerFor_areRefused(ApproveAccessRequestOutcome refusal, int status)
    {
        SiteIs(null, refusal);

        var result = (await _controller.GetGrantOptions(Guid.CreateVersion7(), null, CancellationToken.None)).Result;

        (result is ObjectResult problem ? problem.StatusCode : ((StatusCodeResult)result!).StatusCode).Should().Be(status);
        _roles.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ThePendingRequests_nameTheirSite()
    {
        var subject = await SeedPendingRequestAsync(_tenantId);
        var requester = (await new SubjectRepository(_dbContext.AsFactory(), AccountLinkRoutes.Off, time: TimeProvider.System)
            .GetAsync(subject, CancellationToken.None))!;
        var site = await new TenantRepository(_dbContext.AsFactory()).GetAsync(_tenantId, CancellationToken.None);
        _accessRequests.Setup(s => s.ListPendingAsync(It.IsAny<CancellationToken>())).ReturnsAsync(
            [new PendingAccessRequest(requester, site), new PendingAccessRequest(requester, null)]);

        (await _controller.GetPendingRequests(CancellationToken.None))
            .Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeAssignableTo<List<AccessRequestDto>>()
            .Which.Select(r => (r.SiteId, r.SiteName)).Should().Equal((_tenantId, "Test"), (null, null));
    }

    private void SetupApprove(ApproveAccessRequestResult result) =>
        _accessRequests
            .Setup(s => s.ApproveAsync(
                It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<List<Guid>>(), It.IsAny<List<string>?>(),
                It.IsAny<bool>(), It.IsAny<DateTime?>(), It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<Guid?>(), It.IsAny<CallerStanding?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(result);

    [Fact]
    public async Task Deny_deletesTheSubjectThroughTheSubjectDeletionThatStopsWhatTheyMade()
    {
        var requestorId = await SeedPendingRequestAsync();

        await _controller.Deny(requestorId, CancellationToken.None);

        _subjectDeletion.Verify(s => s.DeletePendingAsync(requestorId, It.IsAny<CancellationToken>()), Times.Once());
    }

    [Fact]
    public async Task Deny_ofARequestApprovedMeanwhile_isNotFound()
    {
        var requestorId = await SeedPendingRequestAsync();
        _subjectDeletion
            .Setup(s => s.DeletePendingAsync(requestorId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SubjectDeletionOutcome(new SubjectChange.NotFound(), []));

        (await _controller.Deny(requestorId, CancellationToken.None)).Should().BeOfType<NotFoundResult>();
    }

    [Fact]
    public async Task Deny_logsTheSubjectByIdAndNotByNameOrUsername()
    {
        var requestorId = await SeedPendingRequestAsync();

        (await _controller.Deny(requestorId, CancellationToken.None)).Should().BeOfType<OkResult>();

        _log.Messages.Should().ContainSingle(m => m.Contains(requestorId.ToString()));
        _log.Text.Should().NotContain(t => t.Contains("Requestor") || t.Contains("sam-login"));
    }

    [Fact]
    public async Task Deny_isRefusedWithAConflictNamingTheTenantsWhenTheSubjectIsTheirLastOwner()
    {
        var requestorId = await SeedPendingRequestAsync();
        _subjectDeletion
            .Setup(s => s.DeletePendingAsync(requestorId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SubjectDeletionOutcome(
                new SubjectChange.LastOwnerOf([new LastOwnerTenant(_tenantId, "test"), new LastOwnerTenant(Guid.CreateVersion7(), "other")]),
                []));

        var result = await _controller.Deny(requestorId, CancellationToken.None);

        var problem = result.Should().BeOfType<ObjectResult>().Subject;
        problem.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        problem.Value.Should().BeOfType<ProblemDetails>().Which.Detail.Should().Contain("test").And.Contain("other");
    }

    [Fact]
    public async Task Deny_isRefusedWithAConflictWhenTheSubjectIsTheLastActivePlatformAdmin()
    {
        var requestorId = await SeedPendingRequestAsync();
        _subjectDeletion
            .Setup(s => s.DeletePendingAsync(requestorId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SubjectDeletionOutcome(new SubjectChange.LastActivePlatformAdmin(), []));

        var result = await _controller.Deny(requestorId, CancellationToken.None);

        result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status409Conflict);
    }

    private async Task<Guid> SeedPendingRequestAsync(Guid? madeOn = null)
    {
        var subjectId = Guid.CreateVersion7();
        _dbContext.Subjects.Add(new SubjectEntity
        {
            Id = subjectId,
            Name = "Requestor",
            Username = "sam-login",
            IsActive = false,
            ApprovalStatus = "Pending",
            AccessRequestTenantId = madeOn,
        });
        _dbContext.PasskeyCredentials.Add(new PasskeyCredentialEntity
        {
            Id = Guid.CreateVersion7(), SubjectId = subjectId, CredentialId = subjectId.ToByteArray(), PublicKey = [1],
        });
        await _dbContext.SaveChangesAsync();
        return subjectId;
    }
}
