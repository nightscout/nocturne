using Nocturne.Connectors.Core.Utilities;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Moq;
using Nocturne.API.Controllers.Authentication;
using Nocturne.API.Extensions;
using Nocturne.API.Middleware;
using Nocturne.API.Middleware.Handlers;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.Auth;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Infrastructure.Data.Repositories;
using Xunit;

namespace Nocturne.API.Tests.Controllers;

public class DirectGrantControllerTests : IDisposable
{
    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _dbContext;
    private readonly DirectGrantController _controller;
    private readonly Guid _testTenantId = Guid.CreateVersion7();
    private readonly Guid _subjectId = Guid.CreateVersion7();

    public DirectGrantControllerTests()
    {
        _db = TestDbContextFactory.CreateSqlite();

        _dbContext = _db.CreateContext(_testTenantId);

        // Seed required entities for FK constraints
        _dbContext.Tenants.Add(new TenantEntity
        {
            Id = _testTenantId,
            Slug = "default",
            DisplayName = "Default",
            IsActive = true,
        });
        _dbContext.Subjects.Add(new SubjectEntity
        {
            Id = _subjectId,
            Name = "Test User",
            IsActive = true,
        });
        _dbContext.SaveChanges();

        // Set up authenticated HttpContext
        var httpContext = new DefaultHttpContext();
        httpContext.Items["TenantContext"] = new TenantContext(_testTenantId, "default", "Default", true, IsDemo: false);
        httpContext.Items["AuthContext"] = new AuthContext
        {
            IsAuthenticated = true,
            AuthType = AuthType.SessionCookie,
            SubjectId = _subjectId,
            Permissions = ["*"],
        };
        httpContext.Items["GrantedScopes"] = new HashSet<string> { Scope.FullAccess };

        var auditService = new AuthAuditService(
            _dbContext.AsFactory(),
            new HttpContextAccessor { HttpContext = httpContext },
            new AuditContext(),
            new Mock<ILogger<AuthAuditService>>().Object);
        var directGrantService = new DirectGrantService(
            _dbContext.AsFactory(),
            auditService,
            new GrantRevocationService(
                new GuestSessionCacheService(new MemoryCache(new MemoryCacheOptions())), new MemoryCache(new MemoryCacheOptions())),
            TimeProvider.System,
            new Mock<ILogger<DirectGrantService>>().Object);

        _controller = new DirectGrantController(new SubjectRepository(_dbContext.AsFactory(), AccountLinkRoutes.Off, time: TimeProvider.System), directGrantService);
        _controller.ControllerContext = new ControllerContext
        {
            HttpContext = httpContext,
        };
    }

    public void Dispose()
    {
        _dbContext.Dispose();
        _db.Dispose();
    }

    /// <summary>
    /// The self-service path has no actor distinct from the subject, so the row must attribute the
    /// action to that one subject on both axes.
    /// </summary>
    [Fact]
    public async Task Create_AttributesTheAuditRowToTheSubjectAsBothActorAndSubject()
    {
        var result = await _controller.Create(new CreateDirectGrantRequest
        {
            Label = "Self Service",
            Scopes = ["glucose.read"],
        });

        Assert.IsType<OkObjectResult>(result.Result);

        var row = await _dbContext.AuthAuditLog.AsNoTracking().SingleAsync();
        Assert.Equal(AuthAuditEventType.TokenIssued, row.EventType);
        Assert.Equal(_subjectId, row.TargetSubjectId);
        Assert.Equal(_subjectId, row.ActorSubjectId);
        Assert.Null(row.ActorCredential);
        Assert.Equal(_testTenantId, row.TenantId);
    }

    [Fact]
    public async Task Create_ReturnsTokenWithNocPrefix()
    {
        var request = new CreateDirectGrantRequest
        {
            Label = "Test Token",
            Scopes = ["glucose.read"],
        };

        var result = await _controller.Create(request);

        var okResult = Assert.IsType<OkObjectResult>(result.Result);
        var response = Assert.IsType<CreateDirectGrantResponse>(okResult.Value);
        Assert.StartsWith("noc_", response.Token);
        Assert.Equal("Test Token", response.Label);
        Assert.Contains("glucose.read", response.Scopes);
    }

