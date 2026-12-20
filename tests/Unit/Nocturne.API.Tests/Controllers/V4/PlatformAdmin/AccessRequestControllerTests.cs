using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Controllers.V4.PlatformAdmin;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.Core.Contracts.Identity;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Tests.Shared.Infrastructure;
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
    private readonly AccessRequestController _controller;

    private readonly Guid _tenantId = Guid.CreateVersion7();
    private readonly Guid _approverId = Guid.CreateVersion7();

    public AccessRequestControllerTests()
    {
        _db = TestDbContextFactory.CreateSqlite();
        _dbContext = _db.CreateContext(_tenantId);
        _subjectDeletion
            .Setup(s => s.DeleteAsync(It.IsAny<Guid>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SubjectDeletionOutcome(new SubjectChange.Changed(), []));

        _controller = new AccessRequestController(
            new SubjectRepository(_dbContext.AsFactory(), AccountLinkRoutes.Off, time: TimeProvider.System),
            _subjectDeletion.Object,
            _accessRequests.Object,
            SettableTenantAccessor.Resolved(_tenantId),
            NullLogger<AccessRequestController>.Instance)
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
    public async Task Approve_answersARefusedRoleGrantByItsCode(string code, int status, string title)
    {
        SetupApprove(new ApproveAccessRequestResult(
            ApproveAccessRequestOutcome.RoleGrantRefused, new RoleGrantRefusal(code, "refused")));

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
            new ApproveAccessRequestRequest { DirectPermissions = ["api:*:read"], LimitTo24Hours = limitTo24Hours },
            CancellationToken.None);

        _accessRequests.Verify(
            s => s.ApproveAsync(
                subjectId, _tenantId, It.IsAny<List<Guid>>(), It.Is<List<string>?>(p => p!.SequenceEqual(new[] { "api:*:read" })),
                limitTo24Hours, It.IsAny<IReadOnlyCollection<string>>(), _approverId, It.IsAny<CancellationToken>()),
            Times.Once());
    }

    [Fact]
    public async Task Approve_byAnAdministratorCredentialThatNamesNoSubject_isApprovedWithNoDecider()
    {
        var subjectId = Guid.CreateVersion7();
        SetupApprove(new ApproveAccessRequestResult(ApproveAccessRequestOutcome.Approved));
        _controller.HttpContext.Items["AuthContext"] = new AuthContext { IsAuthenticated = true, IsPlatformAdmin = true };

        var result = await _controller.Approve(
            subjectId, new ApproveAccessRequestRequest { DirectPermissions = ["api:*:read"] }, CancellationToken.None);

        result.Should().BeOfType<OkResult>();
        _accessRequests.Verify(
            s => s.ApproveAsync(
                subjectId, _tenantId, It.IsAny<List<Guid>>(), It.IsAny<List<string>?>(), It.IsAny<bool>(),
                It.IsAny<IReadOnlyCollection<string>>(), null, It.IsAny<CancellationToken>()),
            Times.Once());
    }

    private void SetupApprove(ApproveAccessRequestResult result) =>
        _accessRequests
            .Setup(s => s.ApproveAsync(
                It.IsAny<Guid>(), It.IsAny<Guid?>(), It.IsAny<List<Guid>>(), It.IsAny<List<string>?>(),
                It.IsAny<bool>(), It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(result);

    [Fact]
    public async Task Deny_deletesTheSubjectThroughTheSubjectDeletionThatStopsWhatTheyMade()
    {
        var requestorId = await SeedPendingRequestAsync();

        await _controller.Deny(requestorId, CancellationToken.None);

        _subjectDeletion.Verify(s => s.DeleteAsync(requestorId, false, It.IsAny<CancellationToken>()), Times.Once());
    }

    [Fact]
    public async Task Deny_isRefusedWithAConflictNamingTheTenantsWhenTheSubjectIsTheirLastOwner()
    {
        var requestorId = await SeedPendingRequestAsync();
        _subjectDeletion
            .Setup(s => s.DeleteAsync(requestorId, false, It.IsAny<CancellationToken>()))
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
            .Setup(s => s.DeleteAsync(requestorId, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SubjectDeletionOutcome(new SubjectChange.LastActivePlatformAdmin(), []));

        var result = await _controller.Deny(requestorId, CancellationToken.None);

        result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status409Conflict);
    }

    private async Task<Guid> SeedPendingRequestAsync()
    {
        var subjectId = Guid.CreateVersion7();
        _dbContext.Subjects.Add(new SubjectEntity
        {
            Id = subjectId,
            Name = "Requestor",
            IsActive = false,
            ApprovalStatus = "Pending",
        });
        await _dbContext.SaveChangesAsync();
        return subjectId;
    }
}
