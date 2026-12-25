using System.Data.Common;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.API.Services.Auth;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Logging;
using Nocturne.Infrastructure.Data.Repositories;
using Xunit;

namespace Nocturne.API.Tests.Authorization;

/// <summary>
/// Unit tests for OAuthDeviceCodeService covering device code creation,
/// user code lookup, normalization, approval, and denial flows.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "OAuth")]
public class OAuthDeviceCodeServiceTests : IDisposable
{
    private readonly SqliteTestDatabase _db;
    private readonly Mock<IJwtService> _mockJwtService;
    private readonly Mock<IOAuthClientService> _mockClientService;
    private readonly ListLogger<OAuthDeviceCodeService> _logger = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));

    // Deterministic test values
    private const string TestDeviceCode = "test-device-code";
    private const string TestDeviceCodeHash = "test-device-code-hash";
    private const string TestClientId = "test-client-id";

    private readonly Guid _testTenantId = Guid.CreateVersion7();
    private readonly Guid _testClientEntityId = Guid.CreateVersion7();
    private readonly Guid _testSubjectId = Guid.CreateVersion7();

    private static readonly IReadOnlySet<string> FullAccess = new HashSet<string> { Scope.FullAccess };

    public OAuthDeviceCodeServiceTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(_testTenantId);

        _mockJwtService = new Mock<IJwtService>();
        _mockClientService = new Mock<IOAuthClientService>();

        SetupDefaultMocks();
    }

    public void Dispose()
    {
        _db.Dispose();
    }

    private void SetupDefaultMocks()
    {
        _mockJwtService.Setup(j => j.GenerateRefreshToken())
            .Returns(TestDeviceCode);
        _mockJwtService.Setup(j => j.HashRefreshToken(TestDeviceCode))
            .Returns(TestDeviceCodeHash);

        _mockClientService.Setup(c => c.GetClientAsync(
                TestClientId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OAuthClientInfo
            {
                Id = _testClientEntityId,
                ClientId = TestClientId,
                DisplayName = "Test App",
                IsKnown = false,
            });
    }

    private OAuthDeviceCodeService CreateService(NocturneDbContext dbContext)
    {
        return new OAuthDeviceCodeService(
            new OAuthTokenRepository(dbContext.AsFactory()),
            _mockJwtService.Object,
            _mockClientService.Object,
            _db.ContextFactory.AsNocturneFactory(),
            new GrantConsentService(NullLogger<GrantConsentService>.Instance),
            _time,
            _logger
        );
    }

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
    /// Seed an OAuthClientEntity so FK constraints are satisfied.
    /// </summary>
    private async Task SeedClientAsync(NocturneDbContext db, Guid? id = null, string? clientId = null)
    {
        db.OAuthClients.Add(new OAuthClientEntity
        {
            Id = id ?? _testClientEntityId,
            ClientId = clientId ?? TestClientId,
            DisplayName = "Test App",
            IsKnown = false,
            RedirectUris = "[]",
            CreatedAt = _time.GetUtcNow().UtcDateTime,
            UpdatedAt = _time.GetUtcNow().UtcDateTime,
        });
        await db.SaveChangesAsync();
    }

    /// <summary>
    /// Seed an OAuthDeviceCodeEntity into the database.
    /// </summary>
    private async Task SeedDeviceCodeAsync(
        NocturneDbContext db,
        string? userCode = null,
        string? clientId = null,
        string? deviceCodeHash = null,
        List<string>? scopes = null,
        DateTime? expiresAt = null,
        DateTime? approvedAt = null,
        DateTime? deniedAt = null,
        Guid? grantId = null,
        Guid? subjectId = null)
    {
        var entity = new OAuthDeviceCodeEntity
        {
            Id = Guid.CreateVersion7(),
            ClientId = clientId ?? TestClientId,
            DeviceCodeHash = deviceCodeHash ?? TestDeviceCodeHash,
            UserCode = userCode ?? "ABCD1234",
            Scopes = scopes ?? new List<string> { "glucose.read" },
            ExpiresAt = expiresAt ?? _time.GetUtcNow().UtcDateTime.AddMinutes(15),
            ApprovedAt = approvedAt,
            DeniedAt = deniedAt,
            GrantId = grantId,
            SubjectId = subjectId,
            Interval = 5,
        };
        db.OAuthDeviceCodes.Add(entity);
        await db.SaveChangesAsync();
    }

    // ---------------------------------------------------------------
    // CreateDeviceCodeAsync tests
    // ---------------------------------------------------------------

    [Fact]
    public async Task CreateDeviceCodeAsync_ValidRequest_ReturnsDeviceAndUserCode()
    {
        // Arrange
        using var db = CreateDbContext();
        var service = CreateService(db);

        // Act
        var result = await service.CreateDeviceCodeAsync(
            TestClientId,
            new List<string> { "glucose.read" });

        // Assert
        Assert.Equal(TestDeviceCode, result.DeviceCode);
        Assert.NotNull(result.UserCode);
        Assert.NotEmpty(result.UserCode);
        Assert.Equal(1800, result.ExpiresIn); // 30 minutes * 60 seconds
        Assert.Equal(5, result.Interval);

        // Verify entity was persisted with the hashed device code
        var entity = await db.OAuthDeviceCodes.AsNoTracking()
            .FirstOrDefaultAsync(d => d.DeviceCodeHash == TestDeviceCodeHash);
        Assert.NotNull(entity);
        Assert.Equal(TestClientId, entity.ClientId);
        Assert.Contains("glucose.read", entity.Scopes);
        Assert.Equal(_time.GetUtcNow().UtcDateTime.AddMinutes(30), entity.ExpiresAt);
    }

    [Fact]
    public async Task CreateDeviceCodeAsync_UserCodeFormat_IsHumanReadable()
    {
        // Arrange
        using var db = CreateDbContext();
        var service = CreateService(db);

        // Act
        var result = await service.CreateDeviceCodeAsync(
            TestClientId,
            new List<string> { "glucose.read" });

        // Assert - verify XXXX-YYYY format using only the reduced alphabet
        // Alphabet: BCDFGHJKMNPQRSTVWXYZ23456789 (no vowels, no ambiguous chars)
        Assert.Matches(
            @"^[BCDFGHJKMNPQRSTVWXYZ23456789]{4}-[BCDFGHJKMNPQRSTVWXYZ23456789]{4}$",
            result.UserCode);
    }

    // ---------------------------------------------------------------
    // GetByUserCodeAsync tests
    // ---------------------------------------------------------------

    [Fact]
    public async Task GetByUserCodeAsync_ExistingCode_ReturnsInfo()
    {
        // Arrange
        using var db = CreateDbContext();
        await SeedDeviceCodeAsync(db, userCode: "TESTCD01",
            scopes: new List<string> { "glucose.read", "treatments.readwrite" });

        var service = CreateService(db);

        // Act
        var info = await service.GetByUserCodeAsync("TESTCD01");

        // Assert
        Assert.NotNull(info);
        Assert.Equal("TESTCD01", info.UserCode);
        Assert.Equal(TestClientId, info.ClientId);
        Assert.Equal("Test App", info.ClientDisplayName);
        Assert.Contains("glucose.read", info.Scopes);
        Assert.Contains("treatments.readwrite", info.Scopes);
        Assert.False(info.IsExpired);
        Assert.False(info.IsApproved);
        Assert.False(info.IsDenied);
    }

    [Fact]
    public async Task GetByUserCodeAsync_NonExistentCode_ReturnsNull()
    {
        // Arrange
        using var db = CreateDbContext();
        var service = CreateService(db);

        // Act
        var info = await service.GetByUserCodeAsync("NOTEXIST");

        // Assert
        Assert.Null(info);
    }

    [Fact]
    public async Task GetByUserCodeAsync_NormalizesInput()
    {
        // Arrange - store with normalized (uppercase, no separator) form
        using var db = CreateDbContext();
        await SeedDeviceCodeAsync(db, userCode: "ABCD1234");

        var service = CreateService(db);

        // Act - look up with lowercase and hyphen
        var info = await service.GetByUserCodeAsync("abcd-1234");

        // Assert
        Assert.NotNull(info);
        Assert.Equal("ABCD1234", info.UserCode);
    }

    // ---------------------------------------------------------------
    // ApproveDeviceCodeAsync tests
    // ---------------------------------------------------------------

    [Fact]
    public async Task ApproveDeviceCodeAsync_ValidPendingCode_SetsApprovedAndCreatesGrant()
    {
        using var db = CreateDbContext();
        await SeedClientAsync(db);
        await SeedSubjectAsync(db);
        await SeedDeviceCodeAsync(db, userCode: "PNDNG001");

        var service = CreateService(db);

        var result = await service.ApproveDeviceCodeAsync("PNDNG001", _testSubjectId, FullAccess);

        Assert.True(result);

        var grant = await db.OAuthGrants.AsNoTracking().SingleAsync();
        Assert.Equal(_testClientEntityId, grant.ClientEntityId);
        Assert.Equal(_testSubjectId, grant.SubjectId);
        Assert.True(grant.ApprovedByDeviceCode);
        var entity = await db.OAuthDeviceCodes.AsNoTracking()
            .FirstAsync(d => d.UserCode == "PNDNG001");
        Assert.Equal(_time.GetUtcNow().UtcDateTime, entity.ApprovedAt);
        Assert.Equal(grant.Id, entity.GrantId);
        Assert.Equal(_testSubjectId, entity.SubjectId);
    }

    [Fact]
    public async Task ApproveDeviceCodeAsync_ApproverHoldingNoMembership_ReturnsFalseAndLeavesTheCodePending()
    {
        using var db = CreateDbContext();
        await SeedClientAsync(db);
        await SeedSubjectAsync(db, member: false);
        await SeedDeviceCodeAsync(db, userCode: "NOMEMBER");

        var result = await CreateService(db).ApproveDeviceCodeAsync("NOMEMBER", _testSubjectId, FullAccess);

        Assert.False(result);
        Assert.Empty(await db.OAuthGrants.AsNoTracking().ToListAsync());
        var entity = await db.OAuthDeviceCodes.AsNoTracking().FirstAsync(d => d.UserCode == "NOMEMBER");
        Assert.Null(entity.ApprovedAt);
        Assert.Null(entity.GrantId);
    }

    [Fact]
    public async Task ApproveDeviceCodeAsync_GrantsOnlyWhatTheApproverHolds()
    {
        using var db = CreateDbContext();
        await SeedClientAsync(db);
        await SeedSubjectAsync(db);
        await SeedDeviceCodeAsync(db, userCode: "CAPPED01",
            scopes: [Scope.FullAccess, Scope.GlucoseRead, Scope.TreatmentsReadWrite]);

        var service = CreateService(db);

        var result = await service.ApproveDeviceCodeAsync(
            "CAPPED01", _testSubjectId, new HashSet<string> { Scope.GlucoseRead });

        Assert.True(result);
        var grant = await db.OAuthGrants.AsNoTracking().SingleAsync();
        Assert.Equal([Scope.GlucoseRead], grant.Scopes);
    }

    [Fact]
    public async Task ApproveDeviceCodeAsync_ApproverHoldingNoneOfTheRequest_ReturnsFalse()
    {
        using var db = CreateDbContext();
        await SeedClientAsync(db);
        await SeedSubjectAsync(db);
        await SeedDeviceCodeAsync(db, userCode: "NOSCOPE1", scopes: [Scope.TreatmentsReadWrite]);

        var service = CreateService(db);

        var result = await service.ApproveDeviceCodeAsync(
            "NOSCOPE1", _testSubjectId, new HashSet<string> { Scope.GlucoseRead });

        Assert.False(result);
        Assert.Empty(await db.OAuthGrants.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task ApproveDeviceCodeAsync_ExpiredCode_ReturnsFalse()
    {
        // Arrange
        using var db = CreateDbContext();
        await SeedDeviceCodeAsync(db, userCode: "EXPRD001",
            expiresAt: _time.GetUtcNow().UtcDateTime.AddMinutes(-5));

        var service = CreateService(db);

        // Act
        var result = await service.ApproveDeviceCodeAsync("EXPRD001", _testSubjectId, FullAccess);

        // Assert
        Assert.False(result);
    }

    [Fact]
    public async Task ApproveDeviceCodeAsync_AlreadyApproved_ReturnsFalse()
    {
        // Arrange
        using var db = CreateDbContext();
        await SeedDeviceCodeAsync(db, userCode: "APRVD001",
            approvedAt: _time.GetUtcNow().UtcDateTime.AddMinutes(-1));

        var service = CreateService(db);

        // Act
        var result = await service.ApproveDeviceCodeAsync("APRVD001", _testSubjectId, FullAccess);

        // Assert
        Assert.False(result);
    }

    [Fact]
    public async Task ApproveDeviceCodeAsync_AlreadyDenied_ReturnsFalse()
    {
        // Arrange
        using var db = CreateDbContext();
        await SeedDeviceCodeAsync(db, userCode: "DEND0001",
            deniedAt: _time.GetUtcNow().UtcDateTime.AddMinutes(-1));

        var service = CreateService(db);

        // Act
        var result = await service.ApproveDeviceCodeAsync("DEND0001", _testSubjectId, FullAccess);

        // Assert
        Assert.False(result);
    }

    // ---------------------------------------------------------------
    // DenyDeviceCodeAsync tests
    // ---------------------------------------------------------------

    [Fact]
    public async Task DenyDeviceCodeAsync_ValidPendingCode_SetsDenied()
    {
        // Arrange
        using var db = CreateDbContext();
        await SeedDeviceCodeAsync(db, userCode: "DENY0001");

        var service = CreateService(db);

        // Act
        var result = await service.DenyDeviceCodeAsync("DENY0001");

        // Assert
        Assert.True(result);

        // Verify entity was updated
        var entity = await db.OAuthDeviceCodes.AsNoTracking()
            .FirstAsync(d => d.UserCode == "DENY0001");
        Assert.Equal(_time.GetUtcNow().UtcDateTime, entity.DeniedAt);
    }

    [Fact]
    public async Task DenyDeviceCodeAsync_ExpiredCode_ReturnsFalse()
    {
        // Arrange
        using var db = CreateDbContext();
        await SeedDeviceCodeAsync(db, userCode: "DNYEX001",
            expiresAt: _time.GetUtcNow().UtcDateTime.AddMinutes(-5));

        var service = CreateService(db);

        // Act
        var result = await service.DenyDeviceCodeAsync("DNYEX001");

        // Assert
        Assert.False(result);
    }

    // ---------------------------------------------------------------
    // Logging tests
    // ---------------------------------------------------------------

    public enum CodeState
    {
        Pending,
        Expired,
        Approved,
        Denied,
        OfAClientThatIsGone,
        ForScopesTheApproverLacks,
        ForAnApproverOutsideTheTenant,
    }

    /// <summary>Whoever knows a user code can approve or deny the sign-in it belongs to, for as long as it lives.</summary>
    [Theory]
    [InlineData(CodeState.Pending)]
    [InlineData(CodeState.Expired)]
    [InlineData(CodeState.Approved)]
    [InlineData(CodeState.Denied)]
    [InlineData(CodeState.OfAClientThatIsGone)]
    [InlineData(CodeState.ForScopesTheApproverLacks)]
    [InlineData(CodeState.ForAnApproverOutsideTheTenant)]
    public async Task ADecisionOrALookup_LogsTheIdOfTheDeviceCodeAndNotItsUserCode(CodeState state)
    {
        foreach (var decision in new[] { "approve", "deny", "look up" })
        {
            using var db = CreateDbContext();
            await db.OAuthGrants.ExecuteDeleteAsync();
            await db.OAuthDeviceCodes.ExecuteDeleteAsync();
            if (!await db.Subjects.AnyAsync())
            {
                await SeedClientAsync(db);
                await SeedSubjectAsync(db, member: state != CodeState.ForAnApproverOutsideTheTenant);
            }

            var now = _time.GetUtcNow().UtcDateTime;
            await SeedDeviceCodeAsync(
                db,
                userCode: "BCDF2345",
                clientId: state == CodeState.OfAClientThatIsGone ? "gone" : null,
                scopes: state == CodeState.ForScopesTheApproverLacks ? [Scope.TreatmentsReadWrite] : null,
                expiresAt: state == CodeState.Expired ? now.AddMinutes(-5) : null,
                approvedAt: state == CodeState.Approved ? now : null,
                deniedAt: state == CodeState.Denied ? now : null);
            var id = (await db.OAuthDeviceCodes.AsNoTracking().SingleAsync()).Id;
            var logged = _logger.Text.Count;

            await DecideAsync(CreateService(db), decision, "bcdf-2345");

            _logger.Text.Skip(logged).Should().Contain(id.ToString(), "the log of a {0} names the record", decision);
            _logger.Text.Should().NotContain(text => NamesUserCode(text, "BCDF2345"));
        }
    }

    [Theory]
    [InlineData("approve")]
    [InlineData("deny")]
    [InlineData("look up")]
    public async Task ACodeNobodyIssued_IsNotLogged(string decision)
    {
        using var db = CreateDbContext();

        await DecideAsync(CreateService(db), decision, "bcdf-2345");

        _logger.Warnings.Should().ContainSingle();
        _logger.Text.Should().NotContain(text => NamesUserCode(text, "BCDF2345"));
    }

    [Fact]
    public async Task CreateDeviceCodeAsync_LogsTheIdOfTheDeviceCodeAndNotItsCodes()
    {
        using var db = CreateDbContext();

        var result = await CreateService(db).CreateDeviceCodeAsync(TestClientId, ["glucose.read"]);

        var id = (await db.OAuthDeviceCodes.AsNoTracking().SingleAsync()).Id;
        _logger.Text.Should().Contain(id.ToString()).And.Contain(TestClientId);
        _logger.Text.Should().NotContain(text =>
            NamesUserCode(text, result.UserCode) || text.Contains(TestDeviceCode));
    }

    private Task DecideAsync(OAuthDeviceCodeService service, string decision, string userCode) => decision switch
    {
        "approve" => service.ApproveDeviceCodeAsync(
            userCode, _testSubjectId, new HashSet<string> { Scope.GlucoseRead }),
        "deny" => service.DenyDeviceCodeAsync(userCode),
        _ => service.GetByUserCodeAsync(userCode),
    };

    private static bool NamesUserCode(string text, string userCode) =>
        text.Replace("-", "").Contains(userCode.Replace("-", ""), StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Unit tests for OAuthTokenService.ExchangeDeviceCodeAsync covering device code
/// polling, approval states, slow-down enforcement, and token minting.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "OAuth")]
public class OAuthDeviceCodeExchangeTests : IDisposable
{
    private readonly SqliteTestDatabase _db;
    private readonly Mock<IJwtService> _mockJwtService;
    private readonly Mock<ISubjectService> _mockSubjectService;
    private readonly Mock<IOAuthGrantService> _mockGrantService;
    private readonly Mock<ILogger<OAuthTokenService>> _mockLogger;

    // Deterministic test values
    private const string TestAccessToken = "test-access-token-jwt";
    private const string TestRefreshToken = "test-refresh-token";
    private const string TestRefreshTokenHash = "test-refresh-token-hash";
    private const string TestDeviceCode = "test-device-code";
    private const string TestDeviceCodeHash = "test-device-code-hash";
    private const string TestClientId = "test-client-id";

    private readonly Guid _testTenantId = Guid.CreateVersion7();
    private readonly Guid _testClientEntityId = Guid.CreateVersion7();
    private readonly Guid _testSubjectId = Guid.CreateVersion7();
    private readonly Guid _testGrantId = Guid.CreateVersion7();

    public OAuthDeviceCodeExchangeTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(_testTenantId);

        _mockJwtService = new Mock<IJwtService>();
        _mockSubjectService = new Mock<ISubjectService>();
        _mockGrantService = new Mock<IOAuthGrantService>();
        _mockLogger = new Mock<ILogger<OAuthTokenService>>();

        SetupDefaultMocks();
    }

    public void Dispose()
    {
        _db.Dispose();
    }

    private void SetupDefaultMocks()
    {
        _mockJwtService.Setup(j => j.HashRefreshToken(TestDeviceCode))
            .Returns(TestDeviceCodeHash);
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
    }

    private OAuthTokenService CreateService(NocturneDbContext dbContext)
    {
        return new OAuthTokenService(
            new OAuthTokenRepository(dbContext.AsFactory()),
            new OAuthGrantRepository(dbContext.AsFactory()),
            _mockJwtService.Object,
            _mockSubjectService.Object,
            _mockGrantService.Object,
            Mock.Of<IOAuthTokenRevocationCache>(),
            new FakeTimeProvider(DateTimeOffset.UtcNow),
            _mockLogger.Object
        );
    }

    private NocturneDbContext CreateDbContext() => _db.CreateContext();

    /// <summary>
    /// Seed a SubjectEntity so FK constraints are satisfied.
    /// </summary>
    private async Task SeedSubjectAsync(NocturneDbContext db, Guid? id = null, string? name = null)
    {
        var subjectId = id ?? _testSubjectId;
        db.Subjects.Add(new SubjectEntity
        {
            Id = subjectId,
            Name = name ?? "Test User",
        });
        db.TenantMembers.Add(new TenantMemberEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = db.TenantId,
            SubjectId = subjectId,
        });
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
    /// Seed an OAuth grant entity into the database.
    /// </summary>
    private async Task<Guid> SeedGrantAsync(
        NocturneDbContext db,
        Guid? id = null,
        Guid? clientEntityId = null,
        Guid? subjectId = null,
        List<string>? scopes = null,
        DateTime? revokedAt = null,
        bool limitTo24Hours = false)
    {
        var grantId = id ?? _testGrantId;
        var entity = new OAuthGrantEntity
        {
            Id = grantId,
            ClientEntityId = clientEntityId ?? _testClientEntityId,
            SubjectId = subjectId ?? _testSubjectId,
            Scopes = scopes ?? new List<string> { "glucose.read" },
            GrantType = "app",
            CreatedAt = DateTime.UtcNow,
            RevokedAt = revokedAt,
            LimitTo24Hours = limitTo24Hours,
        };
        db.OAuthGrants.Add(entity);
        await db.SaveChangesAsync();
        return grantId;
    }

    /// <summary>
    /// Seed an OAuthDeviceCodeEntity into the database.
    /// </summary>
    private async Task SeedDeviceCodeAsync(
        NocturneDbContext db,
        string? deviceCodeHash = null,
        string? userCode = null,
        string? clientId = null,
        List<string>? scopes = null,
        DateTime? expiresAt = null,
        DateTime? approvedAt = null,
        DateTime? deniedAt = null,
        Guid? grantId = null,
        Guid? subjectId = null,
        int interval = 5,
        DateTime? lastPolledAt = null)
    {
        var entity = new OAuthDeviceCodeEntity
        {
            Id = Guid.CreateVersion7(),
            ClientId = clientId ?? TestClientId,
            DeviceCodeHash = deviceCodeHash ?? TestDeviceCodeHash,
            UserCode = userCode ?? "ABCD1234",
            Scopes = scopes ?? new List<string> { "glucose.read" },
            ExpiresAt = expiresAt ?? DateTime.UtcNow.AddMinutes(15),
            ApprovedAt = approvedAt,
            DeniedAt = deniedAt,
            GrantId = grantId,
            SubjectId = subjectId,
            Interval = interval,
            LastPolledAt = lastPolledAt,
        };
        db.OAuthDeviceCodes.Add(entity);
        await db.SaveChangesAsync();
    }

    // ---------------------------------------------------------------
    // ExchangeDeviceCodeAsync tests
    // ---------------------------------------------------------------

    [Fact]
    public async Task ExchangeDeviceCodeAsync_ApprovedCode_ReturnsTokens()
    {
        // Arrange - seed client, subject, grant, and an approved device code linked to the grant
        using var db = CreateDbContext();
        await SeedClientAsync(db);
        await SeedSubjectAsync(db);
        var grantId = await SeedGrantAsync(db);
        await SeedDeviceCodeAsync(db,
            approvedAt: DateTime.UtcNow.AddMinutes(-1),
            grantId: grantId,
            subjectId: _testSubjectId);

        var service = CreateService(db);

        // Act
        var result = await service.ExchangeDeviceCodeAsync(TestDeviceCode, TestClientId);

        // Assert
        Assert.True(result.Success);
        Assert.Equal(TestAccessToken, result.AccessToken);
        Assert.Equal(TestRefreshToken, result.RefreshToken);
        Assert.Equal(3600, result.ExpiresIn);
        Assert.NotNull(result.Scope);
        Assert.Null(result.Error);
        Assert.Null(result.ErrorDescription);

        // Verify a refresh token was persisted
        var refreshToken = await db.OAuthRefreshTokens.AsNoTracking()
            .FirstOrDefaultAsync(t => t.TokenHash == TestRefreshTokenHash);
        Assert.NotNull(refreshToken);
        Assert.Equal(grantId, refreshToken.GrantId);

        // Verify grant last-used was updated (called once in ExchangeDeviceCodeAsync
        // and once in MintTokenPairAsync)
        _mockGrantService.Verify(g => g.UpdateLastUsedAsync(
            grantId,
            It.IsAny<string?>(),
            It.IsAny<string?>(),
            It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task ExchangeDeviceCodeAsync_ForADeactivatedSubject_IsAnsweredAsAnUnknownCodeIsAndStoresNoToken()
    {
        using var db = CreateDbContext();
        await SeedClientAsync(db);
        await SeedSubjectAsync(db);
        var grantId = await SeedGrantAsync(db);
        await SeedDeviceCodeAsync(db,
            approvedAt: DateTime.UtcNow.AddMinutes(-1),
            grantId: grantId,
            subjectId: _testSubjectId);
        _mockSubjectService.Setup(s => s.GetSubjectByIdAsync(_testSubjectId))
            .ReturnsAsync(new Core.Models.Authorization.Subject { Id = _testSubjectId, Name = "Test User", IsActive = false });

        var unknown = await CreateService(db).ExchangeDeviceCodeAsync("unknown-device-code", TestClientId);

        var result = await CreateService(db).ExchangeDeviceCodeAsync(TestDeviceCode, TestClientId);

        Assert.False(result.Success);
        Assert.Equal((unknown.Error, unknown.ErrorDescription), (result.Error, result.ErrorDescription));
        Assert.Null(result.AccessToken);
        Assert.False(await db.OAuthRefreshTokens.AnyAsync());
    }

    [Fact]
    public async Task ExchangeDeviceCodeAsync_ApprovedIntoARevokedGrant_EndsTheCodeSoTheNextPollIsAnsweredAsAnUnknownCodeIs()
    {
        using var db = CreateDbContext();
        await SeedClientAsync(db);
        await SeedSubjectAsync(db);
        var grantId = await SeedGrantAsync(db, revokedAt: DateTime.UtcNow.AddMinutes(-1));
        await SeedDeviceCodeAsync(db,
            approvedAt: DateTime.UtcNow.AddMinutes(-1),
            grantId: grantId,
            subjectId: _testSubjectId);
        var unknown = await CreateService(db).ExchangeDeviceCodeAsync("unknown-device-code", TestClientId);

        var refused = await CreateService(db).ExchangeDeviceCodeAsync(TestDeviceCode, TestClientId);
        var next = await CreateService(db).ExchangeDeviceCodeAsync(TestDeviceCode, TestClientId);

        Assert.Equal(((OAuthErrorCode?)OAuthErrorCode.ServerError, "Grant not found."), (refused.Error, refused.ErrorDescription));
        Assert.Equal((unknown.Error, unknown.ErrorDescription), (next.Error, next.ErrorDescription));
        Assert.False(await db.OAuthRefreshTokens.AnyAsync());
    }

    [Fact]
    public async Task ExchangeDeviceCodeAsync_ApprovedForASubjectThatIsGone_EndsTheCodeSoTheNextPollIsAnsweredAsAnUnknownCodeIs()
    {
        using var db = CreateDbContext();
        await SeedClientAsync(db);
        await SeedSubjectAsync(db);
        var grantId = await SeedGrantAsync(db);
        await SeedDeviceCodeAsync(db,
            approvedAt: DateTime.UtcNow.AddMinutes(-1),
            grantId: grantId,
            subjectId: _testSubjectId);
        _mockSubjectService.Setup(s => s.GetSubjectByIdAsync(_testSubjectId))
            .ReturnsAsync((Core.Models.Authorization.Subject?)null);
        var unknown = await CreateService(db).ExchangeDeviceCodeAsync("unknown-device-code", TestClientId);

        var refused = await CreateService(db).ExchangeDeviceCodeAsync(TestDeviceCode, TestClientId);
        var next = await CreateService(db).ExchangeDeviceCodeAsync(TestDeviceCode, TestClientId);

        Assert.Equal(((OAuthErrorCode?)OAuthErrorCode.ServerError, "Subject not found."), (refused.Error, refused.ErrorDescription));
        Assert.Equal((unknown.Error, unknown.ErrorDescription), (next.Error, next.ErrorDescription));
        Assert.False(await db.OAuthDeviceCodes.AnyAsync());
        Assert.False(await db.OAuthRefreshTokens.AnyAsync());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExchangeDeviceCodeAsync_CarriesTheGrantsHistoryLimitIntoTheToken(bool limitTo24Hours)
    {
        using var db = CreateDbContext();
        await SeedClientAsync(db);
        await SeedSubjectAsync(db);
        var grantId = await SeedGrantAsync(db, limitTo24Hours: limitTo24Hours);
        await SeedDeviceCodeAsync(db,
            approvedAt: DateTime.UtcNow.AddMinutes(-1),
            grantId: grantId,
            subjectId: _testSubjectId);

        var result = await CreateService(db).ExchangeDeviceCodeAsync(TestDeviceCode, TestClientId);

        Assert.True(result.Success);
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
    public async Task ExchangeDeviceCodeAsync_PendingCode_ReturnsAuthorizationPending()
    {
        // Arrange - seed a device code with no approval or denial
        using var db = CreateDbContext();
        await SeedDeviceCodeAsync(db);

        var service = CreateService(db);

        // Act
        var result = await service.ExchangeDeviceCodeAsync(TestDeviceCode, TestClientId);

        // Assert
        Assert.False(result.Success);
        Assert.Equal(OAuthErrorCode.AuthorizationPending, result.Error);
        Assert.Contains("pending", result.ErrorDescription, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ExchangeDeviceCodeAsync_ApprovedCodeExchangedTwice_IssuesTokensOnceAndRevokesTheGrant()
    {
        _mockJwtService.SetupSequence(j => j.GenerateRefreshToken())
            .Returns("first-refresh-token")
            .Returns("second-refresh-token");
        _mockJwtService.Setup(j => j.HashRefreshToken(It.Is<string>(t => t.EndsWith("-refresh-token"))))
            .Returns((string t) => t + "-hash");

        using (var seed = CreateDbContext())
        {
            await SeedClientAsync(seed);
            await SeedSubjectAsync(seed);
            await SeedGrantAsync(seed);
            await SeedDeviceCodeAsync(seed,
                approvedAt: DateTime.UtcNow.AddMinutes(-1),
                grantId: _testGrantId,
                subjectId: _testSubjectId);
        }

        using var firstPoll = CreateDbContext();
        var first = await CreateService(firstPoll).ExchangeDeviceCodeAsync(TestDeviceCode, TestClientId);
        using var secondPoll = CreateDbContext();
        var second = await CreateService(secondPoll).ExchangeDeviceCodeAsync(TestDeviceCode, TestClientId);

        Assert.True(first.Success);
        Assert.False(second.Success);
        Assert.Equal(OAuthErrorCode.InvalidGrant, second.Error);
        Assert.Equal(1, await secondPoll.OAuthRefreshTokens.CountAsync());
        _mockGrantService.Verify(g => g.RevokeGrantAsync(_testGrantId, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ExchangeDeviceCodeAsync_CodeRedeemedByARivalPollMidExchange_FailsAndRevokesTheGrant()
    {
        // The rival redeems the code after this poll has read it as approved and unredeemed, so
        // only the conditional claim can stop a second token pair.
        var rivalRedemption = new RedeemOnNextPollStamp();
        using var racedDb = TestDbContextFactory.CreateSqliteWithTenant(_testTenantId, "test", rivalRedemption);
        using var db = racedDb.CreateContext();
        await SeedClientAsync(db);
        await SeedSubjectAsync(db);
        await SeedGrantAsync(db);
        await SeedDeviceCodeAsync(db,
            approvedAt: DateTime.UtcNow.AddMinutes(-1),
            grantId: _testGrantId,
            subjectId: _testSubjectId);

        rivalRedemption.Armed = true;
        var result = await CreateService(db).ExchangeDeviceCodeAsync(TestDeviceCode, TestClientId);

        Assert.False(rivalRedemption.Armed);
        Assert.False(result.Success);
        Assert.Equal(OAuthErrorCode.InvalidGrant, result.Error);
        Assert.False(await db.OAuthRefreshTokens.AnyAsync());
        _mockGrantService.Verify(g => g.RevokeGrantAsync(_testGrantId, It.IsAny<CancellationToken>()), Times.Once);
    }

    private sealed class RedeemOnNextPollStamp : DbCommandInterceptor
    {
        public bool Armed { get; set; }

        public override async ValueTask<int> NonQueryExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            if (Armed && command.CommandText.Contains("UPDATE", StringComparison.Ordinal)
                && command.CommandText.Contains("last_polled_at", StringComparison.Ordinal))
            {
                Armed = false;
                await using var redeem = command.Connection!.CreateCommand();
                redeem.CommandText = "UPDATE oauth_device_codes SET redeemed_at = CURRENT_TIMESTAMP";
                await redeem.ExecuteNonQueryAsync(cancellationToken);
            }

            return result;
        }
    }

    [Fact]
    public async Task ExchangeDeviceCodeAsync_DeniedCode_ReturnsAccessDenied()
    {
        // Arrange
        using var db = CreateDbContext();
        await SeedDeviceCodeAsync(db,
            deniedAt: DateTime.UtcNow.AddMinutes(-1));

        var service = CreateService(db);

        // Act
        var result = await service.ExchangeDeviceCodeAsync(TestDeviceCode, TestClientId);

        // Assert
        Assert.False(result.Success);
        Assert.Equal(OAuthErrorCode.AccessDenied, result.Error);
        Assert.Contains("denied", result.ErrorDescription, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ExchangeDeviceCodeAsync_ExpiredCode_ReturnsExpiredToken()
    {
        // Arrange
        using var db = CreateDbContext();
        await SeedDeviceCodeAsync(db,
            expiresAt: DateTime.UtcNow.AddMinutes(-5));

        var service = CreateService(db);

        // Act
        var result = await service.ExchangeDeviceCodeAsync(TestDeviceCode, TestClientId);

        // Assert
        Assert.False(result.Success);
        Assert.Equal(OAuthErrorCode.ExpiredToken, result.Error);
        Assert.Contains("expired", result.ErrorDescription, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ExchangeDeviceCodeAsync_TooFastPolling_ReturnsSlowDown()
    {
        // Arrange - seed with LastPolledAt set to now (within the 5-second interval)
        using var db = CreateDbContext();
        await SeedDeviceCodeAsync(db,
            lastPolledAt: DateTime.UtcNow,
            interval: 5);

        var service = CreateService(db);

        // Act
        var result = await service.ExchangeDeviceCodeAsync(TestDeviceCode, TestClientId);

        // Assert
        Assert.False(result.Success);
        Assert.Equal(OAuthErrorCode.SlowDown, result.Error);

        // Verify interval was increased by 5 seconds per RFC 8628
        var entity = await db.OAuthDeviceCodes.AsNoTracking()
            .FirstAsync(d => d.DeviceCodeHash == TestDeviceCodeHash);
        Assert.Equal(10, entity.Interval); // 5 + 5
    }

    [Fact]
    public async Task ExchangeDeviceCodeAsync_WrongClientId_ReturnsError()
    {
        // Arrange
        using var db = CreateDbContext();
        await SeedDeviceCodeAsync(db);

        var service = CreateService(db);

        // Act - use a client_id that does not match the stored one
        var result = await service.ExchangeDeviceCodeAsync(TestDeviceCode, "wrong-client-id");

        // Assert
        Assert.False(result.Success);
        Assert.Equal(OAuthErrorCode.InvalidGrant, result.Error);
        Assert.Contains("Client ID", result.ErrorDescription, StringComparison.OrdinalIgnoreCase);
    }
}
