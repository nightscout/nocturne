using System.Data.Common;
using Nocturne.Connectors.Core.Utilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Moq;
using Nocturne.API.Middleware.Handlers;
using Nocturne.API.Services.Auth;
using Nocturne.API.Services.Identity;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Identity;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using AuthSubject = Nocturne.Core.Models.Authorization.Subject;
using Nocturne.Infrastructure.Data.Repositories;
using Npgsql;

namespace Nocturne.API.Tests.Services.Identity;

/// <summary>
/// Tests for the token-exchange path (/api/v2/authorization/request/{accessToken}). Every opaque
/// credential resolves against oauth_grants: a minted noc_ token by hash, and one imported from a
/// classic Nightscout instance by the digest-prefix rule that instance used.
/// </summary>
public class AuthorizationServiceTokenExchangeTests : IDisposable
{
    private readonly Mock<ISubjectService> _mockSubjectService;
    private readonly Mock<IJwtService> _mockJwtService;
    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _dbContext;
    private readonly Nocturne.Infrastructure.Data.Services.CategoryReadContext _categoryReadContext = new();
    private readonly AuthorizationService _authorizationService;
    private readonly List<NocturneDbContext> _extraContexts = [];

    private readonly Guid _testTenantId = Guid.CreateVersion7();
    private readonly Guid _subjectId = Guid.CreateVersion7();

