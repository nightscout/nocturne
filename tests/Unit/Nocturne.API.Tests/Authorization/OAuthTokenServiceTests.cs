using Microsoft.Extensions.Caching.Memory;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.API.Services.Auth;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Infrastructure.Data.Repositories;
using Xunit;

namespace Nocturne.API.Tests.Authorization;

/// <summary>
/// Unit tests for OAuthTokenService covering authorization code exchange,
/// refresh token rotation, and token reuse detection.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "OAuth")]
public class OAuthTokenServiceTests : IDisposable
{
    private readonly SqliteTestDatabase _db;
    private readonly Mock<IJwtService> _mockJwtService;
    private readonly Mock<ISubjectService> _mockSubjectService;
    private readonly Mock<IOAuthGrantService> _mockGrantService;
    private readonly Mock<IOAuthTokenRevocationCache> _mockRevocationCache;
    private readonly Mock<ILogger<OAuthTokenService>> _mockLogger;
    private readonly FakeTimeProvider _clock = new(DateTimeOffset.UtcNow);

    // Deterministic test values
    private const string TestAccessToken = "test-access-token-jwt";
    private const string TestRefreshToken = "test-refresh-token";
    private const string TestRefreshTokenHash = "test-refresh-token-hash";
    private const string TestNewRefreshToken = "test-new-refresh-token";
    private const string TestNewRefreshTokenHash = "test-new-refresh-token-hash";
    private const string TestCodeVerifier = "dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk";
    private const string TestRedirectUri = "https://example.com/callback";
    private const string TestClientId = "test-client-id";

    // Pre-computed S256 challenge for TestCodeVerifier
    private static readonly string TestCodeChallenge = PkceValidator.ComputeCodeChallenge(TestCodeVerifier);

    private readonly Guid _testTenantId = Guid.CreateVersion7();
    private readonly Guid _testSubjectId = Guid.CreateVersion7();
    private readonly Guid _testClientEntityId = Guid.CreateVersion7();
    private readonly Guid _testGrantId = Guid.CreateVersion7();

    public OAuthTokenServiceTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(_testTenantId);

        _mockJwtService = new Mock<IJwtService>();
        _mockSubjectService = new Mock<ISubjectService>();
        _mockGrantService = new Mock<IOAuthGrantService>();
        _mockRevocationCache = new Mock<IOAuthTokenRevocationCache>();
        _mockLogger = new Mock<ILogger<OAuthTokenService>>();

