using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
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

        _controller = new AccessRequestController(
            new SubjectRepository(_dbContext.AsFactory(), AccountLinkRoutes.Off, time: TimeProvider.System),
            _subjectDeletion.Object,
            _accessRequests.Object,
            SettableTenantAccessor.Resolved(_tenantId),
            new TenantRepository(_dbContext.AsFactory()),
            _log)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    Items = { ["AuthContext"] = new AuthContext { IsAuthenticated = true, SubjectId = _approverId } },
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
    [InlineData(ApproveAccessRequestOutcome.MadeElsewhere, typeof(ObjectResult), 409)]
    [InlineData(ApproveAccessRequestOutcome.SiteUnknown, typeof(ObjectResult), 409)]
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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Approve_passesTheRequestAndTheResolvedTenantOn(bool limitTo24Hours)
    {
        var subjectId = Guid.CreateVersion7();
        SetupApprove(new ApproveAccessRequestResult(ApproveAccessRequestOutcome.Approved));

        await _controller.Approve(
            subjectId,
            new ApproveAccessRequestRequest { DirectPermissions = ["glucose.read"], LimitTo24Hours = limitTo24Hours },
            CancellationToken.None);

        _accessRequests.Verify(
            s => s.ApproveAsync(
                subjectId, _tenantId, It.IsAny<List<Guid>>(), It.Is<List<string>?>(p => p!.SequenceEqual(new[] { "glucose.read" })),
                limitTo24Hours, null, It.IsAny<IReadOnlyCollection<string>>(), _approverId, It.IsAny<CallerStanding?>(), It.IsAny<CancellationToken>()),
            Times.Once());
    }

    [Fact]
    public async Task Approve_byAnAdministratorCredentialThatNamesNoSubject_isApprovedWithNoDecider()
    {
        var subjectId = Guid.CreateVersion7();
        SetupApprove(new ApproveAccessRequestResult(ApproveAccessRequestOutcome.Approved));
        _controller.HttpContext.Items["AuthContext"] = new AuthContext { IsAuthenticated = true, IsPlatformAdmin = true };

        var result = await _controller.Approve(
            subjectId, new ApproveAccessRequestRequest { DirectPermissions = ["glucose.read"] }, CancellationToken.None);

        result.Should().BeOfType<OkResult>();
        _accessRequests.Verify(
            s => s.ApproveAsync(
                subjectId, _tenantId, It.IsAny<List<Guid>>(), It.IsAny<List<string>?>(), It.IsAny<bool>(),
                It.IsAny<DateTime?>(), It.IsAny<IReadOnlyCollection<string>>(), null, It.IsAny<CallerStanding?>(), It.IsAny<CancellationToken>()),
            Times.Once());
    }

    [Fact]
    public async Task Approve_givesNoMoreThanTheApproverMayGive()
    {
        var subjectId = Guid.CreateVersion7();
        var end = new DateTime(2027, 1, 10, 9, 0, 0, DateTimeKind.Utc);
        var ceiling = new GrantCeiling(new HashSet<string> { "glucose.read" }, end, HistoryClamped: true);
        SetupApprove(new ApproveAccessRequestResult(ApproveAccessRequestOutcome.Approved));
        _controller.HttpContext.SetGrantCeiling(ceiling);

        await _controller.Approve(
            subjectId,
            new ApproveAccessRequestRequest { DirectPermissions = ["glucose.read"], LimitTo24Hours = false },
            CancellationToken.None);

        _accessRequests.Verify(
            s => s.ApproveAsync(
                subjectId, _tenantId, It.IsAny<List<Guid>>(), It.IsAny<List<string>?>(), true, end, ceiling.Scopes, _approverId,
                It.IsAny<CallerStanding?>(),
                It.IsAny<CancellationToken>()),
            Times.Once());
    }

    [Fact]
    public async Task Approve_byAMemberWhoseAccessComesFromATeam_isRefused()
    {
        _controller.HttpContext.SetGrantCeiling(null);

        var result = await _controller.Approve(
            Guid.CreateVersion7(), new ApproveAccessRequestRequest { DirectPermissions = ["glucose.read"] }, CancellationToken.None);

        GrantCeilingAssertions.ShouldRefuseAsAccessFromTeam(result);
        _accessRequests.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ThePendingRequests_nameTheirSite_andOnlyThoseOfThisOneCanBeApprovedHere()
    {
        var other = Guid.CreateVersion7();
        _dbContext.Tenants.Add(new TenantEntity { Id = other, Slug = "other", DisplayName = "Other site" });
        var here = await SeedPendingRequestAsync(_tenantId);
        var elsewhere = await SeedPendingRequestAsync(other);
        var unknown = await SeedPendingRequestAsync();
        _accessRequests
            .Setup(s => s.IsMadeOnAsync(It.Is<SubjectRecord>(r => r.Id == here), _tenantId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var answer = await _controller.GetPendingRequests(CancellationToken.None);

        answer.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeAssignableTo<List<AccessRequestDto>>()
            .Which.Select(r => (r.SubjectId, r.SiteName, r.CanApproveHere)).Should().BeEquivalentTo(new[]
            {
                (here, "Test", true), (elsewhere, "Other site", false), (unknown, (string?)null, false),
            });
    }

    private void SetupApprove(ApproveAccessRequestResult result) =>
        _accessRequests
            .Setup(s => s.ApproveAsync(
                It.IsAny<Guid>(), It.IsAny<Guid?>(), It.IsAny<List<Guid>>(), It.IsAny<List<string>?>(),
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