    public AuthorizationServiceTokenExchangeTests()
    {
        _mockSubjectService = new Mock<ISubjectService>();
        _mockJwtService = new Mock<IJwtService>();

        _db = TestDbContextFactory.CreateSqlite();

        _dbContext = _db.CreateContext(_testTenantId);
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
            Name = "aaps-uploader",
            IsActive = true,
        });
        _dbContext.SaveChanges();

        _authorizationService = new AuthorizationService(
            new Mock<IConfiguration>().Object,
            Mock.Of<ILogger<AuthorizationService>>(),
            _mockSubjectService.Object,
            new Mock<IRoleService>().Object,
            new Mock<IDirectGrantService>().Object,
            new OAuthGrantRepository(_dbContext.AsFactory()),
            _mockJwtService.Object,
            new SubjectRepository(_dbContext.AsFactory(), AccountLinkRoutes.Off, time: TimeProvider.System),
            _categoryReadContext,
            TimeProvider.System
        );
    }

    public void Dispose()
    {
        _extraContexts.ForEach(c => c.Dispose());
        _dbContext.Dispose();
        _db.Dispose();
    }

    private void SeedGrant(
        string token,
        DateTime? revokedAt = null,
        List<string>? scopes = null,
        DateTime? expiresAt = null,
        Guid? tenantId = null,
        string? legacyTokenDigest = null,
        bool limitTo24Hours = false)
    {
        _dbContext.OAuthGrants.Add(new OAuthGrantEntity
        {
            Id = Guid.CreateVersion7(),
            SubjectId = _subjectId,
            TenantId = tenantId ?? _testTenantId,
            GrantType = OAuthGrantTypes.Direct,
            TokenHash = HashUtils.Sha256Hex(token),
            LegacyTokenDigest = legacyTokenDigest,
            Scopes = scopes ?? ["glucose.read", "treatments.readwrite"],
            CreatedAt = DateTime.UtcNow,
            RevokedAt = revokedAt,
            ExpiresAt = expiresAt,
            LimitTo24Hours = limitTo24Hours,
        });
        _dbContext.SaveChanges();
    }

    private void SetupActiveSubject()
    {
        _mockSubjectService
            .Setup(s => s.GetSubjectByIdAsync(_subjectId))
            .ReturnsAsync(new AuthSubject
            {
                Id = _subjectId,
                Name = "aaps-uploader",
                IsActive = true,
            });
    }

    private void SetupMintedJwt(string jwt = "minted.jwt.token")
    {
        _mockJwtService
            .Setup(j => j.GenerateAccessToken(
                It.IsAny<SubjectInfo>(),
                It.IsAny<IEnumerable<string>>(),
                It.IsAny<IEnumerable<string>>(),
                It.IsAny<IEnumerable<string>>(),
                It.IsAny<string?>(),
                It.IsAny<bool>(),
                It.IsAny<Guid?>(),
                It.IsAny<TimeSpan?>(),
                It.IsAny<bool>(),
                It.IsAny<Guid?>()))
            .Returns(jwt);
    }

    [Fact]
    public async Task GenerateJwtFromAccessTokenAsync_NocToken_MintsJwtWithGrantScopesAndTenantPin()
    {
        var token = "noc_uploadertoken123";
        SeedGrant(token);
        SetupActiveSubject();
        SetupMintedJwt();

        var result = await _authorizationService.GenerateJwtFromAccessTokenAsync(token);

        Assert.NotNull(result);
        Assert.Equal("minted.jwt.token", result!.Token);
        Assert.Equal("aaps-uploader", result.Sub);

        _mockJwtService.Verify(j => j.GenerateAccessToken(
            It.Is<SubjectInfo>(s => s.Id == _subjectId && s.Name == "aaps-uploader"),
            It.Is<IEnumerable<string>>(p => !p.Any()),
            It.Is<IEnumerable<string>>(r => !r.Any()),
            It.Is<IEnumerable<string>>(sc =>
                sc.Contains("glucose.read") && sc.Contains("treatments.readwrite")),
            It.IsAny<string?>(),
            It.IsAny<bool>(),
            _testTenantId,
            It.IsAny<TimeSpan?>(),
            It.IsAny<bool>(),
            It.IsAny<Guid?>()), Times.Once);
    }

    [Fact]
    public async Task GenerateJwtFromAccessTokenAsync_NocToken_ListsTheGrantsShiroPermissionsAsOneGroup()
    {
        var token = "noc_dashboardtoken";
        SeedGrant(token, scopes: ["glucose.read", "treatments.readwrite"]);
        SetupActiveSubject();
        SetupMintedJwt();

        var result = await _authorizationService.GenerateJwtFromAccessTokenAsync(token);

        var group = Assert.Single(result!.PermissionGroups);
        Assert.Equal(
            ["api:entries:read", "api:treatments:create", "api:treatments:delete", "api:treatments:read", "api:treatments:update"],
            group);
    }

    [Theory]
    [InlineData("token=noc_nightguardtoken", true)]
    [InlineData("token=token=noc_nightguardtoken", false)]
    [InlineData("token=", false)]
    [InlineData("Token=noc_nightguardtoken", false)]
    public async Task GenerateJwtFromAccessTokenAsync_TakesTheTokenOfATokenLink(string segment, bool found)
    {
        SeedGrant("noc_nightguardtoken");
        SetupActiveSubject();
        SetupMintedJwt();

        var result = await _authorizationService.GenerateJwtFromAccessTokenAsync(segment);

        Assert.Equal(found ? "minted.jwt.token" : null, result?.Token);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GenerateJwtFromAccessTokenAsync_NocToken_CarriesTheGrantsHistoryLimit(bool limitTo24Hours)
    {
        // A clamped grant traded for a JWT must stay clamped, or the exchange sheds the limit.
        var token = "noc_followerphone";
        SeedGrant(token, limitTo24Hours: limitTo24Hours);
        SetupActiveSubject();
        SetupMintedJwt();

        await _authorizationService.GenerateJwtFromAccessTokenAsync(token);

        _mockJwtService.Verify(j => j.GenerateAccessToken(
            It.IsAny<SubjectInfo>(),
            It.IsAny<IEnumerable<string>>(),
            It.IsAny<IEnumerable<string>>(),
            It.IsAny<IEnumerable<string>>(),
            It.IsAny<string?>(),
            limitTo24Hours,
            It.IsAny<Guid?>(),
            It.IsAny<TimeSpan?>(),
            It.IsAny<bool>(),
            It.IsAny<Guid?>()), Times.Once);
    }

    [Fact]
    public async Task GenerateJwtFromAccessTokenAsync_NocToken_RevokedGrant_ReturnsNull()
    {
        var token = "noc_revokedtoken456";
        SeedGrant(token, revokedAt: DateTime.UtcNow);
        SetupActiveSubject();
        SetupMintedJwt();

        var result = await _authorizationService.GenerateJwtFromAccessTokenAsync(token);

        Assert.Null(result);
    }

    [Fact]
    public async Task GenerateJwtFromAccessTokenAsync_NocToken_UnknownToken_ReturnsNull()
    {
        var result = await _authorizationService.GenerateJwtFromAccessTokenAsync("noc_nonexistent");

        Assert.Null(result);
    }

    [Fact]
    public async Task GenerateJwtFromAccessTokenAsync_NocToken_InactiveSubject_ReturnsNull()
    {
        var token = "noc_inactivesubject789";
        SeedGrant(token);
        _mockSubjectService
            .Setup(s => s.GetSubjectByIdAsync(_subjectId))
            .ReturnsAsync(new AuthSubject
            {
                Id = _subjectId,
                Name = "aaps-uploader",
                IsActive = false,
            });

        var result = await _authorizationService.GenerateJwtFromAccessTokenAsync(token);

        Assert.Null(result);
    }

    [Fact]
    public async Task GenerateJwtFromAccessTokenAsync_LegacyNightscoutToken_ResolvesByDigestPrefix()
    {
        // A token imported from a classic instance is matched the way that instance matched it: on
        // the part after the last dash, as a prefix of the stored digest. AAPS V3 trades its
        // plaintext token here, so this is what keeps an existing uploader working after the import.
        SeedGrant(
            "unrelated-hash-source",
            legacyTokenDigest: "0123456789abcdef0123456789abcdef01234567");
        SetupActiveSubject();
        SetupMintedJwt();

        var result = await _authorizationService.GenerateJwtFromAccessTokenAsync(
            "uploader-0123456789abcdef");

        Assert.NotNull(result);
        Assert.Equal("minted.jwt.token", result!.Token);
    }

    [Fact]
    public async Task GenerateJwtFromAccessTokenAsync_LegacyToken_TooShortAPrefix_ReturnsNull()
    {
        // Nightscout requires at least 16 hex characters after the dash. A shorter one is not a
        // near miss to resolve generously; it is a credential nobody was ever issued.
        SeedGrant(
            "unrelated-hash-source",
            legacyTokenDigest: "0123456789abcdef0123456789abcdef01234567");
        SetupActiveSubject();
        SetupMintedJwt();

        var result = await _authorizationService.GenerateJwtFromAccessTokenAsync("uploader-0123456789");

        Assert.Null(result);
    }

    /// <summary>
    /// The exchange restated the "usable grant" predicate and left the expiry term out, so a grant
    /// the bearer handler and both hubs refused could still be traded here for a fresh one-hour
    /// JWT — outliving its own expiry by the lifetime of whatever it minted.
    /// </summary>
    [Fact]
    public async Task Expired_direct_grant_is_not_exchangeable()
    {
        const string token = "noc_expired";
        SeedGrant(token, expiresAt: DateTime.UtcNow.AddMinutes(-1));
        SetupActiveSubject();
        SetupMintedJwt();

        var result = await _authorizationService.GenerateJwtFromAccessTokenAsync(token);

        result.Should().BeNull("an expired grant must not mint a token that outlives it");
    }

    /// <summary>
    /// The exchange scopes its grant lookup by the context's global query filter rather than by an
    /// explicit tenant id, so nothing in the query itself names the tenant. That filter is the only
    /// thing standing between a grant minted on one tenant and a JWT issued on another, and
    /// dropping it passed the rest of the suite unnoticed.
    /// </summary>
    [Fact]
    public async Task A_grant_belonging_to_another_tenant_is_not_exchangeable()
    {
        const string token = "noc_othertenant";
        var otherTenantId = Guid.CreateVersion7();
        _dbContext.Tenants.Add(new TenantEntity
        {
            Id = otherTenantId,
            Slug = "other",
            DisplayName = "Other",
            IsActive = true,
        });
        _dbContext.SaveChanges();

        SeedGrant(token, tenantId: otherTenantId);
        SetupActiveSubject();
        SetupMintedJwt();

        var result = await _authorizationService.GenerateJwtFromAccessTokenAsync(token);

        result.Should().BeNull(
            "a grant minted on another tenant must not mint a token on the tenant this request resolved to");
    }

    [Fact]
    public async Task Direct_grant_expiring_in_the_future_is_still_exchangeable()
    {
        const string token = "noc_live";
        SeedGrant(token, expiresAt: DateTime.UtcNow.AddHours(1));
        SetupActiveSubject();
        SetupMintedJwt();

        var result = await _authorizationService.GenerateJwtFromAccessTokenAsync(token);

        result.Should().NotBeNull("an unexpired grant is still usable");
    }

    /// <summary>
    /// AAPS reads a 401 from the exchange as a revoked token and stops retrying, so a database that
    /// cannot answer must not look like a grant that does not exist.
    /// </summary>
    [Fact]
    public async Task A_grant_lookup_that_fails_throws_rather_than_reading_as_an_invalid_token()
    {
        var service = ServiceOver(new FailingQueryInterceptor());

        var exchange = () => service.GenerateJwtFromAccessTokenAsync("noc_uploadertoken123");

        await exchange.Should().ThrowAsync<NpgsqlException>()
            .WithMessage(FailingQueryInterceptor.Message);
    }

    [Fact]
    public async Task A_last_used_stamp_that_fails_still_mints_the_jwt()
    {
        const string token = "noc_uploadertoken123";
        SeedGrant(token);
        SetupActiveSubject();
        SetupMintedJwt();
        var service = ServiceOver(new FailingUpdateInterceptor());

        var result = await service.GenerateJwtFromAccessTokenAsync(token);

        result.Should().NotBeNull();
        result!.Token.Should().Be("minted.jwt.token");
    }

    [Fact]
    public async Task A_subject_lookup_that_fails_throws_rather_than_reading_as_an_invalid_token()
    {
        const string token = "noc_uploadertoken123";
        SeedGrant(token);
        _mockSubjectService
            .Setup(s => s.GetSubjectByIdAsync(_subjectId))
            .ThrowsAsync(new NpgsqlException("subject store unavailable"));

        var exchange = () => _authorizationService.GenerateJwtFromAccessTokenAsync(token);

        await exchange.Should().ThrowAsync<NpgsqlException>()
            .WithMessage("subject store unavailable");
    }

    private AuthorizationService ServiceOver(DbCommandInterceptor interceptor)
    {
        var options = new DbContextOptionsBuilder<NocturneDbContext>(_db.Options)
            .AddInterceptors(interceptor)
            .Options;
        var context = new NocturneDbContext(options) { TenantId = _testTenantId };
        _extraContexts.Add(context);

        return new AuthorizationService(
            new Mock<IConfiguration>().Object,
            Mock.Of<ILogger<AuthorizationService>>(),
            _mockSubjectService.Object,
            new Mock<IRoleService>().Object,
            new Mock<IDirectGrantService>().Object,
            new OAuthGrantRepository(context.AsFactory()),
            _mockJwtService.Object,
            new SubjectRepository(context.AsFactory(), AccountLinkRoutes.Off, time: TimeProvider.System),
            _categoryReadContext,
            TimeProvider.System
        );
    }

    private sealed class FailingUpdateInterceptor : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default) =>
            throw new NpgsqlException("database unavailable");
    }

    private sealed class FailingQueryInterceptor : DbCommandInterceptor
    {
        public const string Message = "database unavailable";

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default) =>
            throw new NpgsqlException(Message);
    }
}