    [Fact]
    public async Task Create_StoresHashedToken()
    {
        var request = new CreateDirectGrantRequest
        {
            Label = "Hash Test",
            Scopes = ["glucose.read"],
        };

        var result = await _controller.Create(request);

        var okResult = Assert.IsType<OkObjectResult>(result.Result);
        var response = Assert.IsType<CreateDirectGrantResponse>(okResult.Value);

        // Verify the stored hash matches what we'd compute
        var grant = await _dbContext.OAuthGrants.AsNoTracking().FirstOrDefaultAsync(g => g.Id == response.Id);
        Assert.NotNull(grant);
        var expectedHash = HashUtils.Sha256Hex(response.Token);
        Assert.Equal(expectedHash, grant!.TokenHash);
        Assert.Equal(OAuthGrantTypes.Direct, grant.GrantType);
        Assert.Null(grant.ClientEntityId);
    }

    [Fact]
    public async Task Create_RequestedExpiry_IsPersistedAndReturned()
    {
        var expiresAt = new DateTime(2027, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        var request = new CreateDirectGrantRequest
        {
            Label = "Short-lived Token",
            Scopes = ["glucose.read"],
            ExpiresAt = expiresAt,
        };

        var result = await _controller.Create(request);

        var okResult = Assert.IsType<OkObjectResult>(result.Result);
        var response = Assert.IsType<CreateDirectGrantResponse>(okResult.Value);
        Assert.Equal(expiresAt, response.ExpiresAt);

        var grant = await _dbContext.OAuthGrants.AsNoTracking().FirstOrDefaultAsync(g => g.Id == response.Id);
        Assert.Equal(expiresAt, grant!.ExpiresAt);

        var listResult = await _controller.List();
        var listed = Assert.IsType<List<DirectGrantDto>>(
            Assert.IsType<OkObjectResult>(listResult.Result).Value);
        Assert.Equal(expiresAt, Assert.Single(listed, g => g.Id == response.Id).ExpiresAt);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Create_HistoryLimit_IsPersistedAndReturned(bool limitTo24Hours)
    {
        var result = await _controller.Create(new CreateDirectGrantRequest
        {
            Label = "Follower phone",
            Scopes = ["glucose.read"],
            LimitTo24Hours = limitTo24Hours,
        });

        var response = Assert.IsType<CreateDirectGrantResponse>(
            Assert.IsType<OkObjectResult>(result.Result).Value);
        Assert.Equal(limitTo24Hours, response.LimitTo24Hours);

        var grant = await _dbContext.OAuthGrants.AsNoTracking().SingleAsync(g => g.Id == response.Id);
        Assert.Equal(limitTo24Hours, grant.LimitTo24Hours);

        var listed = Assert.IsType<List<DirectGrantDto>>(
            Assert.IsType<OkObjectResult>((await _controller.List()).Result).Value);
        Assert.Equal(limitTo24Hours, Assert.Single(listed, g => g.Id == response.Id).LimitTo24Hours);
    }

    [Fact]
    public async Task Create_ByAClampedCredential_CannotMintAnUnclampedGrant()
    {
        _controller.HttpContext.RequestServices = TestRequestServices.HistoryClamped();

        var result = await _controller.Create(new CreateDirectGrantRequest
        {
            Label = "Wider than its maker",
            Scopes = ["glucose.read"],
            LimitTo24Hours = false,
        });

        var response = Assert.IsType<CreateDirectGrantResponse>(
            Assert.IsType<OkObjectResult>(result.Result).Value);
        var grant = await _dbContext.OAuthGrants.AsNoTracking().SingleAsync(g => g.Id == response.Id);
        Assert.True(grant.LimitTo24Hours);
    }

    // A token the caller mints for themselves follows what they read (the sum of their reasons), not
    // what they may give: the limit is stamped on the grant and would outlive a team reason.
    public static TheoryData<string, GrantCeiling?, bool, bool> OwnTokenHistoryLimits => new()
    {
        { "mixed, direct reason limited, sum not", new GrantCeiling(new HashSet<string> { Scope.FullAccess }, null, true), false, false },
        { "team only, sum not limited", null, false, false },
        { "mixed, sum limited", new GrantCeiling(new HashSet<string> { Scope.FullAccess }, null, true), true, true },
    };

    [Theory]
    [MemberData(nameof(OwnTokenHistoryLimits))]
    public async Task Create_OwnToken_FollowsTheSumsHistoryLimitNotTheGrantCeiling(
        string caller, GrantCeiling? ceiling, bool sumClamped, bool expectedLimit)
    {
        _controller.HttpContext.SetGrantCeiling(ceiling);
        if (sumClamped)
        {
            _controller.HttpContext.RequestServices = TestRequestServices.HistoryClamped();
        }

        var result = await _controller.Create(new CreateDirectGrantRequest
        {
            Label = caller,
            Scopes = ["glucose.read"],
            LimitTo24Hours = false,
        });

        var response = Assert.IsType<CreateDirectGrantResponse>(
            Assert.IsType<OkObjectResult>(result.Result).Value);
        Assert.Equal(expectedLimit, response.LimitTo24Hours);
        var grant = await _dbContext.OAuthGrants.AsNoTracking().SingleAsync(g => g.Id == response.Id);
        Assert.Equal(expectedLimit, grant.LimitTo24Hours);
    }

    [Theory]
    [InlineData("*")]
    [InlineData("treatments.readwrite")]
    [InlineData("health.read")]
    public async Task Create_BeyondTheCallersOwnScopes_IsRefusedAndMintsNothing(string scope)
    {
        _controller.HttpContext.Items["GrantedScopes"] = new HashSet<string> { Scope.GlucoseRead };

        var result = await _controller.Create(new CreateDirectGrantRequest
        {
            Label = "Wider than its maker",
            Scopes = [scope],
        });

        var problem = Assert.IsType<ObjectResult>(result.Result);
        Assert.Equal(StatusCodes.Status403Forbidden, problem.StatusCode);
        Assert.False(await _dbContext.OAuthGrants.AnyAsync());
    }

    [Fact]
    public async Task Create_WithinTheCallersOwnScopes_Succeeds()
    {
        _controller.HttpContext.Items["GrantedScopes"] = new HashSet<string> { Scope.GlucoseRead };

        var result = await _controller.Create(new CreateDirectGrantRequest
        {
            Label = "Follower",
            Scopes = [Scope.GlucoseRead],
        });

        Assert.IsType<OkObjectResult>(result.Result);
    }

    [Fact]
    public async Task Create_ByATenantSettingsHolder_StoresTheConnectorScopes()
    {
        _controller.HttpContext.Items["GrantedScopes"] = new HashSet<string> { Scope.TenantSettings };

        var result = await _controller.Create(new CreateDirectGrantRequest
        {
            Label = "Connector repair",
            Scopes = [Scope.ConnectorsReadWrite, Scope.ConnectorsRead],
        });

        var response = Assert.IsType<CreateDirectGrantResponse>(Assert.IsType<OkObjectResult>(result.Result).Value);
        var grant = await _dbContext.OAuthGrants.AsNoTracking().SingleAsync(g => g.Id == response.Id);
        Assert.Equal([Scope.ConnectorsRead, Scope.ConnectorsReadWrite], grant.Scopes.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Create_NoExpiry_StoresOpenEndedGrant()
    {
        var request = new CreateDirectGrantRequest
        {
            Label = "Open-ended Token",
            Scopes = ["glucose.read"],
        };

        var result = await _controller.Create(request);

        var okResult = Assert.IsType<OkObjectResult>(result.Result);
        var response = Assert.IsType<CreateDirectGrantResponse>(okResult.Value);
        Assert.Null(response.ExpiresAt);

        var grant = await _dbContext.OAuthGrants.AsNoTracking().FirstOrDefaultAsync(g => g.Id == response.Id);
        Assert.Null(grant!.ExpiresAt);
    }

    [Fact]
    public async Task Create_EmptyLabel_ReturnsBadRequest()
    {
        var request = new CreateDirectGrantRequest
        {
            Label = "",
            Scopes = ["glucose.read"],
        };

        var result = await _controller.Create(request);

        var objectResult = Assert.IsType<ObjectResult>(result.Result);
        Assert.Equal(400, objectResult.StatusCode);
    }

    [Fact]
    public async Task Create_NoScopes_ReturnsBadRequest()
    {
        var request = new CreateDirectGrantRequest
        {
            Label = "Test",
            Scopes = [],
        };

        var result = await _controller.Create(request);

        var objectResult = Assert.IsType<ObjectResult>(result.Result);
        Assert.Equal(400, objectResult.StatusCode);
    }

    [Fact]
    public async Task Create_InvalidScopes_ReturnsBadRequest()
    {
        var request = new CreateDirectGrantRequest
        {
            Label = "Test",
            Scopes = ["invalid.scope"],
        };

        var result = await _controller.Create(request);

        var objectResult = Assert.IsType<ObjectResult>(result.Result);
        Assert.Equal(400, objectResult.StatusCode);
    }

    [Fact]
    public async Task Create_Unauthenticated_ReturnsUnauthorized()
    {
        _controller.ControllerContext.HttpContext.Items["AuthContext"] = null;

        var request = new CreateDirectGrantRequest
        {
            Label = "Test",
            Scopes = ["glucose.read"],
        };

        var result = await _controller.Create(request);

        var objectResult = Assert.IsType<ObjectResult>(result.Result);
        Assert.Equal(401, objectResult.StatusCode);
    }

    [Fact]
    public async Task List_ExcludesRevokedGrants()
    {
        // Seed active and revoked grants
        _dbContext.OAuthGrants.Add(new OAuthGrantEntity
        {
            Id = Guid.CreateVersion7(),
            SubjectId = _subjectId,
            GrantType = OAuthGrantTypes.Direct,
            Scopes = ["glucose.read"],
            Label = "Active",
            TokenHash = "hash1",
            CreatedAt = DateTime.UtcNow,
        });
        _dbContext.OAuthGrants.Add(new OAuthGrantEntity
        {
            Id = Guid.CreateVersion7(),
            SubjectId = _subjectId,
            GrantType = OAuthGrantTypes.Direct,
            Scopes = ["glucose.read"],
            Label = "Revoked",
            TokenHash = "hash2",
            CreatedAt = DateTime.UtcNow,
            RevokedAt = DateTime.UtcNow,
        });
        await _dbContext.SaveChangesAsync();

        var result = await _controller.List();

        var okResult = Assert.IsType<OkObjectResult>(result.Result);
        var grants = Assert.IsType<List<DirectGrantDto>>(okResult.Value);
        Assert.Single(grants);
        Assert.Equal("Active", grants[0].Label);
    }

    /// <summary>
    /// A migrated device token can still hold a tenant-administration atom copied from its role. It
    /// never authorized anything, so the list must not show it as if it did.
    /// </summary>
    [Fact]
    public async Task List_OmitsStoredScopesAClientCannotHold()
    {
        _dbContext.OAuthGrants.Add(new OAuthGrantEntity
        {
            Id = Guid.CreateVersion7(),
            SubjectId = _subjectId,
            GrantType = OAuthGrantTypes.Direct,
            Scopes = [Scope.MembersManage, Scope.GlucoseRead, Scope.TenantSettings],
            Label = "Migrated",
            TokenHash = "migratedhash",
            CreatedAt = DateTime.UtcNow,
        });
        await _dbContext.SaveChangesAsync();

        var result = await _controller.List();

        var okResult = Assert.IsType<OkObjectResult>(result.Result);
        var grants = Assert.IsType<List<DirectGrantDto>>(okResult.Value);
        Assert.Equal([Scope.GlucoseRead], Assert.Single(grants).Scopes);
    }

    [Fact]
    public async Task List_DoesNotReturnTokenValue()
    {
        _dbContext.OAuthGrants.Add(new OAuthGrantEntity
        {
            Id = Guid.CreateVersion7(),
            SubjectId = _subjectId,
            GrantType = OAuthGrantTypes.Direct,
            Scopes = ["glucose.read"],
            Label = "Test",
            TokenHash = "somehash",
            CreatedAt = DateTime.UtcNow,
        });
        await _dbContext.SaveChangesAsync();

        var result = await _controller.List();

        var okResult = Assert.IsType<OkObjectResult>(result.Result);
        var grants = Assert.IsType<List<DirectGrantDto>>(okResult.Value);
        Assert.Single(grants);
        // DirectGrantDto does not have a Token property
        var properties = typeof(DirectGrantDto).GetProperties();
        Assert.DoesNotContain(properties, p => p.Name == "Token");
    }

    [Fact]
    public async Task Revoke_SetsRevokedAt()
    {
        var grantId = Guid.CreateVersion7();
        _dbContext.OAuthGrants.Add(new OAuthGrantEntity
        {
            Id = grantId,
            SubjectId = _subjectId,
            GrantType = OAuthGrantTypes.Direct,
            Scopes = ["glucose.read"],
            Label = "ToRevoke",
            TokenHash = "hashrevoke",
            CreatedAt = DateTime.UtcNow,
        });
        await _dbContext.SaveChangesAsync();

        var result = await _controller.Revoke(grantId);

        Assert.IsType<NoContentResult>(result);

        var grant = await _dbContext.OAuthGrants.AsNoTracking().FirstOrDefaultAsync(g => g.Id == grantId);
        Assert.NotNull(grant);
        Assert.NotNull(grant!.RevokedAt);
    }

    [Fact]
    public async Task Revoke_NonexistentGrant_ReturnsNotFound()
    {
        var result = await _controller.Revoke(Guid.CreateVersion7());

        var objectResult = Assert.IsType<ObjectResult>(result);
        Assert.Equal(404, objectResult.StatusCode);
    }

    [Fact]
    public async Task Revoke_AlreadyRevoked_ReturnsNoContent()
    {
        var grantId = Guid.CreateVersion7();
        _dbContext.OAuthGrants.Add(new OAuthGrantEntity
        {
            Id = grantId,
            SubjectId = _subjectId,
            GrantType = OAuthGrantTypes.Direct,
            Scopes = ["glucose.read"],
            Label = "AlreadyRevoked",
            TokenHash = "hashalreadyrevoked",
            CreatedAt = DateTime.UtcNow,
            RevokedAt = DateTime.UtcNow,
        });
        await _dbContext.SaveChangesAsync();

        var result = await _controller.Revoke(grantId);

        Assert.IsType<NoContentResult>(result);
    }

    /// <summary>
    /// Puts a token on the tenant's device holder, which is where an imported uploader token lives.
    /// </summary>
    private async Task<Guid> SeedSiteTokenAsync()
    {
        var holderId = await _dbContext.DeviceSubjectOf(_testTenantId);
        var grant = OAuthGrantEntity.AdoptedLegacyCredential(
            holderId, "xDrip on the old phone", [Scope.GlucoseRead], tokenHash: "hash");
        grant.TenantId = _testTenantId;

        _dbContext.OAuthGrants.Add(grant);
        await _dbContext.SaveChangesAsync();
        return grant.Id;
    }

    private void GrantCallerScopes(params string[] scopes) =>
        _controller.HttpContext.Items["GrantedScopes"] = scopes.ToHashSet();

    [Fact]
    [Trait("Category", "Unit")]
    public async Task List_includes_the_sites_tokens_for_a_member_who_can_manage_them()
    {
        var siteToken = await SeedSiteTokenAsync();
        GrantCallerScopes(Scope.MembersManage);

        var result = await _controller.List();

        // A site's uploader tokens belong to nobody, so they appear in no person's own list. If this
        // screen cannot show them, nothing can, and revoking a lost phone stops being self-service.
        var grants = Assert.IsType<List<DirectGrantDto>>(
            Assert.IsType<OkObjectResult>(result.Result).Value);
        grants.Should().ContainSingle(g => g.Id == siteToken)
            .Which.IsLegacy.Should().BeTrue();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task List_tells_an_adopted_credential_apart_from_a_minted_one()
    {
        var adopted = await SeedSiteTokenAsync();

        var minted = new OAuthGrantEntity
        {
            Id = Guid.CreateVersion7(),
            SubjectId = await _dbContext.DeviceSubjectOf(_testTenantId),
            GrantType = OAuthGrantTypes.Direct,
            Scopes = [Scope.GlucoseRead],
            Label = "Minted here",
            TokenHash = "minted",
            CreatedAt = DateTime.UtcNow,
        };
        _dbContext.OAuthGrants.Add(minted);
        await _dbContext.SaveChangesAsync();

        GrantCallerScopes(Scope.MembersManage);

        var result = await _controller.List();

        // The only thing standing between the two on this screen is the rotation prompt, so the
        // flag has to survive the trip from the grant row to the response.
        var grants = Assert.IsType<List<DirectGrantDto>>(
            Assert.IsType<OkObjectResult>(result.Result).Value);
        grants.Single(g => g.Id == adopted).IsLegacy.Should().BeTrue();
        grants.Single(g => g.Id == minted.Id).IsLegacy.Should().BeFalse();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task List_hides_the_sites_tokens_from_a_member_who_cannot_manage_them()
    {
        await SeedSiteTokenAsync();
        GrantCallerScopes(Scope.GlucoseRead);

        var result = await _controller.List();

        // A site's tokens are not the business of everyone who can read its data.
        var grants = Assert.IsType<List<DirectGrantDto>>(
            Assert.IsType<OkObjectResult>(result.Result).Value);
        grants.Should().BeEmpty();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Revoke_stops_a_site_token_for_a_member_who_can_manage_them()
    {
        var siteToken = await SeedSiteTokenAsync();
        GrantCallerScopes(Scope.MembersManage);

        var result = await _controller.Revoke(siteToken);

        result.Should().BeOfType<NoContentResult>();
        var reloaded = await _dbContext.OAuthGrants.AsNoTracking().SingleAsync(g => g.Id == siteToken);
        reloaded.RevokedAt.Should().NotBeNull();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Revoke_refuses_a_site_token_for_a_member_who_cannot_manage_them()
    {
        var siteToken = await SeedSiteTokenAsync();
        GrantCallerScopes(Scope.GlucoseRead);

        await _controller.Revoke(siteToken);

        var reloaded = await _dbContext.OAuthGrants.AsNoTracking().SingleAsync(g => g.Id == siteToken);
        reloaded.RevokedAt.Should().BeNull();
    }

    private static readonly string[] CaretakerScopes = [.. RoleSeeds.Permissions[RoleSeeds.Caretaker]];

    private async Task<DirectGrantScopeOptions> ScopeOptionsAsync() =>
        Assert.IsType<DirectGrantScopeOptions>(
            Assert.IsType<OkObjectResult>((await _controller.GetScopeOptions()).Result).Value);

    private static IEnumerable<string> CoverageOf(DirectGrantScopeOptions options, string scope) =>
        options.Coverage.Single(c => c.Scope == scope).Covers;

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetScopeOptions_gives_each_health_alias_the_scopes_it_expands_to()
    {
        var options = await ScopeOptionsAsync();

        options.Coverage.Should().OnlyContain(c => c.Covers.Count > 0);
        CoverageOf(options, Scope.HealthRead).Should().BeEquivalentTo(Scope.HealthReadExpansion);
        CoverageOf(options, Scope.HealthReadWrite).Should().BeEquivalentTo(
            Scope.HealthReadWriteExpansion.Concat(Scope.HealthReadExpansion).Append(Scope.HealthRead));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetScopeOptions_gives_full_access_every_other_requestable_scope()
    {
        var options = await ScopeOptionsAsync();

        CoverageOf(options, Scope.FullAccess).Should().BeEquivalentTo(
            Scope.ValidRequestScopes.Where(s => s != Scope.FullAccess));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetScopeOptions_lets_a_full_access_caller_delegate_every_requestable_scope()
    {
        GrantCallerScopes(Scope.FullAccess);

        var options = await ScopeOptionsAsync();

        options.DelegableScopes.Should().BeEquivalentTo(Scope.ValidRequestScopes);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetScopeOptions_holds_back_the_scopes_a_caller_does_not_hold()
    {
        GrantCallerScopes(CaretakerScopes);

        var options = await ScopeOptionsAsync();

        options.DelegableScopes.Should().Contain(
            [Scope.ConnectorsReadWrite, Scope.HealthRead, Scope.GlucoseRead, Scope.TreatmentsReadWrite]);
        options.DelegableScopes.Should().NotContain(
            [Scope.GlucoseReadWrite, Scope.HealthReadWrite, Scope.FullAccess, Scope.TenantSettings]);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetScopeOptions_offers_exactly_the_scopes_Create_accepts()
    {
        GrantCallerScopes(CaretakerScopes);
        var delegable = (await ScopeOptionsAsync()).DelegableScopes;

        foreach (var scope in Scope.ValidRequestScopes)
        {
            var result = await _controller.Create(new CreateDirectGrantRequest { Label = scope, Scopes = [scope] });

            (result.Result is OkObjectResult).Should().Be(delegable.Contains(scope), scope);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetScopeOptions_refuses_a_caller_who_is_not_signed_in()
    {
        _controller.HttpContext.Items["AuthContext"] = new AuthContext { IsAuthenticated = false, SubjectId = _subjectId };

        var result = await _controller.GetScopeOptions();

        var problem = Assert.IsType<ProblemDetails>(Assert.IsType<ObjectResult>(result.Result).Value);
        problem.Status.Should().Be(StatusCodes.Status401Unauthorized);
        problem.Title.Should().Be("Unauthorized");
        problem.Detail.Should().Be("Authentication required");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetScopeOptions_challenges_an_inactive_caller()
    {
        _controller.HttpContext.Items["AuthContext"] = new AuthContext
        {
            IsAuthenticated = true,
            AuthType = AuthType.SessionCookie,
            SubjectId = _subjectId,
            TenantId = _testTenantId,
        };
        new RequestMembership(_subjectId, _testTenantId, null) { SubjectIsInactive = true }
            .StoreOn(_controller.HttpContext);

        var result = await _controller.GetScopeOptions();

        result.Result.Should().BeOfType<ChallengeResult>();
    }
}
