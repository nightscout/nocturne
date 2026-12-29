using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Controllers.Authentication;
using Nocturne.API.Models.OAuth;
using Nocturne.API.Services.Auth;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Infrastructure.Data.Repositories;
using Xunit;

namespace Nocturne.API.Tests.Services.Auth;

/// <summary>
/// A guest grant is listed by the guest-link API, which shows what the grant authorizes: for a
/// stored <c>health.read</c> that excludes <c>food.read</c>. The OAuth grants API lists App grants
/// only, so it does not list it.
/// </summary>
[Trait("Category", "Unit")]
public class GuestLinkGrantListingTests : IDisposable
{
    private readonly NocturneDbContext _dbContext;
    private readonly Guid _tenantId = Guid.CreateVersion7();
    private readonly Guid _dataOwnerId = Guid.CreateVersion7();

    public GuestLinkGrantListingTests()
    {
        var options = new DbContextOptionsBuilder<NocturneDbContext>()
            .UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString())
            .Options;
        _dbContext = new NocturneDbContext(options);
        _dbContext.TenantId = _tenantId;

        _dbContext.Tenants.Add(new TenantEntity
        {
            Id = _tenantId,
            Slug = "test",
            DisplayName = "Test Tenant",
        });
        _dbContext.OAuthGrants.Add(new OAuthGrantEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = _tenantId,
            SubjectId = _dataOwnerId,
            GrantType = OAuthGrantTypes.Guest,
            Scopes = [Scope.HealthRead],
            Label = "Clinic",
            TokenHash = "guesthash",
            CreatedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.AddHours(48),
        });
        _dbContext.SaveChanges();
    }

    public void Dispose() => _dbContext.Dispose();

    [Fact]
    public async Task The_guest_link_listing_shows_only_the_scopes_a_guest_can_hold_and_the_grants_listing_omits_it()
    {
        var sessionCache = new GuestSessionCacheService(new MemoryCache(new MemoryCacheOptions()));
        var revocation = new GrantRevocationService(sessionCache, new MemoryCache(new MemoryCacheOptions()));

        var guestLinks = await new GuestLinkService(
                _dbContext.AsFactory(), new OAuthGrantRepository(_dbContext.AsFactory()), new LinkMaker().Members, sessionCache, revocation, TimeProvider.System, NullLogger<GuestLinkService>.Instance)
            .GetGuestLinksAsync(_dataOwnerId);

        var grantService = new OAuthGrantService(
            _dbContext.AsFactory(), new OAuthGrantRepository(_dbContext.AsFactory()),
            Mock.Of<IOAuthClientService>(),
            revocation,
            new GrantConsentService(NullLogger<GrantConsentService>.Instance),
            TimeProvider.System,
            NullLogger<OAuthGrantService>.Instance);
        var result = await CreateController(grantService).GetGrants();
        var grants = result.Result.Should().BeOfType<OkObjectResult>().Subject.Value
            .Should().BeOfType<OAuthGrantListResponse>().Subject.Grants;

        guestLinks.Should().ContainSingle().Subject.Scopes
            .Should().NotContain(Scope.FoodRead).And.Contain(Scope.GlucoseRead);
        grants.Should().BeEmpty();
    }

    private OAuthController CreateController(IOAuthGrantService grantService)
    {
        var httpContext = new DefaultHttpContext();
        httpContext.Items["AuthContext"] = new AuthContext
        {
            IsAuthenticated = true,
            AuthType = AuthType.SessionCookie,
            SubjectId = _dataOwnerId,
        };

        return new OAuthController(
            Mock.Of<IOAuthClientService>(),
            grantService,
            Mock.Of<IOAuthTokenService>(),
            Mock.Of<IOAuthDeviceCodeService>(),
            Mock.Of<ISubjectService>(),
            Mock.Of<IJwtService>(),
            Mock.Of<IOAuthTokenRevocationCache>(),
            NullLogger<OAuthController>.Instance
        )
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext },
        };
    }
}
