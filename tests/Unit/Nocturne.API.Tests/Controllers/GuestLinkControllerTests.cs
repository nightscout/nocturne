using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Controllers.V4.Identity;
using Nocturne.API.Extensions;
using Nocturne.API.Middleware;
using Nocturne.API.Middleware.Handlers;
using Nocturne.API.Services.Auth;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Controllers;

public class GuestLinkControllerTests : IDisposable
{
    private readonly NocturneDbContext _dbContext;
    private readonly GuestLinkController _controller;
    private readonly GuestSessionHandler _handler;
    private readonly Guid _tenantId = Guid.CreateVersion7();
    private readonly Guid _subjectId = Guid.CreateVersion7();

    public GuestLinkControllerTests()
    {
        var options = new DbContextOptionsBuilder<NocturneDbContext>()
            .UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString())
            .Options;
        _dbContext = new NocturneDbContext(options) { TenantId = _tenantId };
        _dbContext.Tenants.Add(new TenantEntity
        {
            Id = _tenantId,
            Slug = "test",
            DisplayName = "Test Tenant",
        });
        _dbContext.SaveChanges();

        var service = new GuestLinkService(
            _dbContext.AsFactory(), new OAuthGrantRepository(_dbContext.AsFactory()), new LinkMaker().Members,
            new GuestSessionCacheService(new MemoryCache(new MemoryCacheOptions())),
            new GrantRevocationService(new GuestSessionCacheService(new MemoryCache(new MemoryCacheOptions())), new MemoryCache(new MemoryCacheOptions())),
            TimeProvider.System,
            NullLogger<GuestLinkService>.Instance);

        _handler = new GuestSessionHandler(
            new EphemeralDataProtectionProvider(),
            Mock.Of<IServiceScopeFactory>(),
            new GuestSessionCacheService(new MemoryCache(new MemoryCacheOptions())),
            TimeProvider.System,
            NullLogger<GuestSessionHandler>.Instance);