        SetupDefaultMocks();
    }

    public void Dispose()
    {
        _db.Dispose();
    }

    private void SetupDefaultMocks()
    {
        _mockJwtService.Setup(j => j.GenerateRefreshToken())
            .Returns(TestRefreshToken);
        _mockJwtService.Setup(j => j.HashRefreshToken(TestRefreshToken))
            .Returns(TestRefreshTokenHash);
        _mockJwtService.Setup(j => j.GenerateAccessToken(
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
            .Returns(TestAccessToken);
        _mockJwtService.Setup(j => j.GetAccessTokenLifetime())
            .Returns(TimeSpan.FromHours(1));

        _mockSubjectService.Setup(s => s.GetSubjectByIdAsync(It.IsAny<Guid>()))
            .ReturnsAsync((Guid id) => new Core.Models.Authorization.Subject
            {
                Id = id,
                Name = "Test User",
                Email = "test@example.com",
            });
        _mockSubjectService.Setup(s => s.GetSubjectRolesAsync(It.IsAny<Guid>()))
            .ReturnsAsync(new List<string> { "readable" });

        _mockGrantService.Setup(g => g.CreateOrUpdateGrantAsync(
                It.IsAny<Guid>(),
                It.IsAny<Guid>(),
                It.IsAny<IEnumerable<string>>(),
                It.IsAny<bool>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid clientEntityId, Guid subjectId, IEnumerable<string> scopes, bool limitTo24Hours, CancellationToken _) =>
                new OAuthGrantInfo
                {
                    LimitTo24Hours = limitTo24Hours,
                    Id = _testGrantId,
                    ClientEntityId = clientEntityId,
                    ClientId = TestClientId,
                    SubjectId = subjectId,
                    Scopes = scopes.ToList(),
                });
    }

    private OAuthTokenService CreateService(
        NocturneDbContext dbContext, IOAuthGrantService? grantService = null)
    {
        return new OAuthTokenService(
            new OAuthTokenRepository(dbContext.AsFactory()),
            new OAuthGrantRepository(dbContext.AsFactory()),
            _mockJwtService.Object,
            _mockSubjectService.Object,
            grantService ?? _mockGrantService.Object,
            _mockRevocationCache.Object,
            _clock,
            _mockLogger.Object
        );
    }

    private void VerifyMintedHistoryLimit(bool limitTo24Hours, Times times) =>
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
            It.IsAny<Guid?>()), times);

    private NocturneDbContext CreateDbContext() => _db.CreateContext();

    /// <summary>
    /// Seed a SubjectEntity so FK constraints are satisfied.
    /// </summary>
    private async Task SeedSubjectAsync(
        NocturneDbContext db, Guid? id = null, string? name = null, bool member = true)
    {
        var subjectId = id ?? _testSubjectId;
        db.Subjects.Add(new SubjectEntity
        {
            Id = subjectId,
            Name = name ?? "Test User",
        });
        if (member)
        {
            db.TenantMembers.Add(new TenantMemberEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = db.TenantId,
                SubjectId = subjectId,
            });
        }
        await db.SaveChangesAsync();
    }

    /// <summary>
    /// Seed an OAuthClientEntity into the database and return its entity Id.
    /// </summary>
    private async Task<Guid> SeedClientAsync(NocturneDbContext db, Guid? id = null, string? clientId = null)
    {
        var entityId = id ?? _testClientEntityId;
        var entity = new OAuthClientEntity
        {
            Id = entityId,
            ClientId = clientId ?? TestClientId,
            DisplayName = "Test App",
            IsKnown = false,
            RedirectUris = "[]",
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        };
        db.OAuthClients.Add(entity);
        await db.SaveChangesAsync();
        return entityId;
    }

    /// <summary>
    /// Seed a valid (non-expired, non-redeemed) authorization code into the database.
    /// Returns the plain-text code hash that the service will look up.
    /// </summary>
    private async Task SeedAuthorizationCodeAsync(
        NocturneDbContext db,
        string codeHash,
        Guid? clientEntityId = null,
        Guid? subjectId = null,
        string? redirectUri = null,
        string? codeChallenge = null,
        DateTime? expiresAt = null,
        DateTime? redeemedAt = null,
        bool limitTo24Hours = false)
    {
        var entity = new OAuthAuthorizationCodeEntity
        {
            LimitTo24Hours = limitTo24Hours,
            Id = Guid.CreateVersion7(),
            ClientEntityId = clientEntityId ?? _testClientEntityId,
            SubjectId = subjectId ?? _testSubjectId,
            CodeHash = codeHash,
            Scopes = new List<string> { "glucose.read" },
            RedirectUri = redirectUri ?? TestRedirectUri,
            CodeChallenge = codeChallenge ?? TestCodeChallenge,
            ExpiresAt = expiresAt ?? DateTime.UtcNow.AddMinutes(10),
            RedeemedAt = redeemedAt,
            CreatedAt = DateTime.UtcNow,
        };
        db.OAuthAuthorizationCodes.Add(entity);
        await db.SaveChangesAsync();
    }

    /// <summary>
    /// Seed an OAuth grant entity into the database.
    /// </summary>
    private async Task<Guid> SeedGrantAsync(
        NocturneDbContext db,
        Guid? id = null,
        Guid? clientEntityId = null,
        Guid? subjectId = null,
        DateTime? revokedAt = null,
        bool limitTo24Hours = false,
        string scope = "glucose.read")
    {
        var grantId = id ?? _testGrantId;
        var entity = new OAuthGrantEntity
        {
            LimitTo24Hours = limitTo24Hours,
            Id = grantId,
            ClientEntityId = clientEntityId ?? _testClientEntityId,
            SubjectId = subjectId ?? _testSubjectId,
            Scopes = new List<string> { scope },
            GrantType = "app",
            CreatedAt = DateTime.UtcNow,
            RevokedAt = revokedAt,
        };
        db.OAuthGrants.Add(entity);
        await db.SaveChangesAsync();
        return grantId;
    }

    /// <summary>
    /// Seed an OAuth refresh token entity into the database.
    /// </summary>
    private async Task<Guid> SeedRefreshTokenAsync(
        NocturneDbContext db,
        string tokenHash,
        Guid? grantId = null,
        DateTime? expiresAt = null,
        DateTime? revokedAt = null,
        Guid? replacedById = null)
    {
        var entity = new OAuthRefreshTokenEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = _testTenantId,
            GrantId = grantId ?? _testGrantId,
            TokenHash = tokenHash,
            IssuedAt = DateTime.UtcNow,
            ExpiresAt = expiresAt ?? DateTime.UtcNow.AddDays(90),
            RevokedAt = revokedAt,
            ReplacedById = replacedById,
        };
        db.OAuthRefreshTokens.Add(entity);
        await db.SaveChangesAsync();
        return entity.Id;
    }

    // ---------------------------------------------------------------
    // ExchangeAuthorizationCodeAsync tests
    // ---------------------------------------------------------------

    [Fact]
    public async Task ExchangeAuthorizationCodeAsync_ValidCode_ReturnsTokens()
    {
        // Arrange
        const string testCode = "valid-auth-code";
        const string testCodeHash = "valid-auth-code-hash";

        _mockJwtService.Setup(j => j.HashRefreshToken(testCode))
            .Returns(testCodeHash);

        using var db = CreateDbContext();
        await SeedClientAsync(db);
        await SeedSubjectAsync(db);
        await SeedAuthorizationCodeAsync(db, testCodeHash);
        // Pre-seed the grant entity so the refresh token FK constraint is satisfied
        // when MintTokenPairAsync creates a token referencing the mocked grant ID.
        await SeedGrantAsync(db);

        var service = CreateService(db);

        // Act
        var result = await service.ExchangeAuthorizationCodeAsync(
            testCode,
            TestCodeVerifier,
            TestRedirectUri,
            TestClientId);

        // Assert
        Assert.True(result.Success);
        Assert.Equal(TestAccessToken, result.AccessToken);
        Assert.Equal(TestRefreshToken, result.RefreshToken);
        Assert.Equal(3600, result.ExpiresIn);
        Assert.NotNull(result.Scope);
        Assert.Null(result.Error);
        Assert.Null(result.ErrorDescription);

        // Verify the auth code was marked as redeemed. Read fresh: the claim is an ExecuteUpdate,
        // which bypasses the change tracker, so the instance seeded on this context is stale.
        using var verifyDb = CreateDbContext();
        var redeemed = await verifyDb.OAuthAuthorizationCodes
            .AsNoTracking()
            .FirstAsync(c => c.CodeHash == testCodeHash);
        Assert.NotNull(redeemed.RedeemedAt);

        // Verify grant creation was called
        _mockGrantService.Verify(g => g.CreateOrUpdateGrantAsync(
            _testClientEntityId,
            _testSubjectId,
            It.IsAny<IEnumerable<string>>(),
            It.IsAny<bool>(),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExchangeAuthorizationCodeAsync_ConsentedHistoryLimit_ReachesTheGrantAndTheToken(bool limitTo24Hours)
    {
        // The real grant service, so the limit is proven on the stored grant, where refresh reads
        // it back, as well as on the token minted now.
        const string testCode = "limited-auth-code";
        const string testCodeHash = "limited-auth-code-hash";
        _mockJwtService.Setup(j => j.HashRefreshToken(testCode)).Returns(testCodeHash);

        using var db = CreateDbContext();
        await SeedClientAsync(db);
        await SeedSubjectAsync(db);
        await SeedAuthorizationCodeAsync(db, testCodeHash, limitTo24Hours: limitTo24Hours);
        var guestSessionCache = new GuestSessionCacheService(new Microsoft.Extensions.Caching.Memory.MemoryCache(
            new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions()));
        var grantService = new OAuthGrantService(
            _db.ContextFactory.AsNocturneFactory(), new OAuthGrantRepository(_db.ContextFactory.AsNocturneFactory()),
            Mock.Of<IOAuthClientService>(),
            new GrantRevocationService(guestSessionCache, new MemoryCache(new MemoryCacheOptions())),
            new GrantConsentService(Mock.Of<ILogger<GrantConsentService>>()),
            TimeProvider.System,
            Mock.Of<ILogger<OAuthGrantService>>());

        var result = await CreateService(db, grantService).ExchangeAuthorizationCodeAsync(
            testCode, TestCodeVerifier, TestRedirectUri, TestClientId);

        Assert.True(result.Success);
        var grant = await db.OAuthGrants.AsNoTracking()
            .SingleAsync(g => g.ClientEntityId == _testClientEntityId && g.SubjectId == _testSubjectId);
        Assert.Equal(limitTo24Hours, grant.LimitTo24Hours);
        VerifyMintedHistoryLimit(limitTo24Hours, Times.Once());
    }

    [Fact]
    public async Task ExchangeAuthorizationCodeAsync_SubjectRemovedSinceConsenting_FailsWithInvalidGrantAndWritesNoGrant()
    {
        const string testCode = "removed-member-code";
        const string testCodeHash = "removed-member-code-hash";
        _mockJwtService.Setup(j => j.HashRefreshToken(testCode)).Returns(testCodeHash);

        using var db = CreateDbContext();
        await SeedClientAsync(db);
        await SeedSubjectAsync(db, member: false);
        await SeedAuthorizationCodeAsync(db, testCodeHash);
        var guestSessionCache = new GuestSessionCacheService(new Microsoft.Extensions.Caching.Memory.MemoryCache(
            new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions()));
        var grantService = new OAuthGrantService(
            _db.ContextFactory.AsNocturneFactory(), new OAuthGrantRepository(_db.ContextFactory.AsNocturneFactory()),
            Mock.Of<IOAuthClientService>(),
            new GrantRevocationService(guestSessionCache, new MemoryCache(new MemoryCacheOptions())),
            new GrantConsentService(Mock.Of<ILogger<GrantConsentService>>()),
            TimeProvider.System,
            Mock.Of<ILogger<OAuthGrantService>>());

        var result = await CreateService(db, grantService).ExchangeAuthorizationCodeAsync(
            testCode, TestCodeVerifier, TestRedirectUri, TestClientId);

        Assert.False(result.Success);
        Assert.Equal(OAuthErrorCode.InvalidGrant, result.Error);
        Assert.Empty(await db.OAuthGrants.AsNoTracking().ToListAsync());
    }

    [Theory]
    [InlineData(Scope.GlucoseRead, null)]
    [InlineData(Scope.IdentityRead, "test@example.com")]
    public async Task ATokenNamesTheEmailAddressOnlyWithTheIdentityScope(string scope, string? email)
    {
        _mockJwtService.Setup(j => j.HashRefreshToken("old")).Returns("old-hash");
        _mockJwtService.Setup(j => j.GenerateRefreshToken()).Returns(TestNewRefreshToken);
        _mockJwtService.Setup(j => j.HashRefreshToken(TestNewRefreshToken)).Returns(TestNewRefreshTokenHash);
        using var db = CreateDbContext();
        await SeedClientAsync(db);
        await SeedSubjectAsync(db);
        await SeedRefreshTokenAsync(db, "old-hash", grantId: await SeedGrantAsync(db, scope: scope));

        (await CreateService(db).RefreshAccessTokenAsync("old", TestClientId)).Success.Should().BeTrue();

        _mockJwtService.Invocations.Single(i => i.Method.Name == nameof(IJwtService.GenerateAccessToken))
            .Arguments[0].Should().BeOfType<SubjectInfo>().Which.Email.Should().Be(email);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RefreshAccessTokenAsync_CarriesTheGrantsHistoryLimitIntoTheToken(bool limitTo24Hours)
    {
        const string oldToken = "limited-refresh-token";
        const string oldTokenHash = "limited-refresh-token-hash";
        _mockJwtService.Setup(j => j.HashRefreshToken(oldToken)).Returns(oldTokenHash);
        _mockJwtService.Setup(j => j.GenerateRefreshToken()).Returns(TestNewRefreshToken);
        _mockJwtService.Setup(j => j.HashRefreshToken(TestNewRefreshToken)).Returns(TestNewRefreshTokenHash);

        using var db = CreateDbContext();
        await SeedClientAsync(db);
        await SeedSubjectAsync(db);
        var grantId = await SeedGrantAsync(db, limitTo24Hours: limitTo24Hours);
        await SeedRefreshTokenAsync(db, oldTokenHash, grantId: grantId);

        var result = await CreateService(db).RefreshAccessTokenAsync(oldToken, TestClientId);

        Assert.True(result.Success);
        VerifyMintedHistoryLimit(limitTo24Hours, Times.Once());
    }

    [Fact]
    public async Task ExchangeAuthorizationCodeAsync_ExpiredCode_ReturnsError()
    {
        // Arrange
        const string testCode = "expired-auth-code";
        const string testCodeHash = "expired-auth-code-hash";

        _mockJwtService.Setup(j => j.HashRefreshToken(testCode))
            .Returns(testCodeHash);

        using var db = CreateDbContext();
        await SeedClientAsync(db);
        await SeedSubjectAsync(db);
        await SeedAuthorizationCodeAsync(db, testCodeHash,
            expiresAt: DateTime.UtcNow.AddMinutes(-5));

        var service = CreateService(db);

        // Act
        var result = await service.ExchangeAuthorizationCodeAsync(
            testCode,
            TestCodeVerifier,
            TestRedirectUri,
            TestClientId);

        // Assert — unknown, expired and already-used share one invalid_grant message per
        // RFC 6749 Section 5.2, so the response reveals nothing about which codes exist.
        Assert.False(result.Success);
        Assert.Equal(OAuthErrorCode.InvalidGrant, result.Error);
        Assert.Equal("Authorization code is invalid.", result.ErrorDescription);

        // An expired code was never redeemed, so there is nothing to revoke.
        _mockGrantService.Verify(g => g.RevokeGrantAsync(
            It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ExchangeAuthorizationCodeAsync_AlreadyRedeemed_RevokesTheGrantItIssued()
    {
        // Arrange
        const string testCode = "redeemed-auth-code";
        const string testCodeHash = "redeemed-auth-code-hash";

        _mockJwtService.Setup(j => j.HashRefreshToken(testCode))
            .Returns(testCodeHash);

        using var db = CreateDbContext();
        await SeedClientAsync(db);
        await SeedSubjectAsync(db);
        await SeedAuthorizationCodeAsync(db, testCodeHash,
            redeemedAt: DateTime.UtcNow.AddMinutes(-1));

        _mockGrantService.Setup(g => g.GetActiveGrantAsync(
                _testClientEntityId, _testSubjectId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OAuthGrantInfo { Id = _testGrantId, SubjectId = _testSubjectId });

        var service = CreateService(db);

        // Act
        var result = await service.ExchangeAuthorizationCodeAsync(
            testCode,
            TestCodeVerifier,
            TestRedirectUri,
            TestClientId);

        // Assert
        Assert.False(result.Success);
        Assert.Equal(OAuthErrorCode.InvalidGrant, result.Error);
        Assert.Equal("Authorization code is invalid.", result.ErrorDescription);

        // A replayed code means the tokens from the first redemption are suspect
        // (RFC 6749 Section 4.1.2).
        _mockGrantService.Verify(g => g.RevokeGrantAsync(
            _testGrantId, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ExchangeAuthorizationCodeAsync_ConcurrentRedemptions_OnlyOneSucceeds()
    {
        // Two exchanges of the same code at the same time. The claim is a single conditional UPDATE,
        // so only one can move redeemed_at away from NULL; a read-then-write check let both through.
        // Separate connections to a shared-cache database so the two calls really contend.
        const string testCode = "raced-auth-code";
        const string testCodeHash = "raced-auth-code-hash";
        var dataSource = $"file:{Guid.NewGuid():N}?mode=memory&cache=shared";

        _mockJwtService.Setup(j => j.HashRefreshToken(testCode))
            .Returns(testCodeHash);

        // Keeps the shared-cache database alive for the duration of the test.
        using var keepAlive = new SqliteConnection($"DataSource={dataSource}");
        keepAlive.Open();

        var options = new DbContextOptionsBuilder<NocturneDbContext>()
            .UseSqlite($"DataSource={dataSource};Default Timeout=30")
            .Options;

        using (var seed = new NocturneDbContext(options) { TenantId = _testTenantId })
        {
            await seed.Database.EnsureCreatedAsync();
            seed.Tenants.Add(new TenantEntity { Id = _testTenantId, Slug = "test" });
            await seed.SaveChangesAsync();
            await SeedClientAsync(seed);
            await SeedSubjectAsync(seed);
            await SeedGrantAsync(seed);
            await SeedAuthorizationCodeAsync(seed, testCodeHash);
        }

        using var dbA = new NocturneDbContext(options) { TenantId = _testTenantId };
        using var dbB = new NocturneDbContext(options) { TenantId = _testTenantId };

        // Act
        var attempts = await Task.WhenAll(
            Redeem(CreateService(dbA)),
            Redeem(CreateService(dbB)));

        // Assert
        Assert.Equal(1, attempts.Count(r => r));

        async Task<bool> Redeem(OAuthTokenService service)
        {
            try
            {
                var result = await service.ExchangeAuthorizationCodeAsync(
                    testCode, TestCodeVerifier, TestRedirectUri, TestClientId);
                return result.Success;
            }
            catch (SqliteException)
            {
                // Losing the write lock is a failed redemption, not a second success.
                return false;
            }
        }
    }

    [Fact]
    public async Task ExchangeAuthorizationCodeAsync_InvalidPkce_ReturnsError()
    {
        // Arrange
        const string testCode = "pkce-fail-code";
        const string testCodeHash = "pkce-fail-code-hash";

        _mockJwtService.Setup(j => j.HashRefreshToken(testCode))
            .Returns(testCodeHash);

        using var db = CreateDbContext();
        await SeedClientAsync(db);
        await SeedSubjectAsync(db);
        await SeedAuthorizationCodeAsync(db, testCodeHash);

        var service = CreateService(db);

        // Act - use a wrong code_verifier that does not match the stored challenge
        var result = await service.ExchangeAuthorizationCodeAsync(
            testCode,
            "wrong-code-verifier-that-does-not-match",
            TestRedirectUri,
            TestClientId);

        // Assert
        Assert.False(result.Success);
        Assert.Equal(OAuthErrorCode.InvalidGrant, result.Error);
        Assert.Contains("PKCE", result.ErrorDescription, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ExchangeAuthorizationCodeAsync_AfterAnExchangeThatGaveNothing_KeepsTheGrant()
    {
        const string testCode = "twice-presented-code";
        const string testCodeHash = "twice-presented-code-hash";
        _mockJwtService.Setup(j => j.HashRefreshToken(testCode)).Returns(testCodeHash);
        using var db = CreateDbContext();
        await SeedClientAsync(db);
        await SeedSubjectAsync(db);
        await SeedAuthorizationCodeAsync(db, testCodeHash);
        _mockGrantService.Setup(g => g.GetActiveGrantAsync(
                _testClientEntityId, _testSubjectId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OAuthGrantInfo { Id = _testGrantId, SubjectId = _testSubjectId });
        var service = CreateService(db);

        await service.ExchangeAuthorizationCodeAsync(testCode, "wrong-code-verifier", TestRedirectUri, TestClientId);
        var second = await service.ExchangeAuthorizationCodeAsync(testCode, TestCodeVerifier, TestRedirectUri, TestClientId);

        Assert.False(second.Success);
        _mockGrantService.Verify(g => g.RevokeGrantAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ExchangeAuthorizationCodeAsync_WrongRedirectUri_ReturnsError()
    {
        // Arrange
        const string testCode = "redirect-mismatch-code";
        const string testCodeHash = "redirect-mismatch-code-hash";

        _mockJwtService.Setup(j => j.HashRefreshToken(testCode))
            .Returns(testCodeHash);

        using var db = CreateDbContext();
        await SeedClientAsync(db);
        await SeedSubjectAsync(db);
        await SeedAuthorizationCodeAsync(db, testCodeHash);

        var service = CreateService(db);

        // Act
        var result = await service.ExchangeAuthorizationCodeAsync(
            testCode,
            TestCodeVerifier,
            "https://wrong-site.com/callback",
            TestClientId);

        // Assert
        Assert.False(result.Success);
        Assert.Equal(OAuthErrorCode.InvalidGrant, result.Error);
        Assert.Contains("Redirect URI", result.ErrorDescription, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ExchangeAuthorizationCodeAsync_WrongClientId_ReturnsError()
    {
        // Arrange
        const string testCode = "client-mismatch-code";
        const string testCodeHash = "client-mismatch-code-hash";

        _mockJwtService.Setup(j => j.HashRefreshToken(testCode))
            .Returns(testCodeHash);

        using var db = CreateDbContext();
        await SeedClientAsync(db);
        await SeedSubjectAsync(db);
        await SeedAuthorizationCodeAsync(db, testCodeHash);

        var service = CreateService(db);

        // Act
        var result = await service.ExchangeAuthorizationCodeAsync(
            testCode,
            TestCodeVerifier,
            TestRedirectUri,
            "wrong-client-id");

        // Assert
        Assert.False(result.Success);
        Assert.Equal(OAuthErrorCode.InvalidGrant, result.Error);
        Assert.Contains("Client ID", result.ErrorDescription, StringComparison.OrdinalIgnoreCase);
    }

    // ---------------------------------------------------------------
    // RefreshAccessTokenAsync tests
    // ---------------------------------------------------------------

    [Fact]
    public async Task RefreshAccessTokenAsync_ValidToken_RotatesAndReturnsNewTokens()
    {
        // Arrange
        const string oldToken = "old-refresh-token";
        const string oldTokenHash = "old-refresh-token-hash";

        // Set up the hash lookup chain: service hashes the incoming token to find it in the DB
        _mockJwtService.Setup(j => j.HashRefreshToken(oldToken))
            .Returns(oldTokenHash);

        // The service generates a new refresh token after revoking the old one
        _mockJwtService.Setup(j => j.GenerateRefreshToken())
            .Returns(TestNewRefreshToken);
        _mockJwtService.Setup(j => j.HashRefreshToken(TestNewRefreshToken))
            .Returns(TestNewRefreshTokenHash);

        using var db = CreateDbContext();
        await SeedClientAsync(db);
        await SeedSubjectAsync(db);
        var grantId = await SeedGrantAsync(db);
        await SeedRefreshTokenAsync(db, oldTokenHash, grantId: grantId);

        var service = CreateService(db);

        // Act
        var result = await service.RefreshAccessTokenAsync(oldToken, TestClientId);

        // Assert
        Assert.True(result.Success);
        Assert.Equal(TestAccessToken, result.AccessToken);
        Assert.Equal(TestNewRefreshToken, result.RefreshToken);
        Assert.Equal(3600, result.ExpiresIn);
        Assert.NotNull(result.Scope);

        // Verify old token was revoked
        var oldTokenEntity = await db.OAuthRefreshTokens.AsNoTracking().FirstAsync(t => t.TokenHash == oldTokenHash);
        Assert.NotNull(oldTokenEntity.RevokedAt);
        Assert.NotNull(oldTokenEntity.ReplacedById);

        // Verify new token was created
        var newTokenEntity = await db.OAuthRefreshTokens.AsNoTracking().FirstAsync(t => t.TokenHash == TestNewRefreshTokenHash);
        Assert.Null(newTokenEntity.RevokedAt);
        Assert.Equal(grantId, newTokenEntity.GrantId);

        // Verify grant last-used was updated
        _mockGrantService.Verify(g => g.UpdateLastUsedAsync(
            grantId,
            It.IsAny<string?>(),
            It.IsAny<string?>(),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ExchangeAuthorizationCodeAsync_StoresTheRefreshTokenWithACurrentIssuedAt()
    {
        const string testCode = "issued-at-code";
        const string testCodeHash = "issued-at-code-hash";
        _mockJwtService.Setup(j => j.HashRefreshToken(testCode)).Returns(testCodeHash);

        using var db = CreateDbContext();
        await SeedClientAsync(db);
        await SeedSubjectAsync(db);
        await SeedAuthorizationCodeAsync(db, testCodeHash);
        await SeedGrantAsync(db);
        var before = DateTime.UtcNow;

        var result = await CreateService(db).ExchangeAuthorizationCodeAsync(
            testCode, TestCodeVerifier, TestRedirectUri, TestClientId);

        Assert.True(result.Success);
        using var verifyDb = CreateDbContext();
        var issued = await verifyDb.OAuthRefreshTokens.AsNoTracking().SingleAsync(t => t.TokenHash == TestRefreshTokenHash);
        Assert.True(issued.IssuedAt >= before, "issued_at is server-assigned on insert");
    }

    [Fact]
    public async Task RefreshAccessTokenAsync_StoresTheRotatedTokenWithACurrentIssuedAt()
    {
        const string oldToken = "issued-at-old-token";
        const string oldTokenHash = "issued-at-old-token-hash";
        _mockJwtService.Setup(j => j.HashRefreshToken(oldToken)).Returns(oldTokenHash);
        _mockJwtService.Setup(j => j.GenerateRefreshToken()).Returns(TestNewRefreshToken);
        _mockJwtService.Setup(j => j.HashRefreshToken(TestNewRefreshToken)).Returns(TestNewRefreshTokenHash);

        using var db = CreateDbContext();
        await SeedClientAsync(db);
        await SeedSubjectAsync(db);
        var grantId = await SeedGrantAsync(db);
        await SeedRefreshTokenAsync(db, oldTokenHash, grantId: grantId);
        var before = DateTime.UtcNow;

        var result = await CreateService(db).RefreshAccessTokenAsync(oldToken, TestClientId);

        Assert.True(result.Success);
        using var verifyDb = CreateDbContext();
        var rotated = await verifyDb.OAuthRefreshTokens.AsNoTracking().SingleAsync(t => t.TokenHash == TestNewRefreshTokenHash);
        Assert.True(rotated.IssuedAt >= before, "issued_at is server-assigned on insert");
    }

    [Fact]
    public async Task RefreshAccessTokenAsync_ExpiredToken_ReturnsError()
    {
        // Arrange
        const string expiredToken = "expired-refresh-token";
        const string expiredTokenHash = "expired-refresh-token-hash";

        _mockJwtService.Setup(j => j.HashRefreshToken(expiredToken))
            .Returns(expiredTokenHash);

        using var db = CreateDbContext();
        await SeedClientAsync(db);
        await SeedSubjectAsync(db);
        var grantId = await SeedGrantAsync(db);
        await SeedRefreshTokenAsync(db, expiredTokenHash,
            grantId: grantId,
            expiresAt: DateTime.UtcNow.AddDays(-1));

        var service = CreateService(db);

        // Act
        var result = await service.RefreshAccessTokenAsync(expiredToken, TestClientId);

        // Assert
        Assert.False(result.Success);
        Assert.Equal(OAuthErrorCode.InvalidGrant, result.Error);
        Assert.Contains("expired", result.ErrorDescription, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RefreshAccessTokenAsync_RevokedToken_ReturnsError()
    {
        // Arrange
        const string revokedToken = "revoked-refresh-token";
        const string revokedTokenHash = "revoked-refresh-token-hash";

        _mockJwtService.Setup(j => j.HashRefreshToken(revokedToken))
            .Returns(revokedTokenHash);

        using var db = CreateDbContext();
        await SeedClientAsync(db);
        await SeedSubjectAsync(db);
        var grantId = await SeedGrantAsync(db);
        // Revoked but no replacement: simple revocation, no reuse detection
        await SeedRefreshTokenAsync(db, revokedTokenHash,
            grantId: grantId,
            revokedAt: DateTime.UtcNow.AddMinutes(-5));

        var service = CreateService(db);

        // Act
        var result = await service.RefreshAccessTokenAsync(revokedToken, TestClientId);

        // Assert
        Assert.False(result.Success);
        Assert.Equal(OAuthErrorCode.InvalidGrant, result.Error);
        Assert.Contains("revoked", result.ErrorDescription, StringComparison.OrdinalIgnoreCase);

        // Grant should NOT have been fully revoked (no reuse detection since no ReplacedById)
        _mockGrantService.Verify(g => g.RevokeGrantAsync(
            It.IsAny<Guid>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    // ---------------------------------------------------------------
    // RevokeTokenAsync tests
    // ---------------------------------------------------------------

    [Fact]
    public async Task RevokeTokenAsync_AccessToken_BlocklistsTheJti()
    {
        // RFC 7009 allows revoking an access token. It is a stateless JWT, so the only way to stop
        // it before expiry is the jti blocklist.
        const string accessToken = "header.payload.signature";
        var expiresAt = DateTimeOffset.UtcNow.AddMinutes(12);

        _mockJwtService.Setup(j => j.HashRefreshToken(accessToken))
            .Returns("no-such-refresh-token-hash");
        _mockJwtService.Setup(j => j.ValidateAccessToken(accessToken))
            .Returns(JwtValidationResult.Success(new JwtClaims
            {
                SubjectId = _testSubjectId,
                JwtId = "jti-to-revoke",
                IssuedAt = DateTimeOffset.UtcNow,
                ExpiresAt = expiresAt,
            }));

        using var db = CreateDbContext();
        var service = CreateService(db);

        await service.RevokeTokenAsync(accessToken, "access_token");

        _mockRevocationCache.Verify(c => c.RevokeAsync(
            "jti-to-revoke",
            It.Is<TimeSpan>(t => t > TimeSpan.Zero),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task RevokeTokenAsync_RefreshTokenWithAccessTokenHint_StillRevokesIt()
    {
        // The hint is advisory per RFC 7009 Section 2.1: a wrong hint must not make revocation a
        // no-op.
        const string refreshToken = "opaque-refresh-token";
        const string refreshTokenHash = "opaque-refresh-token-hash";

        _mockJwtService.Setup(j => j.HashRefreshToken(refreshToken))
            .Returns(refreshTokenHash);

        using var db = CreateDbContext();
        await SeedClientAsync(db);
        await SeedSubjectAsync(db);
        var grantId = await SeedGrantAsync(db);
        await SeedRefreshTokenAsync(db, refreshTokenHash, grantId: grantId);

        var service = CreateService(db);

        await service.RevokeTokenAsync(refreshToken, "access_token");

        var stored = await db.OAuthRefreshTokens.AsNoTracking().FirstAsync(t => t.TokenHash == refreshTokenHash);
        Assert.NotNull(stored.RevokedAt);
    }

    /// <summary>
    /// Runs a refresh of a live token while <paramref name="rival"/> changes that token after the
    /// refresh has read it as live but before it claims it: the window two concurrent refreshes
    /// of one token share.
    /// </summary>
    private async Task<(OAuthTokenResult Result, Guid GrantId)> RefreshWhileRivalActsAsync(
        Action<NocturneDbContext, string> rival)
    {
        const string racedToken = "raced-refresh-token";
        const string racedTokenHash = "raced-refresh-token-hash";
        _mockJwtService.Setup(j => j.HashRefreshToken(racedToken)).Returns(racedTokenHash);
        _mockJwtService.Setup(j => j.HashRefreshToken(TestNewRefreshToken)).Returns(TestNewRefreshTokenHash);
        _mockJwtService.Setup(j => j.GenerateRefreshToken())
            .Returns(() =>
            {
                using var rivalDb = CreateDbContext();
                rival(rivalDb, racedTokenHash);
                return TestNewRefreshToken;
            });

        using var db = CreateDbContext();
        await SeedClientAsync(db);
        await SeedSubjectAsync(db);
        var grantId = await SeedGrantAsync(db);
        await SeedRefreshTokenAsync(db, racedTokenHash, grantId: grantId);

        return (await CreateService(db).RefreshAccessTokenAsync(racedToken, TestClientId), grantId);
    }

    [Fact]
    public async Task RefreshAccessTokenAsync_LosingTheClaimToARotation_MintsASiblingAndKeepsTheGrant()
    {
        var (result, _) = await RefreshWhileRivalActsAsync((rivalDb, hash) =>
        {
            var successor = new OAuthRefreshTokenEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = _testTenantId,
                GrantId = _testGrantId,
                TokenHash = "rival-successor-hash",
                ExpiresAt = DateTime.UtcNow.AddDays(90),
            };
            rivalDb.OAuthRefreshTokens.Add(successor);
            rivalDb.SaveChanges();
            rivalDb.OAuthRefreshTokens
                .Where(t => t.TokenHash == hash)
                .ExecuteUpdate(u => u
                    .SetProperty(t => t.RevokedAt, DateTime.UtcNow)
                    .SetProperty(t => t.ReplacedById, successor.Id));
        });

        Assert.True(result.Success);
        Assert.Equal(TestNewRefreshToken, result.RefreshToken);
        _mockGrantService.Verify(g => g.RevokeGrantAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
        using var verifyDb = CreateDbContext();
        var live = await verifyDb.OAuthRefreshTokens.AsNoTracking()
            .Where(t => t.RevokedAt == null).Select(t => t.TokenHash).ToListAsync();
        Assert.Equivalent(new[] { "rival-successor-hash", TestNewRefreshTokenHash }, live);
        var raced = await verifyDb.OAuthRefreshTokens.AsNoTracking().SingleAsync(t => t.TokenHash == "raced-refresh-token-hash");
        Assert.Equal(1, raced.GraceRedemptions);
    }

    [Fact]
    public async Task RefreshAccessTokenAsync_LosingTheClaimToARevocation_FailsWithoutRevokingTheGrant()
    {
        var (result, _) = await RefreshWhileRivalActsAsync((rivalDb, hash) =>
            rivalDb.OAuthRefreshTokens
                .Where(t => t.TokenHash == hash)
                .ExecuteUpdate(u => u.SetProperty(t => t.RevokedAt, DateTime.UtcNow)));

        Assert.False(result.Success);
        Assert.Equal(OAuthErrorCode.InvalidGrant, result.Error);
        _mockGrantService.Verify(g => g.RevokeGrantAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
        VerifyMintedHistoryLimit(false, Times.Never());
        using var verifyDb = CreateDbContext();
        Assert.False(await verifyDb.OAuthRefreshTokens.AnyAsync(t => t.RevokedAt == null));
    }

    private const string RotatedToken = "recently-rotated-token";
    private const string RotatedTokenHash = "recently-rotated-token-hash";

    /// <summary>
    /// Seeds a token rotated five seconds ago into a successor, which is live unless
    /// <paramref name="successorSignedOut"/>, and returns the grant and successor ids.
    /// </summary>
    private async Task<(Guid GrantId, Guid SuccessorId)> SeedRecentlyRotatedTokenAsync(
        NocturneDbContext db, bool successorSignedOut = false)
    {
        _mockJwtService.Setup(j => j.HashRefreshToken(RotatedToken)).Returns(RotatedTokenHash);
        _mockJwtService.Setup(j => j.GenerateRefreshToken()).Returns(TestNewRefreshToken);
        _mockJwtService.Setup(j => j.HashRefreshToken(TestNewRefreshToken)).Returns(TestNewRefreshTokenHash);

        await SeedClientAsync(db);
        await SeedSubjectAsync(db);
        var grantId = await SeedGrantAsync(db);
        var successorId = await SeedRefreshTokenAsync(db, "successor-hash",
            grantId: grantId,
            revokedAt: successorSignedOut ? DateTime.UtcNow : null);
        await SeedRefreshTokenAsync(db, RotatedTokenHash,
            grantId: grantId,
            revokedAt: _clock.GetUtcNow().UtcDateTime.AddSeconds(-5),
            replacedById: successorId);
        return (grantId, successorId);
    }

    [Fact]
    public async Task RefreshAccessTokenAsync_RotatedTokenWithinTheGraceWindow_MintsASiblingAndKeepsTheGrant()
    {
        using var db = CreateDbContext();
        var (_, successorId) = await SeedRecentlyRotatedTokenAsync(db);

        var result = await CreateService(db).RefreshAccessTokenAsync(RotatedToken, TestClientId);

        Assert.True(result.Success);
        Assert.Equal(TestNewRefreshToken, result.RefreshToken);
        _mockGrantService.Verify(g => g.RevokeGrantAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
        using var verifyDb = CreateDbContext();
        var live = await verifyDb.OAuthRefreshTokens.AsNoTracking()
            .Where(t => t.RevokedAt == null).Select(t => t.TokenHash).ToListAsync();
        Assert.Equivalent(new[] { "successor-hash", TestNewRefreshTokenHash }, live);
        var rotated = await verifyDb.OAuthRefreshTokens.AsNoTracking().SingleAsync(t => t.TokenHash == RotatedTokenHash);
        Assert.Equal(successorId, rotated.ReplacedById);
        Assert.Equal(1, rotated.GraceRedemptions);
    }

    [Fact]
    public async Task RefreshAccessTokenAsync_RotatedTokenWhoseSuccessorWasSignedOut_IsRefusedWithoutRevokingTheGrant()
    {
        using var db = CreateDbContext();
        await SeedRecentlyRotatedTokenAsync(db, successorSignedOut: true);

        var result = await CreateService(db).RefreshAccessTokenAsync(RotatedToken, TestClientId);

        Assert.False(result.Success);
        Assert.Equal(OAuthErrorCode.InvalidGrant, result.Error);
        _mockGrantService.Verify(g => g.RevokeGrantAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
        using var verifyDb = CreateDbContext();
        Assert.False(await verifyDb.OAuthRefreshTokens.AnyAsync(t => t.RevokedAt == null));
    }

    /// <summary>
    /// Signs a client in and returns its refresh token. Every token minted afterwards is new and
    /// hashes to itself.
    /// </summary>
    private async Task<string> SignInAsync()
    {
        _mockJwtService.Setup(j => j.GenerateRefreshToken()).Returns(() => Guid.NewGuid().ToString("N"));
        _mockJwtService.Setup(j => j.HashRefreshToken(It.IsAny<string>())).Returns((string token) => token);

        using var db = CreateDbContext();
        await SeedClientAsync(db);
        await SeedSubjectAsync(db);
        await SeedGrantAsync(db);
        await SeedRefreshTokenAsync(db, "signed-in");
        return "signed-in";
    }

    private async Task<OAuthTokenResult> RefreshAsync(string token, string? clientId = TestClientId)
    {
        using var db = CreateDbContext();
        return await CreateService(db).RefreshAccessTokenAsync(token, clientId);
    }

    private async Task<string> RefreshedAsync(string token)
    {
        var result = await RefreshAsync(token);
        Assert.True(result.Success, result.ErrorDescription);
        return result.RefreshToken!;
    }

    private async Task<List<string>> LiveTokensAsync()
    {
        using var db = CreateDbContext();
        return await db.OAuthRefreshTokens.Where(t => t.RevokedAt == null).Select(t => t.TokenHash).ToListAsync();
    }

    private void VerifyGrantRevoked(Times times) =>
        _mockGrantService.Verify(g => g.RevokeGrantAsync(_testGrantId, It.IsAny<CancellationToken>()), times);

    [Fact]
    public async Task RefreshAccessTokenAsync_LostAnswerRetriedMuchLater_KeepsTheClientSignedIn()
    {
        var presented = await SignInAsync();
        await RefreshedAsync(presented);
        _clock.Advance(TimeSpan.FromHours(8));

        var received = await RefreshedAsync(presented);

        Assert.Equal([received], await LiveTokensAsync());
        _clock.Advance(TimeSpan.FromHours(1));
        await RefreshedAsync(received);
        VerifyGrantRevoked(Times.Never());
    }

    [Theory]
    [InlineData(3)]
    [InlineData(600)]
    public async Task RefreshAccessTokenAsync_ManyLostAnswers_LeaveNoMoreThanTwoLiveTokens(int secondsApart)
    {
        var presented = await SignInAsync();
        var received = await RefreshedAsync(presented);

        for (var retry = 0; retry < 6; retry++)
        {
            _clock.Advance(TimeSpan.FromSeconds(secondsApart));
            received = await RefreshedAsync(presented);

            var live = await LiveTokensAsync();
            Assert.InRange(live.Count, 1, 2);
            Assert.Contains(received, live);
        }

        await RefreshedAsync(received);
        VerifyGrantRevoked(Times.Never());
    }

    [Fact]
    public async Task RefreshAccessTokenAsync_TwoRetriesAtOnceAfterALostAnswer_BothWork()
    {
        var presented = await SignInAsync();
        await RefreshedAsync(presented);
        _clock.Advance(TimeSpan.FromMinutes(5));

        var one = await RefreshedAsync(presented);
        var other = await RefreshedAsync(presented);

        Assert.Equivalent(new[] { one, other }, await LiveTokensAsync());
        await RefreshedAsync(one);
        await RefreshedAsync(other);
        VerifyGrantRevoked(Times.Never());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RefreshAccessTokenAsync_OldTokenWhoseReplacementWasUsed_RevokesTheGrant(bool usedTheSibling)
    {
        var presented = await SignInAsync();
        var replacement = await RefreshedAsync(presented);
        var sibling = await RefreshedAsync(presented);
        await RefreshedAsync(usedTheSibling ? sibling : replacement);
        _clock.Advance(TimeSpan.FromSeconds(11));

        var replay = await RefreshAsync(presented);

        Assert.False(replay.Success);
        Assert.Equal(OAuthErrorCode.InvalidGrant, replay.Error);
        VerifyGrantRevoked(Times.Once());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3600)]
    public async Task RefreshAccessTokenAsync_RetiredReplacementPresentedAfterAll_RevokesTheGrant(int secondsLater)
    {
        var presented = await SignInAsync();
        var held = await RefreshedAsync(presented);
        _clock.Advance(TimeSpan.FromMinutes(5));
        await RefreshedAsync(presented);
        _clock.Advance(TimeSpan.FromSeconds(secondsLater));

        var result = await RefreshAsync(held);

        Assert.False(result.Success);
        VerifyGrantRevoked(Times.Once());
    }

    [Fact]
    public async Task RefreshAccessTokenAsync_ReusedTokenFromAnotherClientId_StillRevokesTheGrant()
    {
        var presented = await SignInAsync();
        await RefreshedAsync(await RefreshedAsync(presented));
        _clock.Advance(TimeSpan.FromSeconds(11));

        Assert.False((await RefreshAsync(presented, "another-client")).Success);

        VerifyGrantRevoked(Times.Once());
    }

    [Fact]
    public async Task RevokeTokenAsync_RetiredReplacement_RevokesTheGrant()
    {
        var presented = await SignInAsync();
        var held = await RefreshedAsync(presented);
        _clock.Advance(TimeSpan.FromMinutes(5));
        await RefreshedAsync(presented);

        using (var db = CreateDbContext())
        {
            await CreateService(db).RevokeTokenAsync(held, "refresh_token");
        }

        VerifyGrantRevoked(Times.Once());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RefreshAccessTokenAsync_LostAnswerOfAStoppedGrantOrAccount_IsRefusedAndRetiresNothing(bool grantRevoked)
    {
        var presented = await SignInAsync();
        var replacement = await RefreshedAsync(presented);
        _clock.Advance(TimeSpan.FromMinutes(5));
        if (grantRevoked)
        {
            using var db = CreateDbContext();
            await db.OAuthGrants.ExecuteUpdateAsync(s => s.SetProperty(g => g.RevokedAt, DateTime.UtcNow));
        }
        else
        {
            _mockSubjectService.Setup(s => s.GetSubjectByIdAsync(It.IsAny<Guid>()))
                .ReturnsAsync(new Core.Models.Authorization.Subject { Name = "Test User", IsActive = false });
        }

        var result = await RefreshAsync(presented);

        Assert.False(result.Success);
        Assert.Equal([replacement], await LiveTokensAsync());
    }

    [Fact]
    public async Task RevokeTokenAsync_OldTokenOfAClientThatLostTheAnswer_SignsItOut()
    {
        var presented = await SignInAsync();
        await RefreshedAsync(presented);
        await RefreshedAsync(presented);

        using (var db = CreateDbContext())
        {
            await CreateService(db).RevokeTokenAsync(presented, "refresh_token");
        }

        Assert.Empty(await LiveTokensAsync());
        _clock.Advance(TimeSpan.FromMinutes(5));
        Assert.False((await RefreshAsync(presented)).Success);
        VerifyGrantRevoked(Times.Never());
    }

    [Fact]
    public async Task RevokeTokenAsync_OldTokenWhoseReplacementWasUsed_LeavesTheChainAlone()
    {
        var presented = await SignInAsync();
        var current = await RefreshedAsync(await RefreshedAsync(presented));

        using (var db = CreateDbContext())
        {
            await CreateService(db).RevokeTokenAsync(presented, "refresh_token");
        }

        Assert.Equal([current], await LiveTokensAsync());
    }

    [Fact]
    public async Task RefreshAccessTokenAsync_RotatedTokenWithNoReplacementOnRecordOutsideTheGraceWindow_RevokesEntireGrant()
    {
        // A version before rotated_from_id wrote this rotation, so a use of its replacement by a
        // sibling could go unseen.
        const string reusedToken = "reused-refresh-token";
        const string reusedTokenHash = "reused-refresh-token-hash";

        _mockJwtService.Setup(j => j.HashRefreshToken(reusedToken))
            .Returns(reusedTokenHash);

        using var db = CreateDbContext();
        await SeedClientAsync(db);
        await SeedSubjectAsync(db);
        var grantId = await SeedGrantAsync(db);

        // Create the replacement token first so we have its ID
        var replacementTokenId = await SeedRefreshTokenAsync(db, "replacement-token-hash",
            grantId: grantId);

        // Create the reused token as revoked with a replacement (indicates prior rotation)
        await SeedRefreshTokenAsync(db, reusedTokenHash,
            grantId: grantId,
            revokedAt: DateTime.UtcNow.AddMinutes(-5),
            replacedById: replacementTokenId);

        var service = CreateService(db);

        // Act
        var result = await service.RefreshAccessTokenAsync(reusedToken, TestClientId);

        // Assert
        Assert.False(result.Success);
        Assert.Equal(OAuthErrorCode.InvalidGrant, result.Error);
        Assert.Contains("revoked", result.ErrorDescription, StringComparison.OrdinalIgnoreCase);

        // Token reuse was detected: the grant should be fully revoked
        _mockGrantService.Verify(g => g.RevokeGrantAsync(
            grantId,
            It.IsAny<CancellationToken>()), Times.Once);
    }
}