        _controller = new GuestLinkController(service, _handler);
    }

    private void BuildContext(IReadOnlySet<string> grantedScopes)
    {
        var httpContext = new DefaultHttpContext { RequestServices = TestRequestServices.Build(clamped: false) };
        httpContext.Items["AuthContext"] = new AuthContext
        {
            IsAuthenticated = true,
            AuthType = AuthType.SessionCookie,
            SubjectId = _subjectId,
        };
        httpContext.Items["GrantedScopes"] = grantedScopes;
        _controller.ControllerContext = new ControllerContext { HttpContext = httpContext };
    }

    [Fact]
    public void CreateGuestLink_WithoutSharingGuest_ForbidsEvenSelfOwned()
    {
        ActionGate.Evaluate(
                typeof(GuestLinkController),
                nameof(GuestLinkController.CreateGuestLink),
                new HashSet<string>(StringComparer.Ordinal) { Scope.GlucoseRead },
                new AuthContext { IsAuthenticated = true, AuthType = AuthType.SessionCookie, SubjectId = _subjectId })
            .ShouldBeScopeRefusal(Scope.SharingGuest);
    }

    [Fact]
    public async Task CreateGuestLink_ExplicitScopeWiderThanCreator_Returns403WithCodeAndWritesNoGrant()
    {
        BuildContext(new HashSet<string>(StringComparer.Ordinal)
        {
            Scope.GlucoseRead, Scope.SharingGuest,
        });

        var result = await _controller.CreateGuestLink(
            new CreateGuestLinkRequest("Too Wide", [Scope.TreatmentsRead]), CancellationToken.None);

        var problem = result.Should().BeOfType<ObjectResult>().Subject;
        problem.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        problem.Value.Should().BeOfType<ProblemDetails>()
            .Which.Title.Should().Be(GrantCeilingViolation.ExceedsGranter);
        (await _dbContext.OAuthGrants.IgnoreQueryFilters().CountAsync()).Should().Be(0);
    }

    private void BuildMixedContext(GrantCeiling? ceiling)
    {
        BuildContext(new HashSet<string>(StringComparer.Ordinal) { Scope.GlucoseRead, Scope.TreatmentsRead, Scope.SharingGuest });
        _controller.HttpContext.SetGrantCeiling(ceiling);
    }

    [Fact]
    public async Task CreateGuestLink_NamesTheConfiguredSiteOrigin()
    {
        BuildMixedContext(new GrantCeiling(new HashSet<string> { Scope.GlucoseRead, Scope.SharingGuest }, null, false));
        var http = _controller.HttpContext;
        http.RequestServices = TestRequestServices.Build(clamped: false, baseDomain: "nocturne.test:8443");
        http.Request.Scheme = "http";
        http.Request.Host = new HostString("test.nocturne.test");
        http.SetTenantContext(new TenantContext(_tenantId, "test", "Test Tenant", true, false));

        var result = await _controller.CreateGuestLink(
            new CreateGuestLinkRequest("Origin", [Scope.GlucoseRead]), CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<GuestLinkCreationResult>()
            .Which.FullUrl.Should().StartWith("https://test.nocturne.test:8443/guest/");
    }

    [Fact]
    public async Task CreateGuestLink_ByAMixedMember_RefusesACategoryOnlyTheTeamGives()
    {
        BuildMixedContext(new GrantCeiling(new HashSet<string> { Scope.GlucoseRead, Scope.SharingGuest }, null, false));

        var result = await _controller.CreateGuestLink(
            new CreateGuestLinkRequest("Team only", [Scope.TreatmentsRead]), CancellationToken.None);

        result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        (await _dbContext.OAuthGrants.IgnoreQueryFilters().CountAsync()).Should().Be(0);
        _controller.GetGuestLinkScopeOptions().Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<GuestLinkScopeOptions>().Which.Available.Should().NotContain(Scope.TreatmentsRead);
    }

    [Fact]
    public async Task CreateGuestLink_ByAMixedMember_GivesTheDirectReasonsLimitAndEnd()
    {
        var directEnd = DateTime.UtcNow.AddDays(2);
        BuildMixedContext(new GrantCeiling(new HashSet<string> { Scope.GlucoseRead, Scope.SharingGuest }, directEnd, true));

        var result = await _controller.CreateGuestLink(
            new CreateGuestLinkRequest("Direct", [Scope.GlucoseRead]), CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>();
        var grant = await _dbContext.OAuthGrants.IgnoreQueryFilters().SingleAsync();
        grant.LimitTo24Hours.Should().BeTrue();
        grant.ExpiresAt.Should().NotBeNull().And.BeOnOrBefore(directEnd);
    }

    [Fact]
    public async Task CreateGuestLink_ByATeamOnlyMember_GivesNothing()
    {
        BuildMixedContext(null);

        GrantCeilingAssertions.ShouldRefuseAsAccessFromTeam(await _controller.CreateGuestLink(
            new CreateGuestLinkRequest("Team", [Scope.GlucoseRead]), CancellationToken.None));
        (await _dbContext.OAuthGrants.IgnoreQueryFilters().CountAsync()).Should().Be(0);
        _controller.GetGuestLinkScopeOptions().Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<GuestLinkScopeOptions>().Which.Available.Should().BeEmpty();
    }

    [Fact]
    public async Task CreateGuestLink_ByAMemberRemovedBeforeTheLinkIsStored_Returns403()
    {
        BuildMixedContext(new GrantCeiling(new HashSet<string> { Scope.GlucoseRead, Scope.SharingGuest }, null, false));
        var http = _controller.HttpContext;
        http.Items["AuthContext"] = new AuthContext
        {
            IsAuthenticated = true,
            AuthType = AuthType.OAuthAccessToken,
            SubjectId = _subjectId,
            TenantId = _tenantId,
        };
        var access = new TenantMemberAccess(new HashSet<string> { Scope.GlucoseRead, Scope.SharingGuest }, false, null);
        new RequestMembership(_subjectId, _tenantId, new MembershipFacts(Guid.CreateVersion7(), access, access, null)).StoreOn(http);
        var service = new Mock<IGuestLinkService>();
        service
            .Setup(s => s.CreateGuestLinkAsync(
                _subjectId, new CredentialMaker(_subjectId, null, ReadAsMember: true), "Removed", It.IsAny<string>(),
                It.IsAny<IReadOnlySet<string>>(), It.Is<CallerStanding?>(c => c!.SubjectId == _subjectId),
                It.IsAny<IEnumerable<string>?>(), false, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new MemberAccessChangedException());
        var controller = new GuestLinkController(service.Object, _handler) { ControllerContext = _controller.ControllerContext };

        var result = await controller.CreateGuestLink(new CreateGuestLinkRequest("Removed", [Scope.GlucoseRead]), CancellationToken.None);

        var problem = result.Should().BeOfType<ObjectResult>().Subject;
        problem.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        var details = problem.Value.Should().BeOfType<ProblemDetails>().Subject;
        details.Detail.Should().Be(HttpContextExtensions.CallerAccessChangedDetail);
        details.Title.Should().Be("Forbidden");
    }

    public void Dispose() => _dbContext.Dispose();
}
